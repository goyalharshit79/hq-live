using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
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
    private readonly DispatcherQueueTimer lensRetry;
    private readonly List<IDisposable> resources = [];
    private PointLight? light;
    private DropShadow? shadow;
    private bool attached;
    private bool hovered;
    private bool hasLensSurface;
    private bool lensDrawFailed;
    private int lensRetryAttempts;
    private const int MaxLensRetries = 3;
    private enum EdgeEffect { ExposureAndSaturation, BlurOnly, Unavailable }
    private static EdgeEffect edgeEffect;
    private static bool edgeEffectLogged;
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
        lensRetry = DispatcherQueue.CreateTimer();
        lensRetry.IsRepeating = false;
        lensRetry.Tick += (_, _) =>
        {
            lensRetry.Stop();
            Render();
        };
        Loaded += (_, _) =>
        {
            if (attached) return;
            attached = true;
            VisualPreferences.Changed += UpdatePreferences;
            VisualPreferences.Deactivated += Deactivate;
            GraphicsDevices.SurfacesInvalidated += RefreshSurface;
            Render();
        };
        Unloaded += (_, _) =>
        {
            attached = false;
            VisualPreferences.Changed -= UpdatePreferences;
            VisualPreferences.Deactivated -= Deactivate;
            GraphicsDevices.SurfacesInvalidated -= RefreshSurface;
            resize.Stop();
            lensRetry.Stop();
            hovered = false;
            lensDrawFailed = false;
            lensRetryAttempts = 0;
            Release();
        };
        SizeChanged += (_, _) =>
        {
            resize.Stop();
            if (!attached) return;
            if (resources.Count == 0) Render();
            else ScheduleRedraw(100);
        };
        ActualThemeChanged += (_, _) => Render();
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);
        PointerCaptureLost += (_, _) => SetHover(false);
        AddHandler(PointerMovedEvent, new PointerEventHandler(FollowPointer), true);
    }

    protected override void OnApplyTemplate()
    {
        Release();
        base.OnApplyTemplate();
        host = GetTemplateChild("GlassHost") as FrameworkElement;
        Render();
    }

    private void Deactivate()
    {
        hovered = false;
        ResetLight();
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
        lightOn = false;
        shadow = null;
        hasLensSurface = false;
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
            var material = Own(compositor.CreateContainerVisual());
            material.Size = size;
            material.Clip = Own(compositor.CreateGeometricClip(Rounded()));
            bool transparent = VisualPreferences.Transparent;
            var blur = transparent && !chip && !Skip("blur") ? Backdrop(compositor) : null;
            if (blur is not null) AddMaterialLayer(blur);
            if (blur is not null && Refracts && VisualPreferences.Refract &&
                size.X >= 120 && size.Y >= 40 && !(Variant == GlassVariant.Thin && size.Y < 48) && size.X <= 1400 && size.Y <= 1800 &&
                LensEdge(compositor, size, radius, Variant == GlassVariant.Thin && size.Y < 48 ? 6 : 14) is { } edge)
                AddMaterialLayer(edge);
            float tint = (dark, Variant) switch
            {
                (true, GlassVariant.Thin) => .045f,
                (true, GlassVariant.Thick) => .09f,
                (true, _) => .06f,
                (false, GlassVariant.Thin) => .30f,
                (false, GlassVariant.Thick) => .55f,
                _ => .42f
            };
            AddMaterialLayer(Own(compositor.CreateColorBrush(transparent && (chip || blur is not null)
                ? Neutral(tint, 255) : solid)));

            // The shadow uses a rounded alpha mask and lives outside the clipped material.
            if (!chip && (Variant != GlassVariant.Thin || ForceThinShadow))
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
                bool slim = size.Y < 64;
                shadow.BlurRadius = slim ? 18 : 36;
                shadow.Offset = new Vector3(0, LiftOnHover && hovered && VisualPreferences.Animate ? 14 : ShadowY(slim), 0);
                shadow.Color = Microsoft.UI.Colors.Black;
                shadow.Opacity = slim ? (dark ? .30f : .08f) : (dark ? .38f : .10f);
                shadowVisual.Shadow = shadow;
                // The shadow should fall around the glass, without darkening its translucent center.
                var outsideShadow = Own(compositor.CreateContainerVisual());
                outsideShadow.Size = size;
                try
                {
                    var device = GraphicsDevices.Device;
                    using var outer = CanvasGeometry.CreateRectangle(device, -80, -80, size.X + 160, size.Y + 160);
                    using var inner = CanvasGeometry.CreateRoundedRectangle(device, -1.5f, -1.5f, size.X + 3, size.Y + 3, radius + 1.5f, radius + 1.5f);
                    var outside = Own(outer.CombineWith(inner, Matrix3x2.Identity, CanvasGeometryCombine.Exclude));
                    var geometry = Own(compositor.CreatePathGeometry(new CompositionPath(outside)));
                    outsideShadow.Clip = Own(compositor.CreateGeometricClip(geometry));
                    outsideShadow.Children.InsertAtTop(shadowVisual);
                    layer.Children.InsertAtTop(outsideShadow);
                }
                catch (Exception error) when (IsGraphicsError(error))
                {
                    Debug.WriteLine($"Glass shadow clip unavailable: {error.Message}");
                }
            }
            layer.Children.InsertAtTop(material);

            void AddMaterialLayer(CompositionBrush brush)
            {
                var sprite = Own(compositor.CreateSpriteVisual());
                sprite.Size = size;
                sprite.Brush = brush;
                material.Children.InsertAtTop(sprite);
            }

            var optics = Own(compositor.CreateShapeVisual());
            optics.Size = size;
            optics.Clip = Own(compositor.CreateGeometricClip(Rounded()));
            var sheen = Own(compositor.CreateSpriteShape(Rounded()));
            sheen.FillBrush = Gradient(Vector2.Zero, new Vector2(0, .35f), dark ? .06f : .10f, 0);
            var rim = Own(compositor.CreateSpriteShape(Rounded(.5f)));
            rim.StrokeThickness = 1;
            rim.StrokeBrush = Gradient(Vector2.Zero, Vector2.One, dark ? .30f : .85f, dark ? .05f : .20f);
            var reflection = Own(compositor.CreateSpriteShape(Rounded(1.5f)));
            reflection.StrokeThickness = 1;
            reflection.StrokeBrush = Gradient(new Vector2(0, .82f), Vector2.UnitY, 0, dark ? .08f : .20f);
            if (!Skip("sheen")) optics.Shapes.Add(sheen);
            if (!Skip("rim")) optics.Shapes.Add(rim);
            if (!Skip("refl")) optics.Shapes.Add(reflection);
            layer.Children.InsertAtTop(optics);

            if (!chip && VisualPreferences.Transparent && VisualPreferences.Animate && !Skip("light"))
            {
                light = Own(compositor.CreatePointLight());
                light.CoordinateSpace = layer;
                light.Offset = new Vector3(-10000, -10000, 120);
                light.Color = Microsoft.UI.Colors.White;
                light.Intensity = 0;
                light.ConstantAttenuation = 1;
                light.LinearAttenuation = .014f;
                light.Targets.Add(optics);
                // Lit visuals go black without ambient light, which drew a dark outline around the rim.
                var ambient = Own(compositor.CreateAmbientLight());
                ambient.Color = Microsoft.UI.Colors.White;
                ambient.Intensity = 1;
                ambient.Targets.Add(optics);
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

    private static readonly bool ForceThinShadow = Environment.GetEnvironmentVariable("HQ_THIN_SHADOW") == "1";

    private static readonly string Off = Environment.GetEnvironmentVariable("HQ_GLASS_OFF") ?? "";
    private static bool Skip(string name) => Off.Split(',').Contains(name);

    private float ShadowY(bool slim) => slim ? 4 : 10;

    private CompositionEffectBrush? Backdrop(Compositor compositor)
    {
        if (!blurSupported) return null;
        try
        {
            float amount = Variant switch { GlassVariant.Thin => 14, GlassVariant.Thick => 36, _ => 24 };
            return BindBackdrop(compositor, Factory(compositor, "blur", amount, () => Blur(amount)));
        }
        catch (Exception error) when (IsGraphicsError(error))
        {
            Debug.WriteLine($"Glass backdrop blur unavailable: {error.Message}");
            blurSupported = false;
            return null;
        }
    }

    private CompositionMaskBrush? LensEdge(Compositor compositor, Vector2 size, float radius, float band)
    {
        if (edgeEffect == EdgeEffect.Unavailable || lensRetry.IsRunning || lensRetryAttempts > MaxLensRetries)
            return null;
        int first = resources.Count;
        try
        {
            var surface = LensEdgeMasks.Create(compositor, size, radius, band, RetryLensDraw);
            if (surface is null) return null;
            Own(surface);
            hasLensSurface = true;
            lensDrawFailed = false;
            lensRetryAttempts = 0;
            var mask = Own(compositor.CreateSurfaceBrush(surface));
            mask.Stretch = CompositionStretch.Fill;

            var edge = Own(compositor.CreateMaskBrush());
            edge.Mask = mask;
            if (edgeEffect == EdgeEffect.ExposureAndSaturation)
            {
                try
                {
                    edge.Source = BindBackdrop(compositor, Factory(compositor, "edge-exposure", 10, () => new ExposureEffect { Source = Blur(10), Exposure = .20f }));
                }
                catch (Exception error) when (IsGraphicsError(error))
                {
                    Debug.WriteLine($"Glass edge adjustments unavailable: {error.Message}");
                    edgeEffect = EdgeEffect.BlurOnly;
                    edgeEffectLogged = false;
                }
            }
            if (edgeEffect == EdgeEffect.BlurOnly)
            {
                edge.Source = BindBackdrop(compositor, Factory(compositor, "edge-blur", 10, () => Blur(10)));
            }
            if (!edgeEffectLogged)
            {
                Debug.WriteLine($"Glass edge band active: {edgeEffect}");
                edgeEffectLogged = true;
            }
            return edge;
        }
        catch (Exception error) when (IsGraphicsError(error))
        {
            Debug.WriteLine($"Glass edge band unavailable: {error.Message}");
            edgeEffect = EdgeEffect.Unavailable;
            for (int index = resources.Count - 1; index >= first; index--) resources[index].Dispose();
            resources.RemoveRange(first, resources.Count - first);
            return null;
        }
    }

    private void RefreshSurface()
    {
        if (!hasLensSurface && !lensDrawFailed) return;
        lensRetry.Stop();
        lensRetryAttempts = 0;
        ScheduleRedraw(100);
    }

    private void RetryLensDraw(Exception error, bool deviceLost)
    {
        lensDrawFailed = true;
        int delaySeconds = 1;
        if (!deviceLost)
        {
            if (++lensRetryAttempts > MaxLensRetries)
            {
                CrashLog.Write("GlassPane lens mask draw gave up after three retries", error);
                return;
            }
            delaySeconds = 1 << (lensRetryAttempts - 1);
        }
        lensRetry.Interval = TimeSpan.FromSeconds(delaySeconds);
        lensRetry.Start();
    }

    private void ScheduleRedraw(int milliseconds)
    {
        if (!attached) return;
        resize.Stop();
        resize.Interval = TimeSpan.FromMilliseconds(milliseconds);
        resize.Start();
    }

    // Factories are shared across panes and renders, so they are never owned or disposed by a pane.
    private static readonly Dictionary<(Compositor, string, float), CompositionEffectFactory> factories = [];

    internal static void ClearFactories() => factories.Clear();

    private static CompositionEffectFactory Factory(Compositor compositor, string kind, float amount,
        Func<Windows.Graphics.Effects.IGraphicsEffect> effect)
    {
        var key = (compositor, kind, amount);
        if (!factories.TryGetValue(key, out var factory))
        {
            var source = effect();
            factory = compositor.CreateEffectFactory(source);
            (source as IDisposable)?.Dispose();
            factories.Add(key, factory);
        }
        return factory;
    }

    private static GaussianBlurEffect Blur(float amount) => new()
    {
        Source = new CompositionEffectSourceParameter("Backdrop"),
        BlurAmount = amount,
        BorderMode = EffectBorderMode.Hard
    };

    private CompositionEffectBrush BindBackdrop(Compositor compositor, CompositionEffectFactory factory)
    {
        var brush = Own(factory.CreateBrush());
        brush.SetSourceParameter("Backdrop", Own(compositor.CreateBackdropBrush()));
        return brush;
    }

    private void FollowPointer(object sender, PointerRoutedEventArgs args)
    {
        if (light is null || !hovered) return;
        var point = args.GetCurrentPoint(this).Position;
        light.Offset = new Vector3((float)point.X, (float)point.Y, 120);
        if (!lightOn) FadeLight(.16f);
    }

    private bool lightOn;

    private void FadeLight(float target)
    {
        if (light is null) return;
        lightOn = target > 0;
        light.StopAnimation("Intensity");
        if (!VisualPreferences.Animate) { light.Intensity = target; return; }
        using var animation = light.Compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(target > 0 ? 160 : 120);
        animation.InsertKeyFrame(1, target);
        light.StartAnimation("Intensity", animation);
    }

    internal void ResetLight()
    {
        if (light is null) return;
        light.StopAnimation("Intensity");
        light.Intensity = 0;
        lightOn = false;
    }

    private void SetHover(bool over, bool immediate = false)
    {
        hovered = over;
        if (!over) FadeLight(0);
        if (!LiftOnHover) return;
        var visual = ElementCompositionPreview.GetElementVisual(this);
        var next = over && VisualPreferences.Animate;
        visual.CenterPoint = new Vector3((float)ActualWidth / 2, (float)ActualHeight / 2, 0);
        var scale = next ? new Vector3(1.01f, 1.01f, 1) : Vector3.One;
        if (VisualPreferences.Animate && !immediate)
        {
            AnimateTo(visual, "Scale", scale);
            if (shadow is not null) AnimateTo(shadow, "Offset", new Vector3(0, next ? 14 : ShadowY(ActualHeight < 64), 0));
        }
        else
        {
            visual.StopAnimation("Scale");
            visual.Scale = scale;
            if (shadow is not null) shadow.Offset = new Vector3(0, next ? 14 : ShadowY(ActualHeight < 64), 0);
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
