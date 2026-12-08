using System.Globalization;
using HqLive.Core;
using Microsoft.Data.Sqlite;

namespace HqLive.Core.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly TemporaryFolder folder = new();
    private readonly HistoryRepository repository;
    private static readonly DateOnly Today = new(2026, 11, 25);

    public HistoryTests()
    {
        string path = folder.File("usage.sqlite");
        repository = new HistoryRepository(path);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE runs (id TEXT PRIMARY KEY, tool TEXT, kind TEXT, machine TEXT, status TEXT, status_detail TEXT,
              title TEXT, project TEXT, cwd TEXT, branch TEXT, model TEXT, effort TEXT, entrypoint TEXT,
              started_at TEXT, updated_at TEXT, ended_at TEXT, duration_s INTEGER,
              input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
              cost_usd REAL, cost_source TEXT, tool_calls INTEGER, parent_id TEXT,
              task_excerpt TEXT, report_excerpt TEXT, source_path TEXT);
            CREATE TABLE usage_daily (run_id TEXT, day TEXT, model TEXT, tool TEXT, machine TEXT, project TEXT,
              input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
              cost_usd REAL, PRIMARY KEY (run_id, day, model));
            CREATE INDEX runs_updated ON runs(updated_at);
            CREATE INDEX usage_day ON usage_daily(day);
            PRAGMA journal_mode=WAL;
            PRAGMA user_version=1;
            INSERT INTO runs (id,tool,kind,machine,status,title,project,model,updated_at,task_excerpt,total,cost_usd,parent_id)
            VALUES ('a','claude','session','local','done','Refactor loader','sample-app','opus',$today,'A 50%_ trial',1200,0.23,NULL),
                   ('b','codex','session','local','failed','Audit links','docs-site','gpt',$yesterday,'Sample link',200,NULL,NULL),
                   ('c','claude','subagent','local','done','Verify fixtures','sample-app','sonnet',$tomorrow,'Check fixtures',300,NULL,'a');
            INSERT INTO usage_daily (run_id,day,model,tool,machine,project,total,cost_usd)
            VALUES ('a','2026-11-25','opus','claude','local','sample-app',1200,0.23),
                   ('a','2026-11-19','opus','claude','local','sample-app',400,0.04),
                   ('c','2026-11-24','sonnet','claude','local','sample-app',300,NULL),
                   ('b','2026-11-25','gpt','codex','local','docs-site',200,NULL),
                   ('b','2026-11-18','gpt','codex','local','docs-site',10000,5.0),
                   ('b','2026-11-26','gpt','codex','local','docs-site',10000,5.0);
            """;
        command.Parameters.AddWithValue("$today", LocalTime(Today));
        command.Parameters.AddWithValue("$yesterday", LocalTime(Today.AddDays(-1)));
        command.Parameters.AddWithValue("$tomorrow", LocalTime(Today.AddDays(1)));
        command.ExecuteNonQuery();
    }

    [Fact]
    public void SearchSortsAndAppliesEachFilter()
    {
        Assert.True(repository.Exists);
        Assert.Equal(new[] { "c", "a", "b" }, repository.Search(new()).Select(run => run.Id));
        Assert.Equal("a", Assert.Single(repository.Search(new(Text: "LOADER", Tool: "CLAUDE", Machine: "local",
            Project: "sample-app", Status: "done", Model: "opus", From: Today, Through: Today))).Id);
        Assert.Equal("b", Assert.Single(repository.Search(new(Tool: "codex"))).Id);
        Assert.Equal("b", Assert.Single(repository.Search(new(Project: "docs-site"))).Id);
        Assert.Equal("b", Assert.Single(repository.Search(new(Status: "failed"))).Id);
        Assert.Equal("c", Assert.Single(repository.Search(new(Model: "sonnet"))).Id);
        Assert.Equal("b", Assert.Single(repository.Search(new(Through: Today.AddDays(-1)))).Id);
        Assert.Equal("c", Assert.Single(repository.Search(new(From: Today.AddDays(1)))).Id);
        Assert.Empty(repository.Search(new(Text: "' OR 1=1 --")));
        Assert.Empty(repository.Search(new(Text: "%missing")));
        Assert.Equal("a", Assert.Single(repository.Search(new(Text: "50%_"))).Id);
        Assert.Equal(3, repository.Facets().Count);
        Assert.Equal(new[] { "a", "c" }, repository.Related("a").Select(run => run.Id).Order());
    }

    [Fact]
    public void SearchPageBoundsResultsAndAppliesFiltersBeforePagination()
    {
        var first = repository.SearchPage(new(), 2);
        Assert.Equal(new[] { "c", "a" }, first.Runs.Select(run => run.Id));
        Assert.True(first.HasMore);

        var last = repository.SearchPage(new(), 2, 2);
        Assert.Equal("b", Assert.Single(last.Runs).Id);
        Assert.False(last.HasMore);
        Assert.Empty(repository.SearchPage(new(), 2, 4).Runs);

        var filtered = repository.SearchPage(new(Tool: "CLAUDE"), 1, 1);
        Assert.Equal("a", Assert.Single(filtered.Runs).Id);
        Assert.False(filtered.HasMore);
    }

    [Fact]
    public void TotalsCanSkipTheWeeklyWindow()
    {
        var totals = repository.Totals(Today, includeWeek: false);
        Assert.Equal(1200, Assert.IsType<UsagePeriod>(totals.Today).ByTool["claude"].Total);
        Assert.Null(totals.Last7d);
    }

    [Fact]
    public void TotalsUseDailyDeltasAndInclusiveSevenDays()
    {
        SnapshotTotals totals = repository.Totals(Today);
        var day = Assert.IsType<UsagePeriod>(totals.Today);
        var week = Assert.IsType<UsagePeriod>(totals.Last7d);
        Assert.Equal(1200, day.ByTool["claude"].Total);
        Assert.Equal(1900, week.ByTool["claude"].Total);
        var app = Assert.Single(week.ByProject.Where(item => item.Project == "sample-app"));
        Assert.Equal(1900, app.Total);
        Assert.Equal(0.27m, app.CostUsd);
        Assert.Equal(1600, app.ByModel!["opus"]);
        Assert.Equal(300, app.ByModel["sonnet"]);
        Assert.Equal(1600, Assert.Single(week.ByModel.Where(item => item.Model == "opus")).Total);
        Assert.Null(Assert.Single(week.ByModel.Where(item => item.Model == "gpt")).CostUsd);
        Assert.Equal(200, week.ByTool["codex"].Total);
    }

    [Fact]
    public void MissingRepositoryDoesNotCreateAFile()
    {
        string path = folder.File("missing.sqlite");
        var missing = new HistoryRepository(path);
        Assert.False(missing.Exists);
        Assert.Throws<SqliteException>(() => missing.Search(new()));
        Assert.False(File.Exists(path));
    }

    private static string LocalTime(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local)).ToString("O", CultureInfo.InvariantCulture);

    public void Dispose() => folder.Dispose();
}
