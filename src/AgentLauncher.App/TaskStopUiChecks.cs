#if INTEGRATION_TESTS
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private Func<Guid?,Task>? stopTasksForChecks;
    private bool backgroundFixtureForChecks;
    private Action? showBackgroundIconForChecks;

    private async Task CheckBackgroundAsync(string report)
    {
        Directory.CreateDirectory(Store.Root);
        var checks=new List<string>();
        void Check(string name,bool passed)
        {
            if(!passed){Store.Save(report,new{Passed=false,Checks=checks,Failed=name});throw new IOException("UI regression: "+name);}
            checks.Add(name);
        }
        await RunWorkbenchLifecycleUiChecksAsync(Check);
        await RunTaskStopUiChecksAsync(Check);
        Store.Save(report,new{Passed=true,Checks=checks});
    }

    private async Task RunTaskStopUiChecksAsync(Action<string,bool> check)
    {
        MainWindow Fixture() => new([])
        {
            loading=false,
            backgroundFixtureForChecks=true,
            showBackgroundIconForChecks=()=>{},
            config=new(){Draft=new(){Project=Store.Root}},
            status=new(true,"stop lifecycle fixture",[],ReviewSample()),
            resourceRefreshTask=Task.CompletedTask
        };
        var fixture=Fixture();
        var calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
        var priorConfirm=TestConfirm;TestConfirm=(_,_,_)=>MessageBoxResult.Yes;
        fixture.queueEnabled=true;fixture.busy=true;
        using var preparation=new CancellationTokenSource();fixture.launchCancellation=preparation;
        fixture.timer.Interval=TimeSpan.FromHours(1);fixture.taskTimer.Interval=TimeSpan.FromHours(1);
        fixture.timer.Start();fixture.taskTimer.Start();
        var closedByWindow=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Closed+=(_,_)=>closedByWindow.TrySetResult();
        try
        {
            fixture.Show();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            fixture.Close();
            await closedByWindow.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 ordinary window close requests stop-all and exits only after stop confirmation",fixture.closing&&calls==1
                &&!fixture.queueEnabled&&!fixture.taskTimer.IsEnabled&&!fixture.timer.IsEnabled&&preparation.IsCancellationRequested);
        }
        finally { TestConfirm=priorConfirm;fixture.timer.Stop();fixture.taskTimer.Stop();fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
        fixture.queueEnabled=true;fixture.timer.Interval=TimeSpan.FromHours(1);fixture.taskTimer.Interval=TimeSpan.FromHours(1);
        fixture.timer.Start();fixture.taskTimer.Start();
        try
        {
            fixture.Show();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            fixture.EnterBackground();
            check("ACC-U11 explicit background action keeps task and queue running",!fixture.IsVisible&&calls==0
                &&!fixture.closeRequested&&fixture.queueEnabled&&fixture.taskTimer.IsEnabled&&fixture.backgroundTimer.IsEnabled);
            fixture.RestoreBackground();
            check("ACC-U11 background restore returns to the running queue",fixture.IsVisible&&fixture.IsEnabled
                &&fixture.queueEnabled&&fixture.taskTimer.IsEnabled&&!fixture.backgroundTimer.IsEnabled&&calls==0);
        }
        finally { fixture.timer.Stop();fixture.taskTimer.Stop();fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.showBackgroundIconForChecks=()=>throw new Win32Exception("tray registration unavailable");
        fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
        try
        {
            fixture.Show();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);fixture.EnterBackground();
            var exit=fixture.BuildQuickActions().Single(action=>action.Id=="stop-and-exit");
            check("ACC-U11 tray failure preserves a visible usable window and task",fixture.IsVisible&&fixture.IsEnabled
                &&!fixture.closeRequested&&!fixture.closing&&!fixture.backgroundTimer.IsEnabled&&calls==0
                &&fixture.ErrorText.Text.Contains("tray registration unavailable")&&exit.Enabled&&exit.Title=="结束任务并退出");
            await exit.Run();
            check("ACC-U11 explicit exit remains available when tray registration fails",fixture.closing&&calls==1);
        }
        finally { fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
        fixture.sessionEnding=true;
        try
        {
            var args=new CancelEventArgs();fixture.ClosingWindow(fixture,args);
            check("ACC-U11 session shutdown is not converted to a background or managed stop request",!args.Cancel
                &&!fixture.backgroundTimer.IsEnabled&&!fixture.closeRequested&&calls==0);
        }
        finally { fixture.closing=true;fixture.Close(); }

        fixture=Fixture();
        var requested=new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        calls=0;
        fixture.stopTasksForChecks=id=>{calls++;requested.TrySetResult(id);return stopped.Task;};
        fixture.Closed+=(_,_)=>closed.TrySetResult();
        try
        {
            var exit=fixture.StopAndExitAsync();
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("ACC-U11 explicit exit requests stop-all and waits for completion",!exit.IsCompleted&&requested.Task.IsCompleted
                &&requested.Task.Result is null&&fixture.closeRequested&&!fixture.closing&&!closed.Task.IsCompleted&&!fixture.IsEnabled);
            fixture.ClosingWindow(fixture,new CancelEventArgs());await fixture.StopAndExitAsync();
            var revision=fixture.config.Draft.Revision;
            check("ACC-U11 repeated close and edits cannot bypass pending task termination",calls==1
                &&!fixture.Edit(draft=>draft.Project="changed")&&fixture.config.Draft.Revision==revision);
            stopped.TrySetResult();await exit.WaitAsync(TimeSpan.FromSeconds(3));await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 window exits only after task termination completes",fixture.closing&&calls==1);
        }
        finally { stopped.TrySetResult();fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.FromException(new IOException("local stop could not be verified"));};
        try
        {
            await fixture.StopAndExitAsync();
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("ACC-U11 failed task termination keeps the window usable and reports the reason",calls==1
                &&!fixture.closeRequested&&!fixture.closing&&fixture.IsEnabled&&fixture.ErrorText.Text.Contains("local stop could not be verified"));
            var retried=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Closed+=(_,_)=>retried.TrySetResult();
            fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
            await fixture.StopAndExitAsync();await retried.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 a failed close can be retried after task termination recovers",calls==2&&fixture.closing);
        }
        finally { fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.FromException(new IOException("任务停止未确认：该尝试的资源组句柄丢失"));};
        var confirmedPrompts=new List<string>();
        priorConfirm=TestConfirm;
        TestConfirm=(text,title,_)=>{confirmedPrompts.Add(title+":"+text);return title=="未能确认全部退出"?MessageBoxResult.Yes:MessageBoxResult.No;};
        var forcedClosed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Closed+=(_,_)=>forcedClosed.TrySetResult();
        try
        {
            fixture.Show();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            fixture.Close();
            await forcedClosed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 window close with unverified stop error exits cleanly when operator confirms",calls==1&&fixture.closing
                &&confirmedPrompts.Any(p=>p.StartsWith("未能确认全部退出:",StringComparison.Ordinal)&&p.Contains("资源组句柄丢失")));
        }
        finally { TestConfirm=priorConfirm;fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.FromException(new IOException("任务停止未确认：该尝试的资源组句柄丢失"));};
        priorConfirm=TestConfirm;
        TestConfirm=(_,_,_)=>MessageBoxResult.No;
        var keepLedgerClosed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Closed+=(_,_)=>keepLedgerClosed.TrySetResult();
        try
        {
            fixture.Show();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            var notifier=SessionNotifier.For(fixture);notifier.TestMode=false;
            var toastId=Guid.NewGuid();
            var seedPlan=new LaunchItem(toastId,Guid.NewGuid(),1,"toast-check",Store.Root,new(Store.Root,"toast-check"),true,new("codex",[],"exe"),0,AgentId:"chipdeck");
            notifier.Observe([new(){Plan=seedPlan,Digest=Store.Digest(seedPlan),State="Started",Detail="running"}],true);
            notifier.Observe([new(){Plan=seedPlan,Digest=Store.Digest(seedPlan),State="Settled",ExitCode=0,Detail="退出码 0"}],true);
            fixture.Close();
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            var forceCloseAction=fixture.BuildQuickActions().SingleOrDefault(a=>a.Id=="close-window-keep-ledger");
            check("ACC-U11 declined unverified exit keeps window open and exposes close-keeping-occupancy action",calls==1&&!fixture.closing&&fixture.IsEnabled
                &&forceCloseAction is {Enabled:true,Title:"仅关闭窗口（保留占用记录）"});
            await forceCloseAction!.Run();
            await keepLedgerClosed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var lingeringToasts=Application.Current.Windows.Cast<Window>().Count(w=>w.GetType().Name=="ToastPopup"&&w.IsVisible);
            check("ACC-U11 close-keeping-occupancy exits without replaying stop and dismisses active toasts",calls==1&&fixture.closing&&lingeringToasts==0);
        }
        finally { TestConfirm=priorConfirm;SessionNotifier.For(fixture).Reset();fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        var first=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"close-first",Store.Root,new(Store.Root,"close-first"),false,
            new("fixture.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"chipdeck");
        var second=first with { Id=Guid.NewGuid(),Name="close-second" };
        var paneStopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targets=new List<Guid?>();
        fixture.stopTasksForChecks=id=>{calls++;targets.Add(id);return paneStopped.Task;};
        try
        {
            fixture.EnterWorkbench([first,second]);
            fixture.ApplyWindowMode();
            fixture.ShowManagementSection(fixture.SessionExpander);
            fixture.ReturnToProjectsFromWorkbenchClick(fixture,new RoutedEventArgs());
            check("ACC-U11 navigation retains live views without requesting task termination",calls==0&&fixture.embeddedViews.Count==2);
            fixture.EmbeddedTabs.SelectedItem=fixture.embeddedViews[first.Id].Tab;
            fixture.CloseEmbeddedClick(fixture,new RoutedEventArgs());
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            var pending=fixture.CloseProjectTerminalAsync(first.Id);
            check("ACC-U11 explicit tab close waits for its own task and suppresses duplicate stops",calls==1&&targets.SequenceEqual(new Guid?[]{first.Id})
                &&fixture.embeddedViews.ContainsKey(first.Id)&&fixture.embeddedViews.ContainsKey(second.Id)&&!pending.IsCompleted);
            paneStopped.TrySetResult();await pending;
            check("ACC-U11 confirmed tab close removes only its own view",!fixture.embeddedViews.ContainsKey(first.Id)
                &&fixture.embeddedViews.ContainsKey(second.Id)&&calls==1);

            fixture.stopTasksForChecks=id=>{targets.Add(id);return Task.FromException(new IOException("pane stop failed"));};
            fixture.CloseWorkbenchPane(fixture.workbenchPanes.Single(pane=>pane.Id==second.Id));
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("ACC-U11 failed workbench close keeps its pane and shows the failure",targets.Last()==second.Id
                &&fixture.embeddedViews.ContainsKey(second.Id)&&fixture.workbenchPanes.Any(pane=>pane.Id==second.Id)&&fixture.ErrorText.Text.Contains("pane stop failed"));
            fixture.RemoveEmbedded(second.Id);
            check("ACC-U11 passive view disposal never sends another stop request",targets.Count==2&&fixture.embeddedViews.Count==0);
        }
        finally { paneStopped.TrySetResult();fixture.closing=true;fixture.Close(); }
    }
}
#endif
