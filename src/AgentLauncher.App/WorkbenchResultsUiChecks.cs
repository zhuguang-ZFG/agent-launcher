#if INTEGRATION_TESTS
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunWorkbenchResultsUiChecksAsync(Action<string, bool> check, Func<bool, string, Task> resize, string folder)
    {
        var previousLayout = workbenchResultsLayout;
        var previousError = ErrorText.Text;var previousProgress = ProgressText.Text;var previousTheme = config.Theme;
        ErrorText.Text = "";ProgressText.Text = "";
        var panes = workbenchPanes.ToArray();
        var first = panes[0];var second = panes[1];
        var firstView = embeddedViews[first.Id];var previousClient = firstView.Client;
        var firstScreen = new TerminalScreen(80, 8);firstScreen.Feed("会话甲的构建结果：通过\r\n");
        var secondScreen = new TerminalScreen(80, 8);secondScreen.Feed("会话乙的测试结果：12 项通过\r\n");
        first.Card.Show(firstScreen.Snapshot());second.Card.Show(secondScreen.Snapshot());
        try
        {
            await resize(true, "results-wide");FocusWorkbenchPane(first);
            var terminalWidth = WorkbenchScroll.ActualWidth;
            WorkbenchResultsToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);await workbenchResultsSaved;
            check("WS09 results occupy an independent wide panel and keep the same terminals", WorkbenchResultsPanel.IsVisible
                && WorkbenchResultsDivider.IsVisible && WorkbenchScroll.ActualWidth < terminalWidth - 300
                && workbenchPanes.SequenceEqual(panes) && WorkbenchResultsText.IsReadOnly);
            WorkbenchResultsRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await workbenchResultsRead;
            check("WS09 offline results disclose last-screen fallback and identify the selected session", WorkbenchResultsText.Text.Contains("会话甲")
                && WorkbenchResultsText.Text.Contains("仅导出最后收到") && WorkbenchResultsTitle.Text == first.Plan.Name
                && WorkbenchResultsContext.Text.Contains(PaneWorkingDirectory(first.Plan)) && WorkbenchResultsExport.IsEnabled);
            WorkbenchResultsText.Select(0, 5);RefreshWorkbenchNavigation();
            check("WS09 status refresh preserves output selection", WorkbenchResultsText.SelectionLength == 5);
            FocusWorkbenchPane(second);
            check("WS09 selecting another session never shows the previous session output", WorkbenchResultsText.Text == "" && WorkbenchResultsTitle.Text == second.Plan.Name);
            WorkbenchResultsRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await workbenchResultsRead;
            var secondText = WorkbenchResultsText.Text;
            FocusWorkbenchPane(first);
            check("WS09 returning to a session restores its own output", WorkbenchResultsText.Text.Contains("会话甲") && !WorkbenchResultsText.Text.Contains("会话乙"));

            // Real protocol read held across a selection change: late A must never overwrite B.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var server = new NamedPipeServerStream(TerminalPipeClient.PipeName(first.Id), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var connected = server.WaitForConnectionAsync(timeout.Token);
            using var client = await TerminalPipeClient.ConnectAsync(first.Id, TimeSpan.FromSeconds(3), timeout.Token);
            await connected;firstView.Client = client;
            var pump = client.PumpAsync(_ => Task.CompletedTask, timeout.Token);
            try
            {
                WorkbenchResultsRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var pending = workbenchResultsRead;
                var frame = await TerminalWire.ReadFrameAsync(server, timeout.Token);
                var request = TerminalWire.Decode(frame!)!.Request!;
                check("WS10 reading results prevents duplicate refresh without blocking navigation", !WorkbenchResultsRefresh.IsEnabled
                    && !WorkbenchResultsExport.IsEnabled && !pending.IsCompleted && WorkbenchNavigationToggle.IsEnabled);
                FocusWorkbenchPane(second);
                await server.WriteAsync(TerminalWire.Frame(TerminalWire.EncodeReadback(firstScreen.Readback(request))), timeout.Token);
                await pending;
                check("WS10 late output remains assigned to its source session", WorkbenchResultsTitle.Text == second.Plan.Name
                    && WorkbenchResultsText.Text == secondText && workbenchResults[first.Id].Text.Contains("会话甲"));
                FocusWorkbenchPane(first);var previousText = WorkbenchResultsText.Text;
                var otherRead = client.ReadTranscriptAsync(timeout.Token);
                frame = await TerminalWire.ReadFrameAsync(server, timeout.Token);request = TerminalWire.Decode(frame!)!.Request!;
                WorkbenchResultsRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await workbenchResultsRead;
                check("WS10 a busy export preserves the last result and offers retry", WorkbenchResultsText.Text == previousText
                    && WorkbenchResultsStatus.Text.Contains("读取失败") && WorkbenchResultsRefresh.IsEnabled);
                await server.WriteAsync(TerminalWire.Frame(TerminalWire.EncodeReadback(firstScreen.Readback(request))), timeout.Token);
                await otherRead;
            }
            finally
            {
                firstView.Client = previousClient;client.Dispose();timeout.Cancel();
                try { await pump; } catch (OperationCanceledException) { }
            }

            await FocusElementForChecksAsync(WorkbenchResultsDivider);
            WorkbenchResultsDivider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Left) { RoutedEvent = Keyboard.KeyDownEvent });
            UpdateLayout();RefreshWorkbenchNavigation();UpdateLayout();
            WorkbenchResultsDivider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Left) { RoutedEvent = Keyboard.KeyUpEvent });
            await workbenchResultsSaved;
            check("WS11 result resize survives status refresh and persists", Math.Abs(WorkbenchResultsColumn.ActualWidth - 336) < 1
                && new WorkbenchResultsLayoutStore().Load() is { Width: 336, Expanded: true });
            var reopened = new MainWindow([]) { backgroundFixtureForChecks = true };
            try
            {
                await reopened.LoadWorkbenchResultsLayoutAsync();
                check("WS11 a new window restores result width and expanded preference", reopened.workbenchResultsLayout is { Width: 336, Expanded: true });
            }
            finally { reopened.closing = true;reopened.Close(); }
            WorkbenchResultsRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await workbenchResultsRead;
            CaptureQuickActions(this, Path.Combine(folder, "workbench-results-wide-light.png"));
            config.Theme = "dark";ApplyTheme();UpdateLayout();
            CaptureQuickActions(this, Path.Combine(folder, "workbench-results-wide-dark.png"));
            config.Theme = previousTheme;ApplyTheme();
            var layoutFile = Store.FilePath("workbench-results-layout.json");var saved = File.ReadAllBytes(layoutFile);
            await resize(false, "results-narrow");var narrowWidth = WorkbenchScroll.ActualWidth;
            check("WS11 narrow windows retain terminal space until results are explicitly opened", !WorkbenchResultsPanel.IsVisible);
            WorkbenchResultsToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
            check("WS11 narrow results overlay keeps terminal dimensions and output", WorkbenchResultsPanel.IsVisible
                && Math.Abs(WorkbenchScroll.ActualWidth - narrowWidth) < 1 && WorkbenchResultsText.Text.Contains("会话甲"));
            CaptureQuickActions(this, Path.Combine(folder, "workbench-results-narrow-light.png"));
            WorkbenchNavigationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
            check("WS11 narrow navigation and output drawers do not obstruct each other", WorkbenchNavigation.IsVisible && !WorkbenchResultsPanel.IsVisible);
            FocusWorkbenchPane(first);await resize(true, "results-restored");
            check("WS11 temporary overlays preserve desktop layout bytes", File.ReadAllBytes(layoutFile).SequenceEqual(saved) && WorkbenchResultsPanel.IsVisible);
            var navigationState = workbenchNavigationState;var resultState = workbenchResultsLayout;
            var transform = (ScaleTransform)WorkbenchWorkspace.LayoutTransform;
            try
            {
                workbenchNavigationState = workbenchNavigationState with { Width = 320 };
                workbenchResultsLayout = workbenchResultsLayout with { Width = 560 };
                var scale = transform.ScaleX * WorkbenchWorkspace.ActualWidth / 1220;
                WorkbenchWorkspace.LayoutTransform = new ScaleTransform(scale, scale);
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);ArrangeWorkbenchNavigation();UpdateLayout();
                check("WS11 maximum side panels retain a usable terminal viewport near the wide breakpoint", WorkbenchResultsPanel.IsVisible
                    && WorkbenchScroll.ViewportWidth >= 460 && WorkbenchResultsPanel.ActualWidth >= 240);
            }
            finally
            {
                workbenchNavigationState = navigationState;workbenchResultsLayout = resultState;
                WorkbenchWorkspace.LayoutTransform = transform;UpdateLayout();ArrangeWorkbenchNavigation();UpdateLayout();
            }
            foreach (var payload in new[] { "null", "{broken", "{\"SchemaVersion\":99}", "{\"Width\":9000}" })
            {
                File.WriteAllText(layoutFile, payload);
                var invalid = new MainWindow([]) { backgroundFixtureForChecks = true };
                try
                {
                    await invalid.LoadWorkbenchResultsLayoutAsync();invalid.SaveWorkbenchResultsLayout();await invalid.workbenchResultsSaved;
                    check("WS11 invalid result preferences remain intact " + payload, File.ReadAllText(layoutFile) == payload
                        && invalid.WorkbenchResultsLayoutNotice.Visibility == Visibility.Visible && invalid.WorkbenchResultsToggle.IsEnabled);
                }
                finally { invalid.closing = true;invalid.Close();File.WriteAllBytes(layoutFile, saved); }
            }
        }
        finally
        {
            firstView.Client = previousClient;await workbenchResultsRead;await workbenchResultsSaved;
            workbenchResultsLayout = previousLayout;workbenchResultsDrawer = false;ArrangeWorkbenchResults();
            ErrorText.Text = previousError;ProgressText.Text = previousProgress;config.Theme = previousTheme;ApplyTheme();
        }
    }
}
#endif
