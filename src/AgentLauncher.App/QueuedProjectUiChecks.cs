#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunQueuedProjectIdentityChecksAsync(Action<string,bool> check)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousBook = taskBook;
        var previousMode = windowMode;var previousManagement = showingManagement;
        var previousQueuePumping = queuePumping;var previousQueueEnabled = queueEnabled;var previousTimer = timer.IsEnabled;
        var previousError = ErrorText.Text;timer.Stop();
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Tests.exe");
            var slot = new Slot { Enabled = true, AgentId = "codex", Directory = Store.Root,
                Profiles = new() { ["codex"] = new() { Executable = fixture } } };
            var idle = slot.Copy();idle.Id = Guid.NewGuid();
            config = new() { Draft = new() { Project = "", Slots = [slot,idle] } };
            taskBook = new();
            var command = new CommandSpec(fixture,[],"exe");
            var source = config.Draft.Copy();source.Slots[1].Enabled = false;
            TaskBookOps.EnqueueQuickLaunch(taskBook,source,[new(slot.Id,Store.Root,new(Store.Root,"queue-identity"),command,AgentProbe.Fingerprint(command))],"");
            var queued = taskBook.Queue.Single();
            var plan = new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"排队项目",Store.Root,new(Store.Root,"queue-identity"),false,command,
                ResourcePolicy.AgentBudget,SourceSlotId:queued.TaskId,AgentId:"codex");
            var run = TaskBookOps.StartRun(taskBook,queued,plan.Id,plan.BatchId,plan.Workspace.Key,workspacePath:plan.Cwd);
            var entry = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Started" };
            status = new(true,"queue-identity",[entry],ReviewSample());
            windowMode = MainWindowMode.StartPage;showingManagement = false;Render();await commandCheckTask;
            check("ACC-U09 queued runs retain the original project lock and are excluded from direct launch",
                SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id) && !SelectedLaunchDraft().Slots[0].Enabled
                && SelectedLaunchDraft().Slots[1].Enabled && ActiveProjectEntry(slot.Id)?.Plan.Id == plan.Id);
            check("ACC-U09 a queued project appears once under running projects with no duplicate start row",
                RunningProjectsList.Children.Count == 1 && !FindLogical(AgentChipPanel).OfType<FrameworkElement>().Any(element => Equals(element.Tag,slot.Id)));
            var snapshot = SelectedLaunchDraft();
            var captured = CaptureQuickQueue(snapshot,"");
            var imported = new TaskBook();TaskBookOps.EnqueueQuickLaunch(imported,snapshot,captured.Items,captured.Destination);
            check("ACC-U09 queue import excludes already running projects without changing saved selection",
                imported.Tasks.Count == 1 && imported.Tasks[0].QuickLaunch?.SlotId == idle.Id && config.Draft.Slots.All(item => item.Enabled));
            slot.Current.Executable = Path.Combine(Store.Root,"missing-running-cli-"+Guid.NewGuid().ToString("N")+".exe");
            await CheckCommandsAsync();
            var healthyCapture = CaptureQuickQueue(SelectedLaunchDraft(),"");
            check("ACC-U09 an unavailable running CLI cannot block a healthy waiting project from queueing",
                validationError.Length > 0 && !IsSlotReady(slot) && IsSlotReady(idle) && CanQueueQuickLaunch() && QueueQuickButton.IsEnabled
                && healthyCapture.Items.Count == 1 && healthyCapture.Items[0].SlotId == idle.Id);
            slot.Current.Executable = fixture;await CheckCommandsAsync();
            var task = taskBook.Tasks.Single();task.QuickLaunch = null;
            check("ACC-U09 editing task provenance cannot erase its frozen running project link", SlotIsRunning(slot.Id) && run.SourceSlotId == slot.Id);
            queuePumping = false;status = new(true,"poll predates queue reservation",[],ReviewSample());UpdateLaunch();
            var waitingSnapshot = SelectedLaunchDraft();var waitingCapture = CaptureQuickQueue(waitingSnapshot,"");
            check("ACC-U09 queue completion keeps its frozen project locked before the new monitor entry arrives",
                !queuePumping && ActiveProjectEntry(slot.Id) is null && SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id)
                && !waitingSnapshot.Slots[0].Enabled && waitingCapture.Items.Count == 1 && waitingCapture.Items[0].SlotId == idle.Id);
            status = new(false,"monitor unavailable",[]);UpdateLaunch();
            check("ACC-U09 a failed status refresh cannot release a queued project's durable ownership",
                ActiveProjectEntry(slot.Id) is null && SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id) && !SelectedLaunchDraft().Slots[0].Enabled);
            status = new(true,"queue-identity",[entry],ReviewSample());
            var savedBook = JsonSerializer.Serialize(taskBook,Store.Json);
            queuePumping = true;UpdateLaunch();var launchBefore = launchTask;
            LaunchClick(LaunchButton,new());await LaunchSlotsOnWorkbenchAsync([idle]);
            check("ACC-U09 queue submission excludes competing direct launches", !LaunchButton.IsEnabled && ReferenceEquals(launchBefore,launchTask)
                && launchCancellation is null && JsonSerializer.Serialize(taskBook,Store.Json) == savedBook);
            queuePumping = false;queueEnabled = false;entry.State = "Settled";
            status = new(false,"failed poll with retained terminal entry",[entry],ReviewSample());UpdateLaunch();
            check("ACC-U09 a failed snapshot cannot use a terminal entry to release queued ownership", SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id));
            status = new(true,"partial terminal snapshot",[entry],ReviewSample(),More:true);UpdateLaunch();
            check("ACC-U09 a partial snapshot cannot use a terminal entry to release queued ownership", SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id));
            var unrelated = new ControlEntry { Plan = plan with { BatchId = Guid.NewGuid() }, Digest = entry.Digest, State = "Settled" };
            status = new(true,"different terminal identity",[unrelated],ReviewSample());UpdateLaunch();
            check("ACC-U09 a terminal outcome from another batch cannot release queued ownership", SlotIsRunning(slot.Id) && !CanEditSlot(slot.Id));
            status = new(true,"matching complete terminal outcome",[entry],ReviewSample());UpdateLaunch();
            check("ACC-U09 a confirmed finished queue run returns its project while the queue remains paused",
                !queueEnabled && !run.Terminal && !SlotIsRunning(slot.Id) && CanEditSlot(slot.Id)
                && SelectedLaunchDraft().Slots[0].Enabled && FindLogical(AgentChipPanel).OfType<FrameworkElement>().Any(element => Equals(element.Tag,slot.Id)));
            var menuButton = FindLogical(AgentChipPanel).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "项目设置 " + idle.Id);
            menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check("ACC-U09 secondary folder and configuration actions are in the project menu", menuButton.ContextMenu is {IsOpen:true} menu
                && menu.Items.OfType<MenuItem>().Select(item => item.Header as string).SequenceEqual(["打开文件夹","复制完整路径","在此项目再加一个 Agent…","切换此项目为共用同一文件夹","更换文件夹…","程序与参数…","移除项目"]));
            menuButton.ContextMenu!.IsOpen = false;
        }
        finally
        {
            config = previous;status = previousStatus;taskBook = previousBook;queuePumping = previousQueuePumping;queueEnabled = previousQueueEnabled;
            windowMode = previousMode;showingManagement = previousManagement;ErrorText.Text = previousError;
            Render();await commandCheckTask;if(previousTimer)timer.Start();
        }
    }
}
#endif
