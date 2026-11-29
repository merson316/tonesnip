using ToneSnip.Core.Color;
using ToneSnip.Core.Geometry;
using ToneSnip.Core.Tonemap;

namespace ToneSnip.Core.Imaging;

/// <summary>Tonemap + sRGB encode of half-float frames into 8-bit BGRA pixels.</summary>
public static class PixelConvert
{
    /// <summary>Tonemaps into an existing BGRA buffer (no allocation). With neither a tonemapper nor a LUT, linear is
    /// clipped to [0,1] and encoded. Used by the grab and by live exposure.</summary>
    public static void ToBgra8Into(HalfImage img, ITonemapper? tm, AcesLut? lut, byte[] dst)
    {
        if (dst.Length != img.Width * img.Height * 4) throw new ArgumentException("buffer size", nameof(dst));
        FromHalf(img, new IntRect(0, 0, img.Width, img.Height), tm, lut, dst, img.Width, 0, 0);
    }

    /// <summary>Tonemaps the part of <paramref name="img"/> inside <paramref name="source"/> into
    /// <paramref name="dst"/> with its top-left at (<paramref name="dstX"/>, <paramref name="dstY"/>), leaving the rest of
    /// <paramref name="dst"/> as it was: a snip's HDR area goes straight into its composite, with no crop or
    /// intermediate image.</summary>
    public static void ToBgra8Into(HalfImage img, IntRect source, ITonemapper? tm, AcesLut? lut, BgraImage dst, int dstX, int dstY)
    {
        if (source.IsEmpty || source.Left < 0 || source.Top < 0 || source.Right > img.Width || source.Bottom > img.Height)
            throw new ArgumentOutOfRangeException(nameof(source), $"{source} is outside {img.Width}x{img.Height}");
        if (dstX < 0 || dstY < 0 || dstX + source.Width > dst.Width || dstY + source.Height > dst.Height)
            throw new ArgumentOutOfRangeException(nameof(dstX), $"{source.Width}x{source.Height} at ({dstX}, {dstY}) is outside {dst.Width}x{dst.Height}");
        FromHalf(img, source, tm, lut, dst.Data, dst.Width, dstX, dstY);
    }

    /// <summary>
    /// Half RGBA in, BGRA8 out. With a LUT it is three table reads per pixel; otherwise per-pixel float tonemapping
    /// without an intermediate image. The per-pixel loop is compiled once per curve (<see cref="Rows{TMap}"/> over a
    /// struct), so the curve is a direct call the JIT can inline rather than an interface call per pixel.
    /// </summary>
    private static void FromHalf(HalfImage img, IntRect source, ITonemapper? tm, AcesLut? lut, byte[] out8, int outWidth, int outX, int outY)
    {
        if (lut != null) { Rows(img, source, new Lut(lut.Table), out8, outWidth, outX, outY); return; }
        switch (tm)
        {
            case DesktopTonemapper d: Rows(img, source, new Desktop(d), out8, outWidth, outX, outY); break;
            case HableTonemapper h: Rows(img, source, new Hable(h), out8, outWidth, outX, outY); break;
            case AcesTonemapper a: Rows(img, source, new Aces(a), out8, outWidth, outX, outY); break;
            case null: Rows(img, source, new Clip(), out8, outWidth, outX, outY); break;
            default: Rows(img, source, new Any(tm), out8, outWidth, outX, outY); break;
        }
    }

    private static void Rows<TMap>(HalfImage img, IntRect source, TMap map, byte[] out8, int outWidth, int outX, int outY) where TMap : struct, IPixelMap
    {
        int w = source.Width;
        ushort[] src = img.Data;
        Parallel.For(0, source.Height, y =>
        {
            int s = ((source.Top + y) * img.Width + source.Left) * 4, o = ((outY + y) * outWidth + outX) * 4;
            for (int x = 0; x < w; x++, s += 4, o += 4)
            {
                map.Write(src, s, out8, o);
                out8[o + 3] = 255;
            }
        });
    }

    /// <summary>One pixel's B, G and R from the half RGBA at <c>src[s]</c> into <c>out8[o]</c>.</summary>
    private interface IPixelMap
    {
        void Write(ushort[] src, int s, byte[] out8, int o);
    }

    private readonly struct Lut(byte[] table) : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o) { out8[o] = table[src[s + 2]]; out8[o + 1] = table[src[s + 1]]; out8[o + 2] = table[src[s]]; }
    }

    // One struct per sealed tonemapper: a struct over the interface (or a generic over the class) would still dispatch
    // through the interface, since the runtime shares one body between reference type arguments.
    private readonly struct Desktop(DesktopTonemapper tm) : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o)
        {
            float r = Transfer.HalfToFloat(src[s]), g = Transfer.HalfToFloat(src[s + 1]), b = Transfer.HalfToFloat(src[s + 2]);
            tm.Map(ref r, ref g, ref b);
            Encode(r, g, b, out8, o);
        }
    }

    private readonly struct Hable(HableTonemapper tm) : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o)
        {
            float r = Transfer.HalfToFloat(src[s]), g = Transfer.HalfToFloat(src[s + 1]), b = Transfer.HalfToFloat(src[s + 2]);
            tm.Map(ref r, ref g, ref b);
            Encode(r, g, b, out8, o);
        }
    }

    private readonly struct Aces(AcesTonemapper tm) : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o)
        {
            float r = Transfer.HalfToFloat(src[s]), g = Transfer.HalfToFloat(src[s + 1]), b = Transfer.HalfToFloat(src[s + 2]);
            tm.Map(ref r, ref g, ref b);
            Encode(r, g, b, out8, o);
        }
    }

    /// <summary>Any other tonemapper (the tests'): through the interface, as before.</summary>
    private readonly struct Any(ITonemapper tm) : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o)
        {
            float r = Transfer.HalfToFloat(src[s]), g = Transfer.HalfToFloat(src[s + 1]), b = Transfer.HalfToFloat(src[s + 2]);
            tm.Map(ref r, ref g, ref b);
            Encode(r, g, b, out8, o);
        }
    }

    /// <summary>No tonemapper: linear clipped to [0,1] by the encode.</summary>
    private readonly struct Clip : IPixelMap
    {
        public void Write(ushort[] src, int s, byte[] out8, int o)
            => Encode(Transfer.HalfToFloat(src[s]), Transfer.HalfToFloat(src[s + 1]), Transfer.HalfToFloat(src[s + 2]), out8, o);
    }

    private static void Encode(float r, float g, float b, byte[] out8, int o)
    {
        out8[o] = SrgbTable.Encode(b); out8[o + 1] = SrgbTable.Encode(g); out8[o + 2] = SrgbTable.Encode(r);
    }
}
