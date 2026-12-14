using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Clearleaf.Model;

public enum AnnotKind
{
    Highlight, Underline, Strikeout, Ink, Rect, Oval, Line, Arrow, TextBox, Note, Signature, Redact
}

/// <summary>A point in PDF page space (points, origin bottom-left, y up).</summary>
public record struct PPoint(double X, double Y);

/// <summary>An axis-aligned rectangle in PDF page space.</summary>
public record struct PRect(double L, double B, double R, double T)
{
    [JsonIgnore] public double W => R - L;
    [JsonIgnore] public double H => T - B;
    public static PRect FromPoints(PPoint a, PPoint b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    public PRect Inflate(double d) => new(L - d, B - d, R + d, T + d);
    public PRect Offset(double dx, double dy) => new(L + dx, B + dy, R + dx, T + dy);
    public bool Contains(PPoint p) => p.X >= L && p.X <= R && p.Y >= B && p.Y <= T;
    public bool Intersects(PRect o) => o.L < R && o.R > L && o.B < T && o.T > B;
    public PRect Union(PRect o) => new(Math.Min(L, o.L), Math.Min(B, o.B), Math.Max(R, o.R), Math.Max(T, o.T));
}

public sealed class Annotation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AnnotKind Kind { get; set; }
    public uint Color { get; set; } = 0xFFFFD60A;
    public uint? Fill { get; set; }
    public double Width { get; set; } = 2;
    public double FontSize { get; set; } = 14;
    public string Text { get; set; } = "";
    public List<PRect> Rects { get; set; } = new();
    public List<List<PPoint>> Strokes { get; set; } = new();
    public PRect Box { get; set; }
    public PPoint P1 { get; set; }
    public PPoint P2 { get; set; }
    /// <summary>Page rotation (degrees) when a text box was made, so its text stays upright.</summary>
    public int UprightRotation { get; set; }

    [JsonIgnore] public bool IsTextMarkup => Kind is AnnotKind.Highlight or AnnotKind.Underline or AnnotKind.Strikeout;
    [JsonIgnore] public bool IsBoxed => Kind is AnnotKind.Rect or AnnotKind.Oval or AnnotKind.TextBox or AnnotKind.Redact or AnnotKind.Signature or AnnotKind.Note;
    [JsonIgnore] public bool IsLine => Kind is AnnotKind.Line or AnnotKind.Arrow;

    public const double NoteSize = 22;

    public PRect Bounds()
    {
        switch (Kind)
        {
            case AnnotKind.Highlight or AnnotKind.Underline or AnnotKind.Strikeout:
                return Rects.Count == 0 ? default : Rects.Aggregate((a, b) => a.Union(b));
            case AnnotKind.Ink:
                {
                    var pts = Strokes.SelectMany(s => s).ToList();
                    if (pts.Count == 0) return default;
                    return new PRect(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Max(p => p.X), pts.Max(p => p.Y)).Inflate(Width / 2);
                }
            case AnnotKind.Line or AnnotKind.Arrow:
                return PRect.FromPoints(P1, P2).Inflate(Width * 2 + (Kind == AnnotKind.Arrow ? Width * 3 : 0));
            default:
                return Box;
        }
    }

    public void Translate(double dx, double dy)
    {
        Rects = Rects.Select(r => r.Offset(dx, dy)).ToList();
        Strokes = Strokes.Select(s => s.Select(p => new PPoint(p.X + dx, p.Y + dy)).ToList()).ToList();
        Box = Box.Offset(dx, dy);
        P1 = new PPoint(P1.X + dx, P1.Y + dy);
        P2 = new PPoint(P2.X + dx, P2.Y + dy);
    }

    /// <summary>Resize a boxed annotation; signature strokes scale with the box.</summary>
    public void SetBox(PRect nb)
    {
        if (Kind == AnnotKind.Signature && Box.W > 0 && Box.H > 0)
        {
            double sx = nb.W / Box.W, sy = nb.H / Box.H;
            var old = Box;
            Strokes = Strokes.Select(s => s.Select(p => new PPoint(nb.L + (p.X - old.L) * sx, nb.B + (p.Y - old.B) * sy)).ToList()).ToList();
        }
        Box = nb;
    }

    static readonly JsonSerializerOptions Json = new() { IncludeFields = false };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static Annotation FromJson(string s) => JsonSerializer.Deserialize<Annotation>(s, Json);
    public Annotation Clone() => FromJson(ToJson());

    public static Color ToColor(uint argb) => System.Windows.Media.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    public static uint FromColor(Color c) => ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    public string Describe() => Kind switch
    {
        AnnotKind.Highlight => "Highlight",
        AnnotKind.Underline => "Underline",
        AnnotKind.Strikeout => "Strikethrough",
        AnnotKind.Ink => "Drawing",
        AnnotKind.Rect => "Rectangle",
        AnnotKind.Oval => "Oval",
        AnnotKind.Line => "Line",
        AnnotKind.Arrow => "Arrow",
        AnnotKind.TextBox => "Text",
        AnnotKind.Note => "Note",
        AnnotKind.Signature => "Signature",
        AnnotKind.Redact => "Redaction",
        _ => "Markup"
    };
}

/// <summary>Preset colours shared by the markup tools (Preview's palette, tuned for Windows).</summary>
public static class Palette
{
    public static readonly (string Name, uint Argb)[] Highlight =
    {
        ("Yellow", 0xFFFFD60A), ("Green", 0xFF4CD964), ("Blue", 0xFF5AC8FA), ("Pink", 0xFFFF6FAE), ("Purple", 0xFFBF5AF2)
    };
    public static readonly (string Name, uint Argb)[] Stroke =
    {
        ("Red", 0xFFFF3B30), ("Orange", 0xFFFF9500), ("Yellow", 0xFFFFCC00), ("Green", 0xFF34C759), ("Blue", 0xFF0A84FF),
        ("Purple", 0xFFAF52DE), ("Black", 0xFF1C1C1E), ("Gray", 0xFF8E8E93), ("White", 0xFFFFFFFF)
    };
}
