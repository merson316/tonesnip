using ToneSnip.Core.Annotate;
using ToneSnip.Core.Color;
using Xunit;

namespace ToneSnip.Core.Tests;

/// <summary>The one relative luminance the text box ink and the accent text both read, against the two copies it
/// replaced, which must not move a black-or-white choice.</summary>
public class RelativeLuminanceTests
{
    private static double Reference(uint argb)
    {
        static double Lin(uint c) { double v = c / 255.0; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin((argb >> 16) & 0xFF) + 0.7152 * Lin((argb >> 8) & 0xFF) + 0.0722 * Lin(argb & 0xFF);
    }

    private static IEnumerable<uint> Colours()
    {
        foreach (uint c in Style.Palette) yield return c;
        foreach (uint c in Style.LegacyPalette) yield return c;
        // Windows' accent shades as Settings offers them, and every grey: the crossover lies among them.
        foreach (uint c in new uint[] { 0xFF0078D4, 0xFF005A9E, 0xFF004275, 0xFF003E92, 0xFF429CE3, 0xFF76B9ED, 0xFF99EBFF, 0xFFFFB900, 0xFFE81123, 0xFF107C10, 0xFF881798 })
            yield return c;
        for (uint v = 0; v < 256; v++) yield return 0xFF000000u | v << 16 | v << 8 | v;
        var rng = new Random(3);
        for (int i = 0; i < 20000; i++) yield return 0xFF000000u | (uint)rng.Next(1 << 24);
    }

    [Fact]
    public void It_is_bit_identical_to_the_copies_it_replaced()
    {
        foreach (uint c in Colours())
        {
            Assert.Equal(Reference(c), Transfer.RelativeLuminance(c));
            Assert.Equal(Reference(c), Transfer.RelativeLuminance(c & 0x00FFFFFF));   // alpha is ignored
        }
    }

    [Fact]
    public void The_text_box_ink_is_chosen_as_before()
    {
        foreach (uint c in Colours())
        {
            double l = Reference(c), onWhite = 1.05 / (l + 0.05), onBlack = (l + 0.05) / 0.05;
            Assert.Equal(onWhite >= 4.5 || onWhite >= onBlack ? 0xFFFFFFFFu : 0xFF000000u, Style.InkOn(c));
        }
    }

    [Fact]
    public void Known_values()
    {
        Assert.Equal(0.0, Transfer.RelativeLuminance(0xFF000000));
        Assert.Equal(1.0, Transfer.RelativeLuminance(0xFFFFFFFF), 1e-12);
        Assert.Equal(0.2126, Transfer.RelativeLuminance(0xFFFF0000), 1e-12);
    }
}
