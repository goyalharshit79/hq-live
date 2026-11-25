using System.Numerics;

namespace HqLive.Core;

public readonly record struct CanvasLabelBox(float Left, float Top)
{
    public const float Width = 180;
    public const float Height = 40;
    public const float Gap = 6;

    public float Right => Left + Width;
    public float Bottom => Top + Height;

    public static CanvasLabelBox Below(Vector2 center, float radius) =>
        new(center.X - Width / 2, center.Y + radius + Gap);

    public float ClearCircle(Vector2 center, float radius)
    {
        float x = Math.Clamp(center.X, Left, Right) - center.X;
        if (MathF.Abs(x) >= radius) return Top;
        float y = MathF.Sqrt(radius * radius - x * x);
        return Top < center.Y + y && Bottom > center.Y - y ? center.Y + y : Top;
    }

    public bool Overlaps(CanvasLabelBox other) =>
        Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;

    internal Vector2 SeparateCircle(Vector2 center, float radius)
    {
        Vector2 nearest = Vector2.Clamp(center, new(Left, Top), new(Right, Bottom));
        Vector2 delta = center - nearest;
        float distance = delta.Length();
        if (distance > 0) return distance < radius ? delta * ((radius - distance) / distance) : Vector2.Zero;

        // If the center lies in the label, push through its closest side.
        float left = center.X - Left, right = Right - center.X;
        float up = center.Y - Top, down = Bottom - center.Y;
        float horizontal = Math.Min(left, right), vertical = Math.Min(up, down);
        if (horizontal < vertical)
            return new(left < right ? -left - radius : right + radius, 0);
        return new(0, up < down ? -up - radius : down + radius);
    }

    internal Vector2 SeparateLabel(CanvasLabelBox other, float gap)
    {
        float dx = other.Left - Left, dy = other.Top - Top;
        float x = Width + gap - MathF.Abs(dx), y = Height + gap - MathF.Abs(dy);
        if (x <= 0 || y <= 0) return Vector2.Zero;
        return x < y ? new(dx < 0 ? -x : x, 0) : new(0, dy < 0 ? -y : y);
    }
}
