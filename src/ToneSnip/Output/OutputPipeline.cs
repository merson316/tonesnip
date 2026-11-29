using System.Diagnostics;
using ToneSnip.App.Capture;
using ToneSnip.Core.Config;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Core.Imaging;
using ToneSnip.Windows.Imaging;

namespace ToneSnip.App.Output;

/// <summary>
/// Clipboard, then autosave, then whoever listens (toast/viewer). Each stage is independent; failures are logged.
/// <para>Encoding and writing run on the thread pool so a large snip does not block the UI. <see cref="Completed"/>
/// and the compaction after it run on the calling (UI) thread.</para>
/// </summary>
public sealed class OutputPipeline(Func<SnipSettings> settings, ILog log)
{
    public event Action<CaptureResult>? Completed;
    /// <summary>When true the result keeps its image, half crops and document after output (an editor is about to open); the editor compacts on close.</summary>
    public Func<SnipSettings, bool> KeepAlive { get; set; } = _ => false;

    /// <summary>Whether the auto-save writes an HDR file beside the SDR one, which is built from the snip's half crops.</summary>
    public static bool WritesSidecar(SnipSettings s) => s.AutoSave && s.Hdr.File != "none";

    /// <summary>
    /// Whether a snip taken with these settings reads its HDR half crops after it is built: the editor that opens on it
    /// (re-exposure, zebra, an HDR save) or the auto-saved HDR file. Otherwise they would be dropped by Compact straight
    /// after the output, so <see cref="CaptureResult.Build"/> does not copy them. An editor opened later (from the toast
    /// or the history) reads the compacted PNG and never had them.
    /// </summary>
    public bool UsesCrops(SnipSettings s) => KeepAlive(s) || WritesSidecar(s) || CopiesHdr(s);

    /// <summary>Whether a copied HDR snip also puts its JPEG XR on the clipboard (<c>hdr.clipboard</c>).</summary>
    public static bool CopiesHdr(SnipSettings s) => s.CopyToClipboard && s.Hdr.Clipboard;
    public Func<uint> Accent { get; set; } = () => Annotate.ShapeRenderer.DefaultAccent;

    public async Task RunAsync(CaptureResult result)
    {
        SnipSettings s = settings();
        uint accent = Accent();
        (BgraImage img, byte[]? png) = await Task.Run(() => Write(result, s, accent));
        result.Output = img;   // the rendered image; Compact below keeps it as the PNG
        Completed?.Invoke(result);
        DebugHooks.MemoryMark("after toast/viewer");
        if (!KeepAlive(s))
        {
            // Encode on the pool, but compact on this thread, where Completed's listeners read the result.
            if (png == null)
                png = await Task.Run(() => { try { return Bitmaps.EncodePng(img); } catch (Exception e) { log.Error("png: " + e.Message); return null; } });
            result.Compact(png);
        }
    }

    /// <summary>Everything that encodes or touches the disk or the clipboard. Thread pool.</summary>
    private async Task<(BgraImage Image, byte[]? Png)> Write(CaptureResult result, SnipSettings s, uint accent)
    {
        BgraImage img = result.Rendered(accent);
        byte[]? png = null;
        if (s.CopyToClipboard || s.Format == "png") { try { png = Bitmaps.EncodePng(img); } catch (Exception e) { log.Error("png: " + e.Message); } }
        result.CopyAttempted = s.CopyToClipboard;
        result.SaveAttempted = s.AutoSave;
        if (s.CopyToClipboard && png != null)
        {
            // Encoded before the clipboard is opened, so another app is never kept waiting on the encode.
            byte[]? jxr = CopiesHdr(s) && result.Crops.Count > 0 ? HdrOutput.EncodeForClipboard(result, img, s, accent, log) : null;
            // In the clipboard's queue, so it lands after any copy started before it (a Recent row, an editor).
            try { await ClipboardWriter.SetQueued(img, png, log, jxr); result.Copied = true; log.Debug($"clipboard: {img.Width}x{img.Height}{(jxr != null ? $", HDR {jxr.Length / 1024} KB" : "")}"); } catch (Exception e) { log.Error("clipboard: " + e.Message); }
            DebugHooks.MemoryMark("after clipboard");
        }
        if (s.AutoSave)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                // Refused rather than resolved against the working directory.
                string folder = s.SafeSaveFolder(AppPaths.Pictures) ?? throw new IOException("the save folder is not an absolute path: " + Core.Config.PathGuard.Describe(s.ResolvedSaveFolder(AppPaths.Pictures)));
                result.SavedPath = ImageSaver.Save(img, folder, s.Format, s.JpegQuality, result.TakenLocal, png);
                log.Info("saved " + result.SavedPath);
                App.Current.Timing("saved", sw);
            }
            catch (Exception e) { log.Error("save: " + e.Message); }
            DebugHooks.MemoryMark("after save");
        }
        if (WritesSidecar(s) && result.SavedPath != null && result.Crops.Count > 0)
        {
            // The HDR sidecar must never take the SDR save, Completed or Compact down with it.
            try { HdrOutput.Write(result, img, result.SavedPath, s.Hdr.File, s, accent, log); }
            catch (Exception e) { log.Error("hdr: " + e.Message); }
            DebugHooks.MemoryMark("after hdr");
        }
        return (img, png);
    }
}
