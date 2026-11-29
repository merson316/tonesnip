using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ToneSnip.App.Controls;

/// <summary>
/// The delay pill of the overlay toolbar and the Recent flyout: the stopwatch and the delay a snip would use, in
/// secondary text while there is none and primary once one is set, and filled while its band is open. The brushes are
/// ThemeResources in the DelayPill style's visual states (Theme/Controls.xaml), so they follow the window's theme with
/// no code of their own.
/// </summary>
public sealed partial class DelayPill : Button
{
    private int _seconds;
    private bool _open;

    public DelayPill() => Show();

    /// <summary>The delay shown, in seconds; 0 is "No delay".</summary>
    public int Seconds
    {
        get => _seconds;
        set { if (_seconds == value) return; _seconds = value; Show(); }
    }

    /// <summary>Whether the pill's band is open.</summary>
    public bool IsOpen
    {
        get => _open;
        set { if (_open == value) return; _open = value; Show(); }
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        GoToStates();
    }

    private void Show()
    {
        Content = _seconds == 0 ? "No delay" : $"{_seconds} s";
        // Spelled out for screen readers rather than the visible "3 s".
        AutomationProperties.SetName(this, _seconds == 0 ? "Delay, no delay" : $"Delay, {_seconds} seconds");
        GoToStates();
    }

    private void GoToStates()
    {
        VisualStateManager.GoToState(this, _seconds == 0 ? "NoDelay" : "Delayed", false);
        VisualStateManager.GoToState(this, _open ? "BandOpen" : "BandClosed", false);
    }
}
