using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private bool showingManagement;
    private string runningProjectsSignature = "";
    private string runningSlotSignature = "";

    private ControlEntry? ActiveProjectEntry(Guid id) => status?.Entries?.FirstOrDefault(entry =>
        entry.Plan.Kind == "agent" && !Store.IsTerminal(entry) && (entry.Plan.SourceSlotId == id
            || taskBook?.Attempts.Any(run => run.SourceSlotId == id && AttemptIdentity.Matches(run, entry)) == true));

    // A queue run is saved only after reservation. Missing/failed/partial status cannot release
    // that ownership; a matching terminal outcome in a complete snapshot can, even while the queue is paused.
    private bool SlotIsRunning(Guid id) => ActiveProjectEntry(id) is not null
        || taskBook?.Attempts.Any(run => run.SourceSlotId == id && QueueRunHoldsProject(run)) == true;

    private bool QueueRunHoldsProject(TaskRun run) => !run.Terminal
        && !(status is { Ok: true, More: false, Entries: { } entries }
            && entries.Any(entry => AttemptIdentity.Matches(run,entry) && Store.IsTerminal(entry)));

    private bool RunningProjectIdentityChanged(Draft before, Draft next) => before.Slots.Where(slot => SlotIsRunning(slot.Id)).Any(slot =>
        next.Slots.FirstOrDefault(candidate => candidate.Id == slot.Id) is not { } updated
        || !string.Equals(ProjectDirectory(before, slot), ProjectDirectory(next, updated), StringComparison.OrdinalIgnoreCase)
        || slot.AgentId != updated.AgentId || slot.RemoteHostId != updated.RemoteHostId || slot.RemoteDirectory != updated.RemoteDirectory
        || System.Text.Json.JsonSerializer.Serialize(slot.Profiles, Store.Json) != System.Text.Json.JsonSerializer.Serialize(updated.Profiles, Store.Json));

    private Draft SelectedLaunchDraft()
    {
        var draft = config.Draft.Copy();
        foreach (var slot in draft.Slots)
            if (SlotIsRunning(slot.Id)) slot.Enabled = false;
        return draft;
    }

    private void PresentExternalPlans(IReadOnlyList<LaunchItem> plans)
    {
        if (plans.Count == 0) return;
        windowMode = MainWindowMode.StartPage;
        showingManagement = false;
        ApplyWindowMode();
        RunningProjectsExpander.IsExpanded = true;
        RenderRunningProjects();
        ProgressText.Text = $"已提交 {plans.Count} 个项目到 Windows Terminal；可在下方查看运行状态。";
    }

    private void RenderRunningProjects()
    {
        if (RunningProjectsSection is null) return;
        var entries = (status?.Entries ?? []).Where(entry => entry.Plan.Kind == "agent" && !IsRemotePlan(entry.Plan) && !Store.IsTerminal(entry)).OrderBy(entry => entry.Created).ToArray();
        var unconfirmed = config.Draft.Slots.Where(slot => SlotIsRunning(slot.Id) && ActiveProjectEntry(slot.Id) is null)
            .Select(slot => (Slot: slot, Run: taskBook?.Attempts.LastOrDefault(run => run.SourceSlotId == slot.Id && QueueRunHoldsProject(run))))
            .Where(item => item.Run is not null).ToArray();
        var slots = string.Join("|", config.Draft.Slots.Where(slot => SlotIsRunning(slot.Id)).Select(slot => slot.Id).OrderBy(id => id));
        if (slots != runningSlotSignature) { runningSlotSignature = slots;RenderAgentChips(); }
        RunningProjectsSection.Visibility = entries.Length + unconfirmed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunningProjectsExpander.Header = unconfirmed.Length == 0 ? $"运行中的项目 · {entries.Length} 个"
            : entries.Length == 0 ? $"状态待确认的项目 · {unconfirmed.Length} 个" : $"运行与待确认 · {entries.Length + unconfirmed.Length} 个";
        var hint = unconfirmed.Length > 0 ? "状态待确认的项目保留占用，请先查看原终端或点击「核对状态」。"
            : "已运行的项目不会重复启动。退出 Agent 后才释放资源。";
        RunningProjectsHint.Text = status?.Memory is { } memory&&ResourcePolicy.IsSampleValid(memory) ? $"电脑可用内存 {GiB(memory.Available)} GiB · " + hint : "内存读数暂不可用 · "+hint;
        var signature = string.Join("|", entries.Select(entry => $"{entry.Plan.Id}:{entry.State}:{entry.Detail}:{ToolRecovery.CanOffer(entry)}"))
            + "|unknown:" + string.Join("|",unconfirmed.Select(item => $"{item.Slot.Id}:{item.Run!.AttemptId}:{item.Slot.AgentId}:{ProjectDirectory(config.Draft,item.Slot)}"));
        if (signature == runningProjectsSignature && RunningProjectsList.Children.Count == entries.Length + unconfirmed.Length) return;
        runningProjectsSignature = signature;
        RunningProjectsList.Children.Clear();
        foreach (var entry in entries)
        {
            var card = new Border { Tag = entry.Plan.Id, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8) };
            card.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
            card.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
            var row = new DockPanel();
            var open = new Button { Content = "打开终端", Style = (Style)FindResource("ChipButton"), MinHeight = 30, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(open, "打开终端 " + entry.Plan.Id);
            open.Click += async (_, _) => await GuardAsync(() => FocusTerminalAsync(entry.Plan.BatchId, entry.Plan.Id));
            DockPanel.SetDock(open, Dock.Right);row.Children.Add(open);
            var details = new StackPanel();
            var titleRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var running = entry.State is "Started" or "Running";
            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, running ? "StatusOk" : "StatusWait");
            DockPanel.SetDock(dot, Dock.Left);titleRow.Children.Add(dot);
            var stateLabel = RailSessionState(entry);
            var pill = RunningStatePill(stateLabel, running);
            DockPanel.SetDock(pill, Dock.Right);titleRow.Children.Add(pill);
            var title = ProjectName(entry.Plan.Cwd) + " · " + entry.Plan.Name;
            titleRow.Children.Add(new TextBlock { Text = title, ToolTip = title + " · " + stateLabel, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            details.Children.Add(titleRow);
            var path = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei"), FontSize = 11.5, Margin = new Thickness(15, 3, 0, 0) };
            PathLabel.Bind(path, entry.Plan.Cwd);
            path.SetResourceReference(TextBlock.ForegroundProperty, "Muted");details.Children.Add(path);
            if (ToolRecovery.CanOffer(entry))
            {
                var warning = new TextBlock { Text = "最近的工具内存检查未通过。工具可能仍在等待或已恢复，请先查看原终端，避免重复提交。", Margin = new Thickness(15, 4, 0, 0), FontSize = 12, TextWrapping = TextWrapping.Wrap };
                warning.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");details.Children.Add(warning);
                var copy = new Button { Content = "复制核对提示", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(11, 4, 0, 0), ToolTip = "只复制提示。先查看原终端；仍在等待或执行的步骤不要重新提交。确认工具已被拒绝后再核对未执行步骤。" };
                AutomationProperties.SetName(copy, "复制核对提示 " + entry.Plan.Id);
                copy.Click += (_, _) => CopyRunningProjectContinuePrompt(entry.Plan.Id);
                details.Children.Add(copy);
            }
            row.Children.Add(details);card.Child = row;RunningProjectsList.Children.Add(card);
        }
        foreach (var item in unconfirmed)
        {
            var slot = item.Slot;var run = item.Run!;
            var card = new Border { Tag = slot.Id, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8) };
            card.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
            card.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
            var row = new DockPanel();
            var recovery = new Button { Content = "核对状态", Style = (Style)FindResource("ChipButton"), MinHeight = 30, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(recovery, "核对项目状态 " + slot.Id);
            recovery.Click += async (_, _) => await GuardAsync(() => ShowTaskRecoveryAsync(run.TaskId));
            DockPanel.SetDock(recovery, Dock.Right);row.Children.Add(recovery);
            var directory = ProjectDirectory(config.Draft, slot);
            var details = new StackPanel();
            var titleRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, "StatusWait");
            DockPanel.SetDock(dot, Dock.Left);titleRow.Children.Add(dot);
            var pill = RunningStatePill("状态待确认", false);
            DockPanel.SetDock(pill, Dock.Right);titleRow.Children.Add(pill);
            var title = ProjectName(directory) + " · " + slot.DisplayName;
            titleRow.Children.Add(new TextBlock { Text = title, ToolTip = title + " · 状态待确认", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            details.Children.Add(titleRow);
            var path = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei"), FontSize = 11.5, Margin = new Thickness(15, 3, 0, 0) };
            PathLabel.Bind(path, directory);
            path.SetResourceReference(TextBlock.ForegroundProperty, "Muted");details.Children.Add(path);
            var reason = new TextBlock { Text = "已保留启动记录，暂未取得可核对的运行状态。核对完成前不会重复启动。", FontSize = 11.5, Margin = new Thickness(15, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            reason.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");details.Children.Add(reason);
            row.Children.Add(details);card.Child = row;RunningProjectsList.Children.Add(card);
        }
    }

    // State stays in its own label so a long project or Agent name can only trim the title, never hide the state.
    private static Border RunningStatePill(string text, bool running)
    {
        var label = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, running ? "StatusOkInk" : "StatusWaitInk");
        var pill = new Border { Child = label, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        pill.SetResourceReference(Border.BackgroundProperty, running ? "StatusOkBg" : "StatusWaitBg");
        AutomationProperties.SetName(pill, "状态：" + text);
        return pill;
    }

    private void CopyRunningProjectContinuePrompt(Guid attemptId)
    {
        var entry = status?.Entries?.FirstOrDefault(candidate => candidate.Plan.Id == attemptId);
        if (status?.Ok != true || entry is null || !ToolRecovery.CanOffer(entry))
        {
            ProgressText.Text = "运行状态已变化，请先查看原终端的最新结果。";
            RenderRunningProjects();
            return;
        }
        try
        {
            Clipboard.SetText(ToolRecovery.ContinuePrompt);
            ProgressText.Text = "已复制。点「打开终端」查看当前结果；仍在等待或执行时不要重发。";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ProgressText.Text = "剪贴板正忙，请稍后再点「复制核对提示」。";
        }
    }

    private void RunningProjectsDetailsClick(object sender, RoutedEventArgs e) => JumpTo(SessionExpander);

    private void ReturnToProjectsClick(object sender, RoutedEventArgs e)
    {
        showingManagement = false;ApplyWindowMode();
    }

    private void ReturnToProjectsFromWorkbenchClick(object sender, RoutedEventArgs e)
    {
        windowMode = MainWindowMode.StartPage;showingManagement = false;ApplyWindowMode();
    }

    private void ShowManagementSection(FrameworkElement section)
    {
        showingManagement = true;
        StartPagePanel.Visibility = WorkbenchPanel.Visibility = Visibility.Collapsed;
        LegacyWorkspace.Visibility = Visibility.Visible;
        ReturnToProjectsButton.Visibility = Visibility.Visible;
        section.Visibility = Visibility.Visible;
        if (section is Expander expander) expander.IsExpanded = true;
    }
}
