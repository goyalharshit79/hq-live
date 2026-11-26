using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HqLive.App.Controls;

internal sealed class LiveAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? controller;
    private readonly SystemBackdropConfiguration configuration = new() { IsInputActive = true };
    private ICompositionSupportsSystemBackdrop? target;
    private XamlRoot? root;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        target = connectedTarget;
        root = xamlRoot;
        VisualPreferences.Changed += Update;
        Update();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot) => Update();

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        VisualPreferences.Changed -= Update;
        controller?.Dispose();
        controller = null;
        disconnectedTarget.SystemBackdrop = null;
        target = null;
        root = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }

    private void Update()
    {
        if (target is null || root is null) return;
        var defaults = GetDefaultSystemBackdropConfiguration(target, root);
        if (defaults is null) return;
        bool dark = (root.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
        var tint = dark ? Color.FromArgb(255, 26, 27, 30) : Color.FromArgb(255, 242, 243, 245);
        if (root.Content is Microsoft.UI.Xaml.Controls.Panel panel)
            panel.Background = new SolidColorBrush(tint);
        if (!VisualPreferences.Transparent || !DesktopAcrylicController.IsSupported())
        {
            controller?.Dispose();
            controller = null;
            target.SystemBackdrop = null;
            return;
        }

        configuration.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        configuration.IsHighContrast = defaults.IsHighContrast;
        try
        {
            if (controller is null)
            {
                controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin };
                controller.SetSystemBackdropConfiguration(configuration);
                controller.AddSystemBackdropTarget(target);
            }
            controller.TintColor = controller.FallbackColor = tint;
            controller.TintOpacity = dark ? .45f : .35f;
            controller.LuminosityOpacity = dark ? .55f : .75f;
            if (root.Content is Microsoft.UI.Xaml.Controls.Panel acrylicPanel)
                acrylicPanel.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            controller?.Dispose();
            controller = null;
        }
    }
}
