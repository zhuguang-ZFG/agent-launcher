using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;
public sealed record CommandResult(int Code,string Output,string Error);
public static class ControlledCommand
{
    public static async Task<CommandResult> RunAsync(CommandSpec command,string cwd,CancellationToken ct=default,Action<string>? outputLine=null,ResourceSettings? resource=null,long? draftRevision=null)
    {
        ct.ThrowIfCancellationRequested();
        // Preparation is a new launcher operation even when the eventual Agent has a frozen policy.
        var configurationPath=Store.FilePath("configuration.json");
        var configuration=Store.Read<Configuration>(configurationPath);
        if(configuration==null&&File.Exists(configurationPath+".bak"))throw new IOException("主配置丢失但存在备份，已停止 Git 准备；请先恢复配置。");
        if(configuration!=null)configuration=ConfigurationCompatibility.Accept(configuration);
        var effective=ResourcePolicy.SnapshotFor(configuration?.Draft.Resource??new ResourceSettings(),0,0);
        draftRevision=configuration?.Draft.Revision??0;
        var item=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"Git 准备",cwd,PhysicalDirectory.Workspace(cwd),false,command,effective.GitJobMemoryLimit,"git",PlanningBytes:effective.GitPlanningBytes,ResourceMode:effective.Mode);
        var reserve=await Ipc.ReserveWithCleanupAsync([item],ct,draftRevision:draftRevision,planDigest:ResourcePolicy.PlanDigest([item]));
        if(!reserve.Ok)throw new IOException(reserve.Message);
        Process? process=null;
        try
        {
            var start=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
            start.ArgumentList.Add("run");start.ArgumentList.Add(item.Id.ToString());process=Process.Start(start)??throw new IOException("无法运行受控准备程序。");process.StandardInput.Close();
            using var drain=new CancellationTokenSource();
            var output=outputLine==null?ReadBoundedAsync(process.StandardOutput,drain.Token):ReadLinesAsync(process.StandardOutput,outputLine,drain.Token);var error=ReadBoundedAsync(process.StandardError,drain.Token);
            // Cancellation stops subsequent operations. An in-progress Git write is allowed to finish.
            await process.WaitForExitAsync();
            // A grandchild that inherited these pipes can withhold EOF after the runner exits. The bytes already written are the command result.
            drain.CancelAfter(TimeSpan.FromSeconds(2));var result=new CommandResult(process.ExitCode,await output,await error);
            var after=await Ipc.SendAsync(new("status",Guid.NewGuid()));
            if(after.Entries?.Any(e=>e.Plan.Id==item.Id&&e.State=="Pending")==true)
            {
                // The Runner exited while the reservation is still Pending: begin was rejected and the command never ran. Release the Git reservation instead of returning a fake exit code.
                try{await Ipc.SendAsync(new("revoke",Guid.NewGuid(),Attempt:item.Id));}catch(IOException){}catch(TimeoutException){}
                throw new IOException("准备命令未运行："+(result.Error.Trim().Length>0?result.Error.Trim():"启动授权未领取。"));
            }
            ct.ThrowIfCancellationRequested();return result;
        }
        catch
        {
            // May have reached the Runner. Revoke only Pending; Creating remains under reconciliation.
            try{await Ipc.SendAsync(new("revoke",Guid.NewGuid(),Attempt:item.Id));}catch(IOException){}catch(OperationCanceledException){}
            throw;
        }
        finally{process?.Dispose();}
    }
    private static async Task<string> ReadLinesAsync(StreamReader reader,Action<string> consume,CancellationToken ct)
    {
        var line=new StringBuilder();var buffer=new char[4096];int count;Exception? failure=null;
        try
        {
            while((count=await reader.ReadAsync(buffer.AsMemory(),ct))>0)
            {
                for(var i=0;i<count;i++)
                {
                    if(failure!=null)continue;
                    if(buffer[i]=='\n'){try{consume(line.ToString().TrimEnd('\r'));}catch(Exception e)when(e is not OutOfMemoryException){failure=e;}line.Clear();}
                    else if(line.Length>=8192)failure=new IOException("准备命令输出行超出边界。");else line.Append(buffer[i]);
                }
            }
        }
        catch(Exception e)when(e is OperationCanceledException or ObjectDisposedException || (ct.IsCancellationRequested && e is IOException)){}
        if(failure!=null)throw new IOException("流式准备结果无法解析。",failure);
        if(!ct.IsCancellationRequested&&line.Length>0)consume(line.ToString());return "";
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader,CancellationToken ct)
    {
        var text=new StringBuilder();var buffer=new char[4096];int count;var overflow=false;
        try{while((count=await reader.ReadAsync(buffer.AsMemory(),ct))>0){if(text.Length+count<=1024*1024)text.Append(buffer,0,count);else overflow=true;}}
        catch(Exception e)when(e is OperationCanceledException or ObjectDisposedException || (ct.IsCancellationRequested && e is IOException)){}
        if(overflow)throw new IOException("命令输出超过 1 MiB，已停止采集；实际操作结果需要核对。");return text.ToString();
    }
}
public sealed class PreparationRecord
{
    public int SchemaVersion { get; set; }
    public required string Digest { get; set; }
    public required List<LaunchItem> Original { get; set; }
    public Dictionary<Guid,LaunchItem> Completed { get; set; }=[];
    public Dictionary<string,string> Baselines { get; set; }=[];
}
public sealed class WorkspacePreparer
{
    private readonly string git=Commands.FindExe("git.exe")??"";
    private readonly string? destinationRoot;
    private readonly Func<string,(ulong CapacityBytes,ulong AvailableBytes)> diskSpaceProbe;
    public WorkspacePreparer(string? destinationRoot=null)
    {
        this.destinationRoot=string.IsNullOrWhiteSpace(destinationRoot)?null:destinationRoot;diskSpaceProbe=QueryDiskSpace;
    }
    internal WorkspacePreparer(string? destinationRoot,Func<string,(ulong CapacityBytes,ulong AvailableBytes)> diskSpaceProbe)
    {
        this.destinationRoot=string.IsNullOrWhiteSpace(destinationRoot)?null:destinationRoot;this.diskSpaceProbe=diskSpaceProbe??throw new ArgumentNullException(nameof(diskSpaceProbe));
    }
    internal static (ulong CapacityBytes,ulong AvailableBytes) QueryDiskSpace(string directory)
    {
        if(!Native.GetDiskFreeSpaceEx(directory,out var available,out var capacity,out _))throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),$"无法读取目标目录所在卷的可用空间：{directory}");
        return(capacity,available);
    }
    private static string ExistingDirectory(string path)
    {
        var directory=Path.GetFullPath(path);
        while(!Directory.Exists(directory))directory=Path.GetDirectoryName(directory)??throw new IOException($"无法找到目标目录所在卷：{path}");
        return directory;
    }
    private static string GiBText(decimal bytes)=> (bytes/ResourcePolicy.GiB).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture);
    private static bool StructurallyValid(PreparationRecord record,IReadOnlyList<LaunchItem> expected)
    {
        if(string.IsNullOrWhiteSpace(record.Digest)||record.Original is not {Count:>0}||record.Original.Count!=expected.Count||record.Completed==null||record.Baselines==null)return false;
        for(var i=0;i<record.Original.Count;i++)
        {
            var plan=record.Original[i];var current=expected[i];
            if(!Usable(plan)||plan.Position!=current.Position||plan.Name!=current.Name||plan.Shared!=current.Shared||plan.Kind!=current.Kind||plan.Budget!=current.Budget)return false;
            if(plan.Cwd!=current.Cwd||plan.Workspace!=current.Workspace||plan.BatchId!=record.Original[0].BatchId)return false;
            if((plan.SourceSlotId!=null&&plan.SourceSlotId!=current.SourceSlotId)||(plan.AgentId!=null&&plan.AgentId!=current.AgentId)||plan.PlanningBytes!=current.PlanningBytes||plan.ResourceMode!=current.ResourceMode)return false;
            for(var j=0;j<i;j++)if(record.Original[j].Id==plan.Id)return false;
        }
        foreach(var pair in record.Completed)
        {
            var plan=pair.Value;if(!Usable(plan)||plan.Id!=pair.Key)return false;
            var original=record.Original.Find(p=>p.Id==pair.Key);if(original==null)return false;
            if(plan.Position!=original.Position||plan.BatchId!=original.BatchId||plan.Name!=original.Name||plan.Shared!=original.Shared||plan.Kind!=original.Kind||plan.Budget!=original.Budget)return false;
            if((plan.SourceSlotId!=null&&plan.SourceSlotId!=original.SourceSlotId)||(plan.AgentId!=null&&plan.AgentId!=original.AgentId)||plan.PlanningBytes!=original.PlanningBytes||plan.ResourceMode!=original.ResourceMode)return false;
        }
        foreach(var baseline in record.Baselines)
        {
            if(baseline.Value is not {Length:40 or 64}||!baseline.Value.All(Uri.IsHexDigit))return false;
            if(!record.Original.Exists(p=>p.Workspace.Key==baseline.Key))return false;
        }
        return true;
    }
    private static bool Usable(LaunchItem? plan)
    {
        if(plan==null||plan.Id==Guid.Empty||plan.BatchId==Guid.Empty||plan.Position is <1 or >ResourcePolicy.MaxSlots||!ValidText(plan.Name)||!AbsolutePath(plan.Cwd))return false;
        if(plan.Workspace==null||!AbsolutePath(plan.Workspace.Path)||!ValidText(plan.Workspace.Key)||plan.Command==null)return false;
        // 远程执行：命令是远端 Agent 名（非本地 .exe 路径），不按本地可执行文件规则校验
        if(plan.RemoteExecution is null&&(!AbsolutePath(plan.Command.Executable)||!plan.Command.Executable.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)||plan.Command.Adapter is not ("exe" or "node-shim")||plan.Command.Arguments==null))return false;
        if(plan.RemoteExecution is not null&&(string.IsNullOrWhiteSpace(plan.Command.Executable)||plan.Command.Adapter!="remote"||plan.Command.Arguments==null))return false;
        foreach(var argument in plan.Command.Arguments)if(argument==null||argument.Contains('\0'))return false;
        return true;
    }
    private static bool ValidText(string? value)=>!string.IsNullOrWhiteSpace(value)&&!value.Contains('\0');
    private static bool AbsolutePath(string? value)=>ValidText(value)&&Path.IsPathFullyQualified(value!);
    private static string EffectiveDirectoryMode(Draft draft,Slot slot)=>slot.DirectoryModeOverride??draft.DirectoryMode;
    public async Task<List<LaunchItem>> PrepareAsync(Draft draft,Action<string> progress,Func<string,Task<bool>> confirmHead,CancellationToken ct,IReadOnlyList<WorkspaceIdentity>? activeWorkspaces=null,bool forceIsolated=false,string? expectedWorkspaceKey=null,Configuration? configuration=null)
    {
        var resourceSettings=(draft.Resource??new ResourceSettings()).Copy();
        draft.Validate();
        var customAgents=configuration?.CustomAgents;
        var active=draft.Slots.Where(s=>s.Enabled).ToArray();if(active.Length==0)throw new IOException("先勾选本次启动项。");
        if(active.Any(slot=>slot.RemoteHostId is not null))throw new IOException(ExecutionSupport.LocalOnlyMessage);
        // A single quick-launch input can demand a worktree even when it is the only item for its workspace.
        // Refuse anything else before the preparation lock or any record exists, so it can never fan out to other slots.
        if(forceIsolated&&active.Length!=1)throw new IOException("强制独立目录一次只能准备一个启动项。");
        if(forceIsolated&&EffectiveDirectoryMode(draft,active[0])!="isolated")throw new IOException("强制独立目录只能用于“独立工作目录”模式。");
        if(expectedWorkspaceKey!=null&&active.Length!=1)throw new IOException("核对源工作区身份时一次只能准备一个启动项。");
        Directory.CreateDirectory(Store.Root);
        if(active.Any(s=>s.RequiresDirectory&&string.IsNullOrWhiteSpace(s.Directory)))throw new IOException("通用组合中有需要单独指定的工作目录，请先在对应 Agent 详情中选择文件夹。");
        var batch=Guid.NewGuid();var plans=new List<LaunchItem>();
        // One shared pool per prepared batch: every agent item joins it, Git preparation stays independently billed.
        var effectiveResource=ResourcePolicy.SnapshotFor(resourceSettings,0,0);
        var poolId=effectiveResource.PoolMode==ResourcePolicy.PoolShared?Guid.NewGuid():(Guid?)null;
        foreach(var slot in active)
        {
            ct.ThrowIfCancellationRequested();var cwd=PhysicalDirectory.Resolve(string.IsNullOrWhiteSpace(slot.Directory)?draft.Project:slot.Directory).Path;
            var position=draft.Slots.IndexOf(slot)+1;
            var displayName=!string.IsNullOrWhiteSpace(slot.CustomName)?slot.CustomName:Agents.Get(slot.AgentId,customAgents).Name;
            var slotMode=EffectiveDirectoryMode(draft,slot);
            
            // 远程执行：如果槽位配置了远程主机，生成 RemoteExecution spec，跳过本地资源字段
            RemoteExecutionSpec? remoteSpec=null;
            if(slot.RemoteHostId is { } remoteHostId)
            {
                var remoteHost=configuration?.RemoteHosts.FirstOrDefault(h=>h.Id==remoteHostId);
                if(remoteHost==null)throw new IOException($"远程主机未配置（ID：{remoteHostId}），请先在设置中添加。");
                if(string.IsNullOrWhiteSpace(slot.RemoteDirectory))throw new IOException($"远程槽位「{displayName}」未指定远程工作目录。");
                if(!remoteHost.Supports(slot.AgentId))throw new IOException($"远程主机「{remoteHost.Name}」不支持 Agent「{slot.AgentId}」（可用：{string.Join(", ",remoteHost.AvailableAgents)}）。");
                
                // 远程槽位：不解析本地命令（远程主机上可能没有同名 CLI），只取参数
                // 占位 CommandSpec：Executable=AgentType，Adapter=remote（远程执行分支识别）
                var resolvedCommand=new CommandSpec(slot.AgentId, slot.Current.Arguments, "remote");
                
                // 构造工作区同步配置（如果远程主机启用同步）
                // 三台同权（2026-11-18 产品决定）：同步模式 None 等同于各机互相断开，不构成同权，启动时拒收。
                WorkspaceSyncSpec? workspaceSync=null;
                if(remoteHost.WorkspaceSyncMode==WorkspaceSyncMode.None)
                    throw new IOException($"远程主机「{remoteHost.Name}」的同步模式为 none（不同步）。不同步时远端 agent 只看见远程目录，改动不落回本机，不构成三台同权；请先在远程主机设置中改用 mutagen 或 sshfs。");
                workspaceSync=new WorkspaceSyncSpec(
                    Mode:remoteHost.WorkspaceSyncMode,
                    LocalPath:cwd,  // 本地工作区路径（当前工作目录）
                    RemotePath:slot.RemoteDirectory,  // 远程工作目录（用户工作区，agent 可写）
                    MutagenSessionName:null,  // 自动生成（agent-launcher-<guid>）
                    SshfsMountPoint:null  // 自动分配（Z: 到 D:）
                );
                
                remoteSpec=new RemoteExecutionSpec(
                    Host:remoteHost.Address,
                    SshPort:remoteHost.SshPort,
                    SshUser:remoteHost.SshUser,
                    AgentUser:remoteHost.AgentUser,
                    AgentType:slot.AgentId,
                    RemoteWorkingDirectory:slot.RemoteDirectory,
                    Arguments:resolvedCommand.Arguments,  // 用解析后的参数（profile/preset）
                    MemoryLimitBytes:remoteHost.MemoryLimitMib is { } mib?(long)mib*1024*1024:null,  // 主机级内存上限（MiB→字节）；启动时经 systemd scope 生效
                    SshKeyPath:remoteHost.SshKeyPath,
                    WorkspaceSync:workspaceSync  // 工作区同步配置（如果启用）
                );
                
                // 远程执行：不设置本地资源字段（PlanningBytes/ResourceMode/PoolId），不受本地 Job 限制
                plans.Add(new(Guid.NewGuid(),batch,position,displayName,cwd,PhysicalDirectory.Workspace(cwd),false,resolvedCommand,0,SourceSlotId:slot.Id,AgentId:slot.AgentId,RemoteExecution:remoteSpec));
            }
            else
            {
                // 本地执行：正常设置资源字段
                plans.Add(new(Guid.NewGuid(),batch,position,displayName,cwd,PhysicalDirectory.Workspace(cwd),slotMode=="shared",Commands.Resolve(slot.AgentId,slot.Current,customAgents),effectiveResource.JobMemoryLimit,PlanningBytes:effectiveResource.PlanningBytes,ResourceMode:effectiveResource.Mode,SourceSlotId:slot.Id,AgentId:slot.AgentId,PoolId:poolId));
            }
        }
        foreach(var workspaceGroup in plans.GroupBy(p=>p.Workspace.Key).Where(g=>g.Count()>1))
        {
            var groupModes=workspaceGroup.Select(p=>EffectiveDirectoryMode(draft,draft.Slots[p.Position-1])).Distinct(StringComparer.Ordinal).ToArray();
            if(groupModes.Length>1)throw new IOException("同一项目的多个 Agent 目录方式不一致，请统一选择共用文件夹或独立 worktree。");
        }
        // The enqueue-time source identity can go stale if the project directory is replaced; refuse before any preparation/Git write.
        if(expectedWorkspaceKey!=null&&!StringComparer.Ordinal.Equals(expectedWorkspaceKey,plans[0].Workspace.Key))throw new IOException("源工作区物理身份与进入队列时不一致，已停止准备；请重新确认项目目录。");
        var defaultRoot=Store.FilePath("worktrees");var worktreeRoot=defaultRoot;var nondefaultRoot=false;
        var isolatedGroups=plans.GroupBy(p=>p.Workspace.Key).Where(g=>(g.Count()>1||forceIsolated)&&EffectiveDirectoryMode(draft,draft.Slots[g.First().Position-1])=="isolated").ToArray();
        if(isolatedGroups.Length>0)
        {
            var physicalDefault=Directory.Exists(defaultRoot)?PhysicalDirectory.Resolve(defaultRoot):null;
            worktreeRoot=destinationRoot!=null?PhysicalDirectory.Resolve(destinationRoot).Path:physicalDefault?.Path??Path.Combine(PhysicalDirectory.Resolve(Store.Root).Path,"worktrees");
            nondefaultRoot=destinationRoot!=null&&!StringComparer.OrdinalIgnoreCase.Equals(physicalDefault?.Path??Path.GetFullPath(defaultRoot),worktreeRoot);
            foreach(var group in isolatedGroups)
            {
                var source=group.First().Workspace.Path.TrimEnd(Path.DirectorySeparatorChar);var target=Path.GetFullPath(worktreeRoot).TrimEnd(Path.DirectorySeparatorChar);
                if(target.Equals(source,StringComparison.OrdinalIgnoreCase)||target.StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("独立工作目录必须放在源仓库之外，请在设置中选择其他位置。");
            }
        }
        var remoteByPosition=plans.Where(p=>p.RemoteExecution!=null).ToDictionary(p=>p.Position,p=>p.RemoteExecution!);
        var remoteDirectories=remoteByPosition.Values.Select(r=>(Host:r.Host.ToUpperInvariant(),r.SshPort,
            Path:r.RemoteWorkingDirectory.TrimEnd('/'),Home:r.RemoteWorkingDirectory.StartsWith("~/",StringComparison.Ordinal)?r.AgentUser:""));
        if(draft.DirectoryMode=="isolated"&&remoteDirectories.Distinct().Count()!=remoteByPosition.Count)
            throw new IOException("独立工作目录模式下，同一远程主机上的每项必须指定不同的远程目录。");
        var canonical=draft.Copy();canonical.Revision=0;
        // Only a forced preparation changes identity here; the default false input keeps its historical digest bytes.
        var digest=Convert.ToHexString(SHA256.HashData(forceIsolated
            ?JsonSerializer.SerializeToUtf8Bytes(new{Draft=canonical,WorktreeRoot=(nondefaultRoot?worktreeRoot:defaultRoot).ToUpperInvariant(),ForceIsolated=true},Store.Json)
            :!nondefaultRoot?JsonSerializer.SerializeToUtf8Bytes(canonical,Store.Json):JsonSerializer.SerializeToUtf8Bytes(new{Draft=canonical,WorktreeRoot=worktreeRoot.ToUpperInvariant()},Store.Json)));
        var preparationPath=Store.FilePath("preparations/"+digest+".json");
        using var preparationLock=await PreparationLocks.AcquireAsync(plans.Select(plan=>plan.Workspace),digest,ct);
        var record=Store.Read<PreparationRecord>(preparationPath);List<LaunchItem>? effective=null;
        if(record!=null)
        {
            if(record.SchemaVersion is <0 or >1)throw new IOException($"准备记录版本不支持，未改写文件：{preparationPath}");
            if(record.Digest!=digest)throw new IOException("准备记录摘要不符，禁止重放。");
            if(!StructurallyValid(record,plans))throw new IOException($"准备记录损坏，禁止重放：{preparationPath}");
            // Reject batch target collisions and changed prepared-directory identities before the repair/baseline/completed writes below.
            EnsureBatchTargetsDistinct(draft,plans,record.Original[0].BatchId,worktreeRoot,activeWorkspaces,forceIsolated);
            EnsureExistingTargetsStable(draft,record,worktreeRoot,record.Original[0].BatchId,forceIsolated);
            var repaired=false;
            // The draft digest still matches, so slot order is authoritative; keep worktree mapping but re-resolve commands so shim/entry updates are honored.
            for(var i=0;i<record.Original.Count;i++)
            {
                var plan=record.Original[i];var slot=draft.Slots[plan.Position-1];
                // 远程计划：命令来自远端 Agent 名与参数，不做本地命令解析（本机可能没有该 CLI）
                var fresh=plan.RemoteExecution is null?Commands.Resolve(slot.AgentId,slot.Current,customAgents):new CommandSpec(slot.AgentId,slot.Current.Arguments,"remote");
                if(plan.Command.Executable!=fresh.Executable||!plan.Command.Arguments.SequenceEqual(fresh.Arguments)||plan.Command.Adapter!=fresh.Adapter||plan.SourceSlotId!=slot.Id||plan.AgentId!=slot.AgentId){record.Original[i]=plan with{Command=fresh,SourceSlotId=slot.Id,AgentId=slot.AgentId};repaired=true;}
            }
            foreach(var id in record.Completed.Keys.ToArray()){var mapped=record.Original.Single(p=>p.Id==id);var completed=record.Completed[id];if(completed.Command.Executable!=mapped.Command.Executable||!completed.Command.Arguments.SequenceEqual(mapped.Command.Arguments)||completed.Command.Adapter!=mapped.Command.Adapter||completed.SourceSlotId!=mapped.SourceSlotId||completed.AgentId!=mapped.AgentId){record.Completed[id]=completed with{Command=mapped.Command,SourceSlotId=mapped.SourceSlotId,AgentId=mapped.AgentId};repaired=true;}}
            if(record.SchemaVersion!=1||repaired){record.SchemaVersion=1;Store.Save(preparationPath,record);}
            effective=record.Original.Select(p=>record.Completed.GetValueOrDefault(p.Id)??p).ToList();
        }
        if(record==null){EnsureBatchTargetsDistinct(draft,plans,batch,worktreeRoot,activeWorkspaces,forceIsolated);record=new(){SchemaVersion=1,Digest=digest,Original=plans};Store.Save(preparationPath,record);}
        plans=effective??record.Original.ToList();batch=record.Original[0].BatchId;
        foreach(var group in record.Original.GroupBy(p=>p.Workspace.Key).Where(g=>g.Count()>1||forceIsolated).ToArray())
        {
            var groupMode=EffectiveDirectoryMode(draft,draft.Slots[group.First().Position-1]);
            if(groupMode=="shared")continue;
            if(groupMode=="prepared")throw new IOException("已有目录必须分别指向不同工作目录，请在各项参数中设置目录。");
            if(git.Length==0)throw new IOException("未找到 Git，不能创建独立工作目录。");
            var root=group.First().Workspace.Path;
            if(!Directory.Exists(Path.Combine(root,".git"))&&!File.Exists(Path.Combine(root,".git")))throw new IOException(forceIsolated?"强制独立目录需要 Git 仓库，或改用共享目录。":"同目录多 Agent 需要 Git worktree，或明确选择共享目录。");
            var oid=(await Git(root,["rev-parse","--verify","HEAD"],ct)).Trim();
            if(oid.Length is not (40 or 64)||!oid.All(Uri.IsHexDigit))throw new IOException("仓库没有有效基线提交。");
            if(record.Baselines.TryGetValue(group.Key,out var fixedOid))oid=fixedOid;
            else{record.Baselines[group.Key]=oid;Store.Save(preparationPath,record);}
            if((await Git(root,["ls-tree",oid,".gitmodules"],ct)).Length>0)throw new IOException("首版不自动准备含子模块的仓库，请先自行准备独立目录。");
            var sparse=await ControlledCommand.RunAsync(new(git,["config","--bool","core.sparseCheckout"],"exe"),root,ct);
            if(sparse.Code is not (0 or 1)||sparse.Output.Trim()=="true")throw new IOException("稀疏检出尚未验证，请使用已准备目录。");
            var dirty=(await Git(root,["status","--porcelain","--untracked-files=normal"],ct)).Length>0;
            if(dirty&&!await confirmHead($"原项目有未提交修改。独立目录只包含已提交版本 {oid[..8]}，不复制未提交文件、依赖或 .env。继续使用这个版本？"))throw new OperationCanceledException("已取消目录准备。");
            ulong estimated=0;
            var sizeResult=await ControlledCommand.RunAsync(new(git,["ls-tree","-r","--format=%(objectsize)",oid],"exe"),root,ct,line=>{if(ulong.TryParse(line,out var bytes))estimated=checked(estimated+bytes);else if(line!="-")throw new IOException("Git 文件大小格式无效。");});
            if(sizeResult.Code!=0)throw new IOException("无法估算检出大小："+sizeResult.Error);
            foreach(var plan in group)
            {
                ct.ThrowIfCancellationRequested();var target=Path.Combine(worktreeRoot,batch.ToString("N"),"agent-"+plan.Position);
                var branch=$"launcher/{batch:N}/{plan.Position}";
                var workspacePath=Store.FilePath($"workspaces/{plan.Id:N}.json");
                var known=File.Exists(workspacePath);var targetExists=Directory.Exists(target);var completed=record.Completed.GetValueOrDefault(plan.Id);
                // Never adopt a replacement directory: compare the stored physical identity before any intent/completed/progress/record write.
                EnsureTargetAdoptable(workspacePath,root,target,branch,oid,completed);
                if(!targetExists)
                {
                    var checkPath=ExistingDirectory(worktreeRoot);var space=diskSpaceProbe(checkPath);
                    var reserve=Math.Max(2*ResourcePolicy.GiB,space.CapacityBytes/20);
                    if(space.AvailableBytes<reserve||space.AvailableBytes-reserve<estimated)
                    {
                        var shortfall=(decimal)reserve+estimated-space.AvailableBytes;
                        throw new IOException($"目标目录「{target}」所在卷空间不足，已停止新建 worktree。当前可用 {GiBText(space.AvailableBytes)} GiB，当前账户可用容量 {GiBText(space.CapacityBytes)} GiB，需保留 {GiBText(reserve)} GiB，估算检出 {GiBText(estimated)} GiB，至少还需释放 {GiBText(shortfall)} GiB。");
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if(!known&&!targetExists)Store.Save(workspacePath,new{State="Intent",Root=root,Target=target,Branch=branch,Oid=oid});
                progress($"正在准备/核对第 {plan.Position} 项独立目录 · {oid[..8]}。取消只停止后续步骤，已创建目录保留。");
                if(!targetExists)
                {
                    // Git exports <target>/.git to its checkout child; avoid its absolute GIT_DIR length limit when the same target has a shorter relative spelling.
                    var gitTarget=Path.GetRelativePath(root,target);if(gitTarget.Length>target.Length)gitTarget=target;
                    await Git(root,["worktree","add","-b",branch,gitTarget,oid],ct);
                }
                var actual=(await Git(target,["rev-parse","HEAD"],ct)).Trim();if(actual!=oid)throw new IOException("已有准备目录基线已变化，请改用“使用已准备目录”。");
                var actualBranch=(await Git(target,["symbolic-ref","--short","HEAD"],ct)).Trim();if(actualBranch!=branch)throw new IOException("已有目录分支不匹配，禁止复用。");
                // Same OID/branch is not proof of identity: a separate clone can satisfy both, so validate the repository and worktree registry.
                if(targetExists)await EnsureLinkedWorktreeAsync(root,target,branch,oid,ct);
                var relative=Path.GetRelativePath(root,plan.Cwd);var mapped=relative=="."?target:Path.Combine(target,relative);
                if(!Directory.Exists(mapped))throw new IOException("基线不包含原子目录；已准备目录保留，请选择仓库根目录重试。");
                if(completed!=null)EnsureCompletedCwdIdentity(completed,mapped);
                var replacement=plan with{Cwd=PhysicalDirectory.Resolve(mapped).Path,Workspace=PhysicalDirectory.Workspace(mapped)};
                plans[plans.FindIndex(p=>p.Id==plan.Id)]=replacement;record.Completed[plan.Id]=replacement;Store.Save(preparationPath,record);
                Store.Save(Store.FilePath($"workspaces/{plan.Id:N}.json"),new{State="Prepared",Root=root,Target=target,Branch=branch,Oid=oid});
            }
        }
        // Prepared directories are reusable; launch authorization IDs are always fresh.
        var launchBatch=Guid.NewGuid();
        // Launch authorization IDs are always fresh; a shared pool belongs to exactly one launch batch.
        var launchPool=effectiveResource.PoolMode==ResourcePolicy.PoolShared?Guid.NewGuid():(Guid?)null;
        // Only worktrees are reusable. Bind the current host and the actual prepared checkout for every launch.
        return plans.Select(p=>
        {
            var remote=remoteByPosition.GetValueOrDefault(p.Position);
            if(remote?.WorkspaceSync is {} sync)remote=remote with{WorkspaceSync=sync with{LocalPath=p.Cwd}};
            return p with{Id=Guid.NewGuid(),BatchId=launchBatch,RemoteExecution=remote,PoolId=remote is null&&p.Kind!="git"?launchPool:null};
        }).ToList();

    }
    private static void EnsureBatchTargetsDistinct(Draft draft,IReadOnlyList<LaunchItem> plans,Guid batch,string worktreeRoot,IReadOnlyList<WorkspaceIdentity>? activeWorkspaces,bool forceIsolated=false)
    {
        var isolated=plans.GroupBy(p=>p.Workspace.Key)
            .Where(g=>(g.Count()>1||forceIsolated)&&EffectiveDirectoryMode(draft,draft.Slots[g.First().Position-1])=="isolated")
            .SelectMany(g=>g).Select(p=>p.Id).ToHashSet();
        // Direct slots never write a worktree, so only isolated targets can mutate disk before the monitor's reserve check.
        if(isolated.Count==0)return;
        // Compare the eventual prepared workspace (actual worktree target), never the destination root: a direct sibling under that root may be valid.
        var eventual=new Dictionary<Guid,string>();
        foreach(var plan in plans)
        {
            var path=isolated.Contains(plan.Id)?Path.Combine(worktreeRoot,batch.ToString("N"),"agent-"+plan.Position):plan.Workspace.Path;
            eventual[plan.Id]=Directory.Exists(path)?PhysicalDirectory.Resolve(path).Path:Path.GetFullPath(path);
        }
        foreach(var plan in plans)
        {
            if(!isolated.Contains(plan.Id))continue;
            foreach(var other in plans)
            {
                if(other.Id==plan.Id)continue;
                if(!SameOrWithin(eventual[plan.Id],eventual[other.Id])&&!SameOrWithin(eventual[other.Id],eventual[plan.Id]))continue;
                if(plan.Shared&&other.Shared)continue;
                throw new IOException("独立工作目录目标与同批其他工作目录重叠，已停止；请调整目录模式或位置。");
            }
            // A target written now must not land inside (or contain) a workspace that is already active. The monitor refuses
            // that batch at reserve time, which is after the worktree, branch and preparation record exist; check it here first.
            foreach(var active in activeWorkspaces??[])
            {
                if(!SameOrWithin(eventual[plan.Id],active.Path)&&!SameOrWithin(active.Path,eventual[plan.Id]))continue;
                throw new IOException("独立工作目录目标与正在运行的会话工作目录重叠，已停止；请先结束该会话或更换存放位置。");
            }
        }
    }
    private static void EnsureExistingTargetsStable(Draft draft,PreparationRecord record,string worktreeRoot,Guid batch,bool forceIsolated=false)
    {
        foreach(var group in record.Original.GroupBy(p=>p.Workspace.Key).Where(g=>(g.Count()>1||forceIsolated)&&EffectiveDirectoryMode(draft,draft.Slots[g.First().Position-1])=="isolated"))
        {
            var root=group.First().Workspace.Path;var baseline=record.Baselines.GetValueOrDefault(group.Key);
            foreach(var plan in group)
            {
                EnsureTargetAdoptable(Store.FilePath($"workspaces/{plan.Id:N}.json"),root,Path.Combine(worktreeRoot,batch.ToString("N"),"agent-"+plan.Position),$"launcher/{batch:N}/{plan.Position}",baseline,record.Completed.GetValueOrDefault(plan.Id));
            }
        }
    }
    private static void EnsureTargetAdoptable(string workspacePath,string root,string target,string branch,string? oid,LaunchItem? completed)
    {
        var known=File.Exists(workspacePath);var targetExists=Directory.Exists(target);
        if(targetExists&&known)ValidateIntentRecord(workspacePath,root,target,branch,oid);
        if(!targetExists&&known)throw new IOException("上次准备已中断且目录未找到。请核对工作目录记录；不会自动重复创建或删除分支。");
        if(!targetExists&&completed!=null)throw new IOException("已准备目录缺失，禁止自动重放；请核对工作目录记录。");
        if(targetExists&&completed!=null)EnsureCompletedTargetIdentity(completed,target);
        else if(targetExists&&!known)throw new IOException("目标目录已存在但没有准备意图记录，禁止复用或删除。");
    }
    private static void ValidateIntentRecord(string path,string root,string target,string branch,string? oid)
    {
        Dictionary<string,JsonElement>? state;
        try{state=Store.Read<Dictionary<string,JsonElement>>(path);}catch(Exception e)when(e is JsonException or InvalidDataException){throw new IOException($"工作目录意图记录无法解析，禁止重放：{path}",e);}
        if(state==null
          ||!state.TryGetValue("State",out var stateValue)||stateValue.ValueKind!=JsonValueKind.String||stateValue.GetString() is not ("Intent" or "Prepared")
          ||!state.TryGetValue("Root",out var rootValue)||rootValue.ValueKind!=JsonValueKind.String
          ||!state.TryGetValue("Target",out var targetValue)||targetValue.ValueKind!=JsonValueKind.String
          ||!state.TryGetValue("Branch",out var branchValue)||branchValue.ValueKind!=JsonValueKind.String
          ||!state.TryGetValue("Oid",out var oidValue)||oidValue.ValueKind!=JsonValueKind.String
          ||branchValue.GetString()!=branch||(oid!=null&&oidValue.GetString()!=oid)
          ||!SamePhysicalDirectory(rootValue.GetString()!,root)||!SamePhysicalDirectory(targetValue.GetString()!,target))
            throw new IOException($"工作目录意图记录与当前目标不一致，禁止重放：{path}");
    }
    private static void EnsureCompletedTargetIdentity(LaunchItem completed,string target)
    {
        var live=PhysicalDirectory.Resolve(target);
        if(!StringComparer.Ordinal.Equals(completed.Workspace.Key,live.Key)||!StringComparer.OrdinalIgnoreCase.Equals(completed.Workspace.Path,live.Path))
            throw new IOException("已准备目录物理身份与准备记录不一致，禁止覆盖记录。请恢复原目录，或改用“使用已准备目录”。");
    }
    private static void EnsureCompletedCwdIdentity(LaunchItem completed,string mapped)
    {
        var live=PhysicalDirectory.Resolve(mapped).Path;
        if(!StringComparer.OrdinalIgnoreCase.Equals(completed.Cwd,live))throw new IOException("准备记录中的工作目录与当前准备目录不一致，禁止覆盖记录。");
    }
    private async Task EnsureLinkedWorktreeAsync(string root,string target,string branch,string oid,CancellationToken ct)
    {
        var rootCommon=await GitCommonDirectoryAsync(root,ct);var targetCommon=await GitCommonDirectoryAsync(target,ct);
        if(rootCommon!=targetCommon)throw new IOException("已准备目录不是该仓库登记的 Git 工作树，禁止复用或覆盖准备记录。");
        if(!WorktreeListed(await Git(root,["worktree","list","--porcelain"],ct),target,branch,oid))throw new IOException("已准备目录未登记在该仓库的 Git 工作树列表中，禁止复用或覆盖准备记录。");
    }
    private async Task<string> GitCommonDirectoryAsync(string cwd,CancellationToken ct)
    {
        var raw=(await Git(cwd,["rev-parse","--git-common-dir"],ct)).Trim();
        if(raw.Length==0)throw new IOException("无法解析 Git 公共目录。");
        string full;try{full=Path.GetFullPath(raw.Replace('/',Path.DirectorySeparatorChar),Path.GetFullPath(cwd));}catch(Exception e)when(e is ArgumentException or NotSupportedException or PathTooLongException){throw new IOException("Git 公共目录路径无效。",e);}
        if(!Directory.Exists(full))throw new IOException($"Git 公共目录不可用：{full}");
        return PhysicalDirectory.Resolve(full).Key;
    }
    private static bool WorktreeListed(string output,string target,string branch,string oid)
    {
        string? path=null,head=null,refName=null;
        foreach(var raw in output.Split('\n'))
        {
            var line=raw.TrimEnd('\r');
            if(line.Length==0)
            {
                if(path!=null&&head==oid&&refName=="refs/heads/"+branch&&SamePath(path,target))return true;
                path=null;head=null;refName=null;continue;
            }
            if(line.StartsWith("worktree ",StringComparison.Ordinal))path=line[9..];
            else if(line.StartsWith("HEAD ",StringComparison.Ordinal))head=line[5..];
            else if(line.StartsWith("branch ",StringComparison.Ordinal))refName=line[7..];
        }
        return path!=null&&head==oid&&refName=="refs/heads/"+branch&&SamePath(path,target);
    }
    private static bool SamePath(string left,string right)
    {
        try
        {
            var a=Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Replace('/',Path.DirectorySeparatorChar)));var b=Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Replace('/',Path.DirectorySeparatorChar)));
            if(StringComparer.OrdinalIgnoreCase.Equals(a,b))return true;
            if(Directory.Exists(a)&&Directory.Exists(b))return PhysicalDirectory.Resolve(a).Key==PhysicalDirectory.Resolve(b).Key;
        }
        catch(Exception e)when(e is not OutOfMemoryException){}
        return false;
    }
    private static bool SamePhysicalDirectory(string left,string right)
    {
        try{return Directory.Exists(left)&&Directory.Exists(right)&&PhysicalDirectory.Resolve(left).Key==PhysicalDirectory.Resolve(right).Key;}
        catch(Exception e)when(e is not OutOfMemoryException){return false;}
    }
    private static bool SameOrWithin(string path,string root)
    {
        var candidate=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));var parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prefix=parent.EndsWith(Path.DirectorySeparatorChar)?parent:parent+Path.DirectorySeparatorChar;
        return StringComparer.OrdinalIgnoreCase.Equals(candidate,parent)||candidate.StartsWith(prefix,StringComparison.OrdinalIgnoreCase);
    }
    private async Task<string> Git(string cwd,string[] args,CancellationToken ct)
    {
        var result=await ControlledCommand.RunAsync(new(git,args,"exe"),cwd,ct);
        if(result.Code!=0)throw new IOException($"Git 准备失败（{result.Code}）：{result.Error.Trim()}");return result.Output;
    }
}
