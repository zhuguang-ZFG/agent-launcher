#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunLocalOnlyUiChecksAsync(Action<string,bool> check)
    {
        var original=config;var previousStatus=status;var previousLoading=loading;
        var polling=timer.IsEnabled;var memoryPolling=memoryTimer.IsEnabled;
        timer.Stop();memoryTimer.Stop();await commandCheckTask;await saveTask;
        try
        {
            var host=new RemoteHost(Guid.NewGuid(),"保留的旧主机","legacy.invalid",22,"user","agent",["codex"],null);
            var slot=new Slot{Enabled=true,AgentId="codex",RemoteHostId=host.Id,RemoteDirectory="/old/project",Directory=Store.Root};
            slot.Profiles["codex"]=new(){Executable="legacy-remote-command",Arguments=["old-remote-argument"]};
            config=new(){RemoteHosts=[host],Draft=new(){Project=Store.Root,Slots=[slot]}};loading=false;
            var before=JsonSerializer.Serialize(config,Store.Json);
            Render();await CheckCommandsAsync();
            check("R42 legacy remote slot is unavailable without changing configuration",!IsSlotReady(slot)&&SlotChipReason(slot).Contains("本机")&&JsonSerializer.Serialize(config,Store.Json)==before);
            var disabledCopy=slot.Copy();disabledCopy.Enabled=false;
            check("R42 legacy remote slot cannot be selected or queued as a local task",!CreateSlotToggle(disabledCopy,1,true).IsEnabled&&!CanQueueQuickLaunch());
            check("R42 local Agent choices never offer a remote location",ChoicesForSlot(slot).All(choice=>choice.HostId is null)&&!FindLogical(SlotList).OfType<ComboBox>().Any(control=>AutomationProperties.GetName(control).Contains("运行位置")));
            var menu=FindLogical(SlotList).OfType<MenuButton>().Single();
            check("R42 slot menu removes remote maintenance resume and synchronization",!menu.MenuLabels.Any(label=>label.Contains("远程")||label.Contains("同步")));
            check("R42 source badge marks a retained remote configuration unavailable",CreateSourceBadge(slot).Text.Contains("已停用"));
            check("R42 new task profile never inherits remote executable or arguments",ConfiguredTaskProfile("codex") is {Executable:"",Arguments.Length:0});
            var plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"旧远程记录",Store.Root,new(Store.Root,"legacy"),true,new("codex",[],"remote"),0,
                SourceSlotId:slot.Id,AgentId:"codex",RemoteExecution:new(host.Address,22,"user","agent","codex","/old/project",[],null,null));
            var refused=false;
            try{await AuthorizePlansAsync([plan]);}catch(Exception error)when(error is IOException or InvalidDataException){refused=error.Message.Contains("本机");}
            check("R42 central App authorization rejects legacy remote plans",refused);
            refused=false;
            try{await SubmitPanesAsync("",[plan],"vertical");}catch(Exception error)when(error is IOException or InvalidDataException){refused=error.Message.Contains("本机");}
            check("R42 terminal submission refuses remote plans before opening a pane",refused&&!embeddedViews.ContainsKey(plan.Id));
            status=new(true,"legacy history",[new(){Plan=plan,State="Disconnected",Digest=Store.Digest(plan),Detail="历史连接已断开"}]);
            RenderSessionsNow();
            var actions=FindLogical(ActiveSessions).OfType<Button>().Select(AutomationProperties.GetName).ToArray();
            check("R42 remote history stays unknown without remote launch or reattach actions",status.Entries![0].State=="Disconnected"&&FindLogical(ActiveSessions).OfType<TextBlock>().Any(text=>text.Text.Contains("旧远程记录"))&&!actions.Any(name=>name.Contains("重新挂接")||name.Contains("工作 Shell")||name.Contains("重试")));
            check("R42 remote retirement leaves saved host and slot contents intact",JsonSerializer.Serialize(config,Store.Json)==before);
            status=new(true,"legacy capacity",Enumerable.Range(0,6).Select(_=>new ControlEntry{Plan=plan with{Id=Guid.NewGuid()},State="Disconnected"}).ToArray(),new(16*ResourcePolicy.GiB,12*ResourcePolicy.GiB,32*ResourcePolicy.GiB,24*ResourcePolicy.GiB,0,DateTimeOffset.UtcNow));
            check("R42 remote history does not consume local concurrency",ActiveAgentCount()==0&&!ConcurrencyBlocked(ResourcePolicy.MaxConcurrentAgents));
            await RunClaimRetryDisplayChecksAsync(check);
        }
        finally
        {
            await commandCheckTask;config=original;status=previousStatus;loading=previousLoading;Render();RenderSessionsNow();await commandCheckTask;
            if(polling)timer.Start();if(memoryPolling)memoryTimer.Start();
        }
    }
    private async Task RunClaimRetryDisplayChecksAsync(Action<string,bool> check)
    {
        var path=Store.FilePath("control.json");var backup=path+".bak";
        var original=File.Exists(path)?File.ReadAllBytes(path):null;var oldBackup=File.Exists(backup)?File.ReadAllBytes(backup):null;
        var previousBook=taskBook;var previousStatus=status;var previousRetry=retryableAttempts;
        try
        {
            taskBook=new();
            var plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"归档重试门禁",Store.Root,PhysicalDirectory.Workspace(Store.Root),true,
                new("fixture.exe",[],"exe"),0,PlanningBytes:0,ResourceMode:ResourcePolicy.UnlimitedMode,SourceSlotId:Guid.NewGuid(),AgentId:"codex");
            var entry=new ControlEntry{Plan=plan,Digest=Store.Digest(plan),State="Revoked"};
            var ledger=new Ledger{BootId=Store.BootId(),Entries=[entry]};
            status=new(true,"retry fixture",[entry]);Store.Save(path,ledger);
            await RefreshRetryableAttemptsAsync();RenderSessionsNow();
            check("UX12 verified local quick launch displays retry",FindLogical(Sessions).OfType<Button>().Any(button=>AutomationProperties.GetName(button)=="仅重试此项 归档重试门禁"));
            ledger.TaskClaims.Add(new(Guid.NewGuid(),plan.Id));Store.Save(path,ledger);
            await RefreshRetryableAttemptsAsync();RenderSessionsNow();
            check("UX12 restored task snapshot cannot expose retry for a durable claim",!FindLogical(Sessions).OfType<Button>().Any(button=>AutomationProperties.GetName(button)=="仅重试此项 归档重试门禁"));
            File.WriteAllText(path,"{broken");
            await RefreshRetryableAttemptsAsync();RenderSessionsNow();
            check("UX12 unreadable claim authority hides generic retry",!retryableAttempts.Contains(plan.Id));
        }
        finally
        {
            if(original is null)File.Delete(path);else File.WriteAllBytes(path,original);
            if(oldBackup is null)File.Delete(backup);else File.WriteAllBytes(backup,oldBackup);
            taskBook=previousBook;status=previousStatus;retryableAttempts=previousRetry;
        }
    }
}
#endif
