using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;

namespace HqLive.App.Controls;

public sealed class StatusDot : ContentControl
{
    public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
        nameof(IsRunning), typeof(bool), typeof(StatusDot),
        new PropertyMetadata(false, (owner, _) => ((StatusDot)owner).UpdateMotion()));

    public bool IsRunning
    {
        get => (bool)GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    public StatusDot()
    {
        Template = (ControlTemplate)Application.Current.Resources["StatusDotTemplate"];
        IsTabStop = false;
        Width = Height = 7;
        CornerRadius = new CornerRadius(4);
        VerticalAlignment = VerticalAlignment.Center;
        Loaded += (_, _) =>
        {
            VisualPreferences.Changed += UpdateMotion;
            UpdateMotion();
        };
        Unloaded += (_, _) =>
        {
            VisualPreferences.Changed -= UpdateMotion;
            Stop();
        };
    }

    private void Stop()
    {
        var visual = ElementCompositionPreview.GetElementVisual(this);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
    }

    private void UpdateMotion()
    {
        if (!IsLoaded) return;
        Stop();
        if (!IsRunning || !VisualPreferences.Animate) return;
        var visual = ElementCompositionPreview.GetElementVisual(this);
        var compositor = visual.Compositor;
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        using var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(.42f, 0), new Vector2(.58f, 1));
        animation.Duration = TimeSpan.FromMilliseconds(2400);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        animation.InsertKeyFrame(0, 1);
        animation.InsertKeyFrame(.5f, .45f, ease);
        animation.InsertKeyFrame(1, 1, ease);
        visual.StartAnimation("Opacity", animation);
    }
}
