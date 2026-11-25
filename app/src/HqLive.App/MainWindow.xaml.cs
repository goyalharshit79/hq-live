using HqLive.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Numerics;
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
    private Border? staleBadge;
    private TextBlock? collectorMessage;
    private bool recentExpanded;
    public bool HideOnClose { get; set; }

    public MainWindow(LiveViewModel model)
    {
        this.model = model;
        InitializeComponent();
        Title = "HQ Live";
        DetailEdge.Shadow = new ThemeShadow();
        DetailEdge.Translation = new Vector3(0, 0, 8);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragBar);
        ConfigureWindow();
        DetailClose.Click += (_, _) => DetailSplit.IsPaneOpen = false;
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) =>
        {
            if (!DetailSplit.IsPaneOpen) return;
            DetailSplit.IsPaneOpen = false;
            args.Handled = true;
        };
        Root.KeyboardAccelerators.Add(escape);
        DetailSplit.PaneOpened += (_, _) => DetailClose.Focus(FocusState.Programmatic);
        DetailSplit.PaneClosed += (_, _) =>
        {
            detailVersion++;
            if (detailOrigin is Control control) control.Focus(FocusState.Keyboard);
            detailOrigin = null;
        };
        Nav.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is NavigationViewItem item && item.Tag is string name && name != currentPage)
            {
                currentPage = name;
                ShowPage();
            }
        };
        Root.ActualThemeChanged += (_, _) =>
        {
            ApplyCaptionColors();
            foreach (var row in liveRows.Concat(historyRows)) row.StatusBrush = StatusBrush(row.Run.Status);
            RefreshPage();
        };
        model.Refreshed += RefreshPage;
        model.Ticked += Tick;
        Nav.SelectedItem = Nav.MenuItems[0];
        ShowPage();
    }

    public void Open(bool settings = false)
    {
        if (settings) Nav.SelectedItem = SettingsItem;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        RestoreMaximizedState();
        Activate();
    }

    public void CloseForQuit()
    {
        applicationQuitting = true;
        Close();
    }

    public void ApplyTheme()
    {
        Root.RequestedTheme = ToElementTheme(model.Settings.Theme);
        ApplyCaptionColors();
    }

    internal static ElementTheme ToElementTheme(AppTheme theme) => theme switch
    {
        AppTheme.Dark => ElementTheme.Dark,
        AppTheme.Light => ElementTheme.Light,
        _ => ElementTheme.Default
    };

    private void ShowPage()
    {
        historyVersion++;
        liveRows.Clear();
        historyRows.Clear();
        liveLabel = collectorMessage = null;
        staleBadge = null;
        DetailSplit.IsPaneOpen = false;
        Page.Content = currentPage switch
        {
            "Agents" => BuildAgents(),
            "Projects" => BuildProjects(),
            "Today" => BuildToday(),
            "Settings" => BuildSettings(),
            _ => BuildOverview()
        };
        Tick();
    }

    private void RefreshPage()
    {
        switch (currentPage)
        {
            case "Overview": Rebuild(BuildOverview); break;
            case "Projects": Rebuild(BuildProjects); break;
            case "Today": Rebuild(BuildToday); break;
            case "Agents": _ = QueryHistoryAsync(); break;
        }
        Tick();
    }

    private void Rebuild(Func<UIElement> build)
    {
        if (DetailSplit.IsPaneOpen) return;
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
        if (liveLabel is not null)
            liveLabel.Text = model.Snapshot is null ? "No data yet" :
                model.Snapshot.GeneratedAt is null ? "Live · update time unavailable" :
                $"Live · updated {Formatters.Ago(model.Snapshot.GeneratedAt, model.Now)}";
        if (staleBadge is not null)
            staleBadge.Visibility = model.Snapshot?.GeneratedAt is { } generated && model.Now - generated > TimeSpan.FromSeconds(60)
                ? Visibility.Visible : Visibility.Collapsed;
        UpdateCollector();
        foreach (var row in liveRows.Concat(historyRows)) row.Tick(model.Now);
        if (detailElapsed is not null && DetailSplit.IsPaneOpen && detailRun is not null)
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
        var block = new TextBlock { Text = text ?? "—", TextWrapping = TextWrapping.Wrap };
        if (Application.Current.Resources.TryGetValue(style + "TextBlockStyle", out object resource))
            block.Style = (Style)resource;
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        if (mono) block.FontFamily = new FontFamily("Cascadia Mono");
        return block;
    }

    private static ScrollViewer Scroll(StackPanel contents, string name)
    {
        contents.Padding = new Thickness(20, 12, 20, 24);
        contents.Spacing = 14;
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

    private void UpdateCardColors(Border card)
    {
        card.Background = Brush("CardGlass");
        card.BorderBrush = Brush("EdgeBrush");
        if (card.Child is Border inner) inner.BorderBrush = Brush("HighlightBrush");
    }

    private TextBlock Secondary(string? value, string style = "Caption")
    {
        var text = Text(value, style);
        text.Foreground = Brush("SecondaryBrush");
        text.ActualThemeChanged += (_, _) => text.Foreground = Brush("SecondaryBrush");
        return text;
    }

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

    private Border Card(UIElement content, Thickness? padding = null)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Shadow = new ThemeShadow(), Translation = new Vector3(0, 0, 8),
            Child = new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0), CornerRadius = new CornerRadius(11),
                Padding = padding ?? new Thickness(14), Child = content
            }
        };
        UpdateCardColors(card);
        card.ActualThemeChanged += (_, _) => UpdateCardColors(card);
        return card;
    }

    internal static T Name<T>(T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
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

    private RunRow Row(Run run, int depth = 0)
    {
        var row = new RunRow(run, depth) { StatusBrush = StatusBrush(run.Status) };
        row.Tick(model.Now);
        return row;
    }

    private string DurationFor(Run run) => Formatters.Duration(run.IsActive && run.StartedAt is { } start
        ? (long)(model.Now - start).TotalSeconds : run.DurationSeconds);
}
