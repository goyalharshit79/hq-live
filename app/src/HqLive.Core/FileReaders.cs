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
