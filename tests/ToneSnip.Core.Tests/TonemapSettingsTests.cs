using ToneSnip.Core.Capture;
using ToneSnip.Core.Config;
using ToneSnip.Core.Hdr;
using Xunit;

namespace ToneSnip.Core.Tests;

/// <summary>The settings' half of the tonemap: which SDR white wins, and the curve a monitor gets.</summary>
public class TonemapSettingsTests
{
    private static readonly OutputInfo Monitor = new(0, @"\\.\DISPLAY1", 0, 0, 1920, 1080, true, 240f, 1000f);

    [Fact]
    public void The_monitors_sdr_white_is_used_unless_overridden()
    {
        Assert.Equal(240f, new SnipSettings().SdrWhiteFor(Monitor));
        Assert.Equal(160f, new SnipSettings { SdrWhiteNits = 160f }.SdrWhiteFor(Monitor));
    }

    [Fact]
    public void The_curve_takes_the_overrides_and_the_configured_exposure()
    {
        var s = new SnipSettings { Tonemap = "hable", SdrWhiteNits = 160f, PeakNits = 600f, Exposure = 1.5f, Knee = 0.75f };
        TonemapCurve c = s.CurveFor(Monitor);
        Assert.Equal("hable", c.Name);
        Assert.Equal((160f, 600f, 1.5f, 0.75f), (c.Params.SdrWhiteNits, c.Params.PeakNits, c.Params.Exposure, c.Params.Knee));
        TonemapCurve monitor = new SnipSettings().CurveFor(Monitor);
        Assert.Equal((240f, 1000f), (monitor.Params.SdrWhiteNits, monitor.Params.PeakNits));
    }

    [Theory]
    [InlineData(2f, 2f)]
    [InlineData(-1f, 1.5f)]   // not positive: the configured exposure
    [InlineData(0f, 1.5f)]
    public void An_exposure_override_replaces_the_configured_one_only_when_positive(float exposure, float expected)
        => Assert.Equal(expected, new SnipSettings { Exposure = 1.5f }.CurveFor(Monitor, exposure).Params.Exposure);

    [Fact]
    public void Its_sdr_white_matches_the_curves()
    {
        var s = new SnipSettings { SdrWhiteNits = 203f };
        Assert.Equal(s.SdrWhiteFor(Monitor), s.CurveFor(Monitor).Params.SdrWhiteNits);
        Assert.Equal(new SnipSettings().SdrWhiteFor(Monitor), new SnipSettings().CurveFor(Monitor).Params.SdrWhiteNits);
    }
}
