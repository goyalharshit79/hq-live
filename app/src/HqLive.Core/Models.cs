using System.Text.Json;
using System.Text.Json.Serialization;

namespace HqLive.Core;

public static class LiveJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed record Run
{
    public string Id { get; init; } = "";
    public string? Tool { get; init; }
    public string? Kind { get; init; }
    public string? Machine { get; init; }
    public string? Status { get; init; }
    public string? StatusDetail { get; init; }
    public string? Title { get; init; }
    public string? Project { get; init; }
    public string? Cwd { get; init; }
    public string? Branch { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<string> Models { get; init; } = [];
    public string? Effort { get; init; }
    public string? Entrypoint { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? IdleSince { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    [JsonPropertyName("duration_s")] public long? DurationSeconds { get; init; }
    public Tokens Tokens { get; init; } = new();
    public decimal? CostUsd { get; init; }
    public string? CostSource { get; init; }
    public long ToolCalls { get; init; }
    public string? ParentId { get; init; }
    public IReadOnlyList<string> Children { get; init; } = [];
    public string? TaskExcerpt { get; init; }
    public string? ReportExcerpt { get; init; }
    public string? SourcePath { get; init; }
    [JsonIgnore] public bool IsActive => Status is "running" or "waiting";
    [JsonIgnore] public string DisplayTitle => Formatters.RunTitle(Title, Id);
}

public sealed record Tokens(long Input = 0, long Output = 0, long CacheRead = 0, long CacheWrite = 0,
    long Reasoning = 0, long Total = 0);
public sealed record MachineStatus(bool? Online, DateTimeOffset? LastSeen, bool Stale,
    DateTimeOffset? OfflineSince, bool? CollectorOk);
public sealed record Heartbeat
{
    public DateTimeOffset? LastPass { get; init; }
    public double? PassMs { get; init; }
    public string? Version { get; init; }
    public IReadOnlyDictionary<string, string> Sources { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Errors { get; init; } = [];
    public int? SkippedZst { get; init; }
}
public sealed record LimitWindow(double? UsedPct, DateTimeOffset? ResetsAt, int? WindowMinutes,
    DateTimeOffset? CapturedAt = null, string? Source = null)
{
    public double? RemainingAt(DateTimeOffset now) =>
        UsedPct is >= 0 and <= 100 && !(ResetsAt <= now) ? 100 - UsedPct.Value : null;
}
public sealed record ClaudeLimits(LimitWindow? FiveHour, LimitWindow? SevenDay, DateTimeOffset? AsOf, string? Source);
public sealed record CodexLimits(LimitWindow? Primary, LimitWindow? Secondary, DateTimeOffset? AsOf, string? Machine,
    string? Source = null);
public sealed record Limits(ClaudeLimits? Claude, CodexLimits? Codex);
public sealed record UsageAmount(long Total, decimal? CostUsd);
public sealed record ProjectUsage(string Project, long Total, decimal? CostUsd, IReadOnlyDictionary<string, long>? ByModel);
public sealed record ModelUsage(string Model, string? Tool, long Total, decimal? CostUsd);
public sealed record UsagePeriod
{
    public IReadOnlyDictionary<string, UsageAmount> ByTool { get; init; } = new Dictionary<string, UsageAmount>();
    public IReadOnlyList<ProjectUsage> ByProject { get; init; } = [];
    public IReadOnlyList<ModelUsage> ByModel { get; init; } = [];
}
public sealed record SnapshotTotals(UsagePeriod? Today, [property: JsonPropertyName("last_7d")] UsagePeriod? Last7d);

public sealed record Snapshot
{
    public int Schema { get; init; }
    public DateTimeOffset? GeneratedAt { get; init; }
    public IReadOnlyDictionary<string, MachineStatus> Machines { get; init; } = new Dictionary<string, MachineStatus>();
    public IReadOnlyList<Run> Running { get; init; } = [];
    public IReadOnlyList<Run> RecentFinished { get; init; } = [];
    public SnapshotTotals? Totals { get; init; }
    public Limits? Limits { get; init; }
    public IReadOnlyDictionary<string, Heartbeat> Heartbeats { get; init; } = new Dictionary<string, Heartbeat>();
    [JsonIgnore] public IEnumerable<Run> Runs => Running.Concat(RecentFinished);
}
