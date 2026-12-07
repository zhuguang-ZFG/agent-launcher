using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private sealed record WorkbenchNavigationRow(ToggleButton Button, TextBlock Project, TextBlock Agent, TextBlock Status);
    private readonly Dictionary<Guid, WorkbenchNavigationRow> workbenchNavigationRows = [];
    private bool workbenchNavigationExpanded = true;
    private bool workbenchNavigationDrawer;
    private readonly WorkspaceNavigationStore workbenchNavigationStore = new("main-workbench");
    private WorkspaceNavigationState workbenchNavigationState = new();
    private Task workbenchNavigationReady = Task.CompletedTask;
    private Task workbenchNavigationSaved = Task.CompletedTask;
    private bool workbenchNavigationChanged;
    private bool workbenchNavigationPersistenceBlocked;

    private bool WorkbenchNavigationIsWide => WorkbenchWorkspace.ActualWidth >= 1100;

    private void WorkbenchNavigationSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ArrangeWorkbenchNavigation();
    }

    private void ArrangeWorkbenchNavigation()
    {
        if (WorkbenchNavigation is null || WorkbenchNavigationToggle is null) return;
        var wide = WorkbenchNavigationIsWide;
        var visible = wide ? workbenchNavigationExpanded : workbenchNavigationDrawer;
        WorkbenchNavigationColumn.MinWidth = wide && visible ? WorkspaceNavigationState.MinimumWidth : 0;
        WorkbenchNavigationColumn.MaxWidth = wide && visible ? WorkspaceNavigationState.MaximumWidth : 0;
        WorkbenchNavigationColumn.Width = new GridLength(wide && visible ? workbenchNavigationState.Width : 0);
        WorkbenchDividerColumn.Width = new GridLength(wide && visible ? 4 : 0);
        WorkbenchNavigationDivider.Visibility = wide && visible ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(WorkbenchNavigation, wide ? 1 : 5);
        WorkbenchNavigation.Width = wide ? double.NaN : Math.Min(240, Math.Max(0, WorkbenchWorkspace.ActualWidth - 32));
        WorkbenchNavigation.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        WorkbenchNavigation.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        WorkbenchNavigationToggle.Content = visible ? "隐藏会话" : "会话列表";
        ArrangeWorkbenchResults();
    }

    private void WorkbenchNavigationToggleClick(object sender, RoutedEventArgs e)
    {
        if (WorkbenchNavigationIsWide)
        {
            workbenchNavigationExpanded = !workbenchNavigationExpanded;
            SaveWorkbenchNavigationLayout();
        }
        else
        {
            workbenchNavigationDrawer = !workbenchNavigationDrawer;
            if (workbenchNavigationDrawer) { workbenchResultsDrawer = false;ArrangeWorkbenchResults(); }
        }
        ArrangeWorkbenchNavigation();
        if (!WorkbenchNavigation.IsVisible) WorkbenchNavigationToggle.Focus();
        else if (workbenchNavigationRows.GetValueOrDefault(focusedPaneId ?? Guid.Empty) is { } current) current.Button.Focus();
        else workbenchNavigationRows.Values.FirstOrDefault()?.Button.Focus();
    }

    private void WorkbenchNavigationDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled) RememberWorkbenchNavigationWidth();
        else ArrangeWorkbenchNavigation();
    }

    private void WorkbenchNavigationDividerKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) RememberWorkbenchNavigationWidth();
    }

    private void WorkbenchNavigationDividerDoubleClick(object sender, MouseButtonEventArgs e)
    {
        workbenchNavigationState = workbenchNavigationState with { Width = 200 };
        ArrangeWorkbenchNavigation();SaveWorkbenchNavigationLayout();e.Handled = true;
    }

    private void RememberWorkbenchNavigationWidth()
    {
        if (!WorkbenchNavigationIsWide || !workbenchNavigationExpanded) return;
        workbenchNavigationState = workbenchNavigationState with
        {
            Width = Math.Clamp(WorkbenchNavigationColumn.ActualWidth, WorkspaceNavigationState.MinimumWidth, WorkspaceNavigationState.MaximumWidth)
        };
        SaveWorkbenchNavigationLayout();
        ArrangeWorkbenchResults();
    }

    private async Task LoadWorkbenchNavigationLayoutAsync()
    {
        try
        {
            var saved = await Task.Run(workbenchNavigationStore.Load);
            if (workbenchNavigationChanged) return;
            workbenchNavigationState = saved;workbenchNavigationExpanded = !saved.Collapsed;
            ArrangeWorkbenchNavigation();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            workbenchNavigationPersistenceBlocked = true;
            WorkbenchLayoutNotice.Text = "暂用默认会话布局，原文件已保留：" + error.Message;
            WorkbenchLayoutNotice.Visibility = Visibility.Visible;
        }
    }

    private void SaveWorkbenchNavigationLayout()
    {
        workbenchNavigationChanged = true;
        workbenchNavigationState = workbenchNavigationState with { Collapsed = !workbenchNavigationExpanded };
        workbenchNavigationSaved = SaveWorkbenchNavigationLayoutAsync(workbenchNavigationSaved, workbenchNavigationState);
    }

    private async Task SaveWorkbenchNavigationLayoutAsync(Task previous, WorkspaceNavigationState state)
    {
        await workbenchNavigationReady;
        await previous;
        if (workbenchNavigationPersistenceBlocked) return;
        try
        {
            await Task.Run(() => workbenchNavigationStore.Save(state));
            WorkbenchLayoutNotice.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            WorkbenchLayoutNotice.Text = "会话布局尚未保存，下次调整时重试：" + error.Message;
            WorkbenchLayoutNotice.Visibility = Visibility.Visible;
        }
    }

    private void NavigateToWorkbenchPane(Guid id)
    {
        var pane = workbenchPanes.FirstOrDefault(candidate => candidate.Id == id);
        if (pane is null) return;
        FocusWorkbenchPane(pane);
    }

    // Reconcile labels by pane identity. Navigation owns no terminal or process lifecycle.
    private void RefreshWorkbenchNavigation()
    {
        if (WorkbenchNavigationList is null) return;
        var ids = workbenchPanes.Select(pane => pane.Id).ToHashSet();
        foreach (var id in workbenchNavigationRows.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            WorkbenchNavigationList.Children.Remove(workbenchNavigationRows[id].Button);
            workbenchNavigationRows.Remove(id);
        }
        for (var index = 0; index < workbenchPanes.Count; index++)
        {
            var pane = workbenchPanes[index];
            if (!workbenchNavigationRows.TryGetValue(pane.Id, out var row))
            {
                var project = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
                var agent = new TextBlock { FontSize = 11, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
                agent.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                var status = new TextBlock { FontSize = 11, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
                var button = new ToggleButton { Tag = pane.Id, Style = (Style)FindResource("WorkspaceNavButton"), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 4),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Children = { project, agent, status } } };
                var id = pane.Id;
                button.Click += (_, _) => NavigateToWorkbenchPane(id);
                button.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { e.Handled = true;if (!e.IsRepeat) NavigateToWorkbenchPane(id); } };
                row = new(button, project, agent, status);
                workbenchNavigationRows.Add(id, row);
            }
            if (WorkbenchNavigationList.Children.IndexOf(row.Button) != index)
            {
                WorkbenchNavigationList.Children.Remove(row.Button);
                WorkbenchNavigationList.Children.Insert(index, row.Button);
            }
            row.Project.Text = ProjectName(PaneWorkingDirectory(pane.Plan));
            row.Agent.Text = $"{index + 1:00}  {pane.Plan.Name}";
            row.Status.Text = pane.NeedsAttention ? "待输入或确认" : pane.Status switch
            {
                WorkbenchPaneStatus.Starting => "启动中", WorkbenchPaneStatus.Running => "运行中", WorkbenchPaneStatus.Waiting => "等待中",
                WorkbenchPaneStatus.Pressure => "资源压力", WorkbenchPaneStatus.Exited => "已退出", _ => "状态待确认"
            };
            row.Status.SetResourceReference(TextBlock.ForegroundProperty, pane.Status == WorkbenchPaneStatus.Running && !pane.NeedsAttention ? "StatusOkInk"
                : pane.Status == WorkbenchPaneStatus.Exited ? "Muted" : "StatusWaitInk");
            row.Button.IsChecked = pane.Id == focusedPaneId;
            row.Button.ToolTip = PaneWorkingDirectory(pane.Plan) + "\n" + pane.Plan.Name + " · " + row.Status.Text + (pane.ExitReason.Length > 0 ? "\n" + pane.ExitReason : "");
            AutomationProperties.SetName(row.Button, "聚焦会话 " + pane.Id);
            AutomationProperties.SetHelpText(row.Button, row.Project.Text + " · " + pane.Plan.Name + " · " + row.Status.Text);
        }
        WorkbenchNavigationCount.Text = "会话 · " + workbenchPanes.Count;
        RefreshWorkbenchResults();
        // Status updates must not reapply the last saved width during an active resize.
        // Geometry is owned by the workspace SizeChanged event and explicit layout actions.
    }
}
