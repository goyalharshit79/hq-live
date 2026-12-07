using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HqLive.Core;

public static class LocalJson
{
    public static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellation = default)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                return await JsonSerializer.DeserializeAsync<T>(stream, LiveJson.Options, cancellation);
            }
            catch (IOException) when (retry < 3)
            {
                await Task.Delay(40 * (retry + 1), cancellation);
            }
            catch (FileNotFoundException) { return default; }
            catch (DirectoryNotFoundException) { return default; }
        }
    }
}

public sealed class SnapshotReader
{
    public async Task<Snapshot?> ReadAsync(string folder, CancellationToken cancellation = default)
    {
        return await LocalJson.ReadAsync<Snapshot>(Path.Combine(folder, "agents.json"), cancellation)
            ?? await LocalJson.ReadAsync<Snapshot>(Path.Combine(folder, "agents-A.json"), cancellation)
            ?? await LocalJson.ReadAsync<Snapshot>(Path.Combine(folder, "agents-B.json"), cancellation);
    }
}

public sealed record HubProject(string? Name, string? Machine, HubProjectStatus? Status);
public sealed record HubProjectStatus(string? State, IReadOnlyList<string>? Next, IReadOnlyList<ProjectDeadline>? Due)
{
    public IReadOnlyList<string>? Blockers { get; init; }
}
public sealed record ProjectDeadline(string? Date, string? Text);
public sealed record DueItem(string? Date, string? Text, string? Project, string? Source, string? Url, int? Days);
public sealed record JiraItem(string? Key, string? Summary, string? Status, string? Due, string? Url);
public sealed record MeetingAction(string? Text, string? Source, string? Date, string? Url);
public sealed record MailItem([property: System.Text.Json.Serialization.JsonPropertyName("from")] string? Sender,
    string? Subject, string? Date, string? Url);
public sealed record WorkerJob(string? Name, string? Start, string? End, string? State, string? Url,
    [property: System.Text.Json.Serialization.JsonPropertyName("exitCode")] int? ExitCode);
public sealed record WorkerHub(bool? Online, string? Note, IReadOnlyList<WorkerJob>? Jobs);
public sealed record HubMachines(WorkerHub? B);
public sealed record OfficeData
{
    public string? Generated { get; init; }
    public IReadOnlyList<JiraItem> Jira { get; init; } = [];
    public IReadOnlyList<MeetingAction> Actions { get; init; } = [];
    public IReadOnlyList<MailItem> Mail { get; init; } = [];
}
public sealed record DashboardData
{
    public string? Generated { get; init; }
    public IReadOnlyList<HubProject> Projects { get; init; } = [];
    public IReadOnlyList<DueItem> Due { get; init; } = [];
    public OfficeData? Office { get; init; }
    public HubMachines? Machines { get; init; }
    public bool? WorkerOnline { get; init; }
}
public sealed record HubData(DashboardData? Dashboard, OfficeData? Office, IReadOnlyList<string> Errors);

public sealed class HubReader
{
    public async Task<HubData> ReadAsync(string folder, CancellationToken cancellation = default)
    {
        var dashboardRead = ReadPart<DashboardData>("dashboard-data.json");
        var officeRead = ReadPart<OfficeData>("office.json");
        await Task.WhenAll(dashboardRead, officeRead);
        var (dashboard, dashboardError) = await dashboardRead;
        var (office, officeError) = await officeRead;
        return new(dashboard, office ?? dashboard?.Office,
            new[] { dashboardError, officeError }.OfType<string>().ToArray());

        async Task<(T?, string?)> ReadPart<T>(string name)
        {
            try { return (await LocalJson.ReadAsync<T>(Path.Combine(folder, name), cancellation), null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return (default, $"{name}: {ex.Message}");
            }
        }
    }
}

public static class RecallCsvParser
{
    public static IReadOnlyList<RecallLedgerRow> Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        using var reader = new StringReader(content);
        return Parse(reader);
    }

    public static IReadOnlyList<RecallLedgerRow> Parse(TextReader reader)
    {
        using var records = ReadRecords(reader).GetEnumerator();
        if (!records.MoveNext()) return [];

        var header = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var headerRow = records.Current;
        for (int index = 0; index < headerRow.Count; index++)
        {
            string name = headerRow[index].Trim().TrimStart('\uFEFF');
            if (name.Length > 0 && !header.ContainsKey(name))
                header[name] = index;
        }
        if (header.Count == 0) return [];

        int machineCol = Column(header, "machine");
        int sourceCol = Column(header, "source");
        int pathCol = Column(header, "rel_path", "relative_path", "path", "file_path", "file");
        int onDiskCol = Column(header, "on_disk", "on_disk_state", "disk");
        int capturedCol = Column(header, "captured", "capture", "captured_state", "capture_state");
        int deliveredCol = Column(header, "delivered", "delivery", "delivered_state", "delivery_state");
        int indexedCol = Column(header, "indexed", "index", "indexed_state", "index_state");
        int stuckStepCol = Column(header, "stuck_step", "stuck_at");
        int stuckSinceCol = Column(header, "stuck_since");
        int overdueCol = Column(header, "overdue", "is_overdue");
        // The Recall ledger writes the overdue steps as a list (e.g. "delivered;indexed"); any entry means overdue.
        int overdueStepsCol = Column(header, "overdue_steps");

        var rows = new List<RecallLedgerRow>();
        while (records.MoveNext())
        {
            var cells = records.Current;
            string stuckSinceRaw = Cell(cells, stuckSinceCol);
            DateTimeOffset? stuckSince = stuckSinceRaw.Length > 0 &&
                DateTimeOffset.TryParse(stuckSinceRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : null;
            string overdueRaw = Cell(cells, overdueCol);
            bool overdue = overdueRaw.Equals("true", StringComparison.OrdinalIgnoreCase)
                || overdueRaw == "1"
                || overdueRaw.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || Cell(cells, overdueStepsCol).Trim().Length > 0;

            rows.Add(new RecallLedgerRow
            {
                Machine = Cell(cells, machineCol),
                Source = Cell(cells, sourceCol),
                RelativePath = Cell(cells, pathCol),
                OnDisk = Cell(cells, onDiskCol),
                Captured = Cell(cells, capturedCol),
                Delivered = Cell(cells, deliveredCol),
                Indexed = Cell(cells, indexedCol),
                StuckStep = Cell(cells, stuckStepCol),
                StuckSince = stuckSince,
                Overdue = overdue
            });
        }
        return rows;
    }

    private static int Column(Dictionary<string, int> header, params string[] names)
    {
        foreach (string name in names)
            if (header.TryGetValue(name, out int index)) return index;
        return -1;
    }

    private static string Cell(List<string> row, int index) =>
        index >= 0 && index < row.Count ? row[index].Trim() : "";

    private static IEnumerable<List<string>> ReadRecords(TextReader reader)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        bool fieldStarted = false;
        int ch;
        while ((ch = reader.Read()) != -1)
        {
            char c = (char)ch;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"' && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
                if (row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    yield return row;
                row = [];
            }
            else
            {
                field.Append(c);
                fieldStarted = true;
            }
        }
        if (fieldStarted || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                yield return row;
        }
    }
}

public static class RecallFilter
{
    public static IReadOnlyList<RecallLedgerRow> Apply(
        IEnumerable<RecallLedgerRow> rows,
        bool pendingOnly = true,
        string? machine = null,
        string? source = null) =>
        rows
            .Where(row => !pendingOnly || row.IsPending)
            .Where(row => string.IsNullOrWhiteSpace(machine) || row.Machine.Equals(machine, StringComparison.OrdinalIgnoreCase))
            .Where(row => string.IsNullOrWhiteSpace(source) || row.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
            .OrderBy(row => row.StuckSince is null ? 1 : 0)
            .ThenBy(row => row.StuckSince)
            .ThenBy(row => row.Machine, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

public sealed class RecallReader
{
    public Task<RecallSummary?> ReadSummaryAsync(string path, CancellationToken cancellation = default) =>
        LocalJson.ReadAsync<RecallSummary>(path, cancellation);

    public async Task<IReadOnlyList<RecallLedgerRow>> ReadCsvAsync(string path, CancellationToken cancellation = default)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string text = await reader.ReadToEndAsync(cancellation);
                return RecallCsvParser.Parse(text);
            }
            catch (IOException) when (retry < 3)
            {
                await Task.Delay(40 * (retry + 1), cancellation);
            }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
        }
    }

    public Task<RecallData> ReadAsync(string folder, CancellationToken cancellation = default) =>
        ReadAsync(RecallPaths.FromHubFolder(folder), cancellation);

    public async Task<RecallData> ReadAsync(RecallPaths paths, CancellationToken cancellation = default)
    {
        var summaryTask = ReadSummaryPart();
        var csvTask = ReadCsvPart();
        await Task.WhenAll(summaryTask, csvTask);
        var (summary, summaryError) = await summaryTask;
        var (rows, csvError) = await csvTask;
        bool htmlExists = false;
        try { htmlExists = !string.IsNullOrWhiteSpace(paths.Html) && File.Exists(paths.Html); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new RecallData(summary, rows, paths, htmlExists,
            new[] { summaryError, csvError }.OfType<string>().ToArray());

        async Task<(RecallSummary?, string?)> ReadSummaryPart()
        {
            try { return (await ReadSummaryAsync(paths.SummaryJson, cancellation), null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return (null, $"{Path.GetFileName(paths.SummaryJson)}: {ex.Message}");
            }
        }

        async Task<(IReadOnlyList<RecallLedgerRow>, string?)> ReadCsvPart()
        {
            try { return (await ReadCsvAsync(paths.Csv, cancellation), null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return ([], $"{Path.GetFileName(paths.Csv)}: {ex.Message}");
            }
        }
    }
}
