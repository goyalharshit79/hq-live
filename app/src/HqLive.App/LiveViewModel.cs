using CommunityToolkit.Mvvm.ComponentModel;
using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Windows.UI;

namespace HqLive.App;

internal sealed partial class LiveViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherQueue dispatcher;
    private readonly DispatcherQueueTimer refreshTimer;
    private readonly DispatcherQueueTimer debounceTimer;
    private readonly DispatcherQueueTimer tickTimer;
    private readonly SnapshotReader reader = new();
    private readonly HubReader hubReader = new();
    private readonly SettingsStore store = new();
    private readonly SemaphoreSlim settingsWrites = new(1);
    private readonly DateTimeOffset startedAt = DateTimeOffset.Now;
    private readonly Dictionary<string, DateTimeOffset> delivered = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly CancellationTokenSource lifetime = new();
    private bool refreshing;
    private bool pending;
    private bool disposed;
    public CanvasPrices? CanvasPrices { get; private set; }
    public List<CanvasPosition> CanvasPositionHistory { get; } = [];

    [ObservableProperty] public partial AppSettings Settings { get; private set; }
    [ObservableProperty] public partial Snapshot? Snapshot { get; private set; }
    [ObservableProperty] public partial HubData? Hub { get; private set; }
    [ObservableProperty] public partial SnapshotTotals? HistoryTotals { get; private set; }
    [ObservableProperty] public partial string? ReadError { get; private set; }
    [ObservableProperty] public partial DateTimeOffset Now { get; private set; }

    public event Action? Refreshed;
    public event Action? Ticked;
    public event Action<NotificationEvent>? Notification;
    public string HistoryPath => Path.Combine(Settings.DataFolder, "usage.sqlite");
    public int RunningCount => Snapshot?.Running.Count(run => run.Status == "running") ?? 0;
    public int WaitingCount => Snapshot?.Running.Count(run => run.Status == "waiting") ?? 0;
    public string FiveHour => Formatters.Percent(Snapshot?.Limits?.Claude?.FiveHour?.UsedPct);
    public string TrayText => $"{RunningCount} running · 5-hour {FiveHour}";

    public LiveViewModel(DispatcherQueue dispatcher)
    {
        this.dispatcher = dispatcher;
        Settings = new AppSettings();
        Now = DateTimeOffset.Now;
        refreshTimer = dispatcher.CreateTimer();
        refreshTimer.Tick += (_, _) => _ = RefreshAsync();
        debounceTimer = dispatcher.CreateTimer();
        debounceTimer.Interval = TimeSpan.FromMilliseconds(500);
        debounceTimer.IsRepeating = false;
        debounceTimer.Tick += (_, _) => _ = RefreshAsync();
        tickTimer = dispatcher.CreateTimer();
        tickTimer.Interval = TimeSpan.FromSeconds(1);
        tickTimer.Tick += (_, _) =>
        {
            Now = DateTimeOffset.Now;
            Ticked?.Invoke();
        };
    }

    public async Task LoadSettingsAsync(string? dataOverride)
    {
        try { Settings = await store.LoadAsync(lifetime.Token); }
        catch (Exception error) when (IsReadError(error)) { ReadError = error.Message; }
        if (disposed) return;
        CanvasPositionHistory.AddRange((Settings.CanvasPositions ?? []).Take(200));
        if (dataOverride is not null) Settings = Settings with { DataFolder = dataOverride };
    }

    public async Task StartAsync()
    {
        RestartMonitoring();
        tickTimer.Start();
        await RefreshAsync();
    }

    public async Task UpdateSettingsAsync(Func<AppSettings, AppSettings> change, bool skipUnchanged = false)
    {
        await settingsWrites.WaitAsync(lifetime.Token);
        try
        {
            var candidate = change(Settings);
            if (skipUnchanged && candidate == Settings) return;
            await store.SaveAsync(candidate, lifetime.Token);
            bool newDataFolder = candidate.DataFolder != Settings.DataFolder;
            bool monitoringChanged = newDataFolder || candidate.HubFolder != Settings.HubFolder ||
                candidate.RefreshIntervalSeconds != Settings.RefreshIntervalSeconds;
            Settings = candidate;
            if (newDataFolder)
            {
                Snapshot = null;
                HistoryTotals = null;
            }
            if (monitoringChanged)
            {
                RestartMonitoring();
                _ = RefreshAsync();
            }
        }
        finally { settingsWrites.Release(); }
    }

    private void RestartMonitoring()
    {
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
        Watch(Settings.DataFolder, ["agents.json", "agents-A.json", "limits.json", "prices.json", "usage.sqlite", "usage.sqlite-wal"]);
        Watch(Settings.HubFolder, ["dashboard-data.json", "office.json"]);
        refreshTimer.Stop();
        refreshTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(Settings.RefreshIntervalSeconds, 1, 3600));
        refreshTimer.Start();
    }

    private void Watch(string folder, string[] names)
    {
        if (!Directory.Exists(folder)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            foreach (string name in names) watcher.Filters.Add(name);
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, _) => Schedule();
            watcher.EnableRaisingEvents = true;
            watchers.Add(watcher);
        }
        catch (Exception error) when (IsReadError(error) || error is ArgumentException)
        {
            watcher?.Dispose();
        }
        void Changed(object sender, FileSystemEventArgs args) => Schedule();
        void Schedule() => dispatcher.TryEnqueue(() =>
        {
            if (disposed) return;
            debounceTimer.Stop();
            debounceTimer.Start();
        });
    }

    private async Task RefreshAsync()
    {
        if (disposed) return;
        if (refreshing) { pending = true; return; }
        refreshing = true;
        try
        {
            do
            {
                pending = false;
                var settings = Settings;
                var frame = await Task.Run(() => ReadFrameAsync(settings, lifetime.Token), lifetime.Token);
                if (disposed) return;
                if (settings.DataFolder != Settings.DataFolder || settings.HubFolder != Settings.HubFolder)
                    continue;

                Now = DateTimeOffset.Now;
                if (frame.Snapshot is { } current)
                {
                    foreach (string key in delivered.Where(item => item.Value < Now).Select(item => item.Key).ToArray())
                        delivered.Remove(key);
                    var notifications = NotificationRules.Evaluate(Snapshot, current, Settings, startedAt, delivered.Keys.ToHashSet());
                    foreach (var item in notifications)
                    {
                        var expiry = item.Kind is NotificationKind.Limit60 or NotificationKind.Limit85
                            ? current.Limits?.Claude?.FiveHour?.ResetsAt : Now.AddDays(2);
                        delivered[item.Key] = expiry > Now ? expiry.Value : Now.AddDays(2);
                        Notification?.Invoke(item);
                    }
                    if (current.Limits?.Claude?.FiveHour?.ResetsAt is { } reset)
                        _ = RememberLimitNotificationsAsync(notifications, reset);
                    Snapshot = current;
                }
                else if (frame.SnapshotError is null)
                    Snapshot = null;

                Hub = frame.Hub;
                CanvasPrices = frame.Prices;
                HistoryTotals = frame.Totals;
                ReadError = frame.SnapshotError ?? frame.HistoryError ?? frame.Hub.Errors.FirstOrDefault();
                Refreshed?.Invoke();
            } while (pending);
        }
        catch (OperationCanceledException) when (disposed) { }
        finally { refreshing = false; }
    }

    private async Task RememberLimitNotificationsAsync(IReadOnlyList<NotificationEvent> notifications, DateTimeOffset reset)
    {
        bool threshold60 = notifications.Any(item => item.Kind == NotificationKind.Limit60);
        bool threshold85 = notifications.Any(item => item.Kind == NotificationKind.Limit85);
        if (!threshold60 && !threshold85) return;
        try
        {
            await UpdateSettingsAsync(settings => settings with
            {
                NotifiedLimit60Reset = threshold60 ? reset : settings.NotifiedLimit60Reset,
                NotifiedLimit85Reset = threshold85 ? reset : settings.NotifiedLimit85Reset
            });
        }
        catch (Exception error) when (IsReadError(error) || error is OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    private async Task<ReadFrame> ReadFrameAsync(AppSettings settings, CancellationToken cancellation)
    {
        var hubTask = hubReader.ReadAsync(settings.HubFolder, cancellation);
        Snapshot? snapshot = null;
        CanvasPrices? prices = null;
        SnapshotTotals? totals = null;
        string? snapshotError = null;
        string? historyError = null;
        try { snapshot = await reader.ReadAsync(settings.DataFolder, cancellation); }
        catch (Exception error) when (IsReadError(error)) { snapshotError = $"Snapshot: {error.Message}"; }
        try { prices = await LocalJson.ReadAsync<CanvasPrices>(Path.Combine(settings.DataFolder, "prices.json"), cancellation); }
        catch (Exception error) when (IsReadError(error)) { /* The canvas falls back to model names. */ }

        try
        {
            var history = new HistoryRepository(Path.Combine(settings.DataFolder, "usage.sqlite"));
            if (history.Exists) totals = history.Totals(DateOnly.FromDateTime(DateTime.Today));
        }
        catch (Exception error) when (IsReadError(error)) { historyError = $"History: {error.Message}"; }

        return new(snapshot, await hubTask, totals, prices, snapshotError, historyError);
    }

    internal static bool IsReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or SqliteException or ArgumentException;

    public void Dispose()
    {
        disposed = true;
        lifetime.Cancel();
        refreshTimer.Stop();
        debounceTimer.Stop();
        tickTimer.Stop();
        foreach (var watcher in watchers) watcher.Dispose();
    }

    private sealed record ReadFrame(Snapshot? Snapshot, HubData Hub, SnapshotTotals? Totals, CanvasPrices? Prices,
        string? SnapshotError, string? HistoryError);
}

internal sealed class RunRow(Run run, int depth) : ObservableObject
{
    private string elapsed = "";
    private Brush? statusBrush;
    public Run Run { get; } = run;
    public string Title => Run.DisplayTitle;
    public string Metadata => string.Join(" · ", new[] { Run.Project, Run.Model, Run.Machine }
        .Where(value => !string.IsNullOrWhiteSpace(value)));
    public string AccessibleName => $"{Title}, {Run.Tool}, {Metadata}, {Run.Status}";
    public string TokenCount => Formatters.Tokens(Run.Tokens.Total);
    public bool IsRunning => Run.Status == "running";
    public Visibility TreeVisibility => depth > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Thickness Indent => new(Math.Clamp(depth, 1, 5) * 24 - 12, 0, 0, 0);
    public string Glyph => Run.Tool switch
    {
        "claude" => "\uE8BD",
        "codex" => "\uE943",
        "opencode" => "\uE756",
        "job" => "\uE7C4",
        "orchestrator" => "\uE8B1",
        _ => "\uE8D4"
    };

    public Brush? StatusBrush { get => statusBrush; set => SetProperty(ref statusBrush, value); }
    public string Elapsed { get => elapsed; private set => SetProperty(ref elapsed, value); }
    public void Tick(DateTimeOffset now) => Elapsed = Formatters.RunRowDuration(Run, now);
}
