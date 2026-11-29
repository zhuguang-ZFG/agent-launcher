#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunProjectInteractionUiChecksAsync(Action<string,bool> check)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousBook = taskBook;
        var previousMode = windowMode;var previousManagement = showingManagement;var previousSelection = selectedSlotId;
        var previousReadOnly = readOnly;var previousError = ErrorText.Text;var previousProgress = ProgressText.Text;
        var previousBusy = busy;var previousRemovals = undoRemovals.ToArray();
        var previousWidth = Width;var previousHeight = Height;var previousScroll = StartPageScroll.VerticalOffset;
        var previousTimer = timer.IsEnabled;var previousTaskTimer = taskTimer.IsEnabled;
        var previousPause = commandCheckPause;TaskCompletionSource? releaseCheck = null;
        timer.Stop();taskTimer.Stop();
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(Store.Root,"project-keyboard-"+Guid.NewGuid().ToString("N"))).FullName;
            var fixture = Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Tests.exe");
            Slot Project(string name) => new()
            {
                Enabled = true, AgentId = "codex", Directory = Directory.CreateDirectory(Path.Combine(root,name)).FullName,
                Profiles = new() { ["codex"] = new() { Executable = fixture }, ["claude"] = new() { Executable = fixture } }
            };
            var first = Project("前端项目");var second = Project("接口项目");
            config = new() { Draft = new() { Project = "", Slots = [first,second] } };
            status = new(true,"project-keyboard-fixture",[],ReviewSample());taskBook = new();readOnly = false;
            windowMode = MainWindowMode.StartPage;showingManagement = false;Width = 1120;Height = 800;
            Render();QueueSave();await saveTask;await commandCheckTask;
            Activate();StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);

            T ProjectControl<T>(string name) where T:Control => FindLogical(AgentChipPanel).OfType<T>()
                .Single(control => AutomationProperties.GetName(control) == name);
            ToggleButton Select(Guid id) => ProjectControl<ToggleButton>("选择项目 " + id);
            ComboBox Agent(Guid id) => ProjectControl<ComboBox>("项目 Agent " + id);
            Button Menu(Guid id) => ProjectControl<Button>("项目设置 " + id);
            bool Focused(DependencyObject control) => Keyboard.FocusedElement is DependencyObject focused
                && (ReferenceEquals(focused,control) || Within(focused,control));

            var firstSelect = Select(first.Id);firstSelect.Focus();
            var toAgent = firstSelect.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab moves from a selected project to its own Agent selector",toAgent && Focused(Agent(first.Id)));
            var toMenu = Agent(first.Id).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab reaches project settings before leaving the project row",toMenu && Focused(Menu(first.Id)));
            var toNextProject = Menu(first.Id).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab completes one project row before selecting the next project",toNextProject && Focused(Select(second.Id)));

            var secondSelect = Select(second.Id);secondSelect.Focus();
            ((IToggleProvider)new ToggleButtonAutomationPeer(secondSelect)).Toggle();
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 unchecking a project retains its keyboard focus after asynchronous checks",
                !config.Draft.Slots.Single(slot => slot.Id == second.Id).Enabled && Focused(Select(second.Id)));
            secondSelect = Select(second.Id);
            ((IToggleProvider)new ToggleButtonAutomationPeer(secondSelect)).Toggle();
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 rechecking the same project remains possible without refocusing",
                config.Draft.Slots.Single(slot => slot.Id == second.Id).Enabled && Focused(Select(second.Id)));

            var agent = Agent(first.Id);agent.Focus();agent.SelectedValue = "claude";
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 changing Agent retains the same project selector after asynchronous checks",
                config.Draft.Slots.Single(slot => slot.Id == first.Id).AgentId == "claude" && Focused(Agent(first.Id)));

            releaseCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
            commandCheckPause = releaseCheck.Task;
            Agent(first.Id).Focus();var pendingCheck = CheckCommandsAsync();
            // Launch is deliberately disabled during checks; Add Project remains a real reachable external target.
            ChooseProjectButton.Focus();var movedAway = Focused(ChooseProjectButton);
            releaseCheck.TrySetResult();await pendingCheck;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 a completed background check does not steal focus back from Add Project",
                movedAway && Focused(ChooseProjectButton));

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var opened = agent.IsDropDownOpen;
            await CheckCommandsAsync();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var dropdownRetained = opened && ReferenceEquals(agent,Agent(first.Id)) && agent.IsDropDownOpen && agent.IsVisible;
            agent.IsDropDownOpen = false;
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);

            var more = Menu(first.Id);more.Focus();more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var menu = more.ContextMenu!;
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            opened = menu.IsOpen;
            await CheckCommandsAsync();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var menuRetained = opened && ReferenceEquals(more,Menu(first.Id)) && menu.IsOpen && more.IsVisible;
            menu.IsOpen = false;
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 background command checks preserve the open Agent dropdown",dropdownRetained);
            check("ACC-U09 background command checks preserve the open project settings menu",menuRetained);

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;
            await CheckCommandsAsync();
            agent.SelectedValue = "codex";
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 choosing an Agent after a deferred refresh updates and saves the selected project",
                config.Draft.Slots.Single(slot => slot.Id == first.Id).AgentId == "codex" && SaveHealthy
                && !agent.IsDropDownOpen && Equals(Agent(first.Id).SelectedValue,"codex") && Focused(Agent(first.Id)));

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;
            Directory.Delete(first.Directory);
            try
            {
                await CheckCommandsAsync();
                check("ACC-U09 a missing directory blocks launch immediately while its Agent dropdown remains open",
                    agent.IsDropDownOpen && !LaunchButton.IsEnabled && LaunchHint.Text.Contains("目录不可用"));
                agent.IsDropDownOpen = false;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                check("ACC-U09 closing the dropdown applies the deferred directory error without losing focus",
                    FindLogical(AgentChipPanel).OfType<TextBlock>().Any(text => text.Text.Contains("目录不可用")) && Focused(Agent(first.Id)));
            }
            finally { Directory.CreateDirectory(first.Directory);await CheckCommandsAsync(); }

            more = Menu(second.Id);more.Focus();more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));menu = more.ContextMenu!;
            await CheckCommandsAsync();
            var remove = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"移除项目"));
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));menu.IsOpen = false;
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 project menu actions still target the same project after a deferred refresh",
                config.Draft.Slots.All(slot => slot.Id != second.Id) && config.Draft.Slots.Any(slot => slot.Id == first.Id)
                && !AgentChipPanel.Children.OfType<FrameworkElement>().Any(row => Equals(row.Tag,second.Id)));

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;await CheckCommandsAsync();
            SetBusy(true);
            check("ACC-U09 a launch lock closes an open Agent selector immediately",!agent.IsDropDownOpen && !Agent(first.Id).IsEnabled);
            SetBusy(false);
            more = Menu(first.Id);more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));menu = more.ContextMenu!;
            await CheckCommandsAsync();readOnly = true;RenderAgentChips();
            check("ACC-U09 read-only state dismisses project settings and rejects its stale action",!menu.IsOpen && !Menu(first.Id).IsEnabled
                && !RemoveProjectRow(first.Id) && config.Draft.Slots.Any(slot => slot.Id == first.Id));
            readOnly = false;RenderAgentChips();

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;await CheckCommandsAsync();
            var plan = new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"popup-project",first.Directory,new(first.Directory,"popup-project"),false,
                new(fixture,[],"exe"),ResourcePolicy.AgentBudget,SourceSlotId:first.Id,AgentId:"codex");
            status = new(true,"project became active",[new ControlEntry { Plan=plan,Digest=Store.Digest(plan),State="Started" }],ReviewSample());
            UpdateLaunch();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 newly running projects retire an open dropdown and reject stale edits",
                !agent.IsDropDownOpen && !CanEditSlot(first.Id) && !SetProjectAgent(first.Id,"claude")
                && !AgentChipPanel.Children.OfType<FrameworkElement>().Any(row => Equals(row.Tag,first.Id)));
        }
        finally
        {
            busy = previousBusy;undoRemovals.Clear();undoRemovals.AddRange(previousRemovals);
            releaseCheck?.TrySetResult();await commandCheckTask;await saveTask;commandCheckPause = previousPause;
            config = previous;status = previousStatus;taskBook = previousBook;readOnly = previousReadOnly;
            windowMode = previousMode;showingManagement = previousManagement;selectedSlotId = previousSelection;
            Width = previousWidth;Height = previousHeight;Render();RenderSessionsNow();QueueSave();await saveTask;await commandCheckTask;
            ErrorText.Text = previousError;ProgressText.Text = previousProgress;
            StartPageScroll.ScrollToVerticalOffset(previousScroll);
            if(previousTimer)timer.Start();if(previousTaskTimer)taskTimer.Start();
        }
    }
}
#endif
