using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace HqLive.App.Controls;

internal static class LensEdgeMasks
{
    // Retain pixels across page refreshes. Each pane owns and releases its GPU surface.
    private const int Capacity = 12;
    // Masks are stretched over the pane, so a bounded bitmap keeps GPU and CPU memory flat on large panes.
    private const int MaxSide = 512;
    private readonly record struct MaskKey(int Width, int Height, int Radius, float Band);
    private static readonly LinkedList<(MaskKey Key, byte[] Pixels)> cache = new();

    public static CompositionDrawingSurface? Create(Compositor compositor, Vector2 size, float radius,
        float band, Action<Exception, bool> retry)
    {
        float scale = Math.Min(1, MaxSide / Math.Max(1, Math.Max(size.X, size.Y)));
        var key = new MaskKey(Math.Max(1, (int)Math.Ceiling(size.X * scale)), Math.Max(1, (int)Math.Ceiling(size.Y * scale)),
            Math.Max(1, (int)Math.Round(radius * scale)), Math.Max(1, band * scale));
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

        CompositionDrawingSurface? surface = null;
        CanvasDevice? device = null;
        try
        {
            device = GraphicsDevices.Device;
            var graphics = GraphicsDevices.For(compositor);
            surface = graphics.CreateDrawingSurface(new Size(key.Width, key.Height),
                Microsoft.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                Microsoft.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
            using (var drawing = CanvasComposition.CreateDrawingSession(surface))
            {
                device = drawing.Device;
                using var bitmap = CanvasBitmap.CreateFromBytes(drawing, pixels, key.Width, key.Height,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized);
                drawing.DrawImage(bitmap);
            }
            return surface;
        }
        catch (Exception error) when (GraphicsDevices.IsDrawFailure(device, error))
        {
            surface?.Dispose();
            retry(error, GraphicsDevices.RecoverDraw(device, error));
            return null;
        }
        catch
        {
            surface?.Dispose();
            throw;
        }
    }

    private static byte[] Generate(MaskKey key)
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
            float inward = -distance;
            float coverage = Math.Clamp(inward + .5f, 0, 1);
            float fade = Math.Clamp(1 - inward / key.Band, 0, 1);
            float top = 1 - (y + .5f) / key.Height;
            float alpha = coverage * fade * fade * (3 - 2 * fade) * (.82f + .18f * top);
            // A black premultiplied pixel with this alpha is all the mask brush needs.
            pixels[(y * key.Width + x) * 4 + 3] = (byte)MathF.Round(alpha * 255);
        }
        return pixels;
    }
}
