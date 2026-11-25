using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace HqLive.App.Controls;

internal static class DisplacementMaps
{
    // Retain pixels across page refreshes. Each pane owns and releases its GPU surface.
    private const int Capacity = 12;
    private readonly record struct MapKey(int Width, int Height, int Radius);
    private static readonly LinkedList<(MapKey Key, byte[] Pixels)> cache = new();

    public static CompositionDrawingSurface Create(CompositionGraphicsDevice graphics, CanvasDevice device,
        Vector2 size, float radius)
    {
        var key = new MapKey((int)Math.Ceiling(size.X), (int)Math.Ceiling(size.Y), (int)Math.Round(radius));
        var match = cache.First;
        while (match is not null && match.Value.Key != key) match = match.Next;
        byte[] pixels;
        if (match is not null)
        {
            pixels = match.Value.Pixels;
            cache.Remove(match);
        }
        else pixels = Generate(key);
        cache.AddFirst((key, pixels));
        if (cache.Count > Capacity) cache.RemoveLast();

        using var bitmap = CanvasBitmap.CreateFromBytes(device, pixels, key.Width, key.Height,
            DirectXPixelFormat.B8G8R8A8UIntNormalized);
        var surface = graphics.CreateDrawingSurface(new Size(key.Width, key.Height),
            Microsoft.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            Microsoft.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
        try
        {
            using var drawing = CanvasComposition.CreateDrawingSession(surface);
            drawing.DrawImage(bitmap);
            return surface;
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }

    private static byte[] Generate(MapKey key)
    {
        byte[] pixels = new byte[checked(key.Width * key.Height * 4)];
        var half = new Vector2(key.Width, key.Height) / 2;
        var straight = half - new Vector2(key.Radius);
        for (int y = 0; y < key.Height; y++)
        for (int x = 0; x < key.Width; x++)
        {
            var p = new Vector2(x + .5f, y + .5f) - half;
            var q = Vector2.Abs(p) - straight;
            var corner = Vector2.Max(q, Vector2.Zero);
            float distance = corner.Length() + Math.Min(Math.Max(q.X, q.Y), 0) - key.Radius;
            float edge = Math.Clamp(1 + distance / 10, 0, 1);
            var normal = corner.LengthSquared() > 0 ? Vector2.Normalize(corner) :
                (q.X > q.Y ? Vector2.UnitX : Vector2.UnitY);
            float weight = edge * edge * (3 - 2 * edge) * 127;
            int offset = (y * key.Width + x) * 4;
            pixels[offset + 1] = (byte)MathF.Round(127.5f - MathF.CopySign(normal.Y * weight, p.Y));
            pixels[offset + 2] = (byte)MathF.Round(127.5f - MathF.CopySign(normal.X * weight, p.X));
            pixels[offset + 3] = 255;
        }
        return pixels;
    }
}
