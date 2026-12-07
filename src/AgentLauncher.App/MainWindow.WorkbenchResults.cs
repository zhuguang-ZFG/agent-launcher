using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private sealed record WorkbenchResult(string Text, string Status);
    private readonly Dictionary<Guid, WorkbenchResult> workbenchResults = [];
    private readonly HashSet<Guid> workbenchResultsReading = [];
    private Guid? displayedWorkbenchResultId;
    private WorkbenchResult? displayedWorkbenchResult;
    private readonly WorkbenchResultsLayoutStore workbenchResultsStore = new();
    private WorkbenchResultsLayout workbenchResultsLayout = new();
    private Task workbenchResultsReady = Task.CompletedTask;
    private Task workbenchResultsSaved = Task.CompletedTask;
    private Task workbenchResultsRead = Task.CompletedTask;
    private bool workbenchResultsChanged, workbenchResultsPersistenceBlocked, workbenchResultsDrawer;
    private bool WorkbenchResultsIsWide => WorkbenchWorkspace.ActualWidth >= 1200;
    private WorkbenchPaneView? SelectedWorkbenchResultPane => workbenchPanes.FirstOrDefault(pane => pane.Id == focusedPaneId);

    private void ArrangeWorkbenchResults()
    {
        if (WorkbenchResultsPanel is null) return;
        var wide = WorkbenchResultsIsWide;
        var visible = wide ? workbenchResultsLayout.Expanded : workbenchResultsDrawer;
        var navigationWidth = WorkbenchNavigationIsWide && workbenchNavigationExpanded ? workbenchNavigationState.Width + 4 : 0;
        var available = Math.Clamp(WorkbenchWorkspace.ActualWidth - navigationWidth - 483,
            WorkbenchResultsLayout.MinimumWidth, WorkbenchResultsLayout.MaximumWidth);
        WorkbenchResultsColumn.MinWidth = wide && visible ? WorkbenchResultsLayout.MinimumWidth : 0;
        WorkbenchResultsColumn.MaxWidth = wide && visible ? available : 0;
        WorkbenchResultsColumn.Width = new(wide && visible ? Math.Min(workbenchResultsLayout.Width, available) : 0);
        WorkbenchResultsDividerColumn.Width = new(wide && visible ? 3 : 0);
        WorkbenchResultsDivider.Visibility = wide && visible ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(WorkbenchResultsPanel, wide ? 4 : 0);
        Grid.SetColumnSpan(WorkbenchResultsPanel, wide ? 1 : 5);
        WorkbenchResultsPanel.Width = wide ? double.NaN : Math.Min(400, Math.Max(0, WorkbenchWorkspace.ActualWidth - 24));
        WorkbenchResultsPanel.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        WorkbenchResultsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        WorkbenchResultsToggle.Content = visible ? "隐藏输出" : "查看输出";
    }

    private void WorkbenchResultsToggleClick(object sender, RoutedEventArgs e)
    {
        if (WorkbenchResultsIsWide)
        {
            workbenchResultsLayout = workbenchResultsLayout with { Expanded = !workbenchResultsLayout.Expanded };
            SaveWorkbenchResultsLayout();
        }
        else
        {
            workbenchResultsDrawer = !workbenchResultsDrawer;
            if (workbenchResultsDrawer && workbenchNavigationDrawer)
            {
                workbenchNavigationDrawer = false;ArrangeWorkbenchNavigation();
            }
        }
        ArrangeWorkbenchResults();RefreshWorkbenchResults();
        if (WorkbenchResultsPanel.IsVisible) WorkbenchResultsRefresh.Focus();
        else WorkbenchResultsToggle.Focus();
    }

    private void RefreshWorkbenchResults()
    {
        if (WorkbenchResultsText is null) return;
        var live = workbenchPanes.Select(pane => pane.Id).ToHashSet();
        foreach (var id in workbenchResults.Keys.Where(id => !live.Contains(id)).ToArray()) workbenchResults.Remove(id);
        var pane = SelectedWorkbenchResultPane;
        WorkbenchResultsTitle.Text = pane is null ? "未选择会话" : pane.Plan.Name;
        WorkbenchResultsContext.Text = pane is null ? "在会话列表选择一个终端。" : PaneWorkingDirectory(pane.Plan) + "\n"
            + (workbenchNavigationRows.TryGetValue(pane.Id, out var row) ? row.Status.Text : pane.Status.ToString())
            + (pane.ExitReason.Length == 0 ? "" : " · " + pane.ExitReason);
        var reading = pane is not null && workbenchResultsReading.Contains(pane.Id);
        var hasScreen = pane?.Card.Applied is not null;
        WorkbenchResultsRefresh.IsEnabled = hasScreen && !reading;
        WorkbenchResultsExport.IsEnabled = hasScreen && !reading;
        var result = pane is null ? null : workbenchResults.GetValueOrDefault(pane.Id);
        WorkbenchResultsStatus.Text = reading ? "正在读取输出，可以继续使用终端或切换会话。" : result?.Status
            ?? (hasScreen ? "点击刷新读取输出；切换会话保留各自的最近结果。" : "终端尚未收到画面。");
        if (displayedWorkbenchResultId != pane?.Id || !ReferenceEquals(displayedWorkbenchResult, result))
        {
            displayedWorkbenchResultId = pane?.Id;displayedWorkbenchResult = result;
            WorkbenchResultsText.Text = result?.Text ?? "";
            WorkbenchResultsText.ScrollToHome();
        }
    }

    private async void WorkbenchResultsRefreshClick(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkbenchResultPane is not { } pane || !embeddedViews.TryGetValue(pane.Id, out var view)
            || view.Card.Applied is null || !workbenchResultsReading.Add(pane.Id)) return;
        workbenchResultsRead = ReadWorkbenchResultAsync(pane, view);
        await workbenchResultsRead;
    }

    private async Task ReadWorkbenchResultAsync(WorkbenchPaneView pane, PaneView view)
    {
        var id = pane.Id;
        RefreshWorkbenchResults();
        try
        {
            var text = await ReadPaneTranscriptAsync(view);
            const int maximumPreview = 200_000;
            var truncated = text.Length > maximumPreview;
            if (truncated)
            {
                var start = text.Length - maximumPreview;
                if (char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start--;
                text = "[仅预览输出末尾，完整内容请导出]\n" + text[start..];
            }
            if (pane.Id == id && workbenchPanes.Contains(pane) && ReferenceEquals(pane.Card, view.Card))
                workbenchResults[id] = new(text, $"读取于 {DateTime.Now:HH:mm:ss}" + (truncated ? " · 已截取末尾预览" : " · 非实时输出"));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (pane.Id == id && workbenchPanes.Contains(pane) && ReferenceEquals(pane.Card, view.Card))
            {
                var previous = workbenchResults.GetValueOrDefault(id);
                workbenchResults[id] = new(previous?.Text ?? "", "读取失败，已保留最近结果：" + error.Message);
            }
        }
        finally { workbenchResultsReading.Remove(id);RefreshWorkbenchResults(); }
    }

    private async void WorkbenchResultsExportClick(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkbenchResultPane is { } pane && !workbenchResultsReading.Contains(pane.Id))
            await GuardAsync(() => SaveTranscriptAsync(pane.Id));
    }

    private void WorkbenchResultsDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled) ArrangeWorkbenchResults();else RememberWorkbenchResultsWidth();
    }
    private void WorkbenchResultsDividerKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) RememberWorkbenchResultsWidth();
    }
    private void WorkbenchResultsDividerDoubleClick(object sender, MouseButtonEventArgs e)
    {
        workbenchResultsLayout = workbenchResultsLayout with { Width = 320 };
        ArrangeWorkbenchResults();SaveWorkbenchResultsLayout();e.Handled = true;
    }
    private void RememberWorkbenchResultsWidth()
    {
        if (!WorkbenchResultsIsWide || !workbenchResultsLayout.Expanded) return;
        workbenchResultsLayout = workbenchResultsLayout with { Width = Math.Clamp(WorkbenchResultsColumn.ActualWidth,
            WorkbenchResultsLayout.MinimumWidth, WorkbenchResultsLayout.MaximumWidth) };
        SaveWorkbenchResultsLayout();
    }
    private async Task LoadWorkbenchResultsLayoutAsync()
    {
        try
        {
            var saved = await Task.Run(workbenchResultsStore.Load);
            if (workbenchResultsChanged) return;
            workbenchResultsLayout = saved;ArrangeWorkbenchResults();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            workbenchResultsPersistenceBlocked = true;
            WorkbenchResultsLayoutNotice.Text = "暂用默认结果布局，原文件已保留：" + error.Message;
            WorkbenchResultsLayoutNotice.Visibility = Visibility.Visible;
        }
    }
    private void SaveWorkbenchResultsLayout()
    {
        workbenchResultsChanged = true;
        workbenchResultsSaved = SaveWorkbenchResultsLayoutAsync(workbenchResultsSaved, workbenchResultsLayout);
    }
    private async Task SaveWorkbenchResultsLayoutAsync(Task previous, WorkbenchResultsLayout state)
    {
        await workbenchResultsReady;await previous;
        if (workbenchResultsPersistenceBlocked) return;
        try { await Task.Run(() => workbenchResultsStore.Save(state));WorkbenchResultsLayoutNotice.Visibility = Visibility.Collapsed; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            WorkbenchResultsLayoutNotice.Text = "结果布局尚未保存，下次调整时重试：" + error.Message;
            WorkbenchResultsLayoutNotice.Visibility = Visibility.Visible;
        }
    }
}
