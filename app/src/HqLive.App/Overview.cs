using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private UIElement BuildOverview()
    {
        liveRows.Clear();
        liveLabel = Text("", "BodyStrong");
        staleBadge = new Border
        {
            Background = Brush("EdgeBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 2),
            Child = Text("Stale", "Caption"), Visibility = Visibility.Collapsed
        };
        var liveHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        liveHeader.Children.Add(liveLabel);
        liveHeader.Children.Add(staleBadge);
        var body = Stack(Text("Overview", "Title"), liveHeader, MachineStrip());
        collectorMessage = Text("", "Caption");
        body.Children.Add(collectorMessage);
        if (model.ReadError is { } error) body.Children.Add(Text(error, "Caption"));

        if (model.Snapshot is not { } snapshot)
        {
            body.Children.Add(CollectorSetup());
            return Scroll(body, "Overview");
        }

        var today = snapshot.Totals?.Today ?? model.HistoryTotals?.Today;
        var activeTools = snapshot.Running.Where(run => run.Status == "running")
            .GroupBy(run => run.Tool ?? "Unknown").OrderByDescending(group => group.Count())
            .Select(group => $"{ToolName(group.Key)} {group.Count()}");
        var tokens = today?.ByTool.Values.Sum(value => value.Total);
        var cost = today?.ByTool.Values.Where(value => value.CostUsd.HasValue).Select(value => value.CostUsd!.Value).ToArray();
        var best = today?.ByProject.OrderByDescending(project => project.Total).FirstOrDefault();
        const double gap = 10;
        const double cardWidth = 205;
        var cards = new ResponsiveCards(width => width >= 5 * cardWidth + 4 * gap ? 5 :
            width >= 3 * cardWidth + 2 * gap ? 3 : 2, gap);
        var projectName = SingleLine(Text(best?.Project, "Subtitle"));
        if (best is not null) ToolTipService.SetToolTip(projectName, best.Project);
        Border[] summaries =
        [
            Card(Stack(Text("Running now", "BodyStrong"), Text(model.RunningCount.ToString(), "Title"),
                Secondary(string.Join(" · ", activeTools.DefaultIfEmpty("No active tools"))))),
            Card(Stack(Text("Tokens today", "BodyStrong"), Text(tokens is long total ? Formatters.Tokens(total) : "—", "Title"),
                Secondary(string.Join(" · ", new[] { "claude", "codex", "opencode" }.Select(tool =>
                    $"{ToolName(tool)} {Formatters.Tokens(today?.ByTool.GetValueOrDefault(tool)?.Total ?? 0)}"))),
                Secondary($"Cost estimate {Formatters.Cost(cost is { Length: > 0 } ? cost.Sum() : null)}"))),
            LimitCard("5-hour limit", snapshot.Limits?.Claude?.FiveHour, snapshot.Limits?.Codex?.Primary, true),
            LimitCard("Weekly limit", snapshot.Limits?.Claude?.SevenDay, snapshot.Limits?.Codex?.Secondary, false),
            Card(Stack(Text("Top project", "BodyStrong"), projectName,
                Secondary(best is null ? "—" : $"{Formatters.Tokens(best.Total)} tokens")))
        ];
        foreach (var summary in summaries)
        {
            summary.MinHeight = 150;
            cards.Children.Add(summary);
        }
        body.Children.Add(cards);
        body.Children.Add(Text("Running now", "Subtitle"));
        body.Children.Add(RunButtons(snapshot.Running, "No running or waiting agents."));
        var finished = snapshot.RecentFinished.Where(run =>
            (run.EndedAt ?? run.UpdatedAt)?.LocalDateTime.Date == model.Now.LocalDateTime.Date).ToArray();
        var expander = Name(new Expander
        {
            Header = Text($"Finished today · {finished.Length}", "BodyStrong"), IsExpanded = recentExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = RunButtons(finished, "No runs finished today.")
        }, "Finished today");
        expander.Expanding += (_, _) => recentExpanded = true;
        expander.Collapsed += (_, _) => recentExpanded = false;
        body.Children.Add(expander);
        return Scroll(body, "Overview");
    }

    private UIElement MachineStrip()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (string id in new[] { "A", "B" })
        {
            var state = model.Snapshot?.Machines.GetValueOrDefault(id);
            string label = state?.Online switch
            {
                true => state.Stale || state.CollectorOk == false ? $"{id} · collector stale" : $"{id} online",
                false => state.OfflineSince is { } since ? $"{id} offline since {Formatters.Clock(since)}" : $"{id} offline",
                _ => $"{id} unknown"
            };
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            group.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = StatusBrush(state?.Online switch
            {
                true => state.Stale || state.CollectorOk == false ? "waiting" : "running",
                false => "failed",
                _ => "done"
            }) });
            group.Children.Add(Text(label, "Caption"));
            row.Children.Add(group);
        }
        return row;
    }

    private Border LimitCard(string heading, LimitWindow? claude, LimitWindow? codex, bool fiveHour)
    {
        var ring = new Canvas { Width = 88, Height = 88 };
        var track = new Ellipse { Width = 80, Height = 80, Stroke = Brush("TrackBrush"), StrokeThickness = 2 };
        Canvas.SetLeft(track, 4);
        Canvas.SetTop(track, 4);
        ring.Children.Add(track);
        var tint = Brush("SlateBrush");
        if (claude?.UsedPct is > 0 and < 100)
        {
            var start = PointAt(0, 40);
            var figure = new PathFigure { StartPoint = start };
            figure.Segments.Add(new ArcSegment
            {
                Point = PointAt(claude.UsedPct.Value, 40), Size = new Size(40, 40),
                IsLargeArc = claude.UsedPct > 50, SweepDirection = SweepDirection.Clockwise
            });
            var path = new PathGeometry();
            path.Figures.Add(figure);
            ring.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = path, Stroke = tint, StrokeThickness = 3 });
        }
        if (claude?.UsedPct >= 100)
        {
            var full = new Ellipse { Width = 80, Height = 80, Stroke = tint, StrokeThickness = 3 };
            Canvas.SetLeft(full, 4);
            Canvas.SetTop(full, 4);
            ring.Children.Add(full);
        }
        if (fiveHour)
        {
            var first = PointAt(60, 36);
            var last = PointAt(60, 44);
            ring.Children.Add(new Line { X1 = first.X, Y1 = first.Y, X2 = last.X, Y2 = last.Y, Stroke = tint, StrokeThickness = 2 });
        }
        var value = Text(Formatters.Percent(claude?.UsedPct), "BodyStrong");
        value.HorizontalAlignment = HorizontalAlignment.Center;
        value.VerticalAlignment = VerticalAlignment.Center;
        var gauge = new Grid { Width = 88, Height = 88 };
        gauge.Children.Add(ring);
        gauge.Children.Add(value);
        var reading = Stack(gauge);
        reading.Spacing = 2;
        if (fiveHour)
        {
            var caption = Secondary("Codex takes over");
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.TextAlignment = TextAlignment.Center;
            reading.Children.Add(caption);
        }
        var limitInfo = Columns(Star, Star, 6);
        limitInfo.Children.Add(reading);
        var info = Stack(Secondary($"Claude as of {Formatters.Clock(model.Snapshot?.Limits?.Claude?.AsOf)}"),
            Secondary($"Codex {Formatters.Percent(codex?.UsedPct)}"));
        info.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(info, 1);
        limitInfo.Children.Add(info);
        var contents = Stack(Text(heading, "BodyStrong"), limitInfo);
        contents.Spacing = 3;
        return Card(contents, new Thickness(10, 8, 10, 8));

        static Point PointAt(double percentage, double radius)
        {
            double angle = percentage * 2 * Math.PI / 100;
            return new(44 + radius * Math.Sin(angle), 44 - radius * Math.Cos(angle));
        }
    }

    private UIElement RunButtons(IReadOnlyList<Run> runs, string empty)
    {
        if (runs.Count == 0) return Text(empty);
        var list = Stack();
        list.Spacing = 3;
        var ordered = runs.OrderByDescending(run => run.UpdatedAt).ToArray();
        var ids = ordered.Select(run => run.Id).ToHashSet();
        var lookup = ordered.ToLookup(run => run.ParentId ?? "");
        var seen = new HashSet<string>();
        foreach (Run run in ordered.Where(run => run.ParentId is null || !ids.Contains(run.ParentId))) Add(run, run.ParentId is null ? 0 : 1);
        foreach (Run run in ordered) Add(run, 0);
        return list;

        void Add(Run run, int depth)
        {
            if (!seen.Add(run.Id)) return;
            var row = Row(run, depth);
            liveRows.Add(row);
            var button = Name(new Button
            {
                Content = row, ContentTemplate = RunTemplate, Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            }, row.AccessibleName);
            button.Click += (_, _) => OpenDetail(run, button);
            list.Children.Add(button);
            foreach (Run child in lookup[run.Id]) Add(child, depth + 1);
        }
    }

    private static DataTemplate RunTemplate => (DataTemplate)Application.Current.Resources["RunRowTemplate"];
    private static string ToolName(string tool) => tool switch
    {
        "claude" => "Claude", "codex" => "Codex", "opencode" => "OpenCode",
        "job" => "Jobs", "orchestrator" => "Orchestrator", _ => tool
    };
}
