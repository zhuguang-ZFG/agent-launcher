using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private sealed record WorkbenchNavigationRow(ToggleButton Button, TextBlock Project, TextBlock Agent, TextBlock Status);
    private readonly Dictionary<Guid, WorkbenchNavigationRow> workbenchNavigationRows = [];
    private bool workbenchNavigationExpanded = true;
    private bool workbenchNavigationDrawer;

    private bool WorkbenchNavigationIsWide => WorkbenchWorkspace.ActualWidth >= 1100;

    private void WorkbenchNavigationSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeWorkbenchNavigation();

    private void ArrangeWorkbenchNavigation()
    {
        if (WorkbenchNavigation is null || WorkbenchNavigationToggle is null) return;
        var wide = WorkbenchNavigationIsWide;
        var visible = wide ? workbenchNavigationExpanded : workbenchNavigationDrawer;
        WorkbenchNavigationColumn.Width = new GridLength(wide && visible ? 180 : 0);
        Grid.SetColumnSpan(WorkbenchNavigation, wide ? 1 : 2);
        WorkbenchNavigation.Width = wide ? double.NaN : Math.Min(240, Math.Max(0, WorkbenchWorkspace.ActualWidth - 32));
        WorkbenchNavigation.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        WorkbenchNavigation.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        WorkbenchNavigationToggle.Content = visible ? "隐藏会话" : "会话列表";
    }

    private void WorkbenchNavigationToggleClick(object sender, RoutedEventArgs e)
    {
        if (WorkbenchNavigationIsWide) workbenchNavigationExpanded = !workbenchNavigationExpanded;
        else workbenchNavigationDrawer = !workbenchNavigationDrawer;
        ArrangeWorkbenchNavigation();
        if (!WorkbenchNavigation.IsVisible) WorkbenchNavigationToggle.Focus();
        else if (workbenchNavigationRows.GetValueOrDefault(focusedPaneId ?? Guid.Empty) is { } current) current.Button.Focus();
        else workbenchNavigationRows.Values.FirstOrDefault()?.Button.Focus();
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
        ArrangeWorkbenchNavigation();
    }
}
