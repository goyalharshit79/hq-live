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
        if (names.Length == 0) body.Children.Add(Text("No projects yet."));
        long scale = Math.Max(1, week.Values.Concat(today.Values).Select(item => item.Total).DefaultIfEmpty().Max());
        var cards = new ResponsiveCards(width => (Root.XamlRoot?.Size.Width ?? width) >= 1200 ? 2 : 1, 12);
        foreach (string name in names)
        {
            var project = hub.GetValueOrDefault(name);
            var dayUsage = today.GetValueOrDefault(name);
            var weekUsage = week.GetValueOrDefault(name);
            var card = Stack(Text(name, "Subtitle"));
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
            card.Children.Add(UsageBar("Today", dayUsage));
            card.Children.Add(UsageBar("Last 7 days", weekUsage));
            var dayModels = dayUsage?.ByModel ?? new Dictionary<string, long>();
            var weekModels = weekUsage?.ByModel ?? new Dictionary<string, long>();
            foreach (string nameOfModel in dayModels.Keys.Concat(weekModels.Keys).Distinct().OrderByDescending(key => weekModels.GetValueOrDefault(key)))
                card.Children.Add(Text($"{(nameOfModel.Length == 0 ? "Unknown model" : nameOfModel)} · " +
                    $"Today {Formatters.Tokens(dayModels.GetValueOrDefault(nameOfModel))} · " +
                    $"7 days {Formatters.Tokens(weekModels.GetValueOrDefault(nameOfModel))}", "Caption"));
            cards.Children.Add(Card(card));
        }
        if (cards.Children.Count > 0) body.Children.Add(cards);
        return Scroll(body, "Projects");

        static Dictionary<string, ProjectUsage> Projects(UsagePeriod? period) => (period?.ByProject ?? [])
            .GroupBy(item => item.Project, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        UIElement UsageBar(string period, ProjectUsage? use)
        {
            string summary = use is null && usage is null ? "—" : Formatters.Tokens(use?.Total ?? 0);
            var bar = Name(new ProgressBar
            {
                Minimum = 0, Maximum = scale, Value = Math.Clamp(use?.Total ?? 0, 0, scale),
                Foreground = Brush("SlateBrush"), Background = Brush("TrackBrush")
            }, $"{period} tokens for project");
            var amounts = Columns(Star, GridLength.Auto);
            amounts.Children.Add(Secondary(period));
            var value = Secondary(summary);
            Grid.SetColumn(value, 1);
            amounts.Children.Add(value);
            var line = Stack(amounts, bar);
            line.Spacing = 3;
            return line;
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
                any = true;
                var entry = Stack();
                entry.Spacing = 2;
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                {
                    var link = Name(new HyperlinkButton
                    {
                        Content = Text(item.Title ?? "Open item", "BodyStrong"),
                        Padding = new Thickness(0, 3, 0, 3),
                        HorizontalContentAlignment = HorizontalAlignment.Left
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
    }

    private static string Lines(IEnumerable<string> values) =>
        string.Join("\n", values.Where(Formatters.HasHubText).Select(value => value.Trim()));

    private static string? LocalDate(string? text) => Formatters.HubDate(text, TimeZoneInfo.Local);

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
