namespace ToneSnip.Core.Output;

/// <summary>The kinds of file a snip is written as, told by the file's extension.</summary>
public static class SnipFileFormat
{
    /// <summary>The extensions a snip's own (SDR) file is saved with. Its HDR copy may be a PNG or JPEG too, so the
    /// extension alone does not tell the two apart.</summary>
    public static readonly string[] Saved = { ".png", ".jpg", ".jpeg" };

    /// <summary><see cref="Saved"/> and the JPEG XR HDR copy: every extension a snip or its sidecar can carry.</summary>
    public static readonly string[] All = { ".png", ".jpg", ".jpeg", ".jxr" };

    /// <summary>Whether a file at <paramref name="path"/> is written as JPEG (.jpg or .jpeg, any case); anything else
    /// a snip is saved as is PNG.</summary>
    public static bool IsJpeg(string? path)
    {
        string ext = Path.GetExtension(path ?? "");
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }
}
