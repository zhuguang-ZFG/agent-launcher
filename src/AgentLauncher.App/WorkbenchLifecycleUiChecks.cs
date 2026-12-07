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
    private async Task RunWorkbenchLifecycleUiChecksAsync(Action<string,bool> check)
    {
        var slot=new Slot{Enabled=true,AgentId="chipdeck",Directory=Store.Root};
        var fixture=new MainWindow([])
        {
            loading=false,
            config=new(){Draft=new(){Project=Store.Root,Slots=[slot]}},
            status=new(true,"fixture",[],ReviewSample()),
            resourceRefreshTask=Task.CompletedTask,
            stopTasksForChecks=_=>Task.CompletedTask
        };
        var preparationEntered=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparationRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorConfirm=TestConfirm;Task? launch=null;var preparationCalls=0;
        fixture.workbenchLaunchPreparationForChecks=ct=>{preparationCalls++;preparationEntered.TrySetResult(ct);return preparationRelease.Task;};
        fixture.Closed+=(_,_)=>closed.TrySetResult();
        try
        {
            launch=fixture.LaunchSlotsOnWorkbenchAsync([slot]);
            if(await Task.WhenAny(preparationEntered.Task,launch).WaitAsync(TimeSpan.FromSeconds(3))==launch)
            {
                await launch;
                throw new IOException("工作台启动夹具在准备前结束："+fixture.ErrorText.Text);
            }
            var token=await preparationEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("R33 workbench additions and restarts own the tracked launch before preparation",ReferenceEquals(launch,fixture.launchTask)
                &&fixture.busy&&fixture.launchCancellation is not null&&!launch.IsCompleted&&token.CanBeCanceled);
            var owner=fixture.launchCancellation;
            await fixture.LaunchSlotsOnWorkbenchAsync([slot]);fixture.LaunchClick(fixture.LaunchButton,new RoutedEventArgs());
            check("R33 workbench launch preparation rejects competing start paths",preparationCalls==1&&ReferenceEquals(owner,fixture.launchCancellation)
                &&ReferenceEquals(launch,fixture.launchTask));
            TestConfirm=(_,_,_)=>MessageBoxResult.Yes;
            var exit=fixture.StopAndExitAsync();
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("R33 explicit exit waits for workbench preparation and requests its cancellation",!exit.IsCompleted&&fixture.closeRequested
                &&token.IsCancellationRequested&&!fixture.closing&&!closed.Task.IsCompleted&&!launch.IsCompleted);
            preparationRelease.TrySetResult();
            var cancelled=false;try{await launch;}catch(OperationCanceledException){cancelled=true;}
            await exit.WaitAsync(TimeSpan.FromSeconds(3));await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("R33 a late workbench preparation result cannot submit after close",cancelled&&fixture.closing
                &&fixture.launchCancellation is null&&!fixture.busy&&!fixture.launchFinalizing&&fixture.submittedAttempts.Length==0);
        }
        finally
        {
            TestConfirm=priorConfirm;fixture.launchCancellation?.Cancel();preparationRelease.TrySetResult();
            if(launch is not null)try{await launch;}catch(OperationCanceledException){}
            if(!closed.Task.IsCompleted){fixture.closing=true;fixture.Close();}
        }
    }
}
#endif
