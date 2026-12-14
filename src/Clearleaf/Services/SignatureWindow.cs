using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Shapes;
using Clearleaf.Model;

namespace Clearleaf.Services;

/// <summary>Sign with a mouse, touchpad, touch screen or pen (pen pressure is kept while drawing).</summary>
public sealed class SignatureWindow : Window
{
    readonly InkCanvas _ink;
    public SavedSignature Result { get; private set; }

    public SignatureWindow(Window owner)
    {
        Title = "Create Signature";
        Width = 520; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "CardBrush");
        SetResourceReference(ForegroundProperty, "FgPrimary");

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        root.Children.Add(new TextBlock { Text = "Sign your name", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var hint = new TextBlock { Text = "Use your touchpad, mouse, pen or finger. It's saved on this PC for next time.", Margin = new Thickness(0, 4, 0, 14), TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        root.Children.Add(hint);

        _ink = new InkCanvas { Background = Brushes.Transparent, Height = 190, Cursor = System.Windows.Input.Cursors.Pen };
        _ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = Color.FromRgb(0x1C, 0x1C, 0x40), Width = 2.6, Height = 2.6, FitToCurve = true, IgnorePressure = false, StylusTip = StylusTip.Ellipse
        };
        var pad = new Grid { Height = 190 };
        pad.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(10), BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), BorderThickness = new Thickness(1) });
        pad.Children.Add(new Line { X1 = 30, X2 = 442, Y1 = 140, Y2 = 140, Stroke = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, IsHitTestVisible = false });
        pad.Children.Add(new TextBlock { Text = "×", FontSize = 18, Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), Margin = new Thickness(14, 118, 0, 0), IsHitTestVisible = false });
        pad.Children.Add(_ink);
        root.Children.Add(pad);

        var bar = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        var clear = new Button { Content = "Clear", MinWidth = 90, Style = (Style)Application.Current.FindResource("PlainButton"), HorizontalAlignment = HorizontalAlignment.Left };
        clear.Click += (_, _) => _ink.Strokes.Clear();
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Style = (Style)Application.Current.FindResource("PlainButton"), IsCancel = true };
        var done = new Button { Content = "Done", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Style = (Style)Application.Current.FindResource("AccentButton"), IsDefault = true };
        cancel.Click += (_, _) => Close();
        done.Click += (_, _) => { Result = Normalize(); DialogResult = Result != null; };
        right.Children.Add(cancel); right.Children.Add(done);
        bar.Children.Add(clear); bar.Children.Add(right);
        root.Children.Add(bar);
        Content = root;
    }

    /// <summary>Stores the strokes scaled so the signature is one unit wide, origin at its top-left.</summary>
    SavedSignature Normalize()
    {
        var strokes = _ink.Strokes.Select(s => s.GetBezierStylusPoints().Select(p => new Point(p.X, p.Y)).ToList()).Where(l => l.Count > 0).ToList();
        if (strokes.Count == 0) return null;
        var all = strokes.SelectMany(s => s).ToList();
        double minX = all.Min(p => p.X), minY = all.Min(p => p.Y), maxX = all.Max(p => p.X), maxY = all.Max(p => p.Y);
        double w = Math.Max(1, maxX - minX), h = Math.Max(1, maxY - minY);
        return new SavedSignature
        {
            Aspect = h / w,
            Strokes = strokes.Select(s => Thin(s).Select(p => new PPoint((p.X - minX) / w, (p.Y - minY) / w)).ToList()).ToList()
        };
    }

    static IEnumerable<Point> Thin(List<Point> pts)
    {
        Point? last = null;
        foreach (var p in pts)
        {
            if (last is Point l && (p - l).Length < 0.8) continue;
            last = p;
            yield return p;
        }
    }
}
