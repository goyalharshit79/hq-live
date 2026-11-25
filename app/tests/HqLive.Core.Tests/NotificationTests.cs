using HqLive.Core;

namespace HqLive.Core.Tests;

public sealed class NotificationTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Start.AddHours(2);
    private static readonly AppSettings Settings = new();
    private static readonly Run Active = new() { Id = "codex:A:example", Title = "Verify inventory", Status = "running" };
    private static readonly Run Waiting = new() { Id = "claude:B:example", Status = "waiting" };

    [Fact]
    public void CompletionFailureAndCutoffUseTransitionAndCompletionTime()
    {
        var previous = At(1, 40) with { Running = [Active, Waiting] };
        var result = At(2, 40) with
        {
            RecentFinished =
            [
                Active with { Status = "done", EndedAt = Start.AddMinutes(2) },
                Waiting with { Status = "failed", UpdatedAt = Start.AddMinutes(2) },
                new() { Id = "unknown", Status = "done", EndedAt = Start.AddMinutes(2) }
            ]
        };
        var events = NotificationRules.Evaluate(previous, result, Settings, Start);
        Assert.Equal(new[] { NotificationKind.Finished, NotificationKind.Failed }, events.Select(item => item.Kind));
        Assert.Empty(NotificationRules.Evaluate(previous, result, Settings, Start.AddMinutes(3)));
        Assert.Empty(NotificationRules.Evaluate(previous, result, Settings with { NotifyFinished = false, NotifyFailed = false }, Start));
        Assert.Empty(NotificationRules.Evaluate(result, result, Settings, Start));
        Assert.Empty(NotificationRules.Evaluate(null, result, Settings, Start));
    }

    [Fact]
    public void LimitsFireOncePerThresholdPerResetDespiteRecrossing()
    {
        var first = NotificationRules.Evaluate(At(1, 41), At(2, 60), Settings, Start);
        Assert.Equal(NotificationKind.Limit60, Assert.Single(first).Kind);
        var second = NotificationRules.Evaluate(At(2, 60), At(3, 90), Settings, Start);
        Assert.Equal(NotificationKind.Limit85, Assert.Single(second).Kind);
        var delivered = first.Concat(second).Select(item => item.Key).ToHashSet();
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86), Settings, Start, delivered));
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86),
            Settings with { NotifiedLimit60Reset = Reset, NotifiedLimit85Reset = Reset }, Start));
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86), Settings with { NotifyLimit60 = false, NotifyLimit85 = false }, Start));
        Assert.Empty(NotificationRules.Evaluate(At(5, 86), At(6, 59, reset: Reset.AddHours(5)), Settings, Start, delivered));
        Assert.Equal(2, NotificationRules.Evaluate(At(6, 59, reset: Reset.AddHours(5)),
            At(7, 86, reset: Reset.AddHours(5)), Settings, Start, delivered).Count);
    }

    [Fact]
    public void WorkerOfflineRequiresAnOnlineToOfflineTransitionAndRespectsPause()
    {
        var before = At(1, 41);
        var offline = At(2, 91, online: false);
        var events = NotificationRules.Evaluate(before, offline, Settings, Start);
        Assert.Contains(events, item => item.Kind == NotificationKind.WorkerOffline);
        Assert.Empty(NotificationRules.Evaluate(before, offline, Settings with { PauseNotifications = true }, Start));
        Assert.DoesNotContain(NotificationRules.Evaluate(before, offline, Settings with { NotifyWorkerOffline = false }, Start),
            item => item.Kind == NotificationKind.WorkerOffline);
        Assert.Empty(NotificationRules.Evaluate(offline, At(3, 92, online: false), Settings, Start));
    }

    private static Snapshot At(int minute, double usage, bool online = true, DateTimeOffset? reset = null) => new()
    {
        GeneratedAt = Start.AddMinutes(minute),
        Limits = new(new(new(usage, reset ?? Reset, null), null, Start.AddMinutes(minute), "statusline"), null),
        Machines = new Dictionary<string, MachineStatus>
        {
            ["B"] = new(online, Start, !online, online ? null : Start.AddMinutes(2), online)
        }
    };
}
