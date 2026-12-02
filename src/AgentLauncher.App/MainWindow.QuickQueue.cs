using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private bool quickQueueImporting;
    private Task quickQueueTask = Task.CompletedTask;
#if INTEGRATION_TESTS
    private Func<IReadOnlyList<Guid>,Task>? quickQueueImportedForChecks;
#endif

    private bool CanQueueQuickLaunch() => !loading && !closeRequested && !busy && !quickQueueImporting && !queuePumping
        && !launchFinalizing && launchCancellation is null && cancelTask.IsCompleted && !readOnly && !commandsChecking
        && taskBook is not null && SaveHealthy && submittedAttempts.Length == 0 && submittedRevision != config.Draft.Revision
        && config.Draft.Slots.Where(slot => slot.Enabled && !SlotIsRunning(slot.Id)).All(IsSlotReady)
        && string.Equals(ProjectPath.Text.Trim(), config.Draft.Project, StringComparison.Ordinal)
        && config.Draft.Slots.Any(slot => slot.Enabled && !SlotIsRunning(slot.Id))
        && !config.Draft.Slots.Any(slot => slot.Enabled && !SlotIsRunning(slot.Id) && IsRemoteSlot(slot))
        && config.Draft.Slots.Where(slot => slot.Enabled && !SlotIsRunning(slot.Id)).All(slot => (!slot.RequiresDirectory || !string.IsNullOrWhiteSpace(slot.Directory))
            && (!string.IsNullOrWhiteSpace(slot.Directory) || !string.IsNullOrWhiteSpace(config.Draft.Project)));

    private void UpdateQuickQueueButton()
    {
        var canQueue = CanQueueQuickLaunch();
        QueueQuickButton.IsEnabled = canQueue;
        var waitingForResources = canQueue && status?.Ok == true
            && !IsPreviewStale && DecideAdmission(SelectedLaunchDraft(), status.Memory, status.Entries, budgets: status.Budgets).Kind == AdmissionKind.Deny;
        QueueQuickButton.Content = quickQueueImporting ? "正在加入队列…" : waitingForResources ? "检查后加入并执行" : "加入并执行";
        QueueQuickButton.Style = (Style)FindResource(waitingForResources ? "PrimaryButton" : "QuietButton");
        QueueQuickButton.ToolTip = QueueQuickButton.IsEnabled ? $"将勾选项保存为任务；默认只执行本批次，按队列并发 {taskBook?.MaxRunning ?? QueuePolicy.DefaultMaxRunning} 执行。" : taskBook is null ? "任务文件无法读取，请打开「恢复与诊断」。" : LaunchHint.Text;
        if(config.Draft.Slots.Any(slot=>slot.Enabled&&!SlotIsRunning(slot.Id)&&IsRemoteSlot(slot)))
        {
            QueueQuickButton.ToolTip=LocalOnlyMessage;
            ToolTipService.SetShowOnDisabled(QueueQuickButton,true);
        }
    }

    private async void QueueQuickClick(object sender, RoutedEventArgs e)
    {
        if (!CanQueueQuickLaunch()) return;
        quickQueueTask = QueueQuickLaunchAsync();
        await GuardAsync(() => quickQueueTask);
    }

    private async Task QueueQuickLaunchAsync()
    {
        var snapshot = SelectedLaunchDraft();
        foreach(var slot in snapshot.Slots.Where(slot=>slot.Enabled))RequireLocalSlot(slot);
        var worktreeRoot = config.WorktreeDirectory;
        quickQueueImporting = true;
        SetBusy(true);
        ErrorText.Text = "";
        var startQueue = false;
        var includeExisting = false;
        IReadOnlyList<Guid> imported = [];
        try
        {
            await saveTask;
            if (!SaveHealthy || closeRequested) return;
            var customs = config.CustomAgents.ToArray();
            var (items, destination) = await Task.Run(() => CaptureQuickQueue(snapshot, worktreeRoot, customs));
            if (closeRequested) return;
            var pending = taskBook?.Queue.Count ?? 0;
            var names = string.Join(Environment.NewLine, items.Select(item =>
            {
                var slot = snapshot.Slots.Single(candidate => candidate.Id == item.SlotId);
                return $"{snapshot.Slots.IndexOf(slot) + 1:00} · {slot.DisplayName} · {item.Project}";
            }));
            var confirmation = new FormWindow(this, "加入并执行", [("scope", "本次执行范围", "batch", false)],
                $"本次勾选 {items.Count} 项：\n{names}\n\n"
                + $"默认仅执行这 {items.Count} 项，并发沿用队列设置 {taskBook?.MaxRunning ?? QueuePolicy.DefaultMaxRunning}；已有 {pending} 个等待项不会由本窗口派发。\n\n"
                + "选择「整个队列」才会同时执行已有等待项；可在任务队列调整并发。\n"
                + "关闭启动器会停止受管任务并暂停后续派发；如需继续运行，请先选择「后台运行」。\n"
                + "任务说明需复制到对应终端；程序、参数、目录与资源按当前设置保存。同仓库独立目录仍会创建 worktree。",
                choices: new() { ["scope"] = [("batch", $"仅本批次 · {items.Count} 项（推荐）"), ("all", $"整个队列 · 新增 {items.Count} 项 + 已有 {pending} 项")] },
                applyLabel: "确认范围并启动");
            if (confirmation.ShowDialog() != true || closeRequested) return;
            includeExisting = confirmation.Values["scope"] == "all";
            await MaintainTaskCapacityAsync(items.Count);
            if (!await UpdateTasksAsync(book =>
            {
                imported = TaskBookOps.EnqueueQuickLaunch(book, snapshot, items, destination, resetConcurrency: false);
                book.LastDispatchTaskIds = includeExisting ? null : imported.ToList();
            }, "快速启动入队失败")) return;
            TaskExpander.IsExpanded = true;
            startQueue = !closeRequested;
        }
        finally
        {
            quickQueueImporting = false;
            SetBusy(false);
        }
        if (!startQueue) return;
#if INTEGRATION_TESTS
        if(quickQueueImportedForChecks is {} importedCheck)await importedCheck(imported);
#endif
        queueScopeTaskIds = includeExisting ? null : imported.ToHashSet();
        queueEnabled = true;
        taskTimer.Start();
        RenderTasks();
        QueueStatusText.Text = includeExisting ? $"已启动整个队列，并发 {taskBook!.MaxRunning}。" : $"仅执行本批次 {imported.Count} 项，并发 {taskBook!.MaxRunning}；其他等待项保持暂停。";
        await PumpQueueAsync();
    }

    private static (IReadOnlyList<QuickLaunchItem> Items, string Destination) CaptureQuickQueue(Draft snapshot, string worktreeRoot, IReadOnlyList<CustomAgentTemplate>? customAgents = null)
    {
        snapshot.Validate();
        var items = new List<QuickLaunchItem>();
        var fingerprints = new Dictionary<(string Runtime, string Adapter, string Entry), string>();
        foreach (var slot in snapshot.Slots.Where(slot => slot.Enabled))
        {
            if (slot.RequiresDirectory && string.IsNullOrWhiteSpace(slot.Directory))
                throw new IOException("通用组合中有需要单独指定的目录，请先在详情中选择文件夹。");
            var path = string.IsNullOrWhiteSpace(slot.Directory) ? snapshot.Project : slot.Directory;
            if (!Path.IsPathFullyQualified(path)) throw new IOException("队列任务需要存在的本地绝对目录。");
            var project = PhysicalDirectory.Resolve(path).Path;
            var workspace = PhysicalDirectory.Workspace(project);
            var command = Commands.Resolve(slot.AgentId, slot.Current, customAgents);
            var identity = (command.Executable.ToUpperInvariant(), command.Adapter,
                command.Adapter == "node-shim" ? command.Arguments[0].ToUpperInvariant() : "");
            if (!fingerprints.TryGetValue(identity, out var fingerprint))
                fingerprints[identity] = fingerprint = AgentProbe.Fingerprint(command);
            items.Add(new(slot.Id, project, workspace, command, fingerprint));
        }
        var destination = string.IsNullOrWhiteSpace(worktreeRoot) ? "" : PhysicalDirectory.Resolve(worktreeRoot).Path;
        return (items, destination);
    }
}
