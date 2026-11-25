using HqLive.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Drawing = System.Drawing;

namespace HqLive.App;

internal sealed partial class PillWindow : Window
{
    private readonly LiveViewModel model;
    private readonly Border shell;
    private readonly Border highlight;
    private readonly TextBlock summary;
    private PointInt32 cursorStart;
    private PointInt32 windowStart;
    private bool dragging;
    private bool moved;

    public PillWindow(LiveViewModel model, Action open)
    {
        this.model = model;
        Title = "HQ Live compact pill";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Resize(new SizeInt32(256, 54));

        var grip = MainWindow.Name(new FontIcon
        {
            Glyph = "\uE784", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 15
        }, "Drag compact pill");
        var handle = MainWindow.Name(new Border
        {
            Width = 36, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = grip
        }, "Drag compact pill");
        handle.PointerPressed += DragStart;
        handle.PointerMoved += DragMove;
        handle.PointerReleased += DragEnd;
        handle.PointerCaptureLost += async (_, _) => await SavePositionAsync();

        summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(summary, FontNumeralAlignment.Tabular);
        var button = MainWindow.Name(new Button
        {
            Content = summary, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch
        }, "Open HQ Live");
        button.Click += (_, _) => open();
        var area = new Grid { ColumnSpacing = 4, Padding = new Thickness(0, 0, 8, 0) };
        area.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        area.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        area.Children.Add(handle);
        Grid.SetColumn(button, 1);
        area.Children.Add(button);
        highlight = new Border { CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(0, 1, 0, 0), Child = area };
        shell = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = highlight };
        Content = shell;
        shell.ActualThemeChanged += (_, _) => ApplyBrushes();
        ApplyTheme();
        Refresh();

        var display = model.Settings is { PillX: int x, PillY: int y }
            ? DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest)
            : DisplayArea.Primary;
        RectInt32 work = display.WorkArea;
        AppWindow.Move(new PointInt32(
            Math.Clamp(model.Settings.PillX ?? work.X + work.Width - 272, work.X, Math.Max(work.X, work.X + work.Width - 256)),
            Math.Clamp(model.Settings.PillY ?? work.Y + 16, work.Y, Math.Max(work.Y, work.Y + work.Height - 54))));
    }

    public void Refresh() => summary.Text = model.TrayText;

    public void ApplyTheme()
    {
        shell.RequestedTheme = MainWindow.ToElementTheme(model.Settings.Theme);
        ApplyBrushes();
    }

    private void ApplyBrushes()
    {
        shell.Background = MainWindow.ThemeBrush(shell, "CardGlass");
        shell.BorderBrush = MainWindow.ThemeBrush(shell, "EdgeBrush");
        highlight.BorderBrush = MainWindow.ThemeBrush(shell, "HighlightBrush");
    }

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
