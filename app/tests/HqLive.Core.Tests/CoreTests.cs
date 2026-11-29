using System.Text.Json;
using HqLive.Core;

namespace HqLive.Core.Tests;

public sealed class CoreTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public void RemainingQuotaExpiresAtResetAndRejectsInvalidUsage()
    {
        var now = DateTimeOffset.Parse("2026-11-26T08:00:00Z");
        var window = new LimitWindow(79, now.AddMinutes(1), 300);
        Assert.Equal(21, window.RemainingAt(now));
        Assert.Null(window.RemainingAt(now.AddMinutes(1)));
        Assert.Equal(0, (window with { UsedPct = 100 }).RemainingAt(now));
        Assert.Null((window with { UsedPct = 101 }).RemainingAt(now));
        Assert.Equal(21, (window with { ResetsAt = null }).RemainingAt(now));
    }

    [Fact]
    public async Task SnapshotPrefersMergeAndFallsBackToMachineA()
    {
        using var folder = new TemporaryFolder();
        var reader = new SnapshotReader();
        Assert.Null(await reader.ReadAsync(folder.Path));
        File.Copy(Path.Combine(Fixtures, "sample-agents.json"), folder.File("agents-A.json"));
        var local = Assert.IsType<Snapshot>(await reader.ReadAsync(folder.Path));
        Assert.Equal(1, local.Schema);
        Assert.True(local.Machines["B"].Online);
        var parent = Assert.Single(local.Running.Where(run => run.Children.Count == 2));
        foreach (string id in parent.Children)
        {
            var child = Assert.Single(local.Running.Where(run => run.Id == id));
            Assert.Equal(parent.Id, child.ParentId);
        }
        Assert.Contains(local.Running, run => run.Status == "waiting");
        Assert.Contains(local.RecentFinished, run => run.Status == "failed");
        Assert.Equal(41, local.Limits?.Claude?.FiveHour?.UsedPct);
        Assert.Equal(10080, local.Limits?.Codex?.Secondary?.WindowMinutes);
        Assert.Equal(18_000, local.Totals?.Today?.ByProject.First().Total);
        Assert.Equal(24_400, local.Totals?.Last7d?.ByProject.First().Total);
        File.Copy(Path.Combine(Fixtures, "sample-agents-b-offline.json"), folder.File("agents.json"));
        var merged = Assert.IsType<Snapshot>(await reader.ReadAsync(folder.Path));
        Assert.False(merged.Machines["B"].Online);
        Assert.True(merged.Machines["B"].Stale);
        Assert.Contains(merged.Running, run => run.Machine == "B");
    }

    [Fact]
    public void SnapshotToleratesMissingAndUnknownFields()
    {
        const string payload = """
            {"schema":1,"unknown_future_field":true,"machines":{"A":{"online":true}},
             "running":[{"id":"job:A:sample","duration_s":4}],"heartbeats":{"A":{"pass_ms":38.25}},"limits":{"claude":{}}}
            """;
        var snapshot = Assert.IsType<Snapshot>(JsonSerializer.Deserialize<Snapshot>(payload, LiveJson.Options));
        var run = Assert.Single(snapshot.Running);
        Assert.Equal("job:A:sample", run.Id);
        Assert.Equal(4, run.DurationSeconds);
        Assert.Null(run.Effort);
        Assert.Empty(run.Models);
        Assert.Empty(run.Children);
        Assert.Empty(snapshot.RecentFinished);
        Assert.Empty(snapshot.Heartbeats["A"].Errors);
        Assert.Equal(38.25, snapshot.Heartbeats["A"].PassMs);
        Assert.Null(snapshot.Limits?.Claude?.FiveHour);
    }

    [Theory]
    [InlineData("waiting", ",\"idle_since\":\"2026-11-25T11:34:00+03:30\"", "idle 1h 56m")]
    [InlineData("waiting", "", "idle 2m 00s")]
    [InlineData("running", ",\"idle_since\":\"2026-11-25T08:04:00Z\"", "3h 00m")]
    [InlineData("done", "", "12s")]
    public void RunRowsUseIdleTimeOnlyForWaiting(string status, string idleField, string expected)
    {
        string payload = $$"""
            {"status":"{{status}}","updated_at":"2026-11-25T09:58:00Z",
             "started_at":"2026-11-25T07:00:00Z","duration_s":12{{idleField}}}
            """;
        var run = Assert.IsType<Run>(JsonSerializer.Deserialize<Run>(payload, LiveJson.Options));
        var now = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, Formatters.RunRowDuration(run, now));
    }

    [Fact]
    public void WaitingWithoutTimestampsDoesNotInventAnIdleDuration()
    {
        var run = new Run { Status = "waiting", StartedAt = DateTimeOffset.UnixEpoch, DurationSeconds = 20 };
        Assert.Equal("idle", Formatters.RunRowDuration(run, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void AppSourcesHaveUtf8BomAndNoMojibake()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HqLive.sln")))
            root = root.Parent;
        Assert.NotNull(root);

        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        var sources = Sources(root).ToArray();
        Assert.NotEmpty(sources);
        foreach (string path in sources)
        {
            byte[] bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan().StartsWith(utf8.Preamble), $"Missing UTF-8 BOM in {path}");
            string text = utf8.GetString(bytes.AsSpan(utf8.Preamble.Length));
            Assert.False(text.Contains('\u00C2'), $"Unexpected U+00C2 in {path}");
        }

        static IEnumerable<string> Sources(DirectoryInfo folder)
        {
            foreach (var file in folder.EnumerateFiles())
                if (file.Extension is ".cs" or ".xaml") yield return file.FullName;
            foreach (var child in folder.EnumerateDirectories())
            {
                if (child.Name is "bin" or "obj") continue;
                foreach (string path in Sources(child)) yield return path;
            }
        }
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1200, "1.2k")]
    [InlineData(3_400_000, "3.4M")]
    [InlineData(999_999, "1M")]
    [InlineData(-1200, "-1.2k")]
    public void TokensUseCompactInvariantNumbers(long value, string expected) =>
        Assert.Equal(expected, Formatters.Tokens(value));

    [Theory]
    [InlineData(3900, "1h 05m")]
    [InlineData(69, "1m 09s")]
    [InlineData(12, "12s")]
    [InlineData(null, "—")]
    public void DurationUsesUnitsAndPadsRemainder(int? seconds, string expected) =>
        Assert.Equal(expected, Formatters.Duration(seconds));

    [Fact]
    public void AgoUsesLocalTickAndHandlesClockSkew()
    {
        var now = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal("12 s ago", Formatters.Ago(now.AddSeconds(-12), now));
        Assert.Equal("2 min ago", Formatters.Ago(now.AddMinutes(-2), now));
        Assert.Equal("0 s ago", Formatters.Ago(now.AddSeconds(5), now));
        Assert.Equal("—", Formatters.Ago(null, now));
    }

    [Theory]
    [InlineData("Codex Companion Task: Fix overview", "Fix overview")]
    [InlineData("  codex companion task:   Fix overview  ", "Fix overview")]
    [InlineData("See Codex Companion Task: overview", "See Codex Companion Task: overview")]
    [InlineData("Codex Companion Task: ", "run-id")]
    [InlineData(null, "run-id")]
    public void RunDisplayTitleCleansPrefixWithoutChangingStoredTitle(string? title, string expected)
    {
        var run = new Run { Id = "run-id", Title = title };
        Assert.Equal(expected, run.DisplayTitle);
        Assert.Equal(title, run.Title);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("None.", false)]
    [InlineData(" none ", false)]
    [InlineData("None. Confirm with the team.", true)]
    [InlineData("Check route signage", true)]
    public void HubTextFiltersEmptyAndPlaceholderDueEntries(string? text, bool expected) =>
        Assert.Equal(expected, Formatters.HasHubText(text));

    [Theory]
    [InlineData("2026-11-25T14:20:45Z", "25 Nov, 19:50")]
    [InlineData("2026-11-25T19:50:45+05:30", "25 Nov, 19:50")]
    [InlineData("2026-11-24T22:20:00Z", "25 Nov, 03:50")]
    [InlineData("2026-11-25T19:50", "25 Nov, 19:50")]
    [InlineData("2026-11-25 19:50:45", "25 Nov, 19:50")]
    [InlineData("2026-11-25", "25 Nov")]
    [InlineData("Tomorrow", "Tomorrow")]
    [InlineData("None.", null)]
    public void HubDatesConvertOffsetsAndPreserveLocalTimes(string input, string? expected)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test local", TimeSpan.FromMinutes(330), "Test local", "Test local");
        Assert.Equal(expected, Formatters.HubDate(input, zone));
    }

    [Fact]
    public async Task SettingsRoundTrip()
    {
        using var folder = new TemporaryFolder();
        var store = new SettingsStore(folder.File("settings.json"));
        Assert.Equal(new AppSettings(), await store.LoadAsync());
        await File.WriteAllTextAsync(store.Path, "{\"refresh_interval_seconds\":23}");
        var old = await store.LoadAsync();
        Assert.Equal(23, old.RefreshIntervalSeconds);
        Assert.False(old.ReduceTransparency);
        Assert.True(old.Refraction);
        var options = new AppSettings
        {
            Theme = AppTheme.Dark, ReduceTransparency = true, Refraction = false,
            RefreshIntervalSeconds = 7, StartWithWindows = true,
            DataFolder = @"E:\Demo\worker", HubFolder = @"E:\Demo", NotifyFinished = false, NotifyFailed = false,
            NotifyLimit60 = false, NotifyLimit85 = false, NotifyWorkerOffline = false, PauseNotifications = true,
            PillX = -180, PillY = 175, NotifiedLimit85Reset = DateTimeOffset.UnixEpoch,
            MainWindow = new(-1600, 110, 1280, 860, true)
        };
        await store.SaveAsync(options);
        Assert.Equal(options, await store.LoadAsync());
        Assert.Contains("\"refresh_interval_seconds\"", await File.ReadAllTextAsync(store.Path));
        Assert.Equal("settings.json", Path.GetFileName(Assert.Single(Directory.GetFiles(folder.Path))));
    }

    [Fact]
    public async Task HubReadsRealShapesIncludingNestedStatusAndExitCode()
    {
        var hub = await new HubReader().ReadAsync(Fixtures);
        Assert.Empty(hub.Errors);
        var dashboard = Assert.IsType<DashboardData>(hub.Dashboard);
        var projectStatus = Assert.IsType<HubProjectStatus>(Assert.Single(dashboard.Projects).Status);
        Assert.Equal("Review the aisle map", Assert.Single(projectStatus.Next!));
        Assert.Equal("2026-11-26", Assert.Single(projectStatus.Due!).Date);
        Assert.Equal("Awaiting sign-off", Assert.Single(projectStatus.Blockers!));
        Assert.Equal("Library Atlas", Assert.Single(dashboard.Due).Project);
        var worker = Assert.IsType<WorkerHub>(dashboard.Machines?.B);
        Assert.True(worker.Online);
        Assert.Equal(1, Assert.Single(worker.Jobs!).ExitCode);
        var office = Assert.IsType<OfficeData>(hub.Office);
        Assert.Equal("LIB-10", Assert.Single(office.Jira).Key);
        Assert.Equal("Weekly inventory", Assert.Single(office.Actions).Source);
        Assert.Equal("Demo Supply Desk", Assert.Single(office.Mail).Sender);
    }

    [Fact]
    public async Task HubCanReadOneFileAndMissingOptionalFields()
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.File("dashboard-data.json"), """{"projects":[{"name":"Library Atlas"}],"office":{}}""");
        var hub = await new HubReader().ReadAsync(folder.Path);
        Assert.Empty(hub.Errors);
        Assert.Null(Assert.Single(hub.Dashboard!.Projects).Status);
        Assert.Empty(hub.Office!.Jira);
    }
}

internal sealed class TemporaryFolder : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hqlive-tests-");
    public string Path => directory.FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() => directory.Delete(recursive: true);
}
