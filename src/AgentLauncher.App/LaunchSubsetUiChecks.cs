#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunLaunchSubsetUiChecksAsync(Action<string,bool> check)
    {
        await saveTask;await commandCheckTask;
        var previous=config;var previousStatus=status;var previousReadOnly=readOnly;
        var previousTimer=timer.IsEnabled;var previousSample=Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE");
        var previousTaskTimer=taskTimer.IsEnabled;var previousLaunchTask=launchTask;
        var root=Directory.CreateDirectory(Path.Combine(Store.Root,"subset-"+Guid.NewGuid().ToString("N"))).FullName;
        var validDirectory=Directory.CreateDirectory(Path.Combine(root,"valid-project")).FullName;
        var unrelatedDirectory=Directory.CreateDirectory(Path.Combine(root,"unrelated-project")).FullName;
        var output=Path.Combine(root,"child.json");
        var invalid=new Slot{Enabled=true,AgentId="chipdeck",Directory=unrelatedDirectory,Profiles=new(){["chipdeck"]=new(){Executable=Path.Combine(root,"missing-agent.exe")}}};
        var valid=new Slot{Enabled=true,AgentId="chipdeck",Directory=validDirectory,Profiles=new(){["chipdeck"]=new(){Executable=Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Tests.exe"),Arguments=["--echo",output,"subset 中文 argument"]}}};
        timer.Stop();taskTimer.Stop();ResetWorkbenchForChecks();ReviewKillMonitor();
        Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE","1");
        try
        {
            config=new(){EmbeddedTerminal=true,Draft=new(){Slots=[invalid,valid]}};readOnly=false;Render();QueueSave();await saveTask;await commandCheckTask;
            var fullValidation=validationError;var rejected=false;
            try{await CheckFreshCommandsAsync(config.Draft.Copy());}catch(IOException){rejected=true;}
            check("ACC-U07 full launch still rejects an unavailable selected Agent",rejected&&fullValidation.Length>0);
            var subset=config.Draft.Copy();subset.Slots.Single(slot=>slot.Id==invalid.Id).Enabled=false;
            await CheckFreshCommandsAsync(subset);
            check("ACC-U07 fresh subset checks preserve global invalid-project feedback and saved selection",validationError==fullValidation
                && config.Draft.Slots.All(slot=>slot.Enabled)&&Store.Read<Configuration>(configPath)!.Draft.Slots.All(slot=>slot.Enabled));
            var invalidSubset=subset.Copy();invalidSubset.Slots.Single(slot=>slot.Id==valid.Id).Directory=Path.Combine(root,"missing-folder");rejected=false;
            try{await CheckFreshCommandsAsync(invalidSubset);}catch(IOException){rejected=true;}
            check("F04 subset launch still refuses its own missing working directory",rejected);

            launchCancellation=new();SetBusy(true);
            try{launchTask=LaunchPreparedDraftAsync(subset,1);await launchTask;}
            finally{await FinishLaunchAsync();}
            ControlEntry? entry=null;
            var deadline=DateTime.UtcNow.AddSeconds(8);
            while(DateTime.UtcNow<deadline)
            {
                await RefreshAsync();entry=status?.Entries?.SingleOrDefault(item=>item.Plan.SourceSlotId==valid.Id);
                if(entry is not null&&Store.IsTerminal(entry))break;
                await Task.Delay(50);
            }
            check("ACC-U07 subset launch starts its valid project despite an invalid unrelated selection",entry is not null&&Store.IsTerminal(entry)
                &&ReadStoreSettled<Receipt>(Store.ReceiptPath(entry.Plan.Id)) is{Phase:"Finished",ExitCode:0}&&File.Exists(output)
                &&!(status?.Entries??[]).Any(item=>item.Plan.SourceSlotId==invalid.Id));
            using var child=JsonDocument.Parse(File.ReadAllText(output));
            check("ACC-U07 subset launch preserves its directory and structured arguments",PhysicalDirectory.Resolve(child.RootElement.GetProperty("Cwd").GetString()!).Key==PhysicalDirectory.Resolve(validDirectory).Key
                &&child.RootElement.GetProperty("Args").EnumerateArray().Select(value=>value.GetString()).SequenceEqual(["subset 中文 argument"])
                &&config.Draft.Slots.All(slot=>slot.Enabled));
        }
        finally
        {
            await saveTask;await commandCheckTask;
            ResetWorkbenchForChecks();Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE",previousSample);ReviewKillMonitor();
            launchTask=previousLaunchTask;config=previous;status=previousStatus;readOnly=previousReadOnly;ErrorText.Text="";Render();QueueSave();await saveTask;await commandCheckTask;
            if(previousTimer)timer.Start();if(previousTaskTimer)taskTimer.Start();
        }
    }
}
#endif
