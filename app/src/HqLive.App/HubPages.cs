using Microsoft.UI.Xaml.Media;
using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private UIElement BuildProjects()
    {
        var usage = model.HistoryTotals ?? model.Snapshot?.Totals;
        var today = Projects(usage?.Today);
        var week = Projects(usage?.Last7d);
        var hub = (model.Hub?.Dashboard?.Projects ?? []).Where(project => !string.IsNullOrWhiteSpace(project.Name))
            .GroupBy(project => project.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var names = hub.Keys.Concat(today.Keys).Concat(week.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => today.GetValueOrDefault(name)?.Total ?? 0).ThenBy(name => name).ToArray();
        var body = Stack(Text("Projects", "Title"));
        if (model.Hub?.Dashboard is null) body.Children.Add(Text("Hub project data is unavailable.", "Caption"));
        if (usage is null) body.Children.Add(Text("Usage totals are unavailable.", "Caption"));
        if (names.Length == 0)
            return Name(EmptyState("\uE8B7", "No projects yet", Secondary("Project data appears after the hub or collector updates."),
                ActionButton("Open settings", () => Navigate("Settings"))), "Projects");
        var cards = new ResponsiveCards(width => Math.Clamp((int)((width + 16) / 316), 1, 3), 16);
        foreach (string name in names)
        {
            var project = hub.GetValueOrDefault(name);
            var dayUsage = today.GetValueOrDefault(name);
            var weekUsage = week.GetValueOrDefault(name);
            var card = Stack(Text(name, "Subtitle"),
                Text(usage is null ? "\u2014" : Formatters.Tokens(dayUsage?.Total ?? 0), "Number"),
                Secondary($"Tokens today \u00b7 {Formatters.Tokens(weekUsage?.Total ?? 0)} in 7 days"));
            var dayModels = dayUsage?.ByModel ?? new Dictionary<string, long>();
            var weekModels = weekUsage?.ByModel ?? new Dictionary<string, long>();
            var models = dayModels.Keys.Concat(weekModels.Keys).Distinct()
                .OrderByDescending(key => weekModels.GetValueOrDefault(key))
                .ThenByDescending(key => dayModels.GetValueOrDefault(key)).ToArray();
            if (models.Length > 0) card.Children.Add(ModelBreakdown(models, dayModels, weekModels));
            if (Formatters.HasHubText(project?.Machine)) card.Children.Add(Secondary($"Laptop {project!.Machine}"));
            if (project?.Status is { } status)
            {
                var fields = KeyValueGrid();
                AddHubField("State", status.State);
                AddHubField("Next", Lines(status.Next ?? []));
                AddHubField("Due", Lines((status.Due ?? []).Where(item => Formatters.HasHubText(item.Text))
                    .Select(item => Join(LocalDate(item.Date), item.Text))));
                AddHubField("Blockers", Lines(status.Blockers ?? []));
                if (fields.Children.Count > 0) card.Children.Add(fields);

                void AddHubField(string label, string? full)
                {
                    if (!Formatters.HasHubText(full)) return;
                    var value = Text(full);
                    value.MaxLines = 3;
                    value.TextTrimming = TextTrimming.CharacterEllipsis;
                    ToolTipService.SetToolTip(value, full);
                    AddField(fields, label, value);
                }
            }
            cards.Children.Add(Card(card, lift: true));
        }
        if (cards.Children.Count > 0) body.Children.Add(cards);
        return Scroll(body, "Projects");

        static Dictionary<string, ProjectUsage> Projects(UsagePeriod? period) => (period?.ByProject ?? [])
            .GroupBy(item => item.Project, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        UIElement ModelBreakdown(string[] models, IReadOnlyDictionary<string, long> day, IReadOnlyDictionary<string, long> week)
        {
            var bar = Name(new Grid { Height = 6 }, "Seven-day token share by model");
            var legend = Stack();
            legend.Spacing = 3;
            int segments = models.Count(key => week.GetValueOrDefault(key) > 0);
            bool dark = Root.ActualTheme == ElementTheme.Dark;
            for (int index = 0; index < models.Length; index++)
            {
                string key = models[index];
                byte shade = (byte)(48 + index * (dark ? 125 : 150) / Math.Max(1, models.Length - 1));
                var brush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, shade, shade, shade));
                long amount = week.GetValueOrDefault(key);
                if (amount > 0)
                {
                    bool first = bar.Children.Count == 0;
                    bool last = bar.Children.Count == segments - 1;
                    var segment = new Border
                    {
                        Background = brush, CornerRadius = new CornerRadius(first ? 3 : 0, last ? 3 : 0, last ? 3 : 0, first ? 3 : 0)
                    };
                    Grid.SetColumn(segment, bar.ColumnDefinitions.Count);
                    bar.ColumnDefinitions.Add(new() { Width = new GridLength(amount, GridUnitType.Star) });
                    bar.Children.Add(segment);
                }
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                item.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = brush });
                item.Children.Add(Secondary($"{(key.Length == 0 ? "Unknown model" : key)} \u00b7 " +
                    $"{Formatters.Tokens(day.GetValueOrDefault(key))} today \u00b7 {Formatters.Tokens(amount)} in 7 days"));
                legend.Children.Add(item);
            }
            var capsule = new Border { CornerRadius = new CornerRadius(3), Background = Brush("TrackBrush"), Child = bar };
            return Stack(capsule, legend);
        }
    }

    private UIElement BuildToday()
    {
        var dashboard = model.Hub?.Dashboard;
        var office = model.Hub?.Office;
        var worker = dashboard?.Machines?.B;
        var body = Stack(Text("Today", "Title"),
            Secondary(LocalDate(dashboard?.Generated) is { } generated ? $"Hub generated {generated}" : "Hub data is unavailable."));
        if (LocalDate(office?.Generated) is { } officeTime) body.Children.Add(Secondary($"Office updated {officeTime}"));
        Section("Due items", (dashboard?.Due ?? []).Where(item => Formatters.HasHubText(item.Text))
            .Select(item => (item.Text, Join(LocalDate(item.Date), item.Project, item.Source), item.Url)));
        Section("Jira issues", (office?.Jira ?? []).Select(item => (item.Summary, Join(item.Key, item.Status, LocalDate(item.Due)), item.Url)));
        Section("Meeting actions", (office?.Actions ?? []).Select(item => (item.Text, Join(item.Source, LocalDate(item.Date)), item.Url)));
        Section("Mail needing a reply", (office?.Mail ?? []).Select(item => (item.Subject, Join(item.Sender, LocalDate(item.Date)), item.Url)));
        bool? online = worker?.Online ?? dashboard?.WorkerOnline;
        Section("Laptop B worker jobs", (worker?.Jobs ?? []).Select(item =>
            (item.Name, Join(item.State, LocalDate(item.Start), LocalDate(item.End), item.ExitCode is int code ? $"Exit {code}" : null), item.Url)),
            Join(online == true ? "Online" : online == false ? "Offline" : "Status unavailable", worker?.Note));
        return Scroll(body, "Today");

        void Section(string title, IEnumerable<(string? Title, string Meta, string? Url)> items, string? note = null)
        {
            var content = Stack(Text(title, "Subtitle"));
            if (!string.IsNullOrWhiteSpace(note)) content.Children.Add(Text(note, "Caption"));
            bool any = false;
            foreach (var item in items)
            {
                if (any) content.Children.Add(Divider());
                any = true;
                var entry = Stack();
                entry.Spacing = 2;
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                {
                    var link = Name(new HyperlinkButton
                    {
                        Content = LinkTitle(item.Title ?? "Open item"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(0, 3, 0, 3),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch
                    }, $"Open {item.Title ?? title}");
                    ToolTipService.SetToolTip(link, uri.AbsoluteUri);
                    link.Click += (_, _) => OpenLink(item.Url);
                    entry.Children.Add(link);
                }
                else
                    entry.Children.Add(Text(item.Title, "BodyStrong"));
                if (!string.IsNullOrWhiteSpace(item.Meta))
                {
                    var metadata = SingleLine(Secondary(item.Meta));
                    ToolTipService.SetToolTip(metadata, item.Meta);
                    entry.Children.Add(metadata);
                }
                content.Children.Add(entry);
            }
            if (!any) content.Children.Add(Text("No items."));
            body.Children.Add(Card(content));
        }

        UIElement LinkTitle(string title)
        {
            var row = Columns(Star, GridLength.Auto);
            var label = Text(title, "BodyStrong");
            label.Foreground = Brush(Root.ActualTheme == ElementTheme.Dark ? "SlateBrush" : "GlassCaptionBrush");
            row.Children.Add(label);
            var chevron = Glyph("\uE76C", 12);
            Grid.SetColumn(chevron, 1);
            row.Children.Add(chevron);
            return row;
        }
    }

    private static string Lines(IEnumerable<string> values) =>
        string.Join("\n", values.Where(Formatters.HasHubText).Select(value => value.Trim()));

    private static string? LocalDate(string? text) => Formatters.HubDate(text, TimeZoneInfo.Local);

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
