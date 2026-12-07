using HqLive.App.Controls;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Numerics;
using Windows.System;

namespace HqLive.App;

internal sealed partial class MainWindow
{
    private readonly List<(Button Button, TextBlock Label, string Page)> navigation = [];
    private Button DetailClose = null!;
    private TextBlock DetailTitle = null!;
    private StackPanel DetailBody = null!;
    private ScrollViewer DetailScroll = null!;
    private bool DetailIsOpen => DetailOverlay.Visibility == Visibility.Visible;

    private static Style RowButtonStyle => (Style)Application.Current.Resources["GlassRowButton"];

    internal static FontIcon Glyph(string glyph, double size = 16) => new()
    {
        Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size
    };

    private void BuildSidebar()
    {
        var menu = new StackPanel { Spacing = 4 };
        var sidebar = new Grid();
        sidebar.RowDefinitions.Add(new() { Height = Star });
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sidebar.Children.Add(menu);
        menu.Children.Add(Item("Overview", "\uE80F"));
        menu.Children.Add(Item("Canvas", "\uE8A9"));
        menu.Children.Add(Item("Agents", "\uE716"));
        menu.Children.Add(Item("Projects", "\uE8B7"));
        menu.Children.Add(Item("Today", "\uE787"));
        menu.Children.Add(Item("Recall", "\uE81C"));
        menu.Children.Add(Item("Agent Rules", "\uE8A5"));
        var settings = Item("Settings", "\uE713");
        Grid.SetRow(settings, 1);
        sidebar.Children.Add(settings);
        var shell = Card(sidebar, new Thickness(8), GlassVariant.Thin, radius: 24);
        SidebarHost.Content = shell;
        Root.SizeChanged += (_, _) => ResizeSidebar();
        ResizeSidebar();
        UpdateNavigation();

        Button Item(string name, string glyph)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(Glyph(glyph, 18));
            var label = Text(name, "BodyStrong");
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            var button = Name(new GlassRowButton
            {
                Height = 40, CornerRadius = new CornerRadius(20), Style = RowButtonStyle,
                Padding = new Thickness(12, 0, 12, 0), Content = row
            }, name == "Canvas" ? "Live canvas" : name);
            ToolTipService.SetToolTip(button, name);
            button.Click += (_, _) => Navigate(name);
            button.KeyDown += (_, args) =>
            {
                int index = navigation.FindIndex(item => item.Button == button);
                int next = args.Key switch
                {
                    VirtualKey.Up => (index + navigation.Count - 1) % navigation.Count,
                    VirtualKey.Down => (index + 1) % navigation.Count,
                    _ => -1
                };
                if (next >= 0) args.Handled = navigation[next].Button.Focus(FocusState.Keyboard);
            };
            navigation.Add((button, label, name));
            return button;
        }

        void ResizeSidebar()
        {
            bool rail = Root.ActualWidth < 900;
            shell.Width = rail ? 64 : 220;
            foreach (var (button, label, _) in navigation)
            {
                label.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
                button.HorizontalContentAlignment = rail ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            }
        }
    }

    private void Navigate(string page)
    {
        if (currentPage == page) return;
        currentPage = page;
        UpdateNavigation();
        ShowPage();
    }

    private void UpdateNavigation()
    {
        foreach (var (button, _, page) in navigation)
        {
            button.Background = page == currentPage ? Brush("SelectionBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, page == currentPage ? "Selected" : "");
        }
    }

    private void BuildDetailSheet()
    {
        DetailTitle = Text("", "Subtitle");
        DetailTitle.MaxLines = 2;
        DetailTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        DetailTitle.VerticalAlignment = VerticalAlignment.Center;
        DetailClose = Name(new GlassRowButton
        {
            Style = RowButtonStyle, Width = 32, Height = 32, CornerRadius = new CornerRadius(16),
            HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(0), Content = Glyph("\uE711", 14)
        }, "Close details");
        ToolTipService.SetToolTip(DetailClose, "Close details");
        DetailClose.Click += (_, _) => CloseDetail();
        DetailDimmer.PointerPressed += (_, _) => CloseDetail();
        var header = Columns(Star, GridLength.Auto);
        header.Children.Add(DetailTitle);
        Grid.SetColumn(DetailClose, 1);
        header.Children.Add(DetailClose);

        DetailBody = new StackPanel { Spacing = 16, Padding = new Thickness(0, 0, 4, 16) };
        DetailScroll = Name(new ScrollViewer
        {
            Content = DetailBody, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        }, "Run details");
        var layout = new Grid { RowSpacing = 16 };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = Star });
        layout.Children.Add(header);
        Grid.SetRow(DetailScroll, 1);
        layout.Children.Add(DetailScroll);
        DetailHost.Width = 440;
        ElementCompositionPreview.SetIsTranslationEnabled(DetailHost, true);
        DetailHost.Content = Card(layout, new Thickness(18, 16, 12, 0), GlassVariant.Thick, radius: 24);
    }

    private void ShowDetail()
    {
        if (DetailIsOpen) return;
        DetailOverlay.Visibility = Visibility.Visible;
        Workspace.IsHitTestVisible = false;
        Page.IsEnabled = SidebarHost.IsEnabled = false;
        if (!DetailClose.Focus(FocusState.Programmatic))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (DetailIsOpen) DetailClose.Focus(FocusState.Programmatic);
            });
        if (!VisualPreferences.Animate) return;
        var visual = ElementCompositionPreview.GetElementVisual(DetailHost);
        var compositor = visual.Compositor;
        using var slide = compositor.CreateVector3KeyFrameAnimation();
        using var spring = compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .8f), new Vector2(.2f, 1.04f));
        slide.Duration = TimeSpan.FromMilliseconds(320);
        slide.InsertKeyFrame(0, new Vector3(440, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero, spring);
        visual.Properties.StartAnimation("Translation", slide);
        VisualPreferences.Fade(DetailDimmer, 320);
    }

    private void StopDetailMotion()
    {
        var visual = ElementCompositionPreview.GetElementVisual(DetailHost);
        visual.Properties.StopAnimation("Translation");
        DetailHost.Translation = Vector3.Zero;
        VisualPreferences.StopFade(DetailDimmer);
    }

    private void CloseDetail()
    {
        if (!DetailIsOpen) return;
        DetailOverlay.Visibility = Visibility.Collapsed;
        StopDetailMotion();
        Workspace.IsHitTestVisible = true;
        Page.IsEnabled = SidebarHost.IsEnabled = true;
        detailVersion++;
        if (detailOrigin is Control control) control.Focus(FocusState.Keyboard);
        detailOrigin = null;
        detailRun = null;
        detailElapsed = null;
        DetailBody.Children.Clear();
        if (pageRefreshPending) RefreshPage();
    }
}
