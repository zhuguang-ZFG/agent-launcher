#if INTEGRATION_TESTS
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunTaskUsabilityChecksAsync(Action<string, bool> check, string? screenshotFolder = null)
    {
        void Capture(Window window, string name)
        {
            if (screenshotFolder is null) return;
            window.UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(window);
            var bitmap = new RenderTargetBitmap((int)(window.ActualWidth * dpi.DpiScaleX), (int)(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(screenshotFolder, name + ".png")); encoder.Save(output);
        }
        var priorBook = taskStore.Load();
        var priorLedger = File.Exists(Store.FilePath("control.json")) ? File.ReadAllBytes(Store.FilePath("control.json")) : null;
        var priorConfirm = TestConfirm;
        ReviewKillMonitor();
        using var sample = new HealthyUiSample();
        var ownedBefore = OwnedWindows.Cast<Window>().ToHashSet();
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe");
            var command = new CommandSpec(fixture, [], "exe");
            var compareGroupId = "a1b2c3d4";
            var compareBook = new TaskBook { MaxRunning = 3 };
            var compareFirst = TaskBookOps.Create(compareBook, "UX18 候选 A", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared", null, 50);
            var compareOrdinary = TaskBookOps.Create(compareBook, "UX18 普通任务", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared", null, 50);
            var compareSecond = TaskBookOps.Create(compareBook, "UX18 候选 B", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared", null, 50);
            compareFirst.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
            compareOrdinary.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            compareSecond.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            compareFirst.Note = $"[对比组 {compareGroupId}] A 原备注";
            compareOrdinary.Note = "[对比组 12345] 普通备注";
            compareSecond.Note = $"[对比组 {compareGroupId}] B 原备注";
            compareBook.Attempts.Add(new TaskRun { TaskId = compareFirst.Id, TaskRevision = compareFirst.Revision, AttemptId = Guid.NewGuid(), BatchId = Guid.NewGuid(), State = "Completed", At = DateTimeOffset.UtcNow.AddMinutes(-2), WorkspaceKey = "ux10-a", ProgramFingerprint = new string('A', 64) });
            compareBook.Attempts.Add(new TaskRun { TaskId = compareSecond.Id, TaskRevision = compareSecond.Revision, AttemptId = Guid.NewGuid(), BatchId = Guid.NewGuid(), State = "Failed", At = DateTimeOffset.UtcNow.AddMinutes(-1), WorkspaceKey = "ux10-b", ProgramFingerprint = new string('B', 64) });
            TaskBookOps.Enqueue(compareBook, compareOrdinary.Id, command, AgentProbe.Fingerprint(command));
            Store.Save(taskStore.FilePath, compareBook);
            taskBook = taskStore.Load();
            queueScopeTaskIds = null;
            TaskSearch.Text = "";
            var compareQueueBefore = taskBook.Queue.Select(entry => entry.Sequence).ToArray();
            RenderTasks();
            var compareCards = TaskList.Children.OfType<Border>().ToArray();
            Border CompareCard(string name) => compareCards.Single(card => AutomationProperties.GetName(card) == "任务卡片 " + name);
            // Compare groups are retired; notes saved by the old feature keep their marker out of the card text.
            check("retired comparison notes hide only the valid marker and malformed prefixes remain ordinary notes", compareCards.Length == 3
                && !TaskList.Children.OfType<TextBlock>().Any(text => AutomationProperties.GetAutomationId(text)?.StartsWith("TaskCompareGroup-", StringComparison.Ordinal) == true)
                && ReviewFind<TextBlock>(CompareCard("UX18 候选 A")).Any(text => text.Text == "备注：A 原备注")
                && ReviewFind<TextBlock>(CompareCard("UX18 候选 B")).Any(text => text.Text == "备注：B 原备注")
                && ReviewFind<TextBlock>(CompareCard("UX18 普通任务")).Any(text => text.Text == "备注：[对比组 12345] 普通备注")
                && taskStore.Load().Tasks.Single(task => task.Id == compareFirst.Id).Note == $"[对比组 {compareGroupId}] A 原备注"
                && taskStore.Load().Tasks.Single(task => task.Id == compareSecond.Id).Note == $"[对比组 {compareGroupId}] B 原备注");
            check("existing task actions and queue sequence stay unchanged", ReviewFind<Button>(CompareCard("UX18 候选 A")).Any(button => AutomationProperties.GetName(button) == "加入队列 UX18 候选 A")
                && taskStore.Load().Queue.Select(entry => entry.Sequence).SequenceEqual(compareQueueBefore));
            var agentColorCases = new (string AgentId, string ResourceKey)[]
            {
                ("chipdeck", "AgentOmp"), ("pi", "AgentPi"), ("kimi", "AgentKimi"), ("qoder", "AgentQoder"), ("codex", "AgentCodex"), ("omp", "AgentOmp"),
                ("qodercli", "AgentQoder"), ("claude", "Muted"), ("user-test-agent", "Muted")
            };
            var agentColorBook = new TaskBook();
            foreach (var (agentId, _) in agentColorCases)
            {
                var colorCard = TaskBookOps.Create(agentColorBook, $"UX19 {agentId}", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared", null, 0);
                // Stored books may still carry retired ids; their cards must stay readable after the single-agent cutover.
                colorCard.AgentId = agentId;
            }
            taskBook = agentColorBook;
            RenderTasks();
            await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.Render);
            var agentColorCards = TaskList.Children.OfType<Border>().ToArray();
            check("UX19 task cards show Agent names and matching color markers", agentColorCards.Length == agentColorCases.Length
                && agentColorCards.Zip(agentColorCases, (card, expected) =>
                {
                    var marker = ReviewFind<Border>(card).SingleOrDefault(element => AutomationProperties.GetAutomationId(element) == "TaskAgentColor");
                    return marker is not null && Equals(marker.Background, FindResource(expected.ResourceKey))
                        && ReviewFind<TextBlock>(card).Any(text => text.Text.Contains(Agents.Get(expected.AgentId).Name, StringComparison.Ordinal));
                }).All(matches => matches));
            taskBook = compareBook;
            RenderTasks();
            TaskSearch.Text = "UX18 候选 A";
            check("one visible task search result renders without a group header", !TaskList.Children.OfType<TextBlock>().Any(text => AutomationProperties.GetAutomationId(text)?.StartsWith("TaskCompareGroup-", StringComparison.Ordinal) == true)
                && TaskList.Children.OfType<Border>().Select(card => AutomationProperties.GetName(card)).SequenceEqual(["任务卡片 UX18 候选 A"]));
            TaskSearch.Text = "";

            var book = new TaskBook { MaxRunning = 3 };
            var first = TaskBookOps.Create(book, "UX 前项", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "修复中文输入", ["验证中文", "保留记录"], "shared", null, 100);
            var second = TaskBookOps.Create(book, "UX 后项", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared",
                new ResourceSettings { Mode = "conservative", JobMemoryLimit = 8 * ResourcePolicy.GiB, PlanningBytes = 8 * ResourcePolicy.GiB, PhysicalFloorOverride = 8 * ResourcePolicy.GiB }, 0);
            var head = TaskBookOps.Enqueue(book, first.Id, command, new string('A', 64));
            var tail = TaskBookOps.Enqueue(book, second.Id, command, AgentProbe.Fingerprint(command));
            // This fixture represents an already frozen legacy queue; fresh enqueue now removes memory limits.
            tail.Resource=second.Resource!.Copy();
            book.LastDispatchTaskIds = [second.Id];
            Store.Save(taskStore.FilePath, book);
            Store.Save(Store.FilePath("control.json"), new Ledger { BootId = Store.BootId() });
            TaskExpander.IsExpanded = false;
            await LoadTasksAsync(); RenderTasks();
            check("UX03 reopen surfaces paused queue with persisted batch scope", !queueEnabled && QueueResumeBanner.Visibility == Visibility.Visible && QueueResumeText.Text.Contains("上次批次") && queueScopeTaskIds?.SetEquals([second.Id]) == true);
            check("UX03 old queue stays collapsed while its resume action remains visible", !TaskExpander.IsExpanded && !Within(QueueResumeBanner, TaskExpander));
            var orderLabels = QueueList.Children.OfType<StackPanel>().Select(row => row.Children.OfType<TextBlock>().First().Text).ToArray();
            check("UX07 queue labels rank only current scope and mark unrelated work outside it", orderLabels[0].Contains("范围外") && orderLabels[1].StartsWith("第 1 项", StringComparison.Ordinal));
            QueueResumeBanner.BringIntoView();
            await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
            Capture(this, "queue");
            QueueList.BringIntoView(new Rect(0, 0, QueueList.ActualWidth, Math.Min(QueueList.ActualHeight, 320)));
            await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
            Capture(this, "queue-order");
            await ContinueQueueAsync();
            check("UX03 explicit continue restores only the saved batch scope", queueEnabled && queueScopeTaskIds?.SetEquals([second.Id]) == true && taskBook?.LastDispatchTaskIds?.SequenceEqual([second.Id]) == true);
            queueEnabled = false; taskTimer.Stop();
            await DispatchNextAsync();
            var scoped = taskStore.Load();
            check("UX05 batch dispatch never touches an older higher priority unrelated entry",
                JsonSerializer.Serialize(scoped.Queue.Single(entry => entry.Id == head.Id), Store.Json) == JsonSerializer.Serialize(head, Store.Json));
            check("UX05 scoped entry records resource denial without creating an attempt or changing concurrency",
                scoped.Queue.Single(entry => entry.Id == tail.Id).Detail.Contains("资源不足", StringComparison.Ordinal) && scoped.Attempts.Count == 0 && scoped.MaxRunning == 3);
            queueScopeTaskIds = null;
            await SetQueueDeferredAsync(head.Id, true);
            await DispatchNextAsync();
            check("UX06 deferred head preserves identity and allows later independent work to be checked", taskStore.Load().Queue.Single(entry => entry.Id == head.Id).Deferred && QueueList.Children.OfType<StackPanel>().Any(row => ReviewFind<TextBlock>(row).Any(text => text.Text.Contains("暂缓") && text.Text.Contains("UX 前项"))));
            var priorTerminalPath = config.TerminalPath;
            var priorEmbedded = config.EmbeddedTerminal;
            try
            {
                config.EmbeddedTerminal = false;
                config.TerminalPath = Path.Combine(Store.Root, "missing-terminal.exe");
                var terminalRejected = false;var queueBeforeTerminalCheck = JsonSerializer.Serialize(taskStore.Load(), Store.Json);
                try { await ResolveLaunchTerminalAsync(); }
                catch (IOException) { terminalRejected = true; }
                check("UX04 a missing external Terminal is rejected and preserves the queue", terminalRejected
                    && JsonSerializer.Serialize(taskStore.Load(), Store.Json) == queueBeforeTerminalCheck
                    && taskStore.Load().Queue.Single(entry => entry.Id == head.Id).Deferred && taskStore.Load().Attempts.Count == 0);
            }
            finally
            {
                config.TerminalPath = priorTerminalPath; config.EmbeddedTerminal = priorEmbedded;
            }
            var closePrompt = "";
            TestConfirm = (text, _, _) => { closePrompt = text; return MessageBoxResult.No; };
            queueEnabled = true;
            await StopAndExitAsync();
            check("UX03 explicit exit of an enabled queue asks and cancel preserves it", closePrompt.Contains("2") && closePrompt.Contains("继续执行") && !closeRequested && queueEnabled);
            queueEnabled = false; taskTimer.Stop();

            var attempt = Guid.NewGuid();
            var plan = new LaunchItem(attempt, Guid.NewGuid(), 1, first.Name, Store.Root, PhysicalDirectory.Workspace(Store.Root), false, command, ResourcePolicy.AgentBudget, SourceSlotId: first.Id, AgentId: first.AgentId);
            var original = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Revoked", Detail = "原尝试已撤销，未启动" };
            var ledger = new Ledger { BootId = Store.BootId(), Entries = [original], TaskClaims = [new(head.Id, attempt)] };
            Store.Save(Store.FilePath("control.json"), ledger);
            var rejected = false;
            try { await SetQueueDeferredAsync(head.Id, false); } catch (IOException) { rejected = true; }
            check("UX06 a durable claim cannot be hidden by deferring or resuming its queue intent", rejected && taskStore.Load().Queue.Single(entry => entry.Id == head.Id).Deferred);
            ledger.Entries.Clear(); Store.Save(Store.FilePath("control.json"), ledger);
            Store.Save(Store.ReceiptPath(attempt), new Receipt("Finished", 0, 0, 0, "unbound receipt", DateTimeOffset.UtcNow));
            check("UX04 unbound Finished receipt does not authorize replay of missing identity", !TaskRecoveryReader.Inspect(first.Id, head.Id).CanReplaceIntent);
            await ShowTaskRecoveryAsync(first.Id);
            var recovery = OwnedWindows.Cast<Window>().Single(window => !ownedBefore.Contains(window) && window.Title == "原因与恢复");
            check("UX04 recovery view explains missing proof and disables requeue", ReviewFind<TextBox>(recovery).Any(box => box.Text.Contains("尚不能证明") && box.Text.Contains(attempt.ToString())) && ReviewFind<Button>(recovery).Single(button => button.Content as string == "核对后重新入队…").IsEnabled == false);
            Capture(recovery, "recovery");
            recovery.Close();
            var outcomePath = Path.Combine(Store.Root, "attempts", attempt.ToString("N"), "outcome.json");
            Store.Save(outcomePath, new ArchivedAttempt(1, attempt, original.Digest, original));
            check("UX04 verified archived terminal identity authorizes an explicit new intent", TaskRecoveryReader.Inspect(first.Id, head.Id).CanReplaceIntent);
            var ledgerBytes = File.ReadAllBytes(Store.FilePath("control.json"));
            var receiptBytes = File.ReadAllBytes(Store.ReceiptPath(attempt));
            try
            {
                File.WriteAllText(Store.FilePath("control.json"), "{");
                File.WriteAllText(Store.ReceiptPath(attempt), "{");
                var diagnostic = TaskHistoryReader.Diagnostic(new(attempt, first.Id, first.Name, "Revoked", null, ""));
                check("UX08 verified archive remains readable when the live ledger and receipt are damaged", diagnostic.Contains("Revoked") && diagnostic.Contains("LedgerNotice") && diagnostic.Contains("ReceiptNotice") && !TaskRecoveryReader.Inspect(first.Id, head.Id).CanReplaceIntent);
            }
            finally { File.WriteAllBytes(Store.FilePath("control.json"), ledgerBytes); File.WriteAllBytes(Store.ReceiptPath(attempt), receiptBytes); }
            var claimedBefore = File.ReadAllBytes(taskStore.FilePath);
            var migrationRejected = false;
            try { await UpgradeQueuedResourceAsync(head.Id); } catch (IOException) { migrationRejected = true; }
            check("UX12 legacy resource upgrade refuses a durable claim even when original attempt is terminal", migrationRejected && claimedBefore.SequenceEqual(File.ReadAllBytes(taskStore.FilePath)));
            var unclaimedBefore = taskStore.Load().Queue.Single(entry => entry.Id == tail.Id).Copy();
            await UpgradeQueuedResourceAsync(tail.Id);
            var renewed = taskStore.Load().Queue.Single(entry => entry.TaskId == second.Id);
            check("UX12 explicit unclaimed upgrade uses current resources fresh identity and preserves other claims", renewed.Id != tail.Id && renewed.Sequence == unclaimedBefore.Sequence
                && renewed.Resource.Mode == ResourcePolicy.UnlimitedMode && renewed.Resource.CpuRate == config.Draft.Resource.CpuRate && renewed.Command.Arguments.SequenceEqual(unclaimedBefore.Command.Arguments)
                && !queueEnabled && taskStore.Load().Attempts.Count == 0 && ledgerBytes.SequenceEqual(File.ReadAllBytes(Store.FilePath("control.json"))));
            await ReplaceQueueIntentAsync(head.Id);
            var recovered = taskStore.Load();
            var replacement = recovered.Queue.Single(entry => entry.TaskId == first.Id);
            check("UX04 guided replacement renews identity keeps FIFO claim history and stays paused", replacement.Id != head.Id && replacement.Sequence == head.Sequence && recovered.Attempts.Count == 0 && !queueEnabled && !taskTimer.IsEnabled && Store.Read<Ledger>(Store.FilePath("control.json"))!.TaskClaims.Single() == new TaskReservationClaim(head.Id, attempt));
            ShowTaskBrief(first);
            var brief = OwnedWindows.Cast<Window>().Single(window => !ownedBefore.Contains(window) && window.Title.StartsWith("复制任务说明 ·", StringComparison.Ordinal));
            check("UX02 actual handoff window warns before copy and includes description and acceptance", ReviewFind<TextBlock>(brief).Any(text => text.Text.Contains("尚未")) && ReviewFind<TextBox>(brief).Single().Text.Contains("修复中文输入") && ReviewFind<TextBox>(brief).Single().Text.Contains("验证中文"));
            Capture(brief, "handoff");
            brief.Close();
            await UpdateTasksAsync(editor =>
            {
                TaskBookOps.Dequeue(editor, first.Id); TaskBookOps.Dequeue(editor, second.Id);
                for (var i = 0; i < 20; i++) editor.Attempts.Add(new TaskRun { TaskId = first.Id, TaskRevision = first.Revision, AttemptId = Guid.NewGuid(), BatchId = Guid.NewGuid(), State = "Completed", At = DateTimeOffset.UtcNow.AddMinutes(-i), WorkspaceKey = "history-fixture", ProgramFingerprint = new string('A', 64) });
            }, "UX fixture history");
            await SetTaskArchivedAsync(first.Id, true);
            check("UX01 archive hides card in active view while all twenty attempts remain", taskStore.Load().Tasks.Single(task => task.Id == first.Id).Archived && taskStore.Load().Attempts.Count == 20 && !ReviewFind<Button>(TaskList).Any(button => AutomationProperties.GetName(button) == "复制任务说明 UX 前项"));
            TaskFilter.SelectedIndex = 1;
            check("UX01 archived view exposes reversible restoration", ReviewFind<Button>(TaskList).Any(button => AutomationProperties.GetName(button) == "恢复归档 UX 前项"));
            var history = await Task.Run(() => TaskHistoryReader.Load(taskStore, first.Id));
            check("UX08 task history returns retained runs and older verified archives for archived tasks", history.Items.Length == 21 && history.Items.All(item => item.TaskId == first.Id) && history.Items.Any(item => item.AttemptId == attempt));
            await ShowTaskHistoryAsync(first.Id);
            var historyWindow = OwnedWindows.OfType<TaskHistoryWindow>().Single();
            Capture(historyWindow, "history");
            var search = ReviewFind<TextBox>(historyWindow).Single(box => AutomationProperties.GetName(box).StartsWith("搜索历史", StringComparison.Ordinal));
            search.Text = history.Items[0].AttemptId.ToString();
            check("UX08 actual history window filters by complete attempt identity", ReviewFind<ListBox>(historyWindow).Single().Items.Count == 1);
            historyWindow.Close();
            await SetTaskArchivedAsync(first.Id, false);
            check("UX01 restored card remains unqueued and keeps history", !taskStore.Load().Tasks.Single(task => task.Id == first.Id).Archived && taskStore.Load().Queue.Count == 0 && taskStore.Load().Attempts.Count == 20);
            check("UX09 per CLI session guidance distinguishes task identity and session identity", TaskUsability.SessionGuide("chipdeck").Contains("任务编号不是会话 ID") && TaskUsability.SessionGuide("codex").Contains("不要填写任务编号"));
        }
        finally
        {
            queueEnabled = false; taskTimer.Stop(); queueScopeTaskIds = null;
            TestConfirm = priorConfirm;
            ReviewKillMonitor();
            foreach (var window in OwnedWindows.Cast<Window>().Where(window => !ownedBefore.Contains(window)).ToArray()) window.Close();
            Store.Save(taskStore.FilePath, priorBook);
            if (priorLedger is null) { File.Delete(Store.FilePath("control.json")); File.Delete(Store.FilePath("control.json.bak")); }
            else File.WriteAllBytes(Store.FilePath("control.json"), priorLedger);
            TaskFilter.SelectedIndex = 0; TaskSearch.Text = "";
            await LoadTasksAsync(); ErrorText.Text = "";
            ResetWorkbenchForChecks();
        }
    }

    private async Task RunTaskUsabilityOnlyAsync(string folder)
    {
        Directory.CreateDirectory(folder); Directory.CreateDirectory(Store.Root);
        var checks = new List<string>();
        void Check(string name, bool value)
        {
            if (!value) { Store.Save(Path.Combine(folder, "usability-checks.json"), new { passed = checks, failed = name }); throw new Exception("UI regression: " + name); }
            checks.Add(name);
        }
        await RunTaskUsabilityChecksAsync(Check, folder);
        Store.Save(Path.Combine(folder, "usability-checks.json"), new { passed = checks, Dpi = VisualTreeHelper.GetDpi(this).PixelsPerInchX });
        closing=true;Close();
    }
}
#endif
