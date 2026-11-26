using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;
using Windows.UI.ViewManagement;

namespace HqLive.App.Controls;

internal static class VisualPreferences
{
    private static readonly UISettings system = new();
    private static readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    private static bool reduceTransparency;
    public static bool Transparent => system.AdvancedEffectsEnabled && !reduceTransparency;
    public static bool Animate => system.AnimationsEnabled;
    public static bool Refract { get; private set; } = true;
    public static event Action? Changed;
    public static event Action? Deactivated;
    public static void NotifyDeactivated() => Deactivated?.Invoke();

    static VisualPreferences()
    {
        system.AdvancedEffectsEnabledChanged += (_, _) => Notify();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            system.AnimationsEnabledChanged += (_, _) => Notify();
    }

    private static void Notify() => dispatcher.TryEnqueue(() => Changed?.Invoke());

    public static void Apply(bool reduce, bool refract)
    {
        if (reduce == reduceTransparency && refract == Refract) return;
        reduceTransparency = reduce;
        Refract = refract;
        Changed?.Invoke();
    }

    public static void StopFade(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
    }

    public static void Fade(UIElement element, int milliseconds)
    {
        if (!Animate) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .8f), new Vector2(.2f, 1));
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        animation.InsertKeyFrame(0, 0);
        animation.InsertKeyFrame(1, 1, easing);
        visual.StartAnimation("Opacity", animation);
    }
}
