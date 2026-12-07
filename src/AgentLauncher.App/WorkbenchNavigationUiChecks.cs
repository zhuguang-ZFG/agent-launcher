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
    private async Task RunStandaloneWorkbenchNavigationChecksAsync(Action<string, bool> check, string folder)
    {
        timer.Stop();taskTimer.Stop();
        config.EmbeddedTerminal = true;
        SessionNotifier.For(this).TestMode = true;
        WindowState = WindowState.Normal;Show();Activate();
        try
        {
            await RunWorkbenchUiChecksAsync(check, async (width, height) =>
            {
                Width = width;Height = height;
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            }, folder);
        }
        finally { ResetWorkbenchForChecks(); }
    }

    private async Task RunWorkbenchNavigationUiChecksAsync(Action<string, bool> check, Func<double, double, Task> resize, string folder)
    {
        var previousWidth = Width;var previousHeight = Height;var previousMaxWidth = MaxWidth;var previousScale = config.TextScalePercent;var previousTheme = config.Theme;
        var previousWorkspaceTransform = WorkbenchWorkspace.LayoutTransform;
        var previousExpanded = workbenchNavigationExpanded;var previousDrawer = workbenchNavigationDrawer;
        var previousNavigationState = workbenchNavigationState;
        var previousSuppress = suppressLaunchForChecks;var previousClicks = startPageLaunchClicksForChecks;
        var panes = workbenchPanes.ToArray();
        var views = panes.Select(pane => (pane.Id, View: embeddedViews[pane.Id], Client: embeddedViews[pane.Id].Client,
            Stopped: embeddedViews[pane.Id].Stop.IsCancellationRequested, Finished: embeddedViews[pane.Id].Finished, pane.Card)).ToArray();
        var draft = System.Text.Json.JsonSerializer.Serialize(config.Draft, Store.Json);
        async Task ResizeNavigationViewportAsync(bool wide, string variant)
        {
            WorkbenchWorkspace.LayoutTransform = previousWorkspaceTransform;
            await resize(wide ? Math.Min(1040, MaxWidth) : 700, wide ? 800 : 760);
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
            check("WS09 workbench exposes a result pane without replacing terminals", FindName("WorkbenchResultsToggle") is Button { IsVisible: true });
            var divider = FindName("WorkbenchNavigationDivider") as GridSplitter;
            check("WS07 main session sidebar exposes an accessible resize handle", divider is { IsVisible: true, Focusable: true });
            check("WS04 wide terminal workspace shows navigation for every existing pane", WorkbenchNavigation.IsVisible
                && WorkbenchNavigationColumn.ActualWidth == 200 && workbenchNavigationRows.Keys.ToHashSet().SetEquals(panes.Select(pane => pane.Id))
                && WorkbenchScroll.TranslatePoint(new Point(), WorkbenchWorkspace).X >= WorkbenchNavigation.ActualWidth);
            await FocusElementForChecksAsync(divider!);
            divider!.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, Key.Right) { RoutedEvent = Keyboard.KeyDownEvent });
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            RefreshWorkbenchNavigation();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("WS07 incoming session status does not undo an in-progress sidebar resize", Math.Abs(WorkbenchNavigationColumn.ActualWidth - 216) < 1);
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, Key.Right) { RoutedEvent = Keyboard.KeyUpEvent });
            await workbenchNavigationSaved;
            check("WS07 arrow resizing changes the main terminal viewport and persists the width", Math.Abs(WorkbenchNavigationColumn.ActualWidth - 216) < 1
                && Math.Abs(new WorkspaceNavigationStore("main-workbench").Load().Width - 216) < 1
                && WorkbenchScroll.TranslatePoint(new Point(), WorkbenchWorkspace).X >= 220
                && divider.Background is SolidColorBrush { Color.A: > 0 });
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
            await workbenchNavigationSaved;
            check("WS04 collapsing session navigation returns space to the same terminal canvas", !WorkbenchNavigation.IsVisible
                && WorkbenchScroll.ActualWidth >= openWidth + 179 && WorkbenchHost.Children.Count == panes.Length);
            var restored = new MainWindow([]) { backgroundFixtureForChecks = true };
            try
            {
                await restored.LoadWorkbenchNavigationLayoutAsync();
                check("WS07 a new main window loads the collapsed preference and last expanded width", !restored.workbenchNavigationExpanded
                    && restored.workbenchNavigationState.Width == 216 && !restored.workbenchNavigationPersistenceBlocked);
            }
            finally { restored.closing = true;restored.Close(); }
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await workbenchNavigationSaved;
            var beforeNarrow = System.IO.File.ReadAllBytes(Store.FilePath("workspace-navigation-main-workbench.json"));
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
                && ReferenceEquals(navigationButton, workbenchNavigationRows[target.Id].Button) && workbenchPanes.SequenceEqual(panes)
                && Math.Abs(WorkbenchNavigationColumn.ActualWidth - 216) < 1);
            await workbenchNavigationSaved;
            check("WS07 temporary drawer navigation never overwrites the desktop preference", beforeNarrow.SequenceEqual(
                System.IO.File.ReadAllBytes(Store.FilePath("workspace-navigation-main-workbench.json"))));
            CaptureQuickActions(this, System.IO.Path.Combine(folder, "workbench-session-navigation-light.png"));
            await FocusElementForChecksAsync(divider);
            foreach (var (key, width) in new[] { (Key.Right, 320d), (Key.Left, 160d) })
            {
                for (var step = 0; step < 20; step++)
                {
                    divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
                    UpdateLayout();
                }
                divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, key) { RoutedEvent = Keyboard.KeyUpEvent });
                await workbenchNavigationSaved;
                check("WS07 keyboard resizing respects usable sidebar bounds " + width, Math.Abs(WorkbenchNavigationColumn.ActualWidth - width) < 1
                    && WorkbenchScroll.ViewportWidth > 500 && new WorkspaceNavigationStore("main-workbench").Load().Width == width);
            }
            divider.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);await workbenchNavigationSaved;
            check("WS07 double-click restores default sidebar width and saves it", Math.Abs(WorkbenchNavigationColumn.ActualWidth - 200) < 1
                && new WorkspaceNavigationStore("main-workbench").Load().Width == 200);
            check("WS04 session navigation never launches, replaces, reconnects or stops terminal views", startPageLaunchClicksForChecks == 0
                && views.All(item => embeddedViews.TryGetValue(item.Id, out var view) && ReferenceEquals(view, item.View) && ReferenceEquals(view.Client, item.Client)
                    && ReferenceEquals(view.Card, item.Card) && view.Stop.IsCancellationRequested == item.Stopped && view.Finished == item.Finished)
                && draft == System.Text.Json.JsonSerializer.Serialize(config.Draft, Store.Json));
            var layoutPath = Store.FilePath("workspace-navigation-main-workbench.json");
            foreach (var payload in new[] { "{broken", "null", "{\"SchemaVersion\":9,\"Width\":216}", "{\"SchemaVersion\":1,\"Width\":999999}" })
            {
                System.IO.File.WriteAllText(layoutPath, payload);
                var invalid = new MainWindow([]) { backgroundFixtureForChecks = true };
                try
                {
                    await invalid.LoadWorkbenchNavigationLayoutAsync();
                    invalid.SaveWorkbenchNavigationLayout();await invalid.workbenchNavigationSaved;
                    check("WS08 main layout damage remains intact and does not disable session navigation " + payload,
                        System.IO.File.ReadAllText(layoutPath) == payload && invalid.workbenchNavigationState.Width == 200
                        && invalid.WorkbenchLayoutNotice.Visibility == Visibility.Visible && invalid.WorkbenchNavigationToggle.IsEnabled);
                }
                finally { invalid.closing = true;invalid.Close();System.IO.File.WriteAllBytes(layoutPath, beforeNarrow); }
            }
            await RunWorkbenchResultsUiChecksAsync(check, ResizeNavigationViewportAsync, folder);
        }
        finally
        {
            await workbenchNavigationSaved;
            workbenchNavigationState = previousNavigationState;
            workbenchNavigationExpanded = previousExpanded;workbenchNavigationDrawer = previousDrawer;
            suppressLaunchForChecks = previousSuppress;startPageLaunchClicksForChecks = previousClicks;
            WorkbenchWorkspace.LayoutTransform = previousWorkspaceTransform;MaxWidth = previousMaxWidth;
            config.TextScalePercent = previousScale;config.Theme = previousTheme;ApplyTheme();await resize(previousWidth, previousHeight);
            RefreshWorkbenchNavigation();
        }
    }
}
#endif
