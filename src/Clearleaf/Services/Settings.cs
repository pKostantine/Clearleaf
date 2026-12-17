using System.Text.Json;
using Clearleaf.Model;

namespace Clearleaf.Services;

public sealed class SavedSignature
{
    /// <summary>Strokes normalised so the signature's width is 1; Aspect = height / width.</summary>
    public List<List<PPoint>> Strokes { get; set; } = new();
    public double Aspect { get; set; } = 0.35;
}

public sealed class Settings
{
    public List<string> RecentFiles { get; set; } = new();
    public List<SavedSignature> Signatures { get; set; } = new();
    public double SidebarWidth { get; set; } = 180;
    public string SidebarMode { get; set; } = "Thumbnails";
    public string DisplayMode { get; set; } = "Continuous";
    public uint HighlightColor { get; set; } = 0xFFFFD60A;
    public string MarkupStyle { get; set; } = "Highlight";
    public uint StrokeColor { get; set; } = 0xFFFF3B30;
    public uint? FillColor { get; set; }
    public double StrokeWidth { get; set; } = 2;
    public double FontSize { get; set; } = 14;
    public uint TextColor { get; set; } = 0xFF1C1C1E;
    public double WindowWidth { get; set; } = 1100;
    public double WindowHeight { get; set; } = 820;
    public bool MarkupBarVisible { get; set; }
    /// <summary>Unused since Dark Pages became per document; kept so older settings files still load.</summary>
    public bool DarkPages { get; set; }
    public bool DarkPagesFollowSystem { get; set; }
    /// <summary>Dark Pages choices made for individual PDFs, keyed by full path.</summary>
    public Dictionary<string, bool> DarkPagesByFile { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool? DarkPagesFor(string path) =>
        path != null && DarkPagesByFile.TryGetValue(path, out var v) ? v : null;

    public void SetDarkPagesFor(string path, bool on)
    {
        if (path == null) return;
        DarkPagesByFile.Remove(path);
        DarkPagesByFile[path] = on;
        // Keep the list from growing forever: drop the oldest entries (insertion order).
        while (DarkPagesByFile.Count > 300) DarkPagesByFile.Remove(DarkPagesByFile.Keys.First());
        Save();
    }

    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clearleaf");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    static Settings _current;

    public static Settings Current => _current ??= Load();

    static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }
        catch { }
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 12) RecentFiles.RemoveRange(12, RecentFiles.Count - 12);
        Save();
    }
}
