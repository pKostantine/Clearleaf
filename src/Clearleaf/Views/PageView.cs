using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Clearleaf.Engine;
using Clearleaf.Model;

namespace Clearleaf.Views;

/// <summary>Maps between PDF page space (points, y up, rotated) and a page's on-screen box (DIPs).</summary>
public readonly struct PageXform
{
    public readonly PageGeom G;
    public readonly double S; // DIPs per point

    public PageXform(PageGeom g, double s) { G = g; S = s; }

    public Point ToView(PPoint p)
    {
        double x = p.X - G.L, y = G.T - p.Y;
        return (G.Rot & 3) switch
        {
            1 => new Point((G.H0 - y) * S, x * S),
            2 => new Point((G.W0 - x) * S, (G.H0 - y) * S),
            3 => new Point(y * S, (G.W0 - x) * S),
            _ => new Point(x * S, y * S),
        };
    }

    public PPoint FromView(Point v)
    {
        double u = v.X / S, w = v.Y / S, x, y;
        switch (G.Rot & 3)
        {
            case 1: y = G.H0 - u; x = w; break;
            case 2: x = G.W0 - u; y = G.H0 - w; break;
            case 3: y = u; x = G.W0 - w; break;
            default: x = u; y = w; break;
        }
        return new PPoint(x + G.L, G.T - y);
    }

    public Rect ToView(PRect r) => new(ToView(new PPoint(r.L, r.B)), ToView(new PPoint(r.R, r.T)));

    public PRect FromView(Rect r) => PRect.FromPoints(FromView(r.TopLeft), FromView(r.BottomRight));

    /// <summary>A page-space length expressed in DIPs.</summary>
    public double Len(double points) => points * S;
}

/// <summary>One visible page: a shadow, the rendered bitmap, an optional sharp tile, and the markup layer.</summary>
public sealed class PageView : Grid
{
    public PageModel Page { get; private set; }
    public readonly Image Base = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    public readonly Image Detail = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    readonly Canvas _detailHost = new() { IsHitTestVisible = false, ClipToBounds = true };
    public readonly MarkupLayer Layer;

    // Render bookkeeping (read from the worker thread through stillWanted lambdas).
    public volatile int Gen;
    public volatile bool Attached;
    public int BasePxW, BasePxH, BaseVersion = -1;
    public int WantPxW, WantPxH, WantVersion = -1;
    public int DetailGen;
    public Int32Rect DetailRect;
    public int DetailFullW, DetailFullH;

    public PageView(DocumentView owner)
    {
        SnapsToDevicePixels = true;
        var shadowOuter = new Border { Margin = new Thickness(-1, -1, -1, -2.5), CornerRadius = new CornerRadius(2), IsHitTestVisible = false };
        shadowOuter.SetResourceReference(Border.BackgroundProperty, "PageShadowOuterBrush");
        var shadowInner = new Border { Margin = new Thickness(-0.5, -0.5, -0.5, -1), CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
        shadowInner.SetResourceReference(Border.BackgroundProperty, "PageShadowInnerBrush");
        var paper = new Border { IsHitTestVisible = false };
        paper.SetResourceReference(Border.BackgroundProperty, "PaperBrush");
        Children.Add(shadowOuter);
        Children.Add(shadowInner);
        Children.Add(paper);
        Children.Add(Base);
        _detailHost.Children.Add(Detail);
        Children.Add(_detailHost);
        Layer = new MarkupLayer(owner, this);
        Children.Add(Layer);
        RenderOptions.SetBitmapScalingMode(Base, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(Detail, BitmapScalingMode.NearestNeighbor);
    }

    public void Bind(PageModel page)
    {
        if (Page != page)
        {
            Page = page;
            Base.Source = page.Thumb; // instant placeholder while the sharp render arrives
            BasePxW = BasePxH = 0;
            BaseVersion = -1;
            WantVersion = -1;
            ClearDetail();
        }
        Attached = true;
        Gen++;
        Layer.InvalidateVisual();
    }

    public void ClearDetail()
    {
        Detail.Source = null;
        Detail.Visibility = Visibility.Collapsed;
        DetailRect = default;
        DetailGen++;
    }

    public void ShowDetail(ImageSource src, Int32Rect r, double dpi)
    {
        Detail.Source = src;
        Canvas.SetLeft(Detail, r.X / dpi);
        Canvas.SetTop(Detail, r.Y / dpi);
        Detail.Width = r.Width / dpi;
        Detail.Height = r.Height / dpi;
        Detail.Visibility = Visibility.Visible;
    }

    public void SetBase(ImageSource src, int pxW, int pxH, bool exact)
    {
        Base.Source = src;
        BasePxW = pxW; BasePxH = pxH;
        RenderOptions.SetBitmapScalingMode(Base, exact ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }
}
