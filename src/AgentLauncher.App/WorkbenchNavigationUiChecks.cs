#if INTEGRATION_TESTS
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunWorkbenchNavigationUiChecksAsync(Action<string, bool> check, Func<double, double, Task> resize, string folder)
    {
        var previousWidth = Width;var previousHeight = Height;var previousMaxWidth = MaxWidth;var previousScale = config.TextScalePercent;var previousTheme = config.Theme;
        var previousWorkspaceTransform = WorkbenchWorkspace.LayoutTransform;
        var previousExpanded = workbenchNavigationExpanded;var previousDrawer = workbenchNavigationDrawer;
        var previousSuppress = suppressLaunchForChecks;var previousClicks = startPageLaunchClicksForChecks;
        var panes = workbenchPanes.ToArray();
        var views = panes.Select(pane => (pane.Id, View: embeddedViews[pane.Id], Client: embeddedViews[pane.Id].Client,
            Stopped: embeddedViews[pane.Id].Stop.IsCancellationRequested, Finished: embeddedViews[pane.Id].Finished, pane.Card)).ToArray();
        var draft = System.Text.Json.JsonSerializer.Serialize(config.Draft, Store.Json);
        async Task ResizeNavigationViewportAsync(bool wide, string variant)
        {
            WorkbenchWorkspace.LayoutTransform = previousWorkspaceTransform;
            await resize(wide ? 1440 : 700, wide ? 800 : 760);
            var availableWidth = WorkbenchWorkspace.ActualWidth;
            var scale = wide ? availableWidth / 1440 : 1;
            // Windows limits HWND dimensions to the desktop's maximum tracking size. Keep a real,
            // constrained window and exercise a full logical workspace through WPF's layout transform.
            if (wide) WorkbenchWorkspace.LayoutTransform = new ScaleTransform(scale, scale);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            Store.Save(System.IO.Path.Combine(folder, "workbench-navigation-" + variant + "-geometry.json"), new { RequestedWidth = wide ? 1440 : 700,
                Window = WindowDiagnosticsForChecks(), AvailableWidth = availableWidth, WorkspaceWidth = WorkbenchWorkspace.ActualWidth, Scale = scale,
                NavigationVisible = WorkbenchNavigation.IsVisible, NavigationWidth = WorkbenchNavigation.ActualWidth, ColumnWidth = WorkbenchNavigationColumn.ActualWidth,
                TerminalOffset = WorkbenchScroll.TranslatePoint(new Point(), WorkbenchWorkspace).X, PaneCount = panes.Length, RowCount = workbenchNavigationRows.Count });
            check("WS04 " + variant + " viewport exercises the requested layout inside a constrained native window", ActualWidth <= 1041
                && (wide ? Math.Abs(WorkbenchWorkspace.ActualWidth - 1440) < 1 : WorkbenchWorkspace.ActualWidth < 1100));
        }
        try
        {
            suppressLaunchForChecks = true;startPageLaunchClicksForChecks = 0;
            workbenchNavigationExpanded = true;workbenchNavigationDrawer = false;
            MaxWidth = Math.Min(previousMaxWidth, 1040);
            config.TextScalePercent = 100;config.Theme = "dark";ApplyTheme();await ResizeNavigationViewportAsync(true, "wide-dark");
            RefreshWorkbenchNavigation();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 wide terminal workspace shows navigation for every existing pane", WorkbenchNavigation.IsVisible
                && WorkbenchNavigationColumn.ActualWidth == 180 && workbenchNavigationRows.Keys.ToHashSet().SetEquals(panes.Select(pane => pane.Id))
                && WorkbenchScroll.TranslatePoint(new Point(), WorkbenchWorkspace).X >= WorkbenchNavigation.ActualWidth);
            var target = panes[1];var navigationButton = workbenchNavigationRows[target.Id].Button;
            navigationButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 selecting a session focuses its existing terminal and current navigation row", focusedPaneId == target.Id
                && ReferenceEquals(Keyboard.FocusedElement, target.Card) && navigationButton.IsChecked == true
                && workbenchNavigationRows.Values.Count(row => row.Button.IsChecked == true) == 1);
            SetPaneAttention(panes[0], true);
            check("WS04 session navigation shows real pending attention alongside project and Agent", workbenchNavigationRows[panes[0].Id].Status.Text == "待输入或确认"
                && workbenchNavigationRows[panes[0].Id].Project.Text == ProjectName(PaneWorkingDirectory(panes[0].Plan))
                && workbenchNavigationRows[panes[0].Id].Agent.Text.EndsWith(panes[0].Plan.Name, StringComparison.Ordinal));
            ClearPaneAttention(panes[0]);
            CaptureQuickActions(this, System.IO.Path.Combine(folder, "workbench-session-navigation-dark.png"));
            var openWidth = WorkbenchScroll.ActualWidth;
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 collapsing session navigation returns space to the same terminal canvas", !WorkbenchNavigation.IsVisible
                && WorkbenchScroll.ActualWidth >= openWidth + 179 && WorkbenchHost.Children.Count == panes.Length);
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await ResizeNavigationViewportAsync(false, "narrow");
            check("WS04 narrow workspace defaults to terminals with a reachable session toggle", !WorkbenchNavigation.IsVisible && WorkbenchNavigationToggle.IsVisible);
            var narrowWidth = WorkbenchScroll.ActualWidth;
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 narrow session drawer does not squeeze terminal pane geometry", WorkbenchNavigation.IsVisible
                && Math.Abs(WorkbenchScroll.ActualWidth - narrowWidth) < 1 && WorkbenchNavigation.ActualWidth < WorkbenchWorkspace.ActualWidth
                && ReferenceEquals(Keyboard.FocusedElement, workbenchNavigationRows[target.Id].Button));
            CaptureQuickActions(this, System.IO.Path.Combine(folder, "workbench-session-navigation-narrow.png"));
            var altOne = RaiseWindowPreviewKeyDownForChecks(Key.D1, ModifierKeys.Alt);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 Alt+1 closes the session drawer before focusing its existing terminal", altOne.Handled && !WorkbenchNavigation.IsVisible
                && focusedPaneId == panes[0].Id && ReferenceEquals(Keyboard.FocusedElement, panes[0].Card));
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var nextSession = RaiseWindowPreviewKeyDownForChecks(Key.Tab, ModifierKeys.Control);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 Ctrl+Tab closes the session drawer before focusing the next existing terminal", nextSession.Handled && !WorkbenchNavigation.IsVisible
                && focusedPaneId == panes[1].Id && ReferenceEquals(Keyboard.FocusedElement, panes[1].Card));
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var firstNavigation = workbenchNavigationRows[panes[0].Id].Button;
            await FocusElementForChecksAsync(firstNavigation);
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            firstNavigation.RaiseEvent(enter);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS04 Enter on a session closes the narrow drawer and focuses its terminal", enter.Handled && !WorkbenchNavigation.IsVisible
                && focusedPaneId == panes[0].Id && ReferenceEquals(Keyboard.FocusedElement, panes[0].Card));
            config.Theme = "light";ApplyTheme();await ResizeNavigationViewportAsync(true, "wide-light");
            check("WS04 restoring a wide window retains the same navigation controls and pane identities", WorkbenchNavigation.IsVisible
                && ReferenceEquals(navigationButton, workbenchNavigationRows[target.Id].Button) && workbenchPanes.SequenceEqual(panes));
            CaptureQuickActions(this, System.IO.Path.Combine(folder, "workbench-session-navigation-light.png"));
            check("WS04 session navigation never launches, replaces, reconnects or stops terminal views", startPageLaunchClicksForChecks == 0
                && views.All(item => embeddedViews.TryGetValue(item.Id, out var view) && ReferenceEquals(view, item.View) && ReferenceEquals(view.Client, item.Client)
                    && ReferenceEquals(view.Card, item.Card) && view.Stop.IsCancellationRequested == item.Stopped && view.Finished == item.Finished)
                && draft == System.Text.Json.JsonSerializer.Serialize(config.Draft, Store.Json));
        }
        finally
        {
            workbenchNavigationExpanded = previousExpanded;workbenchNavigationDrawer = previousDrawer;
            suppressLaunchForChecks = previousSuppress;startPageLaunchClicksForChecks = previousClicks;
            WorkbenchWorkspace.LayoutTransform = previousWorkspaceTransform;MaxWidth = previousMaxWidth;
            config.TextScalePercent = previousScale;config.Theme = previousTheme;ApplyTheme();await resize(previousWidth, previousHeight);
            RefreshWorkbenchNavigation();
        }
    }
}
#endif
