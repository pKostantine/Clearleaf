namespace Clearleaf.Engine;

/// <summary>
/// "Dark Pages": flips each pixel's lightness while keeping its hue and saturation, so white paper
/// turns charcoal and black text turns light, but red stays red and a yellow highlight stays yellow.
/// Photos and other images on the page are left untouched (they are copied back after the pass).
/// Only the screen is affected; saving, printing and export always use the real colours.
/// </summary>
public static unsafe class DarkFilter
{
    // Paper lands on #1F1F21-ish rather than pure black, and ink on a soft off-white.
    const double Lo = 0.115, Hi = 0.905;
    static readonly byte[] GrayLut = BuildLut();

    static byte[] BuildLut()
    {
        var lut = new byte[256];
        for (int l = 0; l < 256; l++) lut[l] = (byte)Math.Round(255 * (Lo + (Hi - Lo) * (1 - l / 255.0)));
        return lut;
    }

    /// <summary>Lightness inversion for one colour (also used for markup ink on dark pages).</summary>
    public static (byte R, byte G, byte B) Map(byte r, byte g, byte b)
    {
        int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
        int l = (mx + mn) >> 1;
        int d = GrayLut[l] - l;
        return ((byte)Math.Clamp(r + d, 0, 255), (byte)Math.Clamp(g + d, 0, 255), (byte)Math.Clamp(b + d, 0, 255));
    }

    public static void Apply(byte[] buf, int w, int h, int stride, IReadOnlyList<(int X, int Y, int W, int H)> keep)
    {
        // Save the image regions so they can be restored unchanged.
        var saved = new List<(int X, int Y, int W, int H, byte[] Data)>();
        foreach (var (x0, y0, rw, rh) in keep)
        {
            int x = Math.Max(0, x0), y = Math.Max(0, y0);
            int x1 = Math.Min(w, x0 + rw), y1 = Math.Min(h, y0 + rh);
            if (x1 <= x || y1 <= y) continue;
            int cw = x1 - x, ch = y1 - y;
            var data = new byte[cw * 4 * ch];
            for (int row = 0; row < ch; row++) Buffer.BlockCopy(buf, (y + row) * stride + x * 4, data, row * cw * 4, cw * 4);
            saved.Add((x, y, cw, ch, data));
        }

        var lut = GrayLut;
        fixed (byte* p0 = buf)
        {
            for (int y = 0; y < h; y++)
            {
                byte* p = p0 + y * stride;
                for (int x = 0; x < w; x++, p += 4)
                {
                    byte b = p[0], g = p[1], r = p[2];
                    if (r == g && g == b) { byte v = lut[r]; p[0] = p[1] = p[2] = v; continue; }
                    int mx = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    int mn = r < g ? (r < b ? r : b) : (g < b ? g : b);
                    int l = (mx + mn) >> 1;
                    int d = lut[l] - l;
                    int nr = r + d, ng = g + d, nb = b + d;
                    p[2] = (byte)(nr < 0 ? 0 : nr > 255 ? 255 : nr);
                    p[1] = (byte)(ng < 0 ? 0 : ng > 255 ? 255 : ng);
                    p[0] = (byte)(nb < 0 ? 0 : nb > 255 ? 255 : nb);
                }
            }
        }

        foreach (var (x, y, cw, ch, data) in saved)
            for (int row = 0; row < ch; row++) Buffer.BlockCopy(data, row * cw * 4, buf, (y + row) * stride + x * 4, cw * 4);
    }
}
