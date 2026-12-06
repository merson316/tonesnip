using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ToneSnip.App;

/// <summary>
/// The Windows App SDK files the Native AOT tonesnip.exe carries inside itself, and their extraction.
/// <para>A self-contained Windows App SDK app needs its DLLs and resources.pri as files on disk. Up to 1.0.11 the .NET
/// single-file host extracted them; a Native AOT exe has no such host, so the publish step (the
/// <c>PackSingleExe</c> target in ToneSnip.csproj) appends them to the exe and this unpacks them on start into
/// <c>%TEMP%\.net\&lt;exe name&gt;\&lt;id&gt;\</c>, the folder layout the .NET host used, so
/// <see cref="Core.Startup.ExtractionSweep"/> also clears what the older builds left.</para>
/// <para>Layout, appended after the PE image (and before an Authenticode certificate table, if the exe is ever signed):
/// an index (int32 count, then per file a BinaryWriter string relative path and an int64 length), the files' bytes
/// concatenated in index order as one Brotli stream, then a 32-byte footer: "TSPAYLD1", the index offset and the data
/// offset (int64 little-endian), and the first 8 bytes of the SHA-256 of the index and the uncompressed files, which
/// names the folder.</para>
/// </summary>
internal static class SingleExePayload
{
    private const int FooterSize = 32;
    private static ReadOnlySpan<byte> Magic => "TSPAYLD1"u8;

    /// <summary>
    /// The folder the payload is unpacked in, ending in a separator, with every file present at its recorded length; or
    /// null when this exe carries no payload (the MSIX, a folder publish, a debugger run from the build output). Only
    /// files that are missing or the wrong length are written, so after the first start this is a directory listing.
    /// </summary>
    public static string? Unpack()
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) return null;
        using var file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        long end = PayloadEnd(file);
        if (end < FooterSize) return null;
        Span<byte> footer = stackalloc byte[FooterSize];
        file.Position = end - FooterSize;
        file.ReadExactly(footer);
        if (!footer[..8].SequenceEqual(Magic)) return null;
        long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(footer[8..]);
        long dataOffset = BinaryPrimitives.ReadInt64LittleEndian(footer[16..]);
        string id = Convert.ToHexStringLower(footer[24..]);

        string dir = Path.Combine(Path.GetTempPath(), ".net", Path.GetFileNameWithoutExtension(exe), id) + Path.DirectorySeparatorChar;
        var entries = new List<(string Path, long Length)>();
        file.Position = indexOffset;
        using (var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true))
        {
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++) entries.Add((Target(dir, reader.ReadString()), reader.ReadInt64()));
        }

        if (entries.TrueForAll(e => Present(e.Path, e.Length))) return dir;

        file.Position = dataOffset;
        using var data = new BrotliSource(file);
        foreach ((string path, long length) in entries)
        {
            if (Present(path, length)) { Skip(data, length); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written beside the target and moved into place, so a start that is cut off, or a second one racing this,
            // never leaves a half-written DLL under the final name.
            string partial = $"{path}.{Environment.ProcessId}.part";
            using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                Copy(data, output, length);
            try { File.Move(partial, path, overwrite: true); }
            catch (IOException) when (Present(path, length))
            {
                // Another start of this build put it there first and has it loaded: theirs is the same file.
                File.Delete(partial);
            }
        }
        return dir;
    }

    /// <summary>Where the payload ends: the file's end, or the start of an Authenticode certificate table that signing
    /// appended after it.</summary>
    private static long PayloadEnd(FileStream file)
    {
        Span<byte> buf = stackalloc byte[8];
        file.Position = 0x3C;
        file.ReadExactly(buf[..4]);
        long pe = BinaryPrimitives.ReadInt32LittleEndian(buf);
        // The certificate table is data directory 4 of a PE32+ optional header: offset 24 + 112 + 4 * 8 from "PE\0\0".
        file.Position = pe + 24 + 112 + 4 * 8;
        file.ReadExactly(buf);
        uint certOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        uint certSize = BinaryPrimitives.ReadUInt32LittleEndian(buf[4..]);
        return certOffset != 0 && certSize != 0 && certOffset + certSize == file.Length ? certOffset : file.Length;
    }

    /// <summary>The absolute path for an index entry, refusing any that would land outside the folder.</summary>
    private static string Target(string dir, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(dir, relative));
        if (Path.IsPathRooted(relative) || !full.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"single-exe payload names a file outside its folder: {relative}");
        return full;
    }

    private static bool Present(string path, long length)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == length;
    }

    private static void Copy(BrotliSource from, Stream to, long length)
    {
        byte[] buffer = new byte[81920];
        while (length > 0)
        {
            int n = from.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, length)));
            if (n == 0) throw new EndOfStreamException("single-exe payload is truncated");
            to.Write(buffer, 0, n);
            length -= n;
        }
    }

    private static void Skip(BrotliSource from, long length) => Copy(from, Stream.Null, length);

    /// <summary>The payload's files, decompressed with BrotliDecoder rather than BrotliStream: BrotliStream can also
    /// compress, and that half would link the Brotli encoder (about 0.8 MB) into an exe that never compresses.</summary>
    private sealed class BrotliSource(Stream input) : IDisposable
    {
        private BrotliDecoder _decoder;
        private readonly byte[] _buffer = new byte[65536];
        private int _start, _end;

        public int Read(Span<byte> destination)
        {
            while (true)
            {
                OperationStatus status = _decoder.Decompress(_buffer.AsSpan(_start, _end - _start), destination, out int consumed, out int written);
                _start += consumed;
                if (status == OperationStatus.InvalidData) throw new InvalidDataException("single-exe payload is corrupt");
                if (written > 0 || status == OperationStatus.Done) return written;
                // NeedMoreData: the decoder has taken every byte it was given.
                _start = 0;
                _end = input.Read(_buffer);
                if (_end == 0) return 0;
            }
        }

        public void Dispose() => _decoder.Dispose();
    }
}
