#if INTEGRATION_TESTS
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task CheckWorkbenchNavigationAndBroadcastAsync(Action<string, bool> check, Func<double, double, Task> resize,
        Func<int, string, LaunchItem> makePlan, string folder)
    {
        var previousError = ErrorText.Text;
        var previousProgress = ProgressText.Text;
        var previousWidth = Width;
        var previousHeight = Height;
        var plans = Enumerable.Range(1, 4).Select(i => makePlan(i, "广播窗格" + i)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        NamedPipeServerStream Server(int index) => new(TerminalPipeClient.PipeName(plans[index].Id), PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1024, 4096);
        async Task<string> NextInput(NamedPipeServerStream server)
        {
            while (await TerminalWire.ReadFrameAsync(server, timeout.Token) is { } frame)
                if (TerminalWire.Decode(frame)?.Input is { } bytes) return Encoding.UTF8.GetString(bytes);
            throw new EndOfStreamException("广播管道在输入到达前关闭。");
        }
        using var first = Server(0);
        using var second = Server(1);
        try
        {
            ResetWorkbenchForChecks();
            await resize(1150, 760);
            EnterWorkbench(plans.Take(3).ToArray());
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            FocusWorkbenchPane(workbenchPanes[0]);
            var alt2 = RaiseWindowPreviewKeyDownForChecks(Key.D2, ModifierKeys.Alt, imeProcessed: true);
            var spatial = ModifierKeys.Control | ModifierKeys.Alt;
            var down = RaiseWindowPreviewKeyDownForChecks(Key.Down, spatial, imeProcessed: true);
            var plainLeft = RaiseWindowPreviewKeyDownForChecks(Key.Left, ModifierKeys.Alt);
            check("PW03 IME-wrapped numbered and spatial shortcuts navigate the split and reserve plain Alt+Left for the terminal",
                alt2.Handled && down.Handled && !plainLeft.Handled && focusedPaneId == plans[2].Id
                && ReferenceEquals(Keyboard.FocusedElement, workbenchPanes[2].Card));
            ToggleMaximizeWorkbenchPane(workbenchPanes[2]);
            RaiseWindowPreviewKeyDownForChecks(Key.D1, ModifierKeys.Alt);
            check("PW03 Alt+number changes the maximized pane and keyboard focus", maximizedPaneId == plans[0].Id
                && workbenchPanes[1].Root.Visibility == Visibility.Collapsed && ReferenceEquals(Keyboard.FocusedElement, workbenchPanes[0].Card));
            RaiseWindowPreviewKeyDownForChecks(Key.Right, spatial);
            var missing = RaiseWindowPreviewKeyDownForChecks(Key.D9, ModifierKeys.Alt);
            check("PW03 spatial navigation uses the grid behind a maximized pane and ignores a missing pane number",
                missing.Handled && maximizedPaneId == plans[1].Id && focusedPaneId == plans[1].Id
                && ReferenceEquals(Keyboard.FocusedElement, workbenchPanes[1].Card) && workbenchPanes[0].Root.Visibility == Visibility.Collapsed);
            RestoreWorkbenchGrid();
            AttachWorkbenchPane(plans[3]);
            check("PW03 attaching a new view creates one selectable pane per attempt", workbenchPanes.Count == 4
                && workbenchPanes.Select(pane => pane.Id).Distinct().Count() == 4);
            SetWorkbenchPaneStatusForChecks(plans[3].Id, WorkbenchPaneStatus.Exited, "已退出");
            var action = BuildQuickActions().Single(item => item.Id == "broadcast");
            check("PW03 broadcast is unavailable while panes are connecting, disconnected or exited", !action.Enabled);

            var firstScreen = new TerminalScreen(32, 4);
            firstScreen.Feed("\x1b[?2004h");
            var secondScreen = new TerminalScreen(32, 4);
            var views = plans.Take(2).Select(plan => embeddedViews[plan.Id]).ToArray();
            for (var i = 0; i < views.Length; i++)
            {
                var server = i == 0 ? first : second;
                var attached = server.WaitForConnectionAsync(timeout.Token);
                _ = ConnectEmbeddedAsync(plans[i], views[i]);
                await attached;
                var screen = i == 0 ? firstScreen : secondScreen;
                await server.WriteAsync(TerminalWire.Frame(TerminalWire.EncodeSnapshot(screen.Snapshot())), timeout.Token);
            }
            while (views.Any(view => !view.ReceivedSnapshot)) await Task.Delay(10, timeout.Token);
            AddPaneClick(AddPaneButton, new());
            var menu = AddPaneButton.ContextMenu!;
            var menuItem = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, BroadcastActionTitle));
            check("PW03 both menus offer broadcast for connected panes", action.Enabled && menuItem.IsEnabled);
            menu.IsOpen = false;

            // Exercise Ctrl+K from a terminal, including selection and actual transmission through the dialog.
            FocusWorkbenchPane(workbenchPanes[0]);
            var exercisedDialog = false;
            var inspect = Dispatcher.InvokeAsync(() =>
            {
                var palette = OwnedWindows.OfType<QuickActionsWindow>().Single();
                try
                {
                    palette.SearchBox.Text = "广播输入";
                    palette.OpenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally { if (palette.IsVisible) palette.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            var submit = Dispatcher.InvokeAsync(() =>
            {
                var dialog = OwnedWindows.OfType<FormWindow>().Single(window => window.Title == "向多个窗格广播输入");
                try
                {
                    var choices = ReviewFind<CheckBox>(dialog).ToArray();
                    check("PW03 dialog defaults to every eligible pane, a multiline prompt and no Enter",
                        choices.Length == 3 && dialog.ReadValue(plans[0].Id.ToString()) == "true"
                        && dialog.ReadValue(plans[1].Id.ToString()) == "true" && dialog.ReadValue("enter") == "false"
                        && ReviewFind<TextBox>(dialog).Any(box => box.AcceptsReturn));
                    dialog.SetValue("prompt", "检查构建日志");
                    dialog.SetValue(plans[1].Id.ToString(), "false");
                    if (!string.IsNullOrWhiteSpace(folder))
                    {
                        dialog.UpdateLayout();
                        CaptureQuickActions(dialog, Path.Combine(folder, "workbench-broadcast.png"));
                    }
                    ReviewFind<Button>(dialog).Single(button => Equals(button.Content, "发送")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    exercisedDialog = true;
                }
                finally { if (!exercisedDialog && dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            var ctrlK = RaiseWindowPreviewKeyDownForChecks(Key.K, ModifierKeys.Control);
            await inspect;
            await submit;
            check("PW03 Ctrl+K from a focused terminal delivers only to the checked pane, without Enter",
                ctrlK.Handled && exercisedDialog && await NextInput(first) == "\x1b[200~检查构建日志\x1b[201~");

            var selected = plans.Take(2).Select(plan => (plan.Id, Label: plan.Name)).ToArray();
            var confirmations = 0;
            string[] warned = [];
            bool Confirm(string[] names) { confirmations++; warned = names; return true; }
            var beforeCancel = ProgressText.Text;
            var canceled = !await BroadcastToWorkbenchPanesAsync(selected, "must-not-arrive\ncancel", true, _ => false);
            await BroadcastToWorkbenchPanesAsync(selected, "甲\r\n乙\x1b[201~", true, Confirm);
            check("PW03 canceled mixed multiline input writes nowhere; confirmed recipients use their own paste mode and optional trailing Enter",
                canceled && beforeCancel.Contains("1/1", StringComparison.Ordinal)
                && confirmations == 1 && warned.SequenceEqual([plans[1].Name])
                && await NextInput(first) == "\x1b[200~甲\n乙\x1b[201~\r" && await NextInput(second) == "甲\r乙\r");

            await BroadcastToWorkbenchPanesAsync(selected, "mode\nswitch", false, _ =>
            {
                firstScreen.Feed("\x1b[?2004l");
                views[0].Card.Show(firstScreen.Snapshot());
                return true;
            });
            check("PW03 a pane disabling bracketed paste after confirmation needs its own consent before it can receive raw newlines",
                ProgressText.Text.Contains("1/2", StringComparison.Ordinal) && ErrorText.Text.Contains(plans[0].Name, StringComparison.Ordinal)
                && await NextInput(second) == "mode\rswitch");
            var largePrompt = new string('x', 60 * 1024);
            // The first pipe stays connected without reading, the second consumes the same complete input frame.
            var healthyRead = NextInput(second);
            var watch = Stopwatch.StartNew();
            await BroadcastToWorkbenchPanesAsync(selected, largePrompt, true, _ => throw new InvalidOperationException());
            check("PW03 a stalled pipe times out as uncertain and a healthy pane still receives one prompt plus Enter",
                watch.Elapsed < TimeSpan.FromSeconds(8) && await healthyRead == largePrompt + "\r"
                && ProgressText.Text.Contains("1/2", StringComparison.Ordinal) && ErrorText.Text.Contains("送达未知", StringComparison.Ordinal)
                && ErrorText.Text.Contains(plans[0].Name, StringComparison.Ordinal) && views.All(view => view.PendingBytes == 0));
            await BroadcastToWorkbenchPanesAsync(selected, "继续", false, _ => throw new InvalidOperationException());
            check("PW03 a failed pipe does not count as delivered or prevent the other selected pane receiving input",
                await NextInput(second) == "继续" && ProgressText.Text.Contains("1/2", StringComparison.Ordinal)
                && ErrorText.Text.Contains(plans[0].Name, StringComparison.Ordinal) && views.All(view => view.PendingBytes == 0));
        }
        finally
        {
            ResetWorkbenchForChecks();
            await resize(previousWidth, previousHeight);
            ErrorText.Text = previousError;
            ProgressText.Text = previousProgress;
        }
    }
}
#endif
