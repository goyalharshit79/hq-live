using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI;

namespace HqLive.App;

internal class CanvasVisual(Compositor compositor) : IDisposable
{
    protected Compositor C { get; } = compositor;
    private readonly List<IDisposable> resources = [];

    protected T Own<T>(T resource) where T : IDisposable
    {
        resources.Add(resource);
        return resource;
    }

    protected ShapeVisual ShapeLayer(ContainerVisual parent)
    {
        var layer = Own(C.CreateShapeVisual());
        layer.Size = new Vector2(200);
        parent.Children.InsertAtTop(layer);
        return layer;
    }

    protected CompositionSpriteShape Ellipse(ShapeVisual layer, Vector2 radius, Vector2 center)
    {
        var geometry = Own(C.CreateEllipseGeometry());
        geometry.Radius = radius;
        geometry.Center = center;
        return AddShape(layer, geometry);
    }

    protected CompositionSpriteShape AddShape(ShapeVisual layer, CompositionGeometry geometry)
    {
        var shape = Own(C.CreateSpriteShape(geometry));
        layer.Shapes.Add(shape);
        return shape;
    }

    protected CompositionLinearGradientBrush Gradient(Vector2 start, Vector2 end, Color near, Color far)
    {
        var brush = Own(C.CreateLinearGradientBrush());
        brush.MappingMode = CompositionMappingMode.Absolute;
        brush.StartPoint = start;
        brush.EndPoint = end;
        brush.ColorStops.Add(Own(C.CreateColorGradientStop(0, near)));
        brush.ColorStops.Add(Own(C.CreateColorGradientStop(1, far)));
        return brush;
    }

    protected static Color White(byte alpha) => Color.FromArgb(alpha, 255, 255, 255);

    protected void Scalar(CompositionObject target, string property, double seconds, bool repeat, params float[] values)
    {
        using var animation = C.CreateScalarKeyFrameAnimation();
        using var easing = C.CreateCubicBezierEasingFunction(new(.37f, 0), new(.63f, 1));
        animation.Duration = TimeSpan.FromSeconds(seconds);
        if (repeat) animation.IterationBehavior = AnimationIterationBehavior.Forever;
        for (int i = 0; i < values.Length; i++) animation.InsertKeyFrame((float)i / (values.Length - 1), values[i], easing);
        target.StartAnimation(property, animation);
    }

    protected void Scale(Visual target, float value, double seconds, float from)
    {
        target.StopAnimation("Scale");
        target.Scale = new(value, value, 1);
        if (!VisualPreferences.Animate) return;
        using var animation = C.CreateVector3KeyFrameAnimation();
        using var ease = C.CreateCubicBezierEasingFunction(new(.2f, .8f), new(.2f, 1));
        animation.Duration = TimeSpan.FromSeconds(seconds);
        animation.InsertKeyFrame(0, new(from, from, 1));
        animation.InsertKeyFrame(1, new(value, value, 1), ease);
        target.StartAnimation("Scale", animation);
    }

    public virtual void Dispose()
    {
        for (int i = resources.Count - 1; i >= 0; i--) resources[i].Dispose();
        resources.Clear();
    }
}

internal sealed class CanvasBackdrop : CanvasVisual
{
    public CompositionBrush? Brush { get; }

    public CanvasBackdrop(Compositor compositor) : base(compositor)
    {
        try
        {
            using var blur = new GaussianBlurEffect
            {
                Source = new CompositionEffectSourceParameter("Backdrop"),
                BlurAmount = 14,
                BorderMode = EffectBorderMode.Hard
            };
            using var saturation = new SaturationEffect { Source = blur, Saturation = 1.15f };
            using var factory = C.CreateEffectFactory(saturation);
            var brush = Own(factory.CreateBrush());
            brush.SetSourceParameter("Backdrop", Own(C.CreateBackdropBrush()));
            Brush = brush;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }
}

internal sealed class CanvasNodeVisual : CanvasVisual
{
    private const float Center = 100;
    private const float Radius = 50;
    private static readonly Vector2 Middle = new(Center);
    private readonly ContainerVisual parent;
    private readonly ContainerVisual size;
    private readonly ContainerVisual lift;
    private readonly ShapeVisual halo;
    private readonly CompositionSpriteShape haloRing;
    private readonly CompositionSpriteShape rimShape;
    private readonly CompositionColorBrush haloBrush;
    private readonly CompositionColorBrush fill;
    private readonly CompositionColorBrush tint;
    private readonly CompositionColorGradientStop rimNear;
    private readonly CompositionColorGradientStop rimFar;
    private readonly SpriteVisual? glass;
    private readonly string tool;
    private readonly float rimPixels;
    private float diameter;
    private float hoverScale = 1;
    private (string?, bool, bool)? motionState;

    public ContainerVisual Root { get; }

    public CanvasNodeVisual(ContainerVisual parent, string? tool, CompositionBrush? backdrop, bool subagent = false)
        : base(parent.Compositor)
    {
        this.parent = parent;
        this.tool = tool ?? "";
        bool ring = this.tool == "orchestrator";
        rimPixels = ring ? 2 : subagent ? 1 : 1.5f;
        Root = Own(C.CreateContainerVisual());
        parent.Children.InsertAtTop(Root);
        size = Own(C.CreateContainerVisual());
        size.CenterPoint = new(Center, Center, 0);
        size.Offset = new(-Center, -Center, 0);
        Root.Children.InsertAtTop(size);
        lift = Own(C.CreateContainerVisual());
        lift.CenterPoint = size.CenterPoint;
        size.Children.InsertAtTop(lift);

        var (geometry, top, height) = CreateForm();
        halo = ShapeLayer(lift);
        halo.CenterPoint = size.CenterPoint;
        halo.Opacity = 0;
        haloRing = AddShape(halo, geometry);
        haloBrush = Own(C.CreateColorBrush());
        haloRing.StrokeBrush = haloBrush;

        if (backdrop is not null && !ring)
        {
            try
            {
                var material = Own(C.CreateSpriteVisual());
                material.Size = new Vector2(200);
                material.Clip = Own(C.CreateGeometricClip(geometry));
                material.Brush = backdrop;
                lift.Children.InsertAtTop(material);
                glass = material;
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
        var surface = ShapeLayer(lift);
        fill = Own(C.CreateColorBrush());
        tint = Own(C.CreateColorBrush());
        if (!ring)
        {
            AddShape(surface, geometry).FillBrush = fill;
            AddShape(surface, geometry).FillBrush = tint;
            // Soft specular: white fading out over the top 45 % of the form, nothing else.
            AddShape(surface, geometry).FillBrush =
                Gradient(new(Center, top), new(Center, top + height * .45f), White(89), White(0));
        }
        var rim = Own(C.CreateLinearGradientBrush());
        rim.MappingMode = CompositionMappingMode.Absolute;
        rim.StartPoint = new(60, 50);
        rim.EndPoint = new(140, 150);
        rimNear = Own(C.CreateColorGradientStop(0, Colors.Transparent));
        rimFar = Own(C.CreateColorGradientStop(1, Colors.Transparent));
        rim.ColorStops.Add(rimNear);
        rim.ColorStops.Add(rimFar);
        rimShape = AddShape(surface, geometry);
        rimShape.StrokeBrush = rim;
    }

    private (CompositionGeometry Geometry, float Top, float Height) CreateForm()
    {
        switch (tool)
        {
            case "codex":
                var square = Own(C.CreateRoundedRectangleGeometry());
                square.Offset = new(50, 50);
                square.Size = new(100, 100);
                square.CornerRadius = new(28);
                return (square, 50, 100);
            case "opencode":
                var corners = Enumerable.Range(0, 4).Select(i =>
                {
                    float angle = MathF.Tau * i / 4 - MathF.PI / 2;
                    return Middle + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * Radius;
                }).ToArray();
                using (var builder = new CanvasPathBuilder(CanvasDevice.GetSharedDevice()))
                {
                    builder.BeginFigure(Vector2.Lerp(corners[0], corners[^1], .18f));
                    for (int i = 0; i < 4; i++)
                    {
                        Vector2 corner = corners[i], next = corners[(i + 1) % 4];
                        builder.AddQuadraticBezier(corner, Vector2.Lerp(corner, next, .18f));
                        builder.AddLine(Vector2.Lerp(next, corner, .18f));
                    }
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    using var path = CanvasGeometry.CreatePath(builder);
                    return (Own(C.CreatePathGeometry(new CompositionPath(path))), 50, 100);
                }
            case "job":
                var capsule = Own(C.CreateRoundedRectangleGeometry());
                capsule.Offset = new(50, 75);
                capsule.Size = new(100, 50);
                capsule.CornerRadius = new(25);
                return (capsule, 75, 50);
            default:
                var orb = Own(C.CreateEllipseGeometry());
                orb.Center = Middle;
                orb.Radius = new(Radius);
                return (orb, 50, 100);
        }
    }

    public void Position(Vector2 point) => Root.Offset = new(point, 0);

    public void SetDiameter(float value)
    {
        if (value == diameter) return;
        bool entering = diameter == 0;
        float previous = diameter / 100;
        diameter = value;
        // Rims keep a constant pixel width however large the node grows.
        rimShape.StrokeThickness = rimPixels * 100 / value;
        haloRing.StrokeThickness = 3 * 100 / value;
        Scale(size, value / 100, .3, entering ? .01f : previous);
    }

    public void Hover(bool hovered)
    {
        float scale = hovered && VisualPreferences.Animate ? 1.03f : 1;
        if (hoverScale == scale && VisualPreferences.Animate) return;
        Scale(lift, scale, .12, hoverScale);
        hoverScale = scale;
    }

    public void Fade() => Scalar(Root, "Opacity", .25, false, Root.Opacity, 0);

    public void Update(string? status, CanvasTier tier, Color statusColor, bool dark)
    {
        bool motion = VisualPreferences.Animate;
        bool transparent = VisualPreferences.Transparent;
        if (glass is not null) glass.IsVisible = transparent;
        var rgb = CanvasIdentity.Tint(tool, dark);
        var hue = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
        byte neutral = dark ? (byte)32 : (byte)247;
        byte alpha = transparent ? (byte)(tier switch
        {
            CanvasTier.Dense => 222, CanvasTier.Medium => 171, _ => 122
        }) : (byte)255;
        fill.Color = Color.FromArgb(alpha, neutral, (byte)(neutral + 1), (byte)(neutral + 3));
        tint.Color = Color.FromArgb(dark ? (byte)72 : (byte)56, rgb.R, rgb.G, rgb.B);
        haloBrush.Color = hue;
        var rim = status is "waiting" or "failed" ? statusColor : hue;
        rimNear.Color = Color.FromArgb(220, rim.R, rim.G, rim.B);
        rimFar.Color = Color.FromArgb(95, rim.R, rim.G, rim.B);
        var next = (status, motion, transparent);
        if (motionState == next) return;
        motionState = next;
        Root.StopAnimation("Opacity");
        Root.Opacity = status is "running" or "waiting" ? 1 : status == "empty" ? .64f : .4f;
        halo.StopAnimation("Opacity");
        halo.StopAnimation("Scale");
        halo.Opacity = 0;
        halo.Scale = Vector3.One;
        if (!motion)
        {
            size.StopAnimation("Scale");
            size.Scale = new(diameter / 100, diameter / 100, 1);
            Hover(false);
            return;
        }
        if (status == "empty") Scalar(Root, "Opacity", 4, true, .64f, .37f, .64f);
        if (status != "running") return;

        // The only continuous motion: one slow breathing halo in the tool tint.
        Scalar(halo, "Opacity", 3.2, true, .25f, .05f, .25f);
        using var breathe = C.CreateVector3KeyFrameAnimation();
        using var ease = C.CreateCubicBezierEasingFunction(new(.37f, 0), new(.63f, 1));
        breathe.Duration = TimeSpan.FromSeconds(3.2);
        breathe.IterationBehavior = AnimationIterationBehavior.Forever;
        breathe.InsertKeyFrame(0, Vector3.One, ease);
        breathe.InsertKeyFrame(.5f, new(1.06f, 1.06f, 1), ease);
        breathe.InsertKeyFrame(1, Vector3.One, ease);
        halo.StartAnimation("Scale", breathe);
    }

    public override void Dispose()
    {
        parent.Children.Remove(Root);
        base.Dispose();
    }
}
