using System.Windows.Media;

namespace Clearleaf.Model;

/// <summary>
/// Word-wraps text-box contents with Arial's real advance widths. Both the on-screen editor and the
/// PDF writer use this, so a saved text box breaks its lines exactly where it did on screen.
/// Arial shares Helvetica's metrics, which is the font written into the PDF.
/// </summary>
public static class TextLayout
{
    static readonly GlyphTypeface Glyphs;
    public static readonly FontFamily Family = new("Arial");

    static TextLayout()
    {
        new Typeface(Family, System.Windows.FontStyles.Normal, System.Windows.FontWeights.Normal, System.Windows.FontStretches.Normal)
            .TryGetGlyphTypeface(out Glyphs);
    }

    public static double Measure(string s, double size)
    {
        if (Glyphs == null) return s.Length * size * 0.5;
        double w = 0;
        foreach (var ch in s)
        {
            if (Glyphs.CharacterToGlyphMap.TryGetValue(ch, out var g)) w += Glyphs.AdvanceWidths[g];
            else w += 0.55;
        }
        return w * size;
    }

    public static List<string> Wrap(string text, double size, double maxWidth)
    {
        var lines = new List<string>();
        foreach (var para in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (para.Length == 0) { lines.Add(""); continue; }
            var words = para.Split(' ');
            var cur = "";
            foreach (var word in words)
            {
                var candidate = cur.Length == 0 ? word : cur + " " + word;
                if (Measure(candidate, size) <= maxWidth || cur.Length == 0 && Measure(word, size) <= maxWidth)
                {
                    cur = candidate;
                    continue;
                }
                if (cur.Length > 0) { lines.Add(cur); cur = ""; }
                // A single word wider than the box breaks between characters.
                var piece = "";
                foreach (var ch in word)
                {
                    if (piece.Length > 0 && Measure(piece + ch, size) > maxWidth) { lines.Add(piece); piece = ""; }
                    piece += ch;
                }
                cur = piece;
            }
            lines.Add(cur);
        }
        return lines;
    }

    public static double Height(int lines, double size) =>
        2 * Engine.AnnotWriter.TextPad + Math.Max(1, lines) * Engine.AnnotWriter.LineHeight * size;
}
