using System.Windows;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private readonly Dictionary<Guid,Task> projectStopTasks = [];
    private string? unverifiedExitError;

    private async Task StopAndExitAsync()
    {
        if(closing||closeRequested)return;
        if(!IsVisible&&IsLoaded)RestoreBackground();
        var closeNote=TaskUsability.CloseQueueNotice(queueEnabled?taskBook?.Queue.Count??0:0,busy);
        if(closeNote.Length>0)
        {
#if INTEGRATION_TESTS
            var answer=TestConfirm?.Invoke(closeNote,"结束任务并退出",MessageBoxButton.YesNo)??MessageBox.Show(this,closeNote,"结束任务并退出",MessageBoxButton.YesNo,MessageBoxImage.Question);
#else
            var answer=MessageBox.Show(this,closeNote,"结束任务并退出",MessageBoxButton.YesNo,MessageBoxImage.Question);
#endif
            if(answer!=MessageBoxResult.Yes)return;
        }
        closeRequested=true;var restartTimer=timer.IsEnabled;timer.Stop();var restartMemory=memoryTimer.IsEnabled;memoryTimer.Stop();IsEnabled=false;UpdateLaunch();
        try
        {
            queueEnabled=false;taskTimer.Stop();queueCancellation?.Cancel();
            launchCancellation?.Cancel();
            // Keep the Dispatcher alive until both launch compensation and the explicit stop have settled.
            await GuardAsync(()=>launchTask);await GuardAsync(()=>cancelTask);
            await GuardAsync(()=>quickQueueTask);await GuardAsync(()=>queuePumpTask);
            await commandCheckTask;await saveTask;
            if(saveError!=null&&MessageBox.Show(this,"配置尚未保存："+saveError+"\n仍要退出？","保存失败",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            ProgressText.Text="正在结束全部本机项目及其工具进程，完成后退出…";
            await StopManagedTasksAsync();
            unverifiedExitError=null;
            await GuardAsync(()=>Task.WhenAll(projectStopTasks.Values.ToArray()));
            await DisposeApiHubAsync();
            closing=true;await Dispatcher.InvokeAsync(Close,DispatcherPriority.Background);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            unverifiedExitError=error.Message;
            await GuardAsync(()=>Task.WhenAll(projectStopTasks.Values.ToArray()));
            var prompt="未能确认全部受管任务已退出：\n"+error.Message+"\n\n停止请求与占用记录已保留（未确认退出的目录不会放行冲突新任务）。\n\n是否仍要关闭启动器窗口？";
#if INTEGRATION_TESTS
            var exitAnyway=TestConfirm?.Invoke(prompt,"未能确认全部退出",MessageBoxButton.YesNo)
                ??(backgroundFixtureForChecks||uiChecksStarted?MessageBoxResult.No:MessageBox.Show(this,prompt,"未能确认全部退出",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No));
#else
            var exitAnyway=MessageBox.Show(this,prompt,"未能确认全部退出",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No);
#endif
            if(exitAnyway==MessageBoxResult.Yes)
            {
                await DisposeApiHubAsync();
                closing=true;await Dispatcher.InvokeAsync(Close,DispatcherPriority.Background);
                return;
            }
            ErrorText.Text="退出未完成："+error.Message;
            ProgressText.Text="窗口已保留；可核对运行状态，或在快捷操作/托盘菜单选择「仅关闭窗口（保留占用记录）」。";
        }
        finally
        {
            if(!closing){closeRequested=false;IsEnabled=true;if(restartTimer)timer.Start();if(restartMemory)memoryTimer.Start();RenderTasks();UpdateLaunch();}
        }
    }

    private void CloseWindowKeepingOccupancy()
    {
        if(closing)return;
        queueEnabled=false;timer.Stop();taskTimer.Stop();memoryTimer.Stop();
        queueCancellation?.Cancel();launchCancellation?.Cancel();
        closing=true;Close();
    }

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
