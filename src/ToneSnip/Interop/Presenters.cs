using Microsoft.UI.Windowing;
using WinRT;

namespace ToneSnip.App.Interop;

/// <summary>
/// A window's <see cref="OverlappedPresenter"/>, reached without a type test.
/// <para>Under Native AOT, <c>AppWindow.Presenter</c> comes back wrapped as the base <see cref="AppWindowPresenter"/>,
/// so <c>Presenter is OverlappedPresenter</c> is false for every window and whatever it guards silently does not
/// happen. The first 1.0.12 build shipped like that: the snip toolbar was never made always-on-top and sat behind the
/// overlay. The presenter's <see cref="AppWindowPresenter.Kind"/> says what it is, and the same object is wrapped again
/// as the derived projection.</para>
/// </summary>
internal static class Presenters
{
    public static OverlappedPresenter? Overlapped(AppWindow window)
    {
        AppWindowPresenter presenter = window.Presenter;
        if (presenter.Kind != AppWindowPresenterKind.Overlapped) return null;
        return presenter as OverlappedPresenter ?? OverlappedPresenter.FromAbi(((IWinRTObject)presenter).NativeObject.ThisPtr);
    }
}
