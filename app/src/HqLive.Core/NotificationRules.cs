namespace HqLive.Core;

public enum NotificationKind { Finished, Failed, Limit60, Limit85, WorkerOffline }
public sealed record NotificationEvent(NotificationKind Kind, string Key, string Title, string Body);

public static class NotificationRules
{
    public static IReadOnlyList<NotificationEvent> Evaluate(Snapshot? previous, Snapshot current,
        AppSettings settings, DateTimeOffset appStartedAt, IReadOnlySet<string>? delivered = null)
    {
        if (previous is null || settings.PauseNotifications) return [];
        if (previous.GeneratedAt is { } before && current.GeneratedAt is { } after && after <= before) return [];

        var events = new List<NotificationEvent>();
        var active = previous.Running.Where(run => run.IsActive).Select(run => run.Id).ToHashSet();
        foreach (Run run in current.RecentFinished)
        {
            var completed = run.EndedAt ?? run.UpdatedAt;
            if (!active.Contains(run.Id) || completed is null || completed < appStartedAt) continue;

            if (run.Status == "done" && settings.NotifyFinished)
                Add(NotificationKind.Finished, $"{run.Id}/{completed:O}", "Agent finished", run.DisplayTitle);
            if (run.Status == "failed" && settings.NotifyFailed)
                Add(NotificationKind.Failed, $"{run.Id}/{completed:O}", "Agent failed", run.DisplayTitle);
        }

        var oldWindow = previous.Limits?.Claude?.FiveHour;
        var newWindow = current.Limits?.Claude?.FiveHour;
        if (oldWindow?.UsedPct is double oldUsage && newWindow?.UsedPct is double newUsage &&
            newWindow.ResetsAt is { } reset && oldWindow.ResetsAt == reset)
        {
            if (settings.NotifyLimit60 && settings.NotifiedLimit60Reset != reset && oldUsage < 60 && newUsage >= 60)
                Add(NotificationKind.Limit60, reset.UtcDateTime.ToString("O"), "Claude reached 60%", "Codex takes over");
            if (settings.NotifyLimit85 && settings.NotifiedLimit85Reset != reset && oldUsage < 85 && newUsage >= 85)
                Add(NotificationKind.Limit85, reset.UtcDateTime.ToString("O"), "Claude reached 85%", "5-hour plan usage");
        }

        if (settings.NotifyWorkerOffline && previous.Machines.GetValueOrDefault("B")?.Online == true &&
            current.Machines.GetValueOrDefault("B") is { Online: false } worker)
        {
            Add(NotificationKind.WorkerOffline, $"{worker.OfflineSince ?? current.GeneratedAt:O}",
                "Laptop B is offline", $"Last seen {Formatters.Clock(worker.LastSeen)}");
        }
        return events;

        void Add(NotificationKind kind, string identity, string title, string body)
        {
            string key = $"{kind}/{identity}";
            if (delivered?.Contains(key) != true && events.All(item => item.Key != key))
                events.Add(new(kind, key, title, body));
        }
    }
}
