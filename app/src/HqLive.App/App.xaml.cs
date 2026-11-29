using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using System.Diagnostics;
using HqLive.App.Controls;
using Drawing = System.Drawing;

namespace HqLive.App;

public partial class App : Application
{
    private static readonly string IconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "hq-live.ico");
    private readonly EventWaitHandle activation;
    private RegisteredWaitHandle? activationWait;
    private LiveViewModel? model;
    private MainWindow? main;
    private PillWindow? pill;
    private TaskbarIcon? tray;
    private ToggleMenuFlyoutItem? pauseItem;
    private Drawing.Icon? trayIcon;
    private bool notificationRegistered;
    private bool quitting;
    private int badge = -1;

    public App(EventWaitHandle activation)
    {
        this.activation = activation;
        UnhandledException += (_, args) => CrashLog.Write("App.UnhandledException", args.Exception, args.Message);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        CrashLog.Write("OnLaunched");
        string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        int dataIndex = Array.IndexOf(arguments, "--data");
        string? dataOverride = dataIndex >= 0 && dataIndex + 1 < arguments.Length
            ? MainWindow.LocalFolder(arguments[dataIndex + 1]) : null;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        model = new LiveViewModel(dispatcher);
        await model.LoadSettingsAsync(dataOverride);
        CrashLog.Write("Creating main window");
        main = new MainWindow(model);
        main.AppWindow.SetIcon(IconPath);
        if (AppWindowTitleBar.IsCustomizationSupported())
            main.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
        main.Closed += (_, _) =>
        {
            main = null;
            Quit();
        };
        if (!arguments.Contains("--minimized")) main.Open();
        else model.SetPage(null);
        CreateTray();
        if (tray?.IsCreated != true) main.Open();
        var windowDispatcher = main.DispatcherQueue;
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) =>
        {
            windowDispatcher.TryEnqueue(() =>
            {
                if (!quitting) main?.Open();
            });
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        CrashLog.Write("Window and tray initialized");
        model.Notification += ShowNotification;
        model.Refreshed += _ =>
        {
            UpdateTray();
            TryCreateTray();
        };
        model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(LiveViewModel.Settings)) return;
            main?.ApplyTheme();
            pill?.ApplyTheme();
            UpdateTray();
        };
        RegisterNotifications(dispatcher);
        try { await model.StartAsync(); }
        catch (OperationCanceledException) when (quitting) { }
    }

    private void CreateTray()
    {
        var menu = new MenuFlyout { AreOpenCloseAnimationsEnabled = VisualPreferences.Animate };
        menu.Opening += (_, _) => menu.AreOpenCloseAnimationsEnabled = VisualPreferences.Animate;
        Add("Open", () => main!.Open());
        Add("Compact pill", TogglePill);
        pauseItem = MainWindow.Name(new ToggleMenuFlyoutItem { Text = "Pause notifications" }, "Pause notifications");
        pauseItem.Command = new AsyncRelayCommand(async () =>
        {
            try { await model!.UpdateSettingsAsync(settings => settings with { PauseNotifications = !settings.PauseNotifications }); }
            catch (Exception error) when (LiveViewModel.IsReadError(error) || error is OperationCanceledException)
            {
                Debug.WriteLine(error);
                UpdateTray();
            }
        });
        menu.Items.Add(pauseItem);
        Add("Settings", () => main!.Open(settings: true));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Quit", Quit);
        tray = new TaskbarIcon
        {
            ContextFlyout = menu,
            LeftClickCommand = new RelayCommand(() => main!.Open())
        };
        UpdateTray();
        TryCreateTray();

        void Add(string label, Action action)
        {
            var item = MainWindow.Name(new MenuFlyoutItem { Text = label, Command = new RelayCommand(action) }, label);
            menu.Items.Add(item);
        }
    }

    private void TryCreateTray()
    {
        if (tray is null || tray.IsCreated) return;
        try { tray.ForceCreate(enablesEfficiencyMode: false); }
        catch (InvalidOperationException error) { Debug.WriteLine($"Tray registration: {error.Message}"); }
        if (main is not null) main.HideOnClose = tray.IsCreated;
    }

    private void UpdateTray()
    {
        if (tray is null || model is null) return;
        int next = Math.Min(10, model.RunningCount);
        if (badge != next)
        {
            var icon = next == 0 ? new Drawing.Icon(IconPath) : TrayGlyph.Render(IconPath, next);
            tray.Icon = icon;
            trayIcon?.Dispose();
            trayIcon = icon;
            badge = next;
        }
        tray.ToolTipText = model.TrayText;
        if (pauseItem is not null) pauseItem.IsChecked = model.Settings.PauseNotifications;
        pill?.Refresh();
    }

    private void TogglePill()
    {
        if (pill is not null)
        {
            pill.Close();
            pill = null;
            return;
        }
        pill = new PillWindow(model!, () => main!.Open());
        pill.Closed += (_, _) => pill = null;
        pill.Activate();
    }

    private void RegisterNotifications(DispatcherQueue dispatcher)
    {
        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += (_, _) => dispatcher.TryEnqueue(() => main?.Open());
            manager.Register();
            notificationRegistered = true;
        }
        catch (Exception error) { Debug.WriteLine($"Toast registration: {error.Message}"); }
    }

    private void ShowNotification(NotificationEvent item)
    {
        if (!notificationRegistered) return;
        try
        {
            var notification = new AppNotificationBuilder().AddText(item.Title).AddText(item.Body).BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception error) { Debug.WriteLine($"Toast display: {error.Message}"); }
    }

    private async void Quit()
    {
        if (quitting) return;
        quitting = true;
        activationWait?.Unregister(null);
        if (main is { } openWindow) await openWindow.SaveWindowPlacementAsync();
        model?.Dispose();
        pill?.Close();
        tray?.Dispose();
        trayIcon?.Dispose();
        if (notificationRegistered)
        {
            try { AppNotificationManager.Default.Unregister(); }
            catch (Exception error) { Debug.WriteLine(error); }
        }
        if (main is { } window)
        {
            main = null;
            window.CloseForQuit();
        }
        Exit();
    }
}
