using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private UIElement BuildProjects()
    {
        var usage = model.HistoryTotals ?? model.Snapshot?.Totals;
        var today = Projects(usage?.Today);
        var week = Projects(usage?.Last7d);
        var names = today.Keys.Concat(week.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => today.GetValueOrDefault(name)?.Total ?? 0)
            .ThenByDescending(name => week.GetValueOrDefault(name)?.Total ?? 0)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var body = Stack(Text("Projects", "Title"));
        if (names.Length == 0)
            return Name(EmptyState("\uE8B7", "No projects yet",
                Secondary("Project usage appears after the collector records local runs."),
                ActionButton("Open settings", () => Navigate("Settings"))), "Projects");
        var cards = new ResponsiveCards(width => Math.Clamp((int)((width + 16) / 316), 1, 3), 16);
        foreach (string name in names)
        {
            var dayUsage = today.GetValueOrDefault(name);
            var weekUsage = week.GetValueOrDefault(name);
            string displayName = string.IsNullOrWhiteSpace(name) ? "Unattributed" : name;
            var card = Stack(Text(displayName, "Subtitle"),
                Text(Formatters.Tokens(dayUsage?.Total ?? 0), "Number"),
                Secondary($"Tokens today \u00b7 {Formatters.Tokens(weekUsage?.Total ?? 0)} in 7 days"));
            var dayModels = dayUsage?.ByModel ?? new Dictionary<string, long>();
            var weekModels = weekUsage?.ByModel ?? new Dictionary<string, long>();
            var models = dayModels.Keys.Concat(weekModels.Keys).Distinct()
                .OrderByDescending(key => weekModels.GetValueOrDefault(key))
                .ThenByDescending(key => dayModels.GetValueOrDefault(key)).ToArray();
            if (models.Length > 0) card.Children.Add(ModelBreakdown(models, dayModels, weekModels));
            cards.Children.Add(Card(card, lift: true));
        }
        body.Children.Add(cards);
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

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
