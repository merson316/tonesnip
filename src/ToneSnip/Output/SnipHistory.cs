using ToneSnip.App.Capture;
using ToneSnip.Core.Config;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Core.Imaging;
using ToneSnip.Core.Output;
using ToneSnip.Windows;
using ToneSnip.Windows.Imaging;

namespace ToneSnip.App.Output;

/// <summary>A history entry plus what the session still has in memory for it (the PNG of a recent snip).</summary>
public sealed class HistoryItem(HistoryEntry entry)
{
    public HistoryEntry Entry { get; set; } = entry;
    public CaptureResult? Result { get; set; }
    /// <summary>Whether the snip's drive or share could not be reached when last probed (unplugged, offline).
    /// Such a row is kept but left out of <see cref="SnipHistory.Shown"/> until it is back. Refreshed off the UI
    /// thread by <see cref="SnipHistory.ProbeAsync"/>, since File.Exists can stall on a network share.</summary>
    public bool Unreachable { get; internal set; }
    /// <summary>Whether deleting the file would reach the Recycle Bin. Cached with <see cref="Unreachable"/>; true until
    /// probed.</summary>
    public bool RecycleBinCovers { get; internal set; } = true;
    /// <summary>Whether <see cref="HistoryEntry.Thumb"/> is still being written on the thread pool. The flyout shows
    /// the placeholder meanwhile and loads the file once this clears (<see cref="SnipHistory.Changed"/>).</summary>
    public bool ThumbPending { get; internal set; }
    /// <summary>Thumbnail writes started for this row, so one that finishes after a newer one is discarded.</summary>
    internal int ThumbWrites;
}

/// <summary>Recent snips: history.json plus one thumbnail PNG per snip under thumbs/. Toasts and the flyout share the thumbnails.</summary>
public sealed class SnipHistory
{
    /// <summary>The long edge of the thumbnail PNG, sized for display in physical pixels on high-DPI monitors.</summary>
    public const int ThumbMaxEdge = 720;
    private readonly ILog _log;
    private readonly string _path = Path.Combine(AppPaths.Dir, "history.json");
    private readonly string _thumbDir = Path.Combine(AppPaths.Dir, "thumbs");
    private readonly Func<string> _saveFolder;
    /// <summary>Read at delete time, since the setting can change while the app runs.</summary>
    private readonly Func<bool> _recycle;
    /// <summary>Folders this process has written a snip into (such as the editor's "Save as…"), trusted by
    /// <see cref="MayDelete"/>. Deliberately not persisted, because history.json is untrusted input.</summary>
    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);
    private HistoryList _list;
    private readonly List<HistoryItem> _items = new();
    public IReadOnlyList<HistoryItem> Items => _items;
    /// <summary>The rows Recent shows: every item but those whose drive or share is out of reach.</summary>
    public IReadOnlyList<HistoryItem> Shown => _items.Where(i => !i.Unreachable).ToList();
    public event Action? Changed;

    /// <param name="saveFolder">Read at delete time, since the save folder can change while the app runs.</param>
    /// <param name="deleteToRecycleBin"><c>SnipSettings.DeleteToRecycleBin</c>, read the same way; defaults to
    /// on.</param>
    /// <param name="limit"><c>SnipSettings.HistoryLimit</c> at startup; <see cref="ApplyLimit"/> takes a later
    /// change. Rows beyond it in history.json are dropped, and <see cref="SweepOrphanThumbs"/> deletes their
    /// thumbnails.</param>
    public SnipHistory(ILog log, Func<string>? saveFolder = null, Func<bool>? deleteToRecycleBin = null, int limit = HistoryList.DefaultMax)
    {
        _log = log;
        _saveFolder = saveFolder ?? (() => Path.Combine(AppPaths.Pictures, SnipSettings.DefaultSaveFolderName));
        _recycle = deleteToRecycleBin ?? (() => true);
        // Never fatal: an unreadable history.json must not break startup.
        try
        {
            (List<HistoryEntry>? saved, string? err) = JsonFile.Load(_path, HistoryJson.Default.ListHistoryEntry);
            if (err != null) log.Warn("history: " + err);
            _list = new HistoryList(saved, limit);
        }
        catch (Exception e) { log.Warn("history: " + e.Message); _list = new HistoryList(max: limit); }
        foreach (HistoryEntry e in _list.Entries) _items.Add(new HistoryItem(e));
    }

    /// <summary>
    /// Checks each row's file (<see cref="HistoryList.Probe"/>, Recycle Bin available) on the thread pool and applies the
    /// results on the calling (UI) thread: a row whose file was moved or deleted is dropped with its thumbnail, a row
    /// whose drive or share cannot be reached is hidden until it can, and <see cref="Changed"/> is raised if anything
    /// changed.
    /// </summary>
    public Task ProbeAsync() => _probing is { IsCompleted: false } running ? running : _probing = Probe();

    /// <summary>The probe under way, which a second caller joins rather than starting another: a stalled network share
    /// would otherwise tie up one pool thread per call.</summary>
    private Task? _probing;

    private async Task Probe()
    {
        HistoryItem[] items = _items.ToArray();
        Probed[] found = await Task.Run(() => Examine(items));
        Apply(items, found);
    }

    /// <summary>What <see cref="Examine"/> found for one row, with the path it looked at.</summary>
    private readonly record struct Probed(string? Path, HistoryProbe Verdict, bool Covers);

    /// <summary>The disk half of <see cref="ProbeAsync"/>: may stall on a network share, so never on the UI thread
    /// outside the harness.</summary>
    private static Probed[] Examine(HistoryItem[] items) => items.Select(i =>
    {
        string? path = i.Entry.Path;
        try
        {
            HistoryProbe verdict = HistoryList.Probe(path, File.Exists, Directory.Exists);
            return new Probed(path, verdict, verdict == HistoryProbe.Keep && PathGuard.IsSafeAbsolute(path) && Shell.RecycleBinCovers(path!));
        }
        // A probe that failed proves nothing about the file, so the row is hidden rather than dropped.
        catch { return new Probed(path, HistoryProbe.Hide, false); }
    }).ToArray();

    /// <summary>The UI-thread half of <see cref="ProbeAsync"/>.</summary>
    private void Apply(HistoryItem[] items, Probed[] found)
    {
        bool changed = false;
        List<HistoryItem> gone = new();
        for (int n = 0; n < items.Length; n++)
        {
            HistoryItem item = items[n];
            // A row deleted, or saved to another file, while the probe ran has a stale verdict.
            if (!_items.Contains(item) || !string.Equals(item.Entry.Path, found[n].Path, StringComparison.OrdinalIgnoreCase)) continue;
            if (found[n].Verdict == HistoryProbe.Remove) { gone.Add(item); continue; }
            bool hide = found[n].Verdict == HistoryProbe.Hide;
            if (item.Unreachable == hide && item.RecycleBinCovers == found[n].Covers) continue;
            item.Unreachable = hide;
            item.RecycleBinCovers = found[n].Covers;
            changed = true;
        }
        bool listed = false;
        // Only the thumbnail is the app's own; an HDR copy left behind by the moved or deleted file is the user's.
        foreach (HistoryItem item in gone)
        {
            DeleteOwn(item.Entry.Thumb, Png);
            listed |= _list.Remove(item.Entry.Id);
            _items.Remove(item);
        }
        if (gone.Count > 0) _log.Info($"history: {gone.Count} row(s) dropped, their files were moved or deleted");
        // Harness rows are in memory only (SeedForHarness), so they leave nothing to save.
        if (listed) Save();
        else if (changed || gone.Count > 0) Changed?.Invoke();
    }

    /// <summary>
    /// Takes a new <c>SnipSettings.HistoryLimit</c>. A lower one drops the oldest rows now and deletes their thumbnails,
    /// which are the app's own cache; the snips' files and HDR copies stay where they are, as when a row falls off the
    /// end. UI thread.
    /// </summary>
    public void ApplyLimit(int limit)
    {
        if (limit < 1 || limit == _list.Max) return;
        List<HistoryEntry> dropped = _list.Resize(limit);
        foreach (HistoryEntry e in dropped) { DeleteOwn(e.Thumb, Png); _items.RemoveAll(i => i.Entry.Id == e.Id); }
        _log.Info(dropped.Count > 0 ? $"history: keeps {limit} snips, {dropped.Count} older row(s) dropped" : $"history: keeps {limit} snips");
        if (dropped.Count > 0) Save();
    }

    /// <summary>Deletes thumbnails no row names (<see cref="HistoryList.OrphanThumbs"/>), on the thread pool. Only files
    /// older than this process are touched, so a thumbnail written during the sweep is safe.</summary>
    public void SweepOrphanThumbs()
    {
        HistoryEntry[] entries = _list.Entries.ToArray();
        DateTime started = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(_thumbDir)) return;
                IEnumerable<string> old = Directory.EnumerateFiles(_thumbDir, "*.png").Where(f => File.GetLastWriteTimeUtc(f) < started);
                List<string> orphans = HistoryList.OrphanThumbs(old, entries);
                foreach (string f in orphans) { try { File.Delete(f); } catch (Exception e) { _log.Warn("thumbnail sweep: " + e.Message); } }
                if (orphans.Count > 0) _log.Info($"thumbnail sweep: {orphans.Count} orphaned thumbnail(s) deleted");
            }
            catch (Exception e) { _log.Warn("thumbnail sweep: " + e.Message); }
        });
    }

#if TONESNIP_HARNESS
    /// <summary>Screenshot harness: replaces the list with synthetic rows, in memory only. The caller owns the files
    /// the entries name.</summary>
    internal void SeedForHarness(IEnumerable<HistoryEntry> entries)
    {
        _items.Clear();
        // _list is what Save() writes, so a seeded run has nothing to persist.
        _list = new HistoryList();
        // The harness wrote these files itself, so their folder is trusted as any folder a snip was saved into is, and
        // the probe below deletes a dropped row's thumbnail rather than refusing it.
        foreach (HistoryEntry e in entries) { _items.Add(new HistoryItem(e)); Wrote(e.Path); }
        // Probed synchronously so a screenshot does not race ProbeAsync.
        HistoryItem[] items = _items.ToArray();
        Apply(items, Examine(items));
        Changed?.Invoke();
    }
#endif

    /// <summary>
    /// Records a finished snip and starts writing its thumbnail on the thread pool. The row is in the list at once; the
    /// returned task completes on the calling (UI) thread with the thumbnail's path once the file is written, which is
    /// when the toast can show it, or with null when the write failed.
    /// </summary>
    /// <param name="kind">A pin or Copy text snip from the snip screen; a window snip is marked from the result.</param>
    /// <param name="text">The text a Copy text snip recognised.</param>
    public Task<string?> Add(CaptureResult r, HistoryKind kind = HistoryKind.None, string? text = null)
    {
        BgraImage img = r.Output ?? r.Image;
        string id = Guid.NewGuid().ToString("N");
        string thumb = Path.Combine(_thumbDir, id + ".png");
        Wrote(r.SavedPath); Wrote(r.HdrPath);
        if (r.OfWindow) kind |= HistoryKind.Window;
        var entry = new HistoryEntry(id, r.SavedPath, r.TakenLocal.ToUniversalTime(), img.Width, img.Height, r.AnyHdr, thumb, r.HdrPath, kind, HistoryList.ClipText(text));
        foreach (HistoryEntry dropped in _list.Add(entry)) { DeleteOwn(dropped.Thumb, Png); _items.RemoveAll(i => i.Entry.Id == dropped.Id); }
        foreach (HistoryItem older in _items.Skip(2)) older.Result = null;   // only the newest few keep their PNG in memory
        var item = new HistoryItem(entry) { Result = r };
        _items.Insert(0, item);
        Task<string?> written = WriteThumb(item, img, thumb, keepOld: false);
        Save();
        return written;
    }

    /// <summary>After the editor saved over a snip's own file: rewrites that entry's size at once, and its thumbnail
    /// once the new one is written on the thread pool.</summary>
    public void Replace(CaptureResult r, BgraImage img)
    {
        // Match by path first: after a Save as… the result's own entry still names the original file.
        HistoryItem? item = (r.SavedPath == null ? null : _items.FirstOrDefault(i => string.Equals(i.Entry.Path, r.SavedPath, StringComparison.OrdinalIgnoreCase)))
            ?? _items.FirstOrDefault(i => i.Result == r);
        if (item == null) return;
        // A fresh filename, not an overwrite: images are cached by URI, so a rewritten path would show the old bitmap.
        // The row keeps showing the old thumbnail until the new file exists, and keeps it if the write fails.
        string thumb = Path.Combine(_thumbDir, Guid.NewGuid().ToString("N") + ".png");
        item.Result = null;   // the retained result holds pre-edit pixels; Load decodes the new file instead
        // After a Save as… r.HdrPath may name the original snip's sidecar; adopt it only if it belongs to this path.
        bool ownsSidecar = OwnsSidecar(r.SavedPath, r.HdrPath);
        string? hdrPath = ownsSidecar ? r.HdrPath : item.Entry.HdrPath;
        // Record only folders this call actually wrote into.
        Wrote(r.SavedPath);
        if (ownsSidecar) Wrote(r.HdrPath);
        item.Entry = item.Entry with { Path = r.SavedPath, Width = img.Width, Height = img.Height, HdrPath = hdrPath };
        _list.Update(item.Entry);   // in place: Add would move a re-saved older snip to the front of the list
        _ = WriteThumb(item, img, thumb, keepOld: true);
        Save();
    }

    /// <summary>
    /// Scales <paramref name="img"/> to a thumbnail and writes it to <paramref name="thumb"/> on the thread pool: the
    /// PNG encode used to run on the UI thread, in front of the toast. The result is applied back on the calling (UI)
    /// thread, which raises <see cref="Changed"/> so the flyout loads the file.
    /// <para>With <paramref name="keepOld"/> (a re-save) the entry names the new file only once it is written, and the
    /// old file is deleted then; otherwise the entry already names it and is marked pending until it lands.</para>
    /// <para>A write overtaken by a newer one for the same row (an editor save straight after the snip) keeps its file
    /// while the entry still names it: the newer write may yet fail, and until it lands this is the row's only
    /// thumbnail, so it also clears the pending mark. Once the entry names another file, or the row has left the list,
    /// the overtaken write deletes its own file.</para>
    /// <para>Returns the file written, or null when the write failed or its file was deleted as unwanted.</para>
    /// </summary>
    private async Task<string?> WriteThumb(HistoryItem item, BgraImage img, string thumb, bool keepOld)
    {
        int write = ++item.ThumbWrites;
        if (!keepOld) item.ThumbPending = true;
        string dir = _thumbDir;
        bool ok = await Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(thumb, Bitmaps.EncodePng(Bitmaps.Thumbnail(img, ThumbMaxEdge)));
                return true;
            }
            catch (Exception e) { _log.Warn("thumbnail: " + e.Message); return false; }
        });
        bool listed = _items.Contains(item);
        bool named = listed && string.Equals(item.Entry.Thumb, thumb, StringComparison.OrdinalIgnoreCase);
        if (write != item.ThumbWrites || !listed)
        {
            if (named)
            {
                // Overtaken, but still the row's thumbnail: shown until the newer write replaces it.
                if (ok && item.ThumbPending) { item.ThumbPending = false; Changed?.Invoke(); }
                return ok ? thumb : null;
            }
            if (ok) DeleteOwn(thumb, Png);
            return null;
        }
        // A failed re-save leaves the row on its old file, which an earlier write may still be writing (that write
        // clears the mark as it lands, above).
        if (!keepOld || ok) item.ThumbPending = false;
        if (keepOld && ok)
        {
            string old = item.Entry.Thumb;
            item.Entry = item.Entry with { Thumb = thumb };
            _list.Update(item.Entry);
            // An earlier write still under way for the old file deletes it when it lands, since the row no longer
            // names it.
            DeleteOwn(old, Png);
            Save();
        }
        else Changed?.Invoke();
        return ok ? thumb : null;
    }

    private static bool OwnsSidecar(string? sdrPath, string? hdrPath) => HdrOutput.OwnsSidecar(sdrPath, hdrPath);

    /// <summary>Records a second file written from the same snip (the editor's Save as…). Keeps no in-memory result.</summary>
    public void AddSavedCopy(CaptureResult r, string path, BgraImage img)
    {
        // Save as… over a file that already has a row (its own, or another snip's) updates that row instead of adding a twin.
        if (_items.Any(i => string.Equals(i.Entry.Path, path, StringComparison.OrdinalIgnoreCase))) { Replace(r, img); return; }
        string id = Guid.NewGuid().ToString("N");
        string thumb = Path.Combine(_thumbDir, id + ".png");
        Wrote(path);
        var entry = new HistoryEntry(id, path, r.TakenLocal.ToUniversalTime(), img.Width, img.Height, r.AnyHdr, thumb,
                                     Kind: r.OfWindow ? HistoryKind.Window : HistoryKind.None);
        foreach (HistoryEntry dropped in _list.Add(entry)) { DeleteOwn(dropped.Thumb, Png); _items.RemoveAll(i => i.Entry.Id == dropped.Id); }
        var item = new HistoryItem(entry);
        _items.Insert(0, item);
        _ = WriteThumb(item, img, thumb, keepOld: false);
        Save();
    }

    /// <summary>Keeps text recognised in a row's snip (Copy text on the row), so the search finds it from then on.
    /// Text already kept is not replaced.</summary>
    public void SetText(HistoryItem item, string? text)
    {
        if (item.Entry.Text != null || HistoryList.ClipText(text) is not { } kept || !_items.Contains(item)) return;
        item.Entry = item.Entry with { Text = kept };
        _list.Update(item.Entry);
        Save();
    }

    /// <summary>
    /// Takes the row out of the list at once, then deletes its files and writes history.json off the UI thread, in the
    /// same queue as every other history write: the Recycle Bin's shell call and the link walk in <see cref="MayDelete"/>
    /// can take a noticeable time. As before, a file that cannot be deleted is logged and left where it is; the row is
    /// gone either way. UI thread.
    /// </summary>
    public void Remove(HistoryItem item, bool deleteFile)
    {
        HistoryEntry entry = item.Entry;
        // Read here: the folders this process wrote into change on the UI thread, and the setting can change later.
        string[] roots = DeleteRoots();
        bool recycle = _recycle();
        _list.Remove(entry.Id);
        _items.Remove(item);
        List<HistoryEntry> snapshot = _list.Entries.ToList();
        QueueWrite(() =>
        {
            // The snip and its sidecar may go to the Recycle Bin; the thumbnail is the app's cache and is deleted outright.
            if (deleteFile)
            {
                // On a short-lived STA thread, the apartment the shell's file operation expects (it ran on the UI
                // thread before); the pool's threads are MTA.
                RunInSta(() =>
                {
                    DeleteOwn(entry.Path, SnipFiles, roots, recycle);
                    DeleteOwn(entry.HdrPath, SnipFiles, roots, recycle);
                });
            }
            DeleteOwn(entry.Thumb, Png, roots, recycle: false);
            WriteFile(snapshot);
        });
        Changed?.Invoke();
    }

    /// <summary>Runs <paramref name="work"/> on a new STA thread and waits for it. <paramref name="work"/> logs its own
    /// failures.</summary>
    private static void RunInSta(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true, Name = "history delete" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>A result the viewer can open for this entry: the retained one while it exists, else one decoded from the file.</summary>
    public CaptureResult? ToResult(HistoryItem item)
    {
        if (item.Result != null) return item.Result;
        BgraImage? img = Load(item);
        if (img == null) return null;
        // history.json is untrusted and the editor saves over these paths: Load has checked the snip path, and the
        // sidecar is kept only if it is the one HdrOutput derives for it.
        string? hdr = OwnsSidecar(item.Entry.Path, item.Entry.HdrPath) && PathGuard.IsSafeAbsolute(item.Entry.HdrPath) ? item.Entry.HdrPath : null;
        return new CaptureResult { Image = img, Region = new Core.Geometry.IntRect(0, 0, img.Width, img.Height), AnyHdr = item.Entry.Hdr, Crops = new(), SavedPath = item.Entry.Path, TakenLocal = item.Entry.TakenUtc.ToLocalTime(), HdrPath = hdr };
    }

    /// <summary>The snip as an image: from memory when recent, otherwise decoded from its file. Null when neither exists.</summary>
    public BgraImage? Load(HistoryItem item)
    {
        if (item.Result != null) return item.Result.Peek();
        if (!PathGuard.IsSafeAbsolute(item.Entry.Path) || !File.Exists(item.Entry.Path)) return null;
        try { return Bitmaps.Decode(File.ReadAllBytes(item.Entry.Path)); }
        catch (Exception e) { _log.Warn("history load: " + e.Message); return null; }
    }

    /// <summary>The image and PNG bytes for the flyout's Copy, reusing existing PNG bytes where possible to avoid an
    /// encode. With <paramref name="hdr"/>, also the row's JPEG XR copy when it has one on disk, for
    /// <see cref="ClipboardWriter.HdrFormat"/>; a compacted snip has no half-float data left to make one from.</summary>
    public (BgraImage Image, byte[] Png, byte[]? Jxr)? LoadForCopy(HistoryItem item, bool hdr = false)
    {
        byte[]? jxr = hdr ? LoadJxr(item) : null;
        if (item.Result is { } r)
        {
            byte[]? held = r.CompactedPng;
            BgraImage img = r.Peek();
            return (img, held ?? Bitmaps.EncodePng(img), jxr);
        }
        if (!PathGuard.IsSafeAbsolute(item.Entry.Path) || !File.Exists(item.Entry.Path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(item.Entry.Path);
            BgraImage img = Bitmaps.Decode(bytes);
            return (img, PathGuard.HasExtension(item.Entry.Path, ".png") ? bytes : Bitmaps.EncodePng(img), jxr);
        }
        catch (Exception e) { _log.Warn("history copy: " + e.Message); return null; }
    }

    /// <summary>The row's HDR copy, if it is a JPEG XR that belongs to the row's file (history.json is untrusted) and
    /// can be read.</summary>
    private byte[]? LoadJxr(HistoryItem item)
    {
        string? path = item.Entry.HdrPath;
        if (HdrOutput.FormatOf(path ?? "") != "jxr" || !OwnsSidecar(item.Entry.Path, path) || !PathGuard.IsSafeAbsolute(path)) return null;
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (Exception e) { _log.Warn("history copy: the HDR copy was not read: " + e.Message); return null; }
    }

    /// <summary>
    /// Writes history.json on a pool thread and raises <see cref="Changed"/> at once. The write flushes to disk, which
    /// can take tens of milliseconds, too long to hold the UI thread on every snip. The entries are immutable records,
    /// so the snapshot taken here is exactly what the pool thread serializes. UI thread.
    /// </summary>
    private void Save()
    {
        List<HistoryEntry> snapshot = _list.Entries.ToList();
        QueueWrite(() => WriteFile(snapshot));
        Changed?.Invoke();
    }

    private void WriteFile(List<HistoryEntry> entries)
    {
        try { JsonFile.Save(_path, entries, HistoryJson.Default.ListHistoryEntry); } catch (Exception e) { _log.Warn("history save: " + e.Message); }
    }

    /// <summary>The history writes in flight, chained so they reach the disk in the order they were made. Each link
    /// logs its own failures, so the chain never faults.</summary>
    private Task _writes = Task.CompletedTask;
    private readonly object _writeGate = new();

    /// <summary>Runs <paramref name="write"/> on the pool after every write queued before it.</summary>
    private void QueueWrite(Action write)
    {
        lock (_writeGate) _writes = _writes.ContinueWith(_ => write(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Completes once every write queued so far has run, deletes included: the footer's folder scan waits on it,
    /// so a file just deleted from a row is not counted.</summary>
    public Task Written { get { lock (_writeGate) return _writes; } }

    /// <summary>
    /// Blocks until every queued write has reached the disk, or <paramref name="budget"/> has passed: for Quit and the
    /// end of the Windows session, after which the process may be gone. Cannot deadlock, as the writes run on the pool
    /// and never need the calling thread.
    /// </summary>
    public void FlushWrites(TimeSpan budget)
    {
        Task writes;
        lock (_writeGate) writes = _writes;
        if (!writes.Wait(budget)) _log.Warn($"history save: still writing after {budget.TotalSeconds:F0} s; the last change may be lost");
    }

    /// <summary>The extensions a snip's own files carry. Nothing else is ever deleted, whatever history.json says.</summary>
    private static readonly string[] SnipFiles = { ".png", ".jpg", ".jpeg", ".jxr" };
    private static readonly string[] Png = { ".png" };

    /// <summary>Notes a folder the app itself has just written a snip into (see <see cref="_written"/>).</summary>
    private void Wrote(string? path)
    {
        if (PathGuard.IsSafeAbsolute(path) && Path.GetDirectoryName(path) is { Length: > 0 } dir) _written.Add(dir);
    }

    /// <summary>
    /// The delete rule. history.json is editable, so a row's path is untrusted. A file is deleted only when:
    /// <list type="number">
    /// <item>it passes <see cref="PathGuard.IsSafeAbsolute"/>;</item>
    /// <item>its extension is allowed (<c>.png/.jpg/.jpeg/.jxr</c> for snips and sidecars, <c>.png</c> for
    /// thumbnails);</item>
    /// <item>it is under <see cref="AppPaths.Dir"/>, the current save folder, or a folder this process wrote a snip
    /// into;</item>
    /// <item>no link lies between the file and that root.</item>
    /// </list>
    /// A refused path is logged and left alone; the row is still removed. So a file saved outside the save folder in an
    /// earlier session is kept.
    /// </summary>
    private bool MayDelete(string? path, string[] extensions, string[] roots)
    {
        if (path == null) return false;
        if (!PathGuard.HasExtension(path, extensions)) { _log.Warn("history delete refused (not a snip file): " + PathGuard.Describe(path)); return false; }
        if (!PathGuard.IsUnder(path, roots)) { _log.Warn("history delete refused (outside this app's folders): " + PathGuard.Describe(path)); return false; }
        if (HasReparsePoint(path, roots)) { _log.Warn("history delete refused (reparse point on the way): " + PathGuard.Describe(path)); return false; }
        return true;
    }

    /// <summary>Walks from the file up to its root, looking for a symbolic link or junction, which
    /// <see cref="Path.GetFullPath(string)"/> does not resolve. Only links count, because OneDrive files are cloud-file
    /// reparse points. Unreadable counts as a link.</summary>
    private static bool HasReparsePoint(string path, string[] roots)
    {
        try
        {
            for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            {
                if (roots.Any(r => string.Equals(Path.TrimEndingDirectorySeparator(p), Path.TrimEndingDirectorySeparator(r), StringComparison.OrdinalIgnoreCase))) return false;
                if (!File.Exists(p) && !Directory.Exists(p)) continue;
                if (!File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) continue;
                FileSystemInfo info = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p);
                if (info.LinkTarget != null) return true;
            }
            return false;
        }
        catch { return true; }
    }

    /// <summary>Deletes one of the app's own files outright (a thumbnail) on the UI thread; see the overload.</summary>
    private void DeleteOwn(string? path, string[] extensions) => DeleteOwn(path, extensions, DeleteRoots(), recycle: false);

    /// <summary>The folders <see cref="MayDelete"/> allows deletes under. UI thread, since <see cref="_written"/> changes
    /// there.</summary>
    private string[] DeleteRoots() => new[] { AppPaths.Dir, _saveFolder() }.Concat(_written).ToArray();

    /// <summary>Deletes one of the app's own files if <see cref="MayDelete"/> allows it, logging any failure. Any
    /// thread.
    /// <para>With <paramref name="recycle"/> (the user's snip and sidecar, with <c>SnipSettings.DeleteToRecycleBin</c>
    /// on) the file goes to the Recycle Bin; if the shell refuses, the file is left rather than permanently
    /// deleted.</para></summary>
    /// <param name="roots"><see cref="DeleteRoots"/>, read on the UI thread.</param>
    private void DeleteOwn(string? path, string[] extensions, string[] roots, bool recycle)
    {
        if (!MayDelete(path, extensions, roots)) return;
        // A failed delete is logged, never swallowed.
        try
        {
            if (!File.Exists(path)) return;
            if (recycle)
            {
                if (!Shell.Recycle(path, _log)) _log.Warn($"history delete '{path}': the Recycle Bin would not take it, so the file was left alone");
                return;
            }
            File.Delete(path!);
        }
        catch (Exception e) { _log.Warn($"history delete '{path}': {e.Message}"); }
    }
}
