using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clearleaf.Services;

/// <summary>Small Fluent-styled dialogs built in code so every prompt looks the same.</summary>
public static class Dialogs
{
    static Window Shell(Window owner, string title, double width = 420)
    {
        var w = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            FontSize = 13,
        };
        if (owner != null && owner.IsVisible) w.Owner = owner;
        w.SetResourceReference(Window.ForegroundProperty, "FgPrimary");
        w.SetResourceReference(Window.BackgroundProperty, "CardBrush");
        return w;
    }

    static StackPanel Body(string heading, string message)
    {
        var sp = new StackPanel { Margin = new Thickness(24, 20, 24, 0) };
        sp.Children.Add(new TextBlock { Text = heading, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        if (!string.IsNullOrEmpty(message))
        {
            var t = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
            sp.Children.Add(t);
        }
        return sp;
    }

    static Border Footer(params UIElement[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) bar.Children.Add(b);
        var border = new Border { Padding = new Thickness(24, 16, 24, 20), Child = bar };
        return border;
    }

    static Button Btn(string text, bool accent, Action click)
    {
        var b = new Button { Content = text, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0), IsDefault = accent };
        b.Style = (Style)Application.Current.FindResource(accent ? "AccentButton" : "PlainButton");
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Shows a choice; returns the index of the button pressed, or -1 if closed.</summary>
    public static int Ask(Window owner, string heading, string message, params string[] buttons)
    {
        var w = Shell(owner, "Clearleaf");
        int result = -1;
        var root = new StackPanel();
        root.Children.Add(Body(heading, message));
        var btns = buttons.Select((t, i) => (UIElement)Btn(t, i == 0, () => { result = i; w.Close(); })).ToArray();
        root.Children.Add(Footer(btns));
        w.Content = root;
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { result = -1; w.Close(); } };
        w.ShowDialog();
        return result;
    }

    public static void Error(Window owner, string heading, string message) => Ask(owner, heading, message, "OK");

    public static string Prompt(Window owner, string heading, string message, string initial = "", bool password = false)
    {
        var w = Shell(owner, "Clearleaf", 400);
        string result = null;
        var root = new StackPanel();
        var body = Body(heading, message);
        Control input;
        if (password) input = new PasswordBox { Height = 32, Margin = new Thickness(0, 10, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        else input = new TextBox { Text = initial, Height = 32, Margin = new Thickness(0, 10, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        body.Children.Add(input);
        root.Children.Add(body);
        string Value() => input is PasswordBox pb ? pb.Password : ((TextBox)input).Text;
        root.Children.Add(Footer(Btn("OK", true, () => { result = Value(); w.Close(); }), Btn("Cancel", false, () => w.Close())));
        w.Content = root;
        w.Loaded += (_, _) => { input.Focus(); if (input is TextBox tb) tb.SelectAll(); };
        w.ShowDialog();
        return result;
    }

    public static void Info(Window owner, string heading, IEnumerable<(string Key, string Value)> rows)
    {
        var w = Shell(owner, heading, 460);
        var root = new StackPanel();
        var body = Body(heading, null);
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        int r = 0;
        foreach (var (k, v) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var kt = new TextBlock { Text = k, Margin = new Thickness(0, 3, 8, 3) };
            kt.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
            var vt = new TextBox { Text = v, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(0) };
            vt.SetResourceReference(Control.ForegroundProperty, "FgPrimary");
            Grid.SetRow(kt, r); Grid.SetRow(vt, r); Grid.SetColumn(vt, 1);
            grid.Children.Add(kt); grid.Children.Add(vt);
            r++;
        }
        body.Children.Add(grid);
        root.Children.Add(body);
        root.Children.Add(Footer(Btn("Done", true, () => w.Close())));
        w.Content = root;
        w.ShowDialog();
    }

    public static void About(Window owner, ImageSource icon)
    {
        var w = Shell(owner, "About Clearleaf", 360);
        var sp = new StackPanel { Margin = new Thickness(24, 28, 24, 0), HorizontalAlignment = HorizontalAlignment.Center };
        sp.Children.Add(new Image { Source = icon, Width = 80, Height = 80 });
        sp.Children.Add(new TextBlock { Text = "Clearleaf", FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) });
        var v = new TextBlock { Text = "Version " + App.Version, HorizontalAlignment = HorizontalAlignment.Center };
        v.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        sp.Children.Add(v);
        var d = new TextBlock { Text = "A fast, quiet PDF viewer and editor for Windows.\nBy Pierre Kostantine.", TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
        d.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        sp.Children.Add(d);
        var root = new StackPanel();
        root.Children.Add(sp);
        var f = Footer(Btn("OK", true, () => w.Close()));
        ((StackPanel)f.Child).HorizontalAlignment = HorizontalAlignment.Center;
        root.Children.Add(f);
        w.Content = root;
        w.ShowDialog();
    }
}
