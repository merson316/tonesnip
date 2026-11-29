using ToneSnip.Core.Config;
using ToneSnip.Core.Imaging;
using ToneSnip.Core.Output;
using ToneSnip.Windows.Imaging;

namespace ToneSnip.App.Output;

public static class ImageSaver
{
    /// <summary><paramref name="png"/> is reused when already encoded for the clipboard, so a PNG snip is encoded once.</summary>
    public static string Save(BgraImage image, string folder, string format, int jpegQuality, DateTime local, byte[]? png = null)
    {
        Directory.CreateDirectory(folder);
        string ext = format == "jpeg" ? "jpg" : "png";
        string path = FileNaming.Resolve(folder, FileNaming.Build(local, ext), File.Exists);
        // A new file, so there is nothing to keep intact and no temporary is needed (one would also lengthen a path
        // already near the limit). A JPEG is encoded straight into it, so its bytes are not held in memory.
        if (ext == "jpg") Bitmaps.SaveJpeg(image, jpegQuality, path);
        else File.WriteAllBytes(path, png ?? Bitmaps.EncodePng(image));
        return path;
    }

    /// <summary>
    /// Writes a snip to <paramref name="path"/> in the format its extension names (<see cref="SnipFileFormat.IsJpeg"/>,
    /// PNG otherwise), through a temporary file moved into place, so a failed write leaves a file already there as it
    /// was. A JPEG is encoded straight into that file, so its bytes are not held in memory; a PNG reuses
    /// <paramref name="png"/> when it is already encoded. Thread pool: it encodes and touches the disk.
    /// </summary>
    public static void WriteByExtension(string path, BgraImage image, byte[]? png, int jpegQuality)
        => WriteByExtension(path, () => image, png, jpegQuality);

    /// <summary>The same, with the image made only when it is needed (a pin decodes its PNG only for a JPEG).</summary>
    public static void WriteByExtension(string path, Func<BgraImage> image, byte[]? png, int jpegQuality)
    {
        if (SnipFileFormat.IsJpeg(path)) { Bitmaps.ReplaceJpeg(image(), jpegQuality, path); return; }
        byte[] bytes = png ?? Bitmaps.EncodePng(image());
        AtomicFile.Write(path, stream => stream.Write(bytes));
    }
}
