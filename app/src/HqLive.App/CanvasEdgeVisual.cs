using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using System.Numerics;
using Windows.UI;

namespace HqLive.App;

internal sealed class CanvasEdgeVisual : CanvasVisual
{
    private readonly ContainerVisual parent;
    private readonly ShapeVisual line;
    private readonly CompositionPathGeometry path;
    private readonly CompositionSpriteShape edgeShape;
    private readonly CompositionColorBrush stroke;
    private readonly CompositionColorBrush dotRim;
    private readonly CompositionColorBrush dotFill;
    private readonly ShapeVisual midpointLayer;
    private readonly ShapeVisual pulse;
    private readonly CompositionPropertySet curve;
    private (Vector2 Start, float StartRadius, Vector2 End, float EndRadius)? previous;
    private bool hovered;
    private bool dark;
    private bool? animating;
    private string? childStatus;
    private bool flowing;
    private bool initialized;

    public Vector2 Midpoint { get; private set; }

    public CanvasEdgeVisual(ContainerVisual parent) : base(parent.Compositor)
    {
        this.parent = parent;
        line = ShapeLayer(parent);
        path = Own(C.CreatePathGeometry());
        edgeShape = AddShape(line, path);
        stroke = Own(C.CreateColorBrush());
        edgeShape.StrokeBrush = stroke;
        edgeShape.StrokeThickness = 1;
        midpointLayer = ShapeLayer(parent);
        var midpoint = Ellipse(midpointLayer, new(4), new(7));
        dotRim = Own(C.CreateColorBrush());
        dotFill = Own(C.CreateColorBrush());
        midpoint.StrokeBrush = dotRim;
        midpoint.StrokeThickness = 1;
        midpoint.FillBrush = dotFill;
        var glint = Ellipse(midpointLayer, new(1.5f), new(6, 5.6f));
        glint.FillBrush = Gradient(new(4, 4), new(8, 7), White(214), White(15));

        pulse = ShapeLayer(parent);
        pulse.Size = new(10);
        var bead = Ellipse(pulse, new(3), new(5));
        bead.FillBrush = Own(C.CreateColorBrush(White(245)));
        bead.StrokeBrush = Own(C.CreateColorBrush(Color.FromArgb(125, 90, 90, 94)));
        bead.StrokeThickness = .8f;
        pulse.Opacity = 0;
        curve = Own(C.CreatePropertySet());
        foreach (string key in new[] { "A", "B", "C", "D" }) curve.InsertVector3(key, Vector3.Zero);
        curve.InsertScalar("T", 0);

        using var follow = C.CreateExpressionAnimation(
            "data.A * (1-data.T)*(1-data.T)*(1-data.T) + " +
            "data.B * 3*(1-data.T)*(1-data.T)*data.T + " +
            "data.C * 3*(1-data.T)*data.T*data.T + data.D * data.T*data.T*data.T - Vector3(5,5,0)");
        follow.SetReferenceParameter("data", curve);
        pulse.StartAnimation("Offset", follow);
    }

    public bool Position(Vector2 parentCenter, float parentRadius, Vector2 childCenter, float childRadius)
    {
        var input = (parentCenter, parentRadius, childCenter, childRadius);
        if (previous == input) return line.IsVisible;
        previous = input;
        var trimmed = CanvasBezier.BetweenNodes(parentCenter, parentRadius, childCenter, childRadius);
        line.IsVisible = midpointLayer.IsVisible = pulse.IsVisible = trimmed is not null;
        if (trimmed is not { } edge) return false;
        var (start, first, second, end) = edge;
        Vector2 minimum = Vector2.Min(Vector2.Min(start, end), Vector2.Min(first, second)) - new Vector2(2);
        Vector2 maximum = Vector2.Max(Vector2.Max(start, end), Vector2.Max(first, second)) + new Vector2(2);
        line.Offset = new(minimum, 0);
        line.Size = maximum - minimum;
        using var builder = new CanvasPathBuilder(CanvasDevice.GetSharedDevice());
        builder.BeginFigure(start - minimum);
        builder.AddCubicBezier(first - minimum, second - minimum, end - minimum);
        builder.EndFigure(CanvasFigureLoop.Open);
        using var geometry = CanvasGeometry.CreatePath(builder);
        path.Path = new CompositionPath(geometry);
        Midpoint = edge.At(.5f);
        midpointLayer.Offset = new(Midpoint - new Vector2(7), 0);
        curve.InsertVector3("A", new(start, 0));
        curve.InsertVector3("B", new(first, 0));
        curve.InsertVector3("C", new(second, 0));
        curve.InsertVector3("D", new(end, 0));
        return true;
    }

    public void Update(string? status, bool isDark, bool parentActive)
    {
        dark = isDark;
        ApplyStroke();
        midpointLayer.Opacity = parentActive && status is "running" or "waiting" ? 1 : .58f;
        dotRim.Color = Color.FromArgb(205, dark ? (byte)163 : (byte)125, dark ? (byte)163 : (byte)125, dark ? (byte)170 : (byte)132);
        byte neutral = dark ? (byte)79 : (byte)239;
        dotFill.Color = Color.FromArgb(VisualPreferences.Transparent ? (byte)218 : (byte)255, neutral, neutral, (byte)(neutral + 4));

        bool animate = VisualPreferences.Animate;
        bool running = status == "running";
        if (flowing != running)
        {
            flowing = running;
            ApplyStroke();
        }
        if (initialized && childStatus == status && animating == animate) return;
        bool returning = initialized && childStatus is "running" or "waiting" && status is not ("running" or "waiting");
        initialized = true;
        childStatus = status;
        animating = animate;
        StopPulse();
        StopDashes();
        if (running) StartDashes(animate);
        if (animate && returning) StartPulse();
    }

    public void Hover(bool value)
    {
        if (hovered == value) return;
        hovered = value;
        ApplyStroke();
    }

    // Hairline 0.18; a running child's edge is 0.35, and hovering brightens either.
    private void ApplyStroke()
    {
        float alpha = (flowing ? .35f : .18f) + (hovered ? .25f : 0);
        byte value = (byte)MathF.Round(alpha * 255);
        stroke.Color = dark ? White(value) : Color.FromArgb(value, 0, 0, 0);
    }

    private void StopDashes()
    {
        edgeShape.StopAnimation("StrokeDashOffset");
        edgeShape.StrokeDashOffset = 0;
        edgeShape.StrokeDashArray.Clear();
    }

    private void StartDashes(bool animate)
    {
        edgeShape.StrokeDashArray.Add(4);
        edgeShape.StrokeDashArray.Add(4);
        if (!animate) return;
        using var drift = C.CreateScalarKeyFrameAnimation();
        using var linear = C.CreateLinearEasingFunction();
        drift.Duration = TimeSpan.FromSeconds(4);
        drift.IterationBehavior = AnimationIterationBehavior.Forever;
        drift.InsertKeyFrame(0, 0, linear);
        drift.InsertKeyFrame(1, 8, linear);
        edgeShape.StartAnimation("StrokeDashOffset", drift);
    }

    private void StopPulse()
    {
        curve.StopAnimation("T");
        pulse.StopAnimation("Opacity");
        pulse.Opacity = 0;
    }

    // One soft pulse child -> parent when the child finishes.
    private void StartPulse()
    {
        using var travel = C.CreateScalarKeyFrameAnimation();
        using var opacity = C.CreateScalarKeyFrameAnimation();
        using var linear = C.CreateLinearEasingFunction();
        travel.Duration = opacity.Duration = TimeSpan.FromSeconds(2);
        travel.InsertKeyFrame(0, 1, linear);
        travel.InsertKeyFrame(1, 0, linear);
        opacity.InsertKeyFrame(0, 0, linear);
        opacity.InsertKeyFrame(.2f, .7f, linear);
        opacity.InsertKeyFrame(.8f, .7f, linear);
        opacity.InsertKeyFrame(1, 0, linear);
        curve.StartAnimation("T", travel);
        pulse.StartAnimation("Opacity", opacity);
    }

    public override void Dispose()
    {
        parent.Children.Remove(line);
        parent.Children.Remove(midpointLayer);
        parent.Children.Remove(pulse);
        base.Dispose();
    }
}
