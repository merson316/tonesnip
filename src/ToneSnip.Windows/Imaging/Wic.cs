using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using ToneSnip.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace ToneSnip.Windows.Imaging;

/// <summary>
/// Just enough of the Windows Imaging Component for the app's encoders and decoders, through CsWin32's COM structs:
/// raw interface pointers, released by hand, so every object goes the moment the code is done with it (a file stream
/// closes its file) and no runtime COM marshalling is involved, which Native AOT does not have.
/// </summary>
internal static unsafe class Wic
{
    public static readonly Guid ContainerWmp = new("57a37caa-367a-4540-916b-f183c5093a4b");
    public static readonly Guid ContainerJpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    public static readonly Guid ContainerPng = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
    public static readonly Guid Pf64bppRgbaHalf = new("6fddc324-4e03-4bfe-b185-3d77768dc93a");
    public static readonly Guid Pf32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    public static readonly Guid Pf24bppBgr = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    public static readonly Guid Pf8bppGray = new("6fddc324-4e03-4bfe-b185-3d77768dc908");

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [ThreadStatic] private static bool _comReady;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    /// <summary>
    /// Ensures this thread is COM-initialized before any CoCreateInstance call. Multithreaded, because callers are mostly
    /// pool threads and an STA would stick to them; a thread already in an apartment (the UI thread) keeps it.
    /// Never calls CoUninitialize, which could tear COM down under other code on an arbitrary caller's thread.
    /// </summary>
    private static void EnsureCom()
    {
        if (_comReady) return;
        int hr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        if (hr != 0 /* S_OK */ && hr != 1 /* S_FALSE */ && hr != RpcEChangedMode) Check(new HRESULT(hr), "CoInitializeEx");
        _comReady = true;
    }

    /// <summary>A new imaging factory; the caller releases it.</summary>
    public static IWICImagingFactory* CreateFactory()
    {
        EnsureCom();
        Check(PInvoke.CoCreateInstance(PInvoke.CLSID_WICImagingFactory, null, CLSCTX.CLSCTX_INPROC_SERVER, out IWICImagingFactory* factory), "CoCreateInstance(WICImagingFactory)");
        return factory;
    }

    /// <summary>A memory stream holding a copy of <paramref name="initial"/>; the caller releases it.</summary>
    public static IStream* MemoryStream(ReadOnlySpan<byte> initial = default)
    {
        IStream* s = PInvoke.SHCreateMemStream(initial);
        return s != null ? s : throw new InvalidOperationException("SHCreateMemStream failed");
    }

    /// <summary>A new file at <paramref name="path"/> (replacing one there), as a write-only stream an encoder writes
    /// into directly. The caller releases it, which closes the file.</summary>
    public static IStream* FileStream(string path)
    {
        IStream* s;
        Check(PInvoke.SHCreateStreamOnFileEx(path, StgmWrite | StgmShareDenyWrite | StgmCreate, FileAttributeNormal, true, null, &s), "SHCreateStreamOnFileEx");
        return s != null ? s : throw new InvalidOperationException("SHCreateStreamOnFileEx returned no stream");
    }

    private const uint StgmWrite = 0x1, StgmShareDenyWrite = 0x20, StgmCreate = 0x1000, FileAttributeNormal = 0x80;

    /// <summary>The whole of <paramref name="s"/>, read straight into the result.</summary>
    public static byte[] ReadAll(IStream* s)
    {
        s->Seek(0, SeekOrigin.End, null);
        STATSTG stat;
        s->Stat(&stat, 1 /* STATFLAG_NONAME */);
        var buf = new byte[checked((int)stat.cbSize)];
        s->Seek(0, SeekOrigin.Begin, null);
        int total = 0;
        fixed (byte* p = buf)
            while (total < buf.Length)
            {
                uint n;
                Check(s->Read(p + total, (uint)(buf.Length - total), &n), "IStream.Read");
                if (n == 0) break;
                total += (int)n;
            }
        if (total != buf.Length) throw new InvalidOperationException($"short read from memory stream: {total} of {buf.Length}");
        return buf;
    }

    [SuppressMessage("Usage", "CA2201", Justification = "A failed WIC call is a COM error: the exception carries its HRESULT, which the log shows.")]
    public static void Check(HRESULT hr, string what) { if (hr.Failed) throw new COMException($"{what} failed", hr.Value); }

    /// <summary>Sets one named option on an encoder frame's property bag (VT_BOOL for bool, VT_R4 for float).</summary>
    public static void SetOption(IPropertyBag2* bag, string name, object value)
    {
        VARIANT v = default;
        var prop = new PROPBAG2();
        if (value is bool b) { prop.vt = VARENUM.VT_BOOL; v.Anonymous.Anonymous.vt = VARENUM.VT_BOOL; v.Anonymous.Anonymous.Anonymous.boolVal = (VARIANT_BOOL)(short)(b ? -1 : 0); }
        else { prop.vt = VARENUM.VT_R4; v.Anonymous.Anonymous.vt = VARENUM.VT_R4; v.Anonymous.Anonymous.Anonymous.fltVal = Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture); }
        fixed (char* pname = name)
        {
            prop.pstrName = pname;
            bag->Write(1, &prop, &v);
        }
    }
}

/// <summary>One named encoder option (a VT_BOOL or VT_R4 in the frame's property bag), as WIC documents them.</summary>
internal readonly record struct EncoderOption(string Name, object Value);

/// <summary>
/// Writes rows [<paramref name="top"/>, <paramref name="top"/> + <paramref name="count"/>) of an image being encoded
/// into <paramref name="rows"/>, each row the encode's stride wide: the image is handed to the encoder a band at a time,
/// in whatever pixel format the encode asks for, so no converted copy of the whole image is made.
/// </summary>
public delegate void RowsFill(int top, int count, Span<byte> rows);

/// <summary>Shared encode loop: container + pixel format + options → bytes, or straight into a file.</summary>
internal static unsafe class WicEncode
{
    /// <summary>The largest band a <see cref="RowsFill"/> is asked for: small enough to stay off the Large Object
    /// Heap, and still many rows of a wide image, which the encoders buffer as they need.</summary>
    private const int BandBytes = 64 * 1024;

    /// <summary><paramref name="pixels"/> is pinned as-is (byte[], ushort[], …) and handed to WIC by address, so a caller
    /// whose native layout already matches <paramref name="pixelFormat"/> (e.g. a <c>HalfImage</c>'s <c>ushort[]</c>) need
    /// not copy into a <c>byte[]</c> first.</summary>
    public static byte[] Run(Guid container, Guid pixelFormat, int width, int height, int stride, Array pixels, EncoderOption[]? options)
        => InMemory(new Job(container, pixelFormat, width, height, stride, pixels, null, options));

    /// <summary>As the array form, with the pixels filled a band at a time by <paramref name="fill"/>.</summary>
    public static byte[] Run(Guid container, Guid pixelFormat, int width, int height, int stride, RowsFill fill, EncoderOption[]? options)
        => InMemory(new Job(container, pixelFormat, width, height, stride, null, fill, options));

    /// <summary>
    /// As <see cref="Run(Guid, Guid, int, int, int, Array, EncoderOption[])"/>, but the encoder writes straight
    /// into a new file at <paramref name="path"/> (replacing one there): the encoded bytes are not held in memory, once in
    /// a COM memory stream and again in the managed copy read out of it. A failed encode deletes what it wrote.
    /// </summary>
    public static void ToFile(string path, Guid container, Guid pixelFormat, int width, int height, int stride, Array pixels, EncoderOption[]? options)
        => IntoFile(path, new Job(container, pixelFormat, width, height, stride, pixels, null, options));

    /// <summary>As the array form of <see cref="ToFile(string, Guid, Guid, int, int, int, Array, EncoderOption[])"/>,
    /// with the pixels filled a band at a time.</summary>
    public static void ToFile(string path, Guid container, Guid pixelFormat, int width, int height, int stride, RowsFill fill, EncoderOption[]? options)
        => IntoFile(path, new Job(container, pixelFormat, width, height, stride, null, fill, options));

    /// <summary>One encode: exactly one of <see cref="Pixels"/> and <see cref="Fill"/> is set.</summary>
    private sealed record Job(Guid Container, Guid PixelFormat, int Width, int Height, int Stride, Array? Pixels, RowsFill? Fill, EncoderOption[]? Options);

    private static byte[] InMemory(Job job)
    {
        IStream* stream = Wic.MemoryStream();
        try
        {
            Encode(stream, job);
            return Wic.ReadAll(stream);
        }
        finally { ComPtr.Release(ref stream); }
    }

    private static void IntoFile(string path, Job job)
    {
        IStream* stream = Wic.FileStream(path);
        bool written = false;
        try
        {
            Encode(stream, job);
            stream->Commit(0 /* STGC_DEFAULT */);
            written = true;
        }
        finally
        {
            // The encoder has let go of the stream by now (Encode releases it first), so this closes the file.
            ComPtr.Release(ref stream);
            if (!written) try { File.Delete(path); } catch { }
        }
    }

    /// <summary>One frame of the job into <paramref name="stream"/>. Every COM object made here is released before it
    /// returns, so the caller's release of the stream is the last one.</summary>
    private static void Encode(IStream* stream, Job job)
    {
        IWICImagingFactory* factory = Wic.CreateFactory();
        IWICBitmapEncoder* encoder = null;
        IWICBitmapFrameEncode* frame = null;
        IPropertyBag2* bag = null;
        try
        {
            Guid c = job.Container;
            encoder = factory->CreateEncoder(&c, null);
            encoder->Initialize(stream, WICBitmapEncoderCacheOption.WICBitmapEncoderNoCache);
            encoder->CreateNewFrame(&frame, &bag);
            if (bag != null) { foreach (EncoderOption o in job.Options ?? []) Wic.SetOption(bag, o.Name, o.Value); }
            else if (job.Options != null) throw new InvalidOperationException("encoder returned no property bag; options cannot be applied");
            frame->Initialize(bag);
            frame->SetSize((uint)job.Width, (uint)job.Height);
            Guid pf = job.PixelFormat;
            frame->SetPixelFormat(&pf);
            if (pf != job.PixelFormat) throw new InvalidOperationException($"WIC cannot encode this container in the requested pixel format ({job.PixelFormat})");
            if (job.Pixels != null) WriteWhole(frame, job.Height, job.Stride, job.Pixels);
            else WriteBands(frame, job.Height, job.Stride, job.Fill!);
            frame->Commit();
            encoder->Commit();
        }
        finally
        {
            ComPtr.Release(ref bag);
            ComPtr.Release(ref frame);
            ComPtr.Release(ref encoder);
            ComPtr.Release(ref factory);
        }
    }

    private static void WriteWhole(IWICBitmapFrameEncode* frame, int height, int stride, Array pixels)
    {
        GCHandle h = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { frame->WritePixels((uint)height, (uint)stride, checked((uint)((long)stride * height)), (byte*)h.AddrOfPinnedObject()); }
        finally { h.Free(); }
    }

    /// <summary>WritePixels a band at a time: WIC takes a frame's rows over several calls, in order.</summary>
    private static void WriteBands(IWICBitmapFrameEncode* frame, int height, int stride, RowsFill fill)
    {
        int rows = Math.Clamp(BandBytes / stride, 1, height);
        var band = new byte[rows * stride];
        fixed (byte* p = band)
            for (int top = 0; top < height; top += rows)
            {
                int n = Math.Min(rows, height - top);
                fill(top, n, band.AsSpan(0, n * stride));
                frame->WritePixels((uint)n, (uint)stride, (uint)(n * stride), p);
            }
    }
}
