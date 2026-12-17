using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Clearleaf.Engine;
using Clearleaf.Model;

namespace Clearleaf.Views;

/// <summary>Draws a page's markups, text selection, search hits and in-progress tool feedback.</summary>
public sealed class MarkupLayer : FrameworkElement
{
    readonly DocumentView _owner;
    readonly PageView _view;

    static readonly Brush SearchFill = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xD6, 0x0A)));
    static readonly Brush SearchCurrent = Freeze(new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0x9F, 0x0A)));
    static readonly Brush RedactFill = Freeze(new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)));
    static readonly Pen RedactHatch = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), 1));
    static readonly Brush HandleFill = Freeze(new SolidColorBrush(Colors.White));

    static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public MarkupLayer(DocumentView owner, PageView view)
    {
        _owner = owner;
        _view = view;
        Focusable = false;
    }

    // The whole page surface takes input; an empty background makes it hit-testable.
    protected override HitTestResult HitTestCore(PointHitTestParameters p) =>
        new Rect(RenderSize).Contains(p.HitPoint) ? new PointHitTestResult(this, p.HitPoint) : null;

    protected override void OnRender(DrawingContext dc)
    {
        var page = _view.Page;
        if (page == null) return;
        var xf = _owner.Xform(page);
        double dpi = _owner.Dpi;

        // Search hits sit under everything else.
        foreach (var (r, current) in _owner.SearchRectsFor(page))
        {
            var vr = xf.ToView(r.Inflate(0.6));
            dc.DrawRoundedRectangle(current ? SearchCurrent : SearchFill, null, vr, 1.5, 1.5);
        }

        foreach (var a in page.Annots)
        {
            if (_owner.IsEditing(a)) { DrawTextBoxFrame(dc, xf, a, true); continue; }
            DrawAnnotation(dc, xf, a, _owner.FormatText, _owner.DarkPages);
        }

        foreach (var r in _owner.TextSelectionRectsFor(page))
            dc.DrawRectangle(_owner.SelectionBrush, null, xf.ToView(r));

        if (_owner.SelectedPage == page && _owner.SelectedAnnot != null && !_owner.IsEditing(_owner.SelectedAnnot))
            DrawSelection(dc, xf, _owner.SelectedAnnot);

        _owner.DrawToolPreview(dc, page, xf);
    }

    /// <summary>On Dark Pages, near-black ink (text boxes, signatures, black pens) is shown light so it stays readable.</summary>
    public static Color Ink(uint argb, bool dark)
    {
        var c = Annotation.ToColor(argb);
        if (!dark) return c;
        int mx = Math.Max(c.R, Math.Max(c.G, c.B)), mn = Math.Min(c.R, Math.Min(c.G, c.B));
        if ((mx + mn) / 2 > 90) return c;
        var (r, g, b) = Engine.DarkFilter.Map(c.R, c.G, c.B);
        return Color.FromArgb(c.A, r, g, b);
    }

    public static void DrawAnnotation(DrawingContext dc, PageXform xf, Annotation a, Func<string, double, Brush, FormattedText> fmt, bool dark = false)
    {
        var color = Ink(a.Color, dark);
        switch (a.Kind)
        {
            case AnnotKind.Highlight:
                {
                    // Over dark paper a faint highlight turns muddy, so it is drawn stronger there.
                    var b = new SolidColorBrush(Color.FromArgb(dark ? (byte)0x8C : (byte)0x66, color.R, color.G, color.B));
                    foreach (var r in a.Rects) dc.DrawRectangle(b, null, xf.ToView(r));
                    break;
                }
            case AnnotKind.Underline or AnnotKind.Strikeout:
                {
                    foreach (var r in a.Rects)
                    {
                        double h = r.H;
                        double y = a.Kind == AnnotKind.Underline ? r.B + h * 0.06 : r.B + h * 0.45;
                        var pen = new Pen(new SolidColorBrush(color), Math.Max(1, xf.Len(Math.Max(0.8, h * 0.07))));
                        dc.DrawLine(pen, xf.ToView(new PPoint(r.L, y)), xf.ToView(new PPoint(r.R, y)));
                    }
                    break;
                }
            case AnnotKind.Ink or AnnotKind.Signature or AnnotKind.Line or AnnotKind.Arrow:
                {
                    var pen = new Pen(new SolidColorBrush(color), Math.Max(0.75, xf.Len(a.Width)))
                    { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                    var geo = new StreamGeometry();
                    using (var g = geo.Open())
                    {
                        foreach (var s in AnnotWriter.InkStrokes(a))
                        {
                            if (s.Count == 0) continue;
                            g.BeginFigure(xf.ToView(s[0]), false, false);
                            if (s.Count == 1) g.LineTo(xf.ToView(s[0]) + new Vector(0.1, 0), true, true);
                            else g.PolyLineTo(s.Skip(1).Select(xf.ToView).ToList(), true, true);
                        }
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, pen, geo);
                    break;
                }
            case AnnotKind.Rect or AnnotKind.Oval:
                {
                    var pen = new Pen(new SolidColorBrush(color), Math.Max(0.75, xf.Len(a.Width))) { LineJoin = PenLineJoin.Round };
                    Brush fill = a.Fill is uint f ? new SolidColorBrush(Annotation.ToColor(f)) : null;
                    var r = xf.ToView(a.Box);
                    if (a.Kind == AnnotKind.Rect) dc.DrawRectangle(fill, pen, r);
                    else dc.DrawEllipse(fill, pen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
                    break;
                }
            case AnnotKind.TextBox:
                {
                    var r = xf.ToView(a.Box);
                    if (a.Fill is uint f) dc.DrawRectangle(new SolidColorBrush(Annotation.ToColor(f)), null, r);
                    double size = xf.Len(a.FontSize), pad = xf.Len(AnnotWriter.TextPad), lh = AnnotWriter.LineHeight * size;
                    var lines = TextLayout.Wrap(a.Text, a.FontSize, Math.Max(1, r.Width / xf.S - 2 * AnnotWriter.TextPad));
                    var brush = new SolidColorBrush(color);
                    dc.PushClip(new RectangleGeometry(new Rect(r.X - 2, r.Y - 2, r.Width + 4, r.Height + size)));
                    for (int k = 0; k < lines.Count; k++)
                    {
                        if (lines[k].Length == 0) continue;
                        dc.DrawText(fmt(lines[k], size, brush), new Point(r.X + pad, r.Y + pad + k * lh));
                    }
                    dc.Pop();
                    if (string.IsNullOrEmpty(a.Text)) DrawTextBoxFrame(dc, xf, a, false);
                    break;
                }
            case AnnotKind.Note:
                {
                    var r = xf.ToView(a.Box);
                    var fill = new SolidColorBrush(color);
                    var edge = new Pen(new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), 0.75);
                    double fold = r.Width * 0.3;
                    var g = new StreamGeometry();
                    using (var c = g.Open())
                    {
                        c.BeginFigure(r.TopLeft, true, true);
                        c.LineTo(r.TopRight, true, true);
                        c.LineTo(new Point(r.Right, r.Bottom - fold), true, true);
                        c.LineTo(new Point(r.Right - fold, r.Bottom), true, true);
                        c.LineTo(r.BottomLeft, true, true);
                    }
                    g.Freeze();
                    dc.DrawGeometry(fill, edge, g);
                    var linePen = new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), Math.Max(0.6, r.Width * 0.05));
                    for (int i = 1; i <= 3; i++)
                    {
                        double y = r.Y + r.Height * (0.22 + i * 0.16);
                        dc.DrawLine(linePen, new Point(r.X + r.Width * 0.2, y), new Point(r.Right - r.Width * (i == 3 ? 0.45 : 0.2), y));
                    }
                    break;
                }
            case AnnotKind.Redact:
                {
                    var r = xf.ToView(a.Box);
                    dc.DrawRectangle(RedactFill, null, r);
                    dc.PushClip(new RectangleGeometry(r));
                    for (double x = r.Left - r.Height; x < r.Right; x += 9)
                        dc.DrawLine(RedactHatch, new Point(x, r.Bottom), new Point(x + r.Height, r.Top));
                    dc.Pop();
                    break;
                }
        }
    }

    static void DrawTextBoxFrame(DrawingContext dc, PageXform xf, Annotation a, bool editing)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(editing ? (byte)0xCC : (byte)0x80, 0x0A, 0x84, 0xFF)), 1) { DashStyle = editing ? null : DashStyles.Dash };
        dc.DrawRectangle(null, pen, xf.ToView(a.Box));
    }

    void DrawSelection(DrawingContext dc, PageXform xf, Annotation a)
    {
        var accent = _owner.AccentColor;
        var pen = new Pen(new SolidColorBrush(accent), 1);
        var dash = new Pen(new SolidColorBrush(accent), 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };
        if (a.IsLine)
        {
            foreach (var h in new[] { xf.ToView(a.P1), xf.ToView(a.P2) })
                dc.DrawEllipse(HandleFill, pen, h, 4.5, 4.5);
            return;
        }
        var r = xf.ToView(a.Bounds());
        r.Inflate(2, 2);
        dc.DrawRectangle(null, dash, r);
        if (a.IsBoxed && a.Kind != AnnotKind.Note)
            foreach (var h in DocumentView.HandlePoints(r))
                dc.DrawEllipse(HandleFill, pen, h, 4.5, 4.5);
    }
}
