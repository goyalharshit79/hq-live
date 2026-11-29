using Microsoft.Data.Sqlite;

namespace HqLive.Core;

public sealed record RunFilter(string? Text = null, string? Tool = null, string? Machine = null,
    string? Project = null, string? Status = null, string? Model = null, DateOnly? From = null, DateOnly? Through = null);
public sealed record RunPage(IReadOnlyList<Run> Runs, bool HasMore);
public sealed record HistoryFacet(string Tool, string Machine, string Project, string Status, string Model);

public sealed class HistoryRepository(string path)
{
    private const string RunColumns = """
        id, tool, kind, machine, status, status_detail, title, project, cwd, branch, model, effort, entrypoint,
        started_at, updated_at, ended_at, duration_s, input, output, cache_read, cache_write, reasoning, total,
        cost_usd, cost_source, tool_calls, parent_id, task_excerpt, report_excerpt, source_path
        """;

    public bool Exists => File.Exists(path);

    public IReadOnlyList<Run> Search(RunFilter filter) => Search(filter, null, 0);

    public RunPage SearchPage(RunFilter filter, int limit, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfEqual(limit, int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var runs = Search(filter, limit + 1, offset);
        return runs.Count > limit ? new(runs.Take(limit).ToArray(), true) : new(runs, false);
    }

    private IReadOnlyList<Run> Search(RunFilter filter, int? limit, int offset)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var conditions = new List<string>();
        Match("tool", filter.Tool);
        Match("machine", filter.Machine);
        Match("project", filter.Project);
        Match("status", filter.Status);
        Match("model", filter.Model);
        Date(" >=", filter.From);
        Date(" <", filter.Through?.AddDays(1));
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            conditions.Add("""
                (title LIKE $text ESCAPE '\' OR id LIKE $text ESCAPE '\' OR project LIKE $text ESCAPE '\'
                 OR task_excerpt LIKE $text ESCAPE '\' OR report_excerpt LIKE $text ESCAPE '\'
                 OR cwd LIKE $text ESCAPE '\' OR model LIKE $text ESCAPE '\')
                """);
            command.Parameters.AddWithValue("$text", "%" + filter.Text.Trim().Replace("\\", "\\\\")
                .Replace("%", "\\%").Replace("_", "\\_") + "%");
        }

        string where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        command.CommandText = $"SELECT {RunColumns} FROM runs{where} ORDER BY julianday(updated_at) DESC, id";
        if (limit is int count)
        {
            command.CommandText += " LIMIT $limit OFFSET $offset";
            command.Parameters.AddWithValue("$limit", count);
            command.Parameters.AddWithValue("$offset", offset);
        }
        return ReadRuns(command);

        void Match(string column, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            conditions.Add($"{column} = ${column} COLLATE NOCASE");
            command.Parameters.AddWithValue("$" + column, value.Trim());
        }

        void Date(string comparison, DateOnly? value)
        {
            if (value is null) return;
            var local = value.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
            string parameter = "$date" + conditions.Count;
            conditions.Add($"julianday(updated_at){comparison} julianday({parameter})");
            command.Parameters.AddWithValue(parameter, new DateTimeOffset(local).ToString("O"));
        }
    }

    public IReadOnlyList<HistoryFacet> Facets()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT tool, machine, project, status, model FROM runs";
        using var reader = command.ExecuteReader();
        var result = new List<HistoryFacet>();
        while (reader.Read())
            result.Add(new(Text(reader, 0) ?? "", Text(reader, 1) ?? "", Text(reader, 2) ?? "",
                Text(reader, 3) ?? "", Text(reader, 4) ?? ""));
        return result;
    }

    public IReadOnlyList<Run> Related(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RunColumns} FROM runs WHERE id = $id OR parent_id = $id";
        command.Parameters.AddWithValue("$id", id);
        return ReadRuns(command);
    }

    public SnapshotTotals Totals(DateOnly today, bool includeWeek = true)
    {
        using var connection = Open();
        return new(ReadPeriod(today), includeWeek ? ReadPeriod(today.AddDays(-6)) : null);

        UsagePeriod ReadPeriod(DateOnly from)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COALESCE(project, ''), COALESCE(model, ''), COALESCE(tool, ''),
                       COALESCE(SUM(total), 0), SUM(cost_usd)
                FROM usage_daily
                WHERE day BETWEEN $from AND $to
                GROUP BY project, model, tool
                """;
            command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$to", today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            using var reader = command.ExecuteReader();
            var rows = new List<(string Project, string Model, string Tool, long Total, decimal? Cost)>();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), Money(reader, 4)));

            return new()
            {
                ByProject = rows.GroupBy(row => row.Project)
                    .Select(group => new ProjectUsage(group.Key, group.Sum(row => row.Total), SumCost(group.Select(row => row.Cost)),
                        group.GroupBy(row => row.Model).ToDictionary(model => model.Key, model => model.Sum(row => row.Total))))
                    .OrderByDescending(item => item.Total).ThenBy(item => item.Project).ToArray(),
                ByModel = rows.GroupBy(row => (row.Model, row.Tool))
                    .Select(group => new ModelUsage(group.Key.Model, group.Key.Tool, group.Sum(row => row.Total),
                        SumCost(group.Select(row => row.Cost))))
                    .OrderByDescending(item => item.Total).ThenBy(item => item.Model).ToArray(),
                ByTool = rows.GroupBy(row => row.Tool).ToDictionary(group => group.Key,
                    group => new UsageAmount(group.Sum(row => row.Total), SumCost(group.Select(row => row.Cost))))
            };
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static IReadOnlyList<Run> ReadRuns(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var result = new List<Run>();
        while (reader.Read())
        {
            string? model = Text(reader, 10);
            result.Add(new()
            {
                Id = reader.GetString(0), Tool = Text(reader, 1), Kind = Text(reader, 2),
                Machine = Text(reader, 3), Status = Text(reader, 4), StatusDetail = Text(reader, 5),
                Title = Text(reader, 6), Project = Text(reader, 7), Cwd = Text(reader, 8),
                Branch = Text(reader, 9), Model = model, Models = model is null ? [] : [model],
                Effort = Text(reader, 11), Entrypoint = Text(reader, 12),
                StartedAt = Time(reader, 13), UpdatedAt = Time(reader, 14), EndedAt = Time(reader, 15),
                DurationSeconds = reader.IsDBNull(16) ? null : reader.GetInt64(16),
                Tokens = new(Number(reader, 17), Number(reader, 18), Number(reader, 19),
                    Number(reader, 20), Number(reader, 21), Number(reader, 22)),
                CostUsd = Money(reader, 23), CostSource = Text(reader, 24), ToolCalls = Number(reader, 25),
                ParentId = Text(reader, 26), TaskExcerpt = Text(reader, 27), ReportExcerpt = Text(reader, 28),
                SourcePath = Text(reader, 29)
            });
        }
        return result;
    }

    private static string? Text(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long Number(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? 0 : reader.GetInt64(index);
    private static decimal? Money(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : (decimal)reader.GetDouble(index);
    private static DateTimeOffset? Time(SqliteDataReader reader, int index) =>
        DateTimeOffset.TryParse(Text(reader, index), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;

    private static decimal? SumCost(IEnumerable<decimal?> values)
    {
        decimal? total = null;
        foreach (decimal? value in values)
            if (value is decimal cost) total = (total ?? 0) + cost;
        return total;
    }
}
