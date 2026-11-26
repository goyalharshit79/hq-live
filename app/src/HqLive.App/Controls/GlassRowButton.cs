using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;

namespace HqLive.App.Controls;

internal sealed class GlassRowButton : Button
{
    private FrameworkElement? hoverLayer;
    private bool hovered;

    public GlassRowButton()
    {
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);
        PointerCanceled += (_, _) => SetHover(false);
        Loaded += (_, _) => VisualPreferences.Changed += ApplyHoverImmediately;
        Unloaded += (_, _) =>
        {
            VisualPreferences.Changed -= ApplyHoverImmediately;
            hovered = false;
            ApplyHoverImmediately();
        };
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        hoverLayer = GetTemplateChild("HoverLayer") as FrameworkElement;
        ApplyHoverImmediately();
    }

    private void ApplyHoverImmediately() => SetHover(hovered, immediate: true);

    private void SetHover(bool over, bool immediate = false)
    {
        hovered = over;
        if (hoverLayer is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(hoverLayer);
        float opacity = over ? 1 : 0;
        if (immediate || !VisualPreferences.Animate)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = opacity;
            return;
        }

        var compositor = visual.Compositor;
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .8f), new Vector2(.2f, 1));
        animation.Duration = TimeSpan.FromMilliseconds(120);
        animation.InsertKeyFrame(1, opacity, easing);
        visual.StartAnimation("Opacity", animation);
    }
}
