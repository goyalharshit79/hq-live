using HqLive.App.Controls;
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
        liveLabel = Secondary("");
        staleBadge = Card(Secondary("Stale"), new Thickness(8, 2, 8, 2), GlassVariant.Thin, refracts: false, radius: 12);
        staleBadge.Visibility = Visibility.Collapsed;
        collectorMessage = Secondary("");
        if (model.Snapshot is not { } snapshot)
        {
            var setup = Stack(CollectorSetup());
            setup.VerticalAlignment = VerticalAlignment.Center;
            setup.HorizontalAlignment = HorizontalAlignment.Center;
            setup.Margin = new Thickness(32);
            setup.MaxWidth = 560;
            return Name(setup, "Overview");
        }

        var liveHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        liveHeader.Children.Add(liveLabel);
        liveHeader.Children.Add(MachineStrip());
        liveHeader.Children.Add(staleBadge);
        int running = model.RunningCount, waiting = model.WaitingCount;
        var headline = Text(running + waiting == 0
            ? "Nothing running" : Join(running > 0 ? $"{running} running" : null,
                waiting > 0 ? $"{waiting} waiting" : null), "Title");
        if (running > 0)
        {
            var tools = snapshot.Running.Where(run => run.Status == "running")
                .GroupBy(run => run.Tool ?? "Unknown")
                .OrderByDescending(group => group.Count())
                .Select(group => $"{ToolName(group.Key)} {group.Count()}");
            var breakdown = string.Join(" \u00b7 ", tools);
            ToolTipService.SetToolTip(headline, breakdown);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(headline, breakdown);
        }
        var hero = Stack(headline, liveHeader, collectorMessage);
        if (model.ReadError is { } error) hero.Children.Add(Secondary(error));
        var body = Stack(hero);

        var today = snapshot.Totals?.Today ?? model.HistoryTotals?.Today;
        var tokens = today?.ByTool.Values.Sum(value => value.Total);
        var cost = today?.ByTool.Values.Where(value => value.CostUsd.HasValue).Select(value => value.CostUsd!.Value).ToArray();
        var best = today?.ByProject.OrderByDescending(project => project.Total).FirstOrDefault();
        const double gap = 16;
        var cards = new ResponsiveCards(width => Math.Clamp((int)((width + gap) / (200 + gap)), 1, 4), gap);
        var projectName = SingleLine(Text(best?.Project, "Subtitle"));
        if (best is not null) ToolTipService.SetToolTip(projectName, best.Project);
        GlassPane[] summaries =
        [
            Card(Stack(Text("Tokens today", "BodyStrong"), Text(tokens is long total ? Formatters.Tokens(total) : "—", "Number"),
                Secondary(string.Join(" · ", new[] { "claude", "codex", "opencode" }.Select(tool =>
                    $"{ToolName(tool)} {Formatters.Tokens(today?.ByTool.GetValueOrDefault(tool)?.Total ?? 0)}"))),
                Secondary($"≈ {Formatters.Cost(cost is { Length: > 0 } ? cost.Sum() : null)} estimate")), lift: true),
            LimitCard("5-hour limit", snapshot.Limits?.Claude?.FiveHour, snapshot.Limits?.Codex?.Primary, true),
            LimitCard("Weekly limit", snapshot.Limits?.Claude?.SevenDay, snapshot.Limits?.Codex?.Secondary, false),
            Card(Stack(Text("Top project", "BodyStrong"), projectName,
                Text(best is null ? "—" : Formatters.Tokens(best.Total), "Number"), Secondary("Tokens today")), lift: true)
        ];
        foreach (var summary in summaries)
        {
            summary.MinHeight = 150;
            cards.Children.Add(summary);
        }
        body.Children.Add(cards);
        body.Children.Add(Stack(Text("Running now", "Subtitle"), RunButtons(snapshot.Running, "No running or waiting agents.")));
        var finished = snapshot.RecentFinished.Where(run =>
            (run.EndedAt ?? run.UpdatedAt)?.LocalDateTime.Date == model.Now.LocalDateTime.Date).ToArray();
        var finishedRows = Stack(Divider(), RunButtons(finished, "No runs finished today.", group: false));
        finishedRows.Spacing = 0;
        var expander = Name(new Expander
        {
            Header = Text($"Finished today \u00B7 {finished.Length}", "BodyStrong"), IsExpanded = recentExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = finishedRows, Padding = new Thickness(0, 0, 0, 4)
        }, "Finished today");
        // The header has its own background in the WinUI template.
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (string key in new[] { "ExpanderHeaderBackground", "ExpanderHeaderBorderBrush",
            "ExpanderHeaderBorderPointerOverBrush", "ExpanderHeaderBorderPressedBrush",
            "ExpanderContentBackground", "ExpanderContentBorderBrush" })
            expander.Resources[key] = transparent;
        expander.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        expander.Expanding += (_, _) => recentExpanded = true;
        expander.Collapsed += (_, _) => recentExpanded = false;
        body.Children.Add(Card(expander, new Thickness(0)));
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
            var group = Name(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 }, label);
            ToolTipService.SetToolTip(group, label);
            group.Children.Add(Secondary(id));
            group.Children.Add(new StatusDot { Background = StatusBrush(state?.Online switch
            {
                true => state.Stale || state.CollectorOk == false ? "waiting" : "running",
                false => "failed",
                _ => "done"
            }) });
            if (state?.Online == false) group.Children.Add(Secondary(label[2..]));
            row.Children.Add(group);
        }
        return row;
    }

    private GlassPane LimitCard(string heading, LimitWindow? claude, LimitWindow? codex, bool fiveHour)
    {
        var ring = new Canvas { Width = 72, Height = 72 };
        var track = new Ellipse { Width = 64, Height = 64, Stroke = Brush("TrackBrush"), StrokeThickness = 4 };
        Canvas.SetLeft(track, 4);
        Canvas.SetTop(track, 4);
        ring.Children.Add(track);
        var tint = new SolidColorBrush(((SolidColorBrush)Brush("PrimaryBrush")!).Color) { Opacity = .8 };
        if (claude?.UsedPct is > 0 and < 100)
        {
            var start = PointAt(0, 32);
            var figure = new PathFigure { StartPoint = start };
            figure.Segments.Add(new ArcSegment
            {
                Point = PointAt(claude.UsedPct.Value, 32), Size = new Size(32, 32),
                IsLargeArc = claude.UsedPct > 50, SweepDirection = SweepDirection.Clockwise
            });
            var path = new PathGeometry();
            path.Figures.Add(figure);
            ring.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = path, Stroke = tint, StrokeThickness = 4 });
        }
        if (claude?.UsedPct >= 100)
        {
            var full = new Ellipse { Width = 64, Height = 64, Stroke = tint, StrokeThickness = 4 };
            Canvas.SetLeft(full, 4);
            Canvas.SetTop(full, 4);
            ring.Children.Add(full);
        }
        if (fiveHour)
        {
            var first = PointAt(60, 28);
            var last = PointAt(60, 36);
            ring.Children.Add(new Line { X1 = first.X, Y1 = first.Y, X2 = last.X, Y2 = last.Y, Stroke = tint, StrokeThickness = 2 });
        }
        var value = Text(Formatters.Percent(claude?.UsedPct), "BodyStrong");
        value.HorizontalAlignment = HorizontalAlignment.Center;
        value.VerticalAlignment = VerticalAlignment.Center;
        var gauge = new Grid { Width = 72, Height = 72 };
        gauge.Children.Add(ring);
        gauge.Children.Add(value);
        var reading = Stack(gauge);
        reading.Spacing = 2;
        if (fiveHour)
        {
            var caption = Secondary("Codex takes over at 60%");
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
        return Card(contents, new Thickness(12), lift: true);

        static Point PointAt(double percentage, double radius)
        {
            double angle = percentage * 2 * Math.PI / 100;
            return new(36 + radius * Math.Sin(angle), 36 - radius * Math.Cos(angle));
        }
    }

    private UIElement RunButtons(IReadOnlyList<Run> runs, string empty, bool group = true)
    {
        if (runs.Count == 0)
        {
            var message = Secondary(empty);
            if (group) return Card(message);
            message.Margin = new Thickness(16, 10, 16, 10);
            return message;
        }
        var list = Stack();
        list.Spacing = 0;
        var ordered = runs.OrderByDescending(run => run.UpdatedAt).ToArray();
        var ids = ordered.Select(run => run.Id).ToHashSet();
        var lookup = ordered.ToLookup(run => run.ParentId ?? "");
        var seen = new HashSet<string>();
        foreach (Run run in ordered.Where(run => run.ParentId is null || !ids.Contains(run.ParentId))) Add(run, run.ParentId is null ? 0 : 1);
        foreach (Run run in ordered) Add(run, 0);
        return group ? Card(list, new Thickness(0, 4, 0, 4)) : list;

        void Add(Run run, int depth)
        {
            if (!seen.Add(run.Id)) return;
            var row = Row(run, depth);
            liveRows.Add(row);
            var button = Name(new GlassRowButton
            {
                Content = row, ContentTemplate = RunTemplate, Padding = new Thickness(0), Style = RowButtonStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            }, row.AccessibleName);
            button.Click += (_, _) => OpenDetail(run, button);
            if (list.Children.Count > 0) list.Children.Add(Divider());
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
