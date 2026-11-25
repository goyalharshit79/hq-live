using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Numerics;
using Windows.UI;

namespace HqLive.App.Controls;

public enum GlassVariant { Thin, Regular, Thick }

public sealed class GlassPane : ContentControl
{
    public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
        nameof(Variant), typeof(GlassVariant), typeof(GlassPane),
        new PropertyMetadata(GlassVariant.Regular, (owner, _) => ((GlassPane)owner).Render()));

    public GlassVariant Variant
    {
        get => (GlassVariant)GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    internal bool Refracts { get; init; } = true;
    internal bool LiftOnHover { get; init; }
    private FrameworkElement? host;
    private readonly DispatcherQueueTimer resize;
    private readonly List<IDisposable> resources = [];
    private PointLight? light;
    private DropShadow? shadow;
    private bool attached;
    private bool hovered;
    private static bool displacementSupported = true;
    private static bool blurSupported = true;

    public GlassPane()
    {
        Template = (ControlTemplate)Application.Current.Resources["GlassPaneTemplate"];
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        CornerRadius = new CornerRadius(20);
        resize = DispatcherQueue.CreateTimer();
        resize.Interval = TimeSpan.FromMilliseconds(100);
        resize.IsRepeating = false;
        resize.Tick += (_, _) => Render();
        Loaded += (_, _) =>
        {
            if (attached) return;
            attached = true;
            VisualPreferences.Changed += UpdatePreferences;
            Render();
        };
        Unloaded += (_, _) =>
        {
            attached = false;
            VisualPreferences.Changed -= UpdatePreferences;
            resize.Stop();
            hovered = false;
            Release();
        };
        SizeChanged += (_, _) =>
        {
            resize.Stop();
            if (!attached) return;
            if (resources.Count == 0 || !Refracts || !VisualPreferences.Transparent || !VisualPreferences.Refract)
                Render();
            else resize.Start();
        };
        ActualThemeChanged += (_, _) => Render();
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);
        AddHandler(PointerMovedEvent, new PointerEventHandler(FollowPointer), true);
    }

    protected override void OnApplyTemplate()
    {
        Release();
        base.OnApplyTemplate();
        host = GetTemplateChild("GlassHost") as FrameworkElement;
        Render();
    }

    private void UpdatePreferences()
    {
        Render();
        SetHover(hovered, immediate: true);
    }

    private void Release()
    {
        if (host is not null) ElementCompositionPreview.SetElementChildVisual(host, null);
        light = null;
        shadow = null;
        for (int index = resources.Count - 1; index >= 0; index--) resources[index].Dispose();
        resources.Clear();
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        resources.Add(resource);
        return resource;
    }

    private void Render()
    {
        if (!attached || host is null || ActualWidth < 1 || ActualHeight < 1) return;
        Release();
        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        var size = new Vector2((float)ActualWidth, (float)ActualHeight);
        float radius = Math.Min((float)CornerRadius.TopLeft, Math.Min(size.X, size.Y) / 2);
        bool chip = size.Y <= 38;
        bool dark = ActualTheme == ElementTheme.Dark;
        var solid = dark ? Color.FromArgb(255, 30, 31, 34) : Color.FromArgb(255, 247, 247, 248);
        var layer = Own(compositor.CreateContainerVisual());
        layer.Size = size;

        try
        {
            var fill = Own(compositor.CreateSpriteVisual());
            fill.Size = size;
            fill.Clip = Own(compositor.CreateGeometricClip(Rounded()));
            fill.Brush = chip && VisualPreferences.Transparent
                ? Own(compositor.CreateColorBrush(dark ? Neutral(.84f, 0) : Neutral(.74f, 255)))
                : Material(compositor, size, radius, dark) ?? Own(compositor.CreateColorBrush(solid));

            // The shadow uses a rounded alpha mask and lives outside the clipped material.
            if (!chip)
            {
                var maskVisual = Own(compositor.CreateShapeVisual());
                maskVisual.Size = size;
                var maskShape = Own(compositor.CreateSpriteShape(Rounded()));
                maskShape.FillBrush = Own(compositor.CreateColorBrush(Microsoft.UI.Colors.White));
                maskVisual.Shapes.Add(maskShape);
                var maskSurface = Own(compositor.CreateVisualSurface());
                maskSurface.SourceVisual = maskVisual;
                maskSurface.SourceSize = size;
                var shadowVisual = Own(compositor.CreateSpriteVisual());
                shadowVisual.Size = size;
                shadow = Own(compositor.CreateDropShadow());
                shadow.Mask = Own(compositor.CreateSurfaceBrush(maskSurface));
                shadow.BlurRadius = 36;
                shadow.Offset = new Vector3(0, LiftOnHover && hovered && VisualPreferences.Animate ? 14 : 10, 0);
                shadow.Color = Microsoft.UI.Colors.Black;
                shadow.Opacity = dark ? .38f : .10f;
                shadowVisual.Shadow = shadow;
                layer.Children.InsertAtTop(shadowVisual);
            }
            layer.Children.InsertAtTop(fill);

            var optics = Own(compositor.CreateShapeVisual());
            optics.Size = size;
            optics.Clip = Own(compositor.CreateGeometricClip(Rounded()));
            var sheen = Own(compositor.CreateSpriteShape(Rounded()));
            sheen.FillBrush = Gradient(Vector2.Zero, new Vector2(0, .35f), dark ? .05f : .10f, 0);
            var rim = Own(compositor.CreateSpriteShape(Rounded(.5f)));
            rim.StrokeThickness = 1;
            rim.StrokeBrush = Gradient(Vector2.Zero, Vector2.One, dark ? .32f : .75f, dark ? .06f : .15f);
            var reflection = Own(compositor.CreateSpriteShape(Rounded(1.5f)));
            reflection.StrokeThickness = 1;
            reflection.StrokeBrush = Gradient(new Vector2(0, .82f), Vector2.UnitY, 0, dark ? .08f : .20f);
            optics.Shapes.Add(sheen);
            optics.Shapes.Add(rim);
            optics.Shapes.Add(reflection);
            layer.Children.InsertAtTop(optics);

            if (!chip && VisualPreferences.Transparent && VisualPreferences.Animate)
            {
                light = Own(compositor.CreatePointLight());
                light.CoordinateSpace = layer;
                light.Offset = new Vector3(0, 0, 120);
                light.Color = Microsoft.UI.Colors.White;
                light.Intensity = 0;
                light.ConstantAttenuation = 1;
                light.LinearAttenuation = .014f;
                light.Targets.Add(optics);
            }
            ElementCompositionPreview.SetElementChildVisual(host, layer);
            SetFallback(Microsoft.UI.Colors.Transparent);
        }
        catch (Exception error) when (IsGraphicsError(error))
        {
            Debug.WriteLine(error);
            Release();
            SetFallback(solid, rim: true);
        }

        CompositionRoundedRectangleGeometry Rounded(float inset = 0)
        {
            var geometry = Own(compositor.CreateRoundedRectangleGeometry());
            geometry.Offset = new Vector2(inset);
            geometry.Size = Vector2.Max(Vector2.Zero, size - new Vector2(inset * 2));
            geometry.CornerRadius = new Vector2(Math.Max(0, radius - inset));
            return geometry;
        }

        CompositionLinearGradientBrush Gradient(Vector2 start, Vector2 end, float first, float last)
        {
            var brush = Own(compositor.CreateLinearGradientBrush());
            brush.StartPoint = start;
            brush.EndPoint = end;
            brush.ColorStops.Add(Own(compositor.CreateColorGradientStop(0, Neutral(first, 255))));
            brush.ColorStops.Add(Own(compositor.CreateColorGradientStop(1, Neutral(last, 255))));
            return brush;
        }
    }

    private CompositionBrush? Material(Compositor compositor, Vector2 size, float radius, bool dark)
    {
        if (!VisualPreferences.Transparent || !blurSupported) return null;
        bool refract = Refracts && VisualPreferences.Refract && displacementSupported && size.X >= 120 &&
            size.Y >= 40 && size.X <= 1400 && size.Y <= 1800;
        if (refract)
        {
            try { return CreateBrush(withMap: true); }
            catch (Exception error) when (IsGraphicsError(error))
            {
                Debug.WriteLine(error);
                displacementSupported = false;
            }
        }
        try { return CreateBrush(withMap: false); }
        catch (Exception error) when (IsGraphicsError(error))
        {
            Debug.WriteLine(error);
            blurSupported = false;
            return null;
        }

        CompositionEffectBrush CreateBrush(bool withMap)
        {
            using var blur = new GaussianBlurEffect
            {
                Source = new CompositionEffectSourceParameter("Backdrop"),
                BlurAmount = Variant switch { GlassVariant.Thin => 14, GlassVariant.Thick => 36, _ => 24 },
                BorderMode = EffectBorderMode.Hard
            };
            using var saturation = new SaturationEffect { Source = blur, Saturation = 1.15f };
            using var displacement = withMap ? new DisplacementMapEffect
            {
                Source = saturation, Displacement = new CompositionEffectSourceParameter("Lens"),
                XChannelSelect = EffectChannelSelect.Red, YChannelSelect = EffectChannelSelect.Green, Amount = 14
            } : null;
            using var tint = new ColorSourceEffect
            {
                // Raise the base tint to protect text against bright/dark desktop content.
                Color = dark
                    ? Neutral(Variant == GlassVariant.Thick ? .87f : .84f, 0)
                    : Neutral(Variant == GlassVariant.Thick ? .78f : .74f, 255)
            };
            using var composite = new CompositeEffect { Mode = Microsoft.Graphics.Canvas.CanvasComposite.SourceOver };
            composite.Sources.Add(displacement is null ? saturation : displacement);
            composite.Sources.Add(tint);
            using var factory = compositor.CreateEffectFactory(composite);
            var brush = Own(factory.CreateBrush());
            brush.SetSourceParameter("Backdrop", Own(compositor.CreateBackdropBrush()));
            if (withMap)
            {
                var device = CanvasDevice.GetSharedDevice();
                var graphics = Own(CanvasComposition.CreateCompositionGraphicsDevice(compositor, device));
                var surface = Own(DisplacementMaps.Create(graphics, device, size, radius));
                var map = Own(compositor.CreateSurfaceBrush(surface));
                map.Stretch = CompositionStretch.None;
                map.HorizontalAlignmentRatio = map.VerticalAlignmentRatio = 0;
                brush.SetSourceParameter("Lens", map);
            }
            return brush;
        }
    }

    private void FollowPointer(object sender, PointerRoutedEventArgs args)
    {
        if (light is null) return;
        var point = args.GetCurrentPoint(this).Position;
        light.Offset = new Vector3((float)point.X, (float)point.Y, 120);
        light.Intensity = .16f;
    }

    private void SetHover(bool over, bool immediate = false)
    {
        hovered = over;
        if (!over && light is not null) light.Intensity = 0;
        if (!LiftOnHover) return;
        var visual = ElementCompositionPreview.GetElementVisual(this);
        var next = over && VisualPreferences.Animate;
        visual.CenterPoint = new Vector3((float)ActualWidth / 2, (float)ActualHeight / 2, 0);
        var scale = next ? new Vector3(1.01f, 1.01f, 1) : Vector3.One;
        if (VisualPreferences.Animate && !immediate)
        {
            AnimateTo(visual, "Scale", scale);
            if (shadow is not null) AnimateTo(shadow, "Offset", new Vector3(0, next ? 14 : 10, 0));
        }
        else
        {
            visual.StopAnimation("Scale");
            visual.Scale = scale;
            if (shadow is not null) shadow.Offset = new Vector3(0, next ? 14 : 10, 0);
        }

        static void AnimateTo(CompositionObject target, string property, Vector3 value)
        {
            var compositor = target.Compositor;
            using var animation = compositor.CreateVector3KeyFrameAnimation();
            using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .8f), new Vector2(.2f, 1));
            animation.Duration = TimeSpan.FromMilliseconds(200);
            animation.InsertKeyFrame(1, value, easing);
            target.StartAnimation(property, animation);
        }
    }

    private static Color Neutral(float opacity, byte gray) =>
        Color.FromArgb((byte)Math.Round(opacity * 255), gray, gray, gray);

    private static bool IsGraphicsError(Exception error) => error is ArgumentException or NotSupportedException or
        InvalidOperationException or System.Runtime.InteropServices.COMException;

    private void SetFallback(Color color, bool rim = false)
    {
        if (host is not Border border) return;
        border.Background = new SolidColorBrush(color);
        border.BorderBrush = new SolidColorBrush(Neutral(rim ? .25f : 0, 255));
        border.BorderThickness = new Thickness(rim ? 1 : 0);
    }
}
