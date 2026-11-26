using System.Numerics;

namespace HqLive.Core;

public readonly record struct CanvasBezier(Vector2 Start, Vector2 First, Vector2 Second, Vector2 End)
{
    public const float RimGap = 2;

    public static CanvasBezier? BetweenNodes(Vector2 start, float startRadius, Vector2 end, float endRadius)
    {
        Vector2 delta = end - start;
        Vector2 bend = new Vector2(-delta.Y, delta.X) * .20f;
        var full = new CanvasBezier(start, start + delta * .28f + bend, start + delta * .72f + bend, end);
        float from = full.FindRim(start, startRadius + RimGap, fromStart: true);
        float to = full.FindRim(end, endRadius + RimGap, fromStart: false);
        if (from >= to) return null;

        // A cubic subcurve preserves the original tangents, scaled by its parameter interval.
        Vector2 a = full.At(from), d = full.At(to);
        float scale = (to - from) / 3;
        return new(a, a + full.Tangent(from) * scale, d - full.Tangent(to) * scale, d);
    }

    public Vector2 At(float t)
    {
        float u = 1 - t;
        return Start * (u * u * u) + First * (3 * u * u * t) + Second * (3 * u * t * t) + End * (t * t * t);
    }

    private Vector2 Tangent(float t)
    {
        float u = 1 - t;
        return 3 * ((First - Start) * (u * u) + (Second - First) * (2 * u * t) + (End - Second) * (t * t));
    }

    private float FindRim(Vector2 center, float radius, bool fromStart)
    {
        float low = 0, high = 1;
        float squaredRadius = radius * radius;
        for (int i = 0; i < 22; i++)
        {
            float middle = (low + high) / 2;
            bool inside = Vector2.DistanceSquared(At(middle), center) < squaredRadius;
            if (inside == fromStart) low = middle;
            else high = middle;
        }
        return fromStart ? high : low;
    }
}
