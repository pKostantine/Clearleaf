using System.Buffers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clearleaf.Engine;
using Clearleaf.Model;

namespace Clearleaf.Services;

/// <summary>Printing and image export work from a copy of the document with every markup written in.</summary>
public static class Printing
{
    static async Task<PdfDoc> AnnotatedCopy(DocSession s)
    {
        var bytes = await s.BuildBytesAsync();
        return await PdfWorker.Shared.Run(() => PdfDoc.Open(bytes, s.Password), PdfWorker.High);
    }

    static BitmapSource RenderPage(PdfDoc doc, int index, double dpi, bool forPrint)
    {
        return PdfWorker.Shared.Run(() =>
        {
            int id = doc.PageIds[index];
            var g = doc.Geometry(id);
            int w = Math.Max(1, (int)(g.DisplayW / 72 * dpi)), h = Math.Max(1, (int)(g.DisplayH / 72 * dpi));
            var r = doc.Render(id, w, h, 0, 0, w, h, forPrint);
            try
            {
                var bmp = BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Bgra32, null, r.Pixels, r.Stride);
                bmp.Freeze();
                return bmp;
            }
            finally { ArrayPool<byte>.Shared.Return(r.Pixels); }
        }, PdfWorker.High).GetAwaiter().GetResult();
    }

    public static async Task PrintAsync(Window owner, DocSession s)
    {
        var dlg = new PrintDialog { UserPageRangeEnabled = true, MinPage = 1, MaxPage = (uint)s.Pages.Count };
        dlg.PageRange = new PageRange(1, s.Pages.Count);
        if (dlg.ShowDialog() != true) return;
        var doc = await AnnotatedCopy(s);
        try
        {
            var pages = Enumerable.Range(0, doc.PageCount).ToList();
            if (dlg.PageRangeSelection == PageRangeSelection.UserPages)
                pages = pages.Where(i => i + 1 >= dlg.PageRange.PageFrom && i + 1 <= dlg.PageRange.PageTo).ToList();
            var size = new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight);
            dlg.PrintDocument(new Paginator(doc, pages, size), s.DisplayName);
        }
        finally { await PdfWorker.Shared.Run(doc.Dispose, PdfWorker.High); }
    }

    sealed class Paginator : DocumentPaginator
    {
        readonly PdfDoc _doc;
        readonly List<int> _pages;
        Size _size;
        public Paginator(PdfDoc doc, List<int> pages, Size size) { _doc = doc; _pages = pages; _size = size; }
        public override bool IsPageCountValid => true;
        public override int PageCount => _pages.Count;
        public override Size PageSize { get => _size; set => _size = value; }
        public override IDocumentPaginatorSource Source => null;

        public override DocumentPage GetPage(int n)
        {
            var bmp = RenderPage(_doc, _pages[n], 300, true);
            double pw = bmp.PixelWidth / 300.0 * 96, ph = bmp.PixelHeight / 300.0 * 96;
            double k = Math.Min(_size.Width / pw, _size.Height / ph);
            k = Math.Min(k, 1.0);
            double w = pw * k, h = ph * k;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawImage(bmp, new Rect((_size.Width - w) / 2, (_size.Height - h) / 2, w, h));
            return new DocumentPage(dv, _size, new Rect(_size), new Rect(_size));
        }
    }

    public static async Task ExportImageAsync(DocSession s, int pageIndex, string path)
    {
        var doc = await AnnotatedCopy(s);
        try
        {
            var bmp = await Task.Run(() => RenderPage(doc, pageIndex, 200, false));
            BitmapEncoder enc = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg"
                ? new JpegBitmapEncoder { QualityLevel = 92 } : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            await using var fs = File.Create(path);
            enc.Save(fs);
        }
        finally { await PdfWorker.Shared.Run(doc.Dispose, PdfWorker.High); }
    }
}
