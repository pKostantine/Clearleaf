using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clearleaf.Engine;
using Clearleaf.Model;
using Clearleaf.Services;

namespace Clearleaf.Views;

public enum Tool { Select, RectSelect, Highlight, Ink, Rect, Oval, Line, Arrow, Text, Note, Signature, Redact }

public sealed partial class DocumentView
{
    enum Drag { None, TextSelect, Move, Resize, LineEnd, Create, Ink, Pan, RectSelect, FormPress, LinkPress, Pending }

    Tool _tool = Tool.Select;
    public Tool Tool => _tool;
    public AnnotKind MarkupStyle { get; set; } = AnnotKind.Highlight;
    public SavedSignature PendingSignature { get; set; }

    public event Action ToolChanged;
    public event Action SelectionChanged;

    // Text selection
    PageModel _selPage;
    int _selAnchor = -1, _selActive = -1;
    List<PRect> _selRects = new();
    public bool HasTextSelection => _selPage != null && _selRects.Count > 0;

    // Rectangular selection
    PageModel _rectPage;
    PRect? _rect;
    public bool HasRectSelection => _rectPage != null && _rect.HasValue;

    // Markup selection
    public PageModel SelectedPage { get; private set; }
    public Annotation SelectedAnnot { get; private set; }

    // Search
    readonly Dictionary<PageModel, List<(PRect, bool)>> _search = new();

    // Drag state
    Drag _drag;
    PageModel _dragPage;
    Point _downHost, _downLocal;
    PPoint _downPage;
    int _handle;
    Annotation _orig;
    bool _checkpointed, _moved;
    List<PPoint> _ink;
    Annotation _preview;
    LinkTarget _pressedLink;
    Point _panStartOffset;
    bool _spaceDown;

    // Forms
    PageModel _formFocus;

    // Inline editors
    TextBox _editor;
    Border _noteCard;
    Annotation _editing;
    PageModel _editingPage;
    bool _editingNew;
    string _editingOriginal;
    Annotation _clip;

    void InitInput()
    {
        _host.MouseLeftButtonDown += OnDown;
        _host.MouseMove += OnMove;
        _host.MouseLeftButtonUp += OnUp;
        _host.MouseRightButtonUp += OnRightUp;
        _host.MouseDown += (s, e) => { if (e.ChangedButton == MouseButton.Middle) BeginPan(e); };
        _host.MouseUp += (s, e) => { if (e.ChangedButton == MouseButton.Middle && _drag == Drag.Pan) EndDrag(); };
        _host.LostMouseCapture += (_, _) => { if (_drag != Drag.None && _drag != Drag.Pending) EndDrag(); };
        _relayoutSoon.Tick += (_, _) => { _relayoutSoon.Stop(); Relayout(true); };
    }

    public void SetTool(Tool t)
    {
        CommitEdit();
        _tool = t;
        if (t != Tool.RectSelect) { _rect = null; _rectPage = null; }
        if (t is not (Tool.Select or Tool.Highlight)) ClearTextSelection();
        if (t != Tool.Select) Deselect();
        InvalidateAll();
        Cursor = null;
        ToolChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    void ClearInteraction()
    {
        CommitEdit();
        _drag = Drag.None;
        ClearTextSelection();
        Deselect();
        _rect = null; _rectPage = null;
        _search.Clear();
        _formFocus = null;
    }

    void InvalidateAll()
    {
        foreach (var v in _views.Values) v.Layer.InvalidateVisual();
    }

    void InvalidatePage(PageModel p)
    {
        if (p != null && _views.TryGetValue(p, out var v)) v.Layer.InvalidateVisual();
    }

    // ------------------------------------------------------------------ queries used by MarkupLayer

    public bool IsEditing(Annotation a) => _editing == a && _editor != null;

    public IEnumerable<PRect> TextSelectionRectsFor(PageModel p) => p == _selPage ? _selRects : Enumerable.Empty<PRect>();

    public IEnumerable<(PRect, bool)> SearchRectsFor(PageModel p) =>
        _search.TryGetValue(p, out var l) ? l : Enumerable.Empty<(PRect, bool)>();

    public static Point[] HandlePoints(Rect r) => new[]
    {
        r.TopLeft, new Point(r.X + r.Width / 2, r.Top), r.TopRight, new Point(r.Right, r.Y + r.Height / 2),
        r.BottomRight, new Point(r.X + r.Width / 2, r.Bottom), r.BottomLeft, new Point(r.Left, r.Y + r.Height / 2)
    };

    public void DrawToolPreview(DrawingContext dc, PageModel page, PageXform xf)
    {
        if (_preview != null && _dragPage == page) MarkupLayer.DrawAnnotation(dc, xf, _preview, FormatText, DarkPages);
        if (_drag == Drag.Ink && _dragPage == page && _ink?.Count > 0)
        {
            var a = new Annotation { Kind = AnnotKind.Ink, Color = Settings.Current.StrokeColor, Width = Settings.Current.StrokeWidth, Strokes = new() { _ink } };
            MarkupLayer.DrawAnnotation(dc, xf, a, FormatText, DarkPages);
        }
        if (_rectPage == page && _rect is PRect r)
        {
            var vr = xf.ToView(r);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x22, AccentColor.R, AccentColor.G, AccentColor.B)),
                new Pen(new SolidColorBrush(AccentColor), 1) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) }, vr);
        }
    }

    // ------------------------------------------------------------------ hit testing

    (PageModel Page, Point Local)? PageAtHost(Point host, bool nearest = false)
    {
        if (_s == null) return null;
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < _rects.Count; i++)
        {
            var r = _rects[i];
            if (r.IsEmpty) continue;
            if (r.Contains(host)) { best = i; bestD = 0; break; }
            if (!nearest) continue;
            double dy = host.Y < r.Top ? r.Top - host.Y : host.Y > r.Bottom ? host.Y - r.Bottom : 0;
            double dx = host.X < r.Left ? r.Left - host.X : host.X > r.Right ? host.X - r.Right : 0;
            double d = dx + dy * 2;
            if (d < bestD) { bestD = d; best = i; }
        }
        if (best < 0) return null;
        var rr = _rects[best];
        return (_s.Pages[best], new Point(host.X - rr.X, host.Y - rr.Y));
    }

    Point LocalOn(PageModel p, Point host)
    {
        var r = PageRect(_s.Pages.IndexOf(p));
        return new Point(host.X - r.X, host.Y - r.Y);
    }

    Annotation HitAnnotation(PageModel p, Point local)
    {
        var xf = Xform(p);
        for (int i = p.Annots.Count - 1; i >= 0; i--)
        {
            var a = p.Annots[i];
            if (HitsAnnotation(a, xf, local)) return a;
        }
        return null;
    }

    static bool HitsAnnotation(Annotation a, PageXform xf, Point v)
    {
        const double tol = 5;
        switch (a.Kind)
        {
            case AnnotKind.Highlight or AnnotKind.Underline or AnnotKind.Strikeout:
                return a.Rects.Any(r => xf.ToView(r).Contains(v));
            case AnnotKind.Ink or AnnotKind.Line or AnnotKind.Arrow:
                {
                    double w = Math.Max(tol, xf.Len(a.Width) / 2 + 3);
                    foreach (var s in AnnotWriter.InkStrokes(a))
                        for (int k = 0; k < s.Count; k++)
                        {
                            var p0 = xf.ToView(s[k]);
                            var p1 = k + 1 < s.Count ? xf.ToView(s[k + 1]) : p0;
                            if (SegDist(v, p0, p1) <= w) return true;
                        }
                    return false;
                }
            default:
                {
                    var r = xf.ToView(a.Box);
                    r.Inflate(3, 3);
                    return r.Contains(v);
                }
        }
    }

    static double SegDist(Point p, Point a, Point b)
    {
        var ab = b - a;
        double len2 = ab.LengthSquared;
        if (len2 < 1e-9) return (p - a).Length;
        double t = Math.Clamp(Vector.Multiply(p - a, ab) / len2, 0, 1);
        return (p - (a + ab * t)).Length;
    }

    int HitHandle(PageModel p, Annotation a, Point local)
    {
        var xf = Xform(p);
        if (a.IsLine)
        {
            if ((xf.ToView(a.P1) - local).Length < 8) return 100;
            if ((xf.ToView(a.P2) - local).Length < 8) return 101;
            return -1;
        }
        if (!a.IsBoxed || a.Kind == AnnotKind.Note) return -1;
        var r = xf.ToView(a.Bounds());
        r.Inflate(2, 2);
        var hs = HandlePoints(r);
        for (int i = 0; i < hs.Length; i++) if ((hs[i] - local).Length < 8) return i;
        return -1;
    }

    static int CharAt(TextInfo ti, PPoint p, bool nearest)
    {
        if (ti == null) return -1;
        int best = -1; double bestScore = double.MaxValue;
        for (int i = 0; i < ti.Boxes.Length; i++)
        {
            var b = ti.Boxes[i];
            if (b.W <= 0) continue;
            if (b.Inflate(0.8).Contains(p)) return i;
            if (!nearest) continue;
            double dy = p.Y < b.B ? b.B - p.Y : p.Y > b.T ? p.Y - b.T : 0;
            double dx = p.X < b.L ? b.L - p.X : p.X > b.R ? p.X - b.R : 0;
            double s = dy * 3 + dx;
            if (s < bestScore) { bestScore = s; best = i; }
        }
        return best;
    }

    /// <summary>Joins per-character boxes into one rectangle per line, the shape of a text selection.</summary>
    public static List<PRect> MergeRects(TextInfo ti, int start, int end)
    {
        var res = new List<PRect>();
        if (ti == null) return res;
        PRect? cur = null;
        for (int i = Math.Max(0, start); i <= end && i < ti.Boxes.Length; i++)
        {
            var b = ti.Boxes[i];
            if (b.W <= 0) continue;
            if (cur is PRect c)
            {
                double overlap = Math.Min(c.T, b.T) - Math.Max(c.B, b.B);
                if (overlap > 0.5 * Math.Min(c.H, b.H) && b.L > c.L - 2) { cur = c.Union(b); continue; }
                res.Add(c);
            }
            cur = b;
        }
        if (cur is PRect last) res.Add(last);
        return res;
    }

    // ------------------------------------------------------------------ mouse

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(this);
        if (_s == null) return;
        var host = e.GetPosition(_host);
        if (_editor != null && !IsInside(e.OriginalSource as DependencyObject, _editor) && !IsInside(e.OriginalSource as DependencyObject, _noteCard))
        {
            CommitEdit();
        }
        else if (_editor != null) return;

        if (_spaceDown) { BeginPan(e); return; }
        var hit = PageAtHost(host);
        if (hit == null)
        {
            ClearTextSelection(); Deselect(); KillFormFocus();
            if (_tool == Tool.RectSelect) { _rect = null; _rectPage = null; InvalidateAll(); SelectionChanged?.Invoke(); }
            return;
        }
        var (page, local) = hit.Value;
        var xf = Xform(page);
        var pp = xf.FromView(local);
        _downHost = host; _downLocal = local; _downPage = pp; _dragPage = page;
        _moved = false; _checkpointed = false;

        switch (_tool)
        {
            case Tool.Select or Tool.Highlight:
                {
                    if (SelectedAnnot != null && SelectedPage == page)
                    {
                        int h = HitHandle(page, SelectedAnnot, local);
                        if (h >= 0)
                        {
                            _handle = h; _orig = SelectedAnnot.Clone();
                            StartDrag(h >= 100 ? Drag.LineEnd : Drag.Resize);
                            return;
                        }
                    }
                    var a = HitAnnotation(page, local);
                    if (a != null)
                    {
                        Select(page, a);
                        if (e.ClickCount == 2 && a.Kind == AnnotKind.TextBox) { BeginEdit(page, a, false); return; }
                        if (!a.IsTextMarkup) { _orig = a.Clone(); StartDrag(Drag.Move); }
                        return;
                    }
                    Deselect();
                    if (_tool == Tool.Select && page.Interactive?.Fields.Any(f => f.Contains(pp)) == true)
                    {
                        _formFocus = page;
                        ClearTextSelection();
                        _ = _s.Run(d => d.FormMouse(page.Id, 1, pp.X, pp.Y, Mods()), PdfWorker.High);
                        StartDrag(Drag.FormPress);
                        return;
                    }
                    KillFormFocus();
                    var link = page.Interactive?.Links.FirstOrDefault(l => l.Rect.Contains(pp));
                    if (_tool == Tool.Select && link?.Target != null)
                    {
                        _pressedLink = link.Value.Target;
                        StartDrag(Drag.LinkPress);
                        return;
                    }
                    var ti = page.Text;
                    int ci = CharAt(ti, pp, false);
                    if (e.ClickCount >= 2 && ci >= 0)
                    {
                        var (s0, s1) = e.ClickCount == 2 ? WordAt(ti.Text, ci) : LineAt(ti.Text, ci);
                        SetTextSelection(page, s0, s1);
                        if (_tool == Tool.Highlight) CommitMarkupFromSelection();
                        return;
                    }
                    ClearTextSelection();
                    _selPage = page;
                    _selAnchor = ci >= 0 ? ci : CharAt(ti, pp, true);
                    _selActive = _selAnchor;
                    StartDrag(Drag.TextSelect);
                    if (ti == null) _ = EnsureText(page);
                    return;
                }
            case Tool.RectSelect:
                _rectPage = page; _rect = new PRect(pp.X, pp.Y, pp.X, pp.Y);
                StartDrag(Drag.RectSelect);
                return;
            case Tool.Ink:
                _ink = new List<PPoint> { pp };
                StartDrag(Drag.Ink);
                return;
            case Tool.Rect or Tool.Oval or Tool.Line or Tool.Arrow or Tool.Redact:
                _preview = NewShape(pp, pp);
                StartDrag(Drag.Create);
                return;
            case Tool.Text:
                CreateTextBox(page, local);
                return;
            case Tool.Note:
                CreateNote(page, local);
                return;
            case Tool.Signature:
                PlaceSignature(page, local);
                return;
        }
    }

    async Task EnsureText(PageModel p)
    {
        await _s.TextAsync(p);
        if (_drag == Drag.TextSelect && _selPage == p && _selAnchor < 0) _selAnchor = CharAt(p.Text, _downPage, true);
    }

    static bool IsInside(DependencyObject d, DependencyObject container)
    {
        while (d != null && container != null)
        {
            if (d == container) return true;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    void StartDrag(Drag d)
    {
        _drag = d;
        _host.CaptureMouse();
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (_s == null) return;
        var host = e.GetPosition(_host);
        if (_drag == Drag.None) { UpdateHover(host); return; }
        if (_drag == Drag.Pan)
        {
            var d = e.GetPosition(this) - _panAnchor;
            _sv.ScrollToHorizontalOffset(_panStartOffset.X - d.X);
            _sv.ScrollToVerticalOffset(_panStartOffset.Y - d.Y);
            _scrollTarget = new Vector(_sv.HorizontalOffset, _sv.VerticalOffset);
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
        if (!_moved && (host - _downHost).Length < 3) return;
        _moved = true;
        AutoScroll(e.GetPosition(_sv));

        var page = _dragPage;
        var local = LocalOn(page, host);
        var xf = Xform(page);
        var pp = xf.FromView(local);

        switch (_drag)
        {
            case Drag.TextSelect:
                {
                    if (page.Text == null || _selAnchor < 0) return;
                    int ci = CharAt(page.Text, pp, true);
                    if (ci < 0) return;
                    _selActive = ci;
                    _selRects = MergeRects(page.Text, Math.Min(_selAnchor, _selActive), Math.Max(_selAnchor, _selActive));
                    InvalidatePage(page);
                    break;
                }
            case Drag.Move:
                {
                    EnsureCheckpoint("Move " + SelectedAnnot.Describe());
                    var cur = _orig.Clone();
                    cur.Translate(pp.X - _downPage.X, pp.Y - _downPage.Y);
                    CopyGeometry(cur, SelectedAnnot);
                    InvalidatePage(page);
                    RepositionEditor();
                    break;
                }
            case Drag.Resize:
                {
                    EnsureCheckpoint("Resize " + SelectedAnnot.Describe());
                    var r0 = xf.ToView(_orig.Box);
                    var d = local - _downLocal;
                    double l = r0.Left, t = r0.Top, r = r0.Right, b = r0.Bottom;
                    if (_handle is 0 or 6 or 7) l += d.X;
                    if (_handle is 2 or 3 or 4) r += d.X;
                    if (_handle is 0 or 1 or 2) t += d.Y;
                    if (_handle is 4 or 5 or 6) b += d.Y;
                    var nr = new Rect(new Point(l, t), new Point(r, b));
                    if (nr.Width < 6) nr.Width = 6;
                    if (nr.Height < 6) nr.Height = 6;
                    if (SelectedAnnot.Kind == AnnotKind.Signature && _handle % 2 == 0 && r0.Width > 0)
                    {
                        double aspect = r0.Height / r0.Width;
                        double nh = nr.Width * aspect;
                        nr = _handle is 0 or 2 ? new Rect(nr.X, nr.Bottom - nh, nr.Width, nh) : new Rect(nr.X, nr.Y, nr.Width, nh);
                    }
                    SelectedAnnot.Strokes = _orig.Clone().Strokes;
                    SelectedAnnot.Box = _orig.Box;
                    SelectedAnnot.SetBox(xf.FromView(nr));
                    if (SelectedAnnot.Kind == AnnotKind.TextBox) FitTextBox(page, SelectedAnnot);
                    InvalidatePage(page);
                    break;
                }
            case Drag.LineEnd:
                {
                    EnsureCheckpoint("Edit " + SelectedAnnot.Describe());
                    var q = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Constrain(_handle == 100 ? SelectedAnnot.P2 : SelectedAnnot.P1, pp) : pp;
                    if (_handle == 100) SelectedAnnot.P1 = q; else SelectedAnnot.P2 = q;
                    InvalidatePage(page);
                    break;
                }
            case Drag.Create:
                {
                    var end = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Constrain(_downPage, pp, _tool is Tool.Rect or Tool.Oval or Tool.Redact) : pp;
                    _preview = NewShape(_downPage, end);
                    InvalidatePage(page);
                    break;
                }
            case Drag.Ink:
                {
                    var last = xf.ToView(_ink[^1]);
                    if ((last - local).Length >= 1.2) { _ink.Add(pp); InvalidatePage(page); }
                    break;
                }
            case Drag.RectSelect:
                _rect = PRect.FromPoints(_downPage, pp);
                InvalidatePage(page);
                SelectionChanged?.Invoke();
                break;
            case Drag.FormPress:
                _ = _s.Run(d => d.FormMouse(page.Id, 0, pp.X, pp.Y, Mods()), PdfWorker.High);
                break;
        }
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_s == null || _drag == Drag.None) return;
        var page = _dragPage;
        var host = e.GetPosition(_host);
        var xf = Xform(page);
        var pp = xf.FromView(LocalOn(page, host));
        var d = _drag;
        EndDrag();
        switch (d)
        {
            case Drag.TextSelect:
                if (!_moved) { ClearTextSelection(); break; }
                SelectionChanged?.Invoke();
                if (_tool == Tool.Highlight && HasTextSelection) CommitMarkupFromSelection();
                break;
            case Drag.Ink:
                if (_ink.Count >= 1)
                {
                    var pts = Smooth(_ink);
                    var a = new Annotation { Kind = AnnotKind.Ink, Color = Settings.Current.StrokeColor, Width = Settings.Current.StrokeWidth, Strokes = new() { pts } };
                    _s.AddAnnotation(page, a, "Draw");
                }
                _ink = null;
                InvalidatePage(page);
                break;
            case Drag.Create:
                {
                    var a = _preview;
                    _preview = null;
                    if (!_moved)
                    {
                        if (_tool == Tool.Redact) { InvalidatePage(page); break; }
                        a = NewShape(_downPage, _downPage);
                        if (a.IsLine) a.P2 = xf.FromView(_downLocal + new Vector(xf.Len(110), 0));
                        else a.Box = xf.FromView(new Rect(_downLocal, new Size(xf.Len(110), xf.Len(70))));
                    }
                    _s.AddAnnotation(page, a);
                    if (_tool != Tool.Redact) { SetTool(Tool.Select); Select(page, a); }
                    InvalidatePage(page);
                    break;
                }
            case Drag.RectSelect:
                if (!_moved) { _rect = null; _rectPage = null; }
                InvalidatePage(page);
                SelectionChanged?.Invoke();
                break;
            case Drag.FormPress:
                _ = FormUp(page, pp);
                break;
            case Drag.LinkPress:
                if (!_moved) FollowLink(_pressedLink);
                break;
            case Drag.Move or Drag.Resize or Drag.LineEnd:
                if (_checkpointed) _s.NotifyAnnotations(page);
                else if (d == Drag.Move && SelectedAnnot?.Kind == AnnotKind.Note) BeginEdit(page, SelectedAnnot, false);
                break;
        }
        _checkpointed = false;
    }

    async Task FormUp(PageModel page, PPoint pp)
    {
        await _s.Run(d => d.FormMouse(page.Id, 2, pp.X, pp.Y, Mods()), PdfWorker.High);
    }

    void EndDrag()
    {
        _drag = Drag.None;
        if (_host.IsMouseCaptured) _host.ReleaseMouseCapture();
    }

    void EnsureCheckpoint(string name)
    {
        if (_checkpointed) return;
        // The model already holds the pre-drag state; snapshot it before the first change lands.
        var live = SelectedAnnot.Clone();
        CopyGeometry(_orig, SelectedAnnot);
        _s.Checkpoint(name);
        CopyGeometry(live, SelectedAnnot);
        _checkpointed = true;
    }

    static void CopyGeometry(Annotation from, Annotation to)
    {
        to.Rects = from.Clone().Rects;
        to.Strokes = from.Clone().Strokes;
        to.Box = from.Box; to.P1 = from.P1; to.P2 = from.P2;
    }

    static PPoint Constrain(PPoint anchor, PPoint p, bool square = false)
    {
        double dx = p.X - anchor.X, dy = p.Y - anchor.Y;
        if (square)
        {
            double m = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new PPoint(anchor.X + Math.Sign(dx) * m, anchor.Y + Math.Sign(dy) * m);
        }
        double ang = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
        double len = Math.Sqrt(dx * dx + dy * dy);
        return new PPoint(anchor.X + len * Math.Cos(ang), anchor.Y + len * Math.Sin(ang));
    }

    void AutoScroll(Point inViewport)
    {
        const double edge = 28;
        double dy = inViewport.Y < edge ? inViewport.Y - edge : inViewport.Y > _sv.ViewportHeight - edge ? inViewport.Y - (_sv.ViewportHeight - edge) : 0;
        double dx = inViewport.X < edge ? inViewport.X - edge : inViewport.X > _sv.ViewportWidth - edge ? inViewport.X - (_sv.ViewportWidth - edge) : 0;
        if (dx != 0 || dy != 0) ScrollBy(dx * 0.6, dy * 0.6, false);
    }

    Point _panAnchor;
    void BeginPan(MouseButtonEventArgs e)
    {
        _panAnchor = e.GetPosition(this);
        _panStartOffset = new Point(_sv.HorizontalOffset, _sv.VerticalOffset);
        _animating = false;
        Cursor = Cursors.ScrollAll;
        StartDrag(Drag.Pan);
        e.Handled = true;
    }

    void UpdateHover(Point host)
    {
        if (_spaceDown) { Cursor = Cursors.Hand; return; }
        var hit = PageAtHost(host);
        if (hit == null) { Cursor = null; return; }
        var (page, local) = hit.Value;
        var pp = Xform(page).FromView(local);
        Cursor c = null;
        switch (_tool)
        {
            case Tool.Select or Tool.Highlight:
                if (SelectedAnnot != null && SelectedPage == page)
                {
                    int h = HitHandle(page, SelectedAnnot, local);
                    if (h >= 100) c = Cursors.Cross;
                    else if (h >= 0) c = h is 0 or 4 ? Cursors.SizeNWSE : h is 2 or 6 ? Cursors.SizeNESW : h is 1 or 5 ? Cursors.SizeNS : Cursors.SizeWE;
                }
                if (c == null)
                {
                    var a = HitAnnotation(page, local);
                    if (a != null) c = a.IsTextMarkup ? Cursors.Arrow : a.Kind == AnnotKind.TextBox ? Cursors.SizeAll : Cursors.Hand;
                }
                if (c == null && _tool == Tool.Select && page.Interactive is { } ia)
                {
                    if (ia.Fields.Any(f => f.Contains(pp))) c = Cursors.Hand;
                    else if (ia.Links.Any(l => l.Rect.Contains(pp))) c = Cursors.Hand;
                }
                if (c == null && CharAt(page.Text, pp, false) >= 0) c = Cursors.IBeam;
                if (c == null && _tool == Tool.Highlight) c = Cursors.IBeam;
                break;
            case Tool.Ink or Tool.Rect or Tool.Oval or Tool.Line or Tool.Arrow or Tool.Redact or Tool.RectSelect:
                c = Cursors.Cross; break;
            case Tool.Text: c = Cursors.IBeam; break;
            case Tool.Note or Tool.Signature: c = Cursors.Hand; break;
        }
        Cursor = c;
    }

    static int Mods()
    {
        int m = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) m |= 1;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) m |= 2;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) m |= 4;
        return m;
    }

    void FollowLink(LinkTarget t)
    {
        if (t == null) return;
        if (t.PageIndex >= 0) { GoToPage(t.PageIndex); return; }
        if (t.Uri != null && (t.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || t.Uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
        {
            try { Process.Start(new ProcessStartInfo(t.Uri) { UseShellExecute = true }); } catch { }
        }
    }

    // ------------------------------------------------------------------ selection

    void Select(PageModel p, Annotation a)
    {
        var old = SelectedPage;
        SelectedPage = p; SelectedAnnot = a;
        ClearTextSelection();
        InvalidatePage(old);
        InvalidatePage(p);
        SelectionChanged?.Invoke();
    }

    public void Deselect()
    {
        if (SelectedAnnot == null) return;
        var old = SelectedPage;
        SelectedPage = null; SelectedAnnot = null;
        InvalidatePage(old);
        SelectionChanged?.Invoke();
    }

    void ClearTextSelection()
    {
        if (_selPage == null && _selRects.Count == 0) return;
        var p = _selPage;
        _selPage = null; _selAnchor = _selActive = -1; _selRects = new();
        InvalidatePage(p);
        SelectionChanged?.Invoke();
    }

    void SetTextSelection(PageModel p, int s0, int s1)
    {
        ClearTextSelection();
        _selPage = p; _selAnchor = s0; _selActive = s1;
        _selRects = MergeRects(p.Text, s0, s1);
        InvalidatePage(p);
        SelectionChanged?.Invoke();
    }

    static (int, int) WordAt(string text, int i)
    {
        static bool W(char c) => char.IsLetterOrDigit(c) || c is '_' or '\'' or '’';
        if (i >= text.Length || !W(text[i])) return (i, i);
        int s = i, e = i;
        while (s > 0 && W(text[s - 1])) s--;
        while (e < text.Length - 1 && W(text[e + 1])) e++;
        return (s, e);
    }

    static (int, int) LineAt(string text, int i)
    {
        int s = i, e = i;
        while (s > 0 && text[s - 1] != '\n' && text[s - 1] != '\r') s--;
        while (e < text.Length - 1 && text[e + 1] != '\r' && text[e + 1] != '\n') e++;
        return (s, e);
    }

    public string SelectedText
    {
        get
        {
            if (!HasTextSelection || _selPage.Text == null) return "";
            int s = Math.Min(_selAnchor, _selActive), e = Math.Max(_selAnchor, _selActive);
            s = Math.Clamp(s, 0, _selPage.Text.Text.Length); e = Math.Clamp(e, 0, _selPage.Text.Text.Length - 1);
            return e < s ? "" : _selPage.Text.Text.Substring(s, e - s + 1).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine);
        }
    }

    public async Task SelectAllAsync()
    {
        if (_s == null || _s.Pages.Count == 0) return;
        var p = _s.Pages[CurrentPageIndex];
        var ti = await _s.TextAsync(p);
        if (ti.Boxes.Length > 0) SetTextSelection(p, 0, ti.Boxes.Length - 1);
    }

    /// <summary>Turns the current text selection into a highlight, underline or strikethrough.</summary>
    public void CommitMarkupFromSelection(AnnotKind? kind = null)
    {
        if (!HasTextSelection) return;
        var k = kind ?? MarkupStyle;
        var color = k == AnnotKind.Highlight ? Settings.Current.HighlightColor : k == AnnotKind.Underline ? 0xFF0A84FFu : 0xFFFF3B30u;
        var a = new Annotation { Kind = k, Color = color, Rects = _selRects.Select(r => r).ToList(), Text = SelectedText };
        var p = _selPage;
        ClearTextSelection();
        _s.AddAnnotation(p, a);
    }

    public void AddNoteAtSelection()
    {
        if (HasTextSelection)
        {
            var p = _selPage;
            var r = _selRects[0];
            var xf = Xform(p);
            var v = xf.ToView(new PPoint(r.R, r.T));
            ClearTextSelection();
            CreateNote(p, new Point(v.X + 4, v.Y - xf.Len(Annotation.NoteSize)));
        }
        else if (_s?.Pages.Count > 0)
        {
            var p = _s.Pages[CurrentPageIndex];
            CreateNote(p, new Point(24, 24));
        }
    }

    // ------------------------------------------------------------------ creating markups

    Annotation NewShape(PPoint a, PPoint b)
    {
        var st = Settings.Current;
        var kind = _tool switch { Tool.Rect => AnnotKind.Rect, Tool.Oval => AnnotKind.Oval, Tool.Line => AnnotKind.Line, Tool.Arrow => AnnotKind.Arrow, _ => AnnotKind.Redact };
        var ann = new Annotation { Kind = kind, Color = kind == AnnotKind.Redact ? 0xFF000000 : st.StrokeColor, Width = st.StrokeWidth, Fill = kind is AnnotKind.Rect or AnnotKind.Oval ? st.FillColor : null };
        if (ann.IsLine) { ann.P1 = a; ann.P2 = b; }
        else ann.Box = PRect.FromPoints(a, b);
        return ann;
    }

    void CreateTextBox(PageModel page, Point local)
    {
        var st = Settings.Current;
        var xf = Xform(page);
        var a = new Annotation { Kind = AnnotKind.TextBox, Color = st.TextColor, FontSize = st.FontSize, Text = "" };
        a.Box = xf.FromView(new Rect(local.X, local.Y - xf.Len(st.FontSize * 0.8), xf.Len(200), xf.Len(TextLayout.Height(1, st.FontSize))));
        page.Annots.Add(a);
        SetTool(Tool.Select);
        Select(page, a);
        BeginEdit(page, a, true);
    }

    void CreateNote(PageModel page, Point local)
    {
        var xf = Xform(page);
        var a = new Annotation { Kind = AnnotKind.Note, Color = 0xFFFFD60A, Text = "" };
        a.Box = xf.FromView(new Rect(local, new Size(xf.Len(Annotation.NoteSize), xf.Len(Annotation.NoteSize))));
        page.Annots.Add(a);
        if (_tool == Tool.Note) SetTool(Tool.Select);
        Select(page, a);
        BeginEdit(page, a, true);
    }

    void PlaceSignature(PageModel page, Point local)
    {
        var sig = PendingSignature;
        if (sig == null || sig.Strokes.Count == 0) { SetTool(Tool.Select); return; }
        var xf = Xform(page);
        double w = xf.Len(170), h = w * sig.Aspect;
        var r = new Rect(local.X - w / 2, local.Y - h / 2, w, h);
        var a = new Annotation
        {
            Kind = AnnotKind.Signature,
            Color = 0xFF1C1C40,
            Width = 1.6,
            Box = xf.FromView(r),
            Strokes = sig.Strokes.Select(s => s.Select(p => xf.FromView(new Point(r.X + p.X * w, r.Y + p.Y * w))).ToList()).ToList()
        };
        _s.AddAnnotation(page, a, "Add Signature");
        SetTool(Tool.Select);
        Select(page, a);
    }

    /// <summary>Douglas-Peucker to drop jitter, then Chaikin corner cutting for a natural pen line.</summary>
    static List<PPoint> Smooth(List<PPoint> pts)
    {
        if (pts.Count < 3) return pts.ToList();
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        void Rdp(int a, int b)
        {
            double maxD = 0; int idx = -1;
            var pa = new Point(pts[a].X, pts[a].Y); var pb = new Point(pts[b].X, pts[b].Y);
            for (int i = a + 1; i < b; i++)
            {
                double d = SegDist(new Point(pts[i].X, pts[i].Y), pa, pb);
                if (d > maxD) { maxD = d; idx = i; }
            }
            if (maxD > 0.25 && idx > 0) { keep[idx] = true; Rdp(a, idx); Rdp(idx, b); }
        }
        Rdp(0, pts.Count - 1);
        var simple = pts.Where((_, i) => keep[i]).ToList();
        for (int it = 0; it < 2 && simple.Count > 2; it++)
        {
            var next = new List<PPoint> { simple[0] };
            for (int i = 0; i < simple.Count - 1; i++)
            {
                var p = simple[i]; var q = simple[i + 1];
                next.Add(new PPoint(0.75 * p.X + 0.25 * q.X, 0.75 * p.Y + 0.25 * q.Y));
                next.Add(new PPoint(0.25 * p.X + 0.75 * q.X, 0.25 * p.Y + 0.75 * q.Y));
            }
            next.Add(simple[^1]);
            simple = next;
        }
        return simple;
    }

    // ------------------------------------------------------------------ inline editing

    static ControlTemplate _plainBox;
    static ControlTemplate PlainTextBoxTemplate => _plainBox ??= (ControlTemplate)XamlReader.Parse(
        "<ControlTemplate TargetType='TextBox' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
        "<Border Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}'><ScrollViewer x:Name='PART_ContentHost' Focusable='False' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/></Border>" +
        "</ControlTemplate>");

    void BeginEdit(PageModel page, Annotation a, bool isNew)
    {
        CommitEdit();
        _editing = a; _editingPage = page; _editingNew = isNew; _editingOriginal = a.Text ?? "";
        _editor = new TextBox
        {
            Template = PlainTextBoxTemplate,
            Text = a.Text ?? "",
            AcceptsReturn = true,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
        };
        TextOptions.SetTextFormattingMode(_editor, TextFormattingMode.Ideal);
        _editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; CommitEdit(); Keyboard.Focus(this); }
        };
        _editor.LostKeyboardFocus += (_, e) =>
        {
            if (e.NewFocus is DependencyObject d && (IsInside(d, _editor) || IsInside(d, _noteCard))) return;
            Dispatcher.BeginInvoke(CommitEdit);
        };
        if (a.Kind == AnnotKind.Note)
        {
            _editor.FontSize = 13;
            _editor.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            _editor.Foreground = new SolidColorBrush(Color.FromRgb(0x2B, 0x26, 0x10));
            _editor.Padding = new Thickness(10, 8, 10, 8);
            _editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _noteCard = new Border
            {
                Width = 236, Height = 150, CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xB8)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), BorderThickness = new Thickness(0.5),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.22, Direction = 270 },
                Child = _editor
            };
            _host.Children.Add(_noteCard);
        }
        else
        {
            _editor.FontFamily = TextLayout.Family;
            _editor.Foreground = new SolidColorBrush(MarkupLayer.Ink(a.Color, DarkPages));
            _editor.CaretBrush = _editor.Foreground;
            if (a.Fill is uint f) _editor.Background = new SolidColorBrush(Annotation.ToColor(f));
            _editor.TextChanged += (_, _) =>
            {
                if (_editing == null) return;
                _editing.Text = _editor.Text;
                FitTextBox(_editingPage, _editing);
                RepositionEditor();
                InvalidatePage(_editingPage);
            };
            _host.Children.Add(_editor);
        }
        RepositionEditor();
        InvalidatePage(page);
        Dispatcher.BeginInvoke(() => { _editor?.Focus(); _editor?.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    void FitTextBox(PageModel page, Annotation a)
    {
        var xf = Xform(page);
        var vr = xf.ToView(a.Box);
        var lines = TextLayout.Wrap(a.Text, a.FontSize, Math.Max(1, vr.Width / xf.S - 2 * AnnotWriter.TextPad));
        double need = xf.Len(TextLayout.Height(lines.Count, a.FontSize));
        if (Math.Abs(need - vr.Height) > 0.5) a.Box = xf.FromView(new Rect(vr.X, vr.Y, vr.Width, need));
    }

    void RepositionEditor()
    {
        if (_editor == null || _editing == null) return;
        int i = _s.Pages.IndexOf(_editingPage);
        var pr = PageRect(i);
        if (pr.IsEmpty) return;
        var xf = Xform(_editingPage);
        var vr = xf.ToView(_editing.Box);
        if (_noteCard != null)
        {
            double x = pr.X + vr.Right + 8, y = pr.Y + vr.Top;
            if (x + _noteCard.Width > _host.Width - 8) x = pr.X + vr.Left - _noteCard.Width - 8;
            Canvas.SetLeft(_noteCard, x);
            Canvas.SetTop(_noteCard, y);
            return;
        }
        Canvas.SetLeft(_editor, pr.X + vr.X);
        Canvas.SetTop(_editor, pr.Y + vr.Y);
        _editor.Width = vr.Width;
        _editor.MinHeight = vr.Height;
        _editor.FontSize = Math.Max(1, xf.Len(_editing.FontSize));
        double pad = xf.Len(AnnotWriter.TextPad);
        _editor.Padding = new Thickness(pad, pad, pad, pad);
        TextBlock.SetLineHeight(_editor, AnnotWriter.LineHeight * _editor.FontSize);
        TextBlock.SetLineStackingStrategy(_editor, LineStackingStrategy.BlockLineHeight);
    }

    void CommitEdit()
    {
        if (_editor == null) return;
        var a = _editing; var page = _editingPage;
        string text = (_editor.Text ?? "").TrimEnd();
        _host.Children.Remove(_editor);
        if (_noteCard != null) { _noteCard.Child = null; _host.Children.Remove(_noteCard); }
        _editor = null; _noteCard = null; _editing = null; _editingPage = null;

        bool empty = string.IsNullOrWhiteSpace(text);
        if (_editingNew)
        {
            page.Annots.Remove(a);
            if (!empty || a.Kind == AnnotKind.Note)
            {
                a.Text = text;
                if (a.Kind == AnnotKind.TextBox) FitTextBox(page, a);
                _s.AddAnnotation(page, a);
            }
            else Deselect();
        }
        else if (text != _editingOriginal)
        {
            if (empty && a.Kind == AnnotKind.TextBox)
            {
                a.Text = _editingOriginal;
                _s.RemoveAnnotation(page, a);
                Deselect();
            }
            else
            {
                a.Text = _editingOriginal;
                _s.Checkpoint(a.Kind == AnnotKind.Note ? "Edit Note" : "Edit Text");
                a.Text = text;
                if (a.Kind == AnnotKind.TextBox) FitTextBox(page, a);
                _s.NotifyAnnotations(page);
            }
        }
        InvalidatePage(page);
    }

    // ------------------------------------------------------------------ commands from the window

    public bool DeleteSelection()
    {
        if (SelectedAnnot == null) return false;
        var p = SelectedPage; var a = SelectedAnnot;
        Deselect();
        _s.RemoveAnnotation(p, a);
        return true;
    }

    public void ApplyStyle(Action<Annotation> change, string name)
    {
        if (SelectedAnnot == null) return;
        _s.Checkpoint(name);
        change(SelectedAnnot);
        if (SelectedAnnot.Kind == AnnotKind.TextBox) FitTextBox(SelectedPage, SelectedAnnot);
        _s.NotifyAnnotations(SelectedPage);
    }

    public bool Copy()
    {
        if (HasTextSelection) { Clipboard.SetText(SelectedText); return true; }
        if (HasRectSelection) { CopyRegion(); return true; }
        if (SelectedAnnot != null) { _clip = SelectedAnnot.Clone(); return true; }
        return false;
    }

    public bool Paste()
    {
        if (_clip == null || _s == null || _s.Pages.Count == 0) return false;
        var p = SelectedPage ?? _s.Pages[CurrentPageIndex];
        var a = _clip.Clone();
        a.Id = Guid.NewGuid();
        a.Translate(12, -12);
        _clip = a.Clone();
        _s.AddAnnotation(p, a, "Paste");
        Select(p, a);
        return true;
    }

    void CopyRegion()
    {
        if (!_views.TryGetValue(_rectPage, out var v) || _rect is not PRect r) return;
        var vr = Xform(_rectPage).ToView(r);
        double scale = Math.Max(2, Dpi);
        var rtb = new RenderTargetBitmap((int)(vr.Width * scale), (int)(vr.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new VisualBrush(v) { Viewbox = vr, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill }, null, new Rect(0, 0, vr.Width, vr.Height));
        }
        rtb.Render(dv);
        rtb.Freeze();
        Clipboard.SetImage(rtb);
    }

    public PRect? RectSelection(out PageModel page)
    {
        page = _rectPage;
        return _rect;
    }

    public void ClearRectSelection()
    {
        var p = _rectPage;
        _rect = null; _rectPage = null;
        InvalidatePage(p);
        SelectionChanged?.Invoke();
    }

    public void RevealAnnotation(PageModel p, Annotation a)
    {
        if (!p.Annots.Contains(a)) return;
        Reveal(p, a.Bounds());
        if (_tool != Tool.Select) SetTool(Tool.Select);
        Select(p, a);
    }

    public void SetSearch(IReadOnlyList<SearchHit> hits, int current, bool reveal = true)
    {
        _search.Clear();
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            if (!_search.TryGetValue(h.Page, out var l)) _search[h.Page] = l = new();
            foreach (var r in MergeRects(h.Page.Text, h.Start, h.Start + h.Count - 1)) l.Add((r, i == current));
        }
        InvalidateAll();
        if (reveal && current >= 0 && current < hits.Count)
        {
            var h = hits[current];
            var rs = MergeRects(h.Page.Text, h.Start, h.Start + h.Count - 1);
            if (rs.Count > 0) Reveal(h.Page, rs[0]);
        }
    }

    // ------------------------------------------------------------------ keyboard

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_s == null || _editor != null && _editor.IsKeyboardFocusWithin) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (_formFocus != null)
        {
            if (key == Key.Escape) { KillFormFocus(); e.Handled = true; return; }
            int vk = KeyInterop.VirtualKeyFromKey(key);
            var page = _formFocus;
            int mods = Mods();
            if (key is Key.Back or Key.Delete or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Tab or Key.Enter
                || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && key is Key.A or Key.C or Key.V or Key.X or Key.Z)
            {
                _ = _s.Run(d => d.FormKey(page.Id, vk, mods, true), PdfWorker.High);
                _s.MarkDirty();
                e.Handled = true;
            }
            return;
        }

        if (key == Key.Space && !e.IsRepeat && Keyboard.Modifiers == ModifierKeys.None && _drag == Drag.None)
        {
            _spaceDown = true;
            Cursor = Cursors.Hand;
            e.Handled = true;
            return;
        }

        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (SelectedAnnot != null && key is Key.Left or Key.Right or Key.Up or Key.Down && !SelectedAnnot.IsTextMarkup)
        {
            double step = shift ? 10 : 1;
            var v = key switch { Key.Left => new Vector(-step, 0), Key.Right => new Vector(step, 0), Key.Up => new Vector(0, -step), _ => new Vector(0, step) };
            var xf = Xform(SelectedPage);
            var a0 = xf.FromView(new Point(0, 0)); var a1 = xf.FromView(new Point(v.X, v.Y));
            _s.Checkpoint("Move " + SelectedAnnot.Describe());
            SelectedAnnot.Translate(a1.X - a0.X, a1.Y - a0.Y);
            _s.NotifyAnnotations(SelectedPage);
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Delete or Key.Back:
                e.Handled = DeleteSelection();
                break;
            case Key.Escape:
                if (SelectedAnnot != null) Deselect();
                else if (HasTextSelection) ClearTextSelection();
                else if (HasRectSelection) ClearRectSelection();
                else if (_tool != Tool.Select) SetTool(Tool.Select);
                e.Handled = true;
                break;
            case Key.Down: ScrollBy(0, 64, true); e.Handled = true; break;
            case Key.Up: ScrollBy(0, -64, true); e.Handled = true; break;
            case Key.Right:
                if (_sv.ScrollableWidth > 0) ScrollBy(64, 0, true); else GoToPage(CurrentPageIndex + 1);
                e.Handled = true; break;
            case Key.Left:
                if (_sv.ScrollableWidth > 0) ScrollBy(-64, 0, true); else GoToPage(CurrentPageIndex - 1);
                e.Handled = true; break;
            case Key.PageDown:
                if (_mode == DisplayMode.SinglePage) GoToPage(CurrentPageIndex + 1); else ScrollBy(0, _sv.ViewportHeight * 0.9, true);
                e.Handled = true; break;
            case Key.PageUp:
                if (_mode == DisplayMode.SinglePage) GoToPage(CurrentPageIndex - 1); else ScrollBy(0, -_sv.ViewportHeight * 0.9, true);
                e.Handled = true; break;
            case Key.Home: GoToPage(0); e.Handled = true; break;
            case Key.End: GoToPage(_s.Pages.Count - 1); e.Handled = true; break;
        }
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (e.Key == Key.Space && _spaceDown)
        {
            _spaceDown = false;
            Cursor = null;
            if (_drag == Drag.Pan) EndDrag();
            e.Handled = true;
        }
        if (_formFocus != null && _s != null)
        {
            var page = _formFocus;
            int vk = KeyInterop.VirtualKeyFromKey(e.Key);
            _ = _s.Run(d => d.FormKey(page.Id, vk, Mods(), false), PdfWorker.High);
        }
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (_formFocus == null || _s == null || string.IsNullOrEmpty(e.Text)) return;
        var page = _formFocus;
        var text = e.Text;
        _ = _s.Run(d => { foreach (var ch in text) d.FormChar(page.Id, ch, 0); return true; }, PdfWorker.High);
        _s.MarkDirty();
        e.Handled = true;
    }

    void KillFormFocus()
    {
        if (_formFocus == null || _s == null) return;
        _formFocus = null;
        _ = _s.Run(d => { d.FormKillFocus(); return true; }, PdfWorker.High);
    }

    // ------------------------------------------------------------------ context menu

    void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        if (_s == null) return;
        var host = e.GetPosition(_host);
        var hit = PageAtHost(host);
        var menu = new ContextMenu();
        if (hit is { } h)
        {
            var a = HitAnnotation(h.Page, h.Local);
            if (a != null && !HasTextSelection) Select(h.Page, a);
        }
        if (HasTextSelection)
        {
            menu.Items.Add(Item("Copy", () => Copy(), "Ctrl+C"));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Highlight", () => CommitMarkupFromSelection(AnnotKind.Highlight)));
            menu.Items.Add(Item("Underline", () => CommitMarkupFromSelection(AnnotKind.Underline)));
            menu.Items.Add(Item("Strikethrough", () => CommitMarkupFromSelection(AnnotKind.Strikeout)));
            menu.Items.Add(Item("Add Note", AddNoteAtSelection));
        }
        else if (SelectedAnnot != null)
        {
            var colors = new MenuItem { Header = "Color" };
            var pal = SelectedAnnot.IsTextMarkup && SelectedAnnot.Kind == AnnotKind.Highlight ? Palette.Highlight : Palette.Stroke;
            foreach (var (name, argb) in pal)
            {
                var c = argb;
                colors.Items.Add(new MenuItem
                {
                    Header = name,
                    Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Annotation.ToColor(c)) },
                    Command = new Relay(() => ApplyStyle(x => x.Color = c, "Change Color"))
                });
            }
            menu.Items.Add(colors);
            if (SelectedAnnot.Kind is AnnotKind.TextBox) menu.Items.Add(Item("Edit Text", () => BeginEdit(SelectedPage, SelectedAnnot, false)));
            if (SelectedAnnot.Kind is AnnotKind.Note) menu.Items.Add(Item("Open Note", () => BeginEdit(SelectedPage, SelectedAnnot, false)));
            menu.Items.Add(Item("Copy", () => Copy(), "Ctrl+C"));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Delete", () => DeleteSelection(), "Del"));
        }
        else
        {
            if (HasRectSelection) menu.Items.Add(Item("Copy Selection as Image", () => Copy(), "Ctrl+C"));
            if (_clip != null) menu.Items.Add(Item("Paste", () => Paste(), "Ctrl+V"));
            menu.Items.Add(Item("Add Note Here", () => { if (hit is { } hh) CreateNote(hh.Page, hh.Local); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Zoom In", ZoomIn, "Ctrl+Plus"));
            menu.Items.Add(Item("Zoom Out", ZoomOut, "Ctrl+Minus"));
            menu.Items.Add(Item("Actual Size", ActualSize, "Ctrl+0"));
            menu.Items.Add(Item("Zoom to Fit", () => SetZoomMode(ZoomMode.FitPage), "Ctrl+9"));
            menu.Items.Add(Item("Zoom to Width", () => SetZoomMode(ZoomMode.FitWidth)));
        }
        menu.PlacementTarget = this;
        menu.IsOpen = true;
        e.Handled = true;
    }

    static MenuItem Item(string header, Action a, string gesture = null) =>
        new() { Header = header, Command = new Relay(a), InputGestureText = gesture };
}

public sealed class Relay : ICommand
{
    readonly Action _a;
    public Relay(Action a) { _a = a; }
    public event EventHandler CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object p) => true;
    public void Execute(object p) => _a();
}
