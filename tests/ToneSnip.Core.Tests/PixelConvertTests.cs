using ToneSnip.Core.Color;
using ToneSnip.Core.Geometry;
using ToneSnip.Core.Imaging;
using ToneSnip.Core.Tonemap;
using Xunit;

namespace ToneSnip.Core.Tests;

/// <summary>The CPU tonemap's per-curve loops against the single interface-call loop they replaced.</summary>
public class PixelConvertTests
{
    private sealed class Halve : ITonemapper
    {
        public void Map(ref float r, ref float g, ref float b) { r *= 0.5f; g *= 0.5f; b *= 0.5f; }
    }

    /// <summary>The loop as it was: one interface call and three half conversions a pixel, the LUT checked per pixel.</summary>
    private static void Reference(HalfImage img, IntRect source, ITonemapper? tm, AcesLut? lut, BgraImage dst, int dstX, int dstY)
    {
        ushort[] src = img.Data;
        byte[] out8 = dst.Data;
        byte[]? t = lut?.Table;
        for (int y = 0; y < source.Height; y++)
        {
            int s = ((source.Top + y) * img.Width + source.Left) * 4, o = ((dstY + y) * dst.Width + dstX) * 4;
            for (int x = 0; x < source.Width; x++, s += 4, o += 4)
            {
                if (t != null) { out8[o] = t[src[s + 2]]; out8[o + 1] = t[src[s + 1]]; out8[o + 2] = t[src[s]]; }
                else
                {
                    float r = Transfer.HalfToFloat(src[s]), g = Transfer.HalfToFloat(src[s + 1]), b = Transfer.HalfToFloat(src[s + 2]);
                    tm?.Map(ref r, ref g, ref b);
                    out8[o] = SrgbTable.Encode(b); out8[o + 1] = SrgbTable.Encode(g); out8[o + 2] = SrgbTable.Encode(r);
                }
                out8[o + 3] = 255;
            }
        }
    }

    public static TheoryData<string> Curves => new() { "desktop", "desktop-knee", "hable", "aces", "aces-lut", "none", "other" };

    [Theory]
    [MemberData(nameof(Curves))]
    public void Every_curve_is_bit_identical_to_the_interface_loop(string curve)
    {
        var rng = new Random(1234);
        var img = new HalfImage(97, 61);
        // Every bit pattern is fair game: NaN, infinities, negatives and subnormals as well as ordinary values.
        for (int i = 0; i < img.Data.Length; i++) img.Data[i] = (ushort)rng.Next(65536);
        for (int i = 0; i < img.Data.Length / 2; i += 4)   // and half the image in the range a desktop really holds
        {
            img.Data[i] = Transfer.FloatToHalf((float)rng.NextDouble() * 20f);
            img.Data[i + 1] = Transfer.FloatToHalf((float)rng.NextDouble() * 20f);
            img.Data[i + 2] = Transfer.FloatToHalf((float)rng.NextDouble() * 20f);
        }
        var p = new TonemapParams { SdrWhiteNits = 203f, PeakNits = 1000f, Exposure = 1.3f, Knee = curve == "desktop-knee" ? 0.6f : 1f };
        (ITonemapper? tm, AcesLut? lut) = curve switch
        {
            "desktop" or "desktop-knee" => (new DesktopTonemapper(p), null),
            "hable" => (new HableTonemapper(p), null),
            "aces" => (new AcesTonemapper(p), null),
            "aces-lut" => ((ITonemapper?)null, new AcesLut(p)),
            "none" => (null, null),
            _ => (new Halve(), (AcesLut?)null),
        };
        var source = new IntRect(5, 3, 80, 50);
        BgraImage want = BgraImage.Blank(90, 60), got = BgraImage.Blank(90, 60);
        for (int i = 0; i < want.Data.Length; i++) want.Data[i] = got.Data[i] = (byte)(i * 31);   // outside the area is left alone
        Reference(img, source, tm, lut, want, 7, 4);
        PixelConvert.ToBgra8Into(img, source, tm, lut, got, 7, 4);
        Assert.Equal(want.Data, got.Data);
    }
}
