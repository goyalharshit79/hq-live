using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;

namespace HqLive.App.Controls;

// All callers are on the app's UI dispatcher, including the owning compositor's surface draws.
internal static class GraphicsDevices
{
    private static readonly Dictionary<Compositor, CompositionGraphicsDevice> graphics = [];
    private static DispatcherQueue? dispatcher;
    private static CanvasDevice? device;

    public static event Action? SurfacesInvalidated;

    public static CanvasDevice Device
    {
        get
        {
            dispatcher ??= DispatcherQueue.GetForCurrentThread();
            if (dispatcher is null || !dispatcher.HasThreadAccess)
                throw new InvalidOperationException("Win2D resources must be accessed on the UI dispatcher.");

            if (device is null)
            {
                device = CanvasDevice.GetSharedDevice();
                device.DeviceLost += DeviceLost;
            }
            return device;
        }
    }

    public static CompositionGraphicsDevice For(Compositor compositor)
    {
        var current = Device;
        if (!graphics.TryGetValue(compositor, out var result))
        {
            result = CanvasComposition.CreateCompositionGraphicsDevice(compositor, current);
            result.RenderingDeviceReplaced += (_, _) => dispatcher!.TryEnqueue(InvalidateSurfaces);
            graphics.Add(compositor, result);
        }
        else if (!Equals(CanvasComposition.GetCanvasDevice(result), current))
        {
            CanvasComposition.SetCanvasDevice(result, current);
        }
        return result;
    }

    public static bool IsDrawFailure(CanvasDevice? source, Exception error) =>
        error is COMException or ArgumentException or NotSupportedException or InvalidOperationException ||
        IsDeviceLoss(error.HResult) || source?.IsDeviceLost(error.HResult) == true;

    private static bool IsDeviceLoss(int hresult) =>
        hresult is unchecked((int)0x8899000C) // D2DERR_RECREATE_TARGET
            or unchecked((int)0x887A0005) // DXGI_ERROR_DEVICE_REMOVED
            or unchecked((int)0x887A0006) // DXGI_ERROR_DEVICE_HUNG
            or unchecked((int)0x887A0007) // DXGI_ERROR_DEVICE_RESET
            or unchecked((int)0x887A0020); // DXGI_ERROR_DRIVER_INTERNAL_ERROR

    public static bool RecoverDraw(CanvasDevice? source, Exception error)
    {
        if (source is not null && source.IsDeviceLost(error.HResult))
        {
            QueueDeviceReset(source);
            return true;
        }
        return IsDeviceLoss(error.HResult);
    }

    private static void DeviceLost(CanvasDevice sender, object args) => QueueDeviceReset(sender);

    private static void QueueDeviceReset(CanvasDevice lost) => dispatcher!.TryEnqueue(() => ResetDevice(lost));

    private static void ResetDevice(CanvasDevice lost)
    {
        if (!Equals(device, lost)) return;
        lost.DeviceLost -= DeviceLost;
        device = null;
        InvalidateSurfaces();
    }

    private static void InvalidateSurfaces()
    {
        GlassPane.ClearFactories();
        SurfacesInvalidated?.Invoke();
    }
}
