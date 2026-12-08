using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "HQLivePublic";

    private sealed record InstallManifest(string? TaskName, string? PythonExe);

    private static InstallManifest ReadInstallManifest()
    {
        string path = Path.Combine(AppSettings.DefaultAppDataFolder, "install.json");
        try
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string? task = doc.RootElement.TryGetProperty("task_name", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString() : null;
                    string? python = doc.RootElement.TryGetProperty("python_exe", out var p) && p.ValueKind == JsonValueKind.String
                        ? p.GetString() : null;
                    return new(task, python);
                }
            }
        }
        catch (Exception error) when (LiveViewModel.IsReadError(error)) { }
        return new(null, null);
    }

    private static string InstalledTaskName() =>
        ReadInstallManifest().TaskName is { Length: > 0 } task ? task : "HQLivePublic-Collector";

    private static string InstalledPythonExe()
    {
        if (ReadInstallManifest().PythonExe is { Length: > 0 } python) return python;
        string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
        return Path.Combine(localAppData, "Programs", "HQLivePublic", ".venv", "Scripts", "python.exe");
    }

    private string DiagnosticsCommand =>
        $"& \"{InstalledPythonExe()}\" -I -m hqlive doctor --data \"{model.ActiveDataFolder}\" --json";

    private UIElement CollectorSetup()
    {
        var icon = Glyph("\uE9D9", 24);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var headline = Text("No data yet", "Subtitle");
        headline.TextAlignment = TextAlignment.Center;
        var message = collectorMessage ?? Secondary("Collector data is unavailable.");
        message.TextAlignment = TextAlignment.Center;
        var guidance = Secondary("Run scripts\\install.ps1 from the repository to set up the local collector task, or restart the installed task below.");
        guidance.TextAlignment = TextAlignment.Center;
        var content = Stack(icon, headline, message, guidance);
        var status = Secondary("");
        status.TextAlignment = TextAlignment.Center;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var restart = Name(new Button { Content = "Restart collector task" }, "Restart collector task");
        restart.Click += async (_, _) => await RunAction(restart, status, () => RestartCollectorTaskAsync(status));
        var copy = Name(new Button { Content = "Copy doctor command" }, "Copy doctor command");
        copy.Click += (_, _) =>
        {
            Copy(DiagnosticsCommand);
            status.Text = "Doctor command copied.";
        };
        actions.Children.Add(restart);
        actions.Children.Add(copy);
        content.Children.Add(actions);
        content.Children.Add(status);
        if (model.ReadError is { } error) content.Children.Add(Secondary(error));
        return Card(content, new Thickness(24));
    }

    private static async Task RestartCollectorTaskAsync(TextBlock status)
    {
        string taskName = InstalledTaskName();
        using (var stop = StartProcess("schtasks.exe", ["/End", "/TN", taskName]))
        {
            await stop.WaitForExitAsync();
        }
        using var start = StartProcess("schtasks.exe", ["/Run", "/TN", taskName]);
        await start.WaitForExitAsync();
        status.Text = start.ExitCode == 0
            ? $"Collector task '{taskName}' restarted."
            : $"Could not start task '{taskName}' (exit {start.ExitCode}). Re-run scripts\\install.ps1.";
    }

    private static Process StartProcess(string fileName, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {fileName}.");
    }

    private UIElement BuildSettings()
    {
        var settings = model.Settings;
        var interval = Numeric(Name(new NumberBox
        {
            Value = settings.RefreshIntervalSeconds, Width = 140,
            Minimum = 1, Maximum = 3600, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        }, "Refresh interval in seconds"));
        var theme = Name(new ComboBox { ItemsSource = Enum.GetNames<AppTheme>(), SelectedIndex = (int)settings.Theme }, "Theme");
        var reduce = Toggle("Reduce transparency", settings.ReduceTransparency);
        var refract = Toggle("Refraction", settings.Refraction);
        var start = Toggle("Start with Windows", settings.StartWithWindows);
        var finished = Toggle("Agent finished", settings.NotifyFinished);
        var failed = Toggle("Agent failed", settings.NotifyFailed);
        var limit60 = Toggle("5-hour limit reaches 60%", settings.NotifyLimit60);
        var limit85 = Toggle("5-hour limit reaches 85%", settings.NotifyLimit85);
        var paused = Toggle("Pause notifications", settings.PauseNotifications);
        var canvasSize = Name(new ComboBox { ItemsSource = new[] { "Tokens", "Elapsed" },
            SelectedIndex = (int)settings.CanvasSizeBy }, "Canvas size by");
        var settingsStatus = Text("", "Caption");
        var save = ActionButton("Save settings", () => { });
        save.Click += async (_, _) => await RunAction(save, settingsStatus, async () =>
        {
            if (double.IsNaN(interval.Value) || interval.Value is < 1 or > 3600 || interval.Value != Math.Truncate(interval.Value))
                throw new ArgumentException("Enter a whole refresh interval between 1 and 3600 seconds.");
            var candidate = model.Settings with
            {
                RefreshIntervalSeconds = (int)interval.Value,
                Theme = (AppTheme)Math.Max(0, theme.SelectedIndex),
                ReduceTransparency = reduce.IsOn, Refraction = refract.IsOn,
                CanvasSizeBy = (CanvasSizeBy)Math.Max(0, canvasSize.SelectedIndex),
                StartWithWindows = start.IsOn, NotifyFinished = finished.IsOn, NotifyFailed = failed.IsOn,
                NotifyLimit60 = limit60.IsOn, NotifyLimit85 = limit85.IsOn,
                PauseNotifications = paused.IsOn
            };
            bool startupChanged = candidate.StartWithWindows != model.Settings.StartWithWindows;
            if (startupChanged) ConfigureStartup(candidate.StartWithWindows);
            try
            {
                await model.UpdateSettingsAsync(current => candidate with
                {
                    DataFolder = current.DataFolder,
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
            settingsStatus.Text = "Settings saved.";
        });

        string pricesPath = Path.Combine(model.ActiveDataFolder, "prices.json");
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

        var collectorActionStatus = Secondary("");
        var collectorButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var restartTask = ActionButton("Restart collector task", () => { });
        restartTask.Click += async (_, _) => await RunAction(restartTask, collectorActionStatus, () => RestartCollectorTaskAsync(collectorActionStatus));
        var runDoctor = ActionButton("Run diagnostics", () => { });
        runDoctor.Click += async (_, _) => await RunAction(runDoctor, collectorActionStatus, async () =>
        {
            string python = InstalledPythonExe();
            if (!File.Exists(python))
                throw new FileNotFoundException($"Installed collector venv not found at {python}. Run scripts\\install.ps1 first.");
            using var process = StartProcess(python, ["-I", "-m", "hqlive", "doctor", "--data", model.ActiveDataFolder]);
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            collectorActionStatus.Text = string.IsNullOrWhiteSpace(output)
                ? $"Doctor exited with code {process.ExitCode}."
                : output.Trim();
        });
        var copyDoctor = ActionButton("Copy doctor command", () =>
        {
            Copy(DiagnosticsCommand);
            collectorActionStatus.Text = "Doctor command copied.";
        });
        collectorButtons.Children.Add(restartTask);
        collectorButtons.Children.Add(runDoctor);
        collectorButtons.Children.Add(copyDoctor);

        collectorMessage = Text("");
        var activeFolderValue = Selectable(model.ActiveDataFolder, mono: true);
        var moveHint = Secondary(model.HasDataFolderOverride
            ? $"Temporary --data override active (saved default remains {settings.DataFolder}). To move both the app and collector task, run: scripts\\install.ps1 -DataDir \"<path>\"."
            : "To change the data folder for both the app and collector task, run: scripts\\install.ps1 -DataDir \"<path>\". Launch with --data \"<path>\" for temporary diagnostics.");
        var body = Stack(Text("Settings", "Title"),
            SettingsGroup("Appearance and refresh",
                SettingsRow("Theme", "Choose a light or dark theme, or follow Windows.", theme),
                SettingsRow("Reduce transparency", "Use solid window and card surfaces.", reduce),
                SettingsRow("Refraction", "Bend the backdrop at glass edges where supported.", refract),
                SettingsRow("Canvas size by", "Use total tokens or elapsed time for node diameter.", canvasSize),
                SettingsRow("Refresh interval", "Seconds between automatic refreshes.", interval),
                SettingsRow("Start with Windows", "Start HQ Live in the tray when you sign in.", start)),
            SettingsGroup("Data folder",
                SettingsRow("Active data folder", "Collector snapshot, config, and SQLite history.",
                    Stack(activeFolderValue, ActionButton("Open folder", () => OpenExplorer(model.ActiveDataFolder), "Open data folder")))),
            moveHint,
            SettingsGroup("Notifications",
                SettingsRow("Agent finished", "Notify when a run completes.", finished),
                SettingsRow("Agent failed", "Notify when a run fails.", failed),
                SettingsRow("5-hour limit reaches 60%", "Notify when 5-hour Claude usage reaches 60%.", limit60),
                SettingsRow("5-hour limit reaches 85%", "Warn when 5-hour Claude usage reaches 85%.", limit85),
                SettingsRow("Pause notifications", "Temporarily silence all notifications.", paused)),
            save, settingsStatus,
            SettingsGroup("Token prices",
                SettingsRow("Prices JSON", "Edit the rates used for cost estimates.", Stack(prices, priceButtons, priceStatus))),
            Card(Stack(Text("Collector status", "Subtitle"), collectorMessage,
                Selectable(DiagnosticsCommand, mono: true), collectorButtons, collectorActionStatus)));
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
        var local = beats?.GetValueOrDefault("local");
        string state = local?.LastPass switch
        {
            null => snapshot is null ? "Collector data is unavailable." : "Collector heartbeat is unavailable.",
            { } time when model.Now - time > TimeSpan.FromSeconds(60) => $"Collector not running · This device last seen {Formatters.Ago(time, model.Now)}",
            { } time => $"Collector active · This device last seen {Formatters.Ago(time, model.Now)}"
        };
        if (currentPage == "Settings" && local is not null)
        {
            state += $"\nThis device · Last pass {FullTime(local.LastPass) ?? "—"} · {local.PassMs?.ToString("0.##") ?? "—"} ms" +
                (local.Version is { } version ? $" · v{version}" : "");
            if (local.Sources.Count > 0)
                state += "\n" + Join(local.Sources.Select(item => $"{item.Key} {item.Value}").ToArray());
            foreach (var error in local.Errors) state += $"\n{error}";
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
        if (enabled) key.SetValue(StartupValueName, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(StartupValueName, throwOnMissingValue: false);
    }
}
