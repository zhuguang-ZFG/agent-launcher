#if INTEGRATION_TESTS
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunWorkbenchUiChecksAsync(Action<string, bool> check, Func<double, double, Task> resize, string folder)
    {
        await saveTask;
        await commandCheckTask;
        var previous = config;
        var previousStatus = status;
        var previousManagement = showingManagement;
        var previousReadOnly = readOnly;
        var previousError = ErrorText.Text;
        var previousTimer = timer.IsEnabled;
        var previousWidth = Width;
        var previousHeight = Height;
        timer.Stop();
        try
        {
            windowMode = MainWindowMode.StartPage;
            showingManagement = false;
            capDeniedSticky = false;
            config = new()
            {
                EmbeddedTerminal = true,
                Theme = "dark",
                Draft = new()
                {
                    Project = Store.Root,
                    Slots = Enumerable.Range(0, 7).Select(index => new Slot
                    {
                        AgentId = "codex",
                        Enabled = index < 6,
                        Profiles = new() { ["codex"] = new() { Executable = System.IO.Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe") } }
                    }).ToList()
                }
            };
            var sample = new MemorySnapshot(16 * ResourcePolicy.GiB, 12 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB, 24 * ResourcePolicy.GiB, 5, DateTimeOffset.UtcNow);
            status = new(true, "workbench-ui", [], sample);
            readOnly = false;
            ApplyWindowMode();
            ApplyTheme();
            Render();
            await commandCheckTask;
            UpdateLaunch();
            check("start page hides rail preview and extra launch actions",
                StartPagePanel.IsVisible
                && !Rail.IsVisible
                && !PreviewCard.IsVisible
                && !RefreshLaunchButton.IsVisible
                && !LaunchOptionsExpander.IsVisible);
            check("start page has a single launch button with the approved label",
                LaunchButton.IsVisible
                && Equals(LaunchButton.Content, StartPageSurface.LaunchButtonText(SelectedLaunchDraft().Slots.Count(slot=>slot.Enabled), false))
                && !LaunchHint.Text.Contains("预览不是")
                && !LaunchHint.Text.Contains("启动授权"));
            check("agent chips live on the start page", AgentChipPanel.IsVisible && ReviewFind<ToggleButton>(AgentChipPanel).Count(chip => chip.Tag is Guid) == 7);

            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var scrollBottom = StartPageScroll.TranslatePoint(new Point(0, StartPageScroll.ActualHeight), this).Y;
            var footerAt = StartPageActionRow.TranslatePoint(new Point(), this);
            var buttonAt = LaunchButton.TranslatePoint(new Point(), this);
            check("start-page content keeps its launch footer visible below the scrolling project list",
                StartPageColumn.ActualWidth > 0 && StartPageColumn.ActualWidth <= StartPageScroll.ViewportWidth
                && LaunchButton.IsVisible && LaunchButton.ActualWidth > 0 && LaunchButton.ActualHeight > 0
                && buttonAt.X >= -0.5 && buttonAt.Y >= -0.5
                && buttonAt.X + LaunchButton.ActualWidth <= ActualWidth + 0.5
                && buttonAt.Y + LaunchButton.ActualHeight <= ActualHeight + 0.5
                && footerAt.Y >= scrollBottom - 0.5 && buttonAt.Y >= footerAt.Y - 0.5);

            bool PaleFill(Color color) => 0.299 * color.R + 0.587 * color.G + 0.114 * color.B > 180;
            var projectBackgrounds = AgentChipPanel.Children.OfType<Border>().Select(row =>
                (Checked: ReviewFind<ToggleButton>(row).FirstOrDefault()?.IsChecked == true,
                 Fill: (row.Background ?? ProjectListFrame.Background) as SolidColorBrush)).ToArray();
            var selectedFill = projectBackgrounds.FirstOrDefault(row => row.Checked).Fill;
            var idleFill = projectBackgrounds.FirstOrDefault(row => !row.Checked).Fill;
            check("selected and idle project rows use distinct dark fills",
                SystemParameters.HighContrast
                || (selectedFill is { Color: var selectedColor } && !PaleFill(selectedColor)
                    && idleFill is { Color: var idleColor } && !PaleFill(idleColor) && selectedColor != idleColor));

            var readyCount = config.Draft.Slots.Count(IsSlotReady);
            check("seven ready chips are available beyond the old six-pane limit", readyCount == 7 && CountReadySelected() == 6);
            TrySelectOverCapReadyAgent();
            check("seventh ready agent can now be selected",
                CountReadySelected() == 7
                && config.Draft.Slots[6].Enabled
                && !LaunchHint.Text.Contains(StartPageSurface.CapDenied));
            UpdateLaunch();
            check("expanded selection stays available after a later refresh",
                CountReadySelected() == 7
                && !LaunchHint.Text.Contains(StartPageSurface.CapDenied));

            var chips = ReviewFind<ToggleButton>(AgentChipPanel).Where(chip => chip.Tag is Guid).ToArray();
            var projectRows = AgentChipPanel.Children.OfType<FrameworkElement>().ToArray();
            check("start page tab order is add project, local project rows, launch, then settings",
                ChooseProjectButton.TabIndex == 10
                && projectRows.Length == chips.Length && projectRows.Length > 0
                && projectRows.All(row => KeyboardNavigation.GetTabNavigation(row) == KeyboardNavigationMode.Local)
                && KeyboardNavigation.GetTabIndex(projectRows[0]) == 20
                && KeyboardNavigation.GetTabIndex(projectRows[^1]) == 20 + projectRows.Length - 1
                && LaunchButton.TabIndex == 80
                && LaunchButton.IsDefault
                && StartPageSettingsButton.TabIndex == 90
                && ChooseProjectButton.TabIndex < KeyboardNavigation.GetTabIndex(projectRows[0])
                && KeyboardNavigation.GetTabIndex(projectRows[^1]) < LaunchButton.TabIndex
                && LaunchButton.TabIndex < StartPageSettingsButton.TabIndex);

            var toggleId = config.Draft.Slots.First(slot => slot.Enabled && IsSlotReady(slot)).Id;
            var seventhId = config.Draft.Slots[6].Id;
            ToggleButton ChipFor(Guid id) => ReviewFind<ToggleButton>(AgentChipPanel).Single(button => Equals(button.Tag, id));
            Slot SlotFor(Guid id) => config.Draft.Slots.Single(slot => slot.Id == id);
            await FocusElementForChecksAsync(ChipFor(toggleId));
            var spaceOff = RaiseWindowPreviewKeyDownForChecks(Key.Space, ModifierKeys.None);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var toggledOff = spaceOff.Handled && !SlotFor(toggleId).Enabled && ChipFor(toggleId).IsChecked != true;
            await FocusElementForChecksAsync(ChipFor(toggleId));
            var spaceOn = RaiseWindowPreviewKeyDownForChecks(Key.Space, ModifierKeys.None);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("window PreviewKeyDown Space toggles the current agent chip when selection is allowed",
                spaceOn.Handled && toggledOff && SlotFor(toggleId).Enabled && ChipFor(toggleId).IsChecked == true);

            await FocusElementForChecksAsync(ChipFor(seventhId));
            var spaceSeventh = RaiseWindowPreviewKeyDownForChecks(Key.Space, ModifierKeys.None);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("window PreviewKeyDown Space deselects the seventh ready agent",
                spaceSeventh.Handled && !SlotFor(seventhId).Enabled && ChipFor(seventhId).IsChecked != true && CountReadySelected() == 6);

            await commandCheckTask;
            await saveTask;
            UpdateLaunch();
            check("start-page launch button is enabled and still the default button", LaunchButton.IsEnabled && LaunchButton.IsDefault);
            suppressLaunchForChecks = true;
            startPageLaunchClicksForChecks = 0;
            try
            {
                var projectAgent = ReviewFind<ComboBox>(AgentChipPanel).Single(combo => Equals(combo.Tag, toggleId));
                var selectedAgent = projectAgent.SelectedValue as string;
                await FocusElementForChecksAsync(projectAgent);
                var enterAgent = RaiseWindowPreviewKeyDownForChecks(Key.Enter, ModifierKeys.None);
                check("window PreviewKeyDown Enter in a closed project Agent selector blocks default launch",
                    enterAgent.Handled && startPageLaunchClicksForChecks == 0 && windowMode == MainWindowMode.StartPage && Equals(projectAgent.SelectedValue, selectedAgent));
                projectAgent.IsDropDownOpen = true;
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Input);
                var enterOpenAgent = RaiseWindowPreviewKeyDownForChecks(Key.Enter, ModifierKeys.None);
                check("window PreviewKeyDown Enter closes the project Agent dropdown without losing its selection or launching",
                    enterOpenAgent.Handled && !projectAgent.IsDropDownOpen && Equals(projectAgent.SelectedValue, selectedAgent)
                    && startPageLaunchClicksForChecks == 0 && SlotFor(toggleId).AgentId == selectedAgent);
                await FocusElementForChecksAsync(LaunchButton);
                var enterStart = RaiseWindowPreviewKeyDownForChecks(Key.Enter, ModifierKeys.None);
                check("window PreviewKeyDown Enter on the start page calls launch and stays on the start page",
                    enterStart.Handled
                    && startPageLaunchClicksForChecks == 1
                    && windowMode == MainWindowMode.StartPage
                    && LaunchButton.IsDefault);
            }
            finally
            {
                suppressLaunchForChecks = false;
            }

            var selectedUnready = config.Draft.Slots.First(slot => slot.Enabled);
            chipStatus[selectedUnready.Id] = (false, "命令不可用");
            RenderAgentChips();
            var unreadyChip = ReviewFind<ToggleButton>(AgentChipPanel).Single(button => Equals(button.Tag, selectedUnready.Id));
            check("already-selected unready chip can still be turned off", unreadyChip.IsEnabled && unreadyChip.IsChecked == true);
            unreadyChip.IsChecked = false;
            check("already-selected unready chip unchecks", !config.Draft.Slots.Single(slot => slot.Id == selectedUnready.Id).Enabled && unreadyChip.IsChecked == false);

            await GuardAsync(() => throw new System.IO.IOException("启动失败：没有启动任何 Agent"));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("start-page launch failure is visible",
                StartPagePanel.IsVisible
                && ErrorBanner.IsVisible
                && ErrorText.IsVisible
                && ErrorText.Text.Contains("启动失败")
                && LaunchHint.Text.Contains("启动失败"));

            ErrorText.Text = "";
            UpdateLaunch();
            CompleteLaunchSurface([], CountReadySelected(), "零启动原因：没有启动任何 Agent");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("zero started stays on the start page with the reason visible and the button restored",
                windowMode == MainWindowMode.StartPage
                && StartPagePanel.Visibility == Visibility.Visible
                && WorkbenchPanel.Visibility == Visibility.Collapsed
                && Equals(LaunchButton.Content, StartPageSurface.LaunchButtonText(SelectedLaunchDraft().Slots.Count(slot=>slot.Enabled), false))
                && ErrorBanner.IsVisible
                && ErrorText.IsVisible
                && ErrorText.Text.Contains("零启动原因")
                && LaunchHint.Text.Contains("零启动原因"));

            ErrorText.Text = "";
            LaunchItem FakePlan(int position, string name) => new(
                Guid.NewGuid(), Guid.NewGuid(), position, name, Store.Root,
                new WorkspaceIdentity(Store.Root, "workbench-" + position), false,
                new CommandSpec("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget);
            await CheckWorkbenchNavigationAndBroadcastAsync(check, resize, FakePlan, folder);
            var entries = new ControlEntry[]
            {
                new() { Plan = FakePlan(1, "工作台甲"), State = "Started", Detail = "已启动进程" },
                new() { Plan = FakePlan(2, "工作台乙"), State = "Started", Detail = "已启动进程" }
            };
            var startedCount = entries.Length;
            EnterWorkbench(entries);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("launching at least one agent switches the window into the workbench",
                startedCount >= 1
                && windowMode == MainWindowMode.Workbench
                && WorkbenchPanel.Visibility == Visibility.Visible
                && StartPagePanel.Visibility == Visibility.Collapsed);
            check("workbench hosts real terminal cards rather than the static preview",
                ReviewFind<TerminalCard>(WorkbenchHost).Count() == startedCount
                && PreviewCard.Visibility != Visibility.Visible);

            ResetWorkbenchForChecks();
            await CheckPaneGitAsync(check, FakePlan(1, "Git 窗格"), FakePlan(2, "共用窗格"));

            config.EmbeddedTerminal = false;
            config.TerminalPath = System.IO.Path.Combine(Store.Root, "missing-wt.exe");
            ResetWorkbenchForChecks();
            var missingTerminalRejected = false;
            try { await ResolveLaunchTerminalAsync(); }
            catch (System.IO.IOException) { missingTerminalRejected = true; }
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("missing external Terminal is rejected without opening an empty embedded card",
                missingTerminalRejected
                && windowMode == MainWindowMode.StartPage
                && !WorkbenchPanel.IsVisible
                && StartPagePanel.IsVisible
                && !EmbeddedPanel.IsVisible
                && embeddedViews.Count == 0 && workbenchPanes.Count == 0
                && !ReviewFind<TerminalCard>(WorkbenchHost).Any()
                && PreviewCard.Visibility != Visibility.Visible);
            config.EmbeddedTerminal = true;config.TerminalPath = "";

            ResetWorkbenchForChecks();
            var reopen = FakePlan(3, "重开会话");
            OpenEmbedded(reopen, false);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var hiddenBefore = windowMode == MainWindowMode.StartPage && !ReviewFind<TerminalCard>(WorkbenchHost).Any();
            var shown = await TryShowEmbeddedAsync(reopen);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var reopenCard = ReviewFind<TerminalCard>(WorkbenchHost).FirstOrDefault(card => AutomationProperties.GetName(card) == "重开会话 终端");
            check("reopening an embedded session from the start page shows a workbench terminal",
                hiddenBefore
                && shown
                && windowMode == MainWindowMode.Workbench
                && WorkbenchPanel.Visibility == Visibility.Visible
                && StartPagePanel.Visibility == Visibility.Collapsed
                && reopenCard is { IsVisible: true }
                && !EmbeddedPanel.IsVisible);

            ShowPartialLaunchNotice(1, 2, "内存不足");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("partial admission explains the shortfall on the workbench",
                WorkbenchNotice.IsVisible
                && WorkbenchNotice.Text == StartPageSurface.PartialLaunchLine(1, 1, "内存不足"));

            FrameworkElement? PaneRoot(string name)
            {
                var card = ReviewFind<TerminalCard>(WorkbenchHost).FirstOrDefault(item => AutomationProperties.GetName(item) == name + " 终端");
                DependencyObject? node = card;
                while (node is not null)
                {
                    if (node is FrameworkElement element && WorkbenchHost.Children.Contains(element)) return element;
                    node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
                }
                return null;
            }
            bool HasButton(FrameworkElement? root, string content) =>
                root is not null && ReviewFind<Button>(root).Any(button => Equals(button.Content, content) && button.IsVisible);
            void DoubleClick(FrameworkElement target)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Control.MouseDoubleClickEvent,
                    Source = target
                };
                target.RaiseEvent(args);
            }
            int VisibleHostTiles() =>
                WorkbenchHost.Children.OfType<FrameworkElement>().Count(child => child.IsVisible);

            ResetWorkbenchForChecks();
            var stopA = FakePlan(1, "停止甲");
            var stopB = FakePlan(2, "停止乙");
            EnterWorkbench([stopA, stopB]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var stopRootA = PaneRoot("停止甲");
            var stopButton = stopRootA is null ? null : ReviewFind<Button>(stopRootA).FirstOrDefault(button => Equals(button.Content, "中断"));
            if (stopButton is not null) stopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            stopRootA = PaneRoot("停止甲");
            check("interrupting an unconnected pane never invents an exit or offers restart",
                stopButton is not null && workbenchPanes.Single(pane => pane.Id == stopA.Id).Status != WorkbenchPaneStatus.Exited
                && HasButton(stopRootA, "中断") && !HasButton(stopRootA, StartPageSurface.RestartPane)
                && ErrorText.Text.Contains("尚未连接"));
            status = new(true, "workbench-ui", [new() { Plan = stopA, State = "Settled", Detail = "退出码 1" }, new() { Plan = stopB, State = "Started" }], status?.Memory);
            SyncWorkbenchPanesFromStatus();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("after a confirmed pane exit the workbench stays open and that pane offers restart",
                windowMode == MainWindowMode.Workbench
                && WorkbenchPanel.Visibility == Visibility.Visible
                && StartPagePanel.Visibility == Visibility.Collapsed
                && VisibleHostTiles() == 2
                && HasButton(stopRootA, StartPageSurface.RestartPane));
            ErrorText.Text = "";

            SetWorkbenchPaneStatusForChecks(stopB.Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("after all panes end the window stays on the workbench and offers a return to the start page",
                windowMode == MainWindowMode.Workbench
                && WorkbenchLayout.AfterAllPanesExited() == MainWindowMode.Workbench
                && WorkbenchPanel.Visibility == Visibility.Visible
                && StartPagePanel.Visibility == Visibility.Collapsed
                && BackToStartButton.IsVisible
                && Equals(BackToStartButton.Content, StartPageSurface.BackToStart));

            BackToStartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("clicking back to start returns to the start page",
                windowMode == MainWindowMode.StartPage
                && StartPagePanel.Visibility == Visibility.Visible
                && WorkbenchPanel.Visibility == Visibility.Collapsed);

            var again = FakePlan(1, "再次启动");
            EnterWorkbench([again]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("returning to the start page and launching again shows only the new tiles",
                windowMode == MainWindowMode.Workbench
                && VisibleHostTiles() == 1
                && PaneRoot("再次启动") is { IsVisible: true }
                && PaneRoot("停止甲") is null
                && PaneRoot("停止乙") is null);

            ResetWorkbenchForChecks();
            var waitPane = FakePlan(1, "等待甲");
            var pressurePane = FakePlan(2, "压力乙");
            var endedPane = FakePlan(3, "退出丙");
            EnterWorkbench([waitPane, pressurePane, endedPane]);
            SetWorkbenchPaneStatusForChecks(waitPane.Id, WorkbenchPaneStatus.Waiting);
            SetWorkbenchPaneStatusForChecks(pressurePane.Id, WorkbenchPaneStatus.Pressure);
            SetWorkbenchPaneStatusForChecks(endedPane.Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("Waiting and Pressure panes stay active so the return button stays hidden",
                windowMode == MainWindowMode.Workbench
                && !BackToStartButton.IsVisible
                && HasButton(PaneRoot("退出丙"), StartPageSurface.RestartPane)
                && !HasButton(PaneRoot("等待甲"), StartPageSurface.RestartPane)
                && !HasButton(PaneRoot("压力乙"), StartPageSurface.RestartPane));

            ResetWorkbenchForChecks();
            var capPlans = Enumerable.Range(1, WorkbenchLayout.MaxPanes).Select(index => FakePlan(index, "满格" + index)).ToArray();
            EnterWorkbench(capPlans);
            SetWorkbenchPaneStatusForChecks(capPlans[0].Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AddPaneButton is disabled at the pane limit including an exited unclosed tile",
                VisibleHostTiles() == WorkbenchLayout.MaxPanes
                && !AddPaneButton.IsEnabled
                && ((AddPaneButton.ToolTip as string) ?? "").Contains(StartPageSurface.CapDenied));

            ResetWorkbenchForChecks();
            var maxA = FakePlan(1, "铺满甲");
            var maxB = FakePlan(2, "铺满乙");
            EnterWorkbench([maxA, maxB]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var maxRoot = PaneRoot("铺满甲");
            var title = maxRoot is null ? null : ReviewFind<FrameworkElement>(maxRoot).FirstOrDefault(item => AutomationProperties.GetName(item) == "铺满甲 标题");
            if (title is not null) DoubleClick(title);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("double-click maximize shows only one tile on WorkbenchHost",
                title is not null
                && windowMode == MainWindowMode.Workbench
                && VisibleHostTiles() == 1
                && PaneRoot("铺满甲") is { IsVisible: true }
                && PaneRoot("铺满乙") is not { IsVisible: true });

            if (title is not null) DoubleClick(title);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("double-click again restores the grid",
                windowMode == MainWindowMode.Workbench
                && VisibleHostTiles() == 2
                && PaneRoot("铺满甲") is { IsVisible: true }
                && PaneRoot("铺满乙") is { IsVisible: true });

            ResetWorkbenchForChecks();
            var live = FakePlan(1, "停后同步");
            EnterWorkbench([live]);
            var livePane = workbenchPanes.Single(item => item.Id == live.Id);
            await InterruptWorkbenchPaneAsync(livePane);
            status = new Response(true, "workbench-ui", [new ControlEntry { Plan = live, State = "Started", Detail = "已启动进程" }], status?.Memory);
            SyncWorkbenchPanesFromStatus();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("an interrupted pane stays running while the monitor still reports it running",
                windowMode == MainWindowMode.Workbench
                && livePane.Status == WorkbenchPaneStatus.Running
                && !HasButton(PaneRoot("停后同步"), StartPageSurface.RestartPane)
                && HasButton(PaneRoot("停后同步"), "中断"));
            foreach (var uncertain in new[] { "Unknown", "Disconnected", "Exited", "Reattaching" })
            {
                status = new(true, "workbench-ui", [new() { Plan = live, State = uncertain }], status?.Memory);
                SyncWorkbenchPanesFromStatus();
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                check("an unconfirmed " + uncertain + " pane stays active without a restart action", livePane.Status == WorkbenchPaneStatus.Waiting
                    && !HasButton(PaneRoot("停后同步"), StartPageSurface.RestartPane) && !BackToStartButton.IsVisible);
            }
            status = new(true, "workbench-ui", [new() { Plan = live, State = "Settled", Detail = "全部受管进程已退出" }], status?.Memory);
            SyncWorkbenchPanesFromStatus();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("only a confirmed terminal ledger state offers restart after an interrupt", livePane.Status == WorkbenchPaneStatus.Exited
                && HasButton(PaneRoot("停后同步"), StartPageSurface.RestartPane) && !HasButton(PaneRoot("停后同步"), "中断"));
            ErrorText.Text = "";

            ResetWorkbenchForChecks();
            var original = FakePlan(1, "原格");
            EnterWorkbench([original]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var originalPane = workbenchPanes.Single(item => item.Id == original.Id);
            var originalRoot = originalPane.Root;
            var replacement = FakePlan(2, "新格");
            var oneRestartThrew = false;
            try
            {
                OpenEmbeddedForSubmit(replacement, originalPane, connect: false);
                PresentSubmittedPanes([replacement], originalPane);
                RelayoutWorkbench();
            }
            catch (ArgumentOutOfRangeException) { oneRestartThrew = true; }
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("restarting a pane replaces the same tile",
                !oneRestartThrew
                && windowMode == MainWindowMode.Workbench
                && VisibleHostTiles() == 1
                && workbenchPanes.Count == 1
                && workbenchPanes.Count(item => item.Id == replacement.Id) == 1
                && ReferenceEquals(workbenchPanes[0].Root, originalRoot)
                && workbenchPanes[0].Id == replacement.Id
                && workbenchPanes[0].Plan.Name == "新格");

            ResetWorkbenchForChecks();
            var fullPlans = Enumerable.Range(1, WorkbenchLayout.MaxPanes).Select(index => FakePlan(index, "重开满" + index)).ToArray();
            EnterWorkbench(fullPlans);
            SetWorkbenchPaneStatusForChecks(fullPlans[0].Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var fullTarget = workbenchPanes.Single(item => item.Id == fullPlans[0].Id);
            var fullRoot = fullTarget.Root;
            var fullReplacement = FakePlan(10, "重开满新");
            var fullRestartThrew = false;
            try
            {
                OpenEmbeddedForSubmit(fullReplacement, fullTarget, connect: false);
                PresentSubmittedPanes([fullReplacement], fullTarget);
                RelayoutWorkbench();
            }
            catch (ArgumentOutOfRangeException) { fullRestartThrew = true; }
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("restarting at the pane limit preserves every tile without layout overflow",
                !fullRestartThrew
                && windowMode == MainWindowMode.Workbench
                && workbenchPanes.Count == WorkbenchLayout.MaxPanes
                && VisibleHostTiles() == WorkbenchLayout.MaxPanes
                && workbenchPanes.Count(item => item.Id == fullReplacement.Id) == 1
                && ReferenceEquals(workbenchPanes.Single(item => item.Id == fullReplacement.Id).Root, fullRoot)
                && PaneRoot("重开满2") is { IsVisible: true });

            ResetWorkbenchForChecks();
            var firstAgent = FakePlan(1, "同剂甲") with { SourceSlotId = Guid.NewGuid(), AgentId = "omp", Cwd = System.IO.Path.Combine(Store.Root, "one") };
            var secondAgent = FakePlan(2, "同剂乙") with { SourceSlotId = Guid.NewGuid(), AgentId = "omp", Cwd = System.IO.Path.Combine(Store.Root, "two") };
            EnterWorkbench([firstAgent, secondAgent]);
            SetWorkbenchPaneStatusForChecks(firstAgent.Id, WorkbenchPaneStatus.Exited, "已退出");
            SetWorkbenchPaneStatusForChecks(secondAgent.Id, WorkbenchPaneStatus.Exited, "已退出");
            var secondSlot = new Slot { Id = secondAgent.SourceSlotId!.Value, AgentId = "omp", Directory = secondAgent.Cwd };
            check("add-or-restart prefers SourceSlotId over a shared AgentId",
                FindExitedWorkbenchPane(secondSlot)?.Id == secondAgent.Id);

            var restartConfig = config;
            var restartEntered = 0;
            try
            {
                var directoryA = System.IO.Path.Combine(Store.Root, "restart-project-A");
                var directoryB = System.IO.Path.Combine(Store.Root, "restart-project-B");
                System.IO.Directory.CreateDirectory(directoryA); System.IO.Directory.CreateDirectory(directoryB);
                var program = System.IO.Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe");
                var source = new Slot { Enabled = true, AgentId = "codex", Directory = directoryA, Profiles = new() { ["codex"] = new() { Executable = program } } };
                config = new() { EmbeddedTerminal = true, Draft = new() { Project = directoryA, DirectoryMode = "shared", Slots = [source] } };
                chipStatus[source.Id] = (true, "isolated fixture");
                var queuedPlan = FakePlan(1, "任务项目乙") with { SourceSlotId = Guid.NewGuid(), AgentId = "codex", Cwd = directoryB, Workspace = PhysicalDirectory.Workspace(directoryB), Command = Commands.Resolve("codex", source.Current) };
                ResetWorkbenchForChecks(); EnterWorkbench([queuedPlan]); SetWorkbenchPaneStatusForChecks(queuedPlan.Id, WorkbenchPaneStatus.Exited, "已退出");
                workbenchLaunchPreparationForChecks = _ => { restartEntered++; throw new System.IO.IOException("restart must not reach launch preparation"); };
                await RestartWorkbenchPaneAsync(workbenchPanes.Single());
                check("CR02 queue task restart never falls back to same Agent in project A", restartEntered == 0 && ErrorText.Text.Contains("任务") && workbenchPanes.Single().Id == queuedPlan.Id);
                var changedPlan = queuedPlan with { SourceSlotId = source.Id };
                ResetWorkbenchForChecks(); EnterWorkbench([changedPlan]); SetWorkbenchPaneStatusForChecks(changedPlan.Id, WorkbenchPaneStatus.Exited, "已退出");
                await RestartWorkbenchPaneAsync(workbenchPanes.Single());
                check("CR02 changed source directory cannot replace the original pane", restartEntered == 0 && workbenchPanes.Single().Id == changedPlan.Id);
                source.Directory = directoryB; source.Current.Arguments = ["changed-profile"];
                await RestartWorkbenchPaneAsync(workbenchPanes.Single());
                check("CR02 changed source profile cannot silently lose the original prompt", restartEntered == 0 && workbenchPanes.Single().Id == changedPlan.Id);
                source.Current.Arguments = [];
                await RestartWorkbenchPaneAsync(workbenchPanes.Single());
                check("CR02 exact unchanged source reaches guarded preparation", restartEntered == 1 && workbenchPanes.Single().Id == changedPlan.Id);
                chipStatus.Remove(source.Id);
            }
            finally { config = restartConfig; workbenchLaunchPreparationForChecks = null; ResetWorkbenchForChecks(); }

            ResetWorkbenchForChecks();
            var baseDirectory = System.IO.Path.Combine(Store.Root, "mapped-root");
            var remapped = FakePlan(1, "映射甲") with { SourceSlotId = Guid.NewGuid(), AgentId = "pi", Cwd = System.IO.Path.Combine(baseDirectory, "worktree") };
            var otherMapped = FakePlan(2, "映射乙") with { SourceSlotId = Guid.NewGuid(), AgentId = "pi", Cwd = System.IO.Path.Combine(Store.Root, "elsewhere") };
            EnterWorkbench([remapped, otherMapped]);
            SetWorkbenchPaneStatusForChecks(remapped.Id, WorkbenchPaneStatus.Exited, "已退出");
            SetWorkbenchPaneStatusForChecks(otherMapped.Id, WorkbenchPaneStatus.Exited, "已退出");
            var mappedSlot = new Slot { Id = Guid.NewGuid(), AgentId = "pi", Directory = baseDirectory };
            check("add-or-restart rejects a remapped source even under the same directory",
                FindExitedWorkbenchPane(mappedSlot) is null);

            workbenchLaunchFailureForChecks = "内存不足";
            await LaunchSlotsOnWorkbenchAsync([config.Draft.Slots[0]]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("an add-pane admission failure stays on the workbench",
                windowMode == MainWindowMode.Workbench
                && WorkbenchPanel.Visibility == Visibility.Visible
                && StartPagePanel.Visibility == Visibility.Collapsed
                && ErrorText.Text.Contains("内存不足"));

            foreach (var count in new[] { 1, 2, 4, WorkbenchLayout.MaxPanes })
            {
                ResetWorkbenchForChecks();
                var sized = Enumerable.Range(1, count).Select(index => FakePlan(index, "规格" + count + "-" + index)).ToArray();
                EnterWorkbench(sized);
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                check("workbench shows " + count + " real panes instead of a preview",
                    windowMode == MainWindowMode.Workbench
                    && VisibleHostTiles() == count
                    && ReviewFind<TerminalCard>(WorkbenchHost).Count() == count
                    && PreviewCard.Visibility != Visibility.Visible
                    && !StartPagePanel.IsVisible);
            }

            ResetWorkbenchForChecks();
            var longDir = System.IO.Path.Combine(Store.Root, "AgentLauncher-tests-ui-" + new string('a', 48));
            System.IO.Directory.CreateDirectory(longDir);
            var longPlan = new LaunchItem(
                Guid.NewGuid(), Guid.NewGuid(), 1, "可读Agent", longDir,
                new WorkspaceIdentity(longDir, "workbench-long"), false,
                new CommandSpec("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget);
            EnterWorkbench([longPlan]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var longPane = workbenchPanes.Single(pane => pane.Id == longPlan.Id);
            var longTitleGrid = longPane.TitleProjectText.Parent as Grid;
            check("workbench pane title leads with the agent name when the project folder is long",
                longPane.TitleText.Text == "可读Agent"
                && longPane.TitleProjectText.Text == ProjectName(longDir)
                && longPane.TitleText.TextWrapping == TextWrapping.NoWrap
                && longPane.TitleProjectText.TextWrapping == TextWrapping.NoWrap
                && longPane.TitleProjectText.TextTrimming == TextTrimming.CharacterEllipsis
                && longTitleGrid is not null
                && longTitleGrid.ColumnDefinitions.Count == 3
                && longTitleGrid.ColumnDefinitions[0].Width.IsAuto
                && longTitleGrid.ColumnDefinitions[1].Width.IsAuto
                && longTitleGrid.ColumnDefinitions[2].Width.IsStar
                && Grid.GetColumn(longPane.TitleProjectText) == 2);

            ResetWorkbenchForChecks();
            var toolPlan = FakePlan(1, "工具条甲");
            EnterWorkbench([toolPlan]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var toolRoot = workbenchPanes.Single(pane => pane.Id == toolPlan.Id).Root;
            var toolButtons = ReviewFind<Button>(toolRoot)
                .Where(button => button.Content is string label
                    && (label == "复制" || label == "粘贴" || label == "搜索" || label == "回到最新" || label == "重新连接"))
                .ToArray();
            check("workbench terminal tools use ToolbarButton for readable enabled contrast",
                toolButtons.Length == 5
                && toolButtons.All(button => Equals(button.Style, FindResource("ToolbarButton"))));
            var titleActions = ReviewFind<Button>(toolRoot)
                .Where(button => AutomationProperties.GetName(button) is var name && (name == toolPlan.Name + " 中断" || name == toolPlan.Name + " 菜单"))
                .ToArray();
            check("ACC-U16 pane title actions share the toolbar style instead of muted text on the header",
                titleActions.Length == 2 && titleActions.All(button => Equals(button.Style, FindResource("ToolbarButton"))));

            ResetWorkbenchForChecks();
            var finishedPlan = FakePlan(1, "已结束连接");
            OpenEmbedded(finishedPlan, connect: false);
            var finishedView = embeddedViews[finishedPlan.Id];
            finishedView.Finished = true;
            EnterWorkbench([finishedPlan]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("entering workbench with connect false does not reconnect a finished embedded view",
                finishedView.ConnectingHint.Visibility != Visibility.Visible);

            ResetWorkbenchForChecks();
            var failedConnectPlan = FakePlan(1, "连接失败");
            OpenEmbedded(failedConnectPlan, connect: false);
            var failedConnectView = embeddedViews[failedConnectPlan.Id];
            failedConnectView.Stop.Cancel();
            await ConnectEmbeddedAsync(failedConnectPlan, failedConnectView);
            check("a real embedded connection failure hides the connecting hint",
                failedConnectView.ConnectingHint.Visibility == Visibility.Collapsed
                && failedConnectView.Finished
                && failedConnectView.Status.Text.StartsWith("终端连接已结束或无法建立。", StringComparison.Ordinal));

            ResetWorkbenchForChecks();
            var connectPlan = FakePlan(1, "连接甲");
            EnterWorkbench([connectPlan]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var connectView = embeddedViews[connectPlan.Id];
            var connectPane = workbenchPanes.Single(pane => pane.Id == connectPlan.Id);
            check("workbench does not show connecting hint when embedded host is not connecting",
                connectView.ConnectingHint.Visibility != Visibility.Visible);
            connectView.Status.Text = "正在连接…";
            ShowConnectingHintForChecks(connectView, true);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("workbench shows centered connecting hint while status is connecting",
                connectView.ConnectingHint.Visibility == Visibility.Visible
                && ReviewFind<TextBlock>(connectView.ConnectingHint).Any(text => text.Text == "正在连接…"));
            SetWorkbenchPaneStatusForChecks(connectPlan.Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("exited overlay hides the connecting hint",
                connectPane.ExitOverlay.Visibility == Visibility.Visible
                && connectView.ConnectingHint.Visibility != Visibility.Visible);

            ResetWorkbenchForChecks();
            var focusA = FakePlan(1, "焦点甲");
            var focusB = FakePlan(2, "焦点乙");
            EnterWorkbench([focusA, focusB]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("entering the workbench clears LaunchButton.IsDefault", !LaunchButton.IsDefault);
            var first = workbenchPanes[0];
            var second = workbenchPanes[1];
            FocusWorkbenchPane(first);
            await FocusElementForChecksAsync(first.Card);
            check("Ctrl+Tab is raised with a TerminalCard focused", Keyboard.FocusedElement is TerminalCard);
            var tab = RaiseWindowPreviewKeyDownForChecks(Key.Tab, ModifierKeys.Control);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("window PreviewKeyDown Ctrl+Tab moves focus from the first pane to the second",
                tab.Handled
                && focusedPaneId == second.Id
                && ReferenceEquals(Keyboard.FocusedElement, second.Card)
                && second.Root.BorderThickness == new Thickness(2)
                && first.Root.BorderThickness == new Thickness(1));
            var shiftTab = RaiseWindowPreviewKeyDownForChecks(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("window PreviewKeyDown Ctrl+Shift+Tab moves focus back to the first pane",
                shiftTab.Handled
                && focusedPaneId == first.Id
                && ReferenceEquals(Keyboard.FocusedElement, first.Card)
                && first.Root.BorderThickness == new Thickness(2)
                && second.Root.BorderThickness == new Thickness(1));
            startPageLaunchClicksForChecks = 0;
            var enterWorkbench = RaiseWindowPreviewKeyDownForChecks(Key.Enter, ModifierKeys.None);
            check("Enter on the workbench does not launch and IsDefault stays false",
                !enterWorkbench.Handled
                && windowMode == MainWindowMode.Workbench
                && startPageLaunchClicksForChecks == 0
                && !LaunchButton.IsDefault);
            var focusTitle = ReviewFind<FrameworkElement>(first.Root).FirstOrDefault(item => AutomationProperties.GetName(item) == "焦点甲 标题");
            if (focusTitle is not null) DoubleClick(focusTitle);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("double-click maximize hides the unfocused sibling",
                focusTitle is not null
                && first.Root.Visibility == Visibility.Visible
                && second.Root.Visibility == Visibility.Collapsed);
            await FocusElementForChecksAsync(first.Card);
            var maximizedTab = RaiseWindowPreviewKeyDownForChecks(Key.Tab, ModifierKeys.Control);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("Ctrl+Tab while maximized does not move focus to a collapsed sibling",
                maximizedTab.Handled
                && focusedPaneId == first.Id
                && ReferenceEquals(Keyboard.FocusedElement, first.Card)
                && second.Root.Visibility == Visibility.Collapsed);
            if (focusTitle is not null) DoubleClick(focusTitle);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);

            await RunWorkbenchNavigationUiChecksAsync(check, resize, folder);

            ResetWorkbenchForChecks();
            var narrowPlans = Enumerable.Range(1, 3).Select(index => FakePlan(index, "窄列" + index)).ToArray();
            EnterWorkbench(narrowPlans);
            Width = 700;
            Height = 560;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            var settled = 0;
            while (DateTime.UtcNow < deadline)
            {
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                RelayoutWorkbench();
                var ready = Math.Abs(ActualWidth - Width) < 1 && Math.Abs(ActualHeight - Height) < 1
                    && WorkbenchPanel.IsMeasureValid && WorkbenchScroll.IsMeasureValid;
                settled = ready ? settled + 1 : 0;
                if (settled >= 2) break;
                await Task.Delay(25);
            }
            var viewportWidth = WorkbenchScroll.ViewportWidth > 0 ? WorkbenchScroll.ViewportWidth : WorkbenchHost.ActualWidth;
            var viewportHeight = WorkbenchScroll.ViewportHeight > 0 ? WorkbenchScroll.ViewportHeight : WorkbenchHost.ActualHeight;
            var narrowLayout = WorkbenchLayout.Layout(viewportWidth, viewportHeight, 3);
            var narrowRoot = PaneRoot("窄列1");
            var stopVisible = narrowRoot is not null && ReviewFind<Button>(narrowRoot).Any(button => Equals(button.Content, "中断") && button.IsVisible && button.ActualHeight > 0);
            var titleVisible = narrowRoot is not null && ReviewFind<FrameworkElement>(narrowRoot).Any(item => AutomationProperties.GetName(item) == "窄列1 标题" && item.IsVisible && item.ActualHeight > 0);
            check("a narrow workbench stacks three panes in a scrollable single column",
                WorkbenchLayout.UseSingleColumn(viewportWidth, 3)
                && narrowLayout.SingleColumn
                && VisibleHostTiles() == 3
                && WorkbenchHost.Height > WorkbenchScroll.ViewportHeight
                && WorkbenchScroll.ExtentHeight > WorkbenchScroll.ViewportHeight
                && WorkbenchScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible
                && stopVisible
                && titleVisible);
            check("narrow tiles all sit at X=0 with increasing Y",
                narrowLayout.Tiles.Count >= 3
                && narrowLayout.Tiles.All(tile => tile.X == 0)
                && narrowLayout.Tiles[0].Y < narrowLayout.Tiles[1].Y
                && narrowLayout.Tiles[1].Y < narrowLayout.Tiles[2].Y
                && workbenchPanes.Take(3).All(pane => Canvas.GetLeft(pane.Root) == 0)
                && Canvas.GetTop(workbenchPanes[0].Root) < Canvas.GetTop(workbenchPanes[1].Root)
                && Canvas.GetTop(workbenchPanes[1].Root) < Canvas.GetTop(workbenchPanes[2].Root));
            WorkbenchScroll.ScrollToTop();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            RaiseTerminalWheel(workbenchPanes[0].Card, -120);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("ET08 滚轮从无历史的终端窗格滚动外层工作台", WorkbenchScroll.VerticalOffset > 0);
            WorkbenchScroll.ScrollToTop();
            var originalTitle = WorkbenchProjectTitle.Text;
            WorkbenchProjectTitle.Text = new string('长', 100);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var titleParent = (FrameworkElement)WorkbenchProjectTitle.Parent;
            var titleAt = WorkbenchProjectTitle.TranslatePoint(new Point(), titleParent);
            check("ACC-U07 long workbench title is measured inside its available width",
                WorkbenchProjectTitle.ActualWidth > 0 && titleAt.X + WorkbenchProjectTitle.ActualWidth <= titleParent.ActualWidth + 1
                && titleParent.ActualWidth <= ((FrameworkElement)titleParent.Parent).ActualWidth + 1);
            WorkbenchProjectTitle.Text = originalTitle;
            var terminalStatus = embeddedViews[narrowPlans[0].Id].Status;
            var originalStatus = terminalStatus.Text;
            terminalStatus.Text = new string('长', 100) + "：连接失败，请检查终端进程";
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.DataBind);
            check("ACC-U07 truncated terminal status exposes the complete current detail", Equals(terminalStatus.ToolTip, terminalStatus.Text));
            terminalStatus.Text = originalStatus;
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var bitmap = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(this);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = System.IO.File.Create(System.IO.Path.Combine(folder, "native-narrow-workbench.png"));
                encoder.Save(output);
            }
            var terminalSizes = new List<object>();
            foreach (var (width, scale) in new[] { (920d, 100), (650d, 150), (560d, 150) })
            {
                config.TextScalePercent = scale;ApplyTheme();await resize(width, 760);
                WorkbenchProjectTitle.Text = new string('长', 100);
                // Include the extra action shown after every pane exits.
                BackToStartButton.Visibility = Visibility.Visible;
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                bool FitsHeader(FrameworkElement element)
                {
                    var at = element.TranslatePoint(new Point(), WorkbenchTopBar);
                    return element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0
                        && at.X >= -1 && at.Y >= -1 && at.X + element.ActualWidth <= WorkbenchTopBar.ActualWidth + 1
                        && at.Y + element.ActualHeight <= WorkbenchTopBar.ActualHeight + 1;
                }
                var actions = WorkbenchActions.Children.OfType<FrameworkElement>().Where(element => element.IsVisible).ToArray();
                check($"ACC-U07 workbench exposes its existing actions plus session navigation and results at {width}px and {scale}%",
                    actions.Length == 7 && actions.Contains(WorkbenchNavigationToggle) && actions.Contains(WorkbenchResultsToggle));
                check($"ACC-U07 workbench actions and long summary fit {width}px at {scale}%",
                    actions.All(FitsHeader) && FitsHeader(WorkbenchProjectTitle)
                    && FitsHeader(WorkbenchResource) && WorkbenchScroll.ViewportHeight > 100);
                var summaryBottom = WorkbenchSummary.TranslatePoint(new Point(0, WorkbenchSummary.ActualHeight),WorkbenchTopBar).Y;
                check($"ACC-U07 workbench actions do not overlap summary at {width}px and {scale}%",
                    width / (scale / 100d) >= 900 || actions.All(element => element.TranslatePoint(new Point(),WorkbenchTopBar).Y >= summaryBottom));
                var firstPane = workbenchPanes[0];
                var measuredPane = workbenchPanes[1];
                FocusWorkbenchPane(measuredPane);
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                (int Columns, int Rows) TerminalSize() => (
                    (int)(measuredPane.Card.ActualWidth / measuredPane.Card.CurrentCellWidth),
                    (int)(measuredPane.Card.ActualHeight / measuredPane.Card.CurrentCellHeight));
                var splitSize = TerminalSize();
                check($"ET08 分屏标题栏按钮完整显示，输出保留8 DIP顶部留白 ({width} DIP, {scale}%)",
                    workbenchPanes.All(pane =>
                    {
                        var button = pane.MaximizeButton;
                        var at = button.TranslatePoint(new Point(), pane.Root);
                        var cardTop = pane.Card.TranslatePoint(new Point(), pane.Root).Y;
                        return button.IsVisible && button.ActualWidth >= 28 && at.X >= 0
                            && at.X + button.ActualWidth <= pane.Root.ActualWidth && at.Y + button.ActualHeight <= cardTop
                            && Math.Abs(cardTop - pane.TitleBar.ActualHeight - pane.Root.BorderThickness.Top - 8) < 1
                            && embeddedViews[pane.Id].Status.IsVisible && !embeddedViews[pane.Id].Toolbar.IsVisible;
                    }));
                var zoom = measuredPane.Card.ZoomPercent;
                measuredPane.MaximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                var expandedSize = TerminalSize();
                terminalSizes.Add(new
                {
                    Width = width, Height = 760, Scale = scale,
                    splitSize.Columns, splitSize.Rows, ExpandedColumns = expandedSize.Columns, ExpandedRows = expandedSize.Rows
                });
                if (!string.IsNullOrWhiteSpace(folder))
                    Store.Save(System.IO.Path.Combine(folder, "terminal-split-sizes.json"), terminalSizes);
                check($"ET08 放大窗格填满工作台并保持字号 ({width} DIP, {scale}%)",
                    VisibleHostTiles() == 1 && maximizedPaneId == measuredPane.Id && measuredPane.Card.IsVisible
                    && AutomationProperties.GetName(measuredPane.MaximizeButton) == "恢复分屏"
                    && Math.Abs(measuredPane.Root.ActualHeight - WorkbenchScroll.ViewportHeight) < 1
                    && Math.Abs(measuredPane.Root.ActualWidth - WorkbenchScroll.ViewportWidth) < 1
                    && expandedSize.Columns >= splitSize.Columns && measuredPane.Card.ZoomPercent == zoom);
                if (width == 920)
                    check("ET08 双列布局放大后终端同时增加行数和列数",
                        expandedSize.Rows > splitSize.Rows && expandedSize.Columns > splitSize.Columns);
                measuredPane.MaximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                check($"ET08 恢复原分屏和终端行列 ({width} DIP, {scale}%)",
                    VisibleHostTiles() == 3 && maximizedPaneId is null && TerminalSize() == splitSize
                    && AutomationProperties.GetName(measuredPane.MaximizeButton) == "放大窗格");
                WorkbenchScroll.ScrollToTop();

                if (width == 560)
                {
                    OpenPaneMenu(firstPane, firstPane.MenuButton);
                    var menu = firstPane.MenuButton.ContextMenu!;
                    var commands = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "终端操作"));
                    var items = commands.Items.OfType<MenuItem>().ToArray();
                    menu.IsOpen = false;
                    check("ET08 窄屏菜单可访问收起的终端操作", items.Select(item => item.Header).SequenceEqual(new[]
                    {
                        "复制所选输出", "粘贴", "全选当前屏", "清屏 (Ctrl+L)", "搜索输出", "回到最新", "重新连接"
                    }) && !items[^1].IsEnabled);
                    items.Single(item => Equals(item.Header, "搜索输出")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var searchBox = ReviewFind<TextBox>(firstPane.Root).Single();
                    check("ET08 窄屏菜单打开终端搜索", searchBox.IsVisible);
                    ReviewFind<Button>(firstPane.Root).Single(button => AutomationProperties.GetName(button) == "关闭搜索")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    check("ET08 窄屏搜索关闭后恢复输出区", !searchBox.IsVisible);
                }
                if (width == 920 && scale == 100)
                {
                    var primary = workbenchPanes[0].Root;var upper = workbenchPanes[1].Root;var lower = workbenchPanes[2].Root;
                    check("ACC-L03 wide three-terminal workbench fills both columns without an empty quadrant",
                        Canvas.GetLeft(primary) == 0 && Canvas.GetTop(primary) == 0 && Canvas.GetTop(upper) == 0
                        && Canvas.GetLeft(upper) > primary.ActualWidth && Canvas.GetLeft(lower) == Canvas.GetLeft(upper)
                        && Canvas.GetTop(lower) > upper.ActualHeight
                        && Math.Abs(primary.ActualHeight - Canvas.GetTop(lower) - lower.ActualHeight) < 1
                        && Math.Abs(primary.ActualHeight - WorkbenchHost.ActualHeight) < 1);
                    check("ACC-U07 terminal titles keep agent and project names on one line",
                        workbenchPanes.All(pane =>
                            pane.TitleText.TextWrapping == TextWrapping.NoWrap
                            && pane.TitleProjectText.TextWrapping == TextWrapping.NoWrap));
                }
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    var screenshotError = ErrorText.Text;var screenshotProgress = ProgressText.Text;
                    try
                    {
                        ErrorText.Text = "";ProgressText.Text = "";
                        WorkbenchProjectTitle.Text = "客户管理与数据分析平台 · 前端、接口与自动化检查";
                        WorkbenchScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                        check($"ACC-U07 workbench viewport has no unused top inset at {width}px and {scale}%",
                            WorkbenchHost.TranslatePoint(new Point(), WorkbenchScroll).Y <= 2);
                        check($"ACC-U07 workbench fills the viewport after status messages collapse at {width}px and {scale}%",
                            WorkbenchHost.ActualHeight >= WorkbenchScroll.ViewportHeight - 1);
                        CaptureQuickActions(this, System.IO.Path.Combine(folder,$"workbench-{width}-{scale}.png"));
                    }
                    finally { ErrorText.Text = screenshotError;ProgressText.Text = screenshotProgress; }
                }
            }
            config.TextScalePercent = 100;ApplyTheme();await resize(700, 560);UpdateWorkbenchChrome();
            var narrowTitle = narrowRoot is null ? null : ReviewFind<FrameworkElement>(narrowRoot).FirstOrDefault(item => AutomationProperties.GetName(item) == "窄列1 标题");
            if (narrowTitle is not null)
            {
                narrowTitle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                    Source = narrowTitle
                });
            }
            var narrowStopButton = narrowRoot is null ? null : ReviewFind<Button>(narrowRoot).FirstOrDefault(button => Equals(button.Content, "中断") && button.IsVisible);
            if (narrowStopButton is not null) narrowStopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("narrow column title and interrupt remain clickable without inventing an exit",
                narrowTitle is not null
                && narrowStopButton is not null
                && windowMode == MainWindowMode.Workbench
                && focusedPaneId == workbenchPanes[0].Id
                && !HasButton(PaneRoot("窄列1"), StartPageSurface.RestartPane)
                && HasButton(PaneRoot("窄列1"), "中断"));
            status = new(true, "workbench-ui", [new() { Plan = workbenchPanes[0].Plan, State = "Settled", Detail = "已退出" }], status?.Memory);
            SyncWorkbenchPanesFromStatus();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("a confirmed narrow pane exit exposes its clickable restart action", HasButton(PaneRoot("窄列1"), StartPageSurface.RestartPane)
                && !HasButton(PaneRoot("窄列1"), "中断") && windowMode == MainWindowMode.Workbench);
            ResetWorkbenchForChecks();
            var slashRoot = System.IO.Path.Combine(Store.Root, "slash-root");
            var slashPlan = FakePlan(1, "斜杠甲") with { SourceSlotId = Guid.NewGuid(), AgentId = "slash", Cwd = slashRoot };
            EnterWorkbench([slashPlan]);
            SetWorkbenchPaneStatusForChecks(slashPlan.Id, WorkbenchPaneStatus.Exited, "已退出");
            var slashSlot = new Slot { Id = Guid.NewGuid(), AgentId = "slash", Directory = slashRoot + System.IO.Path.DirectorySeparatorChar };
            check("matching directory with a trailing slash cannot replace a different source",
                FindExitedWorkbenchPane(slashSlot) is null);

            ResetWorkbenchForChecks();
            var adProject = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Store.Root, "ad-ui-proj")).FullName;
            var adSlot = new Slot { Enabled = true, AgentId = "codex", Directory = adProject };
            config = new Configuration { EmbeddedTerminal = true, Draft = new Draft { Project = "", Slots = [adSlot] } };
            var customTpl = CustomAgentTemplate.Create("MyCustomCLI", Environment.ProcessPath!, ["--fast"]);
            config.CustomAgents.Add(customTpl);
            ApplyWindowMode();
            Render();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AD05 start page terminal pill and custom agent button keep TabIndex after Settings and surface custom template in choices",
                TerminalModePill.Visibility == Visibility.Visible
                && CustomAgentTemplatesButton.Visibility == Visibility.Visible
                && KeyboardNavigation.GetTabIndex(TerminalModePill) > KeyboardNavigation.GetTabIndex(StartPageSettingsButton)
                && KeyboardNavigation.GetTabIndex(CustomAgentTemplatesButton) > KeyboardNavigation.GetTabIndex(StartPageSettingsButton)
                && ChoicesForSlot(adSlot).Any(choice => choice.Id == customTpl.Id && choice.Name == "MyCustomCLI"));
            ToggleTerminalModePill();
            check("AD05 clicking terminal mode pill flips EmbeddedTerminal cleanly", !config.EmbeddedTerminal);
            ToggleTerminalModePill();
            check("AD05 clicking terminal mode pill restores EmbeddedTerminal", config.EmbeddedTerminal);

            var addedSibling = AddProjectSiblingAgentCore(adSlot.Id, "kimi", "shared");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AD06 adding sibling agent on same project sets DirectoryModeOverride and renders calm mode tag",
                addedSibling
                && config.Draft.Slots.Count == 2
                && config.Draft.Slots.All(s => s.DirectoryModeOverride == "shared")
                && ReviewFind<TextBlock>(AgentChipPanel).Any(t => t.Text.Contains("共用文件夹", StringComparison.Ordinal)));
            ToggleProjectDirectoryMode(adSlot.Id);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AD06 toggling project directory mode updates all siblings to isolated worktree",
                config.Draft.Slots.All(s => s.DirectoryModeOverride == "isolated")
                && ReviewFind<TextBlock>(AgentChipPanel).Any(t => t.Text.Contains("独立 worktree", StringComparison.Ordinal)));

            ResetWorkbenchForChecks();
            var wtFocusDir = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Store.Root, "ad-wt-pane")).FullName;
            var attnPlanA = FakePlan(1, "主窗格甲") with { Cwd = adProject };
            var attnPlanB = FakePlan(2, "待批窗格乙") with { Cwd = wtFocusDir };
            EnterWorkbench([attnPlanA, attnPlanB]);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var paneA = workbenchPanes.Single(p => p.Id == attnPlanA.Id);
            var paneB = workbenchPanes.Single(p => p.Id == attnPlanB.Id);
            FocusWorkbenchPane(paneB);
            var (shellCmd, shellCwd) = ResolveCompanionShellSpec();
            OpenPaneMenu(paneB, paneB.MenuButton);
            var paneMenuHeaders = paneB.MenuButton.ContextMenu?.Items.OfType<MenuItem>().Select(m => m.Header as string).ToArray() ?? [];
            if (paneB.MenuButton.ContextMenu is { } openCtx) openCtx.IsOpen = false;
            check("AD07 companion shell resolves focused pane worktree directory and pane menu exposes shell action",
                paneMenuHeaders.Contains("在此目录打开命令行")
                && System.IO.File.Exists(shellCmd.Executable)
                && string.Equals(shellCwd, wtFocusDir, StringComparison.OrdinalIgnoreCase));

            FocusWorkbenchPane(paneA);
            var screenB = new TerminalScreen(40, 4);
            paneB.Card.Show(screenB.Snapshot());
            check("AD08 attention jump pill stays hidden when no pane needs attention",
                !paneB.NeedsAttention && AttentionJumpButton.Visibility == Visibility.Collapsed);
            screenB.Feed("\x1b]9;Waiting for approval\x07");
            paneB.Card.Show(screenB.Snapshot());
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AD08 unfocused pane receiving OSC 9 lights up NeedsAttention badge and top jump pill",
                paneB.NeedsAttention
                && paneB.AttentionBadge.Visibility == Visibility.Visible
                && AttentionJumpButton.Visibility == Visibility.Visible);
            JumpToAttentionPaneClick(AttentionJumpButton, new RoutedEventArgs());
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("AD08 jumping to waiting pane focuses it and immediately clears NeedsAttention and hides top pill",
                focusedPaneId == paneB.Id
                && !paneB.NeedsAttention
                && paneB.AttentionBadge.Visibility == Visibility.Collapsed
                && AttentionJumpButton.Visibility == Visibility.Collapsed);
        }
        finally
        {
            ResetWorkbenchForChecks();
            Width = previousWidth;
            Height = previousHeight;
            ErrorText.Text = previousError;
            capDeniedSticky = false;
            config = previous;
            showingManagement = previousManagement;
            status = previousStatus;
            readOnly = previousReadOnly;
            if (previousTimer) timer.Start();
            ApplyWindowMode();
            ApplyTheme();
            Render();
        }
    }

    private async Task CheckPaneGitAsync(Action<string, bool> check, LaunchItem first, LaunchItem second)
    {
        var repo = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Store.Root, "PW02 worktree " + first.Id.ToString("N")[..8])).FullName;
        var git = Commands.FindExe("git.exe") ?? throw new System.IO.IOException("读取工作台 Git 标题需要 Git。");
        var initialized = await AgentProbe.RunAsync(new(git, ["init", "-q", "-b", "pw02"], "exe"), repo, TimeSpan.FromSeconds(10), 4096);
        if (initialized.ExitCode != 0 || initialized.TimedOut) throw new System.IO.IOException("无法初始化窗格 Git 测试仓库。");
        check("PW02 Git polling stops outside the workbench", !paneGitTimer.IsEnabled);
        EnterWorkbench([first with { Cwd = repo }, second with { Cwd = repo }]);
        var pane = workbenchPanes.Single(p => p.Id == first.Id);
        var sibling = workbenchPanes.Single(p => p.Id == second.Id);
        var project = ProjectName(repo);
        var clean = project + " · pw02";
        var dirty = clean + " · 1 项改动";
        try
        {
            WorkbenchScroll.ScrollToTop();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("PW02 workspace titles start with the project and use an eight-second timer",
                pane.TitleProjectText.Text == project && paneGitTimer.IsEnabled && paneGitTimer.Interval == TimeSpan.FromSeconds(8));
            await RefreshPaneGitSummariesAsync();
            check("PW02 visible panes sharing a clean worktree show its short branch",
                pane.TitleProjectText.Text == clean && sibling.TitleProjectText.Text == clean);
            ToggleMaximizeWorkbenchPane(pane);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(repo, "edited.txt"), "PW02\n");
            await RefreshPaneGitSummariesAsync();
            UpdateWorkbenchChrome();
            check("PW02 a dirty worktree updates the visible badge and leaves the hidden pane alone",
                pane.TitleProjectText.Text == dirty && sibling.TitleProjectText.Text == clean);
            RestoreWorkbenchGrid();
            SetWorkbenchPaneStatusForChecks(second.Id, WorkbenchPaneStatus.Exited, "已退出");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            await RefreshPaneGitSummariesAsync();
            check("PW02 exited panes keep only the project name", sibling.TitleProjectText.Text == project);

            OpenPaneMenu(pane, pane.MenuButton);
            var menu = pane.MenuButton.ContextMenu!;
            var items = menu.Items.OfType<MenuItem>().ToArray();
            menu.IsOpen = false;
            var showChanges = items.Single(item => Equals(item.Header, "查看代码改动…"));
            check("PW02 worktree actions stay in the pane menu while the toolbar adds only session navigation",
                showChanges.IsEnabled && items.Any(item => Equals(item.Header, "在编辑器中打开") && item.IsEnabled)
                && WorkbenchActions.Children.Count == 7 && WorkbenchActions.Children.Contains(WorkbenchNavigationToggle)
                && WorkbenchActions.Children.Contains(WorkbenchResultsToggle)
                && !ReviewFind<Button>(WorkbenchActions).Any(button => button.Content is string label
                    && (label.Contains("代码改动", StringComparison.Ordinal) || label.Contains("编辑器", StringComparison.Ordinal))));
            var inspected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inspect = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            inspect.Tick += (_, _) =>
            {
                var dialog = OwnedWindows.OfType<Window>().FirstOrDefault(window => window.Title == "查看改动 · " + first.Name);
                if (dialog is null) return;
                inspect.Stop();
                try
                {
                    var list = ReviewFind<ListBox>(dialog).FirstOrDefault(box => AutomationProperties.GetName(box) == "改动文件列表");
                    var diff = ReviewFind<TextBox>(dialog).FirstOrDefault(box => AutomationProperties.GetName(box) == "文件 diff");
                    inspected.TrySetResult(diff?.IsReadOnly == true && list?.Items.OfType<ListBoxItem>().Any(item => Equals(item.Tag, "edited.txt")) == true);
                }
                finally { dialog.Close(); }
            };
            inspect.Start();
            try
            {
                showChanges.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                check("PW02 pane menu opens the shared read-only diff for its worktree", await inspected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally { inspect.Stop(); }
        }
        finally { ResetWorkbenchForChecks(); }
    }
}
#endif
