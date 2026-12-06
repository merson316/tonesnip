namespace ToneSnip.Core.Startup;

/// <summary>
/// Which of the earlier builds' extraction folders a starting tonesnip.exe may delete.
/// <para>The Windows App SDK needs its files on disk, so the single exe unpacks them into
/// %TEMP%\.net\&lt;exe name&gt;\&lt;hash&gt;\, one folder per build, and nothing else deletes one (the .NET single-file
/// host, which builds up to 1.0.11 used, made the same folders). Every upgrade would leave the previous build's 60 MB
/// or more behind.</para>
/// <para>Only the folders beside this process's own are candidates, and only once they have gone untouched for
/// <see cref="MinimumAge"/>: a folder that new is either being extracted by another build starting at this moment or
/// belongs to one that has only just run.</para>
/// </summary>
public static class ExtractionSweep
{
    /// <summary>How long a sibling folder must have gone unwritten before it counts as stale.</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);

    /// <summary>
    /// The folder that holds every build's extraction folder for this exe name, or null when
    /// <paramref name="baseDirectory"/> is not an extraction folder (a folder publish, the MSIX, a debugger), in which
    /// case nothing is swept.
    /// </summary>
    /// <param name="baseDirectory">The folder the app's Windows App SDK files are in, which for the single exe is its
    /// hash folder.</param>
    /// <param name="exeName">The running exe's file name without ".exe"; the middle folder is named after it.</param>
    public static string? BundleRoot(string baseDirectory, string exeName)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) || string.IsNullOrWhiteSpace(exeName)) return null;
        string hashDir = Path.TrimEndingDirectorySeparator(baseDirectory);
        string? nameDir = Path.GetDirectoryName(hashDir);
        string? dotnetDir = nameDir == null ? null : Path.GetDirectoryName(nameDir);
        if (nameDir == null || dotnetDir == null) return null;
        bool shaped = Path.GetFileName(nameDir).Equals(exeName, StringComparison.OrdinalIgnoreCase)
                   && Path.GetFileName(dotnetDir).Equals(".net", StringComparison.OrdinalIgnoreCase);
        return shaped ? nameDir : null;
    }

    /// <summary>The sibling folders to delete: every one but <paramref name="current"/> that has gone unwritten for at
    /// least <see cref="MinimumAge"/>.</summary>
    public static IReadOnlyList<string> Stale(string current, IEnumerable<(string Path, DateTime LastWriteUtc)> siblings, DateTime nowUtc)
    {
        string mine = Path.TrimEndingDirectorySeparator(current);
        return siblings
            .Where(s => !Path.TrimEndingDirectorySeparator(s.Path).Equals(mine, StringComparison.OrdinalIgnoreCase))
            .Where(s => nowUtc - s.LastWriteUtc >= MinimumAge)
            .Select(s => s.Path)
            .ToList();
    }
}
