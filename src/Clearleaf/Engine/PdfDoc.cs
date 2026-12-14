using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Clearleaf.Interop;
using Clearleaf.Model;

namespace Clearleaf.Engine;

public sealed class PasswordRequiredException : Exception
{
    public PasswordRequiredException() : base("This PDF is password protected.") { }
}

/// <summary>Geometry of one page: its effective box in page space and its /Rotate in quarter turns.</summary>
public readonly record struct PageGeom(double L, double B, double R, double T, int Rot)
{
    public double W0 => R - L;
    public double H0 => T - B;
    public double DisplayW => (Rot & 1) == 1 ? H0 : W0;
    public double DisplayH => (Rot & 1) == 1 ? W0 : H0;
}

public sealed class RenderResult
{
    public int Width, Height, Stride;
    public byte[] Pixels; // rented from ArrayPool; the consumer must return it
}

public sealed class TextInfo
{
    public string Text = "";
    public PRect[] Boxes = Array.Empty<PRect>();
    public static readonly TextInfo Empty = new();
}

public sealed class OutlineItem
{
    public string Title { get; set; } = "";
    public int PageIndex { get; set; } = -1;
    public List<OutlineItem> Children { get; set; } = new();
}

public sealed class LinkTarget
{
    public int PageIndex = -1;
    public string Uri;
}

public sealed class PageInteractive
{
    public List<(PRect Rect, LinkTarget Target)> Links = new();
    public List<PRect> Fields = new();
    public static readonly PageInteractive Empty = new();
}

/// <summary>
/// One open PDF. Every member must run on <see cref="PdfWorker"/>'s thread.
/// Pages are addressed by stable ids so that reorders never race with renders.
/// </summary>
public sealed unsafe class PdfDoc : IDisposable
{
    public const string DataKey = "CLData";
    const int MaxCachedPages = 24;

    IntPtr _doc;
    GCHandle _bytesPin;
    readonly List<int> _ids = new();
    readonly HashSet<int> _imported = new();
    readonly Dictionary<int, IntPtr> _pages = new();
    readonly Dictionary<int, IntPtr> _textPages = new();
    readonly LinkedList<int> _lru = new();
    int _nextId = 1;

    IntPtr _form;
    IntPtr _formInfo;
    FfiInvalidateDelegate _invalidate; // kept alive while the form environment exists

    /// <summary>Raised (on the worker thread) when the form layer needs a page repainted.</summary>
    public event Action<int> PageInvalidated;

    public IntPtr Handle => _doc;
    public bool HasForm => _form != IntPtr.Zero;
    public IReadOnlyList<int> PageIds => _ids;
    public int PageCount => _ids.Count;

    public static PdfDoc Open(byte[] bytes, string password = null)
    {
        var d = new PdfDoc();
        d._bytesPin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        d._doc = Pdfium.FPDF_LoadMemDocument64(d._bytesPin.AddrOfPinnedObject(), (nuint)bytes.Length, password);
        if (d._doc == IntPtr.Zero)
        {
            uint err = Pdfium.FPDF_GetLastError();
            d._bytesPin.Free();
            if (err == 4) throw new PasswordRequiredException();
            throw new InvalidDataException(err switch
            {
                2 => "The file could not be found or opened.",
                3 => "This file is not a valid PDF, or it is damaged.",
                6 => "This PDF uses a security handler that is not supported.",
                _ => "This PDF could not be opened."
            });
        }
        d.Init();
        return d;
    }

    public static PdfDoc CreateEmpty()
    {
        var d = new PdfDoc { _doc = Pdfium.FPDF_CreateNewDocument() };
        d.Init();
        return d;
    }

    void Init()
    {
        int n = Pdfium.FPDF_GetPageCount(_doc);
        for (int i = 0; i < n; i++) _ids.Add(_nextId++);
        if (Pdfium.FPDF_GetFormType(_doc) != 0) InitForms();
    }

    void InitForms()
    {
        _invalidate = (_, page, _, _, _, _) =>
        {
            foreach (var kv in _pages)
                if (kv.Value == page) { PageInvalidated?.Invoke(kv.Key); break; }
        };
        var info = new FPDF_FORMFILLINFO { version = 1, FFI_Invalidate = Marshal.GetFunctionPointerForDelegate(_invalidate) };
        _formInfo = Marshal.AllocHGlobal(Marshal.SizeOf<FPDF_FORMFILLINFO>());
        Marshal.StructureToPtr(info, _formInfo, false);
        _form = Pdfium.FPDFDOC_InitFormFillEnvironment(_doc, _formInfo);
        if (_form == IntPtr.Zero) { Marshal.FreeHGlobal(_formInfo); _formInfo = IntPtr.Zero; return; }
        Pdfium.FPDF_SetFormFieldHighlightColor(_form, 0, 0xCFE3FF);
        Pdfium.FPDF_SetFormFieldHighlightAlpha(_form, 110);
    }

    public void Dispose()
    {
        CloseAllPages();
        if (_form != IntPtr.Zero) { Pdfium.FPDFDOC_ExitFormFillEnvironment(_form); _form = IntPtr.Zero; }
        if (_formInfo != IntPtr.Zero) { Marshal.FreeHGlobal(_formInfo); _formInfo = IntPtr.Zero; }
        if (_doc != IntPtr.Zero) { AnnotWriter.Forget(_doc); Pdfium.FPDF_CloseDocument(_doc); _doc = IntPtr.Zero; }
        if (_bytesPin.IsAllocated) _bytesPin.Free();
    }

    public int IndexOf(int id) => _ids.IndexOf(id);

    // ---------------------------------------------------------------- pages

    /// <summary>Loads (or returns cached) page; imports Clearleaf annotations the first time.</summary>
    IntPtr Page(int id, List<(int, Annotation)> importSink = null)
    {
        if (_pages.TryGetValue(id, out var p))
        {
            _lru.Remove(id); _lru.AddFirst(id);
            return p;
        }
        int index = _ids.IndexOf(id);
        if (index < 0) throw new InvalidOperationException("Page no longer exists.");
        p = Pdfium.FPDF_LoadPage(_doc, index);
        if (p == IntPtr.Zero) throw new InvalidDataException($"Page {index + 1} could not be loaded.");
        _pages[id] = p;
        _lru.AddFirst(id);
        if (_form != IntPtr.Zero) Pdfium.FORM_OnAfterLoadPage(p, _form);
        if (!_imported.Contains(id))
        {
            _imported.Add(id);
            var found = ImportOwnAnnotations(p);
            if (found.Count > 0)
            {
                lock (_pendingImports)
                {
                    if (!_pendingImports.TryGetValue(id, out var list)) _pendingImports[id] = list = new();
                    list.AddRange(found);
                }
            }
        }
        while (_lru.Count > MaxCachedPages)
        {
            int old = _lru.Last!.Value;
            ClosePage(old);
        }
        return p;
    }

    readonly Dictionary<int, List<Annotation>> _pendingImports = new();

    /// <summary>Annotations lifted out of the file since the last call, keyed by page id.</summary>
    public Dictionary<int, List<Annotation>> TakeImports()
    {
        lock (_pendingImports)
        {
            if (_pendingImports.Count == 0) return null;
            var copy = new Dictionary<int, List<Annotation>>(_pendingImports);
            _pendingImports.Clear();
            return copy;
        }
    }

    void ClosePage(int id)
    {
        if (_textPages.Remove(id, out var tp)) Pdfium.FPDFText_ClosePage(tp);
        if (_pages.Remove(id, out var p))
        {
            if (_form != IntPtr.Zero) Pdfium.FORM_OnBeforeClosePage(p, _form);
            Pdfium.FPDF_ClosePage(p);
        }
        _lru.Remove(id);
    }

    void CloseAllPages()
    {
        foreach (var id in _pages.Keys.ToList()) ClosePage(id);
    }

    IntPtr TextPage(int id)
    {
        if (_textPages.TryGetValue(id, out var tp)) return tp;
        tp = Pdfium.FPDFText_LoadPage(Page(id));
        _textPages[id] = tp;
        return tp;
    }

    public PageGeom Geometry(int id)
    {
        var p = Page(id);
        Pdfium.FPDF_GetPageBoundingBox(p, out var r);
        int rot = Pdfium.FPDFPage_GetRotation(p) & 3;
        double l = Math.Min(r.left, r.right), rr = Math.Max(r.left, r.right);
        double b = Math.Min(r.bottom, r.top), t = Math.Max(r.bottom, r.top);
        if (rr - l < 1 || t - b < 1) { l = 0; b = 0; rr = Pdfium.FPDF_GetPageWidthF(p); t = Pdfium.FPDF_GetPageHeightF(p); }
        return new PageGeom(l, b, rr, t, rot);
    }

    /// <summary>
    /// Display size without loading the page (fast for thousand-page files). The real geometry
    /// replaces it once the page is first rendered.
    /// </summary>
    public PageGeom QuickGeometry(int id)
    {
        if (_pages.ContainsKey(id)) return Geometry(id);
        int idx = IndexOf(id);
        if (idx < 0 || Pdfium.FPDF_GetPageSizeByIndexF(_doc, idx, out var sz) == 0) return new PageGeom(0, 0, 612, 792, 0);
        return new PageGeom(0, 0, sz.width, sz.height, 0);
    }

    /// <summary>Links and form-field rectangles on a page, so hover and clicks need no round trip.</summary>
    public PageInteractive Interactive(int id)
    {
        var page = Page(id);
        var res = new PageInteractive();
        int pos = 0;
        while (res.Links.Count < 2000 && Pdfium.FPDFLink_Enumerate(page, ref pos, out var link) != 0)
        {
            if (Pdfium.FPDFLink_GetAnnotRect(link, out var r) == 0) continue;
            var rect = new PRect(Math.Min(r.left, r.right), Math.Min(r.bottom, r.top), Math.Max(r.left, r.right), Math.Max(r.bottom, r.top));
            LinkTarget t = null;
            var action = Pdfium.FPDFLink_GetAction(link);
            if (action != IntPtr.Zero && Pdfium.FPDFAction_GetType(action) == 3)
            {
                uint n = Pdfium.FPDFAction_GetURIPath(_doc, action, null, 0);
                if (n > 1)
                {
                    var b = new byte[n];
                    fixed (byte* p = b) Pdfium.FPDFAction_GetURIPath(_doc, action, p, n);
                    t = new LinkTarget { Uri = Encoding.ASCII.GetString(b, 0, (int)n - 1) };
                }
            }
            else
            {
                int idx = DestIndex(Pdfium.FPDFLink_GetDest(_doc, link), action);
                if (idx >= 0) t = new LinkTarget { PageIndex = idx };
            }
            if (t != null) res.Links.Add((rect, t));
        }
        if (_form != IntPtr.Zero)
        {
            int n = Pdfium.FPDFPage_GetAnnotCount(page);
            for (int i = 0; i < n; i++)
            {
                var a = Pdfium.FPDFPage_GetAnnot(page, i);
                if (a == IntPtr.Zero) continue;
                if (Pdfium.FPDFAnnot_GetSubtype(a) == Pdfium.ANNOT_WIDGET && Pdfium.FPDFAnnot_GetRect(a, out var r) != 0)
                    res.Fields.Add(new PRect(Math.Min(r.left, r.right), Math.Min(r.bottom, r.top), Math.Max(r.left, r.right), Math.Max(r.bottom, r.top)));
                Pdfium.FPDFPage_CloseAnnot(a);
            }
        }
        return res;
    }

    // ---------------------------------------------------------------- render

    /// <summary>
    /// Renders the part of the page that falls inside [tileX, tileY, tileW, tileH] of a page drawn at
    /// fullW x fullH device pixels. Pass the full size as the tile to render the whole page.
    /// </summary>
    public RenderResult Render(int id, int fullW, int fullH, int tileX, int tileY, int tileW, int tileH, bool forPrint = false, bool dark = false)
    {
        var page = Page(id);
        int stride = tileW * 4;
        var buf = ArrayPool<byte>.Shared.Rent(stride * tileH);
        fixed (byte* ptr = buf)
        {
            var bmp = Pdfium.FPDFBitmap_CreateEx(tileW, tileH, Pdfium.FPDFBitmap_BGRA, (IntPtr)ptr, stride);
            Pdfium.FPDFBitmap_FillRect(bmp, 0, 0, tileW, tileH, 0xFFFFFFFF);
            int flags = Pdfium.FPDF_ANNOT | (forPrint ? Pdfium.FPDF_PRINTING : 0);
            Pdfium.FPDF_RenderPageBitmap(bmp, page, -tileX, -tileY, fullW, fullH, 0, flags);
            if (_form != IntPtr.Zero) Pdfium.FPDF_FFLDraw(_form, bmp, page, -tileX, -tileY, fullW, fullH, 0, flags);
            Pdfium.FPDFBitmap_Destroy(bmp);
        }
        if (dark) DarkFilter.Apply(buf, tileW, tileH, stride, ImageRects(page, -tileX, -tileY, fullW, fullH));
        return new RenderResult { Width = tileW, Height = tileH, Stride = stride, Pixels = buf };
    }

    /// <summary>Device-pixel rectangles of the page's images, so Dark Pages can leave photos alone.</summary>
    static List<(int X, int Y, int W, int H)> ImageRects(IntPtr page, int startX, int startY, int sizeX, int sizeY)
    {
        var list = new List<(int, int, int, int)>();
        int n = Pdfium.FPDFPage_CountObjects(page);
        for (int i = 0; i < n && list.Count < 400; i++)
        {
            var o = Pdfium.FPDFPage_GetObject(page, i);
            if (Pdfium.FPDFPageObj_GetType(o) != Pdfium.FPDF_PAGEOBJ_IMAGE) continue;
            if (Pdfium.FPDFPageObj_GetBounds(o, out var l, out var b, out var r, out var t) == 0) continue;
            Pdfium.FPDF_PageToDevice(page, startX, startY, sizeX, sizeY, 0, l, t, out int x0, out int y0);
            Pdfium.FPDF_PageToDevice(page, startX, startY, sizeX, sizeY, 0, r, b, out int x1, out int y1);
            int x = Math.Min(x0, x1), y = Math.Min(y0, y1), w = Math.Abs(x1 - x0), h = Math.Abs(y1 - y0);
            // Ignore hairline images (rules, masks) and full-page scans: a scanned page should go dark too.
            if (w < 8 || h < 8 || (long)w * h > (long)sizeX * sizeY * 0.85) continue;
            list.Add((x, y, w, h));
        }
        return list;
    }

    // ---------------------------------------------------------------- text

    public TextInfo GetText(int id)
    {
        var tp = TextPage(id);
        if (tp == IntPtr.Zero) return TextInfo.Empty;
        int n = Pdfium.FPDFText_CountChars(tp);
        if (n <= 0) return TextInfo.Empty;
        var chars = new ushort[n + 1];
        fixed (ushort* c = chars) Pdfium.FPDFText_GetText(tp, 0, n, c);
        var text = new string(MemoryMarshal.Cast<ushort, char>(chars.AsSpan(0, n)));
        var boxes = new PRect[n];
        for (int i = 0; i < n; i++)
        {
            if (Pdfium.FPDFText_GetCharBox(tp, i, out var l, out var r, out var b, out var t) != 0 && r > l && t > b)
                boxes[i] = new PRect(l, b, r, t);
        }
        return new TextInfo { Text = text, Boxes = boxes };
    }

    public List<(int Start, int Count)> Search(int id, string query, bool matchCase, bool wholeWord)
    {
        var results = new List<(int, int)>();
        var tp = TextPage(id);
        if (tp == IntPtr.Zero || string.IsNullOrEmpty(query)) return results;
        uint flags = (matchCase ? 1u : 0u) | (wholeWord ? 2u : 0u);
        var h = Pdfium.FPDFText_FindStart(tp, query, flags, 0);
        if (h == IntPtr.Zero) return results;
        while (Pdfium.FPDFText_FindNext(h) != 0 && results.Count < 5000)
            results.Add((Pdfium.FPDFText_GetSchResultIndex(h), Pdfium.FPDFText_GetSchCount(h)));
        Pdfium.FPDFText_FindClose(h);
        return results;
    }

    // ---------------------------------------------------------------- navigation

    public List<OutlineItem> Outline()
    {
        var root = new List<OutlineItem>();
        int budget = 10000;
        void Walk(IntPtr parent, List<OutlineItem> into, int depth)
        {
            if (depth > 32) return;
            var bm = Pdfium.FPDFBookmark_GetFirstChild(_doc, parent);
            while (bm != IntPtr.Zero && budget-- > 0)
            {
                var item = new OutlineItem
                {
                    Title = Pdfium.ReadUtf16((b, n) => Pdfium.FPDFBookmark_GetTitle(bm, (byte*)b, n)).Trim(),
                    PageIndex = DestIndex(Pdfium.FPDFBookmark_GetDest(_doc, bm), Pdfium.FPDFBookmark_GetAction(bm))
                };
                into.Add(item);
                Walk(bm, item.Children, depth + 1);
                bm = Pdfium.FPDFBookmark_GetNextSibling(_doc, bm);
            }
        }
        Walk(IntPtr.Zero, root, 0);
        return root;
    }

    int DestIndex(IntPtr dest, IntPtr action)
    {
        if (dest == IntPtr.Zero && action != IntPtr.Zero && Pdfium.FPDFAction_GetType(action) == 1)
            dest = Pdfium.FPDFAction_GetDest(_doc, action);
        return dest == IntPtr.Zero ? -1 : Pdfium.FPDFDest_GetDestPageIndex(_doc, dest);
    }

    public LinkTarget LinkAt(int id, double x, double y)
    {
        var link = Pdfium.FPDFLink_GetLinkAtPoint(Page(id), x, y);
        if (link == IntPtr.Zero) return null;
        var action = Pdfium.FPDFLink_GetAction(link);
        if (action != IntPtr.Zero && Pdfium.FPDFAction_GetType(action) == 3)
        {
            uint n = Pdfium.FPDFAction_GetURIPath(_doc, action, null, 0);
            if (n > 1)
            {
                var b = new byte[n];
                fixed (byte* p = b) Pdfium.FPDFAction_GetURIPath(_doc, action, p, n);
                return new LinkTarget { Uri = Encoding.ASCII.GetString(b, 0, (int)n - 1) };
            }
        }
        int idx = DestIndex(Pdfium.FPDFLink_GetDest(_doc, link), action);
        return idx >= 0 ? new LinkTarget { PageIndex = idx } : null;
    }

    public Dictionary<string, string> Metadata()
    {
        var d = new Dictionary<string, string>();
        foreach (var tag in new[] { "Title", "Author", "Subject", "Keywords", "Creator", "Producer", "CreationDate", "ModDate" })
        {
            var v = Pdfium.ReadUtf16((b, n) => Pdfium.FPDF_GetMetaText(_doc, tag, (byte*)b, n));
            if (!string.IsNullOrWhiteSpace(v)) d[tag] = v.Trim();
        }
        if (Pdfium.FPDF_GetFileVersion(_doc, out int ver) != 0) d["Version"] = $"{ver / 10}.{ver % 10}";
        return d;
    }

    // ---------------------------------------------------------------- forms

    public bool FormFieldAt(int id, double x, double y) =>
        _form != IntPtr.Zero && Pdfium.FPDFPage_HasFormFieldAtPoint(_form, Page(id), x, y) >= 0;

    public bool FormMouse(int id, int kind, double x, double y, int mods)
    {
        if (_form == IntPtr.Zero) return false;
        var p = Page(id);
        return kind switch
        {
            0 => Pdfium.FORM_OnMouseMove(_form, p, mods, x, y) != 0,
            1 => Pdfium.FORM_OnLButtonDown(_form, p, mods, x, y) != 0,
            _ => Pdfium.FORM_OnLButtonUp(_form, p, mods, x, y) != 0,
        };
    }

    public bool FormKey(int id, int vk, int mods, bool down)
    {
        if (_form == IntPtr.Zero) return false;
        var p = Page(id);
        return down ? Pdfium.FORM_OnKeyDown(_form, p, vk, mods) != 0 : Pdfium.FORM_OnKeyUp(_form, p, vk, mods) != 0;
    }

    public bool FormChar(int id, int ch, int mods) => _form != IntPtr.Zero && Pdfium.FORM_OnChar(_form, Page(id), ch, mods) != 0;

    public void FormKillFocus()
    {
        if (_form != IntPtr.Zero) Pdfium.FORM_ForceToKillFocus(_form);
    }

    // ---------------------------------------------------------------- organise

    public void Rotate(int id, int quarterTurns)
    {
        var p = Page(id);
        int r = Pdfium.FPDFPage_GetRotation(p);
        Pdfium.FPDFPage_SetRotation(p, ((r + quarterTurns) % 4 + 4) % 4);
        _textPages.Remove(id, out var tp);
        if (tp != IntPtr.Zero) Pdfium.FPDFText_ClosePage(tp);
    }

    public void Crop(int id, PRect r)
    {
        var p = Page(id);
        Pdfium.FPDFPage_SetCropBox(p, (float)r.L, (float)r.B, (float)r.R, (float)r.T);
        ClosePage(id);
    }

    public void Delete(IEnumerable<int> ids)
    {
        CloseAllPages();
        foreach (var idx in ids.Select(IndexOf).Where(i => i >= 0).OrderByDescending(i => i).ToList())
        {
            Pdfium.FPDFPage_Delete(_doc, idx);
            _ids.RemoveAt(idx);
        }
    }

    /// <summary>Moves the given pages, in their current order, so they start at destIndex of the result.</summary>
    public void Move(IList<int> ids, int destIndex)
    {
        CloseAllPages();
        var idx = ids.Select(IndexOf).Where(i => i >= 0).OrderBy(i => i).ToArray();
        if (idx.Length == 0) return;
        destIndex = Math.Clamp(destIndex, 0, _ids.Count - idx.Length);
        fixed (int* p = idx)
            if (Pdfium.FPDF_MovePages(_doc, p, (nuint)idx.Length, destIndex) == 0)
                throw new InvalidOperationException("The pages could not be moved.");
        var moving = idx.Select(i => _ids[i]).ToList();
        foreach (var m in moving) _ids.Remove(m);
        _ids.InsertRange(destIndex, moving);
    }

    public int InsertBlank(int index, double w, double h)
    {
        CloseAllPages();
        index = Math.Clamp(index, 0, _ids.Count);
        var p = Pdfium.FPDFPage_New(_doc, index, w, h);
        Pdfium.FPDF_ClosePage(p);
        int id = _nextId++;
        _ids.Insert(index, id);
        _imported.Add(id);
        return id;
    }

    /// <summary>Copies pages from another PDF (all pages when indices is null). Returns the new page ids.</summary>
    public List<int> ImportFrom(PdfDoc src, IList<int> srcIndices, int at)
    {
        CloseAllPages();
        at = Math.Clamp(at, 0, _ids.Count);
        var idx = (srcIndices ?? Enumerable.Range(0, src.PageCount).ToList()).ToArray();
        int ok;
        fixed (int* p = idx) ok = Pdfium.FPDF_ImportPagesByIndex(_doc, src._doc, p, (nuint)idx.Length, at);
        if (ok == 0) throw new InvalidDataException("Those pages could not be copied.");
        var added = new List<int>();
        for (int i = 0; i < idx.Length; i++) { int id = _nextId++; added.Add(id); _ids.Insert(at + i, id); }
        return added;
    }

    /// <summary>Adds a page holding a BGRA image, sized at 150 dpi and capped to a sensible page size.</summary>
    public int InsertImage(byte[] bgra, int w, int h, int at)
    {
        double scale = 72.0 / 150.0;
        double pw = w * scale, ph = h * scale;
        double cap = 1400 / Math.Max(pw, ph);
        if (cap < 1) { pw *= cap; ph *= cap; }
        int id = InsertBlank(at, pw, ph);
        var page = Page(id);
        PlaceImage(page, bgra, w, h, 0, 0, pw, ph);
        Pdfium.FPDFPage_GenerateContent(page);
        ClosePage(id);
        return id;
    }

    void PlaceImage(IntPtr page, byte[] bgra, int w, int h, double x, double y, double pw, double ph)
    {
        var img = Pdfium.FPDFPageObj_NewImageObj(_doc);
        fixed (byte* px = bgra)
        {
            var bmp = Pdfium.FPDFBitmap_CreateEx(w, h, Pdfium.FPDFBitmap_BGRA, (IntPtr)px, w * 4);
            Pdfium.FPDFImageObj_SetBitmap(null, 0, img, bmp);
            Pdfium.FPDFBitmap_Destroy(bmp);
        }
        Pdfium.FPDFImageObj_SetMatrix(img, pw, 0, 0, ph, x, y);
        Pdfium.FPDFPage_InsertObject(page, img);
    }

    /// <summary>
    /// Permanently redacts: the page is flattened to an image with the boxes burnt in, so no text,
    /// vector or image content under them survives.
    /// </summary>
    public void Redact(int id, IList<PRect> boxes)
    {
        var page = Page(id);
        var g = Geometry(id);
        int rot = Pdfium.FPDFPage_GetRotation(page);
        Pdfium.FPDFPage_SetRotation(page, 0);
        const double scale = 200.0 / 72.0;
        int w = Math.Max(1, (int)Math.Round(g.W0 * scale)), h = Math.Max(1, (int)Math.Round(g.H0 * scale));
        var pixels = new byte[w * h * 4];
        fixed (byte* px = pixels)
        {
            var bmp = Pdfium.FPDFBitmap_CreateEx(w, h, Pdfium.FPDFBitmap_BGRA, (IntPtr)px, w * 4);
            Pdfium.FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);
            Pdfium.FPDF_RenderPageBitmap(bmp, page, 0, 0, w, h, 0, 0);
            foreach (var r in boxes)
            {
                int x0 = (int)Math.Floor((r.L - g.L) * scale), x1 = (int)Math.Ceiling((r.R - g.L) * scale);
                int y0 = (int)Math.Floor((g.T - r.T) * scale), y1 = (int)Math.Ceiling((g.T - r.B) * scale);
                x0 = Math.Clamp(x0, 0, w); x1 = Math.Clamp(x1, 0, w); y0 = Math.Clamp(y0, 0, h); y1 = Math.Clamp(y1, 0, h);
                if (x1 > x0 && y1 > y0) Pdfium.FPDFBitmap_FillRect(bmp, x0, y0, x1 - x0, y1 - y0, 0xFF000000);
            }
            Pdfium.FPDFBitmap_Destroy(bmp);
        }
        for (int i = Pdfium.FPDFPage_CountObjects(page) - 1; i >= 0; i--)
        {
            var o = Pdfium.FPDFPage_GetObject(page, i);
            if (Pdfium.FPDFPage_RemoveObject(page, o) != 0) Pdfium.FPDFPageObj_Destroy(o);
        }
        PlaceImage(page, pixels, w, h, g.L, g.B, g.W0, g.H0);
        Pdfium.FPDFPage_GenerateContent(page);
        Pdfium.FPDFPage_SetRotation(page, rot);
        ClosePage(id);
    }

    // ---------------------------------------------------------------- annotations

    /// <summary>Lifts annotations Clearleaf wrote earlier back out of the page so they stay editable.</summary>
    static List<Annotation> ImportOwnAnnotations(IntPtr page)
    {
        var found = new List<Annotation>();
        int n = Pdfium.FPDFPage_GetAnnotCount(page);
        for (int i = n - 1; i >= 0; i--)
        {
            var a = Pdfium.FPDFPage_GetAnnot(page, i);
            if (a == IntPtr.Zero) continue;
            string json = null;
            if (Pdfium.FPDFAnnot_HasKey(a, DataKey) != 0)
                json = Pdfium.ReadUtf16((b, len) => Pdfium.FPDFAnnot_GetStringValue(a, DataKey, (byte*)b, len));
            Pdfium.FPDFPage_CloseAnnot(a);
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                var ann = Annotation.FromJson(json);
                if (ann != null) { found.Add(ann); Pdfium.FPDFPage_RemoveAnnot(page, i); }
            }
            catch { /* not ours after all: leave it in the file untouched */ }
        }
        found.Reverse();
        return found;
    }

    /// <summary>Visits every page once so all Clearleaf annotations are known (before save or bulk edits).</summary>
    public void EnsureAllImported()
    {
        foreach (var id in _ids.ToList())
            if (!_imported.Contains(id)) Page(id);
    }

    public bool AllImported => _ids.All(_imported.Contains);

    /// <summary>
    /// Serialises the document with the given annotations written as standard PDF annotations,
    /// then takes them back out so the in-memory document stays the editable original.
    /// </summary>
    public byte[] Save(Dictionary<int, List<Annotation>> annots, Func<string, double, double, List<string>> wrap)
    {
        FormKillFocus();
        return WithAnnotations(annots, wrap, SaveRaw);
    }

    T WithAnnotations<T>(Dictionary<int, List<Annotation>> annots, Func<string, double, double, List<string>> wrap, Func<T> body)
    {
        var added = new List<(int Id, int Before, int After)>();
        try
        {
            foreach (var (id, list) in annots)
            {
                if (list.Count == 0 || IndexOf(id) < 0) continue;
                var page = Page(id);
                int before = Pdfium.FPDFPage_GetAnnotCount(page);
                var g = Geometry(id);
                foreach (var a in list)
                    if (a.Kind != AnnotKind.Redact) AnnotWriter.Write(_doc, page, a, g, wrap);
                // Rendering once makes PDFium build appearance streams, so every viewer draws them identically.
                var bmp = Pdfium.FPDFBitmap_CreateEx(1, 1, Pdfium.FPDFBitmap_BGRA, IntPtr.Zero, 0);
                Pdfium.FPDF_RenderPageBitmap(bmp, page, 0, 0, 1, 1, 0, Pdfium.FPDF_ANNOT);
                Pdfium.FPDFBitmap_Destroy(bmp);
                added.Add((id, before, Pdfium.FPDFPage_GetAnnotCount(page)));
                _lru.Remove(id); // pin: must not be evicted before the annotations are removed again
            }
            return body();
        }
        finally
        {
            foreach (var (id, before, after) in added)
            {
                if (!_pages.TryGetValue(id, out var page)) continue;
                for (int i = after - 1; i >= before; i--) Pdfium.FPDFPage_RemoveAnnot(page, i);
                _lru.AddFirst(id);
            }
        }
    }

    public byte[] SaveRaw()
    {
        var ms = new MemoryStream();
        WriteBlockDelegate write = (_, data, size) =>
        {
            var span = new ReadOnlySpan<byte>((void*)data, checked((int)size));
            ms.Write(span);
            return 1;
        };
        var fw = new FPDF_FILEWRITE { version = 1, WriteBlock = Marshal.GetFunctionPointerForDelegate(write) };
        int ok = Pdfium.FPDF_SaveAsCopy(_doc, ref fw, Pdfium.FPDF_NO_INCREMENTAL);
        GC.KeepAlive(write);
        if (ok == 0) throw new IOException("PDFium could not write the document.");
        return ms.ToArray();
    }

    /// <summary>A new PDF holding only the given pages, markups included (dragging pages out, Export).</summary>
    public byte[] Extract(IList<int> ids, Dictionary<int, List<Annotation>> annots, Func<string, double, double, List<string>> wrap)
    {
        FormKillFocus();
        var wanted = annots.Where(kv => ids.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        return WithAnnotations(wanted, wrap, () =>
        {
            var dst = CreateEmpty();
            try
            {
                var idx = ids.Select(IndexOf).Where(i => i >= 0).ToArray();
                fixed (int* p = idx) Pdfium.FPDF_ImportPagesByIndex(dst._doc, _doc, p, (nuint)idx.Length, 0);
                return dst.SaveRaw();
            }
            finally { dst.Dispose(); }
        });
    }
}
