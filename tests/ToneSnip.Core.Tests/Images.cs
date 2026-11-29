using ToneSnip.Core.Imaging;

namespace ToneSnip.Core.Tests;

/// <summary>Test pictures shared by the Core tests.</summary>
internal static class Images
{
    /// <summary>A <paramref name="w"/> x <paramref name="h"/> image of one colour, its channels given in BGRA's memory
    /// order.</summary>
    public static BgraImage Solid(int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var img = BgraImage.Blank(w, h);
        for (int i = 0; i < img.Data.Length; i += 4) { img.Data[i] = b; img.Data[i + 1] = g; img.Data[i + 2] = r; img.Data[i + 3] = a; }
        return img;
    }
}
