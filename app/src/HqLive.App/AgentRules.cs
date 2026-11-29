using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private const string RulesSummaryFile = "rules-summary.json";

    // Serves the offline summary written by the collector (hqlive rules_summary).
    // The collector regenerates it whenever a global rules/config file changes.
    private UIElement BuildAgentRules()
    {
        string folder = model.Settings.DataFolder;
        string path = Path.Combine(folder, RulesSummaryFile);
        var body = Stack();
        Populate();
        var scroll = Scroll(body, "Agent Rules");
        try
        {
            if (Directory.Exists(folder))
            {
                var watcher = new FileSystemWatcher(folder, RulesSummaryFile)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                void Changed(object sender, FileSystemEventArgs args) =>
                    body.DispatcherQueue?.TryEnqueue(Populate);
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Renamed += Changed;
                scroll.Unloaded += (_, _) => watcher.Dispose();
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
        return scroll;

        void Populate()
        {
            body.Children.Clear();
            body.Children.Add(Text("Agent Rules", "Title"));
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                var root = document.RootElement;
                string? generated = root.TryGetProperty("generated_at", out var at) && at.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                    ? time.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.CurrentCulture) : null;
                string? author = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                body.Children.Add(Secondary(string.Join(" · ", new[]
                {
                    "Rules in effect across Claude and Codex",
                    generated is null ? null : $"Updated {generated}",
                    author is null ? null : $"Written by {author}"
                }.Where(part => part is not null))));
                var cards = new List<(UIElement Card, int Weight)>();
                if (root.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
                    foreach (var category in categories.EnumerateArray())
                        if (RuleCard(category) is { } built) cards.Add(built);
                if (cards.Count == 0) { body.Children.Add(Secondary("The rules summary is empty.")); return; }
                var host = new Grid { ColumnSpacing = 16 };
                int columns = 0;
                void Layout(double width)
                {
                    int wanted = Math.Clamp((int)(width / 400), 1, 4);
                    if (wanted == columns) return;
                    columns = wanted;
                    host.Children.Clear();
                    host.ColumnDefinitions.Clear();
                    var stacks = new List<StackPanel>();
                    var heights = new int[columns];
                    for (int i = 0; i < columns; i++)
                    {
                        host.ColumnDefinitions.Add(new ColumnDefinition());
                        var column = new StackPanel { Spacing = 16 };
                        Grid.SetColumn(column, i);
                        host.Children.Add(column);
                        stacks.Add(column);
                    }
                    foreach (var (card, weight) in cards)
                    {
                        if (card is FrameworkElement { Parent: StackPanel old }) old.Children.Remove(card);
                        int target = Array.IndexOf(heights, heights.Min());
                        stacks[target].Children.Add(card);
                        heights[target] += weight + 2;
                    }
                }
                host.SizeChanged += (_, args) => Layout(args.NewSize.Width);
                Layout(900);
                body.Children.Add(host);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                body.Children.Add(Secondary(error is FileNotFoundException or DirectoryNotFoundException
                    ? "No rules summary yet. The collector writes one the next time your global rules change, or run: python -m hqlive rules"
                    : "The rules summary could not be read."));
            }
        }
    }

    private static string RuleGlyph(string? icon) => icon switch
    {
        "model" => "",
        "handoff" => "",
        "limits" => "",
        "context" => "",
        "machines" => "",
        "status" => "",
        "safety" => "",
        "style" => "",
        _ => ""
    };

    private (UIElement Card, int Weight)? RuleCard(JsonElement category)
    {
        string? title = category.TryGetProperty("title", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(title) || !category.TryGetProperty("rules", out var rules)
            || rules.ValueKind != JsonValueKind.Array) return null;
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(Glyph(RuleGlyph(category.TryGetProperty("icon", out var i) ? i.GetString() : null), 18));
        header.Children.Add(Text(title, "Subtitle"));
        var card = new StackPanel { Spacing = 10 };
        card.Children.Add(header);
        int count = 0;
        foreach (var rule in rules.EnumerateArray())
        {
            string? label = rule.ValueKind == JsonValueKind.Object && rule.TryGetProperty("label", out var l) ? l.GetString() : null;
            string? value = rule.ValueKind == JsonValueKind.Object && rule.TryGetProperty("value", out var v) ? v.GetString() : null;
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(value)) continue;
            string? detail = rule.TryGetProperty("detail", out var d) ? d.GetString() : null;
            bool off = value.StartsWith("Off", StringComparison.OrdinalIgnoreCase) || value.StartsWith("No ", StringComparison.OrdinalIgnoreCase);
            bool numeric = value.Length > 0 && char.IsDigit(value[0]);
            var chipText = Text(value, numeric ? "Number" : "BodyStrong");
            chipText.TextWrapping = TextWrapping.Wrap;
            if (off) chipText.Opacity = 0.55;
            var chip = new Border
            {
                Child = chipText, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3),
                Background = Brush(numeric ? "SelectionBrush" : "TrackBrush"), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            var name = Secondary(label);
            name.VerticalAlignment = VerticalAlignment.Center;
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(name);
            Grid.SetColumn(chip, 1);
            row.Children.Add(chip);
            if (!string.IsNullOrWhiteSpace(detail)) ToolTipService.SetToolTip(row, detail);
            card.Children.Add(row);
            count++;
        }
        return count == 0 ? null : (Card(card), count);
    }
}
