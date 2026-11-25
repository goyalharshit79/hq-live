using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Drawing = System.Drawing;

namespace HqLive.App;

internal sealed partial class PillWindow : Window
{
    private readonly LiveViewModel model;
    private readonly Grid root;
    private readonly StatusDot dot;
    private readonly TextBlock limit;
    private readonly TextBlock summary;
    private PointInt32 cursorStart;
    private PointInt32 windowStart;
    private bool dragging;
    private bool moved;

    public PillWindow(LiveViewModel model, Action open)
    {
        this.model = model;
        Title = "HQ Live compact pill";
        dot = MainWindow.Name(new StatusDot(), "Running status");
        var handle = MainWindow.Name(new Border
        {
            Width = 28, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new Grid { Children = { dot } }
        }, "Drag compact pill");
        dot.HorizontalAlignment = HorizontalAlignment.Center;
        ToolTipService.SetToolTip(handle, "Drag compact pill");
        handle.PointerPressed += DragStart;
        handle.PointerMoved += DragMove;
        handle.PointerReleased += DragEnd;
        handle.PointerCaptureLost += async (_, _) => await SavePositionAsync();

        summary = new TextBlock { Style = (Style)Application.Current.Resources["LiveBodyStrongText"] };
        limit = new TextBlock { Style = (Style)Application.Current.Resources["LiveCaptionText"], VerticalAlignment = VerticalAlignment.Center };
        var labels = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        labels.Children.Add(summary);
        labels.Children.Add(limit);
        var button = MainWindow.Name(new GlassRowButton
        {
            Content = labels, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0),
            Style = (Style)Application.Current.Resources["GlassRowButton"], Height = 34
        }, "Open HQ Live");
        button.Click += (_, _) => open();
        var area = new Grid { Padding = new Thickness(4, 0, 8, 0) };
        area.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        area.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        area.Children.Add(handle);
        Grid.SetColumn(button, 1);
        area.Children.Add(button);
        root = new Grid
        {
            Children =
            {
                new GlassPane { Variant = GlassVariant.Thin, CornerRadius = new CornerRadius(22), Content = area }
            }
        };
        Content = root;
        SystemBackdrop = new LiveAcrylicBackdrop();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        }
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        HideFromSwitchers(hwnd);
        root.ActualThemeChanged += (_, _) => Refresh();
        ApplyTheme();

        var display = model.Settings is { PillX: int x, PillY: int y }
            ? DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest)
            : DisplayArea.Primary;
        RectInt32 work = display.WorkArea;
        AppWindow.Move(new PointInt32(work.X + work.Width / 2, work.Y + work.Height / 2));
        var size = PillSize(hwnd);
        AppWindow.MoveAndResize(new RectInt32(
            Math.Clamp(model.Settings.PillX ?? work.X + work.Width - size.Width - 16, work.X, Math.Max(work.X, work.X + work.Width - size.Width)),
            Math.Clamp(model.Settings.PillY ?? work.Y + 16, work.Y, Math.Max(work.Y, work.Y + work.Height - size.Height)),
            size.Width, size.Height));
        ApplyRegion(hwnd, size);
        AppWindow.Changed += (_, change) =>
        {
            if (change.DidSizeChange) ApplyRegion(hwnd, AppWindow.Size);
        };
    }

    public void Refresh()
    {
        summary.Text = $"{model.RunningCount} running";
        limit.Text = $"5h {model.FiveHour.Replace("%", " %")}";
        dot.IsRunning = model.RunningCount > 0;
        dot.Background = MainWindow.ThemeBrush(root, dot.IsRunning ? "RunningBrush" : "DoneBrush");
    }

    public void ApplyTheme()
    {
        root.RequestedTheme = MainWindow.ToElementTheme(model.Settings.Theme);
        Refresh();
    }

    private static void HideFromSwitchers(nint hwnd)
    {
        const int extendedStyle = -20;
        const int toolWindow = 0x80;
        const int appWindow = 0x40000;
        nint style = GetWindowLongPtr(hwnd, extendedStyle);
        SetWindowLongPtr(hwnd, extendedStyle, (style | toolWindow) & ~appWindow);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    private static SizeInt32 PillSize(nint hwnd)
    {
        double scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96d;
        return new((int)Math.Round(232 * scale), (int)Math.Round(44 * scale));
    }

    private static void ApplyRegion(nint hwnd, SizeInt32 size)
    {
        nint region = CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, size.Height, size.Height);
        if (region != 0 && SetWindowRgn(hwnd, region, true) == 0) DeleteObject(region);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    private void DragStart(object sender, PointerRoutedEventArgs args)
    {
        var grip = (UIElement)sender;
        if (!args.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || !GetCursorPos(out cursorStart)) return;
        windowStart = AppWindow.Position;
        moved = false;
        dragging = grip.CapturePointer(args.Pointer);
        args.Handled = dragging;
    }

    private void DragMove(object sender, PointerRoutedEventArgs args)
    {
        if (!dragging || !GetCursorPos(out var cursor)) return;
        int x = cursor.X - cursorStart.X;
        int y = cursor.Y - cursorStart.Y;
        if (!moved && Math.Abs(x) + Math.Abs(y) < 3) return;
        moved = true;
        AppWindow.Move(new PointInt32(windowStart.X + x, windowStart.Y + y));
        args.Handled = true;
    }

    private void DragEnd(object sender, PointerRoutedEventArgs args)
    {
        if (!dragging) return;
        ((UIElement)sender).ReleasePointerCapture(args.Pointer);
        args.Handled = true;
    }

    private async Task SavePositionAsync()
    {
        dragging = false;
        if (!moved) return;
        moved = false;
        var point = AppWindow.Position;
        try { await model.UpdateSettingsAsync(settings => settings with { PillX = point.X, PillY = point.Y }); }
        catch (Exception error) when (LiveViewModel.IsReadError(error) || error is OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointInt32 point);
}

internal static class TrayGlyph
{
    public static Drawing.Icon Render(int count)
    {
        int[] sizes = [16, 20, 24, 32];
        var frames = new List<byte[]>();
        foreach (int size in sizes)
        {
            using var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var drawing = Drawing.Graphics.FromImage(bitmap);
            drawing.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            drawing.ScaleTransform(size / 32f, size / 32f);
            var ink = Drawing.Color.FromArgb(242, 242, 242);
            var dark = Drawing.Color.FromArgb(35, 35, 35);
            using var outline = new Drawing.Pen(dark, 4);
            using var pen = new Drawing.Pen(ink, 2);
            Drawing.PointF[] pulse = [new(3, 17), new(7, 17), new(10, 10), new(14, 22), new(18, 8), new(22, 14), new(28, 14)];
            drawing.DrawLines(outline, pulse);
            drawing.DrawLines(pen, pulse);
            using var badge = new Drawing.SolidBrush(ink);
            using var badgeText = new Drawing.SolidBrush(dark);
            drawing.FillRectangle(badge, count == 10 ? 13 : 18, 17, count == 10 ? 18 : 13, 14);
            using var font = new Drawing.Font("Segoe UI", count == 10 ? 11 : 13, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var center = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            drawing.DrawString(count == 10 ? "9+" : count.ToString(), font, badgeText,
                new Drawing.RectangleF(count == 10 ? 13 : 18, 16, count == 10 ? 18 : 13, 14), center);
            using var frame = new MemoryStream();
            bitmap.Save(frame, Drawing.Imaging.ImageFormat.Png);
            frames.Add(frame.ToArray());
        }

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int index = 0; index < sizes.Length; index++)
        {
            writer.Write((byte)sizes[index]);
            writer.Write((byte)sizes[index]);
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(frames[index].Length);
            writer.Write(offset);
            offset += frames[index].Length;
        }
        foreach (byte[] frame in frames) writer.Write(frame);
        writer.Flush();
        buffer.Position = 0;
        using var icon = new Drawing.Icon(buffer);
        return (Drawing.Icon)icon.Clone();
    }
}
