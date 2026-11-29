using HqLive.App.Controls;
using HqLive.Core;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Run = HqLive.Core.Run;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace HqLive.App;

internal sealed class LiveCanvas : Grid
{
    private sealed record NodeView(CanvasNodeVisual Visual, Button Button, Grid Label, Border Backplate,
        TextBlock Title, TextBlock Caption, Grid Mark, TextBlock Glyph, Border Badge, TextBlock BadgeText)
    {
        public Run Run = null!;
        public float Diameter;
        public bool Hovered;
    }

    private sealed record EdgeView(CanvasEdgeVisual Visual, Button Button);
    private readonly record struct Link(string Parent, string Child);

    private readonly LiveViewModel model;
    private readonly Action<Run, UIElement> openRun;
    private readonly Action<Run, Run, UIElement> openHandoff;
    private readonly Grid viewport = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Grid host = new() { IsHitTestVisible = false };
    private readonly Canvas overlay = new();
    private readonly CompositeTransform overlayTransform = new();
    private readonly RectangleGeometry viewportClip = new();
    private readonly CanvasLayout layout = new();
    private readonly DispatcherQueueTimer simulation;
    private readonly DispatcherQueueTimer clickTimer;
    private readonly Dictionary<string, NodeView> nodes = [];
    private readonly Dictionary<Link, EdgeView> edges = [];
    private readonly Dictionary<uint, Vector2> pointers = [];
    private readonly List<(IDisposable Visual, DateTimeOffset Until)> retiring = [];
    private readonly TextBlock laptopA = Label("Laptop A", "Caption");
    private readonly TextBlock laptopB = Label("Laptop B", "Caption");
    private readonly TextBlock emptyLabel = Label("Nothing running", "BodyStrong");
    private readonly TextBlock error = Label("", "Caption");
    private readonly DropDownButton sizeButton;
    private readonly MenuFlyout sizeMenu = new();
    private readonly ToggleButton finished;
    private readonly Border finishedDot;
    private readonly Dictionary<string, Border> legendShapes = [];
    private readonly StackPanel legendItems = new() { Orientation = Orientation.Horizontal, Spacing = 14 };
    private readonly Border legendBody;
    private readonly Button legendToggle;
    private readonly TextBlock legendTitle;
    private readonly FontIcon legendChevron;
    private CanvasSizeBy sizeMode;
    private bool sizeMenuOpen;
    private bool legendCollapsed;
    private ContainerVisual? world;
    private ContainerVisual edgeLayer = null!;
    private ContainerVisual nodeLayer = null!;
    private CanvasBackdrop? backdrop;
    private CanvasNodeVisual? empty;
    private IReadOnlyList<CanvasTreeNode> tree = [];
    private DateTimeOffset? nextExpiry;
    private (string Id, Button Button)? pendingClick;
    private Button? pointerButton;
    private Vector2 pan;
    private float zoom = 1;
    private int quietSteps;
    private bool autoFit = true;
    private bool savingOptions;
    private bool positionsDirty;

    public LiveCanvas(LiveViewModel model, Action<Run, UIElement> openRun, Action<Run, Run, UIElement> openHandoff)
    {
        this.model = model;
        this.openRun = openRun;
        this.openHandoff = openHandoff;
        overlay.RenderTransform = overlayTransform;
        overlay.Children.Add(laptopA);
        overlay.Children.Add(laptopB);
        overlay.Children.Add(emptyLabel);
        viewport.Clip = viewportClip;
        viewport.Children.Add(host);
        viewport.Children.Add(overlay);
        Children.Add(viewport);

        sizeMode = model.Settings.CanvasSizeBy;
        legendCollapsed = model.Settings.CanvasLegendCollapsed;
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        toolbar.Children.Add(IconButton("\uE9A6", "Fit canvas", () => { autoFit = true; Fit(); }));
        toolbar.Children.Add(IconButton("\uE71F", "Zoom out", () => ZoomAt(zoom / 1.2f, Center)));
        toolbar.Children.Add(IconButton("\uE8A3", "Zoom in", () => ZoomAt(zoom * 1.2f, Center)));
        toolbar.Children.Add(Divider());
        finishedDot = new Border { Style = Res("CanvasToolbarDot") };
        finished = MainWindow.Name(new ToggleButton
        {
            Style = Res("CanvasToolbarToggle"), IsChecked = model.Settings.CanvasShowFinished,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Children = { new TextBlock { Text = "Finished", VerticalAlignment = VerticalAlignment.Center }, finishedDot }
            }
        }, "Show finished (30 min)");
        ToolTipService.SetToolTip(finished, "Show finished runs (last 30 min)");
        finishedDot.Visibility = finished.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        toolbar.Children.Add(finished);
        toolbar.Children.Add(Divider());
        foreach (var (mode, text) in new[] { (CanvasSizeBy.Tokens, "Tokens"), (CanvasSizeBy.Elapsed, "Time") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "CanvasSizeBy", IsChecked = mode == sizeMode };
            item.Click += async (_, _) =>
            {
                sizeMode = mode;
                UpdateSizeText();
                await SaveOptions();
            };
            sizeMenu.Items.Add(item);
        }
        sizeMenu.Opened += (_, _) => sizeMenuOpen = true;
        sizeMenu.Closed += (_, _) => sizeMenuOpen = false;
        sizeButton = MainWindow.Name(new DropDownButton { Style = Res("CanvasToolbarDropDown"), Flyout = sizeMenu }, "Size by");
        UpdateSizeText();
        toolbar.Children.Add(sizeButton);
        int toolbarIndex = 0;
        foreach (var control in toolbar.Children.OfType<Control>()) control.TabIndex = toolbarIndex++;
        error.Visibility = Visibility.Collapsed;
        error.Margin = new Thickness(18, 52, 12, 0);
        error.VerticalAlignment = VerticalAlignment.Top;
        error.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(new GlassPane
        {
            Content = toolbar, Variant = GlassVariant.Thin, Height = 40,
            Padding = new Thickness(4), CornerRadius = new CornerRadius(20),
            Margin = new Thickness(12, 6, 12, 0), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        });
        Children.Add(error);
        finished.Checked += async (_, _) => { finishedDot.Visibility = Visibility.Visible; await SaveOptions(); };
        finished.Unchecked += async (_, _) => { finishedDot.Visibility = Visibility.Collapsed; await SaveOptions(); };

        legendTitle = new TextBlock { Text = "Legend", VerticalAlignment = VerticalAlignment.Center };
        legendChevron = new FontIcon { FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 12 };
        legendToggle = MainWindow.Name(new Button
        {
            Style = Res("CanvasToolbarButton"), Width = double.NaN, Padding = new Thickness(10, 0, 10, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
                Children = { legendTitle, legendChevron }
            }
        }, "Legend");
        legendToggle.Click += async (_, _) => await ToggleLegend();
        foreach (string tool in CanvasIdentity.Tools) legendItems.Children.Add(LegendItem(tool));
        legendBody = new Border { Child = legendItems, Padding = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Children.Add(new GlassPane
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Children = { legendBody, legendToggle }
            },
            Variant = GlassVariant.Thin, Height = 40, Padding = new Thickness(4), CornerRadius = new CornerRadius(20),
            Margin = new Thickness(12, 0, 12, 12), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom
        });
        ApplyLegend();

        simulation = DispatcherQueue.CreateTimer();
        simulation.Interval = TimeSpan.FromSeconds(1d / 30);
        simulation.Tick += (_, _) => Simulate();
        clickTimer = DispatcherQueue.CreateTimer();
        clickTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        clickTimer.IsRepeating = false;
        clickTimer.Tick += (_, _) =>
        {
            if (pendingClick is { } click && nodes.TryGetValue(click.Id, out var node)) openRun(node.Run, click.Button);
            pendingClick = null;
        };

        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Unload();
        SizeChanged += (_, _) =>
        {
            viewportClip.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
            if (autoFit) Fit();
            else ApplyTransform();
        };
        ActualThemeChanged += (_, _) => ApplyPreferences();
        viewport.PointerPressed += PanStarted;
        viewport.PointerMoved += PanMoved;
        viewport.PointerReleased += PanEnded;
        viewport.PointerCanceled += PanEnded;
        viewport.PointerCaptureLost += PanEnded;
        viewport.PointerWheelChanged += (_, args) =>
        {
            if (!ControlDown()) return;
            var point = args.GetCurrentPoint(viewport);
            ZoomAt(zoom * MathF.Pow(1.15f, point.Properties.MouseWheelDelta / 120f), ToVector(point.Position));
            args.Handled = true;
        };
        AddHandler(KeyDownEvent, new KeyEventHandler((_, args) => OnCanvasKey(args)), true);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private static TextBlock Label(string title, string style) => new()
    {
        Text = title, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        Style = (Style)Application.Current.Resources["Live" + style + "Text"],
        IsHitTestVisible = false
    };

    private static Style Res(string key) => (Style)Application.Current.Resources[key];

    private static Border Divider() => new() { Style = Res("CanvasToolbarDivider") };

    private static FontIcon Icon(string glyph, double size) =>
        new() { FontFamily = new FontFamily("Segoe Fluent Icons"), Glyph = glyph, FontSize = size };

    private static Button IconButton(string glyph, string name, Action action)
    {
        var button = MainWindow.Name(new Button { Style = Res("CanvasToolbarButton"), Content = Icon(glyph, 14) }, name);
        ToolTipService.SetToolTip(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    private void UpdateSizeText() => sizeButton.Content = sizeMode == CanvasSizeBy.Elapsed ? "Size: Time" : "Size: Tokens";

    private StackPanel LegendItem(string tool)
    {
        var shape = new Border { Width = 22, Height = 22, BorderThickness = new Thickness(tool == "orchestrator" ? 2 : 1) };
        switch (tool)
        {
            case "codex": shape.CornerRadius = new CornerRadius(6); break;
            case "opencode":
                shape.Width = shape.Height = 16;
                shape.CornerRadius = new CornerRadius(3);
                shape.RenderTransformOrigin = new Point(.5, .5);
                shape.RenderTransform = new RotateTransform { Angle = 45 };
                break;
            case "job": shape.Width = 30; shape.Height = 17; shape.CornerRadius = new CornerRadius(9); break;
            default: shape.CornerRadius = new CornerRadius(11); break;
        }
        legendShapes[tool] = shape;
        var mark = new Grid { Width = 30, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        mark.Children.Add(shape);
        shape.HorizontalAlignment = HorizontalAlignment.Center;
        shape.VerticalAlignment = VerticalAlignment.Center;
        var glyph = new TextBlock
        {
            Text = CanvasIdentity.Glyph(tool), FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 11,
            Style = Res("LiveBodyText"), Opacity = .85, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        glyph.FontFamily = new FontFamily("Segoe Fluent Icons");
        mark.Children.Add(glyph);
        var name = new TextBlock { Text = CanvasIdentity.ToolName(tool), Style = Res("LiveCaptionText"), FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center };
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { mark, name } };
    }

    private static SolidColorBrush Tint(string tool, bool dark, byte alpha)
    {
        var rgb = CanvasIdentity.Tint(tool, dark);
        return new SolidColorBrush(Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B));
    }

    private void UpdateLegend(bool dark)
    {
        foreach (var (tool, shape) in legendShapes)
        {
            shape.Background = tool == "orchestrator" ? null : Tint(tool, dark, dark ? (byte)72 : (byte)56);
            shape.BorderBrush = Tint(tool, dark, 220);
        }
    }

    private void ApplyLegend()
    {
        legendBody.Visibility = legendCollapsed ? Visibility.Collapsed : Visibility.Visible;
        legendTitle.Visibility = legendCollapsed ? Visibility.Visible : Visibility.Collapsed;
        legendChevron.Glyph = legendCollapsed ? "\uE70E" : "\uE76B";
        string tip = legendCollapsed ? "Show legend" : "Hide legend";
        ToolTipService.SetToolTip(legendToggle, tip);
        AutomationProperties.SetHelpText(legendToggle, tip);
        UpdateLegend(ActualTheme == ElementTheme.Dark);
    }

    private async Task ToggleLegend()
    {
        legendCollapsed = !legendCollapsed;
        ApplyLegend();
        try
        {
            await model.UpdateSettingsAsync(settings => settings with { CanvasLegendCollapsed = legendCollapsed },
                skipUnchanged: true);
        }
        catch (Exception ex) when (LiveViewModel.IsReadError(ex) || ex is OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private void Start()
    {
        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        world = compositor.CreateContainerVisual();
        edgeLayer = compositor.CreateContainerVisual();
        nodeLayer = compositor.CreateContainerVisual();
        backdrop = new CanvasBackdrop(compositor);
        world.Children.InsertAtBottom(edgeLayer);
        world.Children.InsertAtTop(nodeLayer);
        ElementCompositionPreview.SetElementChildVisual(host, world);
        model.Refreshed += DataRefreshed;
        model.Ticked += Tick;
        VisualPreferences.Changed += ApplyPreferences;
        Refresh();
    }

    private void DataRefreshed(LiveChanges changes)
    {
        if ((changes & (LiveChanges.Snapshot | LiveChanges.Prices)) != 0) Refresh();
    }

    private void Unload()
    {
        if (world is null) return;
        model.Refreshed -= DataRefreshed;
        model.Ticked -= Tick;
        VisualPreferences.Changed -= ApplyPreferences;
        simulation.Stop();
        clickTimer.Stop();
        pendingClick = null;
        RememberPositions();
        foreach (var edge in edges.Values) { overlay.Children.Remove(edge.Button); edge.Visual.Dispose(); }
        foreach (var node in nodes.Values)
        {
            overlay.Children.Remove(node.Button);
            overlay.Children.Remove(node.Label);
            overlay.Children.Remove(node.Mark);
            node.Visual.Dispose();
        }
        foreach (var item in retiring) item.Visual.Dispose();
        retiring.Clear();
        nodes.Clear();
        edges.Clear();
        empty?.Dispose();
        empty = null;
        backdrop?.Dispose();
        backdrop = null;
        ElementCompositionPreview.SetElementChildVisual(host, null);
        world.Children.RemoveAll();
        edgeLayer.Dispose();
        nodeLayer.Dispose();
        world.Dispose();
        world = null;
    }

    private void Refresh() => Refresh(nextExpiry <= model.Now);

    private void Refresh(bool expiring)
    {
        if (world is null) return;
        var next = CanvasTree.Assemble(model.Snapshot, model.Now, finished.IsChecked == true);
        var liveIds = next.Select(item => item.Run.Id).ToHashSet();
        var liveLinks = next.Where(item => item.ParentId is not null)
            .Select(item => new Link(item.ParentId!, item.Run.Id)).ToArray();
        var linkSet = liveLinks.ToHashSet();
        bool dark = ActualTheme == ElementTheme.Dark;
        UpdateLegend(dark);
        foreach (var link in edges.Keys.Where(link => !linkSet.Contains(link)).ToArray())
        {
            var edge = edges[link];
            overlay.Children.Remove(edge.Button);
            edges.Remove(link);
            var ended = VisualPreferences.Animate && nodes[link.Child].Run.IsActive
                ? model.Snapshot?.RecentFinished.FirstOrDefault(run => run.Id == link.Child && !run.IsActive) : null;
            if (ended is null) edge.Visual.Dispose();
            else
            {
                edge.Visual.Update(ended.Status, dark, nodes[link.Parent].Run.IsActive);
                retiring.Add((edge.Visual, model.Now.AddSeconds(2)));
            }
        }
        foreach (string id in nodes.Keys.Where(id => !liveIds.Contains(id)).ToArray())
        {
            var node = nodes[id];
            if (positionsDirty)
            {
                var position = layout.Position(id);
                model.CanvasPositionHistory.RemoveAll(item => item.Id == id);
                model.CanvasPositionHistory.Insert(0, new(id, position.X, position.Y));
            }
            overlay.Children.Remove(node.Button);
            overlay.Children.Remove(node.Label);
            overlay.Children.Remove(node.Mark);
            nodes.Remove(id);
            if (expiring && !node.Run.IsActive && VisualPreferences.Animate)
            {
                node.Visual.Fade();
                retiring.Add((node.Visual, model.Now.AddMilliseconds(250)));
            }
            else node.Visual.Dispose();
        }
        tree = next;
        nextExpiry = tree.Where(item => !item.Run.IsActive)
            .Min(item => item.Run.EndedAt + CanvasTree.FinishedLifetime);

        int index = 100;
        foreach (var item in tree)
        {
            var run = item.Run;
            if (!nodes.TryGetValue(run.Id, out var view)) nodes.Add(run.Id, view = AddNode(run));
            view.Run = run;
            view.Button.TabIndex = index++;
            UpdateNode(view, dark);
        }
        foreach (var link in liveLinks)
        {
            if (!edges.TryGetValue(link, out var edge)) edges.Add(link, edge = AddEdge(link));
            var parent = nodes[link.Parent];
            var child = nodes[link.Child];
            edge.Button.TabIndex = index++;
            AutomationProperties.SetName(edge.Button, $"Handoff from {parent.Run.DisplayTitle} to {child.Run.DisplayTitle}");
            edge.Visual.Update(child.Run.Status, dark, parent.Run.IsActive);
            edge.Visual.Hover(parent.Hovered || child.Hovered);
        }
        if (tree.Count == 0)
        {
            empty ??= new CanvasNodeVisual(nodeLayer, null, backdrop?.Brush);
            empty.SetDiameter(48);
            empty.Update("empty", CanvasTier.Light, StatusColor(null), dark);
        }
        else if (empty is not null)
        {
            empty.Dispose();
            empty = null;
        }
        emptyLabel.Visibility = empty is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateDiameters();
        Place();
        if (autoFit) Fit();
    }

    private NodeView AddNode(Run run)
    {
        string id = run.Id;
        var button = Target();
        var title = Label("", "BodyStrong");
        title.FontSize = 13;
        title.MaxWidth = 166;
        var caption = Label("", "Caption");
        caption.FontSize = 11;
        caption.MaxWidth = 166;
        Typography.SetNumeralAlignment(caption, FontNumeralAlignment.Tabular);
        var backplate = new Border
        {
            Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Child = new StackPanel { Children = { title, caption } }
        };
        var label = new Grid
        {
            Width = CanvasLabelBox.Width, Height = CanvasLabelBox.Height,
            IsHitTestVisible = false, Children = { backplate }
        };
        Canvas.SetZIndex(label, 1);
        var glyph = new TextBlock
        {
            Text = CanvasIdentity.Glyph(run.Tool), Style = Res("LiveBodyText"), Opacity = .85,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        glyph.FontFamily = new FontFamily("Segoe Fluent Icons");
        var badgeText = new TextBlock { Style = Res("LiveCaptionText"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Child = badgeText, CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 0, 6, 0), Height = 14,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed
        };
        var mark = new Grid { IsHitTestVisible = false, Children = { glyph, badge } };
        overlay.Children.Add(mark);
        overlay.Children.Add(label);
        overlay.Children.Add(button);
        var view = new NodeView(new CanvasNodeVisual(nodeLayer, run.Tool, backdrop?.Brush, run.Kind == "subagent"),
            button, label, backplate, title, caption, mark, glyph, badge, badgeText);
        button.GotFocus += (_, _) => KeepFocusVisible(button, layout.Position(id));
        button.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => pointerButton = button), true);
        button.PointerCanceled += (_, _) => { if (pointerButton == button) pointerButton = null; };
        button.PointerExited += (_, _) => { if (pointerButton == button) pointerButton = null; SetHover(false); };
        button.PointerEntered += (_, _) => SetHover(true);
        button.KeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
            clickTimer.Stop();
            pendingClick = null;
            pointerButton = null;
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                openRun(view.Run, button);
            }
        };
        button.Click += (_, _) =>
        {
            bool pointer = pointerButton == button;
            pointerButton = null;
            if (!pointer) { openRun(view.Run, button); return; }
            if (pendingClick is { } click)
            {
                clickTimer.Stop();
                pendingClick = null;
                if (click.Id == id)
                {
                    autoFit = false;
                    pan = -layout.Position(id) * zoom;
                    ApplyTransform();
                    return;
                }
            }
            pendingClick = (id, button);
            clickTimer.Start();
        };
        return view;

        void SetHover(bool hovered)
        {
            view.Hovered = hovered;
            view.Visual.Hover(hovered);
            Emphasize(view);
            foreach (var (link, edge) in edges)
                if (link.Parent == id || link.Child == id)
                    edge.Visual.Hover(nodes[link.Parent].Hovered || nodes[link.Child].Hovered);
        }
    }

    private EdgeView AddEdge(Link link)
    {
        var button = Target();
        var view = new EdgeView(new CanvasEdgeVisual(edgeLayer), button);
        button.GotFocus += (_, _) => KeepFocusVisible(button, view.Visual.Midpoint);
        button.Click += (_, _) => Open();
        button.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            Open();
        };
        overlay.Children.Add(button);
        return view;

        void Open()
        {
            clickTimer.Stop();
            pendingClick = null;
            openHandoff(nodes[link.Parent].Run, nodes[link.Child].Run, button);
        }
    }

    private static Button Target() => new GlassRowButton
    {
        Style = (Style)Application.Current.Resources["GlassRowButton"],
        MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
        CornerRadius = new CornerRadius(100), Background = new SolidColorBrush(Colors.Transparent),
        UseSystemFocusVisuals = true, IsTabStop = true
    };

    private Color StatusColor(string? status) => (MainWindow.ThemeBrush(this, status switch
    {
        "running" => "RunningBrush", "waiting" => "WaitingBrush", "failed" => "FailedBrush", _ => "DoneBrush"
    }) as SolidColorBrush)?.Color ?? Colors.Gray;

    private void UpdateNode(NodeView view, bool dark)
    {
        var run = view.Run;
        string? name = run.Model ?? run.Models.LastOrDefault();
        view.Visual.Update(run.Status, CanvasMath.ModelTier(run.Tool, name, model.CanvasPrices?.Models), StatusColor(run.Status), dark);
        view.Title.Text = run.DisplayTitle;
        view.Backplate.Background = new SolidColorBrush(dark
            ? Color.FromArgb(VisualPreferences.Transparent ? (byte)153 : (byte)235, 0x1E, 0x1F, 0x22)
            : Color.FromArgb(VisualPreferences.Transparent ? (byte)153 : (byte)235, 0xF7, 0xF7, 0xF8));
        view.Badge.Background = new SolidColorBrush(dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(120, 255, 255, 255));
        view.BadgeText.Text = CanvasIdentity.ModelBadge(name) ?? "";
        Emphasize(view);
        UpdateLabel(view);
    }

    // Inactive runs are dimmed; hovering a node brightens its label and glyph.
    private static void Emphasize(NodeView view)
    {
        double opacity = view.Run.IsActive ? (view.Hovered ? 1 : .88) : (view.Hovered ? .62 : .4);
        view.Label.Opacity = opacity;
        view.Mark.Opacity = view.Run.IsActive ? 1 : .4;
        view.Glyph.Opacity = view.Hovered ? 1 : .85;
    }

    private void UpdateLabel(NodeView view)
    {
        var run = view.Run;
        string elapsed = Formatters.RunRowDuration(run, model.Now);
        string tokens = Formatters.Tokens(run.Tokens.Total);
        string caption = $"{run.Model ?? run.Models.LastOrDefault() ?? "—"} · {elapsed} · {tokens}";
        if (view.Caption.Text != caption) view.Caption.Text = caption;
        string tool = run.Tool == "job" ? "Worker job" : CanvasIdentity.ToolName(run.Tool);
        if (run.Kind == "subagent") tool += " subagent";
        string name = $"{tool}, {run.DisplayTitle}, {run.Status}, {elapsed}, {tokens} tokens";
        if (AutomationProperties.GetName(view.Button) != name) AutomationProperties.SetName(view.Button, name);
    }

    private void Tick()
    {
        for (int i = retiring.Count - 1; i >= 0; i--)
        {
            if (retiring[i].Until > model.Now) continue;
            retiring[i].Visual.Dispose();
            retiring.RemoveAt(i);
        }
        if (nextExpiry is { } deadline && deadline <= model.Now)
        {
            Refresh(true);
            return;
        }
        foreach (var view in nodes.Values)
            if (view.Run.IsActive) UpdateLabel(view);
        if (sizeMode == CanvasSizeBy.Elapsed) UpdateDiameters();
    }

    private void UpdateDiameters()
    {
        bool elapsed = sizeMode == CanvasSizeBy.Elapsed;
        var inputs = new CanvasLayoutNode[tree.Count];
        for (int i = 0; i < tree.Count; i++)
        {
            var (run, parent) = tree[i];
            var view = nodes[run.Id];
            long duration = run.IsActive && run.StartedAt is { } start
                ? (long)(model.Now - start).TotalSeconds : run.DurationSeconds ??
                    (run.EndedAt is { } end && run.StartedAt is { } began ? (long)(end - began).TotalSeconds : 0);
            float diameter = (float)(elapsed ? CanvasMath.ElapsedDiameter(duration) : CanvasMath.TokenDiameter(run.Tokens.Total));
            if (run.Kind == "subagent" && parent is not null && nodes.TryGetValue(parent, out var parentView) && parentView.Diameter > 0)
                diameter = CanvasIdentity.SubagentDiameter(diameter, parentView.Diameter);
            view.Diameter = diameter;
            view.Visual.SetDiameter(diameter);
            // Quantization keeps the simulation asleep for small elapsed-time changes.
            inputs[i] = new(run.Id, parent, run.Machine, MathF.Ceiling(diameter / 8) * 4);
        }
        var saved = model.CanvasPositionHistory.DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => item.Point);
        if (!layout.Synchronize(inputs, saved))
        {
            Place();
            return;
        }
        positionsDirty = true;
        quietSteps = 0;
        if (inputs.Length == 0 || !VisualPreferences.Animate)
            SettleImmediately();
        else if (!simulation.IsRunning) simulation.Start();
    }

    private void Simulate()
    {
        quietSteps = layout.Step() < CanvasLayout.SettledEnergy ? quietSteps + 1 : 0;
        Place();
        if (quietSteps < 4) return;
        simulation.Stop();
        if (autoFit) Fit();
        RememberPositions();
    }

    private void SettleImmediately()
    {
        simulation.Stop();
        for (int i = 0; i < 400 && layout.Step() >= CanvasLayout.SettledEnergy; i++) { }
        Place();
        if (autoFit) Fit();
        RememberPositions();
    }

    private void ApplyPreferences()
    {
        if (world is null) return;
        if (!VisualPreferences.Animate)
        {
            foreach (var item in retiring) item.Visual.Dispose();
            retiring.Clear();
            if (simulation.IsRunning) SettleImmediately();
        }
        Refresh();
    }

    private void RememberPositions()
    {
        if (!positionsDirty) return;
        positionsDirty = false;
        var history = model.CanvasPositionHistory;
        var current = tree.OrderByDescending(item => item.Run.UpdatedAt ?? item.Run.StartedAt)
            .Select(item =>
            {
                Vector2 position = layout.Position(item.Run.Id);
                return new CanvasPosition(item.Run.Id, position.X, position.Y);
            }).ToArray();
        var currentIds = current.Select(item => item.Id).ToHashSet();
        history.RemoveAll(item => currentIds.Contains(item.Id));
        history.InsertRange(0, current);
        _ = PersistPositions(history.Take(200).ToArray());
    }

    private async Task PersistPositions(CanvasPosition[] positions)
    {
        try
        {
            await model.UpdateSettingsAsync(settings => (settings.CanvasPositions ?? []).SequenceEqual(positions)
                ? settings : settings with { CanvasPositions = positions }, skipUnchanged: true);
        }
        catch (Exception ex) when (LiveViewModel.IsReadError(ex) || ex is OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private async Task SaveOptions()
    {
        if (world is null || savingOptions) return;
        savingOptions = true;
        finished.IsEnabled = sizeButton.IsEnabled = false;
        try
        {
            await model.UpdateSettingsAsync(settings => settings with
            {
                CanvasShowFinished = finished.IsChecked == true, CanvasSizeBy = sizeMode
            }, skipUnchanged: true);
            error.Visibility = Visibility.Collapsed;
            Refresh();
        }
        catch (Exception ex) when (LiveViewModel.IsReadError(ex) || ex is OperationCanceledException)
        {
            error.Text = ex.Message;
            error.Visibility = Visibility.Visible;
            finished.IsChecked = model.Settings.CanvasShowFinished;
            sizeMode = model.Settings.CanvasSizeBy;
            UpdateSizeText();
            foreach (var item in sizeMenu.Items.OfType<RadioMenuFlyoutItem>())
                item.IsChecked = item.Text == (sizeMode == CanvasSizeBy.Elapsed ? "Time" : "Tokens");
        }
        finally
        {
            savingOptions = false;
            finished.IsEnabled = sizeButton.IsEnabled = true;
        }
    }

    private Vector2 Center => new((float)ActualWidth / 2, (float)ActualHeight / 2);

    private void Place()
    {
        var circles = new List<(Vector2 Center, float Radius)>(nodes.Count);
        foreach (var (id, node) in nodes)
        {
            Vector2 position = layout.Position(id);
            node.Visual.Position(position);
            PlaceElement(node.Button, position, node.Diameter);
            PlaceElement(node.Mark, position, node.Diameter);
            float glyph = CanvasIdentity.GlyphSize(node.Diameter);
            node.Glyph.FontSize = glyph;
            bool badge = node.BadgeText.Text.Length > 0 && CanvasIdentity.ShowsBadge(node.Run.Tool, node.Diameter);
            node.Badge.Visibility = badge ? Visibility.Visible : Visibility.Collapsed;
            node.Badge.Margin = new Thickness(0, node.Diameter / 2 + glyph / 2 + 1, 0, 0);
            // Include the small hover lift and the visible rim in label clearance.
            circles.Add((position, node.Diameter * .51f + 2));
        }
        var placed = new List<CanvasLabelBox>(nodes.Count);
        foreach (var (id, node) in nodes.OrderByDescending(pair => pair.Value.Run.IsActive)
            .ThenByDescending(pair => pair.Value.Diameter).ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var label = CanvasLabelBox.Below(layout.Position(id), node.Diameter / 2);
            // Moving past one obstacle can encounter another farther down.
            float previousTop;
            do
            {
                previousTop = label.Top;
                foreach (var (center, radius) in circles)
                    label = label with { Top = label.ClearCircle(center, radius) };
                foreach (var other in placed)
                    if (label.Overlaps(other)) label = label with { Top = other.Bottom };
            } while (label.Top > previousTop);
            placed.Add(label);
            Canvas.SetLeft(node.Label, label.Left);
            Canvas.SetTop(node.Label, label.Top);
            node.Label.Visibility = zoom < .6f ? Visibility.Collapsed : Visibility.Visible;
        }

        foreach (var (link, edge) in edges)
        {
            bool visible = edge.Visual.Position(layout.Position(link.Parent), nodes[link.Parent].Diameter / 2,
                layout.Position(link.Child), nodes[link.Child].Diameter / 2);
            edge.Button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) PlaceElement(edge.Button, edge.Visual.Midpoint, 24 / zoom);
        }
        float top = nodes.Count == 0 ? -180 : nodes.Min(pair => layout.Position(pair.Key).Y - pair.Value.Diameter / 2) - 45;
        PlaceLabel(laptopA, new(-CanvasLayout.MachineOffset, top));
        PlaceLabel(laptopB, new(CanvasLayout.MachineOffset, top));
        laptopA.Opacity = laptopB.Opacity = .63;
        laptopA.Visibility = laptopB.Visibility = empty is null ? Visibility.Visible : Visibility.Collapsed;
        PlaceLabel(emptyLabel, new(0, 34));
    }

    private static void PlaceLabel(TextBlock label, Vector2 position)
    {
        label.Width = 180;
        Canvas.SetLeft(label, position.X - 90);
        Canvas.SetTop(label, position.Y);
    }

    private static void PlaceElement(FrameworkElement element, Vector2 center, float size)
    {
        element.Width = element.Height = size;
        Canvas.SetLeft(element, center.X - size / 2);
        Canvas.SetTop(element, center.Y - size / 2);
    }

    private void ApplyTransform()
    {
        if (world is null) return;
        Vector2 offset = Center + pan;
        world.Offset = new(offset, 0);
        world.Scale = new(zoom, zoom, 1);
        overlayTransform.ScaleX = overlayTransform.ScaleY = zoom;
        overlayTransform.TranslateX = offset.X;
        overlayTransform.TranslateY = offset.Y;
        Place();
    }

    private void Fit()
    {
        if (world is null || ActualWidth < 1 || ActualHeight < 1) return;
        if (nodes.Count == 0)
        {
            zoom = 1;
            pan = Vector2.Zero;
        }
        else
        {
            Vector2 min = new(-CanvasLayout.MachineOffset, float.MaxValue);
            Vector2 max = new(CanvasLayout.MachineOffset, float.MinValue);
            foreach (var (id, node) in nodes)
            {
                Vector2 pos = layout.Position(id);
                min = Vector2.Min(min, pos - new Vector2(94, node.Diameter / 2 + 60));
                max = Vector2.Max(max, new(pos.X + 94, (float)Canvas.GetTop(node.Label) + CanvasLabelBox.Height));
            }
            zoom = Math.Clamp(Math.Min(((float)ActualWidth - 32) / (max.X - min.X),
                ((float)ActualHeight - 72) / (max.Y - min.Y)), .4f, 1);
            pan = -(min + max) / 2 * zoom + new Vector2(0, 22);
        }
        ApplyTransform();
    }

    private void ZoomAt(float requested, Vector2 point)
    {
        autoFit = false;
        float target = Math.Clamp(requested, .4f, 2);
        Vector2 relative = point - Center;
        pan = relative - (relative - pan) * (target / zoom);
        zoom = target;
        ApplyTransform();
    }

    private void KeepFocusVisible(Button button, Vector2 point)
    {
        if (button.FocusState != FocusState.Keyboard) return;
        Vector2 screen = Center + pan + point * zoom;
        if (screen.X >= 24 && screen.X <= ActualWidth - 24 && screen.Y >= 54 && screen.Y <= ActualHeight - 24) return;
        autoFit = false;
        pan = -point * zoom;
        ApplyTransform();
    }

    private void PanStarted(object sender, PointerRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, viewport)) return;
        var point = args.GetCurrentPoint(viewport);
        if (!point.IsInContact && !point.Properties.IsLeftButtonPressed) return;
        if (!viewport.CapturePointer(args.Pointer)) return;
        pointers[args.Pointer.PointerId] = ToVector(point.Position);
        args.Handled = true;
    }

    private void PanMoved(object sender, PointerRoutedEventArgs args)
    {
        uint id = args.Pointer.PointerId;
        if (!pointers.TryGetValue(id, out var last)) return;
        Vector2 next = ToVector(args.GetCurrentPoint(viewport).Position);
        pointers[id] = next;
        autoFit = false;
        if (pointers.Count == 2)
        {
            Vector2 other = pointers.First(pair => pair.Key != id).Value;
            float before = Vector2.Distance(last, other);
            Vector2 midpoint = (last + other) / 2;
            if (before > 1) ZoomAt(zoom * Vector2.Distance(next, other) / before, midpoint);
            pan += (next - last) / 2;
        }
        else if (pointers.Count == 1) pan += next - last;
        ApplyTransform();
        args.Handled = true;
    }

    private void PanEnded(object sender, PointerRoutedEventArgs args)
    {
        if (pointers.Remove(args.Pointer.PointerId))
            viewport.ReleasePointerCapture(args.Pointer);
    }

    private static Vector2 ToVector(Point point) => new((float)point.X, (float)point.Y);

    private static bool ControlDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnCanvasKey(KeyRoutedEventArgs args)
    {
        if (args.Handled || sizeMenuOpen) return;
        var move = args.Key switch
        {
            VirtualKey.Left => new Vector2(-35, 0), VirtualKey.Right => new Vector2(35, 0),
            VirtualKey.Up => new Vector2(0, -35), VirtualKey.Down => new Vector2(0, 35), _ => Vector2.Zero
        };
        if (move != Vector2.Zero && args.OriginalSource is not DropDownButton)
        {
            autoFit = false;
            pan += move;
            ApplyTransform();
        }
        else if (ControlDown() && ((int)args.Key is 0xBB or 0x6B)) ZoomAt(zoom * 1.2f, Center);
        else if (ControlDown() && ((int)args.Key is 0xBD or 0x6D)) ZoomAt(zoom / 1.2f, Center);
        else return;
        args.Handled = true;
    }
}
