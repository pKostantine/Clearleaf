using System.Buffers;
using System.Text;
using Clearleaf.Engine;
using Clearleaf.Interop;
using Clearleaf.Model;

namespace Clearleaf;

/// <summary>
/// `Clearleaf.exe --selftest result.txt` exercises the native engine and the UI with known answers.
/// A GUI-subsystem exe has no usable stdout, so results go to a file and the exit code; the build
/// script runs it with `start /wait` and fails unless the file says PASS for this exact version.
/// </summary>
static class SelfTest
{
    public static int Run(string resultPath)
    {
        var log = new StringBuilder();
        bool ok = true;
        void Check(string name, Func<string> test)
        {
            try
            {
                var problem = test();
                if (problem == null) log.AppendLine("PASS " + name);
                else { ok = false; log.AppendLine($"FAIL {name}: {problem}"); }
            }
            catch (Exception ex) { ok = false; log.AppendLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        var w = PdfWorker.Shared;
        byte[] baseBytes = null;

        Check("pdfium loads and writes a page with text", () => w.Run(() =>
        {
            using var d = PdfDoc.CreateEmpty();
            d.InsertBlank(0, 612, 792);
            var page = Pdfium.FPDF_LoadPage(d.Handle, 0);
            var t = Pdfium.FPDFPageObj_NewTextObj(d.Handle, "Helvetica", 24);
            Pdfium.FPDFText_SetText(t, "Clearleaf selftest 42");
            Pdfium.FPDFPageObj_Transform(t, 1, 0, 0, 1, 72, 700);
            Pdfium.FPDFPage_InsertObject(page, t);
            Pdfium.FPDFPage_GenerateContent(page);
            Pdfium.FPDF_ClosePage(page);
            baseBytes = d.SaveRaw();
            return baseBytes.Length > 300 ? null : "saved file is too small";
        }, PdfWorker.High).Result);

        Check("text extraction and search", () => w.Run(() =>
        {
            using var d = PdfDoc.Open(baseBytes);
            var ti = d.GetText(d.PageIds[0]);
            if (!ti.Text.Contains("selftest 42")) return $"text was '{ti.Text}'";
            if (ti.Boxes.Count(b => b.W > 0) < 15) return "character boxes missing";
            var hits = d.Search(d.PageIds[0], "SELFTEST", false, false);
            return hits.Count == 1 && hits[0].Count == 8 ? null : $"search found {hits.Count}";
        }, PdfWorker.High).Result);

        Check("rendering produces ink", () => w.Run(() =>
        {
            using var d = PdfDoc.Open(baseBytes);
            var r = d.Render(d.PageIds[0], 612, 792, 0, 0, 612, 792);
            try
            {
                int dark = 0;
                for (int i = 0; i < 612 * 792 * 4; i += 4) if (r.Pixels[i] < 128) dark++;
                return dark > 200 ? null : $"only {dark} dark pixels";
            }
            finally { ArrayPool<byte>.Shared.Return(r.Pixels); }
        }, PdfWorker.High).Result);

        Check("every markup kind survives save and reopen", () => w.Run(() =>
        {
            var kinds = Enum.GetValues<AnnotKind>().Where(k => k != AnnotKind.Redact).ToList();
            var list = kinds.Select(k => new Annotation
            {
                Kind = k,
                Color = 0xFFFF3B30,
                Text = k is AnnotKind.TextBox or AnnotKind.Note ? "Hello Ωmega" : "",
                Rects = new() { new PRect(72, 690, 300, 726) },
                Strokes = new() { new() { new PPoint(100, 500), new PPoint(150, 540), new PPoint(200, 500) } },
                Box = new PRect(100, 300, 260, 360),
                P1 = new PPoint(80, 200), P2 = new PPoint(300, 260),
            }).ToList();
            byte[] saved;
            using (var d = PdfDoc.Open(baseBytes))
            {
                var id = d.PageIds[0];
                saved = d.Save(new() { [id] = list }, TextLayout.Wrap);
                // The in-memory document must be clean again after saving.
                var p = Pdfium.FPDF_LoadPage(d.Handle, 0);
                int left = Pdfium.FPDFPage_GetAnnotCount(p);
                Pdfium.FPDF_ClosePage(p);
                if (left != 0) return $"{left} annotations left behind in memory";
            }
            using var r = PdfDoc.Open(saved);
            var raw = Pdfium.FPDF_LoadPage(r.Handle, 0);
            int written = Pdfium.FPDFPage_GetAnnotCount(raw);
            Pdfium.FPDF_ClosePage(raw);
            if (written != kinds.Count) return $"wrote {written} of {kinds.Count}";
            r.EnsureAllImported();
            var back = r.TakeImports()?.Values.SelectMany(x => x).ToList() ?? new();
            if (back.Count != kinds.Count) return $"read back {back.Count} of {kinds.Count}";
            if (!back.Select(a => a.Kind).OrderBy(x => x).SequenceEqual(kinds.OrderBy(x => x))) return "kinds differ";
            var tb = back.First(a => a.Kind == AnnotKind.TextBox);
            return tb.Text == "Hello Ωmega" ? null : "text box text changed";
        }, PdfWorker.High).Result);

        Check("page organisation", () => w.Run(() =>
        {
            using var d = PdfDoc.Open(baseBytes);
            d.InsertBlank(1, 300, 300);
            d.InsertBlank(2, 400, 400);
            var first = d.PageIds[0];
            d.Move(new[] { first }, 2);
            if (d.PageIds[2] != first) return "move failed";
            d.Rotate(first, 1);
            if (d.Geometry(first).Rot != 1) return "rotate failed";
            var ext = d.Extract(new[] { first }, new(), TextLayout.Wrap);
            d.Delete(new[] { d.PageIds[0] });
            if (d.PageCount != 2) return $"delete left {d.PageCount}";
            using var x = PdfDoc.Open(ext);
            if (x.PageCount != 1) return "extract failed";
            var px = Enumerable.Repeat((byte)128, 10 * 10 * 4).ToArray();
            d.InsertImage(px, 10, 10, 0);
            return d.PageCount == 3 ? null : "image insert failed";
        }, PdfWorker.High).Result);

        Check("redaction removes text", () => w.Run(() =>
        {
            using var d = PdfDoc.Open(baseBytes);
            var id = d.PageIds[0];
            d.Redact(id, new[] { new PRect(60, 680, 420, 740) });
            var after = d.GetText(id).Text;
            return after.Contains("selftest") ? "text still present" : null;
        }, PdfWorker.High).Result);

        Check("dark pages invert lightness and keep hue", () =>
        {
            var white = DarkFilter.Map(255, 255, 255);
            var black = DarkFilter.Map(0, 0, 0);
            var red = DarkFilter.Map(220, 30, 30);
            if (white.R > 40) return $"white became {white.R}";
            if (black.R < 210) return $"black became {black.R}";
            if (!(red.R > red.G + 100 && red.R > red.B + 100)) return "red lost its hue";
            var buf = Enumerable.Repeat((byte)255, 20 * 20 * 4).ToArray();
            DarkFilter.Apply(buf, 20, 20, 80, new[] { (5, 5, 5, 5) });
            return buf[0] < 40 && buf[(6 * 20 + 6) * 4] == 255 ? null : "image region was not preserved";
        });

        Check("text layout wraps", () =>
        {
            var lines = TextLayout.Wrap("The quick brown fox jumps over the lazy dog", 12, 100);
            return lines.Count >= 3 && lines.All(l => TextLayout.Measure(l, 12) <= 100.5) ? null : $"got {lines.Count} lines";
        });

        Check("main window builds", () =>
        {
            var win = new MainWindow();
            return win.FindName("View") is Views.DocumentView ? null : "document view missing";
        });

        log.AppendLine("VERSION " + App.Version);
        log.AppendLine(ok ? "RESULT PASS" : "RESULT FAIL");
        if (resultPath != null) File.WriteAllText(resultPath, log.ToString());
        return ok ? 0 : 1;
    }
}
