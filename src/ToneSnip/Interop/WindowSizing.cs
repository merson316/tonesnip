using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ToneSnip.App.Interop;

/// <summary>The opening size and the minimum size of the app's resizable windows (Settings and the editor), both in
/// effective pixels at the window's own scale.</summary>
public static class WindowSizing
{
    /// <summary>
    /// Resizes <paramref name="window"/> to <paramref name="size"/> and keeps it at least <paramref name="minimum"/>,
    /// through the presenter's PreferredMinimum*, so a drag stops at the minimum. PreferredMinimum* is in physical
    /// pixels and does not follow a DPI change (microsoft/microsoft-ui-xaml#10452), so it is reapplied whenever the
    /// window moves or resizes. Call before the window is first shown.
    /// </summary>
    public static void Apply(Window window, (double Width, double Height) size, (double Width, double Height) minimum)
    {
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        AppWindow appWindow = window.AppWindow;
        double scale = Native.Scale(hwnd);
        appWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
        if (appWindow.Presenter is not OverlappedPresenter presenter) return;
        void KeepMinimum()
        {
            double s = Native.Scale(hwnd);
            int minW = (int)(minimum.Width * s), minH = (int)(minimum.Height * s);
            if (presenter.PreferredMinimumWidth != minW) presenter.PreferredMinimumWidth = minW;
            if (presenter.PreferredMinimumHeight != minH) presenter.PreferredMinimumHeight = minH;
        }
        KeepMinimum();
        // On the AppWindow, which does not keep the Window alive (see WindowLifetime), so nothing needs detaching.
        appWindow.Changed += (_, e) =>
        {
            if ((!e.DidSizeChange && !e.DidPositionChange) || presenter.State == OverlappedPresenterState.Minimized) return;
            KeepMinimum();
        };
    }
}
