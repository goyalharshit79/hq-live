using HqLive.Core;

namespace HqLive.Core.Tests;

public sealed class NotificationTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Start.AddHours(2);
    private static readonly AppSettings Settings = new();
    private static readonly Run Active = new() { Id = "codex:local:example", Title = "Verify fixtures", Status = "running" };
    private static readonly Run Waiting = new() { Id = "claude:local:example", Status = "waiting" };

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
        Assert.Empty(NotificationRules.Evaluate(previous, result, Settings with { PauseNotifications = true }, Start));
        Assert.Empty(NotificationRules.Evaluate(result, result, Settings, Start));
        Assert.Empty(NotificationRules.Evaluate(null, result, Settings, Start));
    }

    [Fact]
    public void LimitsFireOncePerThresholdPerResetWithNeutralCopy()
    {
        var first = NotificationRules.Evaluate(At(1, 41), At(2, 60), Settings, Start);
        var limit60 = Assert.Single(first);
        Assert.Equal(NotificationKind.Limit60, limit60.Kind);
        Assert.Equal("5-hour plan usage", limit60.Body);

        var second = NotificationRules.Evaluate(At(2, 60), At(3, 90), Settings, Start);
        var limit85 = Assert.Single(second);
        Assert.Equal(NotificationKind.Limit85, limit85.Kind);
        Assert.Equal("5-hour plan usage", limit85.Body);

        var delivered = first.Concat(second).Select(item => item.Key).ToHashSet();
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86), Settings, Start, delivered));
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86),
            Settings with { NotifiedLimit60Reset = Reset, NotifiedLimit85Reset = Reset }, Start));
        Assert.Empty(NotificationRules.Evaluate(At(4, 59), At(5, 86), Settings with { NotifyLimit60 = false, NotifyLimit85 = false }, Start));
        Assert.Empty(NotificationRules.Evaluate(At(5, 86), At(6, 59, reset: Reset.AddHours(5)), Settings, Start, delivered));
        Assert.Equal(2, NotificationRules.Evaluate(At(6, 59, reset: Reset.AddHours(5)),
            At(7, 86, reset: Reset.AddHours(5)), Settings, Start, delivered).Count);
    }

    private static Snapshot At(int minute, double usage, DateTimeOffset? reset = null) => new()
    {
        GeneratedAt = Start.AddMinutes(minute),
        Limits = new(new(new(usage, reset ?? Reset, null), null, Start.AddMinutes(minute), "statusline"), null),
        Machines = new Dictionary<string, MachineStatus>
        {
            ["local"] = new(true, Start, false, null, true)
        }
    };
}
