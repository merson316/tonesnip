using ToneSnip.Core.Imaging;
using ToneSnip.Windows.Interop;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;

namespace ToneSnip.Windows.Imaging;

/// <summary>
/// Decodes a JPEG XR back to half floats: the Settings preview's packed frame, and in `--selftest` the HDR sidecar,
/// checked bit-exact. It stays beside <see cref="Wic"/>, which is internal to this assembly.
/// </summary>
public static unsafe class JxrDecoder
{
    public static HalfImage DecodeHalf(byte[] jxr)
    {
        IWICImagingFactory* factory = Wic.CreateFactory();
        IStream* stream = null;
        IWICBitmapDecoder* decoder = null;
        IWICBitmapFrameDecode* frame = null;
        try
        {
            stream = Wic.MemoryStream(jxr);
            decoder = factory->CreateDecoderFromStream(stream, null, WICDecodeOptions.WICDecodeMetadataCacheOnDemand);
            decoder->GetFrame(0, &frame);
            uint w, h;
            frame->GetSize(&w, &h);
            Guid pf;
            frame->GetPixelFormat(&pf);
            if (pf != Wic.Pf64bppRgbaHalf) throw new InvalidOperationException($"decoded pixel format is {pf}, not 64bppRGBAHalf");
            var img = new HalfImage((int)w, (int)h);
            fixed (ushort* p = img.Data) frame->CopyPixels(null, w * 8, w * h * 8, (byte*)p);
            return img;
        }
        finally
        {
            ComPtr.Release(ref frame);
            ComPtr.Release(ref decoder);
            ComPtr.Release(ref stream);
            ComPtr.Release(ref factory);
        }
    }
}
