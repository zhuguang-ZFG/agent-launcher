using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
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
#if INTEGRATION_TESTS
    private Action<string>? openProjectDirectoryForChecks;
    private Action<string>? copyProjectDirectoryForChecks;
#endif

    private static string ProjectDirectory(Draft draft, Slot slot) =>
        string.IsNullOrWhiteSpace(slot.Directory) ? draft.Project : slot.Directory;

    private static string RemovedProjectName(Slot slot) =>
        string.IsNullOrWhiteSpace(slot.Directory) ? slot.DisplayName : ProjectName(slot.Directory);

    private bool UseProjectDirectory(Guid id, bool copy)
    {
        if (!CanEditSlot(id)) return false;
        var slot = config.Draft.Slots.Single(item => item.Id == id);
        if (IsRemoteSlot(slot)) { ErrorText.Text = LocalOnlyMessage;return false; }
        try
        {
            var directory = ProjectDirectory(config.Draft, slot);
            if (!System.IO.Path.IsPathFullyQualified(directory)) throw new IOException("请先为项目选择完整的本机文件夹路径。");
            directory = System.IO.Path.GetFullPath(directory);
            if (copy)
            {
#if INTEGRATION_TESTS
                if (copyProjectDirectoryForChecks is { } copyForChecks) copyForChecks(directory);
                else
#endif
                Clipboard.SetText(directory);
                ProgressText.Text = "已复制项目完整路径。";
            }
            else
            {
                if (!Directory.Exists(directory)) throw new IOException("项目文件夹不存在或无法访问，请通过「更换文件夹」重新选择。");
#if INTEGRATION_TESTS
                if (openProjectDirectoryForChecks is { } openForChecks) openForChecks(directory);
                else
#endif
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
                ProgressText.Text = "已打开项目文件夹。";
            }
            ErrorText.Text = "";
            return true;
        }
        catch (System.Runtime.InteropServices.COMException) { ErrorText.Text = "剪贴板正被占用，请稍后重试复制路径。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            ErrorText.Text = (copy ? "无法复制项目路径：" : "无法打开项目文件夹：") + ex.Message;
        }
        return false;
    }

    private string PreferredProjectAgent()
    {
        var customs = config.CustomAgents;
        var configured = config.Draft.Slots.FirstOrDefault(slot => slot.Enabled && !IsRemoteSlot(slot)
            && Agents.IsSupported(slot.AgentId, customs) && (slot.Current.Executable.Length > 0 || HasDiscoveredCommand(slot.AgentId)));
        return configured?.AgentId
            ?? config.RecentAgents.FirstOrDefault(id => Agents.IsSupported(id, customs) && HasDiscoveredCommand(id))
            ?? Agents.Catalog(customs).FirstOrDefault(agent => HasDiscoveredCommand(agent.Id))?.Id
            ?? "omp";
    }

    private static string NormalizeProjectDir(string path) =>
        string.IsNullOrWhiteSpace(path) ? "" : path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

    private static bool HasGitRepositoryMarker(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var gitPath = System.IO.Path.Combine(directory, ".git");
        return Directory.Exists(gitPath) || File.Exists(gitPath);
    }

    private Slot[] SiblingSlotsForDirectory(string directory)
    {
        var norm = NormalizeProjectDir(directory);
        if (norm.Length == 0) return [];
        return config.Draft.Slots
            .Where(s => !IsRemoteSlot(s) && string.Equals(NormalizeProjectDir(ProjectDirectory(config.Draft, s)), norm, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private bool AddProjectSiblingAgentCore(Guid sourceSlotId, string agentId, string directoryMode)
    {
        if (!CanAddSlot || !Agents.IsSupported(agentId, config.CustomAgents) || directoryMode is not ("shared" or "isolated")) return false;
        var source = config.Draft.Slots.FirstOrDefault(s => s.Id == sourceSlotId);
        if (source is null || IsRemoteSlot(source)) return false;
        var directory = ProjectDirectory(config.Draft, source);
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var norm = NormalizeProjectDir(directory);
        var added = new Slot { Enabled = true, AgentId = agentId, Directory = directory, DirectoryModeOverride = directoryMode };
        if (!Edit(draft =>
        {
            var lastIdx = draft.Slots.FindLastIndex(s => !IsRemoteSlot(s) && string.Equals(NormalizeProjectDir(ProjectDirectory(draft, s)), norm, StringComparison.OrdinalIgnoreCase));
            foreach (var sibling in draft.Slots.Where(s => !IsRemoteSlot(s) && string.Equals(NormalizeProjectDir(ProjectDirectory(draft, s)), norm, StringComparison.OrdinalIgnoreCase)))
                sibling.DirectoryModeOverride = directoryMode;
            draft.Slots.Insert(lastIdx >= 0 ? lastIdx + 1 : draft.Slots.Count, added);
        })) return false;
        config.RecentAgents.Remove(agentId);
        config.RecentAgents.Insert(0, agentId);
        config.RecentAgents = config.RecentAgents.Take(9).ToList();
        QueueSave();
        ProgressText.Text = directoryMode == "isolated"
            ? $"已为 {ProjectName(directory)} 再加一个 {Agents.Get(agentId, config.CustomAgents).Name}（独立 Git worktree）。"
            : $"已为 {ProjectName(directory)} 再加一个 {Agents.Get(agentId, config.CustomAgents).Name}（共用同一文件夹）。";
        return true;
    }

    private bool ToggleProjectDirectoryMode(Guid sourceSlotId)
    {
        if (!CanEditSlots) return false;
        var source = config.Draft.Slots.FirstOrDefault(s => s.Id == sourceSlotId);
        if (source is null || IsRemoteSlot(source)) return false;
        var directory = ProjectDirectory(config.Draft, source);
        var norm = NormalizeProjectDir(directory);
        if (norm.Length == 0) return false;
        var current = source.DirectoryModeOverride ?? (config.Draft.DirectoryMode == "shared" ? "shared" : "isolated");
        var next = current == "shared" ? "isolated" : "shared";
        if (!Edit(draft =>
        {
            foreach (var sibling in draft.Slots.Where(s => !IsRemoteSlot(s) && string.Equals(NormalizeProjectDir(ProjectDirectory(draft, s)), norm, StringComparison.OrdinalIgnoreCase)))
                sibling.DirectoryModeOverride = next;
        })) return false;
        QueueSave();
        ProgressText.Text = next == "isolated"
            ? $"已将 {ProjectName(directory)} 切换为独立 Git worktree。"
            : $"已将 {ProjectName(directory)} 切换为共用同一文件夹。";
        return true;
    }

    private void OpenAddSiblingAgentDialog(Guid sourceSlotId)
    {
        if (!CanAddSlot) { ErrorText.Text = $"最多同时配置 {ResourcePolicy.MaxSlots} 个启动项。"; return; }
        var source = config.Draft.Slots.FirstOrDefault(s => s.Id == sourceSlotId);
        if (source is null || IsRemoteSlot(source)) return;
        var directory = ProjectDirectory(config.Draft, source);
        if (string.IsNullOrWhiteSpace(directory)) return;
        var choices = AgentChoices();
        var defaultAgent = choices.FirstOrDefault(c => c.Id != source.AgentId && HasDiscoveredCommand(c.Id))?.Id
            ?? choices.FirstOrDefault(c => c.Id != source.AgentId)?.Id
            ?? PreferredProjectAgent();
        var existingOverride = SiblingSlotsForDirectory(directory).Select(s => s.DirectoryModeOverride).FirstOrDefault(m => m is "shared" or "isolated");
        var defaultMode = existingOverride ?? (HasGitRepositoryMarker(directory) ? "isolated" : "shared");
        var dialog = new FormWindow(this, "在此项目再加一个 Agent · " + ProjectName(directory),
            [("agent", "并行运行的 Agent", defaultAgent, false),
             ("mode", "目录方式", defaultMode, false)],
            "独立 Git worktree 会为每个 Agent 自动创建互不干扰的分支工作树；共用同一文件夹则直接读写当前目录（适用于非 Git 文件夹或协同查看）。",
            choices: new()
            {
                ["agent"] = choices.Select(c => (c.Id, c.Label)).ToArray(),
                ["mode"] = [("isolated", "独立 Git worktree（互不干扰，需 Git 仓库）"), ("shared", "共用同一文件夹（直接读写当前目录）")]
            },
            applyLabel: "添加 Agent");
        dialog.Height = Math.Min(400 * UiScale.Value, SystemParameters.WorkArea.Height - 32);
        dialog.ApplyAsync = form =>
        {
            if (!AddProjectSiblingAgentCore(sourceSlotId, form.Values["agent"], form.Values["mode"]))
                throw new InvalidOperationException("无法添加并行 Agent，请检查配置上限。");
            return Task.FromResult(true);
        };
        dialog.ShowDialog();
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
        if (!CanEditSlot(id) || !Agents.IsSupported(agentId, config.CustomAgents)) return false;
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
        var rows = AgentChipPanel.Children.OfType<FrameworkElement>().ToArray();
        var rowIndex = Array.FindIndex(rows, row => Equals(row.Tag, id));
        var restoreFocus = rowIndex >= 0 && (rows[rowIndex].IsKeyboardFocusWithin
            || FindLogical(rows[rowIndex]).OfType<Button>().Any(button => button.ContextMenu?.IsKeyboardFocusWithin == true));
        var neighbor = rowIndex >= 0 ? rows.Skip(rowIndex + 1).Concat(rows.Take(rowIndex).Reverse()).FirstOrDefault()?.Tag as Guid? : null;
        var index = config.Draft.Slots.FindIndex(slot => slot.Id == id);
        var removed = config.Draft.Slots[index].Copy();
        if (string.IsNullOrWhiteSpace(removed.Directory)) removed.Directory = config.Draft.Project;
        if (!Edit(draft =>
        {
            draft.Slots.RemoveAll(slot => slot.Id == id);
            if (draft.Slots.Count == 0) draft.Slots.Add(new Slot());
            if (draft.Slots.All(IsBlankSlot)) draft.Project = "";
        })) return false;
        RememberRemoval(removed, index);
        if (restoreFocus) FocusProjectRow(neighbor);
        return true;
    }

    private void UndoProjectRemovalClick(object sender, RoutedEventArgs e)
    {
        if (!CanEditSlots || undoRemovals.Count == 0) return;
        var removal = undoRemovals[0];
        UndoRemoval(removal);
        if (!undoRemovals.Contains(removal) && config.Draft.Slots.Any(slot => slot.Id == removal.Slot.Id))
            FocusProjectRow(removal.Slot.Id);
    }

    private void FocusProjectRow(Guid? id)
    {
        if (!StartPagePanel.IsVisible) return;
        var row = AgentChipPanel.Children.OfType<FrameworkElement>().FirstOrDefault(item => Equals(item.Tag, id));
        // An unavailable unchecked project still has an Agent selector or repair action the keyboard can reach.
        var target = row is null ? null : FindLogical(row).OfType<Control>().FirstOrDefault(control => control.IsEnabled && control.IsVisible && control.Focusable);
        if (target is not null)
        {
            target.BringIntoView();
            target.Focus();
        }
        else ChooseProjectButton.Focus();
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
            EmptyProjectsBanner.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ProjectListFrame.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            ChooseProjectButton.IsEnabled = CanEditSlots;
            var index = 0;
            foreach (var slot in rows)
            {
                var id = slot.Id;
                var directory = ProjectDirectory(config.Draft, slot);
                var projectName = directory.Length > 0 ? ProjectName(directory) : "还没有选择文件夹";
                var ready = IsSlotReady(slot);
                var remote = IsRemoteSlot(slot);
                var last = index == rows.Length - 1;
                var row = new Border
                {
                    Tag = id,
                    CornerRadius = new CornerRadius(index == 0 ? 7 : 0, index == 0 ? 7 : 0, last ? 7 : 0, last ? 7 : 0),
                    BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1),
                    MinHeight = 64,
                    ClipToBounds = true
                };
                if (slot.Enabled) row.SetResourceReference(Border.BackgroundProperty, "ChipSelected");
                row.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
                KeyboardNavigation.SetTabNavigation(row, KeyboardNavigationMode.Local);
                KeyboardNavigation.SetTabIndex(row, 20 + index);
                var cardBody = new Grid();
                cardBody.ColumnDefinitions.Add(new ColumnDefinition());
                cardBody.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                cardBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                cardBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var title = new StackPanel();
                var headerRow = new DockPanel();
                var folderIcon = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M 1 3.5 C 1 2.7 1.7 2 2.5 2 L 6 2 L 7.5 3.8 L 13.5 3.8 C 14.3 3.8 15 4.5 15 5.3 L 15 12.5 C 15 13.3 14.3 14 13.5 14 L 2.5 14 C 1.7 14 1 13.3 1 12.5 Z"),
                    Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.4,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0)
                };
                folderIcon.SetResourceReference(Shape.StrokeProperty, "Muted");
                DockPanel.SetDock(folderIcon, Dock.Left);
                headerRow.Children.Add(folderIcon);
                var siblings = directory.Length > 0 && !remote ? SiblingSlotsForDirectory(directory) : [];
                var effectiveMode = slot.DirectoryModeOverride ?? (config.Draft.DirectoryMode == "shared" ? "shared" : "isolated");
                if (siblings.Length >= 2)
                {
                    var modeTag = new TextBlock
                    {
                        Text = effectiveMode == "shared" ? "共用文件夹" : "独立 worktree",
                        FontSize = 12,
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap,
                        ToolTip = effectiveMode == "shared" ? "同一项目的多个 Agent 共用同一个文件夹" : "同一项目的多个 Agent 各自使用独立 Git worktree"
                    };
                    modeTag.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    DockPanel.SetDock(modeTag, Dock.Right);
                    headerRow.Children.Add(modeTag);
                }
                headerRow.Children.Add(new TextBlock { Text = projectName, ToolTip = projectName, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center });
                title.Children.Add(headerRow);
                var path = new TextBlock { FontSize = 12,
                    FontFamily = directory.Length > 0 ? new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei") : FontFamily,
                    Margin = new Thickness(0, 3, 0, 0) };
                if (directory.Length > 0) PathLabel.Bind(path, directory);
                else { path.Text = "选择文件夹，或将项目拖进窗口。";path.TextWrapping = TextWrapping.NoWrap;path.TextTrimming = TextTrimming.CharacterEllipsis;AutomationProperties.SetHelpText(path, ""); }
                path.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                title.Children.Add(path);
                var select = new ToggleButton
                {
                    Tag = id, Content = title, Style = (Style)FindResource("AgentChip"),
                    Padding = new Thickness(12, 10, 8, 10),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    IsChecked = slot.Enabled, IsEnabled = (slot.Enabled || ready) && CanEditSlots,
                    ToolTip = "勾选或取消此项目；底部按钮启动所有勾选项目"
                };
                AutomationProperties.SetName(select, "选择项目 " + id);
                KeyboardNavigation.SetTabIndex(select, 0);
                select.Checked += (_, _) => { if (!rendering) TrySetSlotEnabled(id, true, select); };
                select.Unchecked += (_, _) => { if (!rendering) TrySetSlotEnabled(id, false, select); };
                cardBody.Children.Add(select);
                var footer = new Grid { Margin = new Thickness(12, 8, 12, 8), VerticalAlignment = VerticalAlignment.Center };
                footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footer.ColumnDefinitions.Add(new ColumnDefinition());
                footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var footerBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                footer.Children.Add(footerBar);
                var choose = new Button { Content = directory.Length == 0 ? "选择文件夹" : "更换文件夹", Style = (Style)FindResource("ToolbarButton"), MinHeight = 30, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 2, 8, 2), IsEnabled = CanEditSlot(id) };
                AutomationProperties.SetName(choose, "项目文件夹 " + id);
                KeyboardNavigation.SetTabIndex(choose, 1);
                choose.Click += (_, _) => ChooseSlotDirectory(id);
                if (directory.Length == 0) footerBar.Children.Add(choose);
                var itemTipStyle = new Style(typeof(ComboBoxItem), TryFindResource(typeof(ComboBoxItem)) as Style);
                itemTipStyle.Setters.Add(new Setter(ToolTipProperty, new System.Windows.Data.Binding("Label")));
                var agent = new ComboBox { Tag = id, Width = 148, MinHeight = 30, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 2, 6, 2), DisplayMemberPath = "Name", SelectedValuePath = "Id", ItemsSource = ChoicesForSlot(slot), SelectedValue = slot.AgentId, ItemContainerStyle = itemTipStyle, IsEnabled = CanEditSlot(id) && !remote, ToolTip = remote ? LocalOnlyMessage : "选择负责这个项目的 Agent" };
                AutomationProperties.SetName(agent, "项目 Agent " + id);
                KeyboardNavigation.SetTabIndex(agent, 2);
                agent.SelectionChanged += (_, _) => { if (!rendering && agent.SelectedValue is string selected) SetProjectAgent(id, selected); };
                agent.DropDownClosed += (_, _) => QueueProjectRowsRefresh();
                footerBar.Children.Add(agent);
                var more = new Button { Content = "⋯", Style = (Style)FindResource("QuietButton"), FontSize = 16, MinHeight = 32, MinWidth = 32, Padding = new Thickness(8, 0, 8, 0), IsEnabled = CanEditSlot(id), ToolTip = "项目设置：在此项目再加 Agent、打开文件夹、复制路径、程序参数、移除" };
                AutomationProperties.SetName(more, "项目设置 " + id);
                KeyboardNavigation.SetTabIndex(more, 3);
                var menu = new ContextMenu();
                menu.Closed += (_, _) => QueueProjectRowsRefresh();
                void Option(string label, string automation, Action action, bool available = true)
                {
                    var option = new MenuItem { Header = label, IsEnabled = CanEditSlot(id) && available };
                    AutomationProperties.SetName(option, automation + id);
                    option.Click += (_, _) => action();menu.Items.Add(option);
                }
                Option("打开文件夹", "打开项目文件夹 ", () => UseProjectDirectory(id, false), !remote && directory.Length > 0);
                Option("复制完整路径", "复制项目路径 ", () => UseProjectDirectory(id, true), !remote && directory.Length > 0);
                if (!remote && directory.Length > 0)
                {
                    menu.Items.Add(new Separator());
                    var addSibling = new MenuItem { Header = "在此项目再加一个 Agent…", IsEnabled = CanEditSlots && CanAddSlot };
                    AutomationProperties.SetName(addSibling, "同项目新增 Agent " + id);
                    addSibling.Click += (_, _) => OpenAddSiblingAgentDialog(id);
                    menu.Items.Add(addSibling);
                    if (siblings.Length >= 2)
                    {
                        var toggleMode = new MenuItem
                        {
                            Header = effectiveMode == "shared" ? "切换此项目为独立 Git worktree" : "切换此项目为共用同一文件夹",
                            IsEnabled = CanEditSlots
                        };
                        AutomationProperties.SetName(toggleMode, "切换项目目录方式 " + id);
                        toggleMode.Click += (_, _) => ToggleProjectDirectoryMode(id);
                        menu.Items.Add(toggleMode);
                    }
                }
                menu.Items.Add(new Separator());
                Option("更换文件夹…", "项目文件夹 ", () => ChooseSlotDirectory(id));
                Option("程序与参数…", "项目高级设置 ", () => EditSlot(id));
                Option("移除项目", "移除项目 ", () => RemoveProjectRow(id));
                more.ContextMenu = menu;
                more.Click += (_, _) => { menu.PlacementTarget = more;menu.IsOpen = true; };
                Grid.SetColumn(more, 2);
                footer.Children.Add(more);
                // A checked failure keeps its complete reason on a full-width line below the row; the narrow status
                // column only names the state so long CLI or folder messages cannot squeeze the Agent selector.
                var repairReason = !remote && !ready && directory.Length > 0 && chipStatus.TryGetValue(id, out var checkedStatus) && !checkedStatus.Ready
                    ? checkedStatus.Reason : null;
                var stateText = remote ? LocalOnlyMessage : ready ? "可以启动" : directory.Length == 0 ? "先选择项目文件夹" : repairReason is not null ? StartPageSurface.NeedsRepair : SlotChipReason(slot);
                var statusBadge = new Border { Padding = new Thickness(4), Margin = new Thickness(0, 2, 0, 2), VerticalAlignment = VerticalAlignment.Center, ToolTip = repairReason ?? stateText };
                var statusInner = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
                var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                dot.SetResourceReference(Shape.FillProperty, !remote && ready ? "StatusOk" : !remote && directory.Length == 0 ? "StatusOff" : "StatusWait");
                DockPanel.SetDock(dot, Dock.Left);statusInner.Children.Add(dot);
                var state = new TextBlock { Text = stateText, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                state.SetResourceReference(TextBlock.ForegroundProperty, !remote && ready ? "StatusOkInk" : !remote && directory.Length == 0 ? "Muted" : "StatusWaitInk");
                statusInner.Children.Add(state);
                statusBadge.Child = statusInner;
                footer.Children.Add(statusBadge);
                void ArrangeFooter()
                {
                    var inline = cardBody.ActualWidth >= 760 && directory.Length > 0;
                    Grid.SetColumn(footer, inline ? 1 : 0);
                    Grid.SetRow(footer, inline ? 0 : 1);
                    Grid.SetColumnSpan(select, inline ? 1 : 2);
                    Grid.SetColumnSpan(footer, inline ? 1 : 2);
                    footer.Width = inline ? 368 : double.NaN;
                    footer.Margin = new Thickness(inline ? 0 : 12, inline ? 8 : 0, 12, 8);
                    var stacked = !inline && cardBody.ActualWidth < 480;
                    footer.ColumnDefinitions[0].Width = stacked ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                    footer.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
                    Grid.SetRow(statusBadge, stacked ? 1 : 0);
                    Grid.SetColumn(statusBadge, stacked ? 0 : 1);
                    Grid.SetColumnSpan(statusBadge, stacked ? 2 : 1);
                    statusBadge.HorizontalAlignment = HorizontalAlignment.Left;
                    statusBadge.Margin = new Thickness(stacked ? 0 : 8, stacked ? 4 : 2, 8, 2);
                    statusBadge.MaxWidth = stacked ? Math.Max(0, cardBody.ActualWidth - 76) : inline ? 160 : Math.Max(0, cardBody.ActualWidth - 248);
                }
                cardBody.SizeChanged += (_, _) => ArrangeFooter();
                ArrangeFooter();
                cardBody.Children.Add(footer);
                if (repairReason is not null)
                {
                    var repairLine = new DockPanel { Margin = new Thickness(12, 0, 12, 12) };
                    if (Agents.IsSupported(slot.AgentId, config.CustomAgents))
                    {
                        var directoryProblem = StartPageSurface.IsDirectoryProblem(repairReason);
                        var fix = new Button
                        {
                            Content = directoryProblem ? "更换文件夹…" : "程序与参数…", Style = (Style)FindResource("ToolbarButton"),
                            MinHeight = 28, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                            IsEnabled = CanEditSlot(id), ToolTip = directoryProblem ? "为这个项目重新选择文件夹" : "检查或更换这个项目使用的 Agent 程序与参数"
                        };
                        AutomationProperties.SetName(fix, "修复项目 " + id);
                        KeyboardNavigation.SetTabIndex(fix, 4);
                        fix.Click += (_, _) => { if (directoryProblem) ChooseSlotDirectory(id); else EditSlot(id); };
                        DockPanel.SetDock(fix, Dock.Right);
                        repairLine.Children.Add(fix);
                    }
                    var reason = new TextBlock { Text = repairReason, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                    reason.SetResourceReference(TextBlock.ForegroundProperty, "StatusWaitInk");
                    repairLine.Children.Add(reason);
                    cardBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(repairLine, 2);
                    Grid.SetColumnSpan(repairLine, 2);
                    cardBody.Children.Add(repairLine);
                }
                row.Child = cardBody;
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
