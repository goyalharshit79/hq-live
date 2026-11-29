using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private const int MinimumWindowWidth = 720;
    private const int MinimumWindowHeight = 480;
    private DispatcherQueueTimer? placementTimer;
    private MainWindowPlacement? windowPlacement;
    private bool restoreMaximized;
    private bool closing;
    private nint windowHandle;
    private uint windowDpi;

    private void ConfigureWindow()
    {
        windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var saved = model.Settings.MainWindow;
        var display = saved is null
            ? DisplayArea.Primary
            : DisplayArea.GetFromPoint(new PointInt32(saved.X, saved.Y), DisplayAreaFallback.Nearest);
        var area = display.WorkArea;

        // Move onto the destination monitor before querying its DPI.
        AppWindow.MoveAndResize(new RectInt32(area.X + area.Width / 4, area.Y + area.Height / 4,
            area.Width / 2, area.Height / 2));
        UpdateMinimumSize();
        int width = Math.Clamp(Pixels(saved?.Width ?? 1280), Pixels(MinimumWindowWidth),
            Math.Max(area.Width, Pixels(MinimumWindowWidth)));
        int height = Math.Clamp(Pixels(saved?.Height ?? 860), Pixels(MinimumWindowHeight),
            Math.Max(area.Height, Pixels(MinimumWindowHeight)));
        int x = saved?.X ?? area.X + (area.Width - width) / 2;
        int y = saved?.Y ?? area.Y + (area.Height - height) / 2;
        AppWindow.MoveAndResize(new RectInt32(
            Math.Clamp(x, area.X, area.X + Math.Max(0, area.Width - width)),
            Math.Clamp(y, area.Y, area.Y + Math.Max(0, area.Height - height)), width, height));

        CaptureWindowPlacement();
        restoreMaximized = saved?.Maximized == true;
        ApplyCaptionColors();
        placementTimer = DispatcherQueue.CreateTimer();
        placementTimer.Interval = TimeSpan.FromMilliseconds(500);
        placementTimer.IsRepeating = false;
        placementTimer.Tick += async (_, _) => await SaveWindowPlacementAsync();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPresenterChange && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                EnterHidden();
            else if (args.DidPresenterChange && hidden && AppWindow.IsVisible)
                Open();
            if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange) return;
            UpdateMinimumSize();
            var previous = windowPlacement;
            CaptureWindowPlacement();
            if (previous == windowPlacement) return;
            placementTimer.Stop();
            placementTimer.Start();
        };
        AppWindow.Closing += async (_, args) =>
        {
            if (applicationQuitting) return;
            args.Cancel = true;
            if (closing) return;
            if (HideOnClose)
            {
                var save = SaveWindowPlacementAsync();
                AppWindow.Hide();
                EnterHidden();
                await save;
                return;
            }

            closing = true;
            await SaveWindowPlacementAsync();
            CloseForQuit();
        };
    }

    private void RestoreMaximizedState()
    {
        if (!restoreMaximized) return;
        restoreMaximized = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Maximize();
    }

    private void CaptureWindowPlacement()
    {
        if (restoreMaximized || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        switch (presenter.State)
        {
            case OverlappedPresenterState.Restored:
                var position = AppWindow.Position;
                var size = AppWindow.Size;
                windowPlacement = new(position.X, position.Y, Logical(size.Width), Logical(size.Height), false);
                break;
            case OverlappedPresenterState.Maximized when windowPlacement is { } normal:
                windowPlacement = normal with { Maximized = true };
                break;
        }
    }

    public async Task SaveWindowPlacementAsync()
    {
        placementTimer?.Stop();
        if (restoreMaximized) return;
        CaptureWindowPlacement();
        if (windowPlacement is not { } placement) return;
        try
        {
            await model.UpdateSettingsAsync(settings => settings with { MainWindow = placement }, skipUnchanged: true);
        }
        catch (Exception error) when (LiveViewModel.IsReadError(error) || error is OperationCanceledException)
        {
            Debug.WriteLine($"Window settings: {error.Message}");
        }
    }

    private void UpdateMinimumSize()
    {
        uint dpi = Math.Max(96u, GetDpiForWindow(windowHandle));
        if (windowDpi == dpi || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        windowDpi = dpi;
        presenter.PreferredMinimumWidth = Pixels(MinimumWindowWidth);
        presenter.PreferredMinimumHeight = Pixels(MinimumWindowHeight);
    }

    private int Pixels(int logical) => (int)Math.Round(Math.Clamp(logical, 0, 32767) * (windowDpi / 96d));
    private int Logical(int pixels) => (int)Math.Round(pixels * 96d / windowDpi);

    private void ApplyCaptionColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var titleBar = AppWindow.TitleBar;
        var foreground = dark ? Microsoft.UI.Colors.WhiteSmoke : Microsoft.UI.Colors.Black;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = dark ? Color(168, 191) : Color(168, 71);
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = dark ? Color(15, 255) : Color(15, 0);
        titleBar.ButtonPressedBackgroundColor = dark ? Color(26, 255) : Color(26, 0);

        static Windows.UI.Color Color(byte alpha, byte gray) => Windows.UI.Color.FromArgb(alpha, gray, gray, gray);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
