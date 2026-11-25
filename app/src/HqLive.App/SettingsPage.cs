using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private string InstallScript => Path.Combine(model.Settings.DataFolder, "scripts", "install-tasks-A.ps1");
    private string InstallCommand => $"powershell.exe -NoProfile -File \"{InstallScript}\" -Data \"{model.Settings.DataFolder}\"";
    private string CollectorCommand =>
        $"Set-Location -LiteralPath '{Path.Combine(model.Settings.DataFolder, "collector").Replace("'", "''")}'\n" +
        $"python -m hqlive run --machine A --data \"{model.Settings.DataFolder}\"";

    private UIElement CollectorSetup()
    {
        var icon = Glyph("\uE9D9", 24);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var headline = Text("No data yet", "Subtitle");
        headline.TextAlignment = TextAlignment.Center;
        var message = collectorMessage ?? Secondary("Collector data is unavailable.");
        message.TextAlignment = TextAlignment.Center;
        var content = Stack(icon, headline, message);
        var canInstall = File.Exists(InstallScript);
        var status = Secondary("");
        var install = Name(new Button
        {
            Content = canInstall ? "Install collector task" : "Copy install command",
            HorizontalAlignment = HorizontalAlignment.Center
        }, canInstall ? "Install collector task" : "Copy install command");
        ToolTipService.SetToolTip(install, InstallCommand);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(install, InstallCommand);
        if (!canInstall)
        {
            install.Click += (_, _) => Copy(InstallCommand);
            content.Children.Add(install);
            return Card(content, new Thickness(24));
        }
        install.Click += async (_, _) => await RunAction(install, status, async () =>
        {
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { "-NoProfile", "-File", InstallScript, "-Data", model.Settings.DataFolder })
                info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the collector installer.");
            await process.WaitForExitAsync();
            status.Text = process.ExitCode == 0 ? "Collector task installed." : $"Installer exited with code {process.ExitCode}.";
        });
        content.Children.Add(install);
        content.Children.Add(status);
        if (model.ReadError is { } error) content.Children.Add(Secondary(error));
        return Card(content, new Thickness(24));
    }

    private UIElement BuildSettings()
    {
        var settings = model.Settings;
        var interval = Numeric(Name(new NumberBox
        {
            Value = settings.RefreshIntervalSeconds, Width = 140,
            Minimum = 1, Maximum = 3600, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        }, "Refresh interval in seconds"));
        var data = Edit("Data folder", settings.DataFolder);
        var hub = Edit("Hub folder", settings.HubFolder);
        var theme = Name(new ComboBox { ItemsSource = Enum.GetNames<AppTheme>(), SelectedIndex = (int)settings.Theme }, "Theme");
        var reduce = Toggle("Reduce transparency", settings.ReduceTransparency);
        var refract = Toggle("Refraction", settings.Refraction);
        var start = Toggle("Start with Windows", settings.StartWithWindows);
        var finished = Toggle("Agent finished", settings.NotifyFinished);
        var failed = Toggle("Agent failed", settings.NotifyFailed);
        var limit60 = Toggle("5-hour limit reaches 60%", settings.NotifyLimit60);
        var limit85 = Toggle("5-hour limit reaches 85%", settings.NotifyLimit85);
        var offline = Toggle("Laptop B went offline", settings.NotifyWorkerOffline);
        var paused = Toggle("Pause notifications", settings.PauseNotifications);
        var canvasSize = Name(new ComboBox { ItemsSource = new[] { "Tokens", "Elapsed" },
            SelectedIndex = (int)settings.CanvasSizeBy }, "Canvas size by");
        var settingsStatus = Text("", "Caption");
        var save = ActionButton("Save settings", () => { });
        save.Click += async (_, _) => await RunAction(save, settingsStatus, async () =>
        {
            if (double.IsNaN(interval.Value) || interval.Value is < 1 or > 3600 || interval.Value != Math.Truncate(interval.Value))
                throw new ArgumentException("Enter a whole refresh interval between 1 and 3600 seconds.");
            string dataFolder = LocalFolder(data.Text);
            string hubFolder = LocalFolder(hub.Text);
            var candidate = model.Settings with
            {
                RefreshIntervalSeconds = (int)interval.Value,
                DataFolder = dataFolder, HubFolder = hubFolder, Theme = (AppTheme)Math.Max(0, theme.SelectedIndex),
                ReduceTransparency = reduce.IsOn, Refraction = refract.IsOn,
                CanvasSizeBy = (CanvasSizeBy)Math.Max(0, canvasSize.SelectedIndex),
                StartWithWindows = start.IsOn, NotifyFinished = finished.IsOn, NotifyFailed = failed.IsOn,
                NotifyLimit60 = limit60.IsOn, NotifyLimit85 = limit85.IsOn, NotifyWorkerOffline = offline.IsOn,
                PauseNotifications = paused.IsOn
            };
            bool startupChanged = candidate.StartWithWindows != model.Settings.StartWithWindows;
            if (startupChanged) ConfigureStartup(candidate.StartWithWindows);
            try
            {
                await model.UpdateSettingsAsync(current => candidate with
                {
                    PillX = current.PillX, PillY = current.PillY, MainWindow = current.MainWindow,
                    CanvasPositions = current.CanvasPositions, CanvasShowFinished = current.CanvasShowFinished,
                    CanvasLegendCollapsed = current.CanvasLegendCollapsed,
                    NotifiedLimit60Reset = current.NotifiedLimit60Reset, NotifiedLimit85Reset = current.NotifiedLimit85Reset,
                    PauseNotifications = paused.IsOn != settings.PauseNotifications ? paused.IsOn : current.PauseNotifications
                });
            }
            catch
            {
                if (startupChanged) ConfigureStartup(!candidate.StartWithWindows);
                throw;
            }
            ApplyTheme();
            if (settings.DataFolder != candidate.DataFolder)
            {
                if (currentPage == "Settings") ShowPage();
                return;
            }
            settingsStatus.Text = "Settings saved.";
        });

        string configPath = Path.Combine(settings.DataFolder, "config.json");
        string pricesPath = Path.Combine(settings.DataFolder, "prices.json");
        var host = Edit("Laptop B host", "worker");
        var hostStatus = Text("", "Caption");
        var configSave = ActionButton("Save B host", () => { });
        configSave.Click += async (_, _) => await RunAction(configSave, hostStatus, async () =>
        {
            if (string.IsNullOrWhiteSpace(host.Text)) throw new ArgumentException("Enter the worker hostname.");
            var config = await LocalJson.ReadAsync<JsonObject>(configPath) ?? new();
            config["b_host"] = host.Text.Trim();
            await SettingsStore.WriteTextAsync(configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            hostStatus.Text = "Worker host saved.";
        });

        var prices = Edit("Prices JSON", "");
        prices.AcceptsReturn = true;
        prices.TextWrapping = TextWrapping.Wrap;
        prices.MinHeight = 170;
        var priceStatus = Text("", "Caption");
        var priceButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var priceSave = ActionButton("Save prices", () => { });
        priceSave.Click += async (_, _) => await RunAction(priceSave, priceStatus, async () =>
        {
            ValidatePrices(prices.Text);
            await SettingsStore.WriteTextAsync(pricesPath, prices.Text);
            priceStatus.Text = "Prices saved.";
        });
        var revert = ActionButton("Revert", () => { }, "Revert prices to the saved file");
        revert.Click += async (_, _) => await RunAction(revert, priceStatus, ReadPrices);
        priceButtons.Children.Add(priceSave);
        priceButtons.Children.Add(revert);

        collectorMessage = Text("");
        var body = Stack(Text("Settings", "Title"),
            SettingsGroup("Appearance and refresh",
                SettingsRow("Theme", "Choose a light or dark theme, or follow Windows.", theme),
                SettingsRow("Reduce transparency", "Use solid window and card surfaces.", reduce),
                SettingsRow("Refraction", "Bend the backdrop at glass edges where supported.", refract),
                SettingsRow("Canvas size by", "Use total tokens or elapsed time for node diameter.", canvasSize),
                SettingsRow("Refresh interval", "Seconds between automatic refreshes.", interval),
                SettingsRow("Start with Windows", "Start HQ Live in the tray when you sign in.", start)),
            SettingsGroup("Folders",
                SettingsRow("Data folder", "Collector data and run history.", data),
                SettingsRow("Hub folder", "Project and office data.", hub),
                SettingsRow("Open data folder", "Browse the collector files in Explorer.",
                    ActionButton("Open folder", () => OpenExplorer(model.Settings.DataFolder), "Open data folder"))),
            SettingsGroup("Notifications",
                SettingsRow("Agent finished", "Notify when a run completes.", finished),
                SettingsRow("Agent failed", "Notify when a run fails.", failed),
                SettingsRow("5-hour limit reaches 60%", "Show the Codex handoff reminder.", limit60),
                SettingsRow("5-hour limit reaches 85%", "Warn when the limit is close.", limit85),
                SettingsRow("Laptop B went offline", "Notify when the worker disconnects.", offline),
                SettingsRow("Pause notifications", "Temporarily silence all notifications.", paused)),
            save, settingsStatus,
            SettingsGroup("Collector configuration",
                SettingsRow("Laptop B host", "Hostname used to reach the worker.", Stack(host, configSave, hostStatus))),
            SettingsGroup("Token prices",
                SettingsRow("Prices JSON", "Edit the rates used for cost estimates.", Stack(prices, priceButtons, priceStatus))),
            Card(Stack(Text("Collector status", "Subtitle"), collectorMessage, Text(CollectorCommand),
                ActionButton("Copy start command", () => Copy(CollectorCommand)))));
        _ = RunAction(configSave, hostStatus, async () =>
        {
            var config = await LocalJson.ReadAsync<JsonObject>(configPath);
            host.Text = config?["b_host"]?.GetValue<string>() ?? "worker";
        });
        _ = RunAction(revert, priceStatus, ReadPrices);
        return Scroll(body, "Settings");

        async Task ReadPrices()
        {
            prices.Text = await ReadTextAsync(pricesPath);
            priceStatus.Text = prices.Text.Length == 0 ? "No prices file found." : "Saved prices loaded.";
        }
    }

    private void UpdateCollector()
    {
        if (collectorMessage is null) return;
        var snapshot = model.Snapshot;
        var beats = snapshot?.Heartbeats;
        var local = beats?.GetValueOrDefault("A");
        string state = local?.LastPass switch
        {
            null => snapshot is null ? "Collector data is unavailable." : "Collector heartbeat is unavailable.",
            { } time when model.Now - time > TimeSpan.FromSeconds(60) => $"Collector not running · A last seen {Formatters.Ago(time, model.Now)}",
            { } time => $"Collector active · A last seen {Formatters.Ago(time, model.Now)}"
        };
        if (currentPage == "Settings" && beats is not null)
        {
            foreach (var (machine, beat) in beats.OrderBy(item => item.Key))
            {
                state += $"\n{machine} · Last pass {FullTime(beat.LastPass) ?? "—"} · {beat.PassMs?.ToString("0.##") ?? "—"} ms" +
                    (beat.Version is { } version ? $" · v{version}" : "");
                if (beat.Sources.Count > 0)
                    state += "\n" + Join(beat.Sources.Select(item => $"{item.Key} {item.Value}").ToArray());
                foreach (var error in beat.Errors) state += $"\n{error}";
            }
        }
        collectorMessage.Text = state;
    }

    private Border SettingsRow(string label, string description, FrameworkElement control)
    {
        var layout = Columns(Star, GridLength.Auto, 14);
        var descriptionText = SingleLine(Secondary(description));
        ToolTipService.SetToolTip(descriptionText, description);
        var text = Stack(Text(label, "BodyStrong"), descriptionText);
        text.Spacing = 3;
        text.VerticalAlignment = VerticalAlignment.Center;
        layout.Children.Add(text);
        control.MaxWidth = 280;
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        layout.Children.Add(control);
        return new Border { Padding = new Thickness(16, 10, 16, 10), Child = layout };
    }

    private StackPanel SettingsGroup(string heading, params UIElement[] rows)
    {
        var list = Stack();
        list.Spacing = 0;
        foreach (var row in rows)
        {
            if (list.Children.Count > 0) list.Children.Add(Divider());
            list.Children.Add(row);
        }
        return Stack(Text(heading, "Subtitle"), Card(list, new Thickness(0)));
    }

    private static TextBox Edit(string label, string value) =>
        Numeric(Name(new TextBox { Text = value, Width = 280 }, label));

    private static ToggleSwitch Toggle(string label, bool value) =>
        Name(new ToggleSwitch { IsOn = value }, label);

    private static T Numeric<T>(T control) where T : DependencyObject
    {
        Typography.SetNumeralAlignment(control, FontNumeralAlignment.Tabular);
        return control;
    }

    private static async Task RunAction(Control control, TextBlock message, Func<Task> action)
    {
        control.IsEnabled = false;
        message.Text = "";
        try { await action(); }
        catch (Exception error) when (LiveViewModel.IsReadError(error) ||
            error is InvalidOperationException or System.Security.SecurityException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            message.Text = error.Message;
        }
        finally { control.IsEnabled = true; }
    }

    private static Task<string> ReadTextAsync(string path) =>
        File.Exists(path) ? File.ReadAllTextAsync(path) : Task.FromResult("");

    private static void ValidatePrices(string content)
    {
        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Prices JSON must contain a models array.");

        foreach (var entry in models.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("match", out var match) ||
                match.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(match.GetString()))
                throw new ArgumentException("Each price entry needs a non-empty match pattern.");
            foreach (string key in new[] { "input", "output", "cache_read", "cache_write", "cache_write_5m", "cache_write_1h" })
                if (entry.TryGetProperty(key, out var value) && (value.ValueKind != JsonValueKind.Number || value.GetDouble() < 0))
                    throw new ArgumentException($"{key} must be a non-negative number.");
        }
    }

    internal static string LocalFolder(string value)
    {
        string input = value.Trim();
        if (!Path.IsPathFullyQualified(input) || input.Length < 3 || input[1] != ':')
            throw new ArgumentException("Enter a full path on a local drive.");
        string full = Path.GetFullPath(input);
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
            throw new ArgumentException("Choose a folder on a local drive.");
        return full;
    }

    private static void ConfigureStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("HQLive", $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue("HQLive", throwOnMissingValue: false);
    }
}
