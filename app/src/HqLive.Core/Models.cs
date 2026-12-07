using System.Globalization;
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

public sealed record RecallFlag
{
    public string? Rule { get; init; }
    public string? Severity { get; init; }
    public string? Machine { get; init; }
    public int? Count { get; init; }
    public string? Message { get; init; }

    [JsonIgnore]
    public bool IsRed => Severity?.Trim().ToLowerInvariant() is "red" or "error" or "critical";

    [JsonIgnore]
    public bool IsAmber => Severity?.Trim().ToLowerInvariant() is "amber" or "yellow" or "warning" or "warn";

    [JsonIgnore]
    public bool IsRedOrAmber => IsRed || IsAmber;
}

public sealed record RecallSourceCounts
{
    public int Files { get; init; }
    public IReadOnlyDictionary<string, int> OnDisk { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, int> Captured { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, int> Delivered { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, int> Indexed { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public int Overdue { get; init; }
}

public sealed record RecallLastSuccess
{
    public IReadOnlyDictionary<string, DateTimeOffset?> Capture { get; init; } = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, DateTimeOffset?> Ingest { get; init; } = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, DateTimeOffset?> Push { get; init; } = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
}

public sealed record RecallMachineSummary(
    string Machine,
    int TotalFiles,
    int DeliveredAcked,
    int DeliveredSent,
    int DeliveredLocal,
    int DeliveredPending,
    int Indexed,
    int IndexedBehind,
    int Overdue,
    DateTimeOffset? LastCapture,
    DateTimeOffset? LastPush,
    DateTimeOffset? LastIngest,
    IReadOnlyDictionary<string, RecallSourceCounts> Sources);

public sealed record RecallSummary
{
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(3);

    public string? Status { get; init; }
    public int Rows { get; init; }
    public bool? WorkerReachable { get; init; }
    public DateTimeOffset? GeneratedAt { get; init; }
    public int Version { get; init; }
    [JsonConverter(typeof(RecallFlagListConverter))]
    public IReadOnlyList<RecallFlag> Flags { get; init; } = [];
    [JsonConverter(typeof(RecallLastSuccessConverter))]
    public RecallLastSuccess? LastSuccess { get; init; }
    [JsonConverter(typeof(RecallCountsConverter))]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>> Counts { get; init; }
        = new Dictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>>(StringComparer.OrdinalIgnoreCase);

    public bool IsStaleAt(DateTimeOffset now) =>
        GeneratedAt is not { } generated || now - generated > StaleThreshold;

    public IReadOnlyList<RecallMachineSummary> MachineSummaries()
    {
        var ordered = new List<string> { "A", "B" };
        var extras = Counts.Keys
            .Concat(LastSuccess?.Capture.Keys ?? [])
            .Concat(LastSuccess?.Push.Keys ?? [])
            .Concat(LastSuccess?.Ingest.Keys ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key) && !ordered.Contains(key, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        ordered.AddRange(extras);
        return ordered.Select(AggregateMachine).ToArray();
    }

    private RecallMachineSummary AggregateMachine(string machine)
    {
        var sources = Counts.TryGetValue(machine, out var found)
            ? found
            : new Dictionary<string, RecallSourceCounts>(StringComparer.OrdinalIgnoreCase);

        int totalFiles = 0, acked = 0, sent = 0, local = 0, deliveryPending = 0;
        int indexed = 0, indexedBehind = 0, overdue = 0;

        foreach (var item in sources.Values)
        {
            totalFiles += item.Files;
            overdue += item.Overdue;

            if (item.Delivered.Count > 0)
            {
                int sourceAcked = 0, sourceSent = 0, sourceLocal = 0, sourceDone = 0, sourceOther = 0;
                foreach (var (key, count) in item.Delivered)
                {
                    switch (key.Trim().ToLowerInvariant())
                    {
                        case "acked" or "delivered":
                            sourceAcked += count;
                            sourceDone += count;
                            break;
                        case "local" or "n/a" or "na" or "not_applicable" or "skipped":
                            sourceLocal += count;
                            sourceDone += count;
                            break;
                        case "sent":
                            sourceSent += count;
                            sourceOther += count;
                            break;
                        default:
                            sourceOther += count;
                            break;
                    }
                }
                acked += sourceAcked;
                sent += sourceSent;
                local += sourceLocal;
                deliveryPending += Math.Max(sourceOther, Math.Max(0, item.Files - sourceDone));
            }

            if (item.Indexed.Count > 0)
            {
                int sourceIndexed = 0, sourceBehind = 0;
                foreach (var (key, count) in item.Indexed)
                {
                    if (key.Trim().ToLowerInvariant() is "indexed" or "current" or "ok")
                        sourceIndexed += count;
                    else
                        sourceBehind += count;
                }
                indexed += sourceIndexed;
                indexedBehind += Math.Max(sourceBehind, Math.Max(0, item.Files - sourceIndexed));
            }
        }

        return new RecallMachineSummary(
            machine,
            totalFiles,
            acked,
            sent,
            local,
            deliveryPending,
            indexed,
            indexedBehind,
            overdue,
            LastSuccess?.Capture.GetValueOrDefault(machine),
            LastSuccess?.Push.GetValueOrDefault(machine),
            LastSuccess?.Ingest.GetValueOrDefault(machine),
            sources);
    }
}

public sealed record RecallLedgerRow
{
    public string Machine { get; init; } = "";
    public string Source { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public string OnDisk { get; init; } = "";
    public string Captured { get; init; } = "";
    public string Delivered { get; init; } = "";
    public string Indexed { get; init; } = "";
    public string StuckStep { get; init; } = "";
    public DateTimeOffset? StuckSince { get; init; }
    public bool Overdue { get; init; }

    public bool IsFullyIndexed
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(StuckStep) && !IsClearToken(StuckStep))
                return false;
            if (!Indexed.Trim().Equals("indexed", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(Captured) &&
                Captured.Trim().ToLowerInvariant() is not ("current" or "captured" or "ok"))
                return false;
            if (!string.IsNullOrWhiteSpace(Delivered) &&
                Delivered.Trim().ToLowerInvariant() is not ("acked" or "delivered" or "local" or "n/a" or "na" or "not_applicable" or "skipped"))
                return false;
            return true;
        }
    }

    public bool IsPending => !IsFullyIndexed;

    public string DisplayStep
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(StuckStep) && !IsClearToken(StuckStep))
                return StuckStep.Trim();
            if (IsFullyIndexed)
                return "indexed";
            if (!string.IsNullOrWhiteSpace(Captured) &&
                Captured.Trim().ToLowerInvariant() is not ("current" or "captured" or "ok"))
                return $"capture ({Captured.Trim()})";
            if (!string.IsNullOrWhiteSpace(Delivered) &&
                Delivered.Trim().ToLowerInvariant() is not ("acked" or "delivered" or "local" or "n/a" or "na" or "not_applicable" or "skipped"))
                return $"delivery ({Delivered.Trim()})";
            return string.IsNullOrWhiteSpace(Indexed) ? "index" : $"index ({Indexed.Trim()})";
        }
    }

    private static bool IsClearToken(string value) =>
        value.Trim().ToLowerInvariant() is "none" or "ok" or "-" or "\u2014";
}

public sealed record RecallPaths(string SummaryJson, string Csv, string Html)
{
    public const string DefaultSummaryFile = "recall-ledger-summary.json";
    public const string DefaultCsvFile = "recall-ledger.csv";
    public const string DefaultHtmlFile = "recall-ledger.html";

    public static RecallPaths FromHubFolder(string hubFolder) => new(
        Path.Combine(hubFolder, DefaultSummaryFile),
        Path.Combine(hubFolder, DefaultCsvFile),
        Path.Combine(hubFolder, DefaultHtmlFile));

    public static RecallPaths Resolve(AppSettings settings, string? configJsonPath = null)
    {
        var configOverrides = ReadConfigOverrides(configJsonPath ?? Path.Combine(settings.DataFolder, "config.json"));
        return new(
            Pick(settings.RecallLedgerSummaryJson, configOverrides.SummaryJson, Path.Combine(settings.HubFolder, DefaultSummaryFile)),
            Pick(settings.RecallLedgerCsv, configOverrides.Csv, Path.Combine(settings.HubFolder, DefaultCsvFile)),
            Pick(settings.RecallLedgerHtml, configOverrides.Html, Path.Combine(settings.HubFolder, DefaultHtmlFile)));

        static string Pick(string? fromSettings, string? fromConfig, string fallback)
        {
            string raw = !string.IsNullOrWhiteSpace(fromSettings) ? fromSettings
                : !string.IsNullOrWhiteSpace(fromConfig) ? fromConfig
                : fallback;
            return Environment.ExpandEnvironmentVariables(raw.Trim());
        }
    }

    private static (string? SummaryJson, string? Csv, string? Html) ReadConfigOverrides(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
            return (
                ReadString(doc.RootElement, "recall_ledger_summary_json"),
                ReadString(doc.RootElement, "recall_ledger_csv"),
                ReadString(doc.RootElement, "recall_ledger_html"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return default;
        }

        static string? ReadString(JsonElement obj, string name)
        {
            foreach (var prop in obj.EnumerateObject())
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    return prop.Value.GetString();
            return null;
        }
    }
}

public sealed record RecallData(
    RecallSummary? Summary,
    IReadOnlyList<RecallLedgerRow> Rows,
    RecallPaths Paths,
    bool HtmlExists,
    IReadOnlyList<string> Errors)
{
    public bool HasReport => Summary is not null || Rows.Count > 0;
}

internal static class RecallJsonHelpers
{
    public static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public static string? GetStringProperty(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    public static int? GetIntProperty(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number : null;

    public static Dictionary<string, int> ReadIntMap(JsonElement obj, string name)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetPropertyIgnoreCase(obj, name, out var section) || section.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var prop in section.EnumerateObject())
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int count))
                map[prop.Name] = count;
        return map;
    }

    public static Dictionary<string, DateTimeOffset?> ReadTimeMap(JsonElement obj, string name)
    {
        var map = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetPropertyIgnoreCase(obj, name, out var section) || section.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var prop in section.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String &&
                prop.Value.GetString() is { Length: > 0 } raw &&
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                map[prop.Name] = parsed;
            else
                map[prop.Name] = null;
        }
        return map;
    }
}

public sealed class RecallFlagListConverter : JsonConverter<IReadOnlyList<RecallFlag>>
{
    public override bool HandleNull => true;

    public override IReadOnlyList<RecallFlag> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return [];
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            var flags = new List<RecallFlag>();
            foreach (var item in root.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    flags.Add(ParseFlag(item));
            return flags;
        }
        if (root.ValueKind == JsonValueKind.Object)
            return [ParseFlag(root)];
        return [];

        static RecallFlag ParseFlag(JsonElement element) => new()
        {
            Rule = RecallJsonHelpers.GetStringProperty(element, "rule"),
            Severity = RecallJsonHelpers.GetStringProperty(element, "severity"),
            Machine = RecallJsonHelpers.GetStringProperty(element, "machine"),
            Count = RecallJsonHelpers.GetIntProperty(element, "count"),
            Message = RecallJsonHelpers.GetStringProperty(element, "message")
        };
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<RecallFlag> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var flag in value)
            JsonSerializer.Serialize(writer, flag, options);
        writer.WriteEndArray();
    }
}

public sealed class RecallLastSuccessConverter : JsonConverter<RecallLastSuccess?>
{
    public override RecallLastSuccess? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        return new RecallLastSuccess
        {
            Capture = RecallJsonHelpers.ReadTimeMap(root, "capture"),
            Ingest = RecallJsonHelpers.ReadTimeMap(root, "ingest"),
            Push = RecallJsonHelpers.ReadTimeMap(root, "push")
        };
    }

    public override void Write(Utf8JsonWriter writer, RecallLastSuccess? value, JsonSerializerOptions options)
    {
        if (value is null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject();
        writer.WritePropertyName("capture");
        JsonSerializer.Serialize(writer, value.Capture, options);
        writer.WritePropertyName("ingest");
        JsonSerializer.Serialize(writer, value.Ingest, options);
        writer.WritePropertyName("push");
        JsonSerializer.Serialize(writer, value.Push, options);
        writer.WriteEndObject();
    }
}

public sealed class RecallCountsConverter : JsonConverter<IReadOnlyDictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>>>
{
    public override bool HandleNull => true;

    public override IReadOnlyDictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>> Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>>(StringComparer.OrdinalIgnoreCase);
        if (reader.TokenType == JsonTokenType.Null) return result;
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return result;

        foreach (var machineEntry in root.EnumerateObject())
        {
            if (machineEntry.Value.ValueKind != JsonValueKind.Object) continue;
            var sources = new Dictionary<string, RecallSourceCounts>(StringComparer.OrdinalIgnoreCase);
            foreach (var sourceEntry in machineEntry.Value.EnumerateObject())
            {
                if (sourceEntry.Value.ValueKind != JsonValueKind.Object) continue;
                int? files = RecallJsonHelpers.GetIntProperty(sourceEntry.Value, "files");
                if (files is null) continue;
                sources[sourceEntry.Name] = new RecallSourceCounts
                {
                    Files = files.Value,
                    OnDisk = RecallJsonHelpers.ReadIntMap(sourceEntry.Value, "on_disk"),
                    Captured = RecallJsonHelpers.ReadIntMap(sourceEntry.Value, "captured"),
                    Delivered = RecallJsonHelpers.ReadIntMap(sourceEntry.Value, "delivered"),
                    Indexed = RecallJsonHelpers.ReadIntMap(sourceEntry.Value, "indexed"),
                    Overdue = RecallJsonHelpers.GetIntProperty(sourceEntry.Value, "overdue") ?? 0
                };
            }
            result[machineEntry.Name] = sources;
        }
        return result;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, IReadOnlyDictionary<string, RecallSourceCounts>> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (machine, sources) in value)
        {
            writer.WritePropertyName(machine);
            writer.WriteStartObject();
            foreach (var (source, counts) in sources)
            {
                writer.WritePropertyName(source);
                JsonSerializer.Serialize(writer, counts, options);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
