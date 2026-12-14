using Clearleaf.Interop;
using Clearleaf.Model;

namespace Clearleaf.Engine;

/// <summary>
/// Turns Clearleaf's editable markups into ordinary PDF annotations that Acrobat, Edge,
/// Chrome and macOS Preview all understand. The original model is stored on each annotation
/// under <see cref="PdfDoc.DataKey"/> so Clearleaf can make it editable again on reopen.
/// </summary>
static unsafe class AnnotWriter
{
    public const double TextPad = 4;
    public const double LineHeight = 1.15;
    public const double Ascent = 0.905;

    [ThreadStatic] static IntPtr _unicodeFont;
    [ThreadStatic] static IntPtr _unicodeFontDoc;

    public static void Write(IntPtr doc, IntPtr page, Annotation a, PageGeom g, Func<string, double, double, List<string>> wrap)
    {
        int subtype = a.Kind switch
        {
            AnnotKind.Highlight => Pdfium.ANNOT_HIGHLIGHT,
            AnnotKind.Underline => Pdfium.ANNOT_UNDERLINE,
            AnnotKind.Strikeout => Pdfium.ANNOT_STRIKEOUT,
            AnnotKind.Rect => Pdfium.ANNOT_SQUARE,
            AnnotKind.Oval => Pdfium.ANNOT_CIRCLE,
            AnnotKind.Note => Pdfium.ANNOT_TEXT,
            AnnotKind.TextBox => Pdfium.ANNOT_STAMP,
            _ => Pdfium.ANNOT_INK, // ink, line, arrow, signature
        };
        var h = Pdfium.FPDFPage_CreateAnnot(page, subtype);
        if (h == IntPtr.Zero) return;
        try
        {
            Pdfium.FPDFAnnot_SetFlags(h, Pdfium.ANNOT_FLAG_PRINT);
            uint c = a.Color;
            Pdfium.FPDFAnnot_SetColor(h, Pdfium.COLORTYPE_Color, (c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, 255);

            switch (a.Kind)
            {
                case AnnotKind.Highlight or AnnotKind.Underline or AnnotKind.Strikeout:
                    foreach (var r in a.Rects)
                    {
                        var q = new FS_QUADPOINTSF
                        {
                            x1 = (float)r.L, y1 = (float)r.T, x2 = (float)r.R, y2 = (float)r.T,
                            x3 = (float)r.L, y3 = (float)r.B, x4 = (float)r.R, y4 = (float)r.B
                        };
                        Pdfium.FPDFAnnot_AppendAttachmentPoints(h, ref q);
                    }
                    SetRect(h, a.Bounds());
                    break;

                case AnnotKind.Rect or AnnotKind.Oval:
                    Pdfium.FPDFAnnot_SetBorder(h, 0, 0, (float)a.Width);
                    if (a.Fill is uint f)
                        Pdfium.FPDFAnnot_SetColor(h, Pdfium.COLORTYPE_InteriorColor, (f >> 16) & 0xFF, (f >> 8) & 0xFF, f & 0xFF, 255);
                    SetRect(h, a.Box.Inflate(a.Width / 2));
                    break;

                case AnnotKind.Note:
                    Pdfium.FPDFAnnot_SetStringValue(h, "Contents", a.Text ?? "");
                    Pdfium.FPDFAnnot_SetStringValue(h, "Name", "Comment");
                    SetRect(h, a.Box);
                    break;

                case AnnotKind.TextBox:
                    SetRect(h, a.Box);
                    WriteTextBox(doc, h, a, g, wrap);
                    break;

                default:
                    Pdfium.FPDFAnnot_SetBorder(h, 0, 0, (float)a.Width);
                    foreach (var stroke in InkStrokes(a))
                    {
                        if (stroke.Count == 0) continue;
                        var pts = stroke.Select(p => new FS_POINTF((float)p.X, (float)p.Y)).ToArray();
                        if (pts.Length == 1) pts = new[] { pts[0], new FS_POINTF(pts[0].x + 0.1f, pts[0].y) };
                        fixed (FS_POINTF* pp = pts) Pdfium.FPDFAnnot_AddInkStroke(h, pp, (nuint)pts.Length);
                    }
                    SetRect(h, a.Bounds().Inflate(a.Width));
                    break;
            }
            Pdfium.FPDFAnnot_SetStringValue(h, PdfDoc.DataKey, a.ToJson());
        }
        finally { Pdfium.FPDFPage_CloseAnnot(h); }
    }

    static void SetRect(IntPtr h, PRect r)
    {
        var fr = new FS_RECTF { left = (float)r.L, bottom = (float)r.B, right = (float)r.R, top = (float)r.T };
        Pdfium.FPDFAnnot_SetRect(h, ref fr);
    }

    /// <summary>Strokes for ink-backed kinds; lines and arrows become one or two strokes.</summary>
    public static List<List<PPoint>> InkStrokes(Annotation a)
    {
        if (a.Kind is AnnotKind.Ink or AnnotKind.Signature) return a.Strokes;
        var list = new List<List<PPoint>> { new() { a.P1, a.P2 } };
        if (a.Kind == AnnotKind.Arrow)
        {
            var (l, r) = ArrowHead(a.P1, a.P2, a.Width);
            list.Add(new() { l, a.P2, r });
        }
        return list;
    }

    public static (PPoint Left, PPoint Right) ArrowHead(PPoint from, PPoint to, double width)
    {
        double ang = Math.Atan2(to.Y - from.Y, to.X - from.X);
        double len = Math.Max(9, width * 4.5);
        const double spread = 0.48;
        return (new PPoint(to.X - len * Math.Cos(ang - spread), to.Y - len * Math.Sin(ang - spread)),
                new PPoint(to.X - len * Math.Cos(ang + spread), to.Y - len * Math.Sin(ang + spread)));
    }

    /// <summary>
    /// The page-space frame of a box as it appears on screen: the corner shown top-left, and the page
    /// directions that appear as right and down. Keeps text upright on rotated pages.
    /// </summary>
    public static (PPoint Origin, PPoint Right, PPoint Down, double W, double H) DisplayFrame(PRect b, int rot) => (rot & 3) switch
    {
        1 => (new PPoint(b.L, b.B), new PPoint(0, 1), new PPoint(1, 0), b.H, b.W),
        2 => (new PPoint(b.R, b.B), new PPoint(-1, 0), new PPoint(0, 1), b.W, b.H),
        3 => (new PPoint(b.R, b.T), new PPoint(0, -1), new PPoint(-1, 0), b.H, b.W),
        _ => (new PPoint(b.L, b.T), new PPoint(1, 0), new PPoint(0, -1), b.W, b.H),
    };

    static void WriteTextBox(IntPtr doc, IntPtr annot, Annotation a, PageGeom g, Func<string, double, double, List<string>> wrap)
    {
        if (a.Fill is uint f)
        {
            var bg = Pdfium.FPDFPageObj_CreateNewRect((float)a.Box.L, (float)a.Box.B, (float)a.Box.W, (float)a.Box.H);
            Pdfium.FPDFPageObj_SetFillColor(bg, (f >> 16) & 0xFF, (f >> 8) & 0xFF, f & 0xFF, (f >> 24) & 0xFF);
            Pdfium.FPDFPath_SetDrawMode(bg, Pdfium.FPDF_FILLMODE_ALTERNATE, 0);
            Pdfium.FPDFAnnot_AppendObject(annot, bg);
        }
        var (o, right, down, w, _) = DisplayFrame(a.Box, g.Rot);
        var lines = wrap(a.Text ?? "", a.FontSize, Math.Max(1, w - 2 * TextPad));
        bool needsUnicode = (a.Text ?? "").Any(ch => ch > 0xFF);
        IntPtr font = needsUnicode ? UnicodeFont(doc) : IntPtr.Zero;
        uint c = a.Color;
        for (int k = 0; k < lines.Count; k++)
        {
            if (string.IsNullOrEmpty(lines[k])) continue;
            IntPtr t = font != IntPtr.Zero
                ? Pdfium.FPDFPageObj_CreateTextObj(doc, font, (float)a.FontSize)
                : Pdfium.FPDFPageObj_NewTextObj(doc, "Helvetica", (float)a.FontSize);
            if (t == IntPtr.Zero) continue;
            Pdfium.FPDFText_SetText(t, lines[k]);
            Pdfium.FPDFPageObj_SetFillColor(t, (c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, 255);
            double along = TextPad, dn = TextPad + Ascent * a.FontSize + k * LineHeight * a.FontSize;
            double ox = o.X + right.X * along + down.X * dn, oy = o.Y + right.Y * along + down.Y * dn;
            Pdfium.FPDFPageObj_Transform(t, right.X, right.Y, -down.X, -down.Y, ox, oy);
            Pdfium.FPDFAnnot_AppendObject(annot, t);
        }
    }

    public static void Forget(IntPtr doc)
    {
        if (_unicodeFontDoc == doc) { _unicodeFont = IntPtr.Zero; _unicodeFontDoc = IntPtr.Zero; }
    }

    static IntPtr UnicodeFont(IntPtr doc)
    {
        if (_unicodeFont != IntPtr.Zero && _unicodeFontDoc == doc) return _unicodeFont;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
        if (!File.Exists(path)) return IntPtr.Zero;
        var bytes = File.ReadAllBytes(path);
        fixed (byte* p = bytes) _unicodeFont = Pdfium.FPDFText_LoadFont(doc, p, (uint)bytes.Length, Pdfium.FPDF_FONT_TRUETYPE, 1);
        _unicodeFontDoc = doc;
        return _unicodeFont;
    }
}
