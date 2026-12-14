using System.Collections.Concurrent;
using Clearleaf.Interop;

namespace Clearleaf.Engine;

/// <summary>
/// PDFium is not thread-safe, so every call into it runs on this one thread.
/// Jobs carry a priority: interactive work (visible pages, edits) jumps ahead of
/// background work (thumbnails, search). Stale jobs can be skipped via a predicate.
/// </summary>
public sealed class PdfWorker
{
    public const int High = 0, Normal = 1, Low = 2;

    static readonly Lazy<PdfWorker> _shared = new(() => new PdfWorker());
    public static PdfWorker Shared => _shared.Value;

    readonly object _lock = new();
    readonly LinkedList<Job>[] _queues = { new(), new(), new() };
    readonly SemaphoreSlim _signal = new(0);
    readonly Thread _thread;

    sealed class Job
    {
        public Func<object> Work;
        public Func<bool> StillWanted;
        public TaskCompletionSource<object> Tcs;
    }

    PdfWorker()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "PDFium", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        Run(() => { Pdfium.FPDF_InitLibrary(); return true; }, High).Wait();
    }

    public bool IsWorkerThread => Thread.CurrentThread == _thread;

    public Task<T> Run<T>(Func<T> work, int priority = Normal, Func<bool> stillWanted = null)
    {
        if (IsWorkerThread)
        {
            try { return Task.FromResult(work()); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new Job { Work = () => work(), StillWanted = stillWanted, Tcs = tcs };
        lock (_lock) _queues[priority].AddLast(job);
        _signal.Release();
        return tcs.Task.ContinueWith(t =>
        {
            if (t.IsFaulted) throw t.Exception!.InnerException!;
            if (t.IsCanceled) throw new TaskCanceledException();
            return (T)t.Result;
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    public Task Run(Action work, int priority = Normal) => Run(() => { work(); return true; }, priority);

    void Loop()
    {
        while (true)
        {
            _signal.Wait();
            Job job = null;
            lock (_lock)
            {
                foreach (var q in _queues)
                {
                    if (q.First != null) { job = q.First.Value; q.RemoveFirst(); break; }
                }
            }
            if (job == null) continue;
            if (job.StillWanted != null && !job.StillWanted())
            {
                job.Tcs.TrySetCanceled();
                continue;
            }
            try { job.Tcs.TrySetResult(job.Work()); }
            catch (Exception ex) { job.Tcs.TrySetException(ex); }
        }
    }
}
