using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private readonly Dictionary<Guid,Task> projectStopTasks = [];

    private Task StopManagedTasksAsync(Guid? attemptId = null)
    {
#if INTEGRATION_TESTS
        if (stopTasksForChecks is { } stop) return stop(attemptId);
#endif
        return ManagedTaskStop.StopAsync(attemptId);
    }

    private Task CloseProjectTerminalAsync(Guid id)
    {
        if (projectStopTasks.TryGetValue(id, out var pending)) return pending;
        if (closeRequested || closing || !embeddedViews.ContainsKey(id)) return Task.CompletedTask;
        return projectStopTasks[id] = CloseProjectTerminalCoreAsync(id);
    }

    private async Task CloseProjectTerminalCoreAsync(Guid id)
    {
        // Publish the in-flight task before any synchronous stop completion can remove it.
        await Task.Yield();
        try
        {
            ProgressText.Text = "正在结束此项目及其工具进程…";
            await StopManagedTasksAsync(id);
            RemoveEmbedded(id);
            RelayoutWorkbench();UpdateWorkbenchChrome();
            if (!closeRequested)
            {
                ProgressText.Text = "此项目已结束，项目文件和历史记录保留。";
                await RefreshAsync();
            }
        }
        finally { projectStopTasks.Remove(id); }
    }
}
