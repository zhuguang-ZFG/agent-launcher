#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;
public partial class MainWindow
{
    private async Task RunMultipaneChecksAsync(Action<string,bool> check)
    {
        if(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TEST_ROOT") is not { } testRoot||!testRoot.Contains("AgentLauncher-tests-",StringComparison.OrdinalIgnoreCase))throw new IOException("多窗格检查必须使用隔离测试根。");
        await saveTask;await commandCheckTask;
        var originalConfig=config;var originalStatus=status;var originalConfirm=TestConfirm;
        var originalBusy=busy;var originalReadOnly=readOnly;var originalLoading=loading;var originalTimer=timer.IsEnabled;
        var originalAttempts=submittedAttempts;var originalRevision=submittedRevision;var originalError=ErrorText.Text;var originalProgress=ProgressText.Text;
        var originalDefaults=presetSlotDefaults.ToDictionary(p=>p.Key,p=>p.Value.Copy());var originalEdited=presetEditedSlots.ToArray();
        timer.Stop();busy=false;readOnly=false;loading=false;submittedAttempts=[];submittedRevision=-1;presetSlotDefaults.Clear();presetEditedSlots.Clear();
        MemorySnapshot Sample()=>new(32*ResourcePolicy.GiB,28*ResourcePolicy.GiB,64*ResourcePolicy.GiB,60*ResourcePolicy.GiB,5,DateTimeOffset.UtcNow);
        Configuration Fixture()=>new(){EmbeddedTerminal=false,Draft=new(){Project=Store.Root,DirectoryMode="shared"}};
        ControlEntry Entry(string state,int position,string kind="agent")=>new(){Plan=new(Guid.NewGuid(),Guid.NewGuid(),position,"multipane-check",Store.Root,new(Store.Root,"multipane-check"),false,new(Path.Combine(Environment.SystemDirectory,"cmd.exe"),[],"exe"),kind=="git"?ResourcePolicy.GitJobMemoryLimit:ResourcePolicy.DefaultJobMemoryLimit,Kind:kind,AgentId:kind=="git"?null:"codex",PlanningBytes:kind=="git"?ResourcePolicy.DefaultGitPlanningBytes:ResourcePolicy.DefaultPlanningBytes),State=state,Detail=state};
        void Healthy(ControlEntry[]? entries=null)=>status=new(true,"multipane-check",entries??[],Sample(),Epoch:"multipane-check");
        try
        {
            config=Fixture();Healthy();Render();
            var firstFour=config.Draft.Slots.Select(s=>s.Copy()).ToArray();
            ApplyScalePreset(16);
            check("ACC-L01 preset appends enabled slots without changing original slots",config.Draft.Slots.Count==16&&config.Draft.Slots.Select(s=>s.Id).Distinct().Count()==16&&config.Draft.Slots.Skip(4).All(s=>s.Enabled)&&firstFour.Select(s=>JsonSerializer.Serialize(s,Store.Json)).SequenceEqual(config.Draft.Slots.Take(4).Select(s=>JsonSerializer.Serialize(s,Store.Json))));
            config.Edit(d=>{for(var i=0;i<d.Slots.Count;i++){d.Slots[i].Enabled=i is 0 or 7 or 15;d.Slots[i].Profiles[d.Slots[i].AgentId]=new(){Executable=Path.Combine(Environment.SystemDirectory,"cmd.exe"),Arguments=[]};}});
            Healthy([Entry("Pending",1),Entry("Started",2),Entry("Creating",3),Entry("Unknown",4),Entry("Started",0,"git"),Entry("Settled",5)]);Render();
            await commandCheckTask;await saveTask;
            UpdateMultipaneSummary();UpdateLaunch();
            check("ACC-S01 selection summary replaces the retired four-count card",config.Draft.Slots.Count==16&&config.Draft.Slots.Count(s=>s.Enabled)==3&&FindName("ConfiguredCountValue")==null&&FindName("EnabledCountValue")==null&&FindName("ReservedCountValue")==null&&FindName("StartedCountValue")==null&&FindName("CreatedPendingText")==null&&LaunchHint.Text.Contains(StartPageSurface.SelectionLine(3))&&LaunchButton.Content as string==StartPageSurface.LaunchButtonText(SelectedLaunchDraft().Slots.Count(slot=>slot.Enabled),false)&&CountReadySelected()==3);
            status=new(false,"offline",Memory:Sample());UpdateLaunch();
            check("ACC-S01 unavailable status never reports a launchable configuration",!LaunchButton.IsEnabled&&LaunchHint.Text.Contains("正在等待后台检查就绪"));
            Healthy([..Enumerable.Range(1,ResourcePolicy.MaxConcurrentAgents).Select(i=>Entry("Started",i))]);UpdateLaunch();
            check("ACC-U08 concurrency cap refuses launches beyond sixteen active agent panes",!LaunchButton.IsEnabled&&LaunchHint.Text.Contains($"同时运行的 Agent 窗格最多 {ResourcePolicy.MaxConcurrentAgents} 个"));
            Healthy();UpdateLaunch();

            check("ACC-L03 preview stays off the start page",windowMode==MainWindowMode.StartPage&&!PreviewCard.IsVisible&&!Preview.IsVisible);
            foreach(var (n,layout,grid) in new (int,string,(int Columns,int Rows))[]{(2,"horizontal",(2,1)),(3,"vertical",(2,2)),(6,"vertical",(2,3))})
                check($"ACC-L03 preview {n} {layout} renders packed equal columns and rows",WorkbenchLayout.GridFor(n)==grid);
            RenderMultipanePreview([]);check("ACC-L03 zero enabled preview has no pane placeholders",WorkbenchLayout.GridFor(0)==(0,0)&&!FindLogical(Preview).OfType<Border>().Any(pane=>pane.Tag is PaneCell));

            config=Fixture();presetSlotDefaults.Clear();presetEditedSlots.Clear();Healthy();Render();ApplyScalePreset(16);
            Edit(d=>d.Slots[9].Directory=Path.Combine(Store.Root,"keep-edited-directory"));
            Edit(d=>d.Slots[10].Note="keep-edited-note");
            Edit(d=>d.Slots[11].Profiles[d.Slots[11].AgentId]=new(){Executable=Path.Combine(Environment.SystemDirectory,"cmd.exe"),Arguments=["--kept"]});
            Edit(d=>d.Slots[12].Enabled=false);Edit(d=>d.Slots[12].Enabled=true);
            Edit(d=>d.Slots[13].Note="temporary edit");Edit(d=>d.Slots[13].Note="");
            var beforeShrink=config.Draft.Copy();ApplyScalePreset(8);
            check("ACC-L04 shrink preset keeps edited slot",config.Draft.Slots.Count==16&&config.Draft.Slots.Select(s=>s.Id).SequenceEqual(beforeShrink.Slots.Select(s=>s.Id))&&config.Draft.Slots[9].Directory==beforeShrink.Slots[9].Directory&&config.Draft.Slots[9].Enabled&&config.Draft.Slots[10].Note=="keep-edited-note"&&config.Draft.Slots[11].Current.Arguments.SequenceEqual(new[]{"--kept"})&&config.Draft.Slots[12].Enabled&&config.Draft.Slots[13].Enabled&&!config.Draft.Slots[8].Enabled&&!config.Draft.Slots[14].Enabled&&!config.Draft.Slots[15].Enabled&&ProgressText.Text.Contains("第 10 项"));
            var enabledAfterShrink=config.Draft.Slots.Select(s=>s.Enabled).ToArray();ApplyScalePreset(16);
            check("ACC-L04 enlarging existing capacity never silently reenables old slots",config.Draft.Slots.Select(s=>s.Enabled).SequenceEqual(enabledAfterShrink));

            config=Fixture();ApplyScalePreset(8);config.Edit(d=>{for(var i=0;i<d.Slots.Count;i++){var slot=d.Slots[i];slot.AgentId="codex";slot.Directory=Path.Combine(Store.Root,$"slot-{i}");slot.RequiresDirectory=i%2==0;slot.Note=$"note-{i}";slot.CustomName=$"name-{i}";slot.Enabled=i%3==0;slot.Profiles["codex"]=new(){Executable="keep-codex",Arguments=[$"keep-{i}"]};}d.Slots[2].AgentId="claude";d.Slots[2].Profiles["claude"]=new(){Executable="source-cli",Arguments=["--source","argument with spaces"]};});Render();
            var sourceId=config.Draft.Slots[2].Id;var beforeBatch=config.Draft.Copy();ApplyAgentToSlots(sourceId,false);
            bool UnrelatedFieldsKept()=>config.Draft.Slots.Select((slot,index)=>slot.Id==beforeBatch.Slots[index].Id&&slot.Directory==beforeBatch.Slots[index].Directory&&slot.RequiresDirectory==beforeBatch.Slots[index].RequiresDirectory&&slot.Note==beforeBatch.Slots[index].Note&&slot.CustomName==beforeBatch.Slots[index].CustomName&&slot.Enabled==beforeBatch.Slots[index].Enabled&&slot.Profiles["codex"].Arguments.SequenceEqual(beforeBatch.Slots[index].Profiles["codex"].Arguments)).All(value=>value);
            check("ACC-L05 batch apply does not copy directory or note",UnrelatedFieldsKept()&&config.Draft.Slots.Take(2).All(s=>s.AgentId=="codex")&&config.Draft.Slots.Skip(3).All(s=>s.AgentId=="claude"&&s.Current.Executable=="source-cli"&&s.Current.Arguments.SequenceEqual(new[]{"--source","argument with spaces"})));
            var batchSource=config.Draft.Slots[2].Current;var batchTarget=config.Draft.Slots[3].Current;var batchSibling=config.Draft.Slots[4].Current;batchTarget.Arguments[0]="target-only";
            check("ACC-L05 batch profiles and argument arrays are independent",!ReferenceEquals(batchSource,batchTarget)&&!ReferenceEquals(batchTarget.Arguments,batchSibling.Arguments)&&batchSource.Arguments[0]=="--source"&&batchSibling.Arguments[0]=="--source");
            ApplyAgentToSlots(sourceId,true);check("ACC-L05 applying to all includes preceding slots and preserves identity",UnrelatedFieldsKept()&&config.Draft.Slots.All(s=>s.AgentId=="claude"&&s.Current.Arguments.SequenceEqual(new[]{"--source","argument with spaces"})));

            var resourceDialog=new ResourceSettingsWindow(this,new ResourceSettings(),Sample(),false,false);
            check("ACC-U03 resource dialog shows memory observation with only a CPU input",resourceDialog.MemoryStatus.Text=="内存不限额"&&!resourceDialog.CpuPercent.IsReadOnly&&FindLogical(resourceDialog).OfType<TextBox>().Count()==1&&!FindLogical(resourceDialog).OfType<ComboBox>().Any());
            foreach(var invalidCpu in new[]{"NaN","14","101","35.5"})
            {
                resourceDialog.CpuPercent.Text=invalidCpu;
                check("ACC-U03 invalid CPU input is rejected: "+invalidCpu,!resourceDialog.TryApplySettings()&&resourceDialog.Value is null&&resourceDialog.ValidationMessage.Text.Length>0&&resourceDialog.CpuPercent.Text==invalidCpu);
            }
            resourceDialog.CpuPercent.Text="25";
            check("ACC-U03 idle CPU edit preserves unlimited memory and independent ownership",resourceDialog.TryApplySettings()&&resourceDialog.Value is {Mode:ResourcePolicy.UnlimitedMode,CpuRate:2500,Pool:ResourcePolicy.PoolIndependent,PoolMemoryLimit:null} settings&&ResourcePolicy.SnapshotFor(settings,Sample().Total,Sample().CommitLimit) is {JobMemoryLimit:0,PlanningBytes:0,PhysicalFloor:0,CommitFloor:0});
            resourceDialog.Close();
            var unknownMemoryDialog=new ResourceSettingsWindow(this,new ResourceSettings(),MissingResourceSample(),false,false);unknownMemoryDialog.CpuPercent.Text="40";
            check("ACC-U03 missing telemetry does not prevent CPU settings with known idle authority",unknownMemoryDialog.TryApplySettings()&&unknownMemoryDialog.Value is {Mode:ResourcePolicy.UnlimitedMode,CpuRate:4000}&&FindLogical(unknownMemoryDialog).OfType<TextBlock>().Any(text=>text.Text=="当前内存读数暂不可用"));unknownMemoryDialog.Close();
            var legacySettings=new ResourceSettings{Mode="custom",JobMemoryLimit=3*ResourcePolicy.GiB,CpuRate=2500,Pool=ResourcePolicy.PoolShared,PoolMemoryLimit=4*ResourcePolicy.GiB};
            var activeDialog=new ResourceSettingsWindow(this,legacySettings,Sample(),true,false);
            check("ACC-U03 active tasks allow explicit CPU adjustment",!activeDialog.CpuPercent.IsReadOnly&&activeDialog.TryApplySettings()&&activeDialog.Value is {Mode:ResourcePolicy.UnlimitedMode,CpuRate:2500,Pool:ResourcePolicy.PoolIndependent,PoolMemoryLimit:null}&&legacySettings is {Mode:"custom",JobMemoryLimit:3*ResourcePolicy.GiB,Pool:ResourcePolicy.PoolShared});
            activeDialog.CpuPercent.Text="0";
            check("ACC-U03 active CPU cap can be disabled",activeDialog.TryApplySettings()&&activeDialog.Value is {CpuRate:0});activeDialog.Close();
            var readOnlyDialog=new ResourceSettingsWindow(this,new ResourceSettings(),Sample(),false,true);readOnlyDialog.CpuPercent.Text="25";
            check("ACC-U03 read-only resource settings reject save",readOnlyDialog.CpuPercent.IsReadOnly&&!readOnlyDialog.TryApplySettings()&&readOnlyDialog.Value is null);readOnlyDialog.Close();
            var migrationFixture=Fixture();migrationFixture.SchemaVersion=2;migrationFixture.Draft.SchemaVersion=2;migrationFixture.Draft.Resource=legacySettings.Copy();migrationFixture.LastEdited=migrationFixture.Draft.Copy();migrationFixture.Templates["legacy"]=migrationFixture.Draft.Copy();
            var retainedEntry=Entry("Started",1);var retainedBefore=JsonSerializer.Serialize(retainedEntry,Store.Json);
            ConfigurationCompatibility.Accept(migrationFixture);
            config=migrationFixture;Healthy([retainedEntry]);Render();await commandCheckTask;
            var migratedPolicy=ResourcePolicy.SnapshotFor(config.Draft.Resource,Sample().Total,Sample().CommitLimit);
            check("ACC-U03 old editable configuration migrates to unlimited without rewriting retained attempts",config.Draft.SchemaVersion==ConfigurationCompatibility.CurrentSchemaVersion&&config.Draft.Resource.Mode==ResourcePolicy.UnlimitedMode&&config.LastEdited!.Resource.Mode==ResourcePolicy.UnlimitedMode&&config.Templates["legacy"].Resource.Mode==ResourcePolicy.UnlimitedMode&&migratedPolicy is {JobMemoryLimit:0,PlanningBytes:0,CpuRate:2500}&&JsonSerializer.Serialize(retainedEntry,Store.Json)==retainedBefore);
            check("ACC-U03 migrated resource summary distinguishes new unlimited policy from legacy attempt limits",RailResourceText.Text.Contains("内存不限额")&&SlotCostText(config.Draft.Slots[0]).Contains("内存不限额")&&ExitDiagnostics.MemoryText(new JobMemoryEvidence(ResourcePolicy.DefaultJobMemoryLimit,ResourcePolicy.GiB)).Contains("上限"));
            var v1Ledger=new Ledger{SchemaVersion=1,BootId="ui-check"};v1Ledger.Entries.Add(new(){Plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"legacy",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new CommandSpec(Path.Combine(Environment.SystemDirectory,"cmd.exe"),[],"exe"),ResourcePolicy.AgentBudget),State="Settled"});
            check("ACC-S3A08 a version 1 terminal ledger needs no monitor recovery",!LedgerNeedsRecovery(v1Ledger));
            var poolLedger=new Ledger{SchemaVersion=2,BootId="ui-check",Pools=[new(){Id=Guid.NewGuid(),MemoryLimit=4*ResourcePolicy.GiB,PolicyHash="HASH",BatchId=Guid.NewGuid()}]};
            check("ACC-S3A08 retained pools force recovery even without active entries",LedgerNeedsRecovery(poolLedger));
            var futureLedger=new Ledger{SchemaVersion=int.MaxValue,BootId="ui-check"};var futureRejected=false;
            try{LedgerNeedsRecovery(futureLedger);}catch(InvalidDataException){futureRejected=true;}
            check("ACC-S3A08 an unknown ledger version still fails closed",futureRejected);
            var brokenLedger=new Ledger{SchemaVersion=2,BootId="ui-check"};brokenLedger.Entries.Add(new(){Plan=null!});var brokenRejected=false;
            try{LedgerNeedsRecovery(brokenLedger);}catch(Exception error)when(error is InvalidDataException or NullReferenceException){brokenRejected=true;}
            check("ACC-S3A08 a ledger entry without a plan fails closed",brokenRejected);
            config=Fixture();Healthy();Render();var dropped=Enumerable.Repeat(Store.Root,ResourcePolicy.MaxSlots).ToArray();await ApplyDroppedDirectoriesAsync(dropped,null,config.Draft.Revision);
            var expectedDrop=PhysicalDirectory.Resolve(Store.Root).Path;
            check("ACC-L02 sixteen dropped directories are applied atomically",config.Draft.Slots.Count==ResourcePolicy.MaxSlots&&config.Draft.Slots.All(s=>s.Directory==expectedDrop));
            var dropRevision=config.Draft.Revision;var dropSnapshot=JsonSerializer.Serialize(config.Draft,Store.Json);var rejected=false;
            try{await ApplyDroppedDirectoriesAsync([..dropped,Store.Root],null,dropRevision);}catch(IOException){rejected=true;}
            check("ACC-L02 seventeenth dropped directory leaves configuration untouched",rejected&&config.Draft.Revision==dropRevision&&JsonSerializer.Serialize(config.Draft,Store.Json)==dropSnapshot);
            var retiredSlot=config.Draft.Slots[0];retiredSlot.AgentId="hermes";retiredSlot.Enabled=false;Render();
            var retiredRail=railLabels[retiredSlot.Id];
            var retiredToggle=FindLogical(RailSlots).OfType<CheckBox>().Single(toggle=>toggle.Tag is Guid id&&id==retiredSlot.Id);
            check("ACC-R02 retired slots are visibly marked and disabled in the rail",!retiredSlot.Enabled&&!retiredToggle.IsEnabled&&retiredRail.Text.Contains("已移除")&&retiredRail.Text.Contains("不可启动"));
        }
        finally
        {
            await commandCheckTask;await saveTask;
            config=originalConfig;status=originalStatus;TestConfirm=originalConfirm;busy=originalBusy;readOnly=originalReadOnly;loading=originalLoading;submittedAttempts=originalAttempts;submittedRevision=originalRevision;
            presetSlotDefaults.Clear();foreach(var pair in originalDefaults)presetSlotDefaults[pair.Key]=pair.Value;presetEditedSlots.Clear();presetEditedSlots.UnionWith(originalEdited);
            Render();RenderSessionsNow();await commandCheckTask;QueueSave();await saveTask;ErrorText.Text=originalError;ProgressText.Text=originalProgress;if(originalTimer)timer.Start();
        }
    }
}
#endif
