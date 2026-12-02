#if INTEGRATION_TESTS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunExternalProjectsUiChecksAsync(Action<string, bool> check)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousMode = windowMode;var previousManagement = showingManagement;
        var previousReadOnly = readOnly;var previousError = ErrorText.Text;var previousBusy = busy;
        var previousChipStatus = chipStatus.ToDictionary(pair => pair.Key, pair => pair.Value);
        var previousTimer = timer.IsEnabled;timer.Stop();
        try
        {
            check("ACC-U07 a new configuration defaults to embedded workbench terminal", new Configuration().EmbeddedTerminal);
            config = new() { EmbeddedTerminal = false };readOnly = false;
            var active = config.Draft.Slots.Single(slot => slot.Enabled);active.Directory = Store.Root;
            var available = new Slot { Enabled = true, Directory = Store.Root + "\\another-project" };config.Draft.Slots.Add(available);
            var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "已有项目", Store.Root,
                new(Store.Root, "external-project-fixture"), false, new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget,
                SourceSlotId: active.Id, AgentId: active.AgentId);
            var terminalStates = new[] { "Settled", "Revoked", "FailedBeforeStart" };
            var uncertainStates = new[] { "Pending", "Creating", "Started", "Running", "Unknown", "Disconnected", "Exited", "Reattaching", "Pressure" };
            windowMode = MainWindowMode.StartPage;showingManagement = false;
            foreach (var state in uncertainStates)
            {
                status = new(true, "external-ui", [new() { Plan = plan, State = state }], ReviewSample());
                ApplyWindowMode();RenderRunningProjects();
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                var selected = SelectedLaunchDraft();
                check("ACC-U07 external " + state + " attempts remain visible and excluded from repeated launch", RunningProjectsSection.IsVisible
                    && RunningProjectsList.Children.OfType<FrameworkElement>().Single().Tag is Guid id && id == plan.Id
                    && !selected.Slots.Single(slot => slot.Id == active.Id).Enabled && selected.Slots.Single(slot => slot.Id == available.Id).Enabled
                    && config.Draft.Slots.Single(slot => slot.Id == active.Id).Enabled);
            }
            status = new(true, "external-ui", [new() { Plan = plan, State = "Started" }], ReviewSample());
            check("ACC-U07 remaining capacity subtracts live projects from the configured project capacity", RemainingCapacity(1) is { } room && room <= WorkbenchLayout.MaxPanes - 2);
            chipStatus[active.Id] = (true, "ready");chipStatus[available.Id] = (true, "ready");
            FrameworkElement ProjectControl(string name) => FindLogical(AgentChipPanel).OfType<FrameworkElement>()
                .Concat(FindLogical(AgentChipPanel).OfType<Button>().Where(button => button.ContextMenu is not null)
                    .SelectMany(button => button.ContextMenu!.Items.OfType<FrameworkElement>()))
                .Single(control => AutomationProperties.GetName(control) == name);
            SetBusy(true);
            RenderAgentChips();
            check("ACC-U07 project controls stay locked when status refreshes during launch",
                !ProjectControl("项目 Agent " + available.Id).IsEnabled && !ProjectControl("项目设置 " + available.Id).IsEnabled);
            SetBusy(false);
            check("ACC-U07 launch completion restores every idle project action without another status change",
                ProjectControl("选择项目 " + available.Id).IsEnabled && ProjectControl("项目文件夹 " + available.Id).IsEnabled
                && ProjectControl("项目 Agent " + available.Id).IsEnabled && ProjectControl("项目设置 " + available.Id).IsEnabled
                && ProjectControl("项目高级设置 " + available.Id).IsEnabled && ProjectControl("移除项目 " + available.Id).IsEnabled);
            check("ACC-U07 running projects appear once with terminal access and cannot be edited",
                !FindLogical(AgentChipPanel).OfType<FrameworkElement>().Any(control => Equals(control.Tag, active.Id))
                && !CanEditSlot(active.Id) && !RemoveProjectRow(active.Id)
                && FindLogical(RunningProjectsList).OfType<Button>().Any(button => Equals(button.Content,"打开终端") && button.IsEnabled));
            check("ACC-U09 project rows have no competing start buttons",
                !FindLogical(AgentChipPanel).OfType<Button>().Any(button => (button.Content as string)?.Contains("启动") == true));
            async Task RejectRunningChange(string name, Action<Draft> change)
            {
                var before = System.Text.Json.JsonSerializer.Serialize(config, Store.Json);
                var revision = config.Draft.Revision;
                var edited = Edit(change);
                check(name, !edited && config.Draft.Revision == revision
                    && System.Text.Json.JsonSerializer.Serialize(config, Store.Json) == before
                    && ErrorText.Text.Contains("项目正在运行"));
                await commandCheckTask;
            }
            await RejectRunningChange("ACC-U07 central edit rejects changing a running project's Agent atomically",
                draft => draft.Slots.Single(slot => slot.Id == active.Id).AgentId = "claude");
            await RejectRunningChange("ACC-U07 central edit rejects changing a running project's directory atomically",
                draft => draft.Slots.Single(slot => slot.Id == active.Id).Directory = Store.Root + "\\different-project");
            await RejectRunningChange("ACC-U07 central edit rejects changing a running project's profile atomically",
                draft => draft.Slots.Single(slot => slot.Id == active.Id).Profiles[active.AgentId] = new() { Arguments = ["--changed"] });
            active.Directory = "";config.Draft.Project = Store.Root;
            await RejectRunningChange("ACC-U07 changing the global project cannot repoint a running inherited directory",
                draft => draft.Project = Store.Root + "\\different-global-project");
            ErrorText.Text = "";
            foreach (var state in terminalStates)
            {
                status = new(true, "external-ui", [new() { Plan = plan, State = state }], ReviewSample());
                RenderRunningProjects();
                check("ACC-U07 external " + state + " attempts release the running row and allow the next launch", RunningProjectsSection.Visibility == Visibility.Collapsed
                    && RunningProjectsList.Children.Count == 0 && SelectedLaunchDraft().Slots.Single(slot => slot.Id == active.Id).Enabled);
            }
            status = new(false, "monitor unavailable", [new() { Plan = plan, State = "Started" }]);
            RenderRunningProjects();
            check("ACC-U07 an unavailable monitor preserves known running project evidence", RunningProjectsSection.Visibility == Visibility.Visible
                && RunningProjectsList.Children.Count == 1 && SlotIsRunning(active.Id) && !SelectedLaunchDraft().Slots.Single(slot => slot.Id == active.Id).Enabled);
            var known = status;
            var other = plan with { Id = Guid.NewGuid(), SourceSlotId = available.Id };
            var failures = new (string Name, Response Response)[]
            {
                ("error without entries", new(false, "monitor failed")),
                ("error omitting an active attempt", new(false, "record withheld", [new() { Plan = other, State = "Started" }])),
                ("incomplete successful snapshot", new(true, "partial", [], More: true)),
                ("successful snapshot without entries", new(true, "missing entries"))
            };
            foreach (var failure in failures)
            {
                status = PreserveUnconfirmedAttempts(failure.Response, known);RenderRunningProjects();
                check("ACC-U07 " + failure.Name + " retains running identity and blocks a repeated launch",
                    !status.Ok && RunningProjectsSection.Visibility == Visibility.Visible
                    && status.Entries!.Any(entry => entry.Plan.Id == plan.Id && entry.State == "Started")
                    && SlotIsRunning(active.Id) && !CanEditSlot(active.Id)
                    && !SelectedLaunchDraft().Slots.Single(slot => slot.Id == active.Id).Enabled);
            }
            status = PreserveUnconfirmedAttempts(new(false, "another record is blocked", [new() { Plan = plan, State = "Settled" }]), known);
            RenderRunningProjects();
            check("ACC-U07 an explicit terminal receipt releases its project even when another status item is blocked",
                !SlotIsRunning(active.Id) && CanEditSlot(active.Id) && RunningProjectsSection.Visibility == Visibility.Collapsed);
            status = PreserveUnconfirmedAttempts(new(true, "complete", [new() { Plan = plan, State = "Settled" }]), known);
            RenderRunningProjects();
            check("ACC-U07 a complete recovered snapshot releases a confirmed completed project",
                status.Ok && !SlotIsRunning(active.Id) && SelectedLaunchDraft().Slots.Single(slot => slot.Id == active.Id).Enabled);
        }
        finally
        {
            await commandCheckTask;
            config = previous;status = previousStatus;windowMode = previousMode;showingManagement = previousManagement;
            readOnly = previousReadOnly;ErrorText.Text = previousError;
            chipStatus.Clear();foreach (var pair in previousChipStatus) chipStatus.Add(pair.Key, pair.Value);
            SetBusy(previousBusy);
            runningProjectsSignature = "";ApplyWindowMode();RenderRunningProjects();UpdateLaunch();
            if (previousTimer) timer.Start();
        }
    }

    private static async Task<bool> CloseProjectFixtureTerminalsAsync(IReadOnlyList<LaunchItem> plans)
    {
        var titleGroups = plans.GroupBy(plan => plan.BatchId).Select(batch => batch.Select(TerminalAppearance.PaneTitle).ToArray()).ToArray();
        // Exact titles include the random fixture batch identity. Never enumerate or terminate unrelated terminal processes.
        foreach (var titles in titleGroups)
        {
            var handle = TerminalWindowFinder.Find(titles);
            if (handle != IntPtr.Zero && TerminalWindowFinder.Find(titles) == handle)
                _ = CloseProjectFixtureWindow(handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            if (titleGroups.All(titles => TerminalWindowFinder.Find(titles) == IntPtr.Zero)) return true;
            await Task.Delay(50);
        }
        return titleGroups.All(titles => TerminalWindowFinder.Find(titles) == IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseProjectFixtureWindow(IntPtr handle, uint message, IntPtr wordParameter, IntPtr longParameter);
}
#endif
