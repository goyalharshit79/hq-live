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

    protected void Rotate(Visual visual, double seconds)
    {
        using var animation = C.CreateScalarKeyFrameAnimation();
        using var linear = C.CreateLinearEasingFunction();
        animation.Duration = TimeSpan.FromSeconds(seconds);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        animation.InsertKeyFrame(0, 0, linear);
        animation.InsertKeyFrame(1, 360, linear);
        visual.StartAnimation("RotationAngleInDegrees", animation);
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
    private readonly ShapeVisual ripple;
    private readonly ShapeVisual thinking;
    private readonly CompositionColorBrush tint;
    private readonly CompositionColorBrush rim;
    private readonly List<CompositionEllipseGeometry> wobble = [];
    private readonly CompositionSpriteShape? sweep;
    private readonly ShapeVisual? drifting;
    private readonly SpriteVisual? glass;
    private readonly string tool;
    private float diameter;
    private float hoverScale = 1;
    private (string?, bool, bool)? motionState;

    public ContainerVisual Root { get; }

    public CanvasNodeVisual(ContainerVisual parent, string? tool, CompositionBrush? backdrop) : base(parent.Compositor)
    {
        this.parent = parent;
        this.tool = tool ?? "";
        Root = Own(C.CreateContainerVisual());
        parent.Children.InsertAtTop(Root);
        size = Own(C.CreateContainerVisual());
        size.CenterPoint = new(Center, Center, 0);
        size.Offset = new(-Center, -Center, 0);
        Root.Children.InsertAtTop(size);
        lift = Own(C.CreateContainerVisual());
        lift.CenterPoint = size.CenterPoint;
        size.Children.InsertAtTop(lift);

        ripple = ShapeLayer(lift);
        ripple.CenterPoint = size.CenterPoint;
        rim = Own(C.CreateColorBrush());
        var wave = Ellipse(ripple, new(Radius + 3), Middle);
        wave.StrokeBrush = rim;
        wave.StrokeThickness = 1.4f;
        ripple.Opacity = 0;

        var geometry = CreateForm();
        if (backdrop is not null && this.tool != "orchestrator")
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
        var form = AddShape(surface, geometry);
        tint = Own(C.CreateColorBrush());
        form.StrokeBrush = rim;
        form.StrokeThickness = this.tool == "orchestrator" ? 2 : 1.5f;
        if (this.tool != "orchestrator") form.FillBrush = tint;

        var sheen = AddShape(surface, form.Geometry);
        sheen.StrokeBrush = Gradient(new(62, 57), new(134, 143), White(205), White(18));
        sheen.StrokeThickness = 1;
        sheen.Scale = new(.94f);
        sheen.CenterPoint = Middle;
        if (this.tool != "orchestrator")
            sheen.FillBrush = Gradient(new(72, 59), new(111, 126), White(95), White(0));

        if (this.tool is "claude" or "")
        {
            for (int i = 0; i < 3; i++)
            {
                var contour = Ellipse(surface, new(48), Middle);
                contour.StrokeBrush = Gradient(new(58, 58), new(141, 141), White((byte)(80 + i * 25)), White(8));
                contour.StrokeThickness = .85f;
                wobble.Add((CompositionEllipseGeometry)contour.Geometry);
            }
            drifting = ShapeLayer(lift);
            var innerLight = Ellipse(drifting, new(16, 10), new(83, 78));
            innerLight.FillBrush = Gradient(new(70, 65), new(95, 89), White(85), White(0));
        }

        thinking = ShapeLayer(lift);
        thinking.CenterPoint = size.CenterPoint;
        switch (this.tool)
        {
            case "codex":
                using (var facets = new CanvasPathBuilder(CanvasDevice.GetSharedDevice()))
                {
                    facets.BeginFigure(new Vector2(77, 84));
                    facets.AddLine(new Vector2(100, 70));
                    facets.AddLine(new Vector2(124, 84));
                    facets.AddLine(new Vector2(124, 112));
                    facets.AddLine(new Vector2(100, 127));
                    facets.AddLine(new Vector2(77, 112));
                    facets.EndFigure(CanvasFigureLoop.Closed);
                    foreach (var point in new Vector2[] { new(77, 84), new(124, 84), new(100, 127) })
                    {
                        facets.BeginFigure(Middle);
                        facets.AddLine(point);
                        facets.EndFigure(CanvasFigureLoop.Open);
                    }
                    using var path = CanvasGeometry.CreatePath(facets);
                    var lines = AddShape(thinking, Own(C.CreatePathGeometry(new CompositionPath(path))));
                    lines.StrokeBrush = Gradient(new(78, 80), new(125, 120), White(200), White(48));
                    lines.StrokeThickness = 1.3f;
                }
                break;
            case "opencode":
                OrbitDot(30, 0, 3.2f);
                break;
            case "job":
                sweep = Ellipse(thinking, new(10, 17), new(75, 100));
                sweep.FillBrush = Gradient(new(64, 85), new(88, 110), White(175), White(0));
                break;
            case "orchestrator":
                OrbitDot(43, 0, 3.4f);
                OrbitDot(43, MathF.Tau / 3, 2.9f);
                OrbitDot(43, 2 * MathF.Tau / 3, 2.5f);
                break;
        }
    }

    private CompositionGeometry CreateForm()
    {
        switch (tool)
        {
            case "codex":
            case "opencode":
                int sides = tool == "codex" ? 6 : 4;
                var corners = Enumerable.Range(0, sides).Select(i =>
                {
                    float angle = MathF.Tau * i / sides - MathF.PI / 2;
                    return Middle + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * Radius;
                }).ToArray();
                using (var builder = new CanvasPathBuilder(CanvasDevice.GetSharedDevice()))
                {
                    builder.BeginFigure(Vector2.Lerp(corners[0], corners[^1], .14f));
                    for (int i = 0; i < sides; i++)
                    {
                        Vector2 corner = corners[i], next = corners[(i + 1) % sides];
                        builder.AddQuadraticBezier(corner, Vector2.Lerp(corner, next, .14f));
                        builder.AddLine(Vector2.Lerp(next, corner, .14f));
                    }
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    using var path = CanvasGeometry.CreatePath(builder);
                    return Own(C.CreatePathGeometry(new CompositionPath(path)));
                }
            case "job":
                var capsule = Own(C.CreateRoundedRectangleGeometry());
                capsule.Offset = new(50, 75);
                capsule.Size = new(100, 50);
                capsule.CornerRadius = new(25);
                return capsule;
            default:
                var orb = Own(C.CreateEllipseGeometry());
                orb.Center = Middle;
                orb.Radius = new(Radius);
                return orb;
        }
    }

    private void OrbitDot(float distance, float phase, float radius)
    {
        var dot = Ellipse(thinking, new(radius), Middle + new Vector2(MathF.Cos(phase), MathF.Sin(phase)) * distance);
        dot.FillBrush = Own(C.CreateColorBrush(White(235)));
    }

    public void Position(Vector2 point) => Root.Offset = new(point, 0);

    public void SetDiameter(float value)
    {
        if (value == diameter) return;
        bool entering = diameter == 0;
        float previous = diameter / 100;
        diameter = value;
        Scale(size, value / 100, .3, entering ? .01f : previous);
    }

    public void Hover(bool hovered)
    {
        float scale = hovered && VisualPreferences.Animate ? 1.02f : 1;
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
        byte neutral = dark ? (byte)32 : (byte)247;
        byte alpha = transparent ? (byte)(tier switch
        {
            CanvasTier.Dense => 222, CanvasTier.Medium => 171, _ => 122
        }) : (byte)255;
        tint.Color = Color.FromArgb(alpha, neutral, (byte)(neutral + 1), (byte)(neutral + 3));
        rim.Color = statusColor;
        var next = (status, motion, transparent);
        if (motionState == next) return;
        motionState = next;
        Root.StopAnimation("Opacity");
        Root.Opacity = status is "running" or "waiting" ? 1 : status == "empty" ? .64f : .4f;
        ripple.StopAnimation("Opacity");
        ripple.StopAnimation("Scale");
        ripple.Opacity = 0;
        thinking.StopAnimation("RotationAngleInDegrees");
        thinking.RotationAngleInDegrees = 0;
        thinking.Opacity = 0;
        if (sweep is not null)
        {
            sweep.StopAnimation("Offset.X");
            sweep.Offset = Vector2.Zero;
        }
        if (drifting is not null)
        {
            drifting.StopAnimation("Offset.X");
            drifting.Opacity = 0;
        }
        foreach (var contour in wobble)
        {
            contour.StopAnimation("Radius");
            contour.Radius = new(48);
        }
        if (!motion)
        {
            size.StopAnimation("Scale");
            size.Scale = new(diameter / 100, diameter / 100, 1);
            Hover(false);
            return;
        }
        if (status == "waiting") Scalar(Root, "Opacity", 4, true, 1, .66f, 1);
        if (status == "empty") Scalar(Root, "Opacity", 4, true, .64f, .37f, .64f);
        if (status != "running") return;

        Scalar(ripple, "Opacity", 3, true, .18f, 0);
        using var scale = C.CreateVector3KeyFrameAnimation();
        scale.Duration = TimeSpan.FromSeconds(3);
        scale.IterationBehavior = AnimationIterationBehavior.Forever;
        scale.InsertKeyFrame(0, Vector3.One);
        scale.InsertKeyFrame(1, new(1.35f, 1.35f, 1));
        ripple.StartAnimation("Scale", scale);

        for (int i = 0; i < wobble.Count; i++)
        {
            using var wobbleAnimation = C.CreateVector2KeyFrameAnimation();
            using var ease = C.CreateCubicBezierEasingFunction(new(.37f, 0), new(.63f, 1));
            wobbleAnimation.Duration = TimeSpan.FromSeconds(5 + i * 1.4);
            wobbleAnimation.IterationBehavior = AnimationIterationBehavior.Forever;
            for (int k = 0; k <= 4; k++)
            {
                float phase = MathF.Tau * k / 4 + MathF.Tau * i / 3;
                wobbleAnimation.InsertKeyFrame(k / 4f, new(49 + 1.5f * MathF.Sin(phase), 49 + 1.5f * MathF.Cos(phase)), ease);
            }
            wobble[i].StartAnimation("Radius", wobbleAnimation);
        }
        if (drifting is not null)
        {
            drifting.Opacity = 1;
            Scalar(drifting, "Offset.X", 6, true, -7, 12, -7);
        }
        thinking.Opacity = 1;
        if (tool is "codex" or "opencode" or "orchestrator")
            Rotate(thinking, tool == "codex" ? 12 : tool == "opencode" ? 4 : 7);
        if (sweep is not null)
        {
            Scalar(sweep, "Offset.X", 2.4, true, -10, 55);
            Scalar(thinking, "Opacity", 2.4, true, 0, .78f, 0);
        }
    }

    public override void Dispose()
    {
        parent.Children.Remove(Root);
        base.Dispose();
    }
}
