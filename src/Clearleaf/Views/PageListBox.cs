using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clearleaf.Engine;
using Clearleaf.Model;

namespace Clearleaf.Views;

public sealed class AspectHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        double w = values[0] switch { double d => d, string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d, _ => 110 };
        double a = values[1] is double x && x > 0 ? x : 1.294;
        return Math.Round(w * a);
    }
    public object[] ConvertBack(object value, Type[] t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>
/// Thumbnails for the sidebar and the contact sheet. Pages are dragged to reorder, dragged to another
/// window or onto the desktop as a new PDF, and PDFs or images dropped here are inserted where they land.
/// </summary>
public sealed class PageListBox : ListBox
{
    public const string PagesFormat = "Clearleaf.Pages";
    DocSession _s;
    readonly HashSet<PageModel> _wanted = new();
    Point _downPoint;
    bool _maybeDrag;
    ListBoxItem _pressedItem;
    InsertionAdorner _adorner;

    /// <summary>Raised when the user deletes pages from the list.</summary>
    public event Action<IList<PageModel>> DeleteRequested;
    /// <summary>Raised when files are dropped so the window can insert them (index, paths).</summary>
    public event Action<int, string[]> FilesDropped;
    /// <summary>Raised when image data (not a file) is dropped.</summary>
    public event Action<int, BitmapSource> ImageDropped;

    public PageListBox()
    {
        AllowDrop = true;
        FocusVisualStyle = null;
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
    }

    public DocSession Session
    {
        get => _s;
        set
        {
            if (_s != null) _s.PageVisualChanged -= OnVisual;
            _s = value;
            _wanted.Clear();
            ItemsSource = value?.Pages;
            if (_s != null) _s.PageVisualChanged += OnVisual;
        }
    }

    public List<PageModel> SelectedPages =>
        SelectedItems.Cast<PageModel>().OrderBy(p => _s?.Pages.IndexOf(p) ?? 0).ToList();

    void OnVisual(PageModel p)
    {
        if (_wanted.Contains(p)) Request(p);
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (item is PageModel p) { _wanted.Add(p); Request(p); }
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        base.ClearContainerForItemOverride(element, item);
        if (item is PageModel p) _wanted.Remove(p);
    }

    void Request(PageModel p)
    {
        if (_s == null || p.ThumbVersion == p.Version) return;
        int version = p.Version;
        var s = _s;
        _ = Render(s, p, version, App.DarkPagesActive);
    }

    async Task Render(DocSession s, PageModel p, int version, bool dark)
    {
        try
        {
            await Task.Yield();
            var res = await s.Run(d =>
            {
                var g = d.Geometry(p.Id);
                double k = 360.0 / Math.Max(g.DisplayW, g.DisplayH);
                int w = Math.Max(1, (int)(g.DisplayW * k)), h = Math.Max(1, (int)(g.DisplayH * k));
                return (g, w, h, d.Render(p.Id, w, h, 0, 0, w, h, false, dark));
            }, PdfWorker.Low, () => _wanted.Contains(p) && p.ThumbVersion != version);
            try
            {
                if (s != _s) return;
                if (!p.GeomExact) { p.Geom = res.g; p.GeomExact = true; p.Raise(nameof(PageModel.ThumbAspect)); }
                var bmp = BitmapSource.Create(res.w, res.h, 96, 96, PixelFormats.Bgra32, null, res.Item4.Pixels, res.Item4.Stride);
                bmp.Freeze();
                p.Thumb = bmp;
                p.ThumbVersion = version;
            }
            finally { ArrayPool<byte>.Shared.Return(res.Item4.Pixels); }
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException) { }
    }

    // ------------------------------------------------------------------ keyboard

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Delete or Key.Back && SelectedItems.Count > 0)
        {
            DeleteRequested?.Invoke(SelectedPages);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    // ------------------------------------------------------------------ drag out

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _downPoint = e.GetPosition(this);
        _pressedItem = ItemAt(e.OriginalSource as DependencyObject);
        _maybeDrag = _pressedItem != null;
        // Keep a multi-selection intact when the press starts a drag on an already-selected page.
        if (_pressedItem != null && _pressedItem.IsSelected && SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Focus();
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_maybeDrag && _pressedItem != null && _pressedItem.IsSelected && SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            SelectedItems.Clear();
            _pressedItem.IsSelected = true;
        }
        _maybeDrag = false;
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (!_maybeDrag || e.LeftButton != MouseButtonState.Pressed || _s == null) return;
        var d = e.GetPosition(this) - _downPoint;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _maybeDrag = false;
        if (_pressedItem?.DataContext is PageModel pressed && !SelectedItems.Contains(pressed))
        {
            SelectedItems.Clear();
            SelectedItems.Add(pressed);
        }
        var pages = SelectedPages;
        if (pages.Count == 0) return;
        var data = new DataObject();
        data.SetData(PagesFormat, $"{Environment.ProcessId}:{_s.GetHashCode()}:{string.Join(",", pages.Select(p => p.Id))}");
        try
        {
            var file = WriteDragFile(pages);
            if (file != null) data.SetFileDropList(new System.Collections.Specialized.StringCollection { file });
        }
        catch { }
        DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Move);
        RemoveAdorner();
    }

    string WriteDragFile(List<PageModel> pages)
    {
        var bytes = _s.ExtractSync(pages);
        var dir = Path.Combine(Path.GetTempPath(), "Clearleaf", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var stem = Path.GetFileNameWithoutExtension(_s.DisplayName);
        var nums = pages.Select(p => p.Number).ToList();
        string label = nums.Count == 1 ? $"page {nums[0]}"
            : nums.Zip(nums.Skip(1)).All(t => t.Second == t.First + 1) ? $"pages {nums[0]}-{nums[^1]}" : $"{nums.Count} pages";
        var path = Path.Combine(dir, $"{stem} - {label}.pdf");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    ListBoxItem ItemAt(DependencyObject d)
    {
        while (d != null && d is not ListBoxItem && d != this) d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as ListBoxItem;
    }

    // ------------------------------------------------------------------ drop in

    bool IsOwnDrag(IDataObject data, out List<PageModel> pages)
    {
        pages = null;
        if (_s == null || !data.GetDataPresent(PagesFormat)) return false;
        var parts = (data.GetData(PagesFormat) as string)?.Split(':');
        if (parts == null || parts.Length != 3) return false;
        if (parts[0] != Environment.ProcessId.ToString() || parts[1] != _s.GetHashCode().ToString()) return false;
        var ids = parts[2].Split(',').Select(int.Parse).ToHashSet();
        pages = _s.Pages.Where(p => ids.Contains(p.Id)).ToList();
        return true;
    }

    static bool Accepts(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent(DataFormats.Bitmap) || data.GetDataPresent(PagesFormat);

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        if (_s == null || !Accepts(e.Data)) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        e.Effects = IsOwnDrag(e.Data, out _) ? DragDropEffects.Move : DragDropEffects.Copy;
        ShowInsertion(e.GetPosition(this));
        AutoScroll(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        RemoveAdorner();
    }

    protected override async void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        e.Handled = true;
        int index = InsertIndex(e.GetPosition(this), out _, out _);
        RemoveAdorner();
        if (_s == null) return;
        try
        {
            if (IsOwnDrag(e.Data, out var pages))
            {
                await _s.MoveAsync(pages, index);
                SelectedItems.Clear();
                foreach (var p in pages) SelectedItems.Add(p);
                return;
            }
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                FilesDropped?.Invoke(index, files);
                return;
            }
            if (e.Data.GetData(DataFormats.Bitmap) is BitmapSource bmp) ImageDropped?.Invoke(index, bmp);
        }
        catch (Exception ex)
        {
            Services.Dialogs.Error(Window.GetWindow(this), "Couldn't add those pages", ex.Message);
        }
    }

    bool? _isWrap;
    bool IsWrap => _isWrap ??= ItemsPanel?.LoadContent() is WrapPanel;

    int InsertIndex(Point p, out Rect marker, out bool vertical)
    {
        marker = Rect.Empty;
        vertical = !IsWrap;
        if (_s == null || _s.Pages.Count == 0) return 0;
        ListBoxItem best = null; int bestIndex = -1; double bestD = double.MaxValue;
        for (int i = 0; i < Items.Count; i++)
        {
            if (ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem c || !c.IsVisible) continue;
            var r = new Rect(c.TranslatePoint(new Point(), this), c.RenderSize);
            double dx = p.X < r.Left ? r.Left - p.X : p.X > r.Right ? p.X - r.Right : 0;
            double dy = p.Y < r.Top ? r.Top - p.Y : p.Y > r.Bottom ? p.Y - r.Bottom : 0;
            double d = vertical ? dy : dy * 3 + dx;
            if (d < bestD) { bestD = d; best = c; bestIndex = i; }
        }
        if (best == null) return Items.Count;
        var br = new Rect(best.TranslatePoint(new Point(), this), best.RenderSize);
        bool after = vertical ? p.Y > br.Top + br.Height / 2 : p.X > br.Left + br.Width / 2;
        marker = vertical
            ? new Rect(br.Left + 12, after ? br.Bottom - 1 : br.Top - 1, br.Width - 24, 3)
            : new Rect(after ? br.Right - 1 : br.Left - 2, br.Top + 6, 3, br.Height - 30);
        return bestIndex + (after ? 1 : 0);
    }

    void ShowInsertion(Point p)
    {
        InsertIndex(p, out var marker, out _);
        var layer = AdornerLayer.GetAdornerLayer(this);
        if (layer == null) return;
        if (_adorner == null) { _adorner = new InsertionAdorner(this); layer.Add(_adorner); }
        _adorner.Marker = marker;
    }

    void RemoveAdorner()
    {
        if (_adorner == null) return;
        AdornerLayer.GetAdornerLayer(this)?.Remove(_adorner);
        _adorner = null;
    }

    void AutoScroll(Point p)
    {
        var sv = FindScroll(this);
        if (sv == null) return;
        if (p.Y < 30) sv.ScrollToVerticalOffset(sv.VerticalOffset - 12);
        else if (p.Y > ActualHeight - 30) sv.ScrollToVerticalOffset(sv.VerticalOffset + 12);
    }

    static ScrollViewer FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var r = FindScroll(VisualTreeHelper.GetChild(d, i));
            if (r != null) return r;
        }
        return null;
    }

    public void ScrollToPage(PageModel p)
    {
        if (p == null) return;
        ScrollIntoView(p);
    }

    sealed class InsertionAdorner : Adorner
    {
        Rect _marker = Rect.Empty;
        public InsertionAdorner(UIElement e) : base(e) { IsHitTestVisible = false; }
        public Rect Marker { get => _marker; set { _marker = value; InvalidateVisual(); } }
        protected override void OnRender(DrawingContext dc)
        {
            if (_marker.IsEmpty) return;
            var brush = (Brush)Application.Current.TryFindResource("AccentBrush") ?? Brushes.DodgerBlue;
            dc.DrawRoundedRectangle(brush, null, _marker, 1.5, 1.5);
        }
    }
}
