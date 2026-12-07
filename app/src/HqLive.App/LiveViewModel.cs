using CommunityToolkit.Mvvm.ComponentModel;
using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Windows.UI;

namespace HqLive.App;

[Flags]
internal enum LiveChanges
{
    None = 0, Snapshot = 1, Hub = 2, Prices = 4, Usage = 8, History = 16, Overview = 32, Recall = 64
}

internal sealed partial class LiveViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherQueue dispatcher;
    private readonly DispatcherQueueTimer refreshTimer;
    private readonly DispatcherQueueTimer debounceTimer;
    private readonly DispatcherQueueTimer tickTimer;
    private readonly SnapshotReader reader = new();
    private readonly HubReader hubReader = new();
    private readonly RecallReader recallReader = new();
    private readonly SettingsStore store = new();
    private readonly SemaphoreSlim settingsWrites = new(1);
    private readonly DateTimeOffset startedAt = DateTimeOffset.Now;
    private readonly Dictionary<string, DateTimeOffset> delivered = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly CancellationTokenSource lifetime = new();
    private ReadFrame frame = new();
    private string? page;
    private int pageVersion;
    private bool started;
    private bool refreshing;
    private bool pending;
    private bool disposed;
    public CanvasPrices? CanvasPrices { get; private set; }
    public RecallPaths RecallPaths { get; private set; } = RecallPaths.FromHubFolder(@"E:\HQ");
    public List<CanvasPosition> CanvasPositionHistory { get; } = [];

    [ObservableProperty] public partial AppSettings Settings { get; private set; }
    [ObservableProperty] public partial Snapshot? Snapshot { get; private set; }
    [ObservableProperty] public partial HubData? Hub { get; private set; }
    [ObservableProperty] public partial RecallData? Recall { get; private set; }
    [ObservableProperty] public partial SnapshotTotals? HistoryTotals { get; private set; }
    [ObservableProperty] public partial string? ReadError { get; private set; }
    [ObservableProperty] public partial DateTimeOffset Now { get; private set; }

    public event Action<LiveChanges>? Refreshed;
    public event Action? Ticked;
    public event Action<NotificationEvent>? Notification;
    public string HistoryPath => Path.Combine(Settings.DataFolder, "usage.sqlite");
    public int RunningCount => Snapshot?.Running.Count(run => run.Status == "running") ?? 0;
    public int WaitingCount => Snapshot?.Running.Count(run => run.Status == "waiting") ?? 0;
    public string ClaudeRemaining
    {
        get
        {
            var limits = Snapshot?.Limits?.Claude;
            var window = limits?.FiveHour;
            var stamp = window?.CapturedAt ?? limits?.AsOf;
            return stamp is { } captured && Now - captured <= TimeSpan.FromMinutes(5)
                && window?.RemainingAt(Now) is { } left ? $"{Formatters.Percent(left)} left" : "—";
        }
    }
    public string TrayText => $"{RunningCount} running · Claude 5h {ClaudeRemaining}";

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
        started = true;
        RestartMonitoring();
        tickTimer.Start();
        await RefreshAsync();
    }

    public void SetPage(string? value)
    {
        if (page == value) return;
        page = value;
        pageVersion++;
        frame = frame with { History = null };
        if (page is not ("Projects" or "Today"))
        {
            Hub = null;
            frame = frame with { Hub = null };
        }
        if (page != "Canvas")
        {
            CanvasPrices = null;
            frame = frame with { Prices = null };
        }
        if (page != "Projects")
        {
            HistoryTotals = null;
            frame = frame with { Usage = null };
        }
        if (page != "Recall")
        {
            Recall = null;
            frame = frame with { Recall = null };
        }
        if (started) _ = RefreshAsync();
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
            bool recallPathsChanged = newDataFolder || candidate.HubFolder != Settings.HubFolder ||
                candidate.RecallLedgerSummaryJson != Settings.RecallLedgerSummaryJson ||
                candidate.RecallLedgerCsv != Settings.RecallLedgerCsv ||
                candidate.RecallLedgerHtml != Settings.RecallLedgerHtml;
            bool monitoringChanged = recallPathsChanged ||
                candidate.RefreshIntervalSeconds != Settings.RefreshIntervalSeconds;
            string previousHubFolder = Settings.HubFolder;
            Settings = candidate;
            if (newDataFolder)
            {
                Snapshot = null;
                HistoryTotals = null;
                CanvasPrices = null;
                frame = frame with { Snapshot = null, Usage = null, Prices = null, History = null };
            }
            if (candidate.HubFolder != previousHubFolder)
            {
                Hub = null;
                frame = frame with { Hub = null };
            }
            if (recallPathsChanged)
            {
                Recall = null;
                frame = frame with { Recall = null };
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
        RecallPaths = RecallPaths.Resolve(Settings);
        var folders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        AddFiles(Settings.DataFolder, ["agents.json", "agents-A.json", "agents-B.json", "limits.json", "prices.json", "usage.sqlite", "usage.sqlite-wal", "config.json"]);
        AddFiles(Settings.HubFolder, ["dashboard-data.json", "office.json"]);
        foreach (string path in new[] { RecallPaths.SummaryJson, RecallPaths.Csv, RecallPaths.Html })
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir && Path.GetFileName(path) is { Length: > 0 } file)
                AddFiles(dir, [file]);
        }
        foreach (var (folder, names) in folders) Watch(folder, names.ToArray());
        refreshTimer.Stop();
        refreshTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(Settings.RefreshIntervalSeconds, 1, 3600));
        refreshTimer.Start();

        void AddFiles(string folder, IEnumerable<string> names)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            if (!folders.TryGetValue(folder, out var set))
                folders[folder] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names) set.Add(name);
        }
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
                var requestedPage = page;
                int requestedVersion = pageVersion;
                var previous = frame;
                var next = await Task.Run(() => ReadFrameAsync(settings, requestedPage, previous, lifetime.Token), lifetime.Token);
                if (disposed) return;
                if (settings.DataFolder != Settings.DataFolder || settings.HubFolder != Settings.HubFolder ||
                    settings.RecallLedgerSummaryJson != Settings.RecallLedgerSummaryJson ||
                    settings.RecallLedgerCsv != Settings.RecallLedgerCsv ||
                    settings.RecallLedgerHtml != Settings.RecallLedgerHtml ||
                    requestedVersion != pageVersion) continue;

                Now = DateTimeOffset.Now;
                frame = next;
                var changes = LiveChanges.None;
                if (!ReferenceEquals(previous.Snapshot, next.Snapshot)) changes |= LiveChanges.Snapshot;
                if (!ReferenceEquals(previous.Hub, next.Hub)) changes |= LiveChanges.Hub;
                if (!ReferenceEquals(previous.Recall, next.Recall)) changes |= LiveChanges.Recall;
                if (!ReferenceEquals(previous.Prices, next.Prices)) changes |= LiveChanges.Prices;
                if (!ReferenceEquals(previous.Usage, next.Usage)) changes |= LiveChanges.Usage;
                if (previous.History != next.History || (requestedPage == "Agents" && previous.Day != next.Day))
                    changes |= LiveChanges.History;
                if (previous.Day != next.Day || !OverviewMatches(previous.Snapshot?.Value, next.Snapshot?.Value))
                    changes |= LiveChanges.Overview;
                if (changes.HasFlag(LiveChanges.Snapshot) && next.Snapshot is { Error: null, Value: { } current })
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
                else if (changes.HasFlag(LiveChanges.Snapshot) && next.Snapshot?.Error is null)
                    Snapshot = null;

                Hub = next.Hub?.Value;
                Recall = next.Recall?.Value;
                if (next.Recall?.Value?.Paths is { } nextRecallPaths && nextRecallPaths != RecallPaths)
                    RestartMonitoring();
                CanvasPrices = next.Prices?.Value;
                HistoryTotals = next.Usage?.Value;
                string? error = next.Snapshot?.Error ?? next.Usage?.Error ?? next.Hub?.Value?.Errors.FirstOrDefault();
                if (ReadError != error) changes |= LiveChanges.Overview;
                ReadError = error;
                if (changes != LiveChanges.None) Refreshed?.Invoke(changes);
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

    private async Task<ReadFrame> ReadFrameAsync(AppSettings settings, string? requestedPage, ReadFrame previous,
        CancellationToken cancellation)
    {
        string folder = settings.DataFolder;
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        var merged = Version(folder, "agents.json");
        var snapshotStamp = new InputVersion(merged, merged.Length < 0 ? (Version(folder, "agents-A.json") is { Length: >= 0 } fromA ? fromA : Version(folder, "agents-B.json")) : null);
        var snapshot = await ReadAsync(previous.Snapshot, snapshotStamp,
            () => reader.ReadAsync(folder, cancellation), "Snapshot");

        ReadPart<HubData>? hub = null;
        if (requestedPage is "Projects" or "Today")
        {
            var hubStamp = new InputVersion(Version(settings.HubFolder, "dashboard-data.json"),
                Version(settings.HubFolder, "office.json"));
            hub = await ReadAsync(previous.Hub, hubStamp,
                async () => await hubReader.ReadAsync(settings.HubFolder, cancellation), "Hub");
        }

        ReadPart<RecallData>? recall = null;
        if (requestedPage == "Recall")
        {
            var recallPaths = RecallPaths.Resolve(settings);
            var recallStamp = new InputVersion(
                VersionPath(recallPaths.SummaryJson),
                VersionPath(recallPaths.Csv),
                Tertiary: VersionPath(recallPaths.Html));
            recall = await ReadAsync(previous.Recall, recallStamp,
                async () => await recallReader.ReadAsync(recallPaths, cancellation), "Recall");
        }

        ReadPart<CanvasPrices>? prices = null;
        if (requestedPage == "Canvas")
        {
            var pricesStamp = new InputVersion(Version(folder, "prices.json"));
            prices = await ReadAsync(previous.Prices, pricesStamp,
                () => LocalJson.ReadAsync<CanvasPrices>(pricesStamp.Primary.Path, cancellation), "Prices");
        }

        bool week = requestedPage == "Projects";
        bool needUsage = week || (requestedPage == "Overview" && snapshot.Value?.Totals?.Today is null);
        InputVersion? history = null;
        ReadPart<SnapshotTotals>? usage = null;
        if (needUsage || requestedPage == "Agents")
        {
            history = new InputVersion(Version(folder, "usage.sqlite"), Version(folder, "usage.sqlite-wal"));
            if (needUsage)
            {
                var usageStamp = history with { Day = today, IncludeWeek = week };
                var repository = new HistoryRepository(history.Primary.Path);
                usage = await ReadAsync(previous.Usage, usageStamp,
                    () => Task.FromResult(repository.Exists ? repository.Totals(today, includeWeek: week) : null), "History");
            }
        }

        return new(snapshot, hub, prices, usage, history, today, recall);
    }

    private static async Task<ReadPart<T>> ReadAsync<T>(ReadPart<T>? previous, InputVersion input,
        Func<Task<T?>> read, string name) where T : class
    {
        if (previous is { Error: null } && previous.Input == input &&
            previous.Value is not HubData { Errors.Count: > 0 } &&
            previous.Value is not RecallData { Errors.Count: > 0 }) return previous;
        try { return new(input, await read(), null); }
        catch (Exception error) when (IsReadError(error))
        {
            return new(input, previous?.Value, $"{name}: {error.Message}");
        }
    }

    private static FileVersion Version(string folder, string name) =>
        VersionPath(Path.Combine(folder, name));

    private static FileVersion VersionPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new("", default, -1);
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) return new(path, info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception error) when (IsReadError(error)) { } // The collector may be replacing the file.
        return new(path, default, -1);
    }

    private static bool OverviewMatches(Snapshot? previous, Snapshot? next)
    {
        if (ReferenceEquals(previous, next)) return true;
        if (previous is null || next is null || previous.Limits != next.Limits) return false;
        return previous.Machines.Count == next.Machines.Count &&
            previous.Machines.All(item => next.Machines.TryGetValue(item.Key, out var state) &&
                (item.Value.Online, item.Value.Stale, item.Value.OfflineSince, item.Value.CollectorOk) ==
                (state.Online, state.Stale, state.OfflineSince, state.CollectorOk)) &&
            SameRuns(previous.Running, next.Running) && SameRuns(previous.RecentFinished, next.RecentFinished) &&
            SameUsage(previous.Totals?.Today, next.Totals?.Today);

        static bool SameRuns(IReadOnlyList<Run> left, IReadOnlyList<Run> right) =>
            left.Count == right.Count && left.Zip(right).All(pair =>
                pair.First with { Children = [], Models = [] } == pair.Second with { Children = [], Models = [] } &&
                pair.First.Children.SequenceEqual(pair.Second.Children) && pair.First.Models.SequenceEqual(pair.Second.Models));

        static bool SameUsage(UsagePeriod? left, UsagePeriod? right)
        {
            if (left is null || right is null) return left == right;
            var bestLeft = left.ByProject.MaxBy(item => item.Total);
            var bestRight = right.ByProject.MaxBy(item => item.Total);
            return (bestLeft?.Project, bestLeft?.Total) == (bestRight?.Project, bestRight?.Total) &&
                left.ByTool.Count == right.ByTool.Count &&
                left.ByTool.All(item => right.ByTool.GetValueOrDefault(item.Key) == item.Value);
        }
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

    private sealed record FileVersion(string Path, DateTime WriteTime, long Length);
    private sealed record InputVersion(FileVersion Primary, FileVersion? Secondary = null,
        DateOnly? Day = null, bool IncludeWeek = false, FileVersion? Tertiary = null);
    private sealed record ReadPart<T>(InputVersion Input, T? Value, string? Error);
    private sealed record ReadFrame(ReadPart<Snapshot>? Snapshot = null, ReadPart<HubData>? Hub = null,
        ReadPart<CanvasPrices>? Prices = null, ReadPart<SnapshotTotals>? Usage = null,
        InputVersion? History = null, DateOnly Day = default, ReadPart<RecallData>? Recall = null);
}

internal sealed class RecallRowItem(RecallLedgerRow row) : ObservableObject
{
    private string age = "\u2014";
    private Brush? statusBrush;
    public RecallLedgerRow Row { get; } = row;
    public string Machine => string.IsNullOrWhiteSpace(Row.Machine) ? "\u2014" : Row.Machine;
    public string Source => string.IsNullOrWhiteSpace(Row.Source) ? "\u2014" : Row.Source;
    public string Path => string.IsNullOrWhiteSpace(Row.RelativePath) ? "\u2014" : Row.RelativePath;
    public string Step => Row.DisplayStep;
    public string AccessibleName => $"{Machine} {Source}, {Path}, {Step}, {Age}";
    public Brush? StatusBrush { get => statusBrush; set => SetProperty(ref statusBrush, value); }
    public string Age { get => age; private set => SetProperty(ref age, value); }
    public void Tick(DateTimeOffset now) => Age = Formatters.Ago(Row.StuckSince, now);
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
