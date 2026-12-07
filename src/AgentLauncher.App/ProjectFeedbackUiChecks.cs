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
    private async Task RunProjectFeedbackUiChecksAsync(Action<string,bool> check)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousBook = taskBook;
        var previousMode = windowMode;var previousManagement = showingManagement;var previousReadOnly = readOnly;
        var previousQueueEnabled = queueEnabled;var previousTimer = timer.IsEnabled;var previousTaskTimer = taskTimer.IsEnabled;
        var previousError = ErrorText.Text;var windowsBefore = OwnedWindows.Cast<Window>().ToHashSet();
        timer.Stop();taskTimer.Stop();queueEnabled = false;
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Tests.exe");
            if(!File.Exists(fixture))fixture=Environment.ProcessPath??Path.Combine(AppContext.BaseDirectory,"AgentLauncher.App.exe");
            var missing = Path.Combine(Store.Root,"missing-feedback-"+Guid.NewGuid().ToString("N")+".exe");
            var first = new Slot { Enabled = true, AgentId = "chipdeck", Directory = Store.Root,
                Profiles = new() { ["chipdeck"] = new() { Executable = fixture } } };
            var second = first.Copy();second.Id = Guid.NewGuid();second.Current.Executable = missing;
            config = new() { Draft = new() { Project = "", Slots = [first,second] } };taskBook = new();
            status = new(true,"project-feedback",[],ReviewSample());readOnly = false;ErrorText.Text = "";
            windowMode = MainWindowMode.StartPage;showingManagement = false;Render();await commandCheckTask;UpdateLaunch();
            check("ACC-U10 checked projects remain counted when one CLI needs repair", IsSlotReady(first) && !IsSlotReady(second)
                && Equals(LaunchButton.Content,LocalSurface.LaunchButtonText(2,false)) && LaunchHint.Text.Contains(LocalSurface.SelectionLine(2))
                && LaunchHint.Text.Contains("其中 1 个项目需处理") && LaunchHint.Text.Contains(SlotChipReason(second)) && !LaunchButton.IsEnabled);
            first.Current.Executable = missing;await CheckCommandsAsync();
            check("ACC-U10 unavailable selected CLIs ask for repair rather than another selection", !IsSlotReady(first) && !IsSlotReady(second)
                && Equals(LaunchButton.Content,LocalSurface.LaunchButtonText(2,false)) && LaunchHint.Text.Contains("其中 2 个项目需处理")
                && !LaunchHint.Text.Contains("勾选要运行的项目") && !LaunchButton.IsEnabled);
            first.Current.Executable = fixture;second.Current.Executable = fixture;await CheckCommandsAsync();
            check("ACC-U10 repaired selections retain their count and remove the repair hint", IsSlotReady(first) && IsSlotReady(second)
                && Equals(LaunchButton.Content,LocalSurface.LaunchButtonText(2,false)) && !LaunchHint.Text.Contains("项目需处理"));

            var command = new CommandSpec(fixture,[],"exe");
            var queuedTask = TaskBookOps.Create(taskBook, "待核对项目", Store.Root, "chipdeck", new AgentProfile { Executable = fixture }, "", [], "shared", null, 0);
            // Old books may still carry frozen quick-launch provenance; the retired import path no longer writes it.
            queuedTask.QuickLaunch = new QuickLaunchSource(new string('a', 64), first.Id, 1, PhysicalDirectory.Workspace(Store.Root).Key, Store.Root, false);
            TaskBookOps.Enqueue(taskBook, queuedTask.Id, command, AgentProbe.Fingerprint(command));
            var queued = taskBook.Queue.Single();
            var plan = new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"待核对项目",Store.Root,new(Store.Root,"feedback-identity"),false,command,
                ResourcePolicy.AgentBudget,SourceSlotId:queued.TaskId,AgentId:"chipdeck");
            TaskBookOps.StartRun(taskBook,queued,plan.Id,plan.BatchId,plan.Workspace.Key,workspacePath:plan.Cwd);
            foreach (var response in new[] { new Response(true,"snapshot precedes reservation",[],ReviewSample()), new Response(false,"monitor unavailable",[]) })
            {
                status = response;UpdateLaunch();
                check("ACC-U10 "+response.Message+" keeps the uncertain project visible without a terminal action",
                    SlotIsRunning(first.Id) && !CanEditSlot(first.Id) && RunningProjectsSection.Visibility == Visibility.Visible
                    && RunningProjectsList.Children.Count == 1 && Equals(((FrameworkElement)RunningProjectsList.Children[0]).Tag,first.Id)
                    && FindLogical(RunningProjectsList).OfType<TextBlock>().Any(text => text.Text.Contains("状态待确认"))
                    && FindLogical(RunningProjectsList).OfType<Button>().All(button => !Equals(button.Content,"打开终端"))
                    && Equals(LaunchButton.Content,LocalSurface.LaunchButtonText(1,false)));
            }
            var path = FindLogical(RunningProjectsList).OfType<TextBlock>().Single(text => PathLabelFor(text, Store.Root));
            check("ACC-U10 uncertain project paths keep their full tooltip without expanding row height",
                path.TextWrapping == TextWrapping.NoWrap && path.TextTrimming == TextTrimming.CharacterEllipsis && ShowsPath(path, Store.Root));
            var recovery = FindLogical(RunningProjectsList).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "核对项目状态 " + first.Id);
            var beforeRecovery = JsonSerializer.Serialize(taskBook,Store.Json);
            recovery.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var deadline = DateTime.UtcNow.AddSeconds(3);Window? dialog = null;
            while (DateTime.UtcNow < deadline)
            {
                dialog = OwnedWindows.Cast<Window>().FirstOrDefault(window => !windowsBefore.Contains(window) && window.Title == "原因与恢复");
                if (dialog?.IsVisible == true) break;
                await Task.Delay(25);
            }
            check("ACC-U10 uncertain project recovery opens existing diagnostics without starting the queue", dialog?.IsVisible == true
                && !queueEnabled && JsonSerializer.Serialize(taskBook,Store.Json) == beforeRecovery);
            dialog?.Close();
            var entry = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Started" };
            status = new(true,"matched live evidence",[entry],ReviewSample());UpdateLaunch();
            check("ACC-U10 matching live evidence replaces the unknown placeholder with one terminal row",
                RunningProjectsList.Children.Count == 1 && Equals(((FrameworkElement)RunningProjectsList.Children[0]).Tag,plan.Id)
                && FindLogical(RunningProjectsList).OfType<Button>().Any(button => Equals(button.Content,"打开终端"))
                && !FindLogical(RunningProjectsList).OfType<Button>().Any(button => Equals(button.Content,"核对状态")));
            entry.State = "Settled";UpdateLaunch();
            check("ACC-U10 matching terminal evidence removes the unknown placeholder and restores selection",
                !SlotIsRunning(first.Id) && RunningProjectsList.Children.Count == 0 && RunningProjectsSection.Visibility == Visibility.Collapsed
                && Equals(LaunchButton.Content,LocalSurface.LaunchButtonText(2,false)) && !queueEnabled);
        }
        finally
        {
            foreach (var window in OwnedWindows.Cast<Window>().Where(window => !windowsBefore.Contains(window)).ToArray()) window.Close();
            config = previous;status = previousStatus;taskBook = previousBook;readOnly = previousReadOnly;queueEnabled = previousQueueEnabled;
            windowMode = previousMode;showingManagement = previousManagement;ErrorText.Text = previousError;
            runningProjectsSignature = "";Render();await commandCheckTask;
            if(previousTimer)timer.Start();if(previousTaskTimer)taskTimer.Start();
        }
    }
}
#endif
