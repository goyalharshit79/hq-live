using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Run = HqLive.Core.Run;

namespace HqLive.App;

internal sealed partial class MainWindow : Window
{
    private readonly LiveViewModel model;
    private readonly List<RunRow> liveRows = [];
    private string currentPage = "Overview";
    private bool applicationQuitting;
    private UIElement? detailOrigin;
    private int detailVersion;
    private TextBlock? liveLabel;
    private FrameworkElement? staleBadge;
    private TextBlock? collectorMessage;
    private bool recentExpanded;
    private bool pageRefreshPending;
    private bool hidden;
    public bool HideOnClose { get; set; }

    public MainWindow(LiveViewModel model)
    {
        this.model = model;
        InitializeComponent();
        Title = "HQ Live";
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Controls.VisualPreferences.NotifyDeactivated();
        };
        ApplyTheme();
        SystemBackdrop = new LiveAcrylicBackdrop();
        BuildSidebar();
        BuildDetailSheet();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragBar);
        ConfigureWindow();
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) =>
        {
            if (!DetailIsOpen) return;
            CloseDetail();
            args.Handled = true;
        };
        Root.KeyboardAccelerators.Add(escape);
        Root.ActualThemeChanged += (_, _) =>
        {
            ApplyCaptionColors();
            UpdateNavigation();
            foreach (var row in liveRows.Concat(historyRows)) row.StatusBrush = StatusBrush(row.Run.Status);
            foreach (var row in recallRows) row.StatusBrush = RecallRowStatusBrush(row.Row);
            RefreshPage();
        };
        Root.Loaded += (_, _) => VisualPreferences.Changed += StopDisabledMotion;
        Root.Unloaded += (_, _) => VisualPreferences.Changed -= StopDisabledMotion;
        model.Refreshed += RefreshPage;
        model.Ticked += Tick;
        ShowPage();
    }

    public void Open(bool settings = false)
    {
        if (settings) Navigate("Settings");
        if (hidden)
        {
            hidden = false;
            ShowPage();
        }
        else model.SetPage(currentPage);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        RestoreMaximizedState();
        Activate();
        CrashLog.Write("Window activated");
    }

    public void CloseForQuit()
    {
        applicationQuitting = true;
        Close();
    }

    public void ApplyTheme()
    {
        VisualPreferences.Apply(model.Settings.ReduceTransparency, model.Settings.Refraction);
        Root.RequestedTheme = ToElementTheme(model.Settings.Theme);
        ApplyCaptionColors();
    }

    internal static ElementTheme ToElementTheme(AppTheme theme) => theme switch
    {
        AppTheme.Dark => ElementTheme.Dark,
        AppTheme.Light => ElementTheme.Light,
        _ => ElementTheme.Default
    };

    private void StopDisabledMotion()
    {
        if (VisualPreferences.Animate) return;
        VisualPreferences.StopFade(Page);
        StopDetailMotion();
    }

    private void EnterHidden()
    {
        if (hidden) return;
        hidden = true;
        pageRefreshPending = false;
        model.SetPage(null);
        ReleaseHistory();
        ClearPage();
        // Release the COM wrappers so the native composition resources behind the glass go with them.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!hidden) return;
            Root.UpdateLayout();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        });
    }

    private void ClearPage()
    {
        liveRows.Clear();
        updateLimits.Clear();
        ReleaseRecall();
        liveLabel = collectorMessage = null;
        staleBadge = null;
        CloseDetail();
        Page.Content = null;
    }

    private void ShowPage()
    {
        pageRefreshPending = false;
        if (currentPage != "Agents") ReleaseHistory();
        ClearPage();
        Page.Content = currentPage switch
        {
            "Canvas" => new LiveCanvas(model, OpenDetail, OpenHandoff),
            "Agents" => BuildAgents(),
            "Projects" when model.Hub is not null && model.HistoryTotals is not null => BuildProjects(),
            "Today" when model.Hub is not null => BuildToday(),
            "Recall" when model.Recall is not null => BuildRecall(),
            "Projects" or "Today" or "Recall" => Name(new ProgressRing
            {
                IsActive = true, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }, $"Loading {currentPage}"),
            "Agent Rules" => BuildAgentRules(),
            "Settings" => BuildSettings(),
            _ => BuildOverview()
        };
        VisualPreferences.Fade(Page, 180);
        model.SetPage(currentPage);
        Tick();
    }

    private void RefreshPage(LiveChanges changes)
    {
        if (hidden) return;
        bool refresh = currentPage switch
        {
            "Overview" => (changes & (LiveChanges.Overview | LiveChanges.Usage)) != 0,
            "Projects" => (changes & (LiveChanges.Hub | LiveChanges.Usage)) != 0 ||
                (model.HistoryTotals is null && changes.HasFlag(LiveChanges.Snapshot)),
            "Today" => changes.HasFlag(LiveChanges.Hub),
            "Recall" => changes.HasFlag(LiveChanges.Recall),
            "Agents" => changes.HasFlag(LiveChanges.History),
            _ => false
        };
        if (refresh) RefreshPage();
        else Tick();
    }

    private void RefreshPage()
    {
        if (hidden) return;
        if (DetailIsOpen)
        {
            pageRefreshPending = true;
            Tick();
            return;
        }
        pageRefreshPending = false;
        switch (currentPage)
        {
            case "Overview": Rebuild(BuildOverview); break;
            case "Projects": Rebuild(BuildProjects); break;
            case "Today": Rebuild(BuildToday); break;
            case "Recall": Rebuild(BuildRecall); break;
            case "Agents":
                if (searchDebounce?.IsRunning != true) _ = QueryHistoryAsync(historyOffset);
                break;
        }
        Tick();
    }

    private void Rebuild(Func<UIElement> build)
    {
        if (DetailIsOpen) return;
        double offset = (Page.Content as ScrollViewer)?.VerticalOffset ?? 0;
        int buttonIndex = -1;
        if (Page.Content is UIElement old && Root.XamlRoot is { } xamlRoot &&
            FocusManager.GetFocusedElement(xamlRoot) is Control focus)
            buttonIndex = Controls(old).ToList().IndexOf(focus);
        var element = build();
        if (element is ScrollViewer next && (offset > 0 || buttonIndex >= 0))
        {
            RoutedEventHandler? restore = null;
            restore = (_, _) =>
            {
                next.Loaded -= restore;
                next.ChangeView(null, offset, null, true);
                if (buttonIndex >= 0) Controls(next).ElementAtOrDefault(buttonIndex)?.Focus(FocusState.Keyboard);
            };
            next.Loaded += restore;
        }
        Page.Content = element;

        static IEnumerable<Control> Controls(DependencyObject node)
        {
            if (node is Control { IsTabStop: true } control) yield return control;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                foreach (var descendant in Controls(VisualTreeHelper.GetChild(node, index)))
                    yield return descendant;
        }
    }

    private void Tick()
    {
        if (hidden) return;
        if (liveLabel is not null)
            liveLabel.Text = model.Snapshot is null ? "No data yet" :
                model.Snapshot.GeneratedAt is null ? "Live \u00B7 update time unavailable" :
                $"Live \u00B7 updated {Formatters.Ago(model.Snapshot.GeneratedAt, model.Now)}";
        if (staleBadge is not null)
            staleBadge.Visibility = model.Snapshot?.GeneratedAt is { } generated && model.Now - generated > TimeSpan.FromSeconds(60)
                ? Visibility.Visible : Visibility.Collapsed;
        UpdateCollector();
        foreach (var update in updateLimits) update();
        foreach (var row in liveRows.Concat(historyRows)) row.Tick(model.Now);
        TickRecall();
        if (detailElapsed is not null && DetailIsOpen && detailRun is not null)
            detailElapsed.Text = DurationFor(detailRun);
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static TextBlock Text(string? text, string style = "Body", bool mono = false)
    {
        var block = new TextBlock { Text = text ?? "\u2014", TextWrapping = TextWrapping.Wrap };
        if (Application.Current.Resources.TryGetValue("Live" + style + "Text", out object resource))
            block.Style = (Style)resource;
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        if (mono)
        {
            block.FontFamily = new FontFamily("Cascadia Mono");
            block.FontSize = 12;
        }
        return block;
    }

    private static ScrollViewer Scroll(StackPanel contents, string name)
    {
        contents.Margin = new Thickness(32, 12, 32, 32);
        contents.MaxWidth = 1180;
        contents.Spacing = 32;
        return Name(new ScrollViewer
        {
            Content = contents, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        }, name);
    }

    internal static Brush? ThemeBrush(FrameworkElement element, string key)
    {
        var dictionary = Application.Current.Resources.MergedDictionaries.Last();
        string theme = element.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        return dictionary.ThemeDictionaries[theme] is ResourceDictionary resources ? resources[key] as Brush : null;
    }

    private Brush? Brush(string key) => ThemeBrush(Root, key);

    private static TextBlock Secondary(string? value, string style = "Caption") => Text(value, style);

    private Border Divider() => new()
    {
        Height = 1, Margin = new Thickness(16, 0, 0, 0), Background = Brush("EdgeBrush")
    };

    private static TextBlock SingleLine(TextBlock text)
    {
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    private static Grid Columns(GridLength first, GridLength second, double spacing = 10)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        grid.ColumnDefinitions.Add(new() { Width = first });
        grid.ColumnDefinitions.Add(new() { Width = second });
        return grid;
    }

    private static readonly GridLength Star = new(1, GridUnitType.Star);

    private Brush? StatusBrush(string? status) => Brush(status switch
    {
        "running" => "RunningBrush",
        "waiting" => "WaitingBrush",
        "failed" => "FailedBrush",
        _ => "DoneBrush"
    });

    private static GlassPane Card(UIElement content, Thickness? padding = null,
        GlassVariant variant = GlassVariant.Regular, bool lift = false, bool refracts = true, double radius = 20) => new()
    {
        Content = content, Padding = padding ?? new Thickness(16), Variant = variant, LiftOnHover = lift,
        CornerRadius = new CornerRadius(radius), Refracts = refracts
    };

    internal static T Name<T>(T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
    }

    private static GlassPane EmptyState(string glyph, string title, UIElement description, Button action)
    {
        var icon = Glyph(glyph, 24);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var heading = Text(title, "Subtitle");
        heading.TextAlignment = TextAlignment.Center;
        if (description is TextBlock text) text.TextAlignment = TextAlignment.Center;
        action.HorizontalAlignment = HorizontalAlignment.Center;
        var card = Card(Stack(icon, heading, description, action), new Thickness(24));
        card.MaxWidth = 480;
        card.Margin = new Thickness(24);
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        return card;
    }

    private static Button ActionButton(string label, Action action, string? accessibleName = null)
    {
        var button = Name(new Button { Content = label }, accessibleName ?? label);
        button.Click += (_, _) => action();
        return button;
    }

    private static void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }

    private static void OpenExplorer(string path, bool selectFile = false)
    {
        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        info.ArgumentList.Add(selectFile ? "/select," + path : path);
        Process.Start(info)?.Dispose();
    }

    private static void OpenLink(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }

    private static void OpenLocalFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    }

    private RunRow Row(Run run, int depth = 0)
    {
        var row = new RunRow(run, depth) { StatusBrush = StatusBrush(run.Status) };
        row.Tick(model.Now);
        return row;
    }

    private string DurationFor(Run run) => Formatters.Duration(run.IsActive && run.StartedAt is { } start
        ? (long)(model.Now - start).TotalSeconds : run.DurationSeconds);
}
