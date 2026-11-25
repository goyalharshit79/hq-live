using HqLive.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private readonly List<RunRow> historyRows = [];
    private readonly Dictionary<string, ComboBox> filters = new();
    private int historyVersion;
    private DispatcherQueueTimer? searchDebounce;
    private TextBox? search;
    private CalendarDatePicker? from;
    private CalendarDatePicker? through;
    private ListView? results;
    private TextBlock? resultStatus;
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

        search = Name(new TextBox { PlaceholderText = "Search titles, projects and excerpts" }, "Search run history");
        search.TextChanged += (_, _) => ScheduleHistory();
        var filterGrid = new Grid { RowSpacing = 8, ColumnSpacing = 8 };
        for (int i = 0; i < 4; i++) filterGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        filterGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filterGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.Clear();
        string[] names = ["Tool", "Machine", "Project", "Status", "Model"];
        for (int i = 0; i < names.Length; i++)
        {
            string name = names[i];
            var picker = Name(new ComboBox { Header = name, HorizontalAlignment = HorizontalAlignment.Stretch }, name + " filter");
            picker.ItemsSource = new[] { "All" };
            picker.SelectedIndex = 0;
            picker.SelectionChanged += (_, _) => ScheduleHistory();
            filters.Add(name, picker);
            Place(picker, i);
        }
        from = Numeric(Name(new CalendarDatePicker { Header = "From", HorizontalAlignment = HorizontalAlignment.Stretch }, "History start date"));
        through = Numeric(Name(new CalendarDatePicker { Header = "Through", HorizontalAlignment = HorizontalAlignment.Stretch }, "History end date"));
        from.DateChanged += (_, _) => ScheduleHistory();
        through.DateChanged += (_, _) => ScheduleHistory();
        Place(from, 5);
        Place(through, 6);
        Place(ActionButton("Clear", () =>
        {
            search.Text = "";
            foreach (var picker in filters.Values) picker.SelectedIndex = 0;
            from.Date = through.Date = null;
            ScheduleHistory();
        }, "Clear history filters"), 7);
        resultStatus = Text("Reading history…", "Caption");
        var header = Stack(Text("Agents", "Title"), search, filterGrid, resultStatus);
        results = Name(new ListView
        {
            ItemTemplate = RunTemplate, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None
        }, "Run search results");
        results.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is RunRow row)
                OpenDetail(row.Run, results.ContainerFromItem(row) as UIElement ?? results);
        };

        var page = new Grid { Padding = new Thickness(20, 12, 20, 12), RowSpacing = 8 };
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        page.Children.Add(header);
        Grid.SetRow(results, 1);
        page.Children.Add(results);
        _ = QueryHistoryAsync();
        return page;

        void Place(FrameworkElement element, int index)
        {
            Grid.SetRow(element, index / 4);
            Grid.SetColumn(element, index % 4);
            filterGrid.Children.Add(element);
        }
    }

    private void SearchTick(DispatcherQueueTimer sender, object args) => _ = QueryHistoryAsync();

    private void ScheduleHistory()
    {
        if (updatingFacets || searchDebounce is null) return;
        searchDebounce.Stop();
        searchDebounce.Start();
    }

    private async Task QueryHistoryAsync()
    {
        if (currentPage != "Agents" || search is null || results is null || resultStatus is null) return;
        int version = ++historyVersion;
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

            var frame = await Task.Run(() => (repository.Search(filter), repository.Facets()));
            if (version != historyVersion || currentPage != "Agents") return;
            SetRows(frame.Item1, frame.Item1.Count == 0 ? "No matching runs." : $"{frame.Item1.Count} runs · newest updated first");
            UpdateFacets(frame.Item2);
        }
        catch (Exception error) when (LiveViewModel.IsReadError(error))
        {
            if (version == historyVersion) SetRows([], $"History unavailable · {error.Message}");
        }

        string? Filter(string name) => filters[name].SelectedIndex > 0 ? filters[name].SelectedItem as string : null;

        void SetRows(IReadOnlyList<Run> runs, string status)
        {
            resultStatus.Text = status;
            if (historyRows.Select(row => row.Run with { Models = [], Children = [] })
                    .SequenceEqual(runs.Select(run => run with { Models = [], Children = [] }))) return;
            historyRows.Clear();
            historyRows.AddRange(runs.Select(run => Row(run)));
            results.ItemsSource = historyRows.ToArray();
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

    private async void OpenDetail(Run run, UIElement? origin = null)
    {
        var latest = model.Snapshot?.Runs.FirstOrDefault(item => item.Id == run.Id);
        run = latest ?? run;
        if (origin is not null) detailOrigin = origin;
        int version = ++detailVersion;
        detailRun = run;
        DetailBody.Children.Clear();
        DetailScroll.ChangeView(null, 0, null, true);
        var close = ActionButton("Close", () => DetailSplit.IsPaneOpen = false, "Close run details");
        DetailBody.Children.Add(close);
        DetailBody.Children.Add(Text(run.DisplayTitle, "Title"));
        DetailBody.Children.Add(Stack(Text("ID", "BodyStrong"), Text(run.Id, mono: true),
            ActionButton("Copy ID", () => Copy(run.Id))));
        DetailBody.Children.Add(Card(Stack(
            Text("Run", "Subtitle"),
            Field("Tool", run.Tool is null ? null : ToolName(run.Tool)), Field("Kind", run.Kind), Field("Machine", run.Machine),
            Field("Status", string.Join(" · ", new[] { run.Status, run.StatusDetail }.Where(value => value is not null))),
            Field("Project", run.Project), Field("Working directory", run.Cwd, mono: true), Field("Branch", run.Branch),
            Field("Models", run.Models.Count > 0 ? string.Join(", ", run.Models) : run.Model),
            Field("Effort", run.Effort), Field("Entrypoint", run.Entrypoint),
            Field("Started", FullTime(run.StartedAt)), Field("Ended", FullTime(run.EndedAt)),
            Stack(Text("Duration", "Caption"), detailElapsed = Text(DurationFor(run))))));
        var tokens = run.Tokens;
        DetailBody.Children.Add(Card(Stack(Text("Usage", "Subtitle"), Field("Input", tokens.Input.ToString("N0")),
            Field("Output", tokens.Output.ToString("N0")), Field("Cache read", tokens.CacheRead.ToString("N0")),
            Field("Cache write", tokens.CacheWrite.ToString("N0")), Field("Reasoning", tokens.Reasoning.ToString("N0")),
            Field("Total tokens", tokens.Total.ToString("N0")), Field("Cost estimate", Formatters.Cost(run.CostUsd)),
            Field("Tool calls", run.ToolCalls.ToString("N0")))));
        var relationships = Stack(Text("Related runs", "Subtitle"));
        DetailBody.Children.Add(Card(relationships));
        DetailBody.Children.Add(Card(Stack(Text("Task excerpt", "Subtitle"), Text(run.TaskExcerpt))));
        DetailBody.Children.Add(Card(Stack(Text("Report excerpt", "Subtitle"), Text(run.ReportExcerpt))));
        var source = Stack(Text("Source file", "Subtitle"), Text(run.SourcePath, mono: true));
        if (!string.IsNullOrWhiteSpace(run.SourcePath))
        {
            source.Children.Add(ActionButton("Copy path", () => Copy(run.SourcePath)));
            source.Children.Add(ActionButton("Open folder", () => OpenExplorer(run.SourcePath, selectFile: true), "Open source folder"));
        }
        DetailBody.Children.Add(Card(source));
        DetailSplit.IsPaneOpen = true;
        close.Loaded += (_, _) => close.Focus(FocusState.Programmatic);
        close.Focus(FocusState.Programmatic);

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
        if (version != detailVersion || !DetailSplit.IsPaneOpen) return;
        if (run.ParentId is { } parentId) AddRelated("Parent", parentId);
        foreach (string id in run.Children.Concat(lookup.Values.Where(item => item.ParentId == run.Id).Select(item => item.Id)).Distinct())
            AddRelated("Child", id);
        if (relationships.Children.Count == 1) relationships.Children.Add(Text("No related runs."));

        void AddRelated(string relation, string id)
        {
            if (lookup.GetValueOrDefault(id) is { } target)
                relationships.Children.Add(ActionButton($"{relation} · {target.DisplayTitle}", () => OpenDetail(target)));
            else
                relationships.Children.Add(Stack(Text(relation, "Caption"), Text(id, mono: true)));
        }
    }

    private static UIElement Field(string label, string? value, bool mono = false) =>
        Stack(Text(label, "Caption"), Text(string.IsNullOrEmpty(value) ? "—" : value, mono: mono));

    private static string? FullTime(DateTimeOffset? date) => date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
}
