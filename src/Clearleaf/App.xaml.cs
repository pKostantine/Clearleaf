using System.IO.Pipes;
using System.Reflection;
using System.Runtime;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Clearleaf;

public partial class App : Application
{
    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    static readonly string InstanceKey = "Clearleaf-" + Environment.UserName;
    Mutex _mutex;
    public static bool IsDark { get; private set; }

    /// <summary>Dark Pages for a document nobody has chosen for yet: on only when following a dark Windows theme.</summary>
    public static bool DefaultDarkPages => Services.Settings.Current.DarkPagesFollowSystem && IsDark;

    /// <summary>Lets every window re-check documents that follow the default (theme or setting changed).</summary>
    public static void RefreshDarkPagesDefaults()
    {
        foreach (var w in Current.Windows.OfType<MainWindow>()) w.OnDarkPagesDefaultChanged();
    }
    ResourceDictionary _theme;

    protected override void OnStartup(StartupEventArgs e)
    {
        var args = e.Args;
        if (args.Length >= 1 && args[0] == "--selftest")
        {
            int code = SelfTest.Run(args.Length > 1 ? args[1] : null);
            Shutdown(code);
            return;
        }

        // Second launch: hand the files to the running copy, which opens them instantly.
        // --new-instance (used by run_dev.bat) runs separately from an installed copy that is already open.
        bool separate = args.Contains("--new-instance");
        args = args.Where(a => a != "--new-instance").ToArray();
        bool first = true;
        if (!separate) _mutex = new Mutex(true, InstanceKey, out first);
        if (!separate && !first && ForwardToRunningInstance(args))
        {
            Shutdown(0);
            return;
        }

        try
        {
            var profileDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clearleaf");
            Directory.CreateDirectory(profileDir);
            ProfileOptimization.SetProfileRoot(profileDir);
            ProfileOptimization.StartProfile("startup.profile");
        }
        catch { }

        base.OnStartup(e);
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += (_, ev) =>
        {
            if (ev.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
                Dispatcher.BeginInvoke(ApplyTheme);
        };
        DispatcherUnhandledException += (_, ev) =>
        {
            ev.Handled = true;
            Services.Dialogs.Error(Current?.MainWindow, "Something went wrong", ev.Exception.Message);
        };

        if (first && !separate) StartPipeServer();

        var files = args.Where(File.Exists).ToList();
        if (files.Count == 0) new MainWindow().Show();
        else foreach (var f in files) OpenFile(f);
        CleanupTemp();
    }

    // ------------------------------------------------------------------ windows

    public static void OpenFile(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var w in Current.Windows.OfType<MainWindow>())
        {
            if (string.Equals(w.Session?.FilePath, full, StringComparison.OrdinalIgnoreCase))
            {
                w.Activate();
                return;
            }
        }
        var empty = Current.Windows.OfType<MainWindow>().FirstOrDefault(w => w.Session == null && !w.IsLoading);
        var target = empty ?? new MainWindow();
        if (!target.IsVisible) target.Show();
        target.Activate();
        _ = target.LoadAsync(full);
    }

    // ------------------------------------------------------------------ single instance

    static bool ForwardToRunningInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", InstanceKey, PipeDirection.Out);
            client.Connect(1500);
            using var w = new StreamWriter(client);
            w.Write(string.Join("\n", args.Where(File.Exists).Select(Path.GetFullPath)));
            w.Flush();
            return true;
        }
        catch { return false; }
    }

    void StartPipeServer()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(InstanceKey, PipeDirection.In, 1, PipeTransmissionMode.Byte);
                    server.WaitForConnection();
                    using var r = new StreamReader(server);
                    var msg = r.ReadToEnd();
                    Dispatcher.BeginInvoke(() =>
                    {
                        var files = msg.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(File.Exists).ToList();
                        if (files.Count == 0)
                        {
                            var w = new MainWindow();
                            w.Show();
                            w.Activate();
                        }
                        foreach (var f in files) OpenFile(f);
                    });
                }
                catch { Thread.Sleep(200); }
            }
        }) { IsBackground = true, Name = "Clearleaf open requests" };
        t.Start();
    }

    // ------------------------------------------------------------------ theme

    static bool SystemUsesDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    void ApplyTheme()
    {
        IsDark = SystemUsesDark();
        var d = new ResourceDictionary();
        void B(string key, uint argb) => d[key] = Frozen(argb);
        if (IsDark)
        {
            B("FgPrimary", 0xFFF3F3F5); B("FgSecondary", 0xFFABABB2); B("FgTertiary", 0xFF77777E);
            B("HoverBrush", 0x17FFFFFF); B("PressedBrush", 0x0DFFFFFF); B("CheckedBrush", 0x3A3D9BFF);
            B("AccentBrush", 0xFF3D8BFF); B("AccentText", 0xFF7DB8FF); B("DividerBrush", 0x24FFFFFF);
            B("DocBackgroundBrush", 0xFF1C1C1F); B("ControlBrush", 0x10FFFFFF); B("SearchBrush", 0x12FFFFFF);
            B("SearchFocusBrush", 0xFF202024); B("PageShadowOuterBrush", 0x66000000); B("PageShadowInnerBrush", 0x99000000);
            B("CardBrush", 0xFF2A2A2E); B("WindowFallbackBrush", 0xFF202022); B("ThumbSelectBrush", 0xFF3D8BFF);
            B("SidebarItemHover", 0x12FFFFFF); B("SidebarItemSelected", 0x2A3D8BFF); B("ToolbarBrush", 0x00000000);
        }
        else
        {
            B("FgPrimary", 0xFF1B1B1F); B("FgSecondary", 0xFF5E5E66); B("FgTertiary", 0xFF8C8C94);
            B("HoverBrush", 0x0F000000); B("PressedBrush", 0x1A000000); B("CheckedBrush", 0x220A64D8);
            B("AccentBrush", 0xFF0A64D8); B("AccentText", 0xFF0A5BC4); B("DividerBrush", 0x1C000000);
            B("DocBackgroundBrush", 0xFFE9E9EC); B("ControlBrush", 0xB3FFFFFF); B("SearchBrush", 0x99FFFFFF);
            B("SearchFocusBrush", 0xFFFFFFFF); B("PageShadowOuterBrush", 0x12000000); B("PageShadowInnerBrush", 0x24000000);
            B("CardBrush", 0xFFFFFFFF); B("WindowFallbackBrush", 0xFFF3F3F3); B("ThumbSelectBrush", 0xFF0A64D8);
            B("SidebarItemHover", 0x0C000000); B("SidebarItemSelected", 0x1F0A64D8); B("ToolbarBrush", 0x00000000);
        }
#pragma warning disable WPF0001
        // Keep WPF's Fluent controls (menus, scrollbars, text boxes) on the same theme as our brushes.
        ThemeMode = IsDark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        if (_theme != null) Resources.MergedDictionaries.Remove(_theme);
        _theme = d;
        Resources.MergedDictionaries.Add(d);
        foreach (var w in Windows.OfType<MainWindow>()) w.ApplyFrameTheme();
        Resources["PaperBrush"] = Frozen(0xFFFFFFFF); // each document view overrides this for Dark Pages
        RefreshDarkPagesDefaults();
    }

    static SolidColorBrush Frozen(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    static void CleanupTemp()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "Clearleaf");
            if (!Directory.Exists(dir)) return;
            foreach (var d in Directory.GetDirectories(dir))
                if (Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(d, true);
        }
        catch { }
    }
}
