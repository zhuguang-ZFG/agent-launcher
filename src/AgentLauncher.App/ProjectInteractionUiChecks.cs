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
        var previousOpen = openProjectDirectoryForChecks;var previousCopy = copyProjectDirectoryForChecks;
        timer.Stop();taskTimer.Stop();
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(Store.Root,"project-keyboard-"+Guid.NewGuid().ToString("N"))).FullName;
            var fixture = Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Tests.exe");
            if(!File.Exists(fixture))fixture=Environment.ProcessPath??Path.Combine(AppContext.BaseDirectory,"AgentLauncher.App.exe");
            Slot Project(string name) => new()
            {
                Enabled = true, AgentId = "chipdeck", Directory = Directory.CreateDirectory(Path.Combine(root,name)).FullName,
                Profiles = new() { ["chipdeck"] = new() { Executable = fixture }, ["claude"] = new() { Executable = fixture } }
            };
            var first = Project("前端项目 & 样例");var second = Project("接口项目");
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

            var firstSelect = Select(first.Id);await FocusElementForChecksAsync(firstSelect);
            var toAgent = firstSelect.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab moves from a selected project to its own Agent selector",toAgent && Focused(Agent(first.Id)));
            var toMenu = Agent(first.Id).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab reaches project settings before leaving the project row",toMenu && Focused(Menu(first.Id)));
            var toNextProject = Menu(first.Id).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab completes one project row before selecting the next project",toNextProject && Focused(Select(second.Id)));
            Menu(second.Id).Focus();
            var toLaunch = Menu(second.Id).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            check("ACC-U09 Tab reaches the fixed launch action after the final project", toLaunch && Focused(LaunchButton));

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

            Edit(draft => { var legacy = draft.Slots.Single(slot => slot.Id == first.Id); legacy.Enabled = false; legacy.AgentId = "codex"; });
            await saveTask;await commandCheckTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var agent = Agent(first.Id);agent.Focus();agent.SelectedValue = "chipdeck";
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 choosing ChipDeck for a retired project retains the same project selector after asynchronous checks",
                config.Draft.Slots.Single(slot => slot.Id == first.Id).AgentId == "chipdeck" && Focused(Agent(first.Id)));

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

            var openedPaths = new List<string>();var copiedPaths = new List<string>();
            openProjectDirectoryForChecks = openedPaths.Add;copyProjectDirectoryForChecks = copiedPaths.Add;
            var unchanged = System.Text.Json.JsonSerializer.Serialize(config, Store.Json);
            more = Menu(first.Id);more.Focus();more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));menu = more.ContextMenu!;
            var openFolder = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"打开文件夹"));
            var copyPath = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"复制完整路径"));
            openFolder.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            copyPath.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));menu.IsOpen = false;
            check("ACC-U09 project directory menu sends the full Unicode path unchanged to shell and clipboard",
                openedPaths.SequenceEqual([first.Directory]) && copiedPaths.SequenceEqual([first.Directory])
                && unchanged == System.Text.Json.JsonSerializer.Serialize(config, Store.Json));
            var current = config.Draft.Slots.Single(slot => slot.Id == first.Id);
            var currentDirectory = current.Directory;
            current.Directory = second.Directory;
            try
            {
                copyPath.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                check("ACC-U09 a stale directory menu resolves the current path by project identity",copiedPaths.Last() == second.Directory);
                current.Directory = "";config.Draft.Project = currentDirectory;
                check("ACC-U09 a project without its own directory copies the current shared project path",UseProjectDirectory(first.Id,true) && copiedPaths.Last() == currentDirectory);
                current.RemoteHostId = Guid.NewGuid();RenderProjectRows();
                var remoteOptions = Menu(first.Id).ContextMenu!.Items.OfType<MenuItem>().Take(2).ToArray();
                var count = openedPaths.Count + copiedPaths.Count;
                check("ACC-U09 legacy remote projects disable local directory actions and reject stale commands",
                    remoteOptions.Length == 2 && remoteOptions.All(item => !item.IsEnabled)
                    && !UseProjectDirectory(first.Id,false) && !UseProjectDirectory(first.Id,true)
                    && openedPaths.Count + copiedPaths.Count == count && ErrorText.Text == LocalOnlyMessage);
            }
            finally { current.Directory = currentDirectory;current.RemoteHostId = null;config.Draft.Project = "";RenderProjectRows(); }
            copyProjectDirectoryForChecks = _ => throw new System.Runtime.InteropServices.COMException("clipboard busy");
            check("ACC-U09 clipboard contention reports a retry hint",!UseProjectDirectory(first.Id,true) && ErrorText.Text.Contains("稍后重试"));
            copyProjectDirectoryForChecks = copiedPaths.Add;
            openProjectDirectoryForChecks = _ => throw new System.ComponentModel.Win32Exception("shell unavailable");
            check("ACC-U09 shell failures stay inside the project UI",!UseProjectDirectory(first.Id,false) && ErrorText.Text.StartsWith("无法打开项目文件夹"));
            openProjectDirectoryForChecks = openedPaths.Add;
            check("ACC-U09 a removed project cannot use a stale directory action",!UseProjectDirectory(Guid.NewGuid(),false) && !UseProjectDirectory(Guid.NewGuid(),true));
            Edit(draft => draft.Slots.Single(slot => slot.Id == first.Id).AgentId = "codex");
            await saveTask;await commandCheckTask;

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;
            await CheckCommandsAsync();
            agent.SelectedValue = "chipdeck";
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 choosing an Agent after a deferred refresh updates and saves the selected project",
                config.Draft.Slots.Single(slot => slot.Id == first.Id).AgentId == "chipdeck" && SaveHealthy
                && !agent.IsDropDownOpen && Equals(Agent(first.Id).SelectedValue,"chipdeck") && Focused(Agent(first.Id)));
            Edit(draft => draft.Slots.Single(slot => slot.Id == first.Id).Enabled = true);
            await saveTask;await commandCheckTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);

            agent = Agent(first.Id);agent.Focus();agent.IsDropDownOpen = true;
            Directory.Delete(first.Directory);
            try
            {
                var openCount = openedPaths.Count;
                check("ACC-U09 a missing directory reports repair guidance without opening the shell",
                    !UseProjectDirectory(first.Id,false) && openedPaths.Count == openCount && ErrorText.Text.Contains("更换文件夹"));
                check("ACC-U09 the missing directory path remains copyable for recovery",UseProjectDirectory(first.Id,true) && copiedPaths.Last() == currentDirectory);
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
            remove.Focus();
            check("ACC-U09 project removal is reachable from keyboard focus inside the settings popup", Focused(remove) || (menu.IsOpen && remove.Focusable && remove.IsEnabled));
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));menu.IsOpen = false;
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 project menu actions still target the same project after a deferred refresh",
                config.Draft.Slots.All(slot => slot.Id != second.Id) && config.Draft.Slots.Any(slot => slot.Id == first.Id)
                && !AgentChipPanel.Children.OfType<FrameworkElement>().Any(row => Equals(row.Tag,second.Id)));
            check("ACC-U09 removing the last project row moves keyboard focus to the previous project", Focused(Select(first.Id)));

            UndoProjectRemovalButton.Focus();UndoProjectRemovalButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 undo returns keyboard focus to the restored project", Focused(Select(second.Id)));

            more = Menu(first.Id);more.Focus();more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));menu = more.ContextMenu!;
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"移除项目")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 removing the first project row moves keyboard focus to the next project", Focused(Select(second.Id)));
            UndoProjectRemovalButton.Focus();UndoProjectRemovalButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);

            ChooseProjectButton.Focus();RemoveProjectRow(second.Id);
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 removing an unfocused project does not steal focus from Add Project", Focused(ChooseProjectButton));
            more = Menu(first.Id);more.Focus();more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));menu = more.ContextMenu!;
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"移除项目")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 removing the only project returns keyboard focus to Add Project", Focused(ChooseProjectButton));
            UndoProjectRemovalButton.Focus();UndoProjectRemovalButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await commandCheckTask;await saveTask;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 undoing the only project restores its identity, selection and keyboard focus",
                config.Draft.Slots.Single(slot => slot.Id == first.Id).Enabled && Focused(Select(first.Id)));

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
                new(fixture,[],"exe"),ResourcePolicy.AgentBudget,SourceSlotId:first.Id,AgentId:"chipdeck");
            status = new(true,"project became active",[new ControlEntry { Plan=plan,Digest=Store.Digest(plan),State="Started" }],ReviewSample());
            UpdateLaunch();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            check("ACC-U09 newly running projects retire an open dropdown and reject stale edits",
                !agent.IsDropDownOpen && !CanEditSlot(first.Id) && !SetProjectAgent(first.Id,"claude")
                && !AgentChipPanel.Children.OfType<FrameworkElement>().Any(row => Equals(row.Tag,first.Id)));
        }
        finally
        {
            openProjectDirectoryForChecks = previousOpen;copyProjectDirectoryForChecks = previousCopy;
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
