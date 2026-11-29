using HqLive.App.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private const int HistoryPageSize = 50;
    private readonly List<RunRow> historyRows = [];
    private int historyOffset;
    private DateOnly historyGroupDay;
    private Button? olderRuns;
    private Button? newerRuns;
    private StackPanel? historyPaging;
    private readonly Dictionary<string, ListView> filters = new();
    private int historyVersion;
    private DispatcherQueueTimer? searchDebounce;
    private TextBox? search;
    private CalendarDatePicker? from;
    private CalendarDatePicker? through;
    private ListView? results;
    private TextBlock? resultStatus;
    private GlassPane? emptyHistory;
    private GlassPane? historyList;
    private TextBlock? emptyHistoryMessage;
    private bool updatingFacets;
    private Run? detailRun;
    private TextBlock? detailElapsed;

    private UIElement BuildAgents()
    {
        searchDebounce ??= DispatcherQueue.CreateTimer();
        searchDebounce.Stop();
        searchDebounce.Interval = TimeSpan.FromMilliseconds(250);
        searchDebounce.IsRepeating = false;
        searchDebounce.Tick -= SearchTick;
        searchDebounce.Tick += SearchTick;

        search = Numeric(Name(new TextBox
        {
            PlaceholderText = "Search titles, projects and excerpts", BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(20), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        }, "Search run history"));
        search.TextChanged += (_, _) => ScheduleHistory();
        var filterGrid = new ResponsiveCards(width => width >= 720 ? 7 : width >= 480 ? 4 : 3, 8);
        filters.Clear();
        foreach (string name in new[] { "Tool", "Machine", "Project", "Status", "Model" })
        {
            var picker = Name(new ListView
            {
                MaxHeight = 320, MinWidth = 176, SelectionMode = ListViewSelectionMode.Single,
                ItemsSource = new[] { "All" }, SelectedIndex = 0, IsItemClickEnabled = true
            }, name + " filter options");
            filters.Add(name, picker);
            var trigger = FilterButton(name, picker);
            picker.SelectionChanged += (_, _) =>
            {
                string label = picker.SelectedIndex > 0 ? $"{name} \u00b7 {picker.SelectedItem}" : name;
                trigger.Content = SingleLine(Secondary(label));
                ToolTipService.SetToolTip(trigger, label);
                ScheduleHistory();
            };
            picker.ItemClick += (_, args) =>
            {
                picker.SelectedItem = args.ClickedItem;
                trigger.Flyout.Hide();
            };
            filterGrid.Children.Add(FilterCapsule(trigger));
        }
        from = Numeric(Name(new CalendarDatePicker { Header = "From" }, "History start date"));
        through = Numeric(Name(new CalendarDatePicker { Header = "Through" }, "History end date"));
        var date = FilterButton("Date", Stack(from, through));
        from.DateChanged += (_, _) => DateChanged();
        through.DateChanged += (_, _) => DateChanged();
        filterGrid.Children.Add(FilterCapsule(date));
        var clear = Name(new GlassRowButton { Content = "Clear" }, "Clear history filters");
        clear.Click += (_, _) =>
        {
            search.Text = "";
            foreach (var picker in filters.Values) picker.SelectedIndex = 0;
            from.Date = through.Date = null;
            ScheduleHistory();
        };
        clear.Style = RowButtonStyle;
        clear.CornerRadius = new CornerRadius(18);
        filterGrid.Children.Add(FilterCapsule(clear));
        resultStatus = Secondary("Reading history\u2026");
        newerRuns = ActionButton("Newer", () => _ = QueryHistoryAsync(Math.Max(0, historyOffset - HistoryPageSize)), "Newer runs");
        olderRuns = ActionButton("Older", () => _ = QueryHistoryAsync(historyOffset + HistoryPageSize), "Older runs");
        newerRuns.IsEnabled = olderRuns.IsEnabled = false;
        var paging = historyPaging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        paging.Children.Add(newerRuns);
        paging.Children.Add(olderRuns);
        paging.Visibility = Visibility.Collapsed;
        var header = Stack(Text("Agents", "Title"),
            Card(search, new Thickness(4), GlassVariant.Thin, refracts: false, radius: 22), filterGrid, resultStatus, paging);

        results = Name(new ListView
        {
            ItemTemplate = RunTemplate, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
            ItemsPanel = (ItemsPanelTemplate)Application.Current.Resources["HistoryItemsPanel"],
            ItemContainerStyle = (Style)Application.Current.Resources["GlassListItem"]
        }, "Run search results");
        results.GroupStyle.Add(new GroupStyle
        {
            HeaderTemplate = (DataTemplate)Application.Current.Resources["HistoryDayHeader"]
        });
        results.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is RunRow row)
                OpenDetail(row.Run, results.ContainerFromItem(row) as UIElement ?? results);
        };
        results.KeyDown += (_, args) =>
        {
            if (args.Handled || args.Key != Windows.System.VirtualKey.Enter ||
                FocusManagerForResults() is not ListViewItem { Content: RunRow row } item) return;
            OpenDetail(row.Run, item);
            args.Handled = true;
        };

        var page = new Grid { Margin = new Thickness(32, 12, 32, 24), MaxWidth = 1180, RowSpacing = 16 };
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = Star });
        page.Children.Add(header);
        historyList = Card(results, new Thickness(0, 4, 0, 4));
        Grid.SetRow(historyList, 1);
        page.Children.Add(historyList);
        emptyHistoryMessage = Secondary("");
        var retry = Name(new Button { Content = "Refresh history" }, "Refresh history");
        retry.Click += async (_, _) => await QueryHistoryAsync();
        emptyHistory = EmptyState("\uE721", "No runs to show", emptyHistoryMessage, retry);
        emptyHistory.Visibility = Visibility.Collapsed;
        Grid.SetRow(emptyHistory, 1);
        page.Children.Add(emptyHistory);
        return page;

        object? FocusManagerForResults() => results.XamlRoot is { } root
            ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) : null;

        void DateChanged()
        {
            date.Content = Secondary(from.Date.HasValue || through.Date.HasValue ? "Date \u00b7 filtered" : "Date");
            ScheduleHistory();
        }

        static GlassPane FilterCapsule(Button button) =>
            Card(button, new Thickness(0), GlassVariant.Thin, refracts: false, radius: 18);

        static Button FilterButton(string label, UIElement options)
        {
            var flyout = new Flyout
            {
                Content = Card(options, new Thickness(12), GlassVariant.Thick),
                AreOpenCloseAnimationsEnabled = VisualPreferences.Animate,
                FlyoutPresenterStyle = (Style)Application.Current.Resources["GlassFlyoutPresenter"]
            };
            var button = Name(new GlassRowButton
            {
                Content = Secondary(label), Flyout = flyout, Height = 36, Padding = new Thickness(10, 0, 10, 0),
                Style = RowButtonStyle, CornerRadius = new CornerRadius(18)
            }, label + " filter");
            flyout.Opening += (_, _) => flyout.AreOpenCloseAnimationsEnabled = VisualPreferences.Animate;
            return button;
        }
    }

    private void ReleaseHistory()
    {
        historyVersion++;
        searchDebounce?.Stop();
        historyRows.Clear();
        filters.Clear();
        if (results is not null) results.ItemsSource = null;
        results = null;
        search = null;
        from = through = null;
        resultStatus = emptyHistoryMessage = null;
        emptyHistory = historyList = null;
        olderRuns = newerRuns = null;
        historyPaging = null;
        historyOffset = 0;
        historyGroupDay = default;
    }

    private sealed class HistoryDay(string heading, IEnumerable<RunRow> rows) : List<RunRow>(rows)
    {
        public string Heading { get; } = heading;
    }

    private void SearchTick(DispatcherQueueTimer sender, object args) => _ = QueryHistoryAsync();

    private void ScheduleHistory()
    {
        if (updatingFacets || searchDebounce is null) return;
        historyVersion++;
        historyOffset = 0;
        searchDebounce.Stop();
        searchDebounce.Start();
    }

    private async Task QueryHistoryAsync(int offset = 0)
    {
        if (currentPage != "Agents" || search is null || results is null || resultStatus is null) return;
        int version = ++historyVersion;
        var previous = newerRuns!;
        var next = olderRuns!;
        previous.IsEnabled = next.IsEnabled = false;
        string path = model.HistoryPath;
        var fromDay = from?.Date is { } start ? DateOnly.FromDateTime(start.DateTime) : (DateOnly?)null;
        var throughDay = through?.Date is { } end ? DateOnly.FromDateTime(end.DateTime) : (DateOnly?)null;
        var filter = new RunFilter(search.Text, Filter("Tool"), Filter("Machine"), Filter("Project"), Filter("Status"),
            Filter("Model"), fromDay, throughDay);
        var repository = new HistoryRepository(path);

        try
        {
            if (!repository.Exists)
            {
                SetRows([], "History is unavailable. The collector creates usage.sqlite.");
                UpdateFacets([]);
                return;
            }
            if (fromDay > throughDay)
            {
                SetRows([], "The start date must be on or before the end date.");
                return;
            }

            var frame = await Task.Run(() => (Page: repository.SearchPage(filter, HistoryPageSize, offset), Facets: repository.Facets()));
            if (version != historyVersion || currentPage != "Agents") return;
            if (frame.Page.Runs.Count == 0 && offset > 0)
            {
                await QueryHistoryAsync();
                return;
            }
            historyOffset = offset;
            previous.IsEnabled = offset > 0;
            next.IsEnabled = frame.Page.HasMore;
            string range = offset == 0 && !frame.Page.HasMore ? $"{frame.Page.Runs.Count} runs" :
                $"Runs {offset + 1}–{offset + frame.Page.Runs.Count}";
            SetRows(frame.Page.Runs, frame.Page.Runs.Count == 0 ? "No matching runs." : $"{range} · newest updated first");
            UpdateFacets(frame.Facets);
        }
        catch (Exception error) when (LiveViewModel.IsReadError(error))
        {
            if (version == historyVersion) SetRows([], $"History unavailable · {error.Message}");
        }

        string? Filter(string name) => filters[name].SelectedIndex > 0 ? filters[name].SelectedItem as string : null;

        void SetRows(IReadOnlyList<Run> runs, string status)
        {
            resultStatus.Text = status;
            historyPaging!.Visibility = previous.IsEnabled || next.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            bool any = runs.Count > 0;
            if (emptyHistory is not null && emptyHistoryMessage is not null && historyList is not null)
            {
                emptyHistoryMessage.Text = status;
                resultStatus.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                historyList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                emptyHistory.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            }
            var today = DateOnly.FromDateTime(model.Now.LocalDateTime);
            if (historyGroupDay == today && historyRows.Select(row => row.Run with { Models = [], Children = [] })
                    .SequenceEqual(runs.Select(run => run with { Models = [], Children = [] }))) return;
            historyRows.Clear();
            historyRows.AddRange(runs.Select(run => Row(run)));
            historyGroupDay = today;
            var groups = historyRows.GroupBy(row => (row.Run.UpdatedAt ?? row.Run.EndedAt ?? row.Run.StartedAt)
                    ?.LocalDateTime is { } date ? DateOnly.FromDateTime(date) : (DateOnly?)null)
                .Select(day => new HistoryDay(day.Key == today ? "Today" : day.Key == today.AddDays(-1) ? "Yesterday" :
                    day.Key?.ToString("ddd d MMM") ?? "Unknown date", day)).ToArray();
            results.ItemsSource = new CollectionViewSource { Source = groups, IsSourceGrouped = true }.View;
        }

        void UpdateFacets(IReadOnlyList<HistoryFacet> rows)
        {
            updatingFacets = true;
            try
            {
                Set("Tool", rows.Select(row => row.Tool));
                Set("Machine", rows.Select(row => row.Machine));
                Set("Project", rows.Select(row => row.Project));
                Set("Status", rows.Select(row => row.Status));
                Set("Model", rows.Select(row => row.Model));
            }
            finally { updatingFacets = false; }

            void Set(string name, IEnumerable<string> values)
            {
                var picker = filters[name];
                var selected = Filter(name);
                var options = values.Append(selected ?? "").Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Prepend("All").ToArray();
                if (picker.ItemsSource is IEnumerable<string> old && old.SequenceEqual(options)) return;
                picker.ItemsSource = options;
                picker.SelectedIndex = selected is null ? 0 : Math.Max(0,
                    Array.FindIndex(options, 1, value => value.Equals(selected, StringComparison.OrdinalIgnoreCase)));
            }
        }
    }

    private void OpenHandoff(Run parent, Run child, UIElement origin)
    {
        var handoff = CanvasHandoff.FromRuns(parent, child, model.Now);
        detailOrigin = origin;
        detailVersion++;
        detailRun = child;
        DetailTitle.Text = "Handoff";
        DetailBody.Children.Clear();
        DetailScroll.ChangeView(null, 0, null, true);
        var fields = KeyValueGrid();
        AddField(fields, "From", Selectable(handoff.From));
        AddField(fields, "To", Selectable(handoff.To));
        AddField(fields, "Launched at", Selectable(FullTime(handoff.LaunchedAt)));
        AddField(fields, "Finished at", Selectable(FullTime(handoff.FinishedAt)));
        AddField(fields, "Duration", detailElapsed = Selectable(Formatters.Duration(handoff.DurationSeconds)));
        if (!child.IsActive) detailElapsed = null;
        AddField(fields, "Model", Selectable(handoff.Model));
        AddField(fields, "Tokens", Selectable(handoff.Tokens.Total.ToString("N0")));
        DetailBody.Children.Add(Card(fields));
        DetailBody.Children.Add(Card(Stack(Text(handoff.BriefLabel, "Subtitle"), Selectable(handoff.Brief))));
        DetailBody.Children.Add(Card(Stack(Text("Result returned", "Subtitle"), Selectable(handoff.Result))));
        ShowDetail();
    }

    private async void OpenDetail(Run run, UIElement? origin = null)
    {
        var latest = model.Snapshot?.Runs.FirstOrDefault(item => item.Id == run.Id);
        run = latest ?? run;
        if (origin is not null) detailOrigin = origin;
        int version = ++detailVersion;
        detailRun = run;
        DetailBody.Children.Clear();
        DetailScroll.ChangeView(null, 0, null, true);
        DetailTitle.Text = run.DisplayTitle;
        var idValue = Columns(Star, GridLength.Auto, 4);
        idValue.Children.Add(Selectable(run.Id, mono: true));
        var copyId = Name(new Button
        {
            Content = new FontIcon { FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons"), Glyph = "\uE8C8", FontSize = 14 },
            Width = 32, Height = 32, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top
        }, "Copy ID");
        ToolTipService.SetToolTip(copyId, "Copy ID");
        copyId.Click += (_, _) => Copy(run.Id);
        Grid.SetColumn(copyId, 1);
        idValue.Children.Add(copyId);

        var runFields = KeyValueGrid();
        AddField(runFields, "ID", idValue);
        AddField(runFields, "Tool", Selectable(run.Tool is null ? null : ToolName(run.Tool)));
        AddField(runFields, "Kind", Selectable(run.Kind));
        AddField(runFields, "Machine", Selectable(run.Machine));
        AddField(runFields, "Status", Selectable(Join(run.Status, run.StatusDetail)));
        AddField(runFields, "Project", Selectable(run.Project));
        AddField(runFields, "Working directory", Selectable(run.Cwd, mono: true));
        AddField(runFields, "Branch", Selectable(run.Branch));
        AddField(runFields, "Models", Selectable(run.Models.Count > 0 ? string.Join(", ", run.Models) : run.Model));
        AddField(runFields, "Effort", Selectable(run.Effort));
        AddField(runFields, "Entrypoint", Selectable(run.Entrypoint));
        AddField(runFields, "Tool calls", Selectable(run.ToolCalls.ToString("N0")));
        DetailBody.Children.Add(Card(Stack(Text("Run", "Subtitle"), runFields)));

        var timing = KeyValueGrid();
        AddField(timing, "Started", Selectable(FullTime(run.StartedAt)));
        AddField(timing, "Ended", Selectable(FullTime(run.EndedAt)));
        AddField(timing, "Duration", detailElapsed = Selectable(DurationFor(run)));
        DetailBody.Children.Add(Card(Stack(Text("Timing", "Subtitle"), timing)));

        var tokens = run.Tokens;
        var usage = KeyValueGrid();
        AddAmount("Input", tokens.Input.ToString("N0"));
        AddAmount("Output", tokens.Output.ToString("N0"));
        AddAmount("Cache read", tokens.CacheRead.ToString("N0"));
        AddAmount("Cache write", tokens.CacheWrite.ToString("N0"));
        AddAmount("Reasoning", tokens.Reasoning.ToString("N0"));
        AddAmount("Total", tokens.Total.ToString("N0"), "BodyStrong");
        AddAmount("Cost estimate", Formatters.Cost(run.CostUsd));
        DetailBody.Children.Add(Card(Stack(Text("Tokens", "Subtitle"), usage)));

        var relationships = Stack(Text("Agent tree", "Subtitle"));
        DetailBody.Children.Add(Card(relationships));
        DetailBody.Children.Add(Card(Stack(Text("Task excerpt", "Subtitle"), Selectable(run.TaskExcerpt))));
        DetailBody.Children.Add(Card(Stack(Text("Final report excerpt", "Subtitle"), Selectable(run.ReportExcerpt))));
        var source = Stack(Text("Source file", "Subtitle"), Selectable(run.SourcePath, mono: true));
        if (!string.IsNullOrWhiteSpace(run.SourcePath))
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(ActionButton("Copy", () => Copy(run.SourcePath), "Copy source path"));
            actions.Children.Add(ActionButton("Open folder", () => OpenExplorer(run.SourcePath, selectFile: true), "Open source folder"));
            source.Children.Add(actions);
        }
        DetailBody.Children.Add(Card(source));
        ShowDetail();

        void AddAmount(string label, string amount, string style = "Body")
        {
            var value = Selectable(amount, style);
            value.TextAlignment = TextAlignment.Right;
            AddField(usage, label, value);
        }

        var lookup = new Dictionary<string, Run>();
        foreach (var item in model.Snapshot?.Runs ?? []) lookup.TryAdd(item.Id, item);
        var repository = new HistoryRepository(model.HistoryPath);
        if (repository.Exists)
        {
            try
            {
                var related = await Task.Run(() => repository.Related(run.Id)
                    .Concat(run.ParentId is { } parent ? repository.Related(parent) : []).ToArray());
                foreach (var item in related) lookup.TryAdd(item.Id, item);
            }
            catch (Exception error) when (LiveViewModel.IsReadError(error)) { }
        }
        if (version != detailVersion || !DetailIsOpen) return;
        if (run.ParentId is { } parentId) AddRelated("Parent", parentId);
        foreach (string id in run.Children.Concat(lookup.Values.Where(item => item.ParentId == run.Id).Select(item => item.Id)).Distinct())
            AddRelated("Child", id);
        if (relationships.Children.Count == 1) relationships.Children.Add(Text("No related runs."));

        void AddRelated(string relation, string id)
        {
            if (lookup.GetValueOrDefault(id) is { } target)
            {
                string label = $"{relation} · {target.DisplayTitle}";
                var link = ActionButton(label, () => OpenDetail(target));
                link.Content = Text(label);
                link.HorizontalAlignment = HorizontalAlignment.Stretch;
                relationships.Children.Add(link);
            }
            else
                relationships.Children.Add(Stack(Secondary(relation), Selectable(id, mono: true)));
        }
    }

    private static Grid KeyValueGrid()
    {
        var grid = Columns(new GridLength(130), Star);
        grid.RowSpacing = 4;
        return grid;
    }

    private void AddField(Grid grid, string label, FrameworkElement value)
    {
        if (grid.RowDefinitions.Count > 0)
        {
            var divider = Divider();
            Grid.SetRow(divider, grid.RowDefinitions.Count);
            Grid.SetColumnSpan(divider, 2);
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.Children.Add(divider);
        }
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var name = Secondary(label);
        name.Margin = new Thickness(0, 2, 0, 0);
        Grid.SetRow(name, row);
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);
        grid.Children.Add(name);
        grid.Children.Add(value);
    }

    private static TextBlock Selectable(string? value, string style = "Body", bool mono = false)
    {
        var text = Text(string.IsNullOrWhiteSpace(value) ? "—" : value, style, mono);
        text.IsTextSelectionEnabled = true;
        return text;
    }

    private static string? FullTime(DateTimeOffset? date) => date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
}
