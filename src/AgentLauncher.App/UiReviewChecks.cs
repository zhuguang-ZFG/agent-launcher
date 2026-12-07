#if INTEGRATION_TESTS
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;
public partial class MainWindow
{
    private static MemorySnapshot ReviewSample()=>new(16*ResourcePolicy.GiB,12*ResourcePolicy.GiB,32*ResourcePolicy.GiB,24*ResourcePolicy.GiB,5,DateTimeOffset.UtcNow);
    private static ControlEntry ReviewEntry(string name,string state="Pending")
    {
        var path=Path.Combine(Store.Root,name);
        return new ControlEntry{Plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,name,path,new WorkspaceIdentity(path,"review"),false,new CommandSpec(Path.Combine(Environment.SystemDirectory,"cmd.exe"),[],"exe"),ResourcePolicy.AgentBudget,AgentId:"chipdeck"),State=state,Detail=name};
    }
    private static IEnumerable<T> ReviewFind<T>(DependencyObject root)where T:DependencyObject
    {
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()){if(child is T item)yield return item;foreach(var nested in ReviewFind<T>(child))yield return nested;}
    }
    private static void ReviewRemoveFirstSlot(MainWindow owner)
    {
        owner.NavigateToSlot(owner.config.Draft.Slots[0].Id);
        var host=ReviewFind<MenuButton>(owner.SlotList).First();((Button)host.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.menu.Items.OfType<MenuItem>().Single(item=>(item.Header as string)=="移除").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));host.menu.IsOpen=false;
    }
    private static void ReviewKillMonitor()
    {
        if(!Path.GetFileName(Store.Root).StartsWith("AgentLauncher-tests-",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Monitor cleanup requires an isolated test root.");
        var file=Store.FilePath("monitor-pid.json");var pid=Store.Read<int>(file);if(pid<=0)return;
        try{using var process=Process.GetProcessById(pid);var started=process.StartTime;if(process.HasExited||Store.Read<int>(file)!=pid)return;using var current=Process.GetProcessById(pid);if(current.StartTime!=started||!StringComparer.OrdinalIgnoreCase.Equals(current.MainModule?.FileName,Store.WorkerPath))throw new InvalidOperationException("Fixture monitor identity changed.");current.Kill();current.WaitForExit(5000);}catch(ArgumentException){}
    }
    private async Task RunReviewUiChecksAsync(Action<string,bool> Check)
    {
        // A retained capped attempt cannot be replayed under migrated unlimited authority.
        var retryConfig=config;var retryStatus=status;var retryBook=taskBook;var retryIds=retryableAttempts;var retryError=ErrorText.Text;
        try
        {
            config=new Configuration();taskBook=new TaskBook();
            var capped=ReviewEntry("legacy-capped-retry","Revoked");capped.Mode="practical";capped.Digest=Store.Digest(capped.Plan);
            var unlimited=ReviewEntry("unlimited-retry","Revoked");
            unlimited.Plan=unlimited.Plan with{Budget=0,PlanningBytes=0,ResourceMode=ResourcePolicy.UnlimitedMode,SourceSlotId=Guid.NewGuid()};unlimited.Mode=ResourcePolicy.UnlimitedMode;unlimited.Digest=Store.Digest(unlimited.Plan);
            status=new(true,"retry fixture",[capped,unlimited],ReviewSample());retryableAttempts=[capped.Plan.Id,unlimited.Plan.Id];sessionSignature="";RenderSessions();
            Check("ACC-U14 only matching-policy attempts offer direct retry",ReviewFind<Button>(Sessions).Count(button=>Equals(button.Content,"仅重试此项"))==1
                &&ReviewFind<TextBlock>(Sessions).Any(text=>text.Text==RetryResourceChangedMessage));
            var launchBefore=launchTask;var planBefore=Store.Digest(capped.Plan);
            await RetrySessionAsync(capped.Plan.Id);
            Check("ACC-U14 stale capped retry shows reprepare guidance without launch or history mutation",ErrorText.Text==RetryResourceChangedMessage
                &&ReferenceEquals(launchTask,launchBefore)&&Store.Digest(capped.Plan)==planBefore&&capped.State=="Revoked");
        }
        finally{config=retryConfig;status=retryStatus;taskBook=retryBook;retryableAttempts=retryIds;ErrorText.Text=retryError;sessionSignature="";RenderSessions();}

        // CR08: a failed save keeps the latest draft and an explicit retry must persist it after the lock is gone.
        config=new Configuration();config.Draft.Project=Store.Root;config.Draft.Slots.ForEach(s=>s.Enabled=false);
        config.Draft.Slots[0].Enabled=true;config.Draft.Slots[0].Profiles["chipdeck"]=new(){Executable=Path.Combine(Environment.SystemDirectory,"cmd.exe")};
        Render();await CheckCommandsAsync();await saveTask;
        using(var hold=new FileStream(configPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
        {
            config.Draft.Project=Path.Combine(Store.Root,"review-save-blocked");config.Draft.Revision++;QueueSave();await saveTask;
            Check("CR08 failed save keeps draft and offers explicit retry",saveError!=null&&RetrySaveButton.Visibility==Visibility.Visible&&config.Draft.Project.EndsWith("review-save-blocked"));
        }
        config.Draft.Project=Path.Combine(Store.Root,"review-save-latest");config.Draft.Revision++;QueueSave();await RetrySaveAsync();
        var persisted=Store.Read<Configuration>(configPath);
        Check("CR08 retry persists latest snapshot and clears failure",saveError==null&&RetrySaveButton.Visibility==Visibility.Collapsed&&persisted?.Draft.Project==config.Draft.Project&&SaveStatus.Text.Contains("已保存"));
        readOnly=true;var readOnlyRefused=false;try{await RetrySaveAsync();}catch(IOException){readOnlyRefused=true;}
        Check("CR08 retry never clears read-only protection",readOnlyRefused&&readOnly);readOnly=false;

        // CR07: effective directories are checked before launch; stale results and uncommitted text cannot turn the gate green.
        config=new Configuration();config.Draft.Project=Store.Root;config.Draft.Slots.ForEach(s=>s.Enabled=false);
        config.Draft.Slots[0].Enabled=true;config.Draft.Slots[0].Profiles["chipdeck"]=new(){Executable=Path.Combine(Environment.SystemDirectory,"cmd.exe")};
        Render();await CheckCommandsAsync();
        Check("CR07 valid directory passes preflight",validationError.Length==0);
        var missingDirectory=Path.Combine(Store.Root,"review-missing-"+Guid.NewGuid().ToString("N"));
        config.Draft.Project=missingDirectory;Render();await CheckCommandsAsync();
        Check("CR07 missing effective directory blocks launch",validationError.Length>0&&validationError.Contains("目录")&&!LaunchButton.IsEnabled);
        config.Draft.Project=Store.Root;Render();
        var pendingCheck=CheckCommandsAsync();
        config.Draft.Project=missingDirectory;config.Draft.Revision++;Render();
        config.Draft.Project=Store.Root;config.Draft.Revision++;Render();
        await pendingCheck;await CheckCommandsAsync();
        Check("CR07 stale directory result cannot block newer input",validationError.Length==0&&!commandsChecking);
        ProjectPath.Text="  ";
        Check("CR07 uncommitted project text cannot stay launch-ready",!LaunchButton.IsEnabled&&LaunchHint.Text.Contains("尚未应用"));
        ProjectPath.Text=missingDirectory;ProjectLostFocus(this,new RoutedEventArgs());
        for(var i=0;i<100&&(commandsChecking||commandsRunning);i++)await Task.Delay(50);
        Check("CR07 manual path blur surfaces the directory error",validationError.Length>0&&!LaunchButton.IsEnabled&&config.Draft.Project==missingDirectory);
        config.Draft.Project=Store.Root;Render();await CheckCommandsAsync();QueueSave();await saveTask;
        var healthy=ReviewSample();
        status=new Response(true,"healthy",[],healthy,Epoch:null,AdmissionHardBlockedReason:"资源组句柄丢失，无法证明后代已退出；保留预算，系统重启后可核对释放。");UpdateLaunch();
        Check("CR07 monitor hard admission reason blocks a healthy sample",!LaunchButton.IsEnabled&&LaunchHint.Text.Contains("资源组句柄丢失"));
        var admissionMode=config.Draft.Resource.Mode;
        status=new Response(true,"healthy",[],healthy,Epoch:null,AdmissionBlockedReason:"资源压力尚未连续恢复，稍后重新检查。",AdmissionPressure:true);UpdateLaunch();
        Check("CR07 latched pressure does not block unlimited launch",LaunchButton.IsEnabled&&!LaunchHint.Text.Contains("资源压力"));
        Check("R-reconcile pressure block does not offer release",ReconcileButton.Visibility==Visibility.Collapsed);
        config.Draft.Resource.Mode="conservative";UpdateLaunch();
        Check("CR07 latched pressure blocks a conservative launch",!LaunchButton.IsEnabled&&LaunchHint.Text.Contains("资源压力"));
        config.Draft.Resource.Mode=admissionMode;
        status=new Response(true,"blocked",[],healthy,Epoch:null,AdmissionHardBlockedReason:"资源组句柄丢失，无法证明后代已退出；保留预算，系统重启后可核对释放。",ReconcileOffered:true);UpdateLaunch();
        Check("R-reconcile handle-lost block offers explicit release",ReconcileButton.Visibility==Visibility.Visible&&ReconcileButton.IsEnabled&&!LaunchButton.IsEnabled);
        busy=true;UpdateLaunch();
        Check("R-reconcile release hidden while busy",ReconcileButton.Visibility==Visibility.Collapsed);
        busy=false;
        status=new Response(true,"healthy",[],healthy);UpdateLaunch();
        Check("CR07 healthy admission allows launch",LaunchButton.IsEnabled);
        Check("R-reconcile healthy status hides release",ReconcileButton.Visibility==Visibility.Collapsed);
        await RefreshAsync();

        // Queue a newer draft while the consumer is definitely suspended; every caller waits for that same consumer.
        var releaseCheck=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        commandCheckPause=releaseCheck.Task;
        var firstCheck=CheckCommandsAsync();
        Task queuedCheck;
        try
        {
            config.Edit(d=>d.Project=missingDirectory);Render();queuedCheck=CheckCommandsAsync();
            Check("CR07 in-flight edits share one consuming task",commandsRunning&&!firstCheck.IsCompleted&&ReferenceEquals(firstCheck,queuedCheck));
        }
        finally{releaseCheck.TrySetResult();}
        await queuedCheck;
        Check("CR07 in-flight directory edit is applied before waiters complete",validationError.Contains("目录不可用")&&!commandsChecking&&!commandsRunning&&pendingCommandCheck==null);
        config.Edit(d=>d.Project=Store.Root);Render();await CheckCommandsAsync();
        Check("CR07 a completed consumer accepts a fresh request",validationError.Length==0&&!commandsChecking&&!commandsRunning);

        // CR05: only history is bounded; an older Pending row and its revoke action must stay reachable.
        var active=ReviewEntry("cr05-active");active.Created=DateTimeOffset.UtcNow.AddMinutes(-10);
        var entries=new List<ControlEntry>{active};
        for(var i=0;i<13;i++){var history=ReviewEntry("cr05-history-"+i,"Settled");entries.Add(history);}
        status=new Response(true,"healthy",entries.ToArray(),healthy);RenderSessions();
        var sessionRows=ReviewFind<TextBox>(Sessions).ToArray();
        var activeRows=ReviewFind<TextBox>(ActiveSessions).ToArray();
        Check("CR05 active pending row survives thirteen histories",activeRows.Any(row=>row.Text==active.Plan.Cwd)&&sessionRows.Length==12);
        Check("CR05 active pending revoke survives thirteen histories",ReviewFind<Button>(ActiveSessions).Any(button=>button.Content as string=="撤销未启动项"));
        await RefreshAsync();

        // CR09: undo is model state, not a child of the session tree; multiple removals and capacity refusal stay retryable.
        Configuration ReviewConfig(){var padded=new Configuration();while(padded.Draft.Slots.Count<4)padded.Draft.Slots.Add(new Slot());padded.Draft.Project=Store.Root;return padded;}
        undoRemovals.Clear();config=ReviewConfig();Render();await CheckCommandsAsync();
        var removedFirst=config.Draft.Slots[0].Id;ReviewRemoveFirstSlot(this);
        Check("CR09 removal offers undo",ReviewFind<Button>(Sessions).Any(button=>button.Content as string=="撤销移除"));
        var changed=ReviewEntry("cr09-unrelated","Settled");status=new Response(true,"healthy",[changed],healthy);RenderSessions();
        var undo=ReviewFind<Button>(Sessions).FirstOrDefault(button=>button.Content as string=="撤销移除");
        Check("CR09 undo survives unrelated session render",undo!=null);
        undo!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("CR09 undo restores the removed slot",config.Draft.Slots.Any(slot=>slot.Id==removedFirst));
        await RefreshAsync();
        undoRemovals.Clear();config=ReviewConfig();Render();await CheckCommandsAsync();
        var oldest=config.Draft.Slots[0].Id;ReviewRemoveFirstSlot(this);
        var newest=config.Draft.Slots[0].Id;ReviewRemoveFirstSlot(this);
        var undos=ReviewFind<Button>(Sessions).Where(button=>button.Content as string=="撤销移除").ToArray();
        Check("CR09 multiple removals keep multiple undo actions",undos.Length==2);
        undos[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("CR09 newest undo restores its slot",config.Draft.Slots.Any(slot=>slot.Id==newest));
        var olderUndo=ReviewFind<Button>(Sessions).FirstOrDefault(button=>button.Content as string=="撤销移除");
        Check("CR09 older undo remains after one restore",olderUndo!=null);
        status=new Response(true,"healthy",[changed],healthy);RenderSessions();
        olderUndo=ReviewFind<Button>(Sessions).FirstOrDefault(button=>button.Content as string=="撤销移除");
        Check("CR09 older undo survives another session render",olderUndo!=null);
        olderUndo!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("CR09 older undo restores after session render",config.Draft.Slots.Any(slot=>slot.Id==oldest));
        await RefreshAsync();
        undoRemovals.Clear();config=ReviewConfig();Render();await CheckCommandsAsync();
        var refusedSlot=config.Draft.Slots[0].Id;ReviewRemoveFirstSlot(this);while(config.Draft.Slots.Count<ResourcePolicy.MaxSlots)AddClick(this,new RoutedEventArgs());
        var refusedUndo=ReviewFind<Button>(Sessions).FirstOrDefault(button=>button.Content as string=="撤销移除");
        refusedUndo!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("CR09 capacity refusal keeps undo retryable",config.Draft.Slots.Count==ResourcePolicy.MaxSlots&&config.Draft.Slots.All(slot=>slot.Id!=refusedSlot)&&ProgressText.Text.Contains("无法撤销"));
        status=new Response(true,"healthy",[changed],healthy);RenderSessions();
        Check("CR09 capacity-refused undo survives session render",ReviewFind<Button>(Sessions).Any(button=>button.Content as string=="撤销移除"));
        ReviewRemoveFirstSlot(this);refusedUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("CR09 undo retry restores after freeing capacity",config.Draft.Slots.Any(slot=>slot.Id==refusedSlot));
        await RefreshAsync();

        // Removal undo belongs to the current project/template, including recent-project selection and LastEdited restore.
        undoRemovals.Clear();config=ReviewConfig();Render();await CheckCommandsAsync();
        ReviewRemoveFirstSlot(this);SelectProject(Store.Root);
        Check("CR09 selecting the same project preserves removal undo",undoRemovals.Count==1);
        SelectProject(Path.Combine(Store.Root,"cr09-other-project"));
        Check("CR09 project switch drops stale removal undo",undoRemovals.Count==0&&!ReviewFind<Button>(Sessions).Any(button=>button.Content as string=="撤销移除"));
        ReviewRemoveFirstSlot(this);config.RecentProjects.Add(Store.Root);Render();Recent.SelectedItem=Store.Root;
        await recentProjectTask;
        Check("CR09 recent project switch drops stale removal undo",config.Draft.Project==Store.Root&&undoRemovals.Count==0);
        config.SaveTemplate("cr09-restore");ReviewRemoveFirstSlot(this);Render();
        Templates.SelectedItem=Templates.Items.OfType<ComboBoxItem>().Single(item=>item.Tag as string=="cr09-restore");
        Check("CR09 template restore drops stale removal undo",undoRemovals.Count==0&&!ReviewFind<Button>(Sessions).Any(button=>button.Content as string=="撤销移除"));
        ReviewRemoveFirstSlot(this);
        Templates.SelectedItem=Templates.Items.OfType<ComboBoxItem>().Single(item=>item.Tag is TemplateAction.LastEdited);
        Check("CR09 LastEdited restore drops stale removal undo",undoRemovals.Count==0&&!ReviewFind<Button>(Sessions).Any(button=>button.Content as string=="撤销移除"));
        config=new Configuration();config.Draft.Project=Store.Root;Render();await CheckCommandsAsync();

        // CR03: stop revokes the frozen batch through the monitor and late begin is denied; session revoke stays usable while busy.
        ReviewKillMonitor();Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE","1");await RefreshAsync();
        var node=Commands.FindExe("node.exe")!;
        var cancelItem=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"cr03-cancel",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new CommandSpec(node,["-e","setTimeout(()=>{},4000)"],"exe"),0,PlanningBytes:0,ResourceMode:ResourcePolicy.UnlimitedMode,AgentId:"chipdeck");
        var cancelReserve=await Ipc.ReserveWithCleanupAsync([cancelItem]);
        Check("CR03 cancel reservation admitted ("+cancelReserve.Message+")",cancelReserve.Ok);
        submittedAttempts=[cancelItem.Id];submittedRevision=config.Draft.Revision;launchCancellation=new();
        SetBusy(true);
        Check("CR03 session revoke stays usable while config is busy",Sessions.IsEnabled&&!SlotList.IsEnabled&&CancelButton.IsEnabled);
        CancelClick(this,new RoutedEventArgs());
        var revoked=false;
        for(var i=0;i<60&&!revoked;i++){var probe=await Ipc.SendAsync(new("status",Guid.NewGuid()));revoked=probe.Entries?.Any(entry=>entry.Plan.Id==cancelItem.Id&&entry.State=="Revoked")==true;if(!revoked)await Task.Delay(50);}
        Check("CR03 stop revokes a frozen submitted attempt",revoked&&launchCancellation?.IsCancellationRequested==true);
        var late=await Ipc.SendAsync(new("begin",Guid.NewGuid(),Attempt:cancelItem.Id));
        Check("CR03 late begin is denied after cancel",!late.Ok);
        submittedAttempts=[];submittedRevision=-1;launchCancellation?.Dispose();launchCancellation=null;SetBusy(false);

        var cleanupItem=cancelItem with{Id=Guid.NewGuid(),BatchId=Guid.NewGuid(),Name="cr03-unlock"};
        var cleanupReserve=await Ipc.ReserveWithCleanupAsync([cleanupItem]);
        Check("CR03 cleanup reservation admitted ("+cleanupReserve.Message+")",cleanupReserve.Ok);
        submittedAttempts=[cleanupItem.Id];submittedRevision=config.Draft.Revision;launchCancellation=new();launchCancellation.Cancel();SetBusy(true);
        using(var holder=new NamedPipeClientStream(".",Store.Pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly))
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));await holder.ConnectAsync(deadline.Token);
            var finish=FinishLaunchAsync();
            try
            {
                Check("CR03 config unlocks before a delayed revoke completes",!finish.IsCompleted&&!busy&&ProjectPath.IsEnabled&&SlotList.IsEnabled&&!CancelButton.IsEnabled);
                Check("CR03 delayed cleanup still blocks another launch",launchFinalizing&&!LaunchButton.IsEnabled);
                Check("CR03 config edits are accepted during cleanup",Edit(d=>d.Slots[0].Note="edited while revoke waits"));
                // Even a refresh that clears the pending IDs cannot release the operation's finalization gate.
                submittedAttempts=[];submittedRevision=-1;await CheckCommandsAsync();await saveTask;UpdateLaunch();
                await RetrySessionAsync(cancelItem.Id);LaunchClick(this,new RoutedEventArgs());
                Check("CR03 empty pending list cannot bypass cleanup gate",launchFinalizing&&launchCancellation==null&&!LaunchButton.IsEnabled&&config.Draft.Slots[0].Note=="edited while revoke waits");
            }
            finally{holder.Dispose();await finish;}
        }
        var cleanupStatus=await Ipc.SendAsync(new("status",Guid.NewGuid()));
        Check("CR03 delayed revoke settles before finalization gate opens",!launchFinalizing&&cleanupStatus.Entries?.Single(e=>e.Plan.Id==cleanupItem.Id).State=="Revoked");
        Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE",null);ReviewKillMonitor();await RefreshAsync();
        Check("CR03 monitor healthy after cancel",status is{Ok:true});

        config=new Configuration();config.Draft.Slots.ForEach(slot=>slot.Enabled=false);Render();await CheckCommandsAsync();await saveTask;
    }
}
#endif
