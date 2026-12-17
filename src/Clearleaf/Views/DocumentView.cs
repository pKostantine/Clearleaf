using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clearleaf.Engine;
using Clearleaf.Model;

namespace Clearleaf.Views;

public enum ZoomMode { Auto, FitWidth, FitPage, Fixed }
public enum DisplayMode { Continuous, SinglePage, TwoPages }

/// <summary>
/// The page canvas. Only pages near the viewport exist as elements; each shows its last bitmap
/// stretched (instant zoom) until a pixel-exact render replaces it, and very high zoom adds a
/// sharp tile for just the visible region, the way Preview stays crisp without stalling.
/// </summary>
public sealed partial class DocumentView : Grid
{
    const double Margin_ = 18, Gap = 14, MinZoom = 0.08, MaxZoom = 16;
    const long MaxBasePixels = 14_000_000;

    readonly ScrollViewer _sv = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        CanContentScroll = false,
        Focusable = false,
        PanningMode = PanningMode.Both,
    };
    readonly Canvas _host = new() { UseLayoutRounding = false, ClipToBounds = false, Background = Brushes.Transparent };
    readonly Border _hud = new() { CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 6, 14, 7), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 22), Opacity = 0, IsHitTestVisible = false };
    readonly TextBlock _hudText = new() { FontSize = 12.5, Foreground = Brushes.White };
    readonly DispatcherTimer _hudTimer = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    readonly DispatcherTimer _settleTimer = new() { Interval = TimeSpan.FromMilliseconds(110) };
    readonly DispatcherTimer _detailTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };

    DocSession _s;
    readonly List<Rect> _rects = new();
    readonly Dictionary<PageModel, PageView> _views = new();
    readonly Stack<PageView> _pool = new();
    double _zoom = 1;
    ZoomMode _zoomMode = ZoomMode.Auto;
    DisplayMode _mode = DisplayMode.Continuous;
    int _singleIndex;
    bool _zooming;
    int _currentPage = -1;

    public double Dpi { get; private set; } = 1;
    public double Zoom => _zoom;
    public ZoomMode ZoomMode => _zoomMode;
    public DisplayMode Mode => _mode;
    public DocSession Session => _s;
    public int CurrentPageIndex => Math.Max(0, _currentPage);
    public Color AccentColor { get; private set; } = Color.FromRgb(0x0A, 0x84, 0xFF);
    public Brush SelectionBrush { get; private set; }

    /// <summary>Dark Pages for the document in this view only.</summary>
    public bool DarkPages => _s?.DarkPages == true;

    /// <summary>Applies this document's Dark Pages state to the paper colour (renders follow via the session).</summary>
    public void ApplyDarkPages()
    {
        var b = new SolidColorBrush(DarkPages ? Color.FromRgb(0x1F, 0x1F, 0x21) : Colors.White);
        b.Freeze();
        Resources["PaperBrush"] = b;
    }

    public event Action<int> CurrentPageChanged;
    public event Action ZoomChanged;

    public DocumentView()
    {
        ClipToBounds = true;
        Focusable = true;
        FocusVisualStyle = null;
        _sv.Content = _host;
        Children.Add(_sv);
        _hud.Child = _hudText;
        _hud.Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x20, 0x20, 0x22));
        Children.Add(_hud);
        SetResourceReference(BackgroundProperty, "DocBackgroundBrush");

        try { AccentColor = SystemParameters.WindowGlassColor; } catch { }
        AccentColor = Color.FromRgb(0x0A, 0x84, 0xFF);
        SelectionBrush = new SolidColorBrush(Color.FromArgb(0x55, AccentColor.R, AccentColor.G, AccentColor.B));
        SelectionBrush.Freeze();

        _sv.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) Relayout(keepAnchor: true);
            else UpdateVisible();
            if (e.VerticalChange != 0 && !_zooming) ShowHud(PageLabel());
            _detailTimer.Stop(); _detailTimer.Start();
            RepositionEditor();
        };
        _sv.PreviewMouseWheel += OnWheel;
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); Fade(_hud, 0, 350); };
        _settleTimer.Tick += (_, _) => { _settleTimer.Stop(); _zooming = false; UpdateVisible(); };
        _detailTimer.Tick += (_, _) => { _detailTimer.Stop(); RequestDetails(); };
        SizeChanged += (_, _) => Relayout(keepAnchor: true);
        Loaded += (_, _) => { Dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; Relayout(false); };
        CompositionTarget.Rendering += OnFrame;

        InitInput();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        Dpi = newDpi.DpiScaleX;
        Relayout(true);
    }

    // ------------------------------------------------------------------ session

    public void Attach(DocSession s)
    {
        if (_s != null)
        {
            _s.StructureChanged -= OnStructure;
            _s.PageVisualChanged -= OnPageVisual;
            _s.AnnotationsChanged -= OnAnnots;
        }
        _s = s;
        ApplyDarkPages();
        ClearViews();
        ClearInteraction();
        _currentPage = -1;
        if (s != null)
        {
            s.StructureChanged += OnStructure;
            s.PageVisualChanged += OnPageVisual;
            s.AnnotationsChanged += OnAnnots;
            _sv.ScrollToHome();
        }
        Relayout(false);
    }

    void OnStructure()
    {
        ClearInteraction();
        Relayout(true);
    }

    void OnPageVisual(PageModel p)
    {
        if (_views.TryGetValue(p, out var v))
        {
            v.ClearDetail();
            RequestRender(v, true);
            _detailTimer.Stop(); _detailTimer.Start();
        }
    }

    void OnAnnots(PageModel p)
    {
        if (_views.TryGetValue(p, out var v)) v.Layer.InvalidateVisual();
    }

    void ClearViews()
    {
        foreach (var v in _views.Values) { v.Attached = false; _host.Children.Remove(v); _pool.Push(v); }
        _views.Clear();
    }

    // ------------------------------------------------------------------ layout

    double Scale => _zoom * 96.0 / 72.0;
    double Snap(double v) => Math.Round(v * Dpi) / Dpi;

    public PageXform Xform(PageModel p) => new(p.Geom, Scale);

    double ComputeZoom(ZoomMode mode)
    {
        if (_s == null || _s.Pages.Count == 0) return 1;
        double vw = Math.Max(100, ViewportWidth() - 2 * Margin_), vh = Math.Max(100, _sv.ActualHeight - 2 * Margin_);
        var cur = _s.Pages[Math.Clamp(CurrentPageIndex, 0, _s.Pages.Count - 1)].Geom;
        double maxW = _mode == DisplayMode.TwoPages
            ? Enumerable.Range(0, _s.Pages.Count).Max(i => SpreadWidth(i))
            : _s.Pages.Max(p => p.Geom.DisplayW);
        double fitW = vw / (maxW * 96 / 72);
        double fitP = Math.Min(fitW, vh / (cur.DisplayH * 96 / 72));
        return mode switch
        {
            ZoomMode.FitWidth => fitW,
            ZoomMode.FitPage => fitP,
            ZoomMode.Auto => Math.Min(fitW, 1.25),
            _ => _zoom
        };
    }

    double SpreadWidth(int i)
    {
        if (i == 0) return _s.Pages[0].Geom.DisplayW;
        int a = i % 2 == 1 ? i : i - 1;
        double w = _s.Pages[a].Geom.DisplayW;
        if (a + 1 < _s.Pages.Count) w += _s.Pages[a + 1].Geom.DisplayW + Gap * 72 / 96 / Math.Max(0.1, _zoom);
        return w;
    }

    double ViewportWidth() => _sv.ViewportWidth > 0 ? _sv.ViewportWidth : _sv.ActualWidth;

    /// <summary>Recomputes page rectangles. With keepAnchor the content under the anchor stays put.</summary>
    public void Relayout(bool keepAnchor, Point? anchor = null)
    {
        (int page, double fx, double fy)? before = null;
        Point a = anchor ?? new Point(ViewportWidth() / 2, 0);
        if (keepAnchor && _rects.Count > 0) before = LocateViewport(a);

        if (_zoomMode != ZoomMode.Fixed) _zoom = Math.Clamp(ComputeZoom(_zoomMode), MinZoom, MaxZoom);
        _rects.Clear();
        double s = Scale, vw = ViewportWidth();
        if (_s != null && _s.Pages.Count > 0)
        {
            var sizes = _s.Pages.Select(p => new Size(Snap(p.Geom.DisplayW * s), Snap(p.Geom.DisplayH * s))).ToList();
            double contentW = 0, y = Margin_;
            switch (_mode)
            {
                case DisplayMode.Continuous:
                    contentW = sizes.Max(z => z.Width) + 2 * Margin_;
                    foreach (var z in sizes) { _rects.Add(new Rect(0, y, z.Width, z.Height)); y += z.Height + Gap; }
                    break;
                case DisplayMode.SinglePage:
                    _singleIndex = Math.Clamp(_singleIndex, 0, sizes.Count - 1);
                    contentW = sizes[_singleIndex].Width + 2 * Margin_;
                    for (int i = 0; i < sizes.Count; i++)
                        _rects.Add(i == _singleIndex ? new Rect(0, y, sizes[i].Width, sizes[i].Height) : Rect.Empty);
                    y += sizes[_singleIndex].Height + Gap;
                    break;
                case DisplayMode.TwoPages:
                    for (int i = 0; i < sizes.Count; i++) _rects.Add(Rect.Empty);
                    for (int i = 0; i < sizes.Count;)
                    {
                        int n = i == 0 ? 1 : Math.Min(2, sizes.Count - i);
                        double rowW = sizes[i].Width + (n == 2 ? Gap + sizes[i + 1].Width : 0);
                        double rowH = Math.Max(sizes[i].Height, n == 2 ? sizes[i + 1].Height : 0);
                        contentW = Math.Max(contentW, rowW + 2 * Margin_);
                        _rects[i] = new Rect(-rowW / 2, y, sizes[i].Width, sizes[i].Height);
                        if (n == 2) _rects[i + 1] = new Rect(-rowW / 2 + sizes[i].Width + Gap, y, sizes[i + 1].Width, sizes[i + 1].Height);
                        y += rowH + Gap;
                        i += n;
                    }
                    break;
            }
            double hostW = Math.Max(vw, contentW);
            for (int i = 0; i < _rects.Count; i++)
            {
                if (_rects[i].IsEmpty) continue;
                var r = _rects[i];
                double x = _mode == DisplayMode.TwoPages ? hostW / 2 + r.X : (hostW - r.Width) / 2;
                _rects[i] = new Rect(Snap(x), Snap(r.Y), r.Width, r.Height);
            }
            _host.Width = hostW;
            _host.Height = y - Gap + Margin_;
        }
        else
        {
            _host.Width = 0; _host.Height = 0;
        }

        if (before is { } b && b.page < _rects.Count && !_rects[b.page].IsEmpty)
        {
            var r = _rects[b.page];
            double nx = r.X + b.fx * r.Width - a.X, ny = r.Y + b.fy * r.Height - a.Y;
            _host.UpdateLayout();
            _sv.ScrollToHorizontalOffset(Math.Max(0, nx));
            _sv.ScrollToVerticalOffset(Math.Max(0, ny));
            _scrollTarget = new Vector(_sv.HorizontalOffset, _sv.VerticalOffset);
        }
        foreach (var (p, v) in _views)
        {
            int i = _s?.Pages.IndexOf(p) ?? -1;
            if (i >= 0 && i < _rects.Count && !_rects[i].IsEmpty) Place(v, _rects[i]);
        }
        UpdateVisible();
        RepositionEditor();
        ZoomChanged?.Invoke();
    }

    (int page, double fx, double fy)? LocateViewport(Point viewportPoint)
    {
        var doc = new Point(viewportPoint.X + _sv.HorizontalOffset, viewportPoint.Y + _sv.VerticalOffset);
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < _rects.Count; i++)
        {
            var r = _rects[i];
            if (r.IsEmpty) continue;
            double dy = doc.Y < r.Top ? r.Top - doc.Y : doc.Y > r.Bottom ? doc.Y - r.Bottom : 0;
            double dx = doc.X < r.Left ? r.Left - doc.X : doc.X > r.Right ? doc.X - r.Right : 0;
            double d = dy * 4 + dx;
            if (d < bestD) { bestD = d; best = i; }
            if (r.Top > doc.Y + 4000) break;
        }
        if (best < 0) return null;
        var rr = _rects[best];
        return (best, (doc.X - rr.X) / rr.Width, (doc.Y - rr.Y) / rr.Height);
    }

    void Place(PageView v, Rect r)
    {
        Canvas.SetLeft(v, r.X);
        Canvas.SetTop(v, r.Y);
        v.Width = r.Width;
        v.Height = r.Height;
    }

    public Rect PageRect(int i) => i >= 0 && i < _rects.Count ? _rects[i] : Rect.Empty;

    /// <summary>Viewport coordinates of a page's top-left corner.</summary>
    public Point PageOrigin(PageModel p)
    {
        int i = _s.Pages.IndexOf(p);
        var r = PageRect(i);
        return new Point(r.X - _sv.HorizontalOffset, r.Y - _sv.VerticalOffset);
    }

    // ------------------------------------------------------------------ visibility & rendering

    void UpdateVisible()
    {
        if (_s == null) return;
        double top = _sv.VerticalOffset, h = Math.Max(1, _sv.ActualHeight);
        double lo = top - h * 0.6, hi = top + h * 1.6;
        var keep = new HashSet<PageModel>();
        int bestPage = -1; double bestVis = -1;
        for (int i = 0; i < _rects.Count && i < _s.Pages.Count; i++)
        {
            var r = _rects[i];
            if (r.IsEmpty || r.Bottom < lo) continue;
            if (r.Top > hi) break;
            var p = _s.Pages[i];
            keep.Add(p);
            double vis = Math.Min(r.Bottom, top + h) - Math.Max(r.Top, top);
            if (vis > bestVis + 0.5) { bestVis = vis; bestPage = i; }
            if (!_views.TryGetValue(p, out var v))
            {
                v = _pool.Count > 0 ? _pool.Pop() : new PageView(this);
                v.Bind(p);
                _views[p] = v;
                _host.Children.Insert(0, v);
                Place(v, r);
                _ = PrefetchText(p);
            }
            if (!_zooming) RequestRender(v, false);
        }
        foreach (var p in _views.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            var v = _views[p];
            v.Attached = false;
            v.Gen++;
            _views.Remove(p);
            _host.Children.Remove(v);
            if (_pool.Count < 12) _pool.Push(v);
        }
        if (_mode == DisplayMode.SinglePage) bestPage = _singleIndex;
        if (bestPage >= 0 && bestPage != _currentPage)
        {
            _currentPage = bestPage;
            CurrentPageChanged?.Invoke(bestPage);
        }
    }

    async Task PrefetchText(PageModel p)
    {
        try
        {
            await Task.Delay(60);
            if (_views.ContainsKey(p)) { await _s.TextAsync(p); await _s.InteractiveAsync(p); }
        }
        catch { }
    }

    (int w, int h, bool capped) BaseTarget(PageView v)
    {
        int w = Math.Max(1, (int)Math.Round(v.Width * Dpi)), h = Math.Max(1, (int)Math.Round(v.Height * Dpi));
        long area = (long)w * h;
        if (area <= MaxBasePixels) return (w, h, false);
        double k = Math.Sqrt((double)MaxBasePixels / area);
        return (Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)), true);
    }

    void RequestRender(PageView v, bool force)
    {
        var p = v.Page;
        var (w, h, _) = BaseTarget(v);
        bool have = v.BasePxW == w && v.BasePxH == h && v.BaseVersion == p.Version;
        bool pending = v.WantPxW == w && v.WantPxH == h && v.WantVersion == p.Version;
        if (!force && (have || pending)) return;
        v.WantPxW = w; v.WantPxH = h; v.WantVersion = p.Version;
        int gen = ++v.Gen;
        int version = p.Version;
        var s = _s;
        _ = RenderBase(s, v, p, w, h, gen, version, s.DarkPages);
    }

    async Task RenderBase(DocSession s, PageView v, PageModel p, int w, int h, int gen, int version, bool dark)
    {
        try
        {
            var res = await s.Run(d =>
            {
                var g = d.Geometry(p.Id);
                // The real size may differ from the quick estimate; render at the true aspect.
                return (Geom: g, Px: d.Render(p.Id, w, h, 0, 0, w, h, false, dark));
            }, PdfWorker.High, () => v.Gen == gen && v.Attached);
            using var _ = new PixelLease(res.Px);
            if (s != _s) return;
            if (!p.GeomExact || p.Geom != res.Geom)
            {
                bool changed = Math.Abs(p.Geom.DisplayW - res.Geom.DisplayW) > 0.01 || Math.Abs(p.Geom.DisplayH - res.Geom.DisplayH) > 0.01;
                p.Geom = res.Geom; p.GeomExact = true;
                if (changed) { _relayoutSoon.Stop(); _relayoutSoon.Start(); }
                v.Layer.InvalidateVisual();
            }
            if (v.Gen != gen || v.Page != p || !v.Attached) return;
            var bmp = BitmapSource.Create(w, h, 96 * Dpi, 96 * Dpi, PixelFormats.Bgra32, null, res.Px.Pixels, res.Px.Stride);
            bmp.Freeze();
            v.SetBase(bmp, w, h, !BaseTarget(v).capped);
            v.BaseVersion = version;
            if (p.ThumbVersion != version) MakeThumbFrom(p, bmp, version);
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException) { }
    }

    readonly DispatcherTimer _relayoutSoon = new() { Interval = TimeSpan.FromMilliseconds(30) };

    /// <summary>Re-uses a fresh page render as its sidebar thumbnail so thumbnails cost nothing extra.</summary>
    static void MakeThumbFrom(PageModel p, BitmapSource bmp, int version)
    {
        double k = 360.0 / Math.Max(bmp.PixelWidth, bmp.PixelHeight);
        if (k >= 1) { p.Thumb = bmp; p.ThumbVersion = version; return; }
        var t = new TransformedBitmap(bmp, new ScaleTransform(k, k));
        var wb = new WriteableBitmap(t);
        wb.Freeze();
        p.Thumb = wb;
        p.ThumbVersion = version;
    }

    /// <summary>Renders only the visible region at full resolution when the whole page would be too large.</summary>
    void RequestDetails()
    {
        if (_s == null) return;
        var viewport = new Rect(_sv.HorizontalOffset, _sv.VerticalOffset, _sv.ViewportWidth, _sv.ViewportHeight);
        foreach (var (p, v) in _views)
        {
            var (_, _, capped) = BaseTarget(v);
            if (!capped) { if (v.Detail.Source != null) v.ClearDetail(); continue; }
            int i = _s.Pages.IndexOf(p);
            var r = PageRect(i);
            var vis = Rect.Intersect(r, viewport);
            if (vis.IsEmpty) { v.ClearDetail(); continue; }
            vis.Inflate(160, 160);
            vis = Rect.Intersect(vis, r);
            int fullW = (int)Math.Round(r.Width * Dpi), fullH = (int)Math.Round(r.Height * Dpi);
            var tile = new Int32Rect((int)((vis.X - r.X) * Dpi), (int)((vis.Y - r.Y) * Dpi), (int)(vis.Width * Dpi), (int)(vis.Height * Dpi));
            if (tile.Width <= 0 || tile.Height <= 0) continue;
            if (v.DetailRect.Equals(tile) && v.DetailFullW == fullW && v.Detail.Source != null) continue;
            int gen = ++v.DetailGen;
            var s = _s;
            _ = RenderDetail(s, v, p, fullW, fullH, tile, gen, s.DarkPages);
        }
    }

    async Task RenderDetail(DocSession s, PageView v, PageModel p, int fullW, int fullH, Int32Rect tile, int gen, bool dark)
    {
        try
        {
            var px = await s.Run(d => d.Render(p.Id, fullW, fullH, tile.X, tile.Y, tile.Width, tile.Height, false, dark), PdfWorker.High, () => v.DetailGen == gen && v.Attached);
            using var _ = new PixelLease(px);
            if (v.DetailGen != gen || v.Page != p || !v.Attached) return;
            var bmp = BitmapSource.Create(tile.Width, tile.Height, 96 * Dpi, 96 * Dpi, PixelFormats.Bgra32, null, px.Pixels, px.Stride);
            bmp.Freeze();
            v.DetailRect = tile; v.DetailFullW = fullW; v.DetailFullH = fullH;
            v.ShowDetail(bmp, tile, Dpi);
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException) { }
    }

    readonly struct PixelLease : IDisposable
    {
        readonly RenderResult _r;
        public PixelLease(RenderResult r) { _r = r; }
        public void Dispose() { if (_r?.Pixels != null) ArrayPool<byte>.Shared.Return(_r.Pixels); }
    }

    // ------------------------------------------------------------------ zoom

    public void SetZoom(double z, Point? anchor = null)
    {
        z = Math.Clamp(z, MinZoom, MaxZoom);
        if (Math.Abs(z - _zoom) < 1e-4 && _zoomMode == ZoomMode.Fixed) return;
        _zoomMode = ZoomMode.Fixed;
        _zoom = z;
        _zooming = true;
        foreach (var v in _views.Values) v.ClearDetail();
        Relayout(true, anchor ?? new Point(ViewportWidth() / 2, _sv.ActualHeight / 2));
        ShowHud($"{Math.Round(_zoom * 100)}%");
        _settleTimer.Stop(); _settleTimer.Start();
    }

    public void SetZoomMode(ZoomMode m)
    {
        _zoomMode = m;
        foreach (var v in _views.Values) v.ClearDetail();
        Relayout(true, new Point(ViewportWidth() / 2, 0));
        if (m == ZoomMode.FitPage) GoToPage(CurrentPageIndex, animate: false);
        ShowHud(m switch { ZoomMode.FitWidth => "Zoom to Width", ZoomMode.FitPage => "Zoom to Fit", _ => $"{Math.Round(_zoom * 100)}%" });
    }

    static readonly double[] Steps = { 0.1, 0.125, 0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8, 10, 12, 16 };
    public void ZoomIn() => SetZoom(Steps.FirstOrDefault(s => s > _zoom + 0.005, MaxZoom));
    public void ZoomOut() => SetZoom(Steps.LastOrDefault(s => s < _zoom - 0.005, MinZoom));
    public void ActualSize() => SetZoom(1);

    public void SetMode(DisplayMode m)
    {
        if (_mode == m) return;
        int cur = CurrentPageIndex;
        _mode = m;
        _singleIndex = cur;
        Relayout(false);
        GoToPage(cur, animate: false);
    }

    // ------------------------------------------------------------------ navigation & scrolling

    public void GoToPage(int index, bool animate = true, double? yInPage = null)
    {
        if (_s == null || _s.Pages.Count == 0) return;
        index = Math.Clamp(index, 0, _s.Pages.Count - 1);
        if (_mode == DisplayMode.SinglePage && _singleIndex != index)
        {
            _singleIndex = index;
            Relayout(false);
            _sv.ScrollToVerticalOffset(0);
            _scrollTarget = new Vector(_sv.HorizontalOffset, 0);
            UpdateVisible();
            ShowHud(PageLabel());
            return;
        }
        var r = PageRect(index);
        if (r.IsEmpty) return;
        double y = r.Y - Margin_ + (yInPage ?? 0);
        if (yInPage.HasValue) y = r.Y + yInPage.Value - _sv.ViewportHeight / 3;
        ScrollTo(new Vector(_sv.HorizontalOffset, y), animate);
        ShowHud($"Page {index + 1} of {_s.Pages.Count}");
    }

    /// <summary>Brings a page-space rectangle into view (search results, outline entries).</summary>
    public void Reveal(PageModel p, PRect r)
    {
        int i = _s.Pages.IndexOf(p);
        if (_mode == DisplayMode.SinglePage && i != _singleIndex) GoToPage(i, false);
        var pr = PageRect(i);
        if (pr.IsEmpty) return;
        var vr = Xform(p).ToView(r);
        double cy = pr.Y + vr.Y + vr.Height / 2, cx = pr.X + vr.X + vr.Width / 2;
        double y = _sv.VerticalOffset, x = _sv.HorizontalOffset;
        if (cy < y + 40 || cy > y + _sv.ViewportHeight - 40) y = cy - _sv.ViewportHeight * 0.4;
        if (cx < x + 20 || cx > x + _sv.ViewportWidth - 20) x = cx - _sv.ViewportWidth / 2;
        ScrollTo(new Vector(x, y), true);
    }

    Vector _scrollTarget;
    bool _animating;
    TimeSpan _lastFrame;

    void ScrollTo(Vector target, bool animate)
    {
        target = ClampOffset(target);
        _scrollTarget = target;
        if (!animate)
        {
            _animating = false;
            _sv.ScrollToHorizontalOffset(target.X);
            _sv.ScrollToVerticalOffset(target.Y);
            return;
        }
        _animating = true;
    }

    Vector ClampOffset(Vector v) => new(
        Math.Clamp(v.X, 0, Math.Max(0, _sv.ExtentWidth - _sv.ViewportWidth)),
        Math.Clamp(v.Y, 0, Math.Max(0, _sv.ExtentHeight - _sv.ViewportHeight)));

    /// <summary>Eases toward the scroll target every frame: wheel notches glide instead of jumping.</summary>
    void OnFrame(object sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt = _lastFrame == TimeSpan.Zero ? 1.0 / 60 : Math.Min(0.05, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;
        if (!_animating) return;
        var cur = new Vector(_sv.HorizontalOffset, _sv.VerticalOffset);
        var diff = _scrollTarget - cur;
        if (diff.Length < 0.6)
        {
            _animating = false;
            _sv.ScrollToHorizontalOffset(_scrollTarget.X);
            _sv.ScrollToVerticalOffset(_scrollTarget.Y);
            return;
        }
        double k = 1 - Math.Exp(-dt * 16);
        var next = cur + diff * k;
        _sv.ScrollToHorizontalOffset(next.X);
        _sv.ScrollToVerticalOffset(next.Y);
    }

    public void ScrollBy(double dx, double dy, bool animate)
    {
        var basis = _animating ? _scrollTarget : new Vector(_sv.HorizontalOffset, _sv.VerticalOffset);
        var target = ClampOffset(basis + new Vector(dx, dy));
        if (_mode == DisplayMode.SinglePage && dy != 0 && Math.Abs(target.Y - basis.Y) < 0.5)
        {
            // At the edge of a single page, the wheel turns the page like Preview does.
            if (dy > 0 && _singleIndex < _s.Pages.Count - 1) { GoToPage(_singleIndex + 1); return; }
            if (dy < 0 && _singleIndex > 0) { GoToPage(_singleIndex - 1); _sv.ScrollToEnd(); _scrollTarget = new Vector(_sv.HorizontalOffset, _sv.VerticalOffset); return; }
        }
        ScrollTo(target, animate);
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_s == null) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // Precision touchpads pinch as small Ctrl+wheel deltas, so this zooms smoothly too.
            double factor = Math.Exp(e.Delta / 120.0 * 0.16);
            var at = e.GetPosition(_sv);
            SetZoom(_zoom * factor, at);
            return;
        }
        bool notch = e.Delta % 120 == 0;
        double amount = -e.Delta * (notch ? 1.1 : 1.0);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ScrollBy(amount, 0, notch);
        else ScrollBy(0, amount, notch);
    }

    /// <summary>Horizontal two-finger scrolling (WM_MOUSEHWHEEL), forwarded by the window.</summary>
    public void OnHorizontalWheel(int delta) => ScrollBy(delta, 0, delta % 120 == 0);

    // ------------------------------------------------------------------ HUD

    string PageLabel() => _s == null || _s.Pages.Count == 0 ? "" : $"Page {CurrentPageIndex + 1} of {_s.Pages.Count}";

    public void ShowHud(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _hudText.Text = text;
        Fade(_hud, 1, 120);
        _hudTimer.Stop(); _hudTimer.Start();
    }

    static void Fade(UIElement e, double to, int ms) =>
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase() });

    public FormattedText FormatText(string s, double size, Brush brush) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(TextLayout.Family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), Math.Max(0.5, size), brush, Dpi);
}
