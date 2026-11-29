using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private bool addingProjectFolders;
    private Draft? projectRowsDraft;
    private bool projectRowsRefreshPending;
    private bool projectRowsRefreshQueued;

    private static string ProjectDirectory(Draft draft, Slot slot) =>
        string.IsNullOrWhiteSpace(slot.Directory) ? draft.Project : slot.Directory;

    private string PreferredProjectAgent()
    {
        var configured = config.Draft.Slots.FirstOrDefault(slot => slot.Enabled && !IsRemoteSlot(slot)
            && Agents.IsSupported(slot.AgentId) && (slot.Current.Executable.Length > 0 || discoveredInstalls.GetValueOrDefault(slot.AgentId)?.Length > 0));
        return configured?.AgentId
            ?? config.RecentAgents.FirstOrDefault(id => Agents.IsSupported(id) && discoveredInstalls.GetValueOrDefault(id)?.Length > 0)
            ?? Agents.All.FirstOrDefault(agent => discoveredInstalls.GetValueOrDefault(agent.Id)?.Length > 0)?.Id
            ?? "omp";
    }

    private async Task ChooseProjectFoldersAsync(bool launchAfterAdding = false)
    {
        if (!CanEditSlots || addingProjectFolders) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择项目文件夹（可同时选择多个）", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        await AddProjectFoldersAsync(picker.FolderNames);
        if (!launchAfterAdding) return;
        var folders = await Task.Run(() => picker.FolderNames.Select(path => PhysicalDirectory.Resolve(path).Path).ToArray());
        var selected = ProjectLaunchList.LocalSlotsForFolders(config.Draft, folders).Where(slot => !SlotIsRunning(slot.Id)).ToArray();
        if (selected.Length > 0) await LaunchSlotsOnWorkbenchAsync(selected);
        else ProgressText.Text = "所选项目已在运行，可直接打开已有终端。";
    }

    private async Task AddProjectFoldersAsync(string[] paths)
    {
        if (!CanEditSlots || addingProjectFolders) return;
        if (paths.Length == 0) return;
        if (paths.Length > ResourcePolicy.MaxSlots) throw new IOException($"一次最多添加 {ResourcePolicy.MaxSlots} 个项目文件夹。");
        if (ProjectPath.Text != config.Draft.Project) throw new IOException("请先完成正在编辑的项目路径，再添加项目。");
        var revision = config.Draft.Revision;
        var inputRevision = projectInputRevision;
        addingProjectFolders = true;
        try
        {
            var folders = await Task.Run(() => paths.Select(path => PhysicalDirectory.Resolve(path).Path).ToArray());
            if (!CanEditSlots || revision != config.Draft.Revision || inputRevision != projectInputRevision)
                throw new IOException("检查文件夹期间配置已改变，请重新添加；原有项目没有被覆盖。");
            var source = ProjectAdditionDraft();
            var next = ProjectLaunchList.AddFolders(source, folders, PreferredProjectAgent());
            if (windowMode == MainWindowMode.Workbench)
            {
                var existing = config.Draft.Slots.Where(slot => slot.Enabled && !string.IsNullOrWhiteSpace(ProjectDirectory(config.Draft, slot))).Select(slot => slot.Id).ToHashSet();
                var additions = next.Slots.Count(slot => slot.Enabled && !existing.Contains(slot.Id));
                if (workbenchPanes.Count + additions > WorkbenchLayout.MaxPanes) throw new IOException(StartPageSurface.CapDenied);
            }
            if (!Edit(draft => draft.Slots = next.Slots)) return;
            foreach (var folder in folders.Reverse())
            {
                config.RecentProjects.RemoveAll(path => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase));
                config.RecentProjects.Insert(0, folder);
            }
            config.RecentProjects = config.RecentProjects.Take(8).ToList();
            QueueSave();
            await saveTask;
            await CheckCommandsAsync();
            ProgressText.Text = "项目已加入列表，选好 Agent 后点底部「启动所选项目」。";
        }
        finally { addingProjectFolders = false; }
    }

    private Draft ProjectAdditionDraft()
    {
        var draft = config.Draft.Copy();
        if (windowMode != MainWindowMode.Workbench) return draft;
        foreach (var slot in draft.Slots.Where(slot => slot.Enabled))
        {
            if (workbenchPanes.Any(pane => pane.Plan.SourceSlotId == slot.Id)) continue;
            var attempts = status?.Entries?.Where(entry => entry.Plan.SourceSlotId == slot.Id).ToArray() ?? [];
            if (attempts.Length > 0 && attempts.All(Store.IsTerminal)) slot.Enabled = false;
        }
        return draft;
    }

    private bool SetProjectAgent(Guid id, string agentId)
    {
        if (!CanEditSlot(id) || !Agents.IsSupported(agentId)) return false;
        var slot = config.Draft.Slots.Single(item => item.Id == id);
        if(IsRemoteSlot(slot)){ErrorText.Text=LocalOnlyMessage;return false;}
        if (!ChoicesForSlot(slot).Any(choice => choice.Id == agentId)) return false;
        if (!Edit(draft => draft.Slots.Single(item => item.Id == id).AgentId = agentId)) return false;
        config.RecentAgents.Remove(agentId);
        config.RecentAgents.Insert(0, agentId);
        config.RecentAgents = config.RecentAgents.Take(9).ToList();
        QueueSave();
        return true;
    }

    private bool RemoveProjectRow(Guid id)
    {
        if (!CanEditSlot(id)) return false;
        var index = config.Draft.Slots.FindIndex(slot => slot.Id == id);
        var removed = config.Draft.Slots[index].Copy();
        if (string.IsNullOrWhiteSpace(removed.Directory)) removed.Directory = config.Draft.Project;
        if (!Edit(draft =>
        {
            draft.Slots.RemoveAll(slot => slot.Id == id);
            if (draft.Slots.Count == 0) draft.Slots.Add(new Slot());
            if (!draft.Slots.Any(slot => slot.Enabled || !IsBlankSlot(slot) || slot.RequiresDirectory || slot.RemoteDirectory is not null)) draft.Project = "";
        })) return false;
        RememberRemoval(removed, index);
        ProgressText.Text = "已从启动列表移除，项目文件和正在运行的终端保留。";
        return true;
    }

    private void UndoProjectRemovalClick(object sender, RoutedEventArgs e)
    {
        if (CanEditSlots && undoRemovals.Count > 0) UndoRemoval(undoRemovals[0]);
    }

    private void RenderProjectRows()
    {
        if (AgentChipPanel is null) return;
        var visible = ProjectLaunchList.VisibleSlots(config.Draft).Select(slot => slot.Id).ToHashSet();
        var rows = config.Draft.Slots.Where(slot => (visible.Contains(slot.Id) || slot.Id == selectedSlotId) && !SlotIsRunning(slot.Id)).ToArray();
        var controls = FindLogical(AgentChipPanel).OfType<Control>().ToArray();
        var dropdowns = controls.OfType<ComboBox>().Where(combo => combo.IsDropDownOpen).ToArray();
        var menus = controls.OfType<Button>().Select(button => button.ContextMenu).OfType<ContextMenu>().Where(menu => menu.IsOpen).ToArray();
        // A command/status refresh must not remove the popup the user is operating. Configuration
        // replacement, edit locks and changed project ownership still invalidate the old controls immediately.
        if (CanEditSlots && ReferenceEquals(projectRowsDraft, config.Draft)
            && AgentChipPanel.Children.OfType<FrameworkElement>().Select(row => row.Tag).SequenceEqual(rows.Select(slot => (object)slot.Id))
            && (dropdowns.Length > 0 || menus.Length > 0))
        {
            projectRowsRefreshPending = true;
            return;
        }
        projectRowsRefreshPending = false;
        projectRowsDraft = config.Draft;
        var focusName = ProjectRowFocusName();
        var previous = rendering;
        rendering = true;
        try
        {
            foreach (var dropdown in dropdowns) dropdown.IsDropDownOpen = false;
            foreach (var menu in menus) menu.IsOpen = false;
            AgentChipPanel.Children.Clear();
            var configuredCount = rows.Count(slot => !string.IsNullOrWhiteSpace(ProjectDirectory(config.Draft, slot)));
            ProjectTitle.Text = rows.Length == 0 ? "没有待启动项目" : configuredCount == 0 ? "选择要运行的项目" : "待启动项目";
            ProjectTitle.ToolTip = null;
            ProjectFolderPath.Text = "每个项目选择一个 Agent。";
            ProjectFolderPath.Visibility = Visibility.Collapsed;
            ProjectIntroLabel.Visibility = configuredCount == 0 && rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ProjectAddHint.Visibility = ProjectFolderPath.Visibility;
            AgentSectionLabel.Text = rows.Length == 0 ? "可在下方查看状态，或添加其他项目。" : "勾选项目后，点击底部启动。";
            ChooseProjectButton.Content = "＋ 添加项目";
            ChooseProjectButton.SetResourceReference(StyleProperty, "ChipButton");
            ChooseProjectButton.IsEnabled = CanEditSlots;
            var index = 0;
            foreach (var slot in rows)
            {
                var id = slot.Id;
                var directory = ProjectDirectory(config.Draft, slot);
                var projectName = directory.Length > 0 ? ProjectName(directory) : "还没有选择文件夹";
                var ready = IsSlotReady(slot);
                var row = new StackPanel { Tag = id, Margin = new Thickness(0, 0, 0, 14) };
                KeyboardNavigation.SetTabNavigation(row, KeyboardNavigationMode.Local);
                KeyboardNavigation.SetTabIndex(row, 20 + index);
                var title = new StackPanel();
                title.Children.Add(new TextBlock { Text = (slot.Enabled ? "☑  " : "☐  ") + projectName, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
                var path = new TextBlock { Text = directory.Length > 0 ? directory : "点击下方「选择文件夹」，或从上方批量添加。", FontSize = 11,
                    TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = directory.Length > 0 ? directory : null, Margin = new Thickness(0, 4, 0, 0) };
                AutomationProperties.SetHelpText(path, directory);
                path.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                title.Children.Add(path);
                var select = new ToggleButton
                {
                    Tag = id, Content = title, Style = (Style)FindResource("AgentChip"),
                    Width = double.NaN, MinWidth = 0, MinHeight = 0, Margin = new Thickness(0), Padding = new Thickness(10, 8, 10, 8),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    IsChecked = slot.Enabled, IsEnabled = (slot.Enabled || ready) && CanEditSlots,
                    ToolTip = "勾选或取消此项目；底部按钮启动所有勾选项目"
                };
                AutomationProperties.SetName(select, "选择项目 " + id);
                KeyboardNavigation.SetTabIndex(select, 0);
                select.Checked += (_, _) => { if (!rendering) TrySetSlotEnabled(id, true, select); };
                select.Unchecked += (_, _) => { if (!rendering) TrySetSlotEnabled(id, false, select); };
                row.Children.Add(select);
                var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                var choose = new Button { Content = directory.Length == 0 ? "选择文件夹" : "更换文件夹", Style = (Style)FindResource("ChipButton"), Margin = new Thickness(0, 0, 8, 4), IsEnabled = CanEditSlot(id) };
                AutomationProperties.SetName(choose, "项目文件夹 " + id);
                KeyboardNavigation.SetTabIndex(choose, 1);
                choose.Click += (_, _) => ChooseSlotDirectory(id);
                if (directory.Length == 0) actions.Children.Add(choose);
                var agent = new ComboBox { Tag = id, Width = 152, Margin = new Thickness(0, 0, 8, 4), DisplayMemberPath = "Name", SelectedValuePath = "Id", ItemsSource = ChoicesForSlot(slot), SelectedValue = slot.AgentId, IsEnabled = CanEditSlot(id) && !IsRemoteSlot(slot), ToolTip = IsRemoteSlot(slot) ? LocalOnlyMessage : "选择负责这个项目的 Agent" };
                AutomationProperties.SetName(agent, "项目 Agent " + id);
                KeyboardNavigation.SetTabIndex(agent, 2);
                agent.SelectionChanged += (_, _) => { if (!rendering && agent.SelectedValue is string selected) SetProjectAgent(id, selected); };
                agent.DropDownClosed += (_, _) => QueueProjectRowsRefresh();
                actions.Children.Add(agent);
                var more = new Button { Content = "⋯", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 4, 4), IsEnabled = CanEditSlot(id), ToolTip = "项目设置：更换文件夹、程序参数、移除" };
                AutomationProperties.SetName(more, "项目设置 " + id);
                KeyboardNavigation.SetTabIndex(more, 3);
                var menu = new ContextMenu();
                menu.Closed += (_, _) => QueueProjectRowsRefresh();
                void Option(string label, string automation, Action action)
                {
                    var option = new MenuItem { Header = label, IsEnabled = CanEditSlot(id) };
                    AutomationProperties.SetName(option, automation + id);
                    option.Click += (_, _) => action();menu.Items.Add(option);
                }
                Option("更换文件夹…", "项目文件夹 ", () => ChooseSlotDirectory(id));
                Option("程序与参数…", "项目高级设置 ", () => EditSlot(id));
                Option("移除项目", "移除项目 ", () => RemoveProjectRow(id));
                more.ContextMenu = menu;
                more.Click += (_, _) => { menu.PlacementTarget = more;menu.IsOpen = true; };
                actions.Children.Add(more);
                row.Children.Add(actions);
                var state = new TextBlock { Text = IsRemoteSlot(slot) ? LocalOnlyMessage : ready ? "可以启动" : directory.Length == 0 ? "先选择项目文件夹" : SlotChipReason(slot), FontSize = 11, TextWrapping = TextWrapping.Wrap };
                state.SetResourceReference(TextBlock.ForegroundProperty, ready || directory.Length == 0 ? "Muted" : "WarningInk");
                row.Children.Add(state);
                row.AllowDrop = true;
                row.Drop += async (_, e) =>
                {
                    if (e.Data.GetData(DataFormats.FileDrop) is not string[] folders) return;
                    e.Handled = true;
                    await GuardAsync(() => AddProjectFoldersAsync(folders));
                };
                AgentChipPanel.Children.Add(row);
                index++;
            }
        }
        finally { rendering = previous; }
        if (focusName is { Length: > 0 }
            && FindLogical(AgentChipPanel).OfType<Control>().FirstOrDefault(control => AutomationProperties.GetName(control) == focusName) is { IsEnabled: true, IsVisible: true } target)
            target.Focus();
    }

    private void QueueProjectRowsRefresh()
    {
        if (!projectRowsRefreshPending || projectRowsRefreshQueued) return;
        projectRowsRefreshQueued = true;
        // Let WPF finish the selection/menu command and return focus before replacing its owner.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            projectRowsRefreshQueued = false;
            if (projectRowsRefreshPending && !closeRequested && !closing) RenderProjectRows();
        }));
    }

    private string? ProjectRowFocusName()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused || !Within(focused, AgentChipPanel)) return null;
        for (var node = focused; node is not null && node != AgentChipPanel;
            node = LogicalTreeHelper.GetParent(node) ?? (node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : null))
        {
            var name = AutomationProperties.GetName(node);
            if (node is Control && name.Length > 0) return name;
        }
        return null;
    }
}
