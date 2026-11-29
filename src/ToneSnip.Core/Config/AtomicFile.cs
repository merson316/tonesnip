namespace ToneSnip.Core.Config;

/// <summary>Writes a file through a temporary file beside it, moved into place once complete, so a write that fails
/// part way leaves the file already there as it was: not truncated, not deleted.</summary>
public static class AtomicFile
{
    /// <summary>
    /// Has <paramref name="writeTemp"/> write a randomly named temporary file next to <paramref name="path"/> (it is
    /// handed the temporary's path), then moves it over <paramref name="path"/>, atomically on one volume. The
    /// temporary is deleted if anything fails, and the failure rethrown. Writes of one path are serialised.
    /// </summary>
    public static void Replace(string path, Action<string> writeTemp)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        lock (LockFor(path))
        {
            // Short, so a path near the length limit still has room for its temporary.
            string tmp = $"{path}.{Random.Shared.Next(0x1000000):x6}.tmp";
            try
            {
                writeTemp(tmp);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }

    /// <summary><see cref="Replace"/> through a stream. With <paramref name="flushToDisk"/> the bytes reach the disk
    /// before the move, so a power loss straight after it cannot leave an empty file.</summary>
    public static void Write(string path, Action<Stream> write, bool flushToDisk = false) => Replace(path, tmp =>
    {
        using var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        write(stream);
        stream.Flush(flushToDisk);
    });

    /// <summary>A fixed set of locks shared out by path, rather than one per path ever written: every snip saved over
    /// would otherwise add an entry for the life of the process. Two paths sharing a lock only wait for each other.</summary>
    private static readonly object[] Locks = Enumerable.Range(0, 16).Select(_ => new object()).ToArray();

    private static object LockFor(string path)
        => Locks[(StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(path)) & int.MaxValue) % Locks.Length];
}
