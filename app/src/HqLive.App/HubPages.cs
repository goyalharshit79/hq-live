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
        foreach (string name in names)
        {
            var project = hub.GetValueOrDefault(name);
            var dayUsage = today.GetValueOrDefault(name);
            var weekUsage = week.GetValueOrDefault(name);
            var card = Stack(Text(name, "Subtitle"));
            if (project is not null)
            {
                card.Children.Add(Text(Join(project.Status?.State, project.Machine is { } machine ? $"Laptop {machine}" : null), "Caption"));
                foreach (string next in project.Status?.Next ?? []) card.Children.Add(Text(next));
                foreach (var due in project.Status?.Due ?? [])
                    card.Children.Add(Text(Join(due.Date is { } date ? $"Due {date}" : null, due.Text), "Caption"));
            }
            card.Children.Add(UsageBar("Today", dayUsage));
            card.Children.Add(UsageBar("Last 7 days", weekUsage));
            var dayModels = dayUsage?.ByModel ?? new Dictionary<string, long>();
            var weekModels = weekUsage?.ByModel ?? new Dictionary<string, long>();
            foreach (string nameOfModel in dayModels.Keys.Concat(weekModels.Keys).Distinct().OrderByDescending(key => weekModels.GetValueOrDefault(key)))
                card.Children.Add(Text($"{(nameOfModel.Length == 0 ? "Unknown model" : nameOfModel)} · " +
                    $"Today {Formatters.Tokens(dayModels.GetValueOrDefault(nameOfModel))} · " +
                    $"7 days {Formatters.Tokens(weekModels.GetValueOrDefault(nameOfModel))}", "Caption"));
            body.Children.Add(Card(card));
        }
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
                Foreground = Brush("SlateBrush")
            }, $"{period} tokens for project");
            return Stack(Text($"{period} · {summary}", "Caption"), bar);
        }
    }

    private UIElement BuildToday()
    {
        var dashboard = model.Hub?.Dashboard;
        var office = model.Hub?.Office;
        var worker = dashboard?.Machines?.B;
        var body = Stack(Text("Today", "Title"),
            Text(dashboard?.Generated is { } generated ? $"Hub generated {generated}" : "Hub data is unavailable.", "Caption"));
        if (office?.Generated is { } officeTime) body.Children.Add(Text($"Office updated {officeTime}", "Caption"));
        Section("Due items", (dashboard?.Due ?? []).Select(item => (item.Text, Join(item.Date, item.Project, item.Source), item.Url)));
        Section("Jira issues", (office?.Jira ?? []).Select(item => (item.Summary, Join(item.Key, item.Status, item.Due), item.Url)));
        Section("Meeting actions", (office?.Actions ?? []).Select(item => (item.Text, Join(item.Source, item.Date), item.Url)));
        Section("Mail needing a reply", (office?.Mail ?? []).Select(item => (item.Subject, Join(item.Sender, item.Date), item.Url)));
        bool? online = worker?.Online ?? dashboard?.WorkerOnline;
        Section("Laptop B worker jobs", (worker?.Jobs ?? []).Select(item =>
            (item.Name, Join(item.State, item.Start, item.End, item.ExitCode is int code ? $"Exit {code}" : null), item.Url)),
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
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                {
                    var linkContent = Stack(Text(item.Title ?? "Open item", "BodyStrong"), Text(item.Meta, "Caption"),
                        Text(uri.AbsoluteUri, "Caption"));
                    var link = Name(new HyperlinkButton { Content = linkContent, HorizontalContentAlignment = HorizontalAlignment.Stretch },
                        $"Open {item.Title ?? title}");
                    link.Click += (_, _) => OpenLink(item.Url);
                    content.Children.Add(link);
                }
                else
                    content.Children.Add(Stack(Text(item.Title, "BodyStrong"), Text(item.Meta, "Caption")));
            }
            if (!any) content.Children.Add(Text("No items."));
            body.Children.Add(Card(content));
        }
    }

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
