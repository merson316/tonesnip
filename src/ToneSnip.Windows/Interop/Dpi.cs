using ToneSnip.Core.Geometry;

namespace ToneSnip.Windows.Interop;

/// <summary>Effective DPI (96 at 100 % scaling) of a window or of the monitor holding a point or rectangle, read the
/// same way everywhere, and 96 when it cannot be read.</summary>
public static class Dpi
{
    private const uint MonitorDefaultToNearest = 2;
    private const int Default = 96;

    /// <summary>The DPI of the monitor a window is on.</summary>
    public static int OfWindow(IntPtr hwnd)
    {
        uint dpi = User32.GetDpiForWindow(hwnd);
        return dpi > 0 ? (int)dpi : Default;
    }

    /// <summary>The DPI of the monitor holding a physical-pixel point, or the nearest one.</summary>
    public static int AtPoint(int x, int y)
    {
        try { return OfMonitor(User32.MonitorFromPoint(((long)(uint)y << 32) | (uint)x, MonitorDefaultToNearest)); }
        catch (DllNotFoundException) { return Default; }
        catch (EntryPointNotFoundException) { return Default; }
    }

    /// <summary>The DPI of the monitor holding most of a physical-pixel rectangle, or the nearest one.</summary>
    public static int Of(IntRect area)
    {
        var r = new User32.Rect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
        try { return OfMonitor(User32.MonitorFromRect(ref r, MonitorDefaultToNearest)); }
        catch (DllNotFoundException) { return Default; }
        catch (EntryPointNotFoundException) { return Default; }
    }

    private static int OfMonitor(IntPtr monitor)
        => Shcore.GetDpiForMonitor(monitor, 0 /*MDT_EFFECTIVE_DPI*/, out uint dpiX, out _) == 0 && dpiX > 0 ? (int)dpiX : Default;
}
