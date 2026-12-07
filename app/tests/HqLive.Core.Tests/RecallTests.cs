using System.Text.Json;
using HqLive.Core;

namespace HqLive.Core.Tests;

public sealed class RecallTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public async Task SummaryParsesListFlagsSkipsNonFileCountsAndAggregatesMachines()
    {
        using var folder = new TemporaryFolder();
        string path = folder.File("recall-ledger-summary.json");
        await File.WriteAllTextAsync(path, """
            {
              "status": "amber",
              "rows": 1211,
              "worker_reachable": true,
              "generated_at": "2026-12-07T01:12:00+00:00",
              "version": 1,
              "flags": [
                {"rule": "rewrite", "severity": "amber", "machine": "", "count": 4, "message": "New since the last report: 4 rewrite"},
                {"rule": "overdue", "severity": "red", "machine": "A", "count": 2, "message": "2 files overdue"}
              ],
              "last_success": {
                "capture": {"A": "2026-12-07T01:00:00+00:00", "B": "2026-12-07T00:55:00+00:00"},
                "ingest": {"B": "2026-12-07T01:10:00+00:00"},
                "push": {"A": "2026-12-07T01:05:00+00:00"}
              },
              "counts": {
                "A": {
                  "claude": {"files": 330, "on_disk": {"present": 301, "gone": 29}, "captured": {"current": 329, "changed": 1}, "delivered": {"acked": 330}, "indexed": {"indexed": 330}, "overdue": 0},
                  "codex": {"files": 100, "on_disk": {"present": 100}, "captured": {"current": 98, "changed": 2}, "delivered": {"acked": 95, "pending": 5}, "indexed": {"indexed": 90, "behind": 10}, "overdue": 2},
                  "meta_without_files": {"note": "skip me"},
                  "raw_number": 42
                },
                "B": {
                  "claude": {"files": 200, "on_disk": {"present": 200}, "captured": {"current": 200}, "delivered": {"local": 200}, "indexed": {"indexed": 195, "behind": 5}, "overdue": 1}
                }
              }
            }
            """);

        var summary = Assert.IsType<RecallSummary>(await new RecallReader().ReadSummaryAsync(path));
        Assert.Equal("amber", summary.Status);
        Assert.Equal(1211, summary.Rows);
        Assert.True(summary.WorkerReachable);
        Assert.Equal(1, summary.Version);
        Assert.Equal(2, summary.Flags.Count);
        Assert.Equal("rewrite", summary.Flags[0].Rule);
        Assert.True(summary.Flags[0].IsAmber);
        Assert.True(summary.Flags[1].IsRed);

        Assert.Equal(2, summary.Counts["A"].Count);
        Assert.False(summary.Counts["A"].ContainsKey("meta_without_files"));
        Assert.False(summary.Counts["A"].ContainsKey("raw_number"));

        var machines = summary.MachineSummaries();
        var machineA = Assert.Single(machines, m => m.Machine == "A");
        Assert.Equal(430, machineA.TotalFiles);
        Assert.Equal(425, machineA.DeliveredAcked);
        Assert.Equal(5, machineA.DeliveredPending);
        Assert.Equal(420, machineA.Indexed);
        Assert.Equal(10, machineA.IndexedBehind);
        Assert.Equal(2, machineA.Overdue);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T01:00:00+00:00"), machineA.LastCapture);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T01:05:00+00:00"), machineA.LastPush);
        Assert.Null(machineA.LastIngest);

        var machineB = Assert.Single(machines, m => m.Machine == "B");
        Assert.Equal(200, machineB.TotalFiles);
        Assert.Equal(200, machineB.DeliveredLocal);
        Assert.Equal(0, machineB.DeliveredPending);
        Assert.Equal(195, machineB.Indexed);
        Assert.Equal(5, machineB.IndexedBehind);
        Assert.Equal(1, machineB.Overdue);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T01:10:00+00:00"), machineB.LastIngest);
    }

    [Fact]
    public void SummaryParsesSingleObjectFlag()
    {
        const string payload = """
            {
              "status": "red",
              "rows": 12,
              "generated_at": "2026-12-07T01:12:00+00:00",
              "flags": {"rule": "worker_down", "severity": "red", "machine": "B", "count": 1, "message": "Worker unreachable"}
            }
            """;
        var summary = Assert.IsType<RecallSummary>(JsonSerializer.Deserialize<RecallSummary>(payload, LiveJson.Options));
        var flag = Assert.Single(summary.Flags);
        Assert.Equal("worker_down", flag.Rule);
        Assert.Equal("red", flag.Severity);
        Assert.Equal("B", flag.Machine);
        Assert.Equal(1, flag.Count);
        Assert.Equal("Worker unreachable", flag.Message);
        Assert.True(flag.IsRed);
    }

    [Theory]
    [InlineData("""{"status":"green","rows":10,"flags":[]}""")]
    [InlineData("""{"status":"green","rows":10,"flags":null}""")]
    [InlineData("""{"status":"green","rows":10}""")]
    public void SummaryParsesEmptyNullAndMissingFlags(string payload)
    {
        var summary = Assert.IsType<RecallSummary>(JsonSerializer.Deserialize<RecallSummary>(payload, LiveJson.Options));
        Assert.Empty(summary.Flags);
        Assert.Equal("green", summary.Status);
    }

    [Fact]
    public async Task MissingRecallFilesReturnEmptyWithoutCrashing()
    {
        using var folder = new TemporaryFolder();
        var reader = new RecallReader();
        Assert.Null(await reader.ReadSummaryAsync(folder.File("recall-ledger-summary.json")));
        Assert.Empty(await reader.ReadCsvAsync(folder.File("recall-ledger.csv")));

        var data = await reader.ReadAsync(folder.Path);
        Assert.Null(data.Summary);
        Assert.Empty(data.Rows);
        Assert.False(data.HtmlExists);
        Assert.False(data.HasReport);
        Assert.Empty(data.Errors);
    }

    [Fact]
    public void SummaryStaleDetectionTriggersAfterThreeHours()
    {
        var generated = DateTimeOffset.Parse("2026-12-07T01:00:00+00:00");
        var summary = new RecallSummary { Status = "green", GeneratedAt = generated };

        Assert.False(summary.IsStaleAt(generated.AddHours(2).AddMinutes(59)));
        Assert.False(summary.IsStaleAt(generated.AddHours(3)));
        Assert.True(summary.IsStaleAt(generated.AddHours(3).AddSeconds(1)));
        Assert.True(summary.IsStaleAt(generated.AddHours(5)));
        Assert.True(new RecallSummary { Status = "green", GeneratedAt = null }.IsStaleAt(generated));
    }

    [Fact]
    public async Task CsvParsesSyntheticFixtureWithExtraColumnsAndQuotedPaths()
    {
        var rows = await new RecallReader().ReadCsvAsync(Path.Combine(Fixtures, "recall-ledger.csv"));
        Assert.Equal(5, rows.Count);

        var indexedA = rows[0];
        Assert.Equal("A", indexedA.Machine);
        Assert.Equal("claude", indexedA.Source);
        Assert.Equal("projects/hq/session-1.jsonl", indexedA.RelativePath);
        Assert.True(indexedA.IsFullyIndexed);
        Assert.False(indexedA.IsPending);

        var stuckCodex = rows[1];
        Assert.Equal("push", stuckCodex.StuckStep);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T00:15:00+00:00"), stuckCodex.StuckSince);
        Assert.True(stuckCodex.Overdue);
        Assert.True(stuckCodex.IsPending);

        var quoted = rows[3];
        Assert.Equal("projects/a, b/session-3.jsonl", quoted.RelativePath);
        Assert.True(quoted.IsPending);
        Assert.Equal("capture (changed)", quoted.DisplayStep);

        var localB = rows[4];
        Assert.True(localB.IsFullyIndexed);
        Assert.False(localB.IsPending);
    }

    [Fact]
    public void CsvToleratesExtraColumnsAndReorderedHeaders()
    {
        const string csv = """
            extra_first,stuck_since,source,relative_path,machine,indexed,stuck_step,extra_last
            foo,2026-12-07T02:00:00Z,codex,dir/file.jsonl,A,behind,ingest,bar,extra_cell_beyond_header
            """;
        var row = Assert.Single(RecallCsvParser.Parse(csv));
        Assert.Equal("A", row.Machine);
        Assert.Equal("codex", row.Source);
        Assert.Equal("dir/file.jsonl", row.RelativePath);
        Assert.Equal("behind", row.Indexed);
        Assert.Equal("ingest", row.StuckStep);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T02:00:00Z"), row.StuckSince);
        Assert.True(row.IsPending);
    }

    [Fact]
    public void CsvReadsTheRealLedgerHeaderAndOverdueSteps()
    {
        // Header exactly as the Recall ledger writes E:\HQ\recall-ledger.csv (2026-12-07).
        const string csv = """
            machine,source,root,path,stream,on_disk,size,mtime,captured,sequence,digest,observed_at,changed_since,delivered,acked_at,unacked_since,pending_manifests,indexed,index_sequence,diagnostics,loss_diagnostics,flags,stuck_step,stuck_since,overdue_steps,count
            A,claude,claude_projects,proj/s1.jsonl,stream:1,present,10,2026-12-07T01:00:00Z,current,4,d1,2026-12-07T01:00:00Z,,acked,2026-12-07T01:01:00Z,,0,indexed,4,0,0,,,,,1
            A,codex,codex_sessions,2026/12/07/r.jsonl,stream:2,present,20,2026-12-07T01:00:00Z,current,2,d2,2026-12-07T01:00:00Z,,pending,,2026-12-07T00:00:00Z,1,behind,1,0,0,,delivered,2026-12-07T00:00:00Z,delivered,1
            """;
        var rows = RecallCsvParser.Parse(csv);
        Assert.Equal(2, rows.Count);
        var done = rows.Single(r => r.Source == "claude");
        Assert.Equal("proj/s1.jsonl", done.RelativePath);
        Assert.Equal("indexed", done.Indexed);
        Assert.False(done.Overdue);
        var stuck = rows.Single(r => r.Source == "codex");
        Assert.Equal("behind", stuck.Indexed);
        Assert.Equal("delivered", stuck.StuckStep);
        Assert.True(stuck.Overdue);
        Assert.True(stuck.IsPending);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("machine,source,rel_path,on_disk,captured,delivered,indexed,stuck_step,stuck_since\n")]
    public void CsvHandlesEmptyAndHeaderOnlyFiles(string content)
    {
        Assert.Empty(RecallCsvParser.Parse(content));
    }

    [Fact]
    public async Task FilterSortsPendingByOldestStuckSinceAndAppliesMachineAndSourceFilters()
    {
        var rows = await new RecallReader().ReadCsvAsync(Path.Combine(Fixtures, "recall-ledger.csv"));

        var pending = RecallFilter.Apply(rows, pendingOnly: true);
        Assert.Equal(3, pending.Count);
        Assert.Equal("sessions/2026/12/07/rollout-1.jsonl", pending[0].RelativePath);
        Assert.Equal("projects/worker/session-2.jsonl", pending[1].RelativePath);
        Assert.Equal("projects/a, b/session-3.jsonl", pending[2].RelativePath);

        var allA = RecallFilter.Apply(rows, pendingOnly: false, machine: "A");
        Assert.Equal(3, allA.Count);

        var pendingClaude = RecallFilter.Apply(rows, pendingOnly: true, source: "claude");
        Assert.Equal(2, pendingClaude.Count);
        Assert.All(pendingClaude, item => Assert.Equal("claude", item.Source));
    }

    [Fact]
    public async Task RecallPathsFollowHubFolderConfigAndSettingsOverrides()
    {
        using var folder = new TemporaryFolder();
        var defaults = RecallPaths.Resolve(new AppSettings { HubFolder = @"E:\HQ", DataFolder = folder.Path });
        Assert.Equal(@"E:\HQ\recall-ledger-summary.json", defaults.SummaryJson);
        Assert.Equal(@"E:\HQ\recall-ledger.csv", defaults.Csv);
        Assert.Equal(@"E:\HQ\recall-ledger.html", defaults.Html);

        string configPath = folder.File("config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "recall_ledger_summary_json": "D:\\Custom\\summary.json",
              "recall_ledger_csv": "D:\\Custom\\ledger.csv",
              "recall_ledger_html": "D:\\Custom\\ledger.html"
            }
            """);
        var fromConfig = RecallPaths.Resolve(new AppSettings { HubFolder = @"E:\HQ", DataFolder = folder.Path });
        Assert.Equal(@"D:\Custom\summary.json", fromConfig.SummaryJson);
        Assert.Equal(@"D:\Custom\ledger.csv", fromConfig.Csv);
        Assert.Equal(@"D:\Custom\ledger.html", fromConfig.Html);

        var fromSettings = RecallPaths.Resolve(new AppSettings
        {
            HubFolder = @"E:\HQ",
            DataFolder = folder.Path,
            RecallLedgerSummaryJson = @"F:\Override\summary.json"
        });
        Assert.Equal(@"F:\Override\summary.json", fromSettings.SummaryJson);
        Assert.Equal(@"D:\Custom\ledger.csv", fromSettings.Csv);
    }
}
