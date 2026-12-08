namespace HqLive.Core;

public sealed record CanvasTreeNode(Run Run, string? ParentId);

public static class CanvasTree
{
    public static readonly TimeSpan FinishedLifetime = TimeSpan.FromMinutes(30);

    public static IReadOnlyList<CanvasTreeNode> Assemble(Snapshot? snapshot, DateTimeOffset now, bool showFinished)
    {
        if (snapshot is null) return [];
        var runs = snapshot.Runs.Where(run => !string.IsNullOrEmpty(run.Id)).DistinctBy(run => run.Id)
            .ToDictionary(run => run.Id);
        var parents = new Dictionary<string, string>();
        foreach (var run in runs.Values)
            if (run.ParentId is { } parent && parent != run.Id && runs.ContainsKey(parent))
                parents.Add(run.Id, parent);
        foreach (var run in runs.Values)
            foreach (string child in run.Children)
                if (child != run.Id && runs.ContainsKey(child)) parents.TryAdd(child, run.Id);

        var children = parents.ToLookup(pair => pair.Value, pair => pair.Key);
        var visited = new HashSet<string>();
        var result = new List<CanvasTreeNode>();
        foreach (var active in runs.Values.Where(run => run.IsActive))
        {
            if (visited.Contains(active.Id)) continue;
            string root = active.Id;
            var ancestors = new HashSet<string> { root };
            while (parents.TryGetValue(root, out string? parent) && ancestors.Add(parent)) root = parent;
            var stack = new Stack<CanvasTreeNode>();
            stack.Push(new(runs[root], null));
            while (stack.TryPop(out var node))
            {
                if (!visited.Add(node.Run.Id)) continue;
                bool visible = node.Run.IsActive || (showFinished && node.Run.EndedAt is { } end && now - end < FinishedLifetime);
                if (visible) result.Add(node);
                foreach (string child in children[node.Run.Id].Reverse())
                    stack.Push(new(runs[child], visible ? node.Run.Id : null));
            }
        }
        return result;
    }
}

public sealed record CanvasHandoff(string From, string To, DateTimeOffset? LaunchedAt, DateTimeOffset? FinishedAt,
    long? DurationSeconds, string BriefLabel, string? Brief, string? Result, string? Model, Tokens Tokens)
{
    public static CanvasHandoff FromRuns(Run parent, Run child, DateTimeOffset now)
    {
        var end = child.EndedAt ?? (child.IsActive ? now : (DateTimeOffset?)null);
        long? duration = child.IsActive ? null : child.DurationSeconds;
        if (duration is null && child.StartedAt is { } start && end is { } finish)
            duration = Math.Max(0, (long)(finish - start).TotalSeconds);
        return new(parent.DisplayTitle, child.DisplayTitle, child.StartedAt, child.EndedAt, duration,
            parent.Tool == "job" && child.Tool == "opencode" ? "Command" : "Brief sent",
            Trim(child.TaskExcerpt, 2000), Trim(child.ReportExcerpt, 2000),
            child.Model ?? child.Models.LastOrDefault(), child.Tokens);
    }

    private static string? Trim(string? text, int limit) => text?.Length > limit
        ? text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] : text;
}
