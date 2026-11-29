namespace ToneSnip.App.Theme;

/// <summary>Colours the app keeps as 0xAARRGGBB (the accent, palette swatches, ink) as XAML colours.</summary>
internal static class Argb
{
    /// <summary>The colour with its own alpha.</summary>
    public static global::Windows.UI.Color ToColor(uint argb)
        => global::Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>The colour fully opaque, whatever its alpha byte.</summary>
    public static global::Windows.UI.Color ToOpaqueColor(uint argb)
        => global::Windows.UI.Color.FromArgb(255, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
