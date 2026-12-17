using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Clearleaf.Engine;
using Clearleaf.Model;
using Clearleaf.Services;
using Clearleaf.Views;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace Clearleaf;

public sealed class AnnotEntry
{
    public PageModel Page { get; init; }
    public Annotation Annot { get; init; }
    public string Header { get; init; }
    public string Detail { get; init; }
    public Brush Swatch { get; init; }
}

public partial class MainWindow : Window
{
    public DocSession Session { get; private set; }
    public bool IsLoading { get; private set; }

    enum SideMode { Hidden, Thumbnails, Toc, Notes, Search }
    SideMode _side = SideMode.Thumbnails;
    SideMode _sideBeforeSearch = SideMode.Thumbnails;
    bool _contactSheet;
    bool _syncingThumbs;
    readonly Settings _settings = Settings.Current;

    readonly ObservableCollection<SearchHit> _hits = new();
    CancellationTokenSource _searchCts;
    string _searchQuery = "";
    int _hitIndex = -1;
    bool _notesDirty;

    public MainWindow()
    {
        InitializeComponent();
        // Never trust a saved size blindly: clamp it to the screen's work area.
        var work = SystemParameters.WorkArea;
        Width = Math.Clamp(_settings.WindowWidth < MinWidth ? 1100 : _settings.WindowWidth, MinWidth, Math.Max(MinWidth, work.Width));
        Height = Math.Clamp(_settings.WindowHeight < MinHeight ? 820 : _settings.WindowHeight, MinHeight, Math.Max(MinHeight, work.Height));
        SizeChanged += (_, _) => AdaptTitleBar();
        SidebarCol.Width = new GridLength(_settings.SidebarWidth);
        Thumbs.Tag = Math.Max(70, Math.Round(_settings.SidebarWidth - 70));
        _side = Enum.TryParse<SideMode>(_settings.SidebarMode, out var sm) && sm != SideMode.Search ? sm : SideMode.Thumbnails;
        View.MarkupStyle = Enum.TryParse<AnnotKind>(_settings.MarkupStyle, out var ms) ? ms : AnnotKind.Highlight;
        if (Enum.TryParse<DisplayMode>(_settings.DisplayMode, out var dm)) View.SetMode(dm);

        var icon = LoadIcon();
        if (icon.Small != null) { Icon = icon.Small; AppIcon.Source = icon.Small; }
        WelcomeIcon.Source = icon.Large;

        SearchList.ItemsSource = _hits;
        View.CurrentPageChanged += _ => UpdateTitle(true);
        View.ToolChanged += UpdateToolButtons;
        View.SelectionChanged += UpdateEnabled;
        View.ZoomChanged += () => { };
        Thumbs.SelectionChanged += Thumbs_SelectionChanged;
        Sheet.MouseDoubleClick += Sheet_DoubleClick;
        foreach (var list in new[] { Thumbs, Sheet })
        {
            list.DeleteRequested += pages => _ = DeletePagesAsync(pages);
            list.FilesDropped += (i, files) => _ = InsertFilesAsync(i, files);
            list.ImageDropped += (i, img) => { if (Session != null) _ = Session.InsertImageAsync(img, i); };
            list.ContextMenuOpening += PageList_ContextMenuOpening;
            list.ContextMenu = new ContextMenu();
        }
        BuildMenuButtons();
        BuildInputBindings();
        UpdateSwatches();
        SetMarkupBar(_settings.MarkupBarVisible);
        ApplySidebar();
        RefreshRecent();
        UpdateTitle();
        UpdateToolButtons();
        UpdateEnabled();
        UpdateDarkPagesButtons();

        Drop += Window_Drop;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    // ------------------------------------------------------------------ window frame

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = (HwndSource)PresentationSource.FromVisual(this);
        src.CompositionTarget.BackgroundColor = Colors.Transparent;
        src.AddHook(WndProc);
        ApplyFrameTheme();
    }

    /// <summary>Mica backdrop and a frame that follows the system light/dark setting.</summary>
    public void ApplyFrameTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = App.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        // Draw no caption colour: with "Show accent color on title bars" on, Windows would
        // otherwise paint the accent over the custom title bar.
        int noColor = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(hwnd, 35, ref noColor, sizeof(int));
        int mica = 2;
        if (DwmSetWindowAttribute(hwnd, 38, ref mica, sizeof(int)) != 0)
            SetResourceReference(BackgroundProperty, "WindowFallbackBrush"); // Windows 10: no Mica
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEHWHEEL = 0x020E;
        if (msg == WM_MOUSEHWHEEL && Session != null && !_contactSheet)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            View.OnHorizontalWheel(delta);
            handled = true;
            return (IntPtr)1;
        }
        return IntPtr.Zero;
    }

    static (ImageSource Small, ImageSource Large) LoadIcon()
    {
        try
        {
            var dec = BitmapDecoder.Create(new Uri("pack://application:,,,/Assets/Clearleaf.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frames = dec.Frames.OrderBy(f => f.PixelWidth).ToList();
            return (frames.FirstOrDefault(f => f.PixelWidth >= 32) ?? frames.Last(), frames.Last());
        }
        catch { return (null, null); }
    }

    // ------------------------------------------------------------------ loading

    public async Task LoadAsync(string path)
    {
        IsLoading = true;
        var busyTimer = Task.Delay(180).ContinueWith(_ => Dispatcher.Invoke(() => { if (IsLoading) { BusyText.Text = "Opening " + System.IO.Path.GetFileName(path) + "..."; Busy.Visibility = Visibility.Visible; } }));
        try
        {
            var s = await DocSession.OpenAsync(path, () => Dialogs.Prompt(this, "This PDF is protected", $"Enter the password for “{System.IO.Path.GetFileName(path)}”.", "", true));
            if (s == null) { if (Session == null) Close(); return; }
            Attach(s);
            _settings.AddRecent(s.FilePath);
            RefreshRecent();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, $"“{System.IO.Path.GetFileName(path)}” couldn't be opened", ex.Message);
            if (Session == null && Application.Current.Windows.OfType<MainWindow>().Count() > 1) Close();
        }
        finally
        {
            IsLoading = false;
            Busy.Visibility = Visibility.Collapsed;
        }
    }

    void Attach(DocSession s)
    {
        if (Session != null)
        {
            Session.PropertyChanged -= Session_PropertyChanged;
            Session.AnnotationsChanged -= Session_AnnotationsChanged;
            Session.StructureChanged -= Session_StructureChanged;
            Session.Close();
        }
        Session = s;
        ResolveDarkPages(s);
        s.PropertyChanged += Session_PropertyChanged;
        s.AnnotationsChanged += Session_AnnotationsChanged;
        s.StructureChanged += Session_StructureChanged;
        View.Attach(s);
        Thumbs.Session = s;
        Sheet.Session = s;
        Toc.ItemsSource = s.Outline;
        ClearSearch();
        Welcome.Visibility = Visibility.Collapsed;
        _notesDirty = true;
        ApplySidebar();
        UpdateTitle();
        UpdateEnabled();
        UpdateDarkPagesButtons();
        Keyboard.Focus(View);
    }

    void Session_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocSession.IsDirty) or nameof(DocSession.Subtitle) or nameof(DocSession.DisplayName)) UpdateTitle();
        if (e.PropertyName is nameof(DocSession.CanUndo) or nameof(DocSession.CanRedo)) UpdateEnabled();
    }

    void Session_AnnotationsChanged(PageModel p)
    {
        _notesDirty = true;
        if (_side == SideMode.Notes) Dispatcher.BeginInvoke(RebuildNotes, System.Windows.Threading.DispatcherPriority.Background);
    }

    void Session_StructureChanged()
    {
        Toc.ItemsSource = Session.Outline;
        _notesDirty = true;
        if (_side == SideMode.Notes) RebuildNotes();
        UpdateTitle(true);
    }

    void UpdateTitle(bool syncThumbs = false)
    {
        if (Session == null)
        {
            TitleText.Text = "Clearleaf";
            SubtitleText.Text = "Version " + App.Version;
            Title = $"Clearleaf {App.Version}";
            DocTools.IsEnabled = false;
            return;
        }
        DocTools.IsEnabled = true;
        TitleText.Text = Session.DisplayName;
        int n = Session.Pages.Count, cur = View.CurrentPageIndex + 1;
        SubtitleText.Text = (n == 1 ? "1 page" : $"Page {Math.Min(cur, n)} of {n}") + (Session.IsDirty ? "  ·  Edited" : "");
        Title = $"{(Session.IsDirty ? "• " : "")}{Session.DisplayName} - Clearleaf {App.Version}";
        if (syncThumbs && n > 0 && !_syncingThumbs && Thumbs.SelectedItems.Count <= 1)
        {
            var page = Session.Pages[Math.Clamp(cur - 1, 0, n - 1)];
            if (Thumbs.SelectedItem != page)
            {
                _syncingThumbs = true;
                Thumbs.SelectedItem = page;
                Thumbs.ScrollToPage(page);
                _syncingThumbs = false;
            }
        }
    }

    void UpdateEnabled()
    {
        bool doc = Session != null;
        MiSave.IsEnabled = MiSaveAs.IsEnabled = MiPrint.IsEnabled = MiInfo.IsEnabled = MiExportPng.IsEnabled = doc;
        MiReveal.IsEnabled = doc && Session.FilePath != null;
        MiUndo.IsEnabled = doc && Session.CanUndo;
        MiRedo.IsEnabled = doc && Session.CanRedo;
        MiUndo.Header = doc && Session.CanUndo ? "_Undo " + Session.UndoName : "_Undo";
        MiRedo.Header = doc && Session.CanRedo ? "_Redo " + Session.RedoName : "_Redo";
        BtnCrop.IsEnabled = MiCrop.IsEnabled = doc && View.HasRectSelection;
        MarkupBar.IsEnabled = doc;
        BtnHighlight.IsEnabled = BtnHighlightMenu.IsEnabled = BtnMarkup.IsEnabled = doc;
    }

    void EditMenu_Opened(object sender, RoutedEventArgs e) => UpdateEnabled();

    // ------------------------------------------------------------------ recent

    void RefreshRecent()
    {
        var items = _settings.RecentFiles.Where(File.Exists).Take(8)
            .Select(p => new { Path = p, Name = System.IO.Path.GetFileName(p), Folder = System.IO.Path.GetDirectoryName(p) }).ToList();
        RecentList.ItemsSource = items.Take(6).ToList();
        RecentHeader.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentMenu.Items.Clear();
        foreach (var it in items)
        {
            var mi = new MenuItem { Header = it.Name.Replace("_", "__"), ToolTip = it.Path };
            var path = it.Path;
            mi.Click += (_, _) => App.OpenFile(path);
            RecentMenu.Items.Add(mi);
        }
        if (items.Count > 0)
        {
            RecentMenu.Items.Add(new Separator());
            var clear = new MenuItem { Header = "Clear Menu" };
            clear.Click += (_, _) => { _settings.RecentFiles.Clear(); _settings.Save(); RefreshRecent(); };
            RecentMenu.Items.Add(clear);
        }
        RecentMenu.IsEnabled = items.Count > 0;
    }

    void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string p) App.OpenFile(p);
    }

    // ------------------------------------------------------------------ title bar menus

    /// <summary>
    /// The menus are declared in XAML as a normal Menu, then re-hosted as title-bar buttons that drop
    /// down the same items. WPF's Fluent top-level menu items don't render in a custom title bar.
    /// </summary>
    void BuildMenuButtons()
    {
        foreach (var top in MainMenu.Items.OfType<MenuItem>().ToList())
        {
            var label = ((string)top.Header).Replace("_", "");
            var cm = new ContextMenu { Placement = PlacementMode.Bottom };
            foreach (var child in top.Items.Cast<object>().ToList())
            {
                top.Items.Remove(child);
                cm.Items.Add(child);
            }
            var btn = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12.5 },
                Style = (Style)FindResource("ToolButton"),
                Height = 30, MinWidth = 0, Padding = new Thickness(9, 0, 9, 0),
                ContextMenu = cm
            };
            cm.PlacementTarget = btn;
            if (label == "Edit") cm.Opened += (_, _) => UpdateEnabled();
            btn.Click += (_, _) => { cm.IsOpen = true; };
            MenuButtons.Children.Add(btn);
            _menus[label] = btn;
        }
    }
    readonly Dictionary<string, Button> _menus = new();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Alt+F, Alt+E, ... open the title-bar menus like a classic menu bar.
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey != Key.None)
        {
            var name = e.SystemKey switch { Key.F => "File", Key.E => "Edit", Key.V => "View", Key.G => "Go", Key.T => "Tools", Key.H => "Help", _ => null };
            if (name != null && _menus.TryGetValue(name, out var b)) { b.ContextMenu.IsOpen = true; e.Handled = true; return; }
        }
        base.OnKeyDown(e);
    }

    // ------------------------------------------------------------------ keyboard

    void BuildInputBindings()
    {
        void K(Key key, ModifierKeys mods, Action a) => InputBindings.Add(new KeyBinding(new Relay(a), key, mods));
        var C = ModifierKeys.Control; var CS = ModifierKeys.Control | ModifierKeys.Shift; var CA = ModifierKeys.Control | ModifierKeys.Alt;
        K(Key.O, C, () => Open_Click(null, null));
        K(Key.S, C, () => Save_Click(null, null));
        K(Key.S, CS, () => SaveAs_Click(null, null));
        K(Key.P, C, () => Print_Click(null, null));
        K(Key.W, C, Close);
        K(Key.N, C, () => NewFromClipboard_Click(null, null));
        K(Key.I, C, () => Info_Click(null, null));
        K(Key.F, C, () => Find_Click(null, null));
        K(Key.F3, ModifierKeys.None, () => FindNext_Click(null, null));
        K(Key.F3, ModifierKeys.Shift, () => FindPrev_Click(null, null));
        K(Key.G, C, () => GoToPage_Click(null, null));
        K(Key.Z, C, () => Undo_Click(null, null));
        K(Key.Y, C, () => Redo_Click(null, null));
        K(Key.Z, CS, () => Redo_Click(null, null));
        K(Key.C, C, () => Copy_Click(null, null));
        K(Key.V, C, () => Paste_Click(null, null));
        K(Key.A, C, () => SelectAll_Click(null, null));
        K(Key.OemPlus, C, () => View.ZoomIn());
        K(Key.Add, C, () => View.ZoomIn());
        K(Key.OemMinus, C, () => View.ZoomOut());
        K(Key.Subtract, C, () => View.ZoomOut());
        K(Key.D0, C, () => View.ActualSize());
        K(Key.NumPad0, C, () => View.ActualSize());
        K(Key.D9, C, () => View.SetZoomMode(Views.ZoomMode.FitPage));
        K(Key.D8, C, () => View.SetZoomMode(Views.ZoomMode.FitWidth));
        K(Key.R, C, () => RotateRight_Click(null, null));
        K(Key.L, C, () => RotateLeft_Click(null, null));
        K(Key.K, C, () => Crop_Click(null, null));
        K(Key.A, CS, () => MarkupToggle_Click(null, null));
        K(Key.H, CS, () => HighlightSel_Click(null, null));
        K(Key.N, CS, () => AddNote_Click(null, null));
        K(Key.D1, CA, () => SetSide(SideMode.Hidden));
        K(Key.D2, CA, () => SetSide(SideMode.Thumbnails));
        K(Key.D3, CA, () => SetSide(SideMode.Toc));
        K(Key.D4, CA, () => SetSide(SideMode.Notes));
        K(Key.D6, CA, () => ContactSheet_Click(null, null));
        K(Key.F11, ModifierKeys.None, () => FullScreen_Click(null, null));
        K(Key.D, CS, () => DarkPages_Click(null, null));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _fullScreen) { FullScreen_Click(null, null); e.Handled = true; return; }
        if (e.Key == Key.Escape && _contactSheet && !SearchBox.IsKeyboardFocused) { SetContactSheet(false); e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }

    // ------------------------------------------------------------------ file commands

    void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PDF documents (*.pdf)|*.pdf|All files (*.*)|*.*", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames) App.OpenFile(f);
    }

    async void NewFromClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                foreach (var f in Clipboard.GetFileDropList().Cast<string>().Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))) App.OpenFile(f);
                return;
            }
            if (!Clipboard.ContainsImage()) { Dialogs.Error(this, "Nothing to make a PDF from", "Copy an image or a screenshot first, then choose New from Clipboard."); return; }
            var img = Clipboard.GetImage();
            var conv = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);
            for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            var bytes = await PdfWorker.Shared.Run(() =>
            {
                using var d = PdfDoc.CreateEmpty();
                d.InsertImage(px, w, h, 0);
                return d.SaveRaw();
            }, PdfWorker.High);
            var target = Session == null && !IsLoading ? this : new MainWindow();
            if (!target.IsVisible) target.Show();
            target.Attach(await DocSession.FromBytesAsync(bytes));
        }
        catch (Exception ex) { Dialogs.Error(this, "Couldn't paste that", ex.Message); }
    }

    async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync(false);
    async void SaveAs_Click(object sender, RoutedEventArgs e) => await SaveAsync(true);

    async Task<bool> SaveAsync(bool saveAs)
    {
        if (Session == null) return false;
        string path = Session.FilePath;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PDF document (*.pdf)|*.pdf",
                FileName = Session.FilePath == null ? "Untitled.pdf" : System.IO.Path.GetFileName(Session.FilePath),
                InitialDirectory = Session.FilePath == null ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) : System.IO.Path.GetDirectoryName(Session.FilePath)
            };
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        if (Session.HasPendingRedactions)
        {
            int c = Dialogs.Ask(this, "Apply redactions and save?",
                "Content under the black boxes will be removed permanently. Pages with redactions are saved as images, so their text can no longer be selected.",
                "Redact and Save", "Cancel");
            if (c != 0) return false;
            await Session.ApplyRedactionsAsync();
        }
        try
        {
            BusyText.Text = "Saving...";
            Busy.Visibility = Visibility.Visible;
            await Session.SaveAsync(path);
            if (Session.DarkPagesExplicit) _settings.SetDarkPagesFor(Session.FilePath, Session.DarkPages);
            _settings.AddRecent(Session.FilePath);
            RefreshRecent();
            UpdateTitle();
            UpdateEnabled();
            View.ShowHud("Saved");
            return true;
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "The document couldn't be saved", ex is UnauthorizedAccessException or IOException
                ? ex.Message + "\n\nIf the file is open in another app, close it there or use Save As."
                : ex.Message);
            return false;
        }
        finally { Busy.Visibility = Visibility.Collapsed; }
    }

    async void ExportImage_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        int page = View.CurrentPageIndex;
        var stem = System.IO.Path.GetFileNameWithoutExtension(Session.DisplayName);
        var dlg = new SaveFileDialog { Filter = "PNG image (*.png)|*.png|JPEG image (*.jpg)|*.jpg", FileName = $"{stem} - page {page + 1}.png" };
        if (dlg.ShowDialog(this) != true) return;
        try { await Printing.ExportImageAsync(Session, page, dlg.FileName); View.ShowHud("Exported"); }
        catch (Exception ex) { Dialogs.Error(this, "Couldn't export the page", ex.Message); }
    }

    async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        try { await Printing.PrintAsync(this, Session); }
        catch (Exception ex) { Dialogs.Error(this, "Printing failed", ex.Message); }
    }

    async void Info_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        var meta = await Session.Run(d => d.Metadata(), PdfWorker.High);
        var rows = new List<(string, string)> { ("File", Session.DisplayName) };
        if (Session.FilePath != null)
        {
            rows.Add(("Location", System.IO.Path.GetDirectoryName(Session.FilePath)));
            try { rows.Add(("Size", FormatSize(new FileInfo(Session.FilePath).Length))); } catch { }
        }
        rows.Add(("Pages", Session.Pages.Count.ToString()));
        var g = Session.Pages[View.CurrentPageIndex].Geom;
        rows.Add(("Page size", $"{g.DisplayW / 72 * 25.4:0} × {g.DisplayH / 72 * 25.4:0} mm  ({g.DisplayW / 72:0.##} × {g.DisplayH / 72:0.##} in)"));
        foreach (var k in new[] { "Title", "Author", "Subject", "Keywords", "Creator", "Producer", "Version" })
            if (meta.TryGetValue(k, out var v)) rows.Add((k == "Version" ? "PDF version" : k, v));
        if (meta.TryGetValue("CreationDate", out var cd)) rows.Add(("Created", PrettyPdfDate(cd)));
        if (meta.TryGetValue("ModDate", out var md)) rows.Add(("Modified", PrettyPdfDate(md)));
        rows.Add(("Forms", Session.HasForm ? "Fillable" : "None"));
        Dialogs.Info(this, "Document Info", rows);
    }

    static string FormatSize(long b) => b < 1024 * 1024 ? $"{b / 1024.0:0.#} KB" : $"{b / 1024.0 / 1024:0.##} MB";

    static string PrettyPdfDate(string s)
    {
        var t = s.StartsWith("D:") ? s[2..] : s;
        if (t.Length >= 14 && DateTime.TryParseExact(t[..14], "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out var d)) return d.ToString("f");
        if (t.Length >= 8 && DateTime.TryParseExact(t[..8], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out d)) return d.ToString("D");
        return s;
    }

    void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (Session?.FilePath != null) Process.Start("explorer.exe", $"/select,\"{Session.FilePath}\"");
    }

    void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    bool _closingConfirmed;
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingConfirmed || Session == null || !Session.IsDirty) { Persist(); Session?.Close(); return; }
        e.Cancel = true;
        int c = Dialogs.Ask(this, $"Save changes to “{Session.DisplayName}”?", "Your changes will be lost if you don't save them.", "Save", "Don't Save", "Cancel");
        if (c == 0 && !await SaveAsync(false)) return;
        if (c is 0 or 1)
        {
            _closingConfirmed = true;
            Dispatcher.BeginInvoke(Close);
        }
    }

    /// <summary>Drops the less essential toolbar items as the window narrows, so nothing overlaps the caption buttons.</summary>
    void AdaptTitleBar()
    {
        double w = ActualWidth;
        SearchBox.Width = w < 1120 ? 130 : 190;
        var showRotate = w >= 1000 ? Visibility.Visible : Visibility.Collapsed;
        var showZoom = w >= 880 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var el in DocTools.Children.OfType<FrameworkElement>())
        {
            switch (el.Tag as string)
            {
                case "rotate": el.Visibility = showRotate; break;
                case "zoom": el.Visibility = showZoom; break;
            }
        }
    }

    void Persist()
    {
        if (!IsLoaded || ActualWidth < MinWidth) return; // never shown (self-test) or not laid out yet
        if (WindowState == WindowState.Normal) { _settings.WindowWidth = ActualWidth; _settings.WindowHeight = ActualHeight; }
        if (_side != SideMode.Search) _settings.SidebarMode = _side.ToString();
        _settings.DisplayMode = View.Mode.ToString();
        _settings.MarkupBarVisible = MarkupBar.Visibility == Visibility.Visible;
        _settings.MarkupStyle = View.MarkupStyle.ToString();
        _settings.Save();
    }

    // ------------------------------------------------------------------ drag and drop onto the window

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var pdfs = files.Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
        if (Session == null && pdfs.Count > 0) { _ = LoadAsync(pdfs[0]); pdfs.RemoveAt(0); }
        foreach (var f in pdfs) App.OpenFile(f);
    }

    static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".webp" };

    async Task InsertFilesAsync(int index, string[] files)
    {
        if (Session == null) return;
        foreach (var f in files)
        {
            try
            {
                var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                int before = Session.Pages.Count;
                if (ext == ".pdf")
                {
                    var bytes = await File.ReadAllBytesAsync(f);
                    try { await Session.InsertPdfAsync(bytes, index); }
                    catch (PasswordRequiredException)
                    {
                        var pw = Dialogs.Prompt(this, "This PDF is protected", $"Enter the password for “{System.IO.Path.GetFileName(f)}”.", "", true);
                        if (pw == null) continue;
                        await Session.InsertPdfAsync(bytes, index, pw);
                    }
                }
                else if (ImageExt.Contains(ext))
                {
                    var frame = BitmapFrame.Create(new Uri(f), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                    await Session.InsertImageAsync(frame, index);
                }
                else continue;
                index += Session.Pages.Count - before;
            }
            catch (Exception ex) { Dialogs.Error(this, $"Couldn't insert “{System.IO.Path.GetFileName(f)}”", ex.Message); }
        }
    }

    // ------------------------------------------------------------------ edit commands

    async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null || SearchBox.IsKeyboardFocused) return;
        await Session.UndoAsync();
        UpdateEnabled();
    }

    async void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null || SearchBox.IsKeyboardFocused) return;
        await Session.RedoAsync();
        UpdateEnabled();
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBox.IsKeyboardFocused) { SearchBox.Copy(); return; }
        View.Copy();
    }

    void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBox.IsKeyboardFocused) { SearchBox.Paste(); return; }
        View.Paste();
    }

    async void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBox.IsKeyboardFocused) { SearchBox.SelectAll(); return; }
        if (Thumbs.IsKeyboardFocusWithin || Sheet.IsKeyboardFocusWithin) { (Thumbs.IsKeyboardFocusWithin ? Thumbs : Sheet).SelectAll(); return; }
        await View.SelectAllAsync();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (View.DeleteSelection()) return;
        DeletePages_Click(sender, e);
    }

    void DeletePages_Click(object sender, RoutedEventArgs e)
    {
        var list = _contactSheet ? Sheet : Thumbs;
        var pages = list.SelectedPages;
        if (pages.Count == 0 && Session?.Pages.Count > 0) pages = new() { Session.Pages[View.CurrentPageIndex] };
        _ = DeletePagesAsync(pages);
    }

    async Task DeletePagesAsync(IList<PageModel> pages)
    {
        if (Session == null || pages.Count == 0) return;
        if (pages.Count >= Session.Pages.Count) { Dialogs.Error(this, "A PDF needs at least one page", "Select fewer pages to delete."); return; }
        await Session.DeleteAsync(pages);
    }

    void Find_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void FindNext_Click(object sender, RoutedEventArgs e) => StepHit(+1);
    void FindPrev_Click(object sender, RoutedEventArgs e) => StepHit(-1);

    void InsertFile_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        var dlg = new OpenFileDialog { Filter = "PDFs and images|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All files|*.*", Multiselect = true };
        if (dlg.ShowDialog(this) == true) _ = InsertFilesAsync(InsertionPoint(), dlg.FileNames);
    }

    void InsertImage_Click(object sender, RoutedEventArgs e) => InsertFile_Click(sender, e);

    void InsertBlank_Click(object sender, RoutedEventArgs e)
    {
        if (Session != null) _ = Session.InsertBlankAsync(InsertionPoint());
    }

    int InsertionPoint()
    {
        var sel = (_contactSheet ? Sheet : Thumbs).SelectedPages;
        if (sel.Count > 0) return Session.Pages.IndexOf(sel[^1]) + 1;
        return View.CurrentPageIndex + 1;
    }

    void InsertMenu_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        m.Items.Add(MI("Page from File...", () => InsertFile_Click(null, null)));
        m.Items.Add(MI("Blank Page", () => InsertBlank_Click(null, null)));
        m.Items.Add(MI("Image...", () => InsertImage_Click(null, null)));
        m.IsOpen = true;
    }

    // ------------------------------------------------------------------ view commands

    void ZoomIn_Click(object sender, RoutedEventArgs e) => View.ZoomIn();
    void ZoomOut_Click(object sender, RoutedEventArgs e) => View.ZoomOut();
    void ActualSize_Click(object sender, RoutedEventArgs e) => View.ActualSize();
    void FitPage_Click(object sender, RoutedEventArgs e) => View.SetZoomMode(Views.ZoomMode.FitPage);
    void FitWidth_Click(object sender, RoutedEventArgs e) => View.SetZoomMode(Views.ZoomMode.FitWidth);

    void ModeContinuous_Click(object sender, RoutedEventArgs e) => SetDisplay(DisplayMode.Continuous);
    void ModeSingle_Click(object sender, RoutedEventArgs e) => SetDisplay(DisplayMode.SinglePage);
    void ModeTwo_Click(object sender, RoutedEventArgs e) => SetDisplay(DisplayMode.TwoPages);

    void SetDisplay(DisplayMode m)
    {
        View.SetMode(m);
        MiContinuous.IsChecked = m == DisplayMode.Continuous;
        MiSingle.IsChecked = m == DisplayMode.SinglePage;
        MiTwo.IsChecked = m == DisplayMode.TwoPages;
    }

    /// <summary>
    /// Dark Pages belongs to each PDF. A file keeps the choice made for it last time; a file with no
    /// choice yet follows the "Follow Windows Theme" default.
    /// </summary>
    void ResolveDarkPages(DocSession s)
    {
        if (s.DarkPagesExplicit) return;
        var chosen = _settings.DarkPagesFor(s.FilePath);
        s.DarkPagesExplicit = chosen.HasValue;
        s.DarkPages = chosen ?? App.DefaultDarkPages;
    }

    void DarkPages_Click(object sender, RoutedEventArgs e)
    {
        UpdateDarkPagesButtons(); // undo the button's own toggle until the state is applied
        if (Session == null) return;
        Session.DarkPages = !Session.DarkPages;
        Session.DarkPagesExplicit = true;
        _settings.SetDarkPagesFor(Session.FilePath, Session.DarkPages);
        ApplyDarkPagesToView();
        View.ShowHud(Session.DarkPages ? "Dark Pages On" : "Dark Pages Off");
    }

    void DarkFollow_Click(object sender, RoutedEventArgs e)
    {
        _settings.DarkPagesFollowSystem = !_settings.DarkPagesFollowSystem;
        _settings.Save();
        App.RefreshDarkPagesDefaults();
    }

    /// <summary>The theme or the default changed: documents without their own choice follow it.</summary>
    public void OnDarkPagesDefaultChanged()
    {
        if (Session != null && !Session.DarkPagesExplicit && Session.DarkPages != App.DefaultDarkPages)
        {
            Session.DarkPages = App.DefaultDarkPages;
            ApplyDarkPagesToView();
        }
        UpdateDarkPagesButtons();
    }

    void ApplyDarkPagesToView()
    {
        View.ApplyDarkPages();
        Session?.RefreshAllVisuals();
        UpdateDarkPagesButtons();
    }

    void UpdateDarkPagesButtons()
    {
        bool on = Session?.DarkPages == true;
        BtnDark.IsChecked = on;
        MiDarkPages.IsChecked = on;
        MiDarkFollow.IsChecked = _settings.DarkPagesFollowSystem;
    }

    void NextPage_Click(object sender, RoutedEventArgs e) => View.GoToPage(View.CurrentPageIndex + 1);
    void PrevPage_Click(object sender, RoutedEventArgs e) => View.GoToPage(View.CurrentPageIndex - 1);
    void FirstPage_Click(object sender, RoutedEventArgs e) => View.GoToPage(0);
    void LastPage_Click(object sender, RoutedEventArgs e) { if (Session != null) View.GoToPage(Session.Pages.Count - 1); }

    void GoToPage_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        var s = Dialogs.Prompt(this, "Go to Page", $"Enter a page number from 1 to {Session.Pages.Count}.", (View.CurrentPageIndex + 1).ToString());
        if (int.TryParse(s, out int n)) View.GoToPage(n - 1, animate: false);
    }

    bool _fullScreen;
    WindowState _stateBeforeFull;
    void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            _stateBeforeFull = WindowState;
            TitleBar.Visibility = Visibility.Collapsed;
            Root.RowDefinitions[0].Height = new GridLength(0);
            MarkupBar.Visibility = Visibility.Collapsed;
            SidebarCol.Width = new GridLength(0);
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            View.ShowHud("Press Esc to exit full screen");
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            TitleBar.Visibility = Visibility.Visible;
            Root.RowDefinitions[0].Height = new GridLength(46);
            SetMarkupBar(BtnMarkup.IsChecked == true);
            ApplySidebar();
            WindowState = _stateBeforeFull;
        }
    }

    // ------------------------------------------------------------------ sidebar

    void SidebarButton_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        void Add(string h, string g, SideMode mode, bool check) { var mi = MI(h, () => SetSide(mode), g); mi.IsCheckable = true; mi.IsChecked = check; m.Items.Add(mi); }
        Add("Hide Sidebar", "Ctrl+Alt+1", SideMode.Hidden, _side == SideMode.Hidden && !_contactSheet);
        Add("Thumbnails", "Ctrl+Alt+2", SideMode.Thumbnails, _side == SideMode.Thumbnails && !_contactSheet);
        Add("Table of Contents", "Ctrl+Alt+3", SideMode.Toc, _side == SideMode.Toc);
        Add("Highlights and Notes", "Ctrl+Alt+4", SideMode.Notes, _side == SideMode.Notes);
        m.Items.Add(new Separator());
        var cs = MI("Contact Sheet", () => ContactSheet_Click(null, null), "Ctrl+Alt+6");
        cs.IsCheckable = true; cs.IsChecked = _contactSheet;
        m.Items.Add(cs);
        m.IsOpen = true;
    }

    void SideHide_Click(object s, RoutedEventArgs e) => SetSide(SideMode.Hidden);
    void SideThumbs_Click(object s, RoutedEventArgs e) => SetSide(SideMode.Thumbnails);
    void SideToc_Click(object s, RoutedEventArgs e) => SetSide(SideMode.Toc);
    void SideNotes_Click(object s, RoutedEventArgs e) => SetSide(SideMode.Notes);

    void SetSide(SideMode m)
    {
        if (_contactSheet) SetContactSheet(false);
        if (m == SideMode.Hidden && _side == SideMode.Hidden) m = SideMode.Thumbnails;
        _side = m;
        ApplySidebar();
    }

    void ApplySidebar()
    {
        bool hidden = _side == SideMode.Hidden || _contactSheet || _fullScreen;
        SidebarCol.Width = hidden ? new GridLength(0) : new GridLength(Math.Max(120, _settings.SidebarWidth));
        Splitter.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        Sidebar.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        Thumbs.Visibility = _side == SideMode.Thumbnails ? Visibility.Visible : Visibility.Collapsed;
        Toc.Visibility = _side == SideMode.Toc ? Visibility.Visible : Visibility.Collapsed;
        NotesList.Visibility = _side == SideMode.Notes ? Visibility.Visible : Visibility.Collapsed;
        SearchList.Visibility = _side == SideMode.Search ? Visibility.Visible : Visibility.Collapsed;
        SidebarHeader.Visibility = _side is SideMode.Search or SideMode.Notes or SideMode.Toc ? Visibility.Visible : Visibility.Collapsed;
        SidebarHeaderClose.Visibility = _side == SideMode.Search ? Visibility.Visible : Visibility.Collapsed;
        SidebarEmpty.Visibility = Visibility.Collapsed;
        MainArea.BorderThickness = hidden ? new Thickness(0, 1, 0, 0) : new Thickness(1, 1, 0, 0);
        MainArea.CornerRadius = hidden ? new CornerRadius(0) : new CornerRadius(8, 0, 0, 0);
        if (Session == null) return;
        switch (_side)
        {
            case SideMode.Toc:
                SidebarHeaderText.Text = "Contents";
                if (Session.Outline.Count == 0) { SidebarEmpty.Text = "This document has no table of contents."; SidebarEmpty.Visibility = Visibility.Visible; }
                break;
            case SideMode.Notes:
                RebuildNotes();
                break;
            case SideMode.Search:
                SidebarHeaderText.Text = _hits.Count == 1 ? "1 match" : $"{_hits.Count} matches";
                break;
        }
    }

    void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _settings.SidebarWidth = SidebarCol.ActualWidth;
        Thumbs.Tag = Math.Max(70, Math.Round(SidebarCol.ActualWidth - 70));
    }

    void ContactSheet_Click(object sender, RoutedEventArgs e) => SetContactSheet(!_contactSheet);

    void SetContactSheet(bool on)
    {
        if (Session == null) return;
        _contactSheet = on;
        Sheet.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        View.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on && Session.Pages.Count > 0) { Sheet.SelectedItem = Session.Pages[View.CurrentPageIndex]; Sheet.ScrollToPage((PageModel)Sheet.SelectedItem); Sheet.Focus(); }
        ApplySidebar();
    }

    void Sheet_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Sheet.SelectedItem is PageModel p)
        {
            SetContactSheet(false);
            View.GoToPage(Session.Pages.IndexOf(p), animate: false);
        }
    }

    void Thumbs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingThumbs || Session == null) return;
        if (Thumbs.SelectedItems.Count == 1 && Thumbs.SelectedItem is PageModel p)
        {
            _syncingThumbs = true;
            View.GoToPage(Session.Pages.IndexOf(p));
            _syncingThumbs = false;
        }
    }

    void PageList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var list = (PageListBox)sender;
        var m = list.ContextMenu;
        m.Items.Clear();
        var pages = list.SelectedPages;
        if (Session == null || pages.Count == 0) { e.Handled = true; return; }
        string what = pages.Count == 1 ? "Page" : $"{pages.Count} Pages";
        m.Items.Add(MI("Rotate Left", () => _ = Session.RotateAsync(pages, -1), "Ctrl+L"));
        m.Items.Add(MI("Rotate Right", () => _ = Session.RotateAsync(pages, 1), "Ctrl+R"));
        m.Items.Add(new Separator());
        m.Items.Add(MI("Insert Page from File...", () => InsertFile_Click(null, null)));
        m.Items.Add(MI("Insert Blank Page", () => InsertBlank_Click(null, null)));
        m.Items.Add(MI($"Export {what} as PDF...", () => _ = ExportPagesAsync(pages)));
        m.Items.Add(new Separator());
        m.Items.Add(MI($"Delete {what}", () => _ = DeletePagesAsync(pages), "Del"));
    }

    async Task ExportPagesAsync(List<PageModel> pages)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(Session.DisplayName);
        var dlg = new SaveFileDialog { Filter = "PDF document (*.pdf)|*.pdf", FileName = pages.Count == 1 ? $"{stem} - page {pages[0].Number}.pdf" : $"{stem} - {pages.Count} pages.pdf" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bytes = await Session.ExtractAsync(pages);
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            View.ShowHud("Exported");
        }
        catch (Exception ex) { Dialogs.Error(this, "Couldn't export those pages", ex.Message); }
    }

    void Toc_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is OutlineItem it && it.PageIndex >= 0) View.GoToPage(it.PageIndex);
    }

    void RebuildNotes()
    {
        if (Session == null) return;
        if (!_notesDirty && NotesList.ItemsSource != null) return;
        _notesDirty = false;
        var entries = Session.AllAnnotations()
            .Where(t => t.Annot.Kind is AnnotKind.Highlight or AnnotKind.Underline or AnnotKind.Strikeout or AnnotKind.Note or AnnotKind.TextBox)
            .Select(t => new AnnotEntry
            {
                Page = t.Page, Annot = t.Annot,
                Header = $"Page {t.Page.Number}  ·  {t.Annot.Describe()}",
                Detail = string.IsNullOrWhiteSpace(t.Annot.Text) ? "(empty)" : t.Annot.Text.Replace("\r", " ").Replace("\n", " "),
                Swatch = new SolidColorBrush(Annotation.ToColor(t.Annot.Color))
            }).ToList();
        NotesList.ItemsSource = entries;
        SidebarHeaderText.Text = entries.Count == 1 ? "1 highlight or note" : $"{entries.Count} highlights and notes";
        if (_side == SideMode.Notes && entries.Count == 0)
        {
            SidebarEmpty.Text = Session.Doc != null && !Session.Doc.AllImported ? "Highlights and notes appear here as pages are viewed." : "Highlights and notes you add appear here.";
            SidebarEmpty.Visibility = Visibility.Visible;
        }
        else SidebarEmpty.Visibility = Visibility.Collapsed;
    }

    void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NotesList.SelectedItem is AnnotEntry en) View.RevealAnnotation(en.Page, en.Annot);
    }

    // ------------------------------------------------------------------ search

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchBox.Text.Length == 0 && _hits.Count > 0) ClearSearch();
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var q = SearchBox.Text.Trim();
            if (q.Length == 0) return;
            if (q == _searchQuery && _hits.Count > 0) StepHit(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            else _ = RunSearchAsync(q);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Text = "";
            ClearSearch();
            Keyboard.Focus(View);
            e.Handled = true;
        }
    }

    async Task RunSearchAsync(string q)
    {
        if (Session == null) return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _searchQuery = q;
        _hits.Clear();
        _hitIndex = -1;
        if (_side != SideMode.Search) _sideBeforeSearch = _side;
        if (_contactSheet) SetContactSheet(false);
        _side = SideMode.Search;
        ApplySidebar();
        SidebarHeaderText.Text = "Searching...";
        var s = Session;
        int start = View.CurrentPageIndex;
        var order = Enumerable.Range(0, s.Pages.Count).Select(i => s.Pages[i]).ToList();
        int lastPush = 0;
        foreach (var p in order)
        {
            if (cts.IsCancellationRequested || s != Session) return;
            List<(int Start, int Count)> found;
            try
            {
                var ti = await s.TextAsync(p);
                found = await s.Run(d => d.Search(p.Id, q, false, false), PdfWorker.Normal);
                foreach (var (st, n) in found)
                {
                    string text = ti.Text;
                    int b0 = Math.Max(0, st - 38), a1 = Math.Min(text.Length, st + n + 60);
                    _hits.Add(new SearchHit
                    {
                        Page = p, Start = st, Count = n,
                        Before = (b0 > 0 ? "..." : "") + Clean(text[b0..st]),
                        Match = Clean(text.Substring(st, Math.Min(n, text.Length - st))),
                        After = Clean(text[Math.Min(text.Length, st + n)..a1])
                    });
                }
            }
            catch (InvalidOperationException) { continue; }
            if (cts.IsCancellationRequested) return;
            if (_hitIndex < 0 && _hits.Count > 0)
            {
                _hitIndex = Math.Max(0, _hits.ToList().FindIndex(h => s.Pages.IndexOf(h.Page) >= start));
                if (_hitIndex >= _hits.Count) _hitIndex = 0;
                ShowHit();
            }
            if (_hits.Count - lastPush > 20) { lastPush = _hits.Count; View.SetSearch(_hits, _hitIndex, reveal: false); }
            SidebarHeaderText.Text = $"Searching...  {_hits.Count} found";
        }
        SidebarHeaderText.Text = _hits.Count == 0 ? "No matches" : _hits.Count == 1 ? "1 match" : $"{_hits.Count} matches";
        if (_hits.Count > 0) { if (_hitIndex < 0) _hitIndex = 0; ShowHit(reveal: false); }
        else { View.SetSearch(_hits, -1); SidebarEmpty.Text = $"No results for “{q}”."; SidebarEmpty.Visibility = Visibility.Visible; }
    }

    static string Clean(string s) => s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    void StepHit(int d)
    {
        if (_hits.Count == 0) { if (SearchBox.Text.Length > 0) _ = RunSearchAsync(SearchBox.Text.Trim()); return; }
        _hitIndex = ((_hitIndex + d) % _hits.Count + _hits.Count) % _hits.Count;
        ShowHit();
    }

    bool _showingHit;
    void ShowHit(bool reveal = true)
    {
        _showingHit = true;
        View.SetSearch(_hits, _hitIndex, reveal);
        SearchList.SelectedIndex = _hitIndex;
        if (_hitIndex >= 0) SearchList.ScrollIntoView(_hits[_hitIndex]);
        _showingHit = false;
    }

    void SearchList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showingHit || SearchList.SelectedIndex < 0) return;
        _hitIndex = SearchList.SelectedIndex;
        ShowHit();
    }

    void SearchClose_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        ClearSearch();
    }

    void ClearSearch()
    {
        _searchCts?.Cancel();
        _hits.Clear();
        _hitIndex = -1;
        _searchQuery = "";
        View.SetSearch(_hits, -1);
        if (_side == SideMode.Search) { _side = _sideBeforeSearch; ApplySidebar(); }
    }

    // ------------------------------------------------------------------ tools

    void MarkupToggle_Click(object sender, RoutedEventArgs e) => SetMarkupBar(MarkupBar.Visibility != Visibility.Visible);

    void SetMarkupBar(bool on)
    {
        MarkupBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        BtnMarkup.IsChecked = on;
        MiMarkupBar.IsChecked = on;
        if (!on && View.Tool is not (Tool.Select or Tool.Highlight)) View.SetTool(Tool.Select);
    }

    void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && Enum.TryParse<Tool>(fe.Tag as string, out var t))
            View.SetTool(View.Tool == t && t != Tool.Select ? Tool.Select : t);
        UpdateToolButtons();
    }

    void UpdateToolButtons()
    {
        var t = View.Tool;
        TSelect.IsChecked = t == Tool.Select;
        TRectSelect.IsChecked = t == Tool.RectSelect;
        TRedact.IsChecked = t == Tool.Redact;
        TInk.IsChecked = t == Tool.Ink;
        TShapes.IsChecked = t is Tool.Rect or Tool.Oval or Tool.Line or Tool.Arrow;
        TText.IsChecked = t == Tool.Text;
        TSign.IsChecked = t == Tool.Signature;
        TNote.IsChecked = t == Tool.Note;
        BtnHighlight.IsChecked = t == Tool.Highlight;
        UpdateEnabled();
    }

    void HighlightTool_Click(object sender, RoutedEventArgs e)
    {
        if (View.HasTextSelection) { View.CommitMarkupFromSelection(); UpdateToolButtons(); return; }
        View.SetTool(View.Tool == Tool.Highlight ? Tool.Select : Tool.Highlight);
    }

    void HighlightSel_Click(object sender, RoutedEventArgs e)
    {
        if (View.HasTextSelection) View.CommitMarkupFromSelection();
        else View.SetTool(View.Tool == Tool.Highlight ? Tool.Select : Tool.Highlight);
    }

    void AddNote_Click(object sender, RoutedEventArgs e) => View.AddNoteAtSelection();

    void HighlightMenu_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = BtnHighlight, Placement = PlacementMode.Bottom };
        foreach (var (name, argb) in Palette.Highlight)
        {
            var c = argb;
            var mi = MI(name, () =>
            {
                _settings.HighlightColor = c; View.MarkupStyle = AnnotKind.Highlight; UpdateSwatches();
                if (View.SelectedAnnot?.Kind == AnnotKind.Highlight) View.ApplyStyle(a => a.Color = c, "Change Color");
                if (View.HasTextSelection) View.CommitMarkupFromSelection();
                else View.SetTool(Tool.Highlight);
            });
            mi.Icon = Swatch(c);
            mi.IsCheckable = true;
            mi.IsChecked = View.MarkupStyle == AnnotKind.Highlight && _settings.HighlightColor == c;
            m.Items.Add(mi);
        }
        m.Items.Add(new Separator());
        foreach (var (name, kind) in new[] { ("Underline", AnnotKind.Underline), ("Strikethrough", AnnotKind.Strikeout) })
        {
            var k = kind;
            var mi = MI(name, () =>
            {
                View.MarkupStyle = k; UpdateSwatches();
                if (View.HasTextSelection) View.CommitMarkupFromSelection();
                else View.SetTool(Tool.Highlight);
            });
            mi.IsCheckable = true; mi.IsChecked = View.MarkupStyle == k;
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    void ShapesMenu_Click(object sender, RoutedEventArgs e)
    {
        UpdateToolButtons();
        var m = new ContextMenu { PlacementTarget = TShapes, Placement = PlacementMode.Bottom };
        void Add(string name, Tool t, string data)
        {
            var mi = MI(name, () => View.SetTool(t));
            mi.Icon = new Path { Data = Geometry.Parse(data), Stroke = (Brush)FindResource("FgPrimary"), StrokeThickness = 1.25, Width = 16, Height = 16 };
            mi.IsCheckable = true; mi.IsChecked = View.Tool == t;
            m.Items.Add(mi);
        }
        Add("Rectangle", Tool.Rect, "M2.5,3.5 H13.5 V12.5 H2.5 Z");
        Add("Oval", Tool.Oval, "M8,3 A5.5,5 0 1 1 7.99,3 Z");
        Add("Line", Tool.Line, "M2.5,13.5 L13.5,2.5");
        Add("Arrow", Tool.Arrow, "M2.5,13.5 L13.5,2.5 M8,2.5 H13.5 V8");
        m.IsOpen = true;
    }

    void SignatureMenu_Click(object sender, RoutedEventArgs e)
    {
        UpdateToolButtons();
        if (Session == null) return;
        var m = new ContextMenu { PlacementTarget = TSign, Placement = PlacementMode.Bottom };
        if (MarkupBar.Visibility != Visibility.Visible) { m.PlacementTarget = BtnMarkup; }
        foreach (var sig in _settings.Signatures.ToList())
        {
            var s = sig;
            var mi = new MenuItem { Header = SignaturePreview(s), Command = new Relay(() => { View.PendingSignature = s; View.SetTool(Tool.Signature); View.ShowHud("Click where the signature goes"); }) };
            var del = MI("Delete", () => { _settings.Signatures.Remove(s); _settings.Save(); });
            mi.ContextMenu = new ContextMenu();
            mi.ContextMenu.Items.Add(del);
            m.Items.Add(mi);
        }
        if (_settings.Signatures.Count > 0) m.Items.Add(new Separator());
        m.Items.Add(MI("Create Signature...", () =>
        {
            var w = new SignatureWindow(this);
            if (w.ShowDialog() == true && w.Result != null)
            {
                _settings.Signatures.Insert(0, w.Result);
                _settings.Save();
                View.PendingSignature = w.Result;
                View.SetTool(Tool.Signature);
                View.ShowHud("Click where the signature goes");
            }
        }));
        if (_settings.Signatures.Count > 0)
            m.Items.Add(MI("Delete All Signatures", () =>
            {
                if (Dialogs.Ask(this, "Delete all saved signatures?", "Signatures already placed in documents are not affected.", "Delete", "Cancel") == 0)
                { _settings.Signatures.Clear(); _settings.Save(); }
            }));
        m.IsOpen = true;
    }

    static FrameworkElement SignaturePreview(SavedSignature s)
    {
        const double w = 150;
        var g = new StreamGeometry();
        using (var c = g.Open())
            foreach (var st in s.Strokes.Where(x => x.Count > 0))
            {
                c.BeginFigure(new Point(st[0].X * w, st[0].Y * w), false, false);
                c.PolyLineTo(st.Skip(1).Select(p => new Point(p.X * w, p.Y * w)).ToList(), true, true);
            }
        g.Freeze();
        var path = new Path { Data = g, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = w, Height = Math.Max(20, w * s.Aspect) + 2 };
        path.SetResourceReference(Shape.StrokeProperty, "FgPrimary");
        return new Viewbox { Child = path, Width = 150, Height = 44, Stretch = Stretch.Uniform, Margin = new Thickness(0, 4, 0, 4) };
    }

    void StrokeColor_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        bool text = View.SelectedAnnot?.Kind == AnnotKind.TextBox || View.Tool == Tool.Text;
        foreach (var (name, argb) in Palette.Stroke)
        {
            var c = argb;
            var mi = MI(name, () =>
            {
                if (View.SelectedAnnot != null && !View.SelectedAnnot.IsTextMarkup) View.ApplyStyle(a => a.Color = c, "Change Color");
                if (text) _settings.TextColor = c; else _settings.StrokeColor = c;
                _settings.Save(); UpdateSwatches();
            });
            mi.Icon = Swatch(c);
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    void FillColor_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        m.Items.Add(MI("No Fill", () =>
        {
            if (View.SelectedAnnot?.Kind is AnnotKind.Rect or AnnotKind.Oval or AnnotKind.TextBox) View.ApplyStyle(a => a.Fill = null, "Change Fill");
            _settings.FillColor = null; _settings.Save(); UpdateSwatches();
        }));
        m.Items.Add(new Separator());
        foreach (var (name, argb) in Palette.Stroke)
        {
            var c = argb;
            var mi = MI(name, () =>
            {
                if (View.SelectedAnnot?.Kind is AnnotKind.Rect or AnnotKind.Oval or AnnotKind.TextBox) View.ApplyStyle(a => a.Fill = c, "Change Fill");
                _settings.FillColor = c; _settings.Save(); UpdateSwatches();
            });
            mi.Icon = Swatch(c);
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    void Width_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        foreach (var wv in new[] { 0.5, 1, 2, 3, 5, 8, 12 })
        {
            var w = wv;
            var mi = new MenuItem
            {
                Header = new Border { Width = 90, Height = Math.Max(1, w * 0.9), Background = (Brush)FindResource("FgPrimary"), CornerRadius = new CornerRadius(w / 2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) },
                Command = new Relay(() =>
                {
                    if (View.SelectedAnnot is { } a && a.Kind is AnnotKind.Ink or AnnotKind.Rect or AnnotKind.Oval or AnnotKind.Line or AnnotKind.Arrow or AnnotKind.Signature)
                        View.ApplyStyle(x => x.Width = w, "Change Line Width");
                    _settings.StrokeWidth = w; _settings.Save();
                }),
                IsCheckable = true,
                IsChecked = Math.Abs(_settings.StrokeWidth - w) < 0.01
            };
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    void Font_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        foreach (var sz in new[] { 9.0, 10, 11, 12, 14, 16, 18, 24, 32, 48 })
        {
            var s = sz;
            var mi = MI($"{s} pt", () =>
            {
                if (View.SelectedAnnot?.Kind == AnnotKind.TextBox) View.ApplyStyle(a => a.FontSize = s, "Change Text Size");
                _settings.FontSize = s; _settings.Save();
            });
            mi.IsCheckable = true;
            mi.IsChecked = Math.Abs((View.SelectedAnnot?.Kind == AnnotKind.TextBox ? View.SelectedAnnot.FontSize : _settings.FontSize) - s) < 0.01;
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    void UpdateSwatches()
    {
        HighlightSwatch.Fill = new SolidColorBrush(Annotation.ToColor(View.MarkupStyle switch
        {
            AnnotKind.Underline => 0xFF0A84FF,
            AnnotKind.Strikeout => 0xFFFF3B30,
            _ => _settings.HighlightColor
        }));
        StrokeSwatch.Stroke = new SolidColorBrush(Annotation.ToColor(_settings.StrokeColor));
        if (_settings.FillColor is uint f) { FillSwatch.Fill = new SolidColorBrush(Annotation.ToColor(f)); FillNone.Visibility = Visibility.Collapsed; }
        else { FillSwatch.Fill = Brushes.Transparent; FillNone.Visibility = Visibility.Visible; }
        _settings.MarkupStyle = View.MarkupStyle.ToString();
    }

    void Crop_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        var r = View.RectSelection(out var page);
        if (r is not PRect rect || page == null)
        {
            View.SetTool(Tool.RectSelect);
            SetMarkupBar(true);
            View.ShowHud("Drag a rectangle, then crop");
            return;
        }
        View.ClearRectSelection();
        _ = Session.CropAsync(page, rect);
    }

    async void RotateLeft_Click(object sender, RoutedEventArgs e) => await RotateAsync(-1);
    async void RotateRight_Click(object sender, RoutedEventArgs e) => await RotateAsync(1);

    async Task RotateAsync(int q)
    {
        if (Session == null || Session.Pages.Count == 0) return;
        var list = _contactSheet ? Sheet : Thumbs;
        var pages = list.SelectedPages;
        if (pages.Count == 0 || (!list.IsKeyboardFocusWithin && pages.Count == 1)) pages = new() { Session.Pages[View.CurrentPageIndex] };
        await Session.RotateAsync(pages, q);
    }

    async void ApplyRedactions_Click(object sender, RoutedEventArgs e)
    {
        if (Session == null) return;
        if (!Session.HasPendingRedactions)
        {
            Dialogs.Error(this, "No redactions yet", "Use the Redact tool in the markup toolbar to draw black boxes over what should be removed.");
            return;
        }
        if (Dialogs.Ask(this, "Apply redactions now?", "Content under the boxes is removed permanently and those pages become images. You can still undo until you save.", "Apply", "Cancel") == 0)
            await Session.ApplyRedactionsAsync();
    }

    void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        Dialogs.Info(this, "Keyboard Shortcuts", new (string, string)[]
        {
            ("Ctrl+O / S", "Open, Save"), ("Ctrl+P", "Print"), ("Ctrl+F, F3", "Find, find next"),
            ("Ctrl+Plus/Minus", "Zoom in, zoom out (or Ctrl+scroll, pinch)"), ("Ctrl+0 / 9 / 8", "Actual size, fit page, fit width"),
            ("Ctrl+L / R", "Rotate left, right"), ("Ctrl+Shift+A", "Markup toolbar"), ("Ctrl+Shift+H", "Highlight selected text"),
            ("Ctrl+Shift+N", "Add note"), ("Ctrl+K", "Crop to rectangle selection"), ("Ctrl+Alt+1-4, 6", "Sidebar: hide, thumbnails, contents, notes, contact sheet"),
            ("Space + drag", "Pan the page"), ("Shift while drawing", "Straight lines, squares and circles"), ("Del", "Delete markup or selected pages"),
            ("Ctrl+G", "Go to page"), ("F11", "Full screen")
        });
    }

    void About_Click(object sender, RoutedEventArgs e) => Dialogs.About(this, WelcomeIcon.Source);

    // ------------------------------------------------------------------ helpers

    static MenuItem MI(string header, Action a, string gesture = null) =>
        new() { Header = header, Command = new Relay(a), InputGestureText = gesture };

    static Border Swatch(uint argb) => new()
    {
        Width = 12, Height = 12, CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Annotation.ToColor(argb)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), BorderThickness = new Thickness(0.5)
    };
}
