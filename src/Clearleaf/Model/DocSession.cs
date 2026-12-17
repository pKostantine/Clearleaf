using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clearleaf.Engine;

namespace Clearleaf.Model;

public sealed class PageModel : INotifyPropertyChanged
{
    public int Id { get; }
    PageGeom _geom;
    public PageGeom Geom { get => _geom; set { if (_geom != value) { _geom = value; Raise(nameof(ThumbAspect)); } } }
    public bool GeomExact { get; set; }
    public List<Annotation> Annots { get; set; } = new();
    public TextInfo Text { get; set; }
    public PageInteractive Interactive { get; set; }
    public int Version { get; set; } // bumps whenever the rendered pixels would change

    int _number;
    public int Number { get => _number; set { if (_number != value) { _number = value; Raise(); } } }

    ImageSource _thumb;
    public ImageSource Thumb { get => _thumb; set { _thumb = value; Raise(); } }
    public double ThumbAspect => Geom.DisplayW <= 0 ? 1.294 : Geom.DisplayH / Geom.DisplayW;
    public int ThumbVersion = -1;

    public PageModel(int id, PageGeom geom) { Id = id; Geom = geom; }

    public event PropertyChangedEventHandler PropertyChanged;
    public void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SearchHit
{
    public PageModel Page { get; init; }
    public int Start { get; init; }
    public int Count { get; init; }
    public string Before { get; init; } = "";
    public string Match { get; init; } = "";
    public string After { get; init; } = "";
    public string PageLabel => $"Page {Page.Number}";
}

/// <summary>
/// The open document as the UI sees it. All PDFium work is posted to <see cref="PdfWorker"/>;
/// this class lives on the UI thread and owns the editable markups and the undo history.
/// </summary>
public sealed class DocSession : INotifyPropertyChanged
{
    readonly Dispatcher _ui;
    public PdfWorker Worker => PdfWorker.Shared;
    public PdfDoc Doc { get; private set; }
    public ObservableCollection<PageModel> Pages { get; } = new();
    public string FilePath { get; private set; }
    public string Password { get; private set; }
    public List<OutlineItem> Outline { get; private set; } = new();

    /// <summary>Dark Pages for this document only. Explicit means the user chose it for this PDF.</summary>
    public bool DarkPages { get; set; }
    public bool DarkPagesExplicit { get; set; }
    public bool HasForm => Doc?.HasForm == true;

    bool _dirty;
    public bool IsDirty { get => _dirty; private set { if (_dirty != value) { _dirty = value; Raise(); Raise(nameof(Subtitle)); } } }
    public string DisplayName => FilePath == null ? "Untitled" : Path.GetFileName(FilePath);
    public string Subtitle => (Pages.Count == 1 ? "1 page" : $"{Pages.Count} pages") + (IsDirty ? "  ·  Edited" : "");

    /// <summary>Structure changed: pages added, removed, reordered or resized.</summary>
    public event Action StructureChanged;
    /// <summary>A page's pixels changed (rotation, forms, redaction): re-render it.</summary>
    public event Action<PageModel> PageVisualChanged;
    /// <summary>A page's markups changed: redraw its overlay.</summary>
    public event Action<PageModel> AnnotationsChanged;

    DocSession(Dispatcher ui) { _ui = ui; }

    // ------------------------------------------------------------------ open

    public static async Task<DocSession> OpenAsync(string path, Func<string> askPassword)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        var s = new DocSession(Dispatcher.CurrentDispatcher) { FilePath = Path.GetFullPath(path) };
        string pw = null;
        while (true)
        {
            try
            {
                var doc = await PdfWorker.Shared.Run(() => PdfDoc.Open(bytes, pw), PdfWorker.High);
                s.Password = pw;
                await s.AttachAsync(doc);
                return s;
            }
            catch (PasswordRequiredException)
            {
                pw = askPassword();
                if (pw == null) return null;
            }
        }
    }

    public static async Task<DocSession> FromBytesAsync(byte[] bytes, string displayPath = null)
    {
        var s = new DocSession(Dispatcher.CurrentDispatcher) { FilePath = displayPath };
        var doc = await PdfWorker.Shared.Run(() => PdfDoc.Open(bytes), PdfWorker.High);
        await s.AttachAsync(doc);
        if (displayPath == null) s.IsDirty = true;
        return s;
    }

    async Task AttachAsync(PdfDoc doc, IList<List<Annotation>> annotsByIndex = null)
    {
        var old = Doc;
        Doc = doc;
        doc.PageInvalidated += id => _ui.BeginInvoke(() =>
        {
            var p = Pages.FirstOrDefault(x => x.Id == id);
            if (p != null) { p.Version++; PageVisualChanged?.Invoke(p); }
        });
        var info = await Run(d => (Ids: d.PageIds.ToList(), Geo: d.PageIds.Select(d.QuickGeometry).ToList(), Outline: d.Outline()), PdfWorker.High);
        if (old != null) await Worker.Run(old.Dispose, PdfWorker.High);
        Pages.Clear();
        for (int i = 0; i < info.Ids.Count; i++)
        {
            var pm = new PageModel(info.Ids[i], info.Geo[i]) { Number = i + 1 };
            if (annotsByIndex != null && i < annotsByIndex.Count) pm.Annots = annotsByIndex[i];
            Pages.Add(pm);
        }
        Outline = info.Outline;
        StructureChanged?.Invoke();
        Raise(nameof(Subtitle));
    }

    // ------------------------------------------------------------------ worker bridge

    /// <summary>Runs on the PDF thread, then folds in any markups found in newly loaded pages.</summary>
    public async Task<T> Run<T>(Func<PdfDoc, T> work, int priority = PdfWorker.Normal, Func<bool> stillWanted = null)
    {
        var doc = Doc;
        var result = await Worker.Run(() =>
        {
            var r = work(doc);
            return (r, imports: doc.TakeImports());
        }, priority, stillWanted);
        if (result.imports != null) MergeImports(result.imports);
        return result.r;
    }

    void MergeImports(Dictionary<int, List<Annotation>> imports)
    {
        foreach (var (id, list) in imports)
        {
            var p = Pages.FirstOrDefault(x => x.Id == id);
            if (p == null) continue;
            p.Annots.AddRange(list);
            AnnotationsChanged?.Invoke(p);
        }
    }

    public PageModel PageById(int id) => Pages.FirstOrDefault(p => p.Id == id);

    public async Task<TextInfo> TextAsync(PageModel p)
    {
        if (p.Text != null) return p.Text;
        p.Text = await Run(d => d.GetText(p.Id), PdfWorker.High);
        return p.Text;
    }

    public async Task<PageInteractive> InteractiveAsync(PageModel p)
    {
        if (p.Interactive != null) return p.Interactive;
        p.Interactive = await Run(d => d.Interactive(p.Id), PdfWorker.Normal);
        return p.Interactive;
    }

    // ------------------------------------------------------------------ undo

    sealed class Snapshot
    {
        public string Name;
        public byte[] Pdf;                                // set for structural changes
        public List<List<Annotation>> ByIndex;            // with Pdf
        public Dictionary<int, List<Annotation>> ById;    // markup-only changes
    }

    readonly Stack<Snapshot> _undo = new(), _redo = new();
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoName => _undo.Count > 0 ? _undo.Peek().Name : "";
    public string RedoName => _redo.Count > 0 ? _redo.Peek().Name : "";

    Snapshot MarkupSnapshot(string name) => new()
    {
        Name = name,
        ById = Pages.ToDictionary(p => p.Id, p => p.Annots.Select(a => a.Clone()).ToList())
    };

    async Task<Snapshot> FullSnapshot(string name)
    {
        var bytes = await Run(d => d.SaveRaw(), PdfWorker.High);
        return new Snapshot { Name = name, Pdf = bytes, ByIndex = Pages.Select(p => p.Annots.Select(a => a.Clone()).ToList()).ToList() };
    }

    /// <summary>Call before changing markups; the change becomes one undo step.</summary>
    public void Checkpoint(string name)
    {
        _undo.Push(MarkupSnapshot(name));
        _redo.Clear();
        IsDirty = true;
        RaiseUndo();
    }

    async Task Restore(Snapshot s)
    {
        if (s.Pdf != null)
        {
            var doc = await Worker.Run(() => PdfDoc.Open(s.Pdf, Password), PdfWorker.High);
            await AttachAsync(doc, s.ByIndex);
        }
        else
        {
            foreach (var p in Pages)
            {
                p.Annots = s.ById.TryGetValue(p.Id, out var l) ? l.Select(a => a.Clone()).ToList() : new();
                AnnotationsChanged?.Invoke(p);
            }
        }
    }

    public async Task UndoAsync()
    {
        if (_undo.Count == 0) return;
        var s = _undo.Pop();
        _redo.Push(s.Pdf != null ? await FullSnapshot(s.Name) : MarkupSnapshot(s.Name));
        await Restore(s);
        IsDirty = true;
        RaiseUndo();
    }

    public async Task RedoAsync()
    {
        if (_redo.Count == 0) return;
        var s = _redo.Pop();
        _undo.Push(s.Pdf != null ? await FullSnapshot(s.Name) : MarkupSnapshot(s.Name));
        await Restore(s);
        IsDirty = true;
        RaiseUndo();
    }

    void RaiseUndo() { Raise(nameof(CanUndo)); Raise(nameof(CanRedo)); }

    // ------------------------------------------------------------------ markups

    public void AddAnnotation(PageModel p, Annotation a, string name = null)
    {
        Checkpoint(name ?? "Add " + a.Describe());
        p.Annots.Add(a);
        AnnotationsChanged?.Invoke(p);
    }

    public void RemoveAnnotation(PageModel p, Annotation a)
    {
        Checkpoint("Delete " + a.Describe());
        p.Annots.Remove(a);
        AnnotationsChanged?.Invoke(p);
    }

    public void NotifyAnnotations(PageModel p) => AnnotationsChanged?.Invoke(p);

    /// <summary>Every page's pixels changed (Dark Pages toggled): re-render pages and thumbnails.</summary>
    public void RefreshAllVisuals()
    {
        foreach (var p in Pages)
        {
            p.Version++;
            PageVisualChanged?.Invoke(p);
            AnnotationsChanged?.Invoke(p);
        }
    }

    /// <summary>Form edits change the document directly; they are saved but not undoable.</summary>
    public void MarkDirty() => IsDirty = true;

    public IEnumerable<(PageModel Page, Annotation Annot)> AllAnnotations() =>
        Pages.SelectMany(p => p.Annots.Select(a => (p, a)));

    // ------------------------------------------------------------------ structure

    async Task Structural(string name, Func<PdfDoc, object> op)
    {
        var snap = await FullSnapshot(name);
        await Run(op, PdfWorker.High);
        _undo.Push(snap);
        _redo.Clear();
        IsDirty = true;
        RaiseUndo();
        await SyncPages();
    }

    /// <summary>Re-reads the page list after an operation, keeping models (and their markups) by id.</summary>
    async Task SyncPages()
    {
        var info = await Run(d => (Ids: d.PageIds.ToList(), Geo: d.PageIds.Select(d.QuickGeometry).ToList()), PdfWorker.High);
        var byId = Pages.ToDictionary(p => p.Id);
        var next = new List<PageModel>();
        for (int i = 0; i < info.Ids.Count; i++)
        {
            // Existing pages keep their exact geometry; only new pages start from the quick size.
            if (!byId.TryGetValue(info.Ids[i], out var pm)) pm = new PageModel(info.Ids[i], info.Geo[i]);
            pm.Number = i + 1;
            next.Add(pm);
        }
        for (int i = Pages.Count - 1; i >= 0; i--) if (!next.Contains(Pages[i])) Pages.RemoveAt(i);
        for (int i = 0; i < next.Count; i++)
        {
            int at = Pages.IndexOf(next[i]);
            if (at == i) continue;
            if (at < 0) Pages.Insert(i, next[i]); else Pages.Move(at, i);
        }
        StructureChanged?.Invoke();
        Raise(nameof(Subtitle));
    }

    public async Task RotateAsync(IList<PageModel> pages, int quarterTurns)
    {
        if (pages.Count == 0) return;
        var ids = pages.Select(p => p.Id).ToList();
        await Structural(quarterTurns > 0 ? "Rotate Right" : "Rotate Left", d =>
        {
            foreach (var id in ids) d.Rotate(id, quarterTurns);
            return null;
        });
        foreach (var p in pages)
        {
            p.Geom = await Run(d => d.Geometry(p.Id), PdfWorker.High);
            p.GeomExact = true;
            p.Version++;
            p.Interactive = null;
            PageVisualChanged?.Invoke(p);
        }
        StructureChanged?.Invoke();
    }

    public async Task DeleteAsync(IList<PageModel> pages)
    {
        if (pages.Count == 0 || pages.Count >= Pages.Count) return;
        var ids = pages.Select(p => p.Id).ToList();
        await Structural(pages.Count == 1 ? "Delete Page" : "Delete Pages", d => { d.Delete(ids); return null; });
    }

    public async Task MoveAsync(IList<PageModel> pages, int insertBeforeIndex)
    {
        var ordered = pages.OrderBy(p => Pages.IndexOf(p)).ToList();
        int dest = insertBeforeIndex - ordered.Count(p => Pages.IndexOf(p) < insertBeforeIndex);
        if (ordered.Select((p, i) => Pages.IndexOf(p) == dest + i).All(x => x)) return;
        var ids = ordered.Select(p => p.Id).ToList();
        await Structural("Move Pages", d => { d.Move(ids, dest); return null; });
    }

    public async Task InsertPdfAsync(byte[] bytes, int at, string password = null)
    {
        await Structural("Insert Pages", d =>
        {
            var src = PdfDoc.Open(bytes, password);
            try
            {
                // Bring the inserted file's own Clearleaf markups along as editable markups.
                src.EnsureAllImported();
                var imports = src.TakeImports();
                var added = d.ImportFrom(src, null, at);
                _pendingInsertMarkups = imports == null ? null : added.Select((id, i) => (id, src.PageIds[i]))
                    .Where(t => imports.ContainsKey(t.Item2)).ToDictionary(t => t.id, t => imports[t.Item2]);
                return null;
            }
            finally { src.Dispose(); }
        });
        if (_pendingInsertMarkups != null)
        {
            foreach (var (id, list) in _pendingInsertMarkups)
            {
                var p = PageById(id);
                if (p != null) { p.Annots.AddRange(list); AnnotationsChanged?.Invoke(p); }
            }
            _pendingInsertMarkups = null;
        }
    }
    Dictionary<int, List<Annotation>> _pendingInsertMarkups;

    public async Task InsertImageAsync(BitmapSource img, int at)
    {
        var conv = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight;
        var px = new byte[w * h * 4];
        conv.CopyPixels(px, w * 4, 0);
        // Composite over white: PDF pages have no transparency of their own.
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = px[i + 3];
            if (a == 255) continue;
            px[i] = (byte)(px[i] * a / 255 + 255 - a);
            px[i + 1] = (byte)(px[i + 1] * a / 255 + 255 - a);
            px[i + 2] = (byte)(px[i + 2] * a / 255 + 255 - a);
            px[i + 3] = 255;
        }
        await Structural("Insert Image", d => { d.InsertImage(px, w, h, at); return null; });
    }

    public async Task InsertBlankAsync(int at)
    {
        var refPage = Pages.Count > 0 ? Pages[Math.Clamp(at - 1, 0, Pages.Count - 1)].Geom : new PageGeom(0, 0, 612, 792, 0);
        await Structural("Insert Blank Page", d => { d.InsertBlank(at, refPage.W0, refPage.H0); return null; });
    }

    public async Task CropAsync(PageModel p, PRect r)
    {
        await Structural("Crop", d => { d.Crop(p.Id, r); return null; });
        p.Geom = await Run(d => d.Geometry(p.Id), PdfWorker.High);
        p.GeomExact = true;
        p.Version++;
        p.Text = null; p.Interactive = null;
        PageVisualChanged?.Invoke(p);
        StructureChanged?.Invoke();
    }

    public bool HasPendingRedactions => Pages.Any(p => p.Annots.Any(a => a.Kind == AnnotKind.Redact));

    public async Task ApplyRedactionsAsync()
    {
        var work = Pages.Select(p => (p, boxes: p.Annots.Where(a => a.Kind == AnnotKind.Redact).Select(a => a.Box).ToList()))
                        .Where(t => t.boxes.Count > 0).ToList();
        if (work.Count == 0) return;
        await Structural("Redact", d =>
        {
            foreach (var (p, boxes) in work) d.Redact(p.Id, boxes);
            return null;
        });
        foreach (var (p, _) in work)
        {
            p.Annots.RemoveAll(a => a.Kind == AnnotKind.Redact);
            p.Text = null; p.Interactive = null; p.Version++;
            AnnotationsChanged?.Invoke(p);
            PageVisualChanged?.Invoke(p);
        }
    }

    // ------------------------------------------------------------------ save / export

    Dictionary<int, List<Annotation>> AnnotationMap() =>
        Pages.Where(p => p.Annots.Count > 0).ToDictionary(p => p.Id, p => p.Annots.Select(a => a.Clone()).ToList());

    /// <summary>Makes sure markups from pages not yet viewed are known before writing the file.</summary>
    public async Task EnsureAllImportedAsync()
    {
        if (await Worker.Run(() => Doc.AllImported, PdfWorker.High)) return;
        await Run(d => { d.EnsureAllImported(); return true; }, PdfWorker.High);
    }

    public async Task<byte[]> BuildBytesAsync()
    {
        await EnsureAllImportedAsync();
        var map = AnnotationMap();
        return await Run(d => d.Save(map, TextLayout.Wrap), PdfWorker.High);
    }

    public async Task SaveAsync(string path)
    {
        var bytes = await BuildBytesAsync();
        var tmp = path + ".clearleaf-tmp";
        await File.WriteAllBytesAsync(tmp, bytes);
        File.Move(tmp, path, true);
        FilePath = Path.GetFullPath(path);
        IsDirty = false;
        Raise(nameof(DisplayName));
    }

    public async Task<byte[]> ExtractAsync(IList<PageModel> pages)
    {
        await EnsureAllImportedAsync();
        var ids = pages.Select(p => p.Id).ToList();
        var map = AnnotationMap();
        return await Run(d => d.Extract(ids, map, TextLayout.Wrap), PdfWorker.High);
    }

    /// <summary>
    /// Synchronous extract for drag and drop, which must have its file before DoDragDrop starts.
    /// The worker never waits on the UI thread, so blocking here cannot deadlock.
    /// </summary>
    public byte[] ExtractSync(IList<PageModel> pages)
    {
        var doc = Doc;
        var imports = Worker.Run(() => { doc.EnsureAllImported(); return doc.TakeImports(); }, PdfWorker.High).GetAwaiter().GetResult();
        if (imports != null) MergeImports(imports);
        var ids = pages.Select(p => p.Id).ToList();
        var map = AnnotationMap();
        return Worker.Run(() => doc.Extract(ids, map, TextLayout.Wrap), PdfWorker.High).GetAwaiter().GetResult();
    }

    public void Close()
    {
        var d = Doc;
        Doc = null;
        if (d != null) Worker.Run(d.Dispose, PdfWorker.High);
    }

    public event PropertyChangedEventHandler PropertyChanged;
    void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
