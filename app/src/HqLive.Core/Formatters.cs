using System.Globalization;

namespace HqLive.Core;

public static class Formatters
{
    public static string RunTitle(string? title, string id)
    {
        const string prefix = "Codex Companion Task:";
        string? display = title?.Trim();
        if (display?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            return display[prefix.Length..].Trim() is { Length: > 0 } cleaned ? cleaned : id;
        return string.IsNullOrWhiteSpace(title) ? id : title;
    }

    public static string MachineLabel(string? machine) =>
        string.IsNullOrWhiteSpace(machine) || machine.Equals("local", StringComparison.OrdinalIgnoreCase)
            ? "This device"
            : machine;

    public static string Tokens(long count)
    {
        decimal magnitude = Math.Abs((decimal)count);
        if (magnitude < 1000) return count.ToString(CultureInfo.InvariantCulture);
        if (magnitude < 999_950) return FormattableString.Invariant($"{count / 1000m:0.#}k");
        return FormattableString.Invariant($"{count / 1_000_000m:0.#}M");
    }

    public static string RunRowDuration(Run run, DateTimeOffset now)
    {
        if (run.Status == "waiting")
        {
            var since = run.IdleSince ?? run.UpdatedAt;
            return since is { } idle ? $"idle {Duration((long)(now - idle).TotalSeconds)}" : "idle";
        }
        return Duration(run.IsActive && run.StartedAt is { } start
            ? (long)(now - start).TotalSeconds : run.DurationSeconds);
    }

    public static string Duration(long? seconds)
    {
        if (seconds is null) return "—";
        long value = Math.Max(seconds.Value, 0);
        if (value >= 3600) return FormattableString.Invariant($"{value / 3600}h {value / 60 % 60:00}m");
        if (value >= 60) return FormattableString.Invariant($"{value / 60}m {value % 60:00}s");
        return FormattableString.Invariant($"{value}s");
    }

    public static string Ago(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is null) return "—";
        double seconds = Math.Max(0, (now - time.Value).TotalSeconds);
        if (seconds < 60) return FormattableString.Invariant($"{(long)seconds} s ago");
        if (seconds < 3600) return FormattableString.Invariant($"{(long)seconds / 60} min ago");
        if (seconds < 86400) return FormattableString.Invariant($"{(long)seconds / 3600} h ago");
        return FormattableString.Invariant($"{(long)seconds / 86400} d ago");
    }

    public static string Percent(double? value) => value is null ? "—" : FormattableString.Invariant($"{value:0.#}%");
    public static string Cost(decimal? value) => value is null ? "—" : FormattableString.Invariant($"${value:0.00}");
    public static string Clock(DateTimeOffset? value) => value?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) ?? "—";
}
