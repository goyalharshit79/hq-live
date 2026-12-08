using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private readonly List<Action> updateLimits = [];
    private StackPanel? machineStrip;
    private StatusDot? machineDot;
    private string? machineStripLabel;

    private UIElement BuildOverview()
    {
        liveRows.Clear();
        updateLimits.Clear();
        machineStrip = null;
        machineDot = null;
        machineStripLabel = null;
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

        var claude = snapshot.Limits?.Claude;
        var codex = snapshot.Limits?.Codex;
        var quotas = new ResponsiveCards(width => width >= 550 ? 2 : 1, 16);
        quotas.Children.Add(Card(Stack(
            Text("Claude", "Subtitle"),
            LimitRow("5 hours", claude?.FiveHour, claude?.AsOf, claude?.Source),
            LimitRow("Weekly", claude?.SevenDay, claude?.AsOf, claude?.Source),
            ActionButton("Open Claude usage", () => OpenLink("https://claude.ai/settings/usage"))), lift: true));
        quotas.Children.Add(Card(Stack(
            Text("Codex", "Subtitle"),
            LimitRow(WindowName(codex?.Primary, "5 hours"), codex?.Primary, codex?.AsOf, codex?.Source ?? "session log"),
            LimitRow(WindowName(codex?.Secondary, "Weekly"), codex?.Secondary, codex?.AsOf, codex?.Source ?? "session log")), lift: true));
        body.Children.Add(quotas);

        var today = snapshot.Totals?.Today ?? model.HistoryTotals?.Today;
        var tokens = today?.ByTool.Values.Sum(value => value.Total);
        var cost = today?.ByTool.Values.Where(value => value.CostUsd.HasValue).Select(value => value.CostUsd!.Value).ToArray();
        var best = today?.ByProject.OrderByDescending(project => project.Total).FirstOrDefault();
        const double gap = 16;
        var cards = new ResponsiveCards(width => width >= 550 ? 2 : 1, gap);
        var projectName = SingleLine(Text(best?.Project, "Subtitle"));
        if (best is not null) ToolTipService.SetToolTip(projectName, best.Project);
        GlassPane[] summaries =
        [
            Card(Stack(Text("Tokens today", "BodyStrong"), Text(tokens is long total ? Formatters.Tokens(total) : "—", "Number"),
                Secondary(string.Join(" · ", new[] { "claude", "codex", "opencode" }.Select(tool =>
                    $"{ToolName(tool)} {Formatters.Tokens(today?.ByTool.GetValueOrDefault(tool)?.Total ?? 0)}"))),
                Secondary($"≈ {Formatters.Cost(cost is { Length: > 0 } ? cost.Sum() : null)} estimate")), lift: true),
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
        var finishedRows = new List<RunRow>();
        StackPanel BuildFinished()
        {
            var rows = Stack(Divider(), RunButtons(finished, "No runs finished today.", group: false, rows: finishedRows));
            rows.Spacing = 0;
            return rows;
        }
        var expander = Name(new Expander
        {
            Header = Text($"Finished today \u00B7 {finished.Length}", "BodyStrong"), IsExpanded = recentExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = recentExpanded ? BuildFinished() : null, Padding = new Thickness(0, 0, 0, 4)
        }, "Finished today");
        // The header has its own background in the WinUI template.
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (string key in new[] { "ExpanderHeaderBackground", "ExpanderHeaderBorderBrush",
            "ExpanderHeaderBorderPointerOverBrush", "ExpanderHeaderBorderPressedBrush",
            "ExpanderContentBackground", "ExpanderContentBorderBrush" })
            expander.Resources[key] = transparent;
        expander.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        expander.Expanding += (_, _) =>
        {
            recentExpanded = true;
            expander.Content ??= BuildFinished();
        };
        expander.Collapsed += (_, _) =>
        {
            recentExpanded = false;
            expander.Content = null;
            foreach (var row in finishedRows) liveRows.Remove(row);
            finishedRows.Clear();
        };
        body.Children.Add(Card(expander, new Thickness(0)));
        return Scroll(body, "Overview");
    }

    private UIElement MachineStrip()
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var dot = new StatusDot();
        group.Children.Add(Secondary("This device"));
        group.Children.Add(dot);
        machineStrip = group;
        machineDot = dot;
        UpdateMachineStrip();
        return group;
    }

    private void UpdateMachineStrip()
    {
        if (machineStrip is null || machineDot is null) return;
        var state = model.Snapshot?.Machines.GetValueOrDefault("local");
        var beat = model.Snapshot?.Heartbeats.GetValueOrDefault("local");
        bool stale = state?.Stale == true || state?.CollectorOk == false ||
            (beat?.LastPass is { } last && model.Now - last > TimeSpan.FromSeconds(60));
        string label = state?.Online switch
        {
            true => stale ? "This device · collector stale" : "This device · collector active",
            false => "This device · collector offline",
            _ => beat?.LastPass is not null
                ? stale ? "This device · collector stale" : "This device · collector active"
                : "This device · status unknown"
        };
        if (machineStripLabel != label)
        {
            machineStripLabel = label;
            Name(machineStrip, label);
            ToolTipService.SetToolTip(machineStrip, label);
        }
        var brush = StatusBrush(state?.Online switch
        {
            true => stale ? "waiting" : "running",
            false => "failed",
            _ => beat?.LastPass is not null ? (stale ? "waiting" : "running") : "done"
        });
        if (!ReferenceEquals(machineDot.Background, brush))
            machineDot.Background = brush;
    }

    private static string WindowName(LimitWindow? window, string fallback) => window?.WindowMinutes switch
    {
        10080 => "Weekly",
        int minutes when minutes % 60 == 0 => $"{minutes / 60} hours",
        int minutes => $"{minutes} minutes",
        _ => fallback
    };

    private UIElement LimitRow(string heading, LimitWindow? window, DateTimeOffset? asOf, string? source)
    {
        var stamp = window?.CapturedAt ?? asOf;
        source = (window?.Source ?? source) switch
        {
            "desktop" => "Claude Desktop",
            "statusline" => "Claude Code",
            "session log" => "Codex session log",
            _ => source
        };
        var header = Columns(Star, GridLength.Auto, 8);
        header.Children.Add(Text(heading, "BodyStrong"));
        var value = Text("", "BodyStrong");
        Grid.SetColumn(value, 1);
        header.Children.Add(value);
        var row = Stack(header);
        row.Spacing = 4;
        var progress = Name(new ProgressBar { Maximum = 100 }, $"{heading} remaining");
        row.Children.Add(progress);
        var timing = window is null ? null : Secondary("");
        if (timing is not null) row.Children.Add(timing);
        Update();
        updateLimits.Add(Update);
        return row;

        void Update()
        {
            var now = model.Now;
            var remaining = window?.RemainingAt(now);
            bool expired = window?.ResetsAt <= now;
            bool stale = stamp is null || now - stamp.Value > TimeSpan.FromMinutes(5);
            value.Text = remaining is null
                ? expired ? "Awaiting reset data" : "Unavailable"
                : $"{Formatters.Percent(remaining)} left{(stale ? " · last reported" : "")}";
            progress.Visibility = remaining.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (remaining is double percent) progress.Value = percent;
            if (timing is null) return;
            var reset = window?.ResetsAt?.ToLocalTime().ToString("dd MMM, HH:mm");
            timing.Text = Join(reset is null ? null : $"{(expired ? "Reset was" : "Resets")} {reset}",
                stamp is null ? null : $"{source ?? "Reported"} {Formatters.Ago(stamp, now)}");
        }
    }

    private UIElement RunButtons(IReadOnlyList<Run> runs, string empty, bool group = true, List<RunRow>? rows = null)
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
            rows?.Add(row);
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
        "claude" => "Claude", "codex" => "Codex", "opencode" => "OpenCode", _ => tool
    };
}
