using System.Globalization;
using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private readonly List<RecallRowItem> recallRows = [];
    private readonly List<Action> recallTickUpdates = [];
    private bool recallShowAll;
    private string? recallMachineFilter;
    private string? recallSourceFilter;
    private ListView? recallListView;
    private TextBlock? recallRowCount;
    private TextBlock? recallEmptyRowsMessage;
    private GlassPane? recallEmptyRowsCard;

    private void ReleaseRecall()
    {
        recallRows.Clear();
        recallTickUpdates.Clear();
        if (recallListView is not null) recallListView.ItemsSource = null;
        recallListView = null;
        recallRowCount = null;
        recallEmptyRowsMessage = null;
        recallEmptyRowsCard = null;
    }

    private void TickRecall()
    {
        foreach (var update in recallTickUpdates) update();
        foreach (var row in recallRows) row.Tick(model.Now);
    }

    private UIElement BuildRecall()
    {
        ReleaseRecall();
        var data = model.Recall;
        if (data is null || !data.HasReport)
        {
            var description = data is { Errors.Count: > 0 }
                ? Stack(
                    Centered(Secondary("The Recall-A-Ledger task has not produced a report yet.")),
                    Centered(Secondary(string.Join("\n", data.Errors))))
                : (UIElement)Secondary("The Recall-A-Ledger task has not produced a report yet.");
            var action = data?.HtmlExists == true
                ? ActionButton("Open full report", () => OpenLocalFile(data.Paths.Html), "Open full Recall report")
                : ActionButton("Open settings", () => Navigate("Settings"));
            return Name(EmptyState("\uE81C", "No Recall report yet", description, action), "Recall");
        }

        var summary = data.Summary;
        var headerContent = new StackPanel
        {
            Spacing = 24,
            Margin = new Thickness(0, 0, 0, 16),
            MaxWidth = 1180,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // 1. Header: status badge, report age, STALE (>3h), and "Open full report" link.
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        statusRow.Children.Add(new StatusDot { Background = RecallStatusBrush(summary?.Status) });
        var statusText = Text(RecallStatusLabel(summary?.Status), "BodyStrong");
        statusText.FontSize = 12;
        statusRow.Children.Add(statusText);
        var statusBadge = Name(
            Card(statusRow, new Thickness(10, 3, 10, 3), GlassVariant.Thin, refracts: false, radius: 12),
            $"Recall status {RecallStatusLabel(summary?.Status)}");

        var ageLabel = Secondary("");
        ageLabel.VerticalAlignment = VerticalAlignment.Center;

        var staleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        staleRow.Children.Add(new StatusDot { Background = Brush("FailedBrush") });
        var staleText = Text("STALE", "BodyStrong");
        staleText.FontSize = 12;
        staleText.Foreground = Brush("FailedBrush");
        staleRow.Children.Add(staleText);
        var stalePill = Name(
            Card(staleRow, new Thickness(10, 3, 10, 3), GlassVariant.Thin, refracts: false, radius: 12),
            "STALE report, older than 3 hours");
        stalePill.Visibility = Visibility.Collapsed;

        void UpdateHeaderTiming()
        {
            var now = model.Now;
            string age = summary is null
                ? "Summary unavailable"
                : summary.GeneratedAt is { } generated
                    ? $"Updated {Formatters.Ago(generated, now)}"
                    : "Report time unavailable";
            int fileCount = summary?.Rows ?? data.Rows.Count;
            string? workerNote = summary?.WorkerReachable == false ? "Laptop B unreachable" : null;
            ageLabel.Text = Join(age, $"{fileCount:N0} files", workerNote);
            stalePill.Visibility = summary is not null && summary.IsStaleAt(now)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateHeaderTiming();
        recallTickUpdates.Add(UpdateHeaderTiming);

        var statusStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        statusStrip.Children.Add(statusBadge);
        statusStrip.Children.Add(ageLabel);
        statusStrip.Children.Add(stalePill);

        var openReport = ActionButton("Open full report", () => OpenLocalFile(data.Paths.Html), "Open full Recall report");
        openReport.IsEnabled = data.HtmlExists;
        openReport.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(openReport, data.HtmlExists ? data.Paths.Html : "Full report file not found.");

        var topRow = Columns(Star, GridLength.Auto, 12);
        topRow.Children.Add(Stack(Text("Recall", "Title"), statusStrip));
        Grid.SetColumn(openReport, 1);
        topRow.Children.Add(openReport);
        headerContent.Children.Add(topRow);

        if (data.Errors.Count > 0)
        {
            var readBar = Name(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "Partial report",
                Message = string.Join(" \u00b7 ", data.Errors)
            }, "Recall file read warning");
            Typography.SetNumeralAlignment(readBar, FontNumeralAlignment.Tabular);
            headerContent.Children.Add(readBar);
        }

        // 2. Red/amber flags as an InfoBar list.
        var activeFlags = (summary?.Flags ?? [])
            .Where(flag => flag.IsRedOrAmber)
            .OrderByDescending(flag => flag.IsRed)
            .ToArray();
        if (activeFlags.Length > 0)
        {
            var flagList = new StackPanel { Spacing = 8 };
            foreach (var flag in activeFlags)
            {
                string title = Join(
                    string.IsNullOrWhiteSpace(flag.Rule) ? (flag.IsRed ? "Red flag" : "Amber flag") : flag.Rule,
                    string.IsNullOrWhiteSpace(flag.Machine) ? null : $"Laptop {flag.Machine}",
                    flag.Count is int count ? $"{count:N0}" : null);
                var bar = Name(new InfoBar
                {
                    IsOpen = true,
                    IsClosable = false,
                    Severity = flag.IsRed ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    Title = title,
                    Message = flag.Message ?? ""
                }, $"{title}: {flag.Message}");
                Typography.SetNumeralAlignment(bar, FontNumeralAlignment.Tabular);
                flagList.Children.Add(bar);
            }
            headerContent.Children.Add(flagList);
        }

        // 3. Per machine (A, B) cards.
        if (summary is not null)
        {
            var machineCards = new ResponsiveCards(width => width >= 550 ? 2 : 1, 16);
            foreach (var machine in summary.MachineSummaries())
                machineCards.Children.Add(BuildMachineCard(machine, summary.WorkerReachable));
            headerContent.Children.Add(machineCards);
        }

        // 4 & 5. "Pending or stuck" header + filters.
        var filterSection = new StackPanel { Spacing = 10 };
        filterSection.Children.Add(Text("Pending or stuck", "Subtitle"));

        var filterGrid = new ResponsiveCards(width => width >= 640 ? 4 : 2, 8);
        bool updatingFilters = false;

        // Scope filter: Pending only / All rows
        var scopePicker = Name(new ListView
        {
            MaxHeight = 200, MinWidth = 176, SelectionMode = ListViewSelectionMode.Single,
            ItemsSource = new[] { "Pending only", "All rows" },
            SelectedIndex = recallShowAll ? 1 : 0,
            IsItemClickEnabled = true
        }, "Row status filter options");
        var scopeButton = RecallFilterButton(recallShowAll ? "Rows \u00b7 All rows" : "Rows \u00b7 Pending only", "Row status", scopePicker);
        scopePicker.SelectionChanged += (_, _) =>
        {
            if (updatingFilters) return;
            recallShowAll = scopePicker.SelectedIndex == 1;
            string label = recallShowAll ? "Rows \u00b7 All rows" : "Rows \u00b7 Pending only";
            scopeButton.Content = SingleLine(Secondary(label));
            ToolTipService.SetToolTip(scopeButton, label);
            ApplyFilters();
        };
        scopePicker.ItemClick += (_, args) =>
        {
            scopePicker.SelectedItem = args.ClickedItem;
            scopeButton.Flyout?.Hide();
        };
        filterGrid.Children.Add(RecallFilterCapsule(scopeButton));

        // Machine filter
        var machineOptions = data.Rows.Select(row => row.Machine)
            .Concat(summary?.Counts.Keys ?? [])
            .Append(recallMachineFilter ?? "")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Prepend("All")
            .ToArray();
        int machineIndex = string.IsNullOrWhiteSpace(recallMachineFilter) ? 0 : Math.Max(0,
            Array.FindIndex(machineOptions, 1, value => value.Equals(recallMachineFilter, StringComparison.OrdinalIgnoreCase)));
        var machinePicker = Name(new ListView
        {
            MaxHeight = 240, MinWidth = 176, SelectionMode = ListViewSelectionMode.Single,
            ItemsSource = machineOptions, SelectedIndex = machineIndex, IsItemClickEnabled = true
        }, "Machine filter options");
        string machineLabel = machineIndex > 0 ? $"Machine \u00b7 {machineOptions[machineIndex]}" : "Machine";
        var machineButton = RecallFilterButton(machineLabel, "Machine", machinePicker);
        machinePicker.SelectionChanged += (_, _) =>
        {
            if (updatingFilters) return;
            recallMachineFilter = machinePicker.SelectedIndex > 0 ? machinePicker.SelectedItem as string : null;
            string label = recallMachineFilter is null ? "Machine" : $"Machine \u00b7 {recallMachineFilter}";
            machineButton.Content = SingleLine(Secondary(label));
            ToolTipService.SetToolTip(machineButton, label);
            ApplyFilters();
        };
        machinePicker.ItemClick += (_, args) =>
        {
            machinePicker.SelectedItem = args.ClickedItem;
            machineButton.Flyout?.Hide();
        };
        filterGrid.Children.Add(RecallFilterCapsule(machineButton));

        // Source filter
        var sourceOptions = data.Rows.Select(row => row.Source)
            .Concat(summary?.Counts.Values.SelectMany(sources => sources.Keys) ?? [])
            .Append(recallSourceFilter ?? "")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Prepend("All")
            .ToArray();
        int sourceIndex = string.IsNullOrWhiteSpace(recallSourceFilter) ? 0 : Math.Max(0,
            Array.FindIndex(sourceOptions, 1, value => value.Equals(recallSourceFilter, StringComparison.OrdinalIgnoreCase)));
        var sourcePicker = Name(new ListView
        {
            MaxHeight = 260, MinWidth = 176, SelectionMode = ListViewSelectionMode.Single,
            ItemsSource = sourceOptions, SelectedIndex = sourceIndex, IsItemClickEnabled = true
        }, "Source filter options");
        string sourceLabel = sourceIndex > 0 ? $"Source \u00b7 {sourceOptions[sourceIndex]}" : "Source";
        var sourceButton = RecallFilterButton(sourceLabel, "Source", sourcePicker);
        sourcePicker.SelectionChanged += (_, _) =>
        {
            if (updatingFilters) return;
            recallSourceFilter = sourcePicker.SelectedIndex > 0 ? sourcePicker.SelectedItem as string : null;
            string label = recallSourceFilter is null ? "Source" : $"Source \u00b7 {recallSourceFilter}";
            sourceButton.Content = SingleLine(Secondary(label));
            ToolTipService.SetToolTip(sourceButton, label);
            ApplyFilters();
        };
        sourcePicker.ItemClick += (_, args) =>
        {
            sourcePicker.SelectedItem = args.ClickedItem;
            sourceButton.Flyout?.Hide();
        };
        filterGrid.Children.Add(RecallFilterCapsule(sourceButton));

        // Clear filters button
        var clear = Name(new GlassRowButton
        {
            Content = Secondary("Clear"), Height = 36, Padding = new Thickness(10, 0, 10, 0),
            Style = RowButtonStyle, CornerRadius = new CornerRadius(18)
        }, "Clear Recall filters");
        clear.Click += (_, _) =>
        {
            updatingFilters = true;
            try
            {
                recallShowAll = false;
                recallMachineFilter = null;
                recallSourceFilter = null;
                scopePicker.SelectedIndex = 0;
                machinePicker.SelectedIndex = 0;
                sourcePicker.SelectedIndex = 0;
                scopeButton.Content = SingleLine(Secondary("Rows \u00b7 Pending only"));
                machineButton.Content = SingleLine(Secondary("Machine"));
                sourceButton.Content = SingleLine(Secondary("Source"));
            }
            finally { updatingFilters = false; }
            ApplyFilters();
        };
        filterGrid.Children.Add(RecallFilterCapsule(clear));

        filterSection.Children.Add(filterGrid);
        recallRowCount = Secondary("");
        filterSection.Children.Add(recallRowCount);
        filterSection.Children.Add(BuildRecallColumnHeaders());
        headerContent.Children.Add(filterSection);

        recallEmptyRowsMessage = Secondary("No pending or stuck files.");
        recallEmptyRowsCard = Card(recallEmptyRowsMessage, new Thickness(16));
        recallEmptyRowsCard.MaxWidth = 1180;
        recallEmptyRowsCard.HorizontalAlignment = HorizontalAlignment.Stretch;
        recallEmptyRowsCard.Margin = new Thickness(0, 4, 0, 0);

        recallListView = Name(new ListView
        {
            Header = headerContent,
            Footer = recallEmptyRowsCard,
            ItemTemplate = (DataTemplate)Application.Current.Resources["RecallRowTemplate"],
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            ItemContainerStyle = (Style)Application.Current.Resources["GlassListItem"],
            Padding = new Thickness(32, 12, 32, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch
        }, "Recall");

        ApplyFilters();
        return recallListView;

        void ApplyFilters()
        {
            if (recallListView is null || recallRowCount is null || recallEmptyRowsCard is null || recallEmptyRowsMessage is null)
                return;
            var filtered = RecallFilter.Apply(data.Rows, pendingOnly: !recallShowAll,
                machine: recallMachineFilter, source: recallSourceFilter);
            recallRows.Clear();
            foreach (var row in filtered)
            {
                var item = new RecallRowItem(row) { StatusBrush = RecallRowStatusBrush(row) };
                item.Tick(model.Now);
                recallRows.Add(item);
            }
            recallListView.ItemsSource = recallRows.ToArray();

            if (data.Rows.Count == 0)
            {
                recallRowCount.Text = "Ledger CSV is unavailable or empty.";
                recallEmptyRowsMessage.Text = "No ledger CSV rows available.";
            }
            else if (!recallShowAll)
            {
                recallRowCount.Text = $"{recallRows.Count:N0} pending or stuck \u00b7 {data.Rows.Count:N0} total \u00b7 sorted by stuck_since";
                recallEmptyRowsMessage.Text = recallMachineFilter is null && recallSourceFilter is null
                    ? "All files are fully indexed."
                    : "No pending or stuck files match the selected filters.";
            }
            else
            {
                recallRowCount.Text = $"{recallRows.Count:N0} of {data.Rows.Count:N0} rows \u00b7 sorted by stuck_since";
                recallEmptyRowsMessage.Text = "No rows match the selected filters.";
            }
            recallEmptyRowsCard.Visibility = recallRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private GlassPane BuildMachineCard(RecallMachineSummary machine, bool? workerReachable)
    {
        var headingRow = Columns(Star, GridLength.Auto, 8);
        var titleGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleGroup.Children.Add(Text($"Laptop {machine.Machine}", "Subtitle"));
        if (machine.Machine.Equals("B", StringComparison.OrdinalIgnoreCase) && workerReachable == false)
        {
            var offline = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            offline.Children.Add(new StatusDot { Background = Brush("FailedBrush") });
            offline.Children.Add(Secondary("Unreachable"));
            titleGroup.Children.Add(offline);
        }
        headingRow.Children.Add(titleGroup);
        var totalLabel = Secondary($"{machine.TotalFiles:N0} files");
        totalLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(totalLabel, 1);
        headingRow.Children.Add(totalLabel);

        var fields = KeyValueGrid();

        // Delivery: sent/acked vs pending
        string deliveryText;
        if (machine.TotalFiles == 0)
        {
            deliveryText = "No files";
        }
        else
        {
            var parts = new List<string>();
            if (machine.DeliveredAcked > 0 || machine.DeliveredLocal == 0)
                parts.Add($"{machine.DeliveredAcked:N0} acked");
            if (machine.DeliveredLocal > 0)
                parts.Add($"{machine.DeliveredLocal:N0} local");
            if (machine.DeliveredSent > 0)
                parts.Add($"{machine.DeliveredSent:N0} sent");
            int unsentPending = machine.DeliveredSent > 0
                ? Math.Max(0, machine.DeliveredPending - machine.DeliveredSent)
                : machine.DeliveredPending;
            parts.Add($"{unsentPending:N0} pending");
            deliveryText = string.Join(" \u00b7 ", parts);
        }
        var deliveryDot = machine.TotalFiles == 0 ? "DoneBrush"
            : machine.DeliveredPending > 0 ? "WaitingBrush" : "RunningBrush";
        AddField(fields, "Delivery", StatusLine(deliveryDot, deliveryText));

        // Indexed vs behind or overdue
        string indexedText = machine.TotalFiles == 0
            ? "No files"
            : $"{machine.Indexed:N0} indexed \u00b7 {machine.IndexedBehind:N0} behind \u00b7 {machine.Overdue:N0} overdue";
        var indexedDot = machine.TotalFiles == 0 ? "DoneBrush"
            : machine.Overdue > 0 ? "FailedBrush"
            : machine.IndexedBehind > 0 ? "WaitingBrush" : "RunningBrush";
        AddField(fields, "Indexed", StatusLine(indexedDot, indexedText));

        if (machine.Sources.Count > 0)
        {
            string sourceSummary = string.Join(" \u00b7 ", machine.Sources
                .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"{item.Key} {item.Value.Files:N0}"));
            AddField(fields, "Sources", Text(sourceSummary, "Caption"));
        }

        AddTimeField(fields, "Last capture", machine.LastCapture);
        AddTimeField(fields, "Last push", machine.LastPush);
        AddTimeField(fields, "Last ingest", machine.LastIngest);

        return Card(Stack(headingRow, fields), lift: true);

        FrameworkElement StatusLine(string brushKey, string text)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new StatusDot { Background = Brush(brushKey) });
            var label = Text(text);
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            return row;
        }

        void AddTimeField(Grid target, string label, DateTimeOffset? time)
        {
            var value = Text("");
            void RefreshTime() => value.Text = FormatRecallTimestamp(time, model.Now);
            RefreshTime();
            if (time is not null) recallTickUpdates.Add(RefreshTime);
            AddField(target, label, value);
        }
    }

    private static Grid BuildRecallColumnHeaders()
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 0, 14, 0) };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(7) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(136) });
        grid.ColumnDefinitions.Add(new() { Width = Star });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(68) });

        var machineSource = Secondary("Machine / Source");
        Grid.SetColumn(machineSource, 1);
        grid.Children.Add(machineSource);

        var path = Secondary("Path");
        Grid.SetColumn(path, 2);
        grid.Children.Add(path);

        var step = Secondary("Stuck step");
        Grid.SetColumn(step, 3);
        grid.Children.Add(step);

        var age = Secondary("Age");
        age.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(age, 4);
        grid.Children.Add(age);

        return grid;
    }

    private static TextBlock Centered(TextBlock text)
    {
        text.TextAlignment = TextAlignment.Center;
        return text;
    }

    private static GlassPane RecallFilterCapsule(Button button) =>
        Card(button, new Thickness(0), GlassVariant.Thin, refracts: false, radius: 18);

    private static Button RecallFilterButton(string label, string accessiblePrefix, UIElement options)
    {
        var flyout = new Flyout
        {
            Content = Card(options, new Thickness(12), GlassVariant.Thick),
            AreOpenCloseAnimationsEnabled = VisualPreferences.Animate,
            FlyoutPresenterStyle = (Style)Application.Current.Resources["GlassFlyoutPresenter"]
        };
        var button = Name(new GlassRowButton
        {
            Content = SingleLine(Secondary(label)), Flyout = flyout, Height = 36,
            Padding = new Thickness(10, 0, 10, 0), Style = RowButtonStyle,
            CornerRadius = new CornerRadius(18)
        }, accessiblePrefix + " filter");
        ToolTipService.SetToolTip(button, label);
        flyout.Opening += (_, _) => flyout.AreOpenCloseAnimationsEnabled = VisualPreferences.Animate;
        return button;
    }

    private Brush? RecallStatusBrush(string? status) => Brush(status?.Trim().ToLowerInvariant() switch
    {
        "green" or "ok" => "RunningBrush",
        "amber" or "yellow" or "warning" or "warn" => "WaitingBrush",
        "red" or "error" or "critical" => "FailedBrush",
        _ => "DoneBrush"
    });

    private Brush? RecallRowStatusBrush(RecallLedgerRow row) => Brush(
        row.Overdue ? "FailedBrush" :
        row.IsPending ? "WaitingBrush" :
        "RunningBrush");

    private static string RecallStatusLabel(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "green" => "Green",
        "amber" => "Amber",
        "red" => "Red",
        string other when other.Length > 0 => char.ToUpperInvariant(other[0]) + other[1..],
        _ => "Unknown"
    };

    private static string FormatRecallTimestamp(DateTimeOffset? value, DateTimeOffset now) =>
        value is { } time
            ? $"{Formatters.Ago(time, now)} ({time.ToLocalTime().ToString("dd MMM, HH:mm", CultureInfo.InvariantCulture)})"
            : "\u2014";
}
