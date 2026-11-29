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

    private async Task RunTaskStopUiChecksAsync(Action<string,bool> check)
    {
        MainWindow Fixture() => new([])
        {
            loading=false,
            config=new(){Draft=new(){Project=Store.Root}},
            status=new(true,"stop lifecycle fixture",[],ReviewSample()),
            resourceRefreshTask=Task.CompletedTask
        };
        var fixture=Fixture();
        var requested=new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=0;
        fixture.stopTasksForChecks=id=>{calls++;requested.TrySetResult(id);return stopped.Task;};
        fixture.Closed+=(_,_)=>closed.TrySetResult();
        try
        {
            var args=new CancelEventArgs();fixture.ClosingWindow(fixture,args);
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("ACC-U11 main window close requests stop-all and waits for completion",args.Cancel&&requested.Task.IsCompleted
                &&requested.Task.Result is null&&fixture.closeRequested&&!fixture.closing&&!closed.Task.IsCompleted&&!fixture.IsEnabled);
            fixture.ClosingWindow(fixture,new CancelEventArgs());
            var revision=fixture.config.Draft.Revision;
            check("ACC-U11 repeated close and edits cannot bypass pending task termination",calls==1
                &&!fixture.Edit(draft=>draft.Project="changed")&&fixture.config.Draft.Revision==revision);
            stopped.TrySetResult();await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 window exits only after task termination completes",fixture.closing&&calls==1);
        }
        finally { stopped.TrySetResult();fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        fixture.stopTasksForChecks=_=>{calls++;return Task.FromException(new IOException("remote stop could not be verified"));};
        try
        {
            fixture.ClosingWindow(fixture,new CancelEventArgs());
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            check("ACC-U11 failed task termination keeps the window usable and reports the reason",calls==1
                &&!fixture.closeRequested&&!fixture.closing&&fixture.IsEnabled&&fixture.ErrorText.Text.Contains("remote stop could not be verified"));
            var retried=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Closed+=(_,_)=>retried.TrySetResult();
            fixture.stopTasksForChecks=_=>{calls++;return Task.CompletedTask;};
            fixture.ClosingWindow(fixture,new CancelEventArgs());await retried.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("ACC-U11 a failed close can be retried after task termination recovers",calls==2&&fixture.closing);
        }
        finally { fixture.closing=true;fixture.Close(); }

        fixture=Fixture();calls=0;
        var first=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"close-first",Store.Root,new(Store.Root,"close-first"),false,
            new("fixture.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"codex");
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
