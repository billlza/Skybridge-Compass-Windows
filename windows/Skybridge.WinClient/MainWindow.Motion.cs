using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private long _sidebarChangedToken;
    private Storyboard? _fileTabTransition;

    private void ConfigureDesktopMotion()
    {
        _sidebarChangedToken = SidebarNavigation.RegisterPropertyChangedCallback(
            NavigationView.IsPaneOpenProperty, (_, _) => UpdateSidebarControl());
        UpdateSidebarControl();
        UpdateFileTabColors(animate: false);
        ViewModel.PropertyChanged += OnMotionStateChanged;
    }

    private void DisposeDesktopMotion()
    {
        ViewModel.PropertyChanged -= OnMotionStateChanged;
        SidebarNavigation.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, _sidebarChangedToken);
        _fileTabTransition?.Stop();
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs args) =>
        SidebarNavigation.IsPaneOpen = !SidebarNavigation.IsPaneOpen;

    private void UpdateSidebarControl()
    {
        bool open = SidebarNavigation.IsPaneOpen;
        SidebarToggle.IsChecked = open;
        string label = RemoteControlText(open ? "SidebarHide" : "SidebarShow");
        AutomationProperties.SetName(SidebarToggle, label);
        ToolTipService.SetToolTip(SidebarToggle, label);
        double left = open ? SidebarNavigation.OpenPaneLength - SidebarToggle.Width - 8 : 8;
        SidebarToggle.Margin = new Thickness(left, 8, 0, 0);
        TopBarTitle.Margin = new Thickness(open ? 0 : SidebarToggle.Width, 4, 0, 0);
    }

    private void OnMotionStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.SelectedFileTransferTab))
            UpdateFileTabColors(_uiSettings.AnimationsEnabled && FileTransferTab.IsLoaded && ViewModel.IsFileTransferSelected);
    }

    private void UpdateFileTabColors(bool animate)
    {
        // The two brushes are owned by their tabs. A rapid reversal starts at each displayed color.
        Color transferFrom = TransferTabInk.Color;
        Color historyFrom = HistoryTabInk.Color;
        _fileTabTransition?.Stop();
        var active = ((SolidColorBrush)Application.Current.Resources["SkyBridgeFileBlueBrush"]).Color;
        var inactive = ((SolidColorBrush)Application.Current.Resources["SkyBridgeTextSecondaryBrush"]).Color;
        bool transfer = ViewModel.SelectedFileTransferTab == 0;
        TransferTabInk.Color = transfer ? active : inactive;
        HistoryTabInk.Color = transfer ? inactive : active;
        if (!animate) return;
        var storyboard = new Storyboard();
        AddTransition(TransferTabInk, transferFrom);
        AddTransition(HistoryTabInk, historyFrom);
        _fileTabTransition = storyboard;
        storyboard.Begin();

        void AddTransition(SolidColorBrush ink, Color from)
        {
            var animation = new ColorAnimation
            {
                From = from, To = ink.Color, Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop
            };
            Storyboard.SetTarget(animation, ink);
            Storyboard.SetTargetProperty(animation, "Color");
            storyboard.Children.Add(animation);
        }
    }

    private void OnDashboardCardEntered(object sender, PointerRoutedEventArgs args) =>
        SetDashboardCardHover((FrameworkElement)sender, true);

    private void OnDashboardCardExited(object sender, PointerRoutedEventArgs args) =>
        SetDashboardCardHover((FrameworkElement)sender, false);

    private void SetDashboardCardHover(FrameworkElement card, bool hovered)
    {
        var visual = ElementCompositionPreview.GetElementVisual(card);
        if (!_uiSettings.AnimationsEnabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        visual.CenterPoint = new Vector3((float)card.ActualWidth / 2, (float)card.ActualHeight / 2, 0);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.Period = TimeSpan.FromSeconds(0.4);
        spring.DampingRatio = 0.75f;
        spring.FinalValue = new Vector3(hovered ? 1.005f : 1f, hovered ? 1.005f : 1f, 1);
        visual.StartAnimation("Scale", spring);
    }
}
