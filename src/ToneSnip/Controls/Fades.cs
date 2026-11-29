using ToneSnip.App.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace ToneSnip.App.Controls;

/// <summary>The app's opacity fades, each one storyboard on <c>Opacity</c>, and none when Windows "Show animations"
/// is off (<see cref="ThemeManager.AnimationsEnabled"/>).</summary>
internal static class Fades
{
    /// <summary>
    /// Starts a fade of <paramref name="element"/>'s Opacity and returns its storyboard, or returns null and leaves the
    /// element alone when animations are off; the caller then sets the end value itself.
    /// </summary>
    /// <param name="from">The start value, or null to start from the current Opacity.</param>
    /// <param name="easeOut">A cubic ease-out; linear otherwise.</param>
    /// <param name="done">Run on the storyboard's Completed, which <c>Stop()</c> also raises.</param>
    public static Storyboard? Opacity(UIElement element, double? from, double to, double ms, bool easeOut, Action? done = null)
    {
        if (!ThemeManager.AnimationsEnabled) return null;
        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            EasingFunction = easeOut ? new CubicEase { EasingMode = EasingMode.EaseOut } : null,
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var story = new Storyboard();
        story.Children.Add(fade);
        if (done != null) story.Completed += (_, _) => done();
        story.Begin();
        return story;
    }
}
