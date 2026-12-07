using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;
public static class Store
{
    // Private Host bootstrap must select and verify the root before any Store initializer runs.
    static Store() { }
    public static readonly JsonSerializerOptions Json = new() { WriteIndented=false, Converters={new JsonStringEnumConverter()} };
#if INTEGRATION_TESTS
    public static string Root { get; } = LegacyAdmissionBootstrap.SelectedRoot ?? Path.GetFullPath(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TEST_ROOT") is { Length:>0 } test ? test : File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"test-root.txt")).Trim());
#else
    public static string Root { get; } = LegacyAdmissionBootstrap.SelectedRoot ?? ApplicationDataDirectory.Resolve(Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName));
#endif
    public static string Scope { get; }=ApplicationDataDirectory.IpcScope(WindowsIdentity.GetCurrent().User!.Value,Root);
    public static string Pipe => "AgentLauncher-"+Scope;
    public static string RootJob => @"Local\AgentLauncher-"+Scope+"-cpu";
    public static string JobName(Guid id)=>@"Local\AgentLauncher-"+Scope+"-"+id.ToString("N");
    public static string AttemptLock(Guid id)=>JobName(id)+"-lock";
    public static string PoolName(Guid id)=>@"Local\AgentLauncher-"+Scope+"-pool-"+id.ToString("N");
    public static string ReceiptPath(Guid id)=>Path.Combine(Root,"attempts",id.ToString("N"),"receipt.json");
    public static string OperatorReleasePath(Guid id)=>Path.Combine(Root,"attempts",id.ToString("N"),"operator-release.json");
    public static string OperatorReattachPath(Guid id)=>Path.Combine(Root,"attempts",id.ToString("N"),"operator-reattach.json");
    public static string SyncSessionPath(Guid id)=>Path.Combine(Root,"attempts",id.ToString("N"),"sync-session.json");
    public static string SyncFinalPath(Guid id)=>Path.Combine(Root,"attempts",id.ToString("N"),"sync-final.json");
    public static string WorkerPath=>Path.Combine(AppContext.BaseDirectory,"AgentLauncher.Worker.exe");
    public static string FilePath(string name)=>Path.Combine(Root,name);
    public static void Save<T>(string path,T data) => WithFileLock(path,()=>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)) {JsonSerializer.Serialize(stream,data,Json);stream.Flush(true);}
            RetrySharing(()=>{if(File.Exists(path))File.Replace(temp,path,path+".bak");else File.Move(temp,path);return true;});
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        return true;
    });
    public static T? Read<T>(string path) => WithFileLock(path,()=>
    {
        try{return RetrySharing(()=>
        {
            // Writers only publish closed temp files; allow rename/metadata write access during ReplaceFile.
            using var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(stream.Length>8*1024*1024)throw new InvalidDataException("记录超出大小边界。");
            return JsonSerializer.Deserialize<T>(stream,Json)??throw new InvalidDataException("记录为空。");
        });}
        catch(FileNotFoundException){return default(T);}
        catch(DirectoryNotFoundException){return default(T);}
    });
    internal static T WithFileLock<T>(string path,Func<T> operation)
    {
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        using var mutex=new Mutex(false,@"Local\AgentLauncher-file-"+key);bool owned;
        try{owned=mutex.WaitOne(2000);}catch(AbandonedMutexException){owned=true;}
        if(!owned)throw new IOException("记录正在写入，请稍后核对。");
        try{return operation();}finally{mutex.ReleaseMutex();}
    }
    private static T RetrySharing<T>(Func<T> operation)
    {
        for(var attempt=0;;attempt++)
        {
            try{return operation();}
            catch(IOException e)when(attempt<5&&(e.HResult&0xffff) is 32 or 33){Thread.Sleep(10);}
        }
    }
    public static string Digest(LaunchItem item)=>LaunchPlanDigest.Compute(item);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int kind,IntPtr buffer,int size,out int returned);
    public static string BootId()
    {
        var p=Marshal.AllocHGlobal(32);try{if(NtQuerySystemInformation(90,p,32,out _)!=0)throw new IOException("无法读取系统启动身份。");return Marshal.PtrToStructure<Guid>(p).ToString("N");}finally{Marshal.FreeHGlobal(p);}
    }
    public static bool IsTerminal(ControlEntry e)=>ControlEntryStates.IsTerminal(e);
}
public static class Ipc
{
    public static async Task<Response> SendAsync(Request request,CancellationToken ct=default)
    {
        var response=await SendCoreAsync(request,ct,false);
        if(request.Operation!="reattach-remote")return response;
        var poll=request with{Operation="reattach-poll",Epoch=response.Epoch};
        while(response.ReattachProbePending)
        {
            await Task.Delay(250,ct);
            response=await SendCoreAsync(poll,ct,false);
        }
        return response;
    }
    public static Task<Response> EnsureAsync(Request request,CancellationToken ct=default)=>SendCoreAsync(request,ct,true);
    private static async Task<Response> SendCoreAsync(Request request,CancellationToken ct,bool ensureMonitor)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await using var pipe=new NamedPipeClientStream(".",Store.Pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        if(ensureMonitor)
        {
            using var connect=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);connect.CancelAfter(MonitorRunning()?400:40);
            try{await pipe.ConnectAsync(connect.Token);}
            catch(OperationCanceledException)when(!timeout.IsCancellationRequested)
            {
                // A busy single-instance pipe also times out here, so only start a monitor when the pid file does not name a live
                // Worker. No request bytes have been written either way, so this can never replay an authorization.
                LegacyAdmissionBootstrap.RefuseOrdinary(Store.Root);
                if(MismatchedMonitorPid() is {} stalePid)await TryUpgradeMonitorAsync(stalePid,timeout.Token);
                if(!MonitorRunning())StartMonitor();
                return await SendCoreAsync(request,timeout.Token,false);
            }
        }
        else await pipe.ConnectAsync(timeout.Token);
        await WriteAsync(pipe,request,timeout.Token);
#if INTEGRATION_TESTS
        // Fault injection: the request may already be committed server-side while the client observes a timeout.
        if(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_IPC_DROP_AFTER_SEND")=="1"){Environment.SetEnvironmentVariable("AGENT_LAUNCHER_IPC_DROP_AFTER_SEND",null);throw new TimeoutException("模拟客户端超时（请求已发送）。");}
#endif
        return await ReadResponseAsync(pipe,timeout.Token);
    }
    public static async Task<Response> ReserveWithCleanupAsync(LaunchItem[] items,CancellationToken ct=default,Action? beforeCleanup=null,ResourcePolicySnapshot? policy=null,long? draftRevision=null,string? policyHash=null,string? planDigest=null,IReadOnlyList<Guid>? enabledSlotIds=null,Guid? taskEntryId=null)
    {
        if(LegacyAdmissionBootstrap.IsEnrolled(Store.Root))
            return await SendCoreAsync(new(taskEntryId is null?"reserve":"reserve-task",Guid.NewGuid(),items,DraftRevision:draftRevision,PolicyHash:policyHash,PlanDigest:planDigest,EnabledSlotIds:enabledSlotIds,Policy:policy,TaskEntryId:taskEntryId),ct,false);
        try{return await SendCoreAsync(new(taskEntryId is null?"reserve":"reserve-task",Guid.NewGuid(),items,DraftRevision:draftRevision,PolicyHash:policyHash,PlanDigest:planDigest,EnabledSlotIds:enabledSlotIds,Policy:policy,TaskEntryId:taskEntryId),ct,true);}
        catch(Exception e)when(e is IOException or TimeoutException or OperationCanceledException)
        {
            // The server may have committed the reservation before the client saw a failure; revoke best-effort so the workspace is not held.
            beforeCleanup?.Invoke();
            foreach(var item in items){try{await SendAsync(new("revoke",Guid.NewGuid(),Attempt:item.Id));}catch(Exception inner)when(inner is IOException or TimeoutException or OperationCanceledException){}}
            throw new IOException("预约结果未确认，已尝试撤销全部启动项；请在运行记录中核对。",e);
        }
    }
    public const int FrameLimit=1024*1024;
    private const int MaxResponseFrames=64;
    private const long MaxResponseBytes=16L*1024*1024;
    public static async Task WriteResponseAsync(Stream stream,Response response,CancellationToken ct)
    {
        // Validate every frame before the first write so a failure never publishes a partial page set.
        foreach(var frame in SplitResponse(response))await WriteFrameAsync(stream,frame,ct);
    }
    public static async Task<Response> ReadResponseAsync(Stream stream,CancellationToken ct)
    {
        var firstFrame=await ReadFrameAsync<Response>(stream,ct);var first=firstFrame.Message;if(!first.More)return first;
        if(first.HostAttempt is not null)throw new IOException("Host 准入回执不支持分页。");
        if(first.Entries is not {Length:>0})throw new IOException("协议分页帧缺少记录。");
        var entries=new List<ControlEntry>(first.Entries!);var frames=1;long bytes=firstFrame.Size;var current=first;
        while(current.More)
        {
            if(++frames>MaxResponseFrames)throw new IOException("协议分页帧数量超出边界。");
            var nextFrame=await ReadFrameAsync<Response>(stream,ct);var next=nextFrame.Message;
            if(next.HostAttempt is not null)throw new IOException("Host 准入回执不支持分页。");
            if(next.Ok!=first.Ok||next.Message!=first.Message||next.Memory!=first.Memory||next.Epoch!=first.Epoch||next.AdmissionBlockedReason!=first.AdmissionBlockedReason||next.StatusSignature!=first.StatusSignature||next.Unchanged!=first.Unchanged||next.RootCpuRate!=first.RootCpuRate||next.ReconcileOffered!=first.ReconcileOffered||next.AdmissionHardBlockedReason!=first.AdmissionHardBlockedReason||next.AdmissionPressure!=first.AdmissionPressure)throw new IOException("协议分页帧不一致，已拒绝混合响应。");
            if((first.Budgets is null)!=(next.Budgets is null)||(first.Budgets is not null&&!first.Budgets.SequenceEqual(next.Budgets!)))throw new IOException("协议资源读数不一致，已拒绝混合响应。");
            if(next.Entries is not {Length:>0})throw new IOException("协议分页帧缺少记录。");
            bytes+=nextFrame.Size;
            if(bytes>MaxResponseBytes)throw new IOException("协议分页响应超出边界。");
            entries.AddRange(next.Entries!);current=next;
        }
        return first with{Entries=[..entries],More=false};
    }
    public static bool EntryRepresentable(ControlEntry entry)
    {
        // One record must fit with a conservative status envelope; otherwise Save must fail closed before any grant exists.
        // Reserve room for the sample and bounded failure/omission messages as well as the entry itself.
        var probe=new Response(true,new string('x',4096),[entry],null,new string('0',64),new string('r',64),false);
        return JsonSerializer.SerializeToUtf8Bytes(probe,Store.Json).Length<=FrameLimit;
    }
    public static void EnsureEntryRepresentable(ControlEntry entry)
    {
        if(!EntryRepresentable(entry))throw new IOException("控制记录参数过大，无法在协议边界内完整传输；已拒绝保存或读取该记录。");
    }
    private static List<byte[]> SplitResponse(Response response)
    {
        // Unknown CPU readings cannot be JSON numbers. Keep the resource snapshot unavailable
        // rather than inventing zero usage or terminating the monitor while writing a reply.
        if(response.Memory is {} memory&&!double.IsFinite(memory.CpuPercent))response=response with{Memory=null};
        var single=JsonSerializer.SerializeToUtf8Bytes(response with{More=false},Store.Json);if(single.Length<=FrameLimit)return [single];
        if(response.HostAttempt is not null)throw new IOException("Host 准入回执超出单帧边界。");
        if(response.Entries is not {Length:>0})
        {
            if(response.Budgets is not null)return SplitResponse(response with{Budgets=null});
            throw new IOException("响应超出单帧边界且没有可分页记录。");
        }
        var header=response with{Entries=null,More=true};var frames=new List<Response>();var chunk=new List<ControlEntry>();
        var empty=JsonSerializer.SerializeToUtf8Bytes(header,Store.Json).LongLength;var bytes=empty;
        foreach(var entry in response.Entries!)
        {
            var size=JsonSerializer.SerializeToUtf8Bytes(entry,Store.Json).LongLength+8;
            // Usage is advisory. Never make an otherwise readable authority record disappear
            // because fresh telemetry enlarged the frame envelope; clients fall back to unknown usage.
            if(response.Budgets is not null&&empty+size>FrameLimit)return SplitResponse(response with{Budgets=null});
            if(chunk.Count>0&&bytes+size>FrameLimit){frames.Add(header with{Entries=chunk.ToArray()});chunk.Clear();bytes=empty;}
            chunk.Add(entry);bytes+=size;
        }
        frames.Add(header with{Entries=chunk.ToArray(),More=false});
        var encoded=new List<byte[]>(frames.Count);long total=0;
        foreach(var frame in frames){var data=JsonSerializer.SerializeToUtf8Bytes(frame,Store.Json);if(data.Length>FrameLimit)throw new IOException("控制记录参数过大，无法在协议边界内完整传输；已拒绝保存或读取该记录。");total+=data.Length;encoded.Add(data);}
        if(encoded.Count>MaxResponseFrames||total>MaxResponseBytes)
        {
            if(response.Budgets is not null)return SplitResponse(response with{Budgets=null});
            throw new IOException("协议分页响应超出边界。");
        }
        return encoded;
    }
    public static Task WriteAsync<T>(Stream stream,T message,CancellationToken ct)=>WriteFrameAsync(stream,JsonSerializer.SerializeToUtf8Bytes(message,Store.Json),ct);
    private static async Task WriteFrameAsync(Stream stream,byte[] bytes,CancellationToken ct)
    {
        if(bytes.Length>FrameLimit)throw new IOException("请求过大。");
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length),ct);await stream.WriteAsync(bytes,ct);await stream.FlushAsync(ct);
    }
    public static async Task<T> ReadAsync<T>(Stream stream,CancellationToken ct)=>(await ReadFrameAsync<T>(stream,ct)).Message;
    private static async Task<(T Message,int Size)> ReadFrameAsync<T>(Stream stream,CancellationToken ct)
    {
        var length=new byte[4];await stream.ReadExactlyAsync(length,ct);var size=BitConverter.ToInt32(length);
        if(size is <1 or >FrameLimit)throw new IOException("协议帧长度无效。");
        var bytes=new byte[size];await stream.ReadExactlyAsync(bytes,ct);return (JsonSerializer.Deserialize<T>(bytes,Store.Json)??throw new IOException("协议帧为空。"),size);
    }
    public static async Task<Response> EnsureMonitorAsync(string? statusEpoch=null,string? statusSignature=null)
    {
        var request=new Request("status",Guid.NewGuid(),StatusEpoch:statusEpoch,StatusSignature:statusSignature);
        if(!LegacyAdmissionBootstrap.IsEnrolled(Store.Root)&&MismatchedMonitorPid() is {} stalePid)await TryUpgradeMonitorAsync(stalePid);
        using var probe=new CancellationTokenSource(MonitorRunning()?400:40);
        try{return await SendAsync(request,probe.Token);}catch(TimeoutException){}catch(OperationCanceledException){}catch(IOException){}
        if(!MonitorRunning())StartMonitor();
        return await SendAsync(request);
    }
    private static int? MismatchedMonitorPid()
    {
        if(!File.Exists(Store.WorkerPath))return null;
        try
        {
            var path=Store.FilePath("monitor-pid.json");
            using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(file.Length is <1 or >32)return null;
            using var reader=new StreamReader(file);
            if(!int.TryParse(reader.ReadToEnd().Trim(),out var pid)||pid<=0)return null;
            using var process=Process.GetProcessById(pid);
            if(process.HasExited)return null;
            var actual=process.MainModule?.FileName;
            return actual is {Length:>0}&&Path.GetFileName(actual).Equals("AgentLauncher.Worker.exe",StringComparison.OrdinalIgnoreCase)&&!StringComparer.OrdinalIgnoreCase.Equals(actual,Store.WorkerPath)?pid:null;
        }
        catch(Exception e)when(e is not OutOfMemoryException){return null;}
    }
    private static async Task TryUpgradeMonitorAsync(int stalePid,CancellationToken ct=default)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            var reply=await SendCoreAsync(new("retire-for-upgrade",Guid.NewGuid()),timeout.Token,false);
            if(!reply.Ok)return;
            using var process=Process.GetProcessById(stalePid);
            await process.WaitForExitAsync(timeout.Token);
        }
        catch(Exception e)when(e is not OutOfMemoryException){}
    }
    public static bool MonitorRunning()
    {
        // Deliberately avoids Store.Read: that helper waits up to 2 s for a file mutex, and this probe only decides whether to spawn.
        try
        {
            var path=Store.FilePath("monitor-pid.json");
            using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(file.Length is <1 or >32)return false;
            using var reader=new StreamReader(file);
            if(!int.TryParse(reader.ReadToEnd().Trim(),out var pid)||pid<=0)return false;
            using var process=Process.GetProcessById(pid);
            return !process.HasExited&&StringComparer.OrdinalIgnoreCase.Equals(process.MainModule?.FileName,Store.WorkerPath);
        }
        catch(Exception e)when(e is not OutOfMemoryException){return false;}
    }
    private static void StartMonitor()
    {
        LegacyAdmissionBootstrap.RefuseOrdinary(Store.Root);
        if(!File.Exists(Store.WorkerPath))throw new FileNotFoundException("缺少 Worker，请从完整发布目录启动。");
        // Test-only evidence counts spawn attempts, including a child that immediately loses the single-instance mutex.
#if INTEGRATION_TESTS
        var log=Environment.GetEnvironmentVariable("AGENT_LAUNCHER_MONITOR_SPAWN_LOG");
        if(!string.IsNullOrEmpty(log))File.AppendAllText(log,"monitor\n");
#endif
        // 监视器活得比派生者久：派生瞬间清 std 继承位（R30 同类），防监视器握住派生者的管道让日志泵等不到 EOF。
        Native.ClearStdInherit();
        try{using var p=Process.Start(new ProcessStartInfo(Store.WorkerPath,"monitor"){UseShellExecute=false,CreateNoWindow=true});}
        finally{Native.RestoreStdInherit();}
    }
}
public sealed record AgentInstallDiscovery(IReadOnlyList<string> UsablePaths, string? Rejection);

public static partial class Commands
{
    private static readonly string[] ExecutableExtensions=[".exe",".cmd"];
    public static string? FindExe(string name)=>EnumerateInstalls(name,null).FirstOrDefault();
    // PATH plus well-known CLI and runtime locations. Fixed directories only; no recursive scan.
    public static IReadOnlyList<string> InstallSearchDirs()
    {
        var dirs=new List<string>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if(string.IsNullOrWhiteSpace(path))return;
            var trimmed=path.Trim().Trim('"');
            if(Path.IsPathFullyQualified(trimmed)&&Directory.Exists(trimmed))
            {
                var full=Path.GetFullPath(trimmed);
                if(seen.Add(full))dirs.Add(full);
            }
        }
        var appData=Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(Path.Combine(appData,"npm"));
        Add(Path.Combine(localAppData,"pnpm"));
        Add(Path.Combine(localAppData,"Yarn","bin"));
        Add(Path.Combine(userProfile,"scoop","shims"));
        Add(Path.Combine(userProfile,".bun","bin"));
        Add(Path.Combine(userProfile,".local","bin"));
        Add(Path.Combine(userProfile,".cargo","bin"));
        Add(Path.Combine(localAppData,"agy","bin"));
        Add(Path.Combine(userProfile,".pi","agent","bin"));
        Add(Path.Combine(userProfile,".qoder","bin","qodercli"));
        Add(Path.Combine(localAppData,"cursor-agent"));
        Add(Path.Combine(localAppData,"AnthropicClaude"));
        Add(Path.Combine(localAppData,"Programs","claude"));
        Add(Path.Combine(localAppData,"Programs","cursor","resources","app","bin"));
        Add(Path.Combine(localAppData,"Programs","Qoder","bin"));
        var volta=Environment.GetEnvironmentVariable("VOLTA_HOME");
        if(!string.IsNullOrWhiteSpace(volta))Add(Path.Combine(volta.Trim().Trim('"'),"bin"));
        else Add(Path.Combine(localAppData,"Volta","bin"));
        Add(Environment.GetEnvironmentVariable("FNM_MULTISHELL_PATH"));
        Add(Environment.GetEnvironmentVariable("NVM_SYMLINK"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"nodejs"));
        return dirs;
    }
    private static IEnumerable<string> SearchDirs(IReadOnlyList<string>? extra)
    {
        foreach(var value in (Environment.GetEnvironmentVariable("PATH")??"").Split(';').Concat(extra??InstallSearchDirs()))
        {
            var folder=value.Trim().Trim('"');
            if(Path.IsPathFullyQualified(folder))yield return folder;
        }
    }
    // Resolve only explicit paths or fixed search directories; never search the current project implicitly.
    private static IEnumerable<string> EnumerateInstalls(string name,IReadOnlyList<string>? extra)
    {
        if(string.IsNullOrWhiteSpace(name))yield break;
        if(Path.IsPathFullyQualified(name)){if(File.Exists(name))yield return Path.GetFullPath(name);yield break;}
        if(name.IndexOfAny(['\\','/'])>=0)yield break;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var hasExtension=Path.HasExtension(name);
        foreach(var folder in SearchDirs(extra))
            for(var i=0;i<(hasExtension?1:ExecutableExtensions.Length);i++)
            {
                var path=Path.Combine(folder,hasExtension?name:name+ExecutableExtensions[i]);
                if(File.Exists(path)){var full=Path.GetFullPath(path);if(seen.Add(full))yield return full;}
            }
    }
    public static IReadOnlyList<string> DiscoverInstalls(string name,IReadOnlyList<string>? extraDirs=null)=>EnumerateInstalls(name,extraDirs).ToArray();
    public static IReadOnlyList<string> DiscoverAgentInstalls(string agentId,IReadOnlyList<string>? extraDirs=null,IReadOnlyList<CustomAgentTemplate>? customAgents=null)
        => InspectAgentInstalls(agentId, extraDirs, customAgents).UsablePaths;

    public static AgentInstallDiscovery InspectAgentInstalls(string agentId, IReadOnlyList<string>? extraDirs = null, IReadOnlyList<CustomAgentTemplate>? customAgents = null)
    {
        var arguments = ConfiguredAgent(agentId, customAgents)?.DefaultArguments ?? [];
        List<string>? usable = null;
        string? firstRejection = null;
        foreach (var path in EnumerateAgentInstalls(agentId, extraDirs, customAgents))
        {
            try { _ = ResolveCandidate(agentId, path, arguments); }
            catch (Exception error) when (IsUnusableCandidate(error))
            {
                if (usable is null) firstRejection ??= error.Message;
                continue;
            }
            (usable ??= []).Add(path);
        }
        return usable is null ? new([], firstRejection) : new(usable, null);
    }

    private static IEnumerable<string> EnumerateAgentInstalls(string agentId, IReadOnlyList<string>? extraDirs, IReadOnlyList<CustomAgentTemplate>? customAgents)
    {
        var dirs = extraDirs ?? InstallSearchDirs();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in Agents.CommandCandidates(agentId, customAgents))
            foreach (var path in EnumerateInstalls(candidate, dirs))
                if (seen.Add(path)) yield return path;
    }

    private static CustomAgentTemplate? ConfiguredAgent(string agentId, IReadOnlyList<CustomAgentTemplate>? customAgents) =>
        Agents.IsCustomId(agentId) ? customAgents?.FirstOrDefault(agent => agent.Id == agentId) : null;

    private static bool IsUnusableCandidate(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    private static bool IsNodeExecutable(string path)
    {
        var name=Path.GetFileName(path);
        return name.Equals("node",StringComparison.OrdinalIgnoreCase)||name.Equals("node.exe",StringComparison.OrdinalIgnoreCase);
    }
    // Guard options must follow a Node entry script, otherwise Node parses them as its own options and exits.
    // Name and extension only: a frozen plan must keep identical authority without touching the filesystem.
    internal static int MemoryGuardInjectionOffset(CommandSpec command)
    {
        if(command.Adapter=="node-shim")return 1;
        if(command.Arguments.Length==0||!IsNodeExecutable(command.Executable))return 0;
        var extension=Path.GetExtension(command.Arguments[0]);
        return extension.Equals(".js",StringComparison.OrdinalIgnoreCase)||extension.Equals(".cjs",StringComparison.OrdinalIgnoreCase)||extension.Equals(".mjs",StringComparison.OrdinalIgnoreCase)?1:0;
    }
    public static int ProfileProgramArgumentCount(AgentProfile profile)=>
        !string.IsNullOrWhiteSpace(profile.Executable)&&IsNodeExecutable(profile.Executable)&&profile.Arguments.Length>0&&
        Path.GetExtension(profile.Arguments[0]).ToLowerInvariant() is ".js" or ".cjs" or ".mjs"?1:0;

    public static CommandSpec ProbeCommand(string agentId,AgentProfile profile,IReadOnlyList<CustomAgentTemplate>? customAgents=null)
    {
        var resolved=OmpMemoryGuard.Detach(Resolve(agentId,profile,customAgents));
        return resolved with{Arguments=resolved.Adapter=="node-shim"?[resolved.Arguments[0]]:[]};
    }
    public static CommandSpec Resolve(string agentId,AgentProfile profile,IReadOnlyList<CustomAgentTemplate>? customAgents=null)
    {
        if(!Agents.IsSupported(agentId))throw new IOException("Agent 类型已移除，请选择当前受支持的本机 Agent。");
        var agent=Agents.Get(agentId,customAgents);
        var customTemplate=ConfiguredAgent(agentId,customAgents);
        var effectiveArguments=profile.Arguments.Length>0||customTemplate is null?profile.Arguments:customTemplate.DefaultArguments;
        FileNotFoundException NotFound() => new($"未找到 {agent.Name} 命令，请选择程序位置。");
        if(!string.IsNullOrWhiteSpace(profile.Executable))
            return ResolveCandidate(agentId,FindExe(profile.Executable)??throw NotFound(),effectiveArguments);

        Exception? firstFailure=null;
        foreach(var path in EnumerateAgentInstalls(agentId,null,customAgents))
        {
            try{return ResolveCandidate(agentId,path,effectiveArguments);}
            catch(Exception error) when(IsUnusableCandidate(error)){firstFailure??=error;}
        }
        if(firstFailure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstFailure);
        throw NotFound();
    }
    private static CommandSpec ResolveCandidate(string agentId,string path,string[] effectiveArguments)
    {
        if(Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase))
        {
            var command=new CommandSpec(path,effectiveArguments,"exe");
            if(IsNodeExecutable(path)&&MemoryGuardInjectionOffset(command)==1)
            {
                var entryScript=effectiveArguments[0];
                if(!Path.IsPathFullyQualified(entryScript)||!File.Exists(entryScript))throw new IOException("Node.exe 的入口脚本必须是已存在的绝对路径；请在第一个参数中选择完整脚本路径。");
                command=new(path,[Path.GetFullPath(entryScript),..effectiveArguments.Skip(1)],"node-shim");
            }
            // Node-backed agents still need an explicit entry script; an arbitrary Node REPL is not the selected CLI.
            if(agentId=="omp"&&IsNodeExecutable(path)&&MemoryGuardInjectionOffset(command)==0)
                throw new IOException("Node.exe 手动配置必须以入口脚本（.js/.cjs/.mjs）作为第一个参数。");
            return command;
        }
        if(!Path.GetExtension(path).Equals(".cmd",StringComparison.OrdinalIgnoreCase))throw new IOException("首版只支持 exe 和已识别的 Node 启动脚本。");
        if(new FileInfo(path).Length>8192)throw new IOException("启动脚本超出适配范围。");
        var text=File.ReadAllText(path).Replace("\r\n","\n").Trim();var folder=Path.GetDirectoryName(path)!;
        const string claudeNativeShim="""
@ECHO off
GOTO start
:find_dp0
SET dp0=%~dp0
EXIT /b
:start
SETLOCAL
CALL :find_dp0
"%dp0%\node_modules\@anthropic-ai\claude-code\bin\claude.exe"   %*
""";
        if(text==claudeNativeShim.Replace("\r\n","\n"))
        {
            var native=Path.Combine(folder,"node_modules","@anthropic-ai","claude-code","bin","claude.exe");
            if(!File.Exists(native))throw new FileNotFoundException("Claude 原生入口不存在，请修复该 CLI 安装。");
            return new(native,[..effectiveArguments],"exe");
        }
        string? script=null;

        const string npmShim="""
@ECHO off
GOTO start
:find_dp0
SET dp0=%~dp0
EXIT /b
:start
SETLOCAL
CALL :find_dp0

IF EXIST "%dp0%\node.exe" (
  SET "_prog=%dp0%\node.exe"
) ELSE (
  SET "_prog=node"
  SET PATHEXT=%PATHEXT:;.JS;=;%
)

endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\{ENTRY}" %*
""";
        var matches=System.Text.RegularExpressions.Regex.Matches(text,"\"%dp0%\\\\([^\"]+\\.(?:js|cjs|mjs))\"");
        var candidates=matches.Select(m=>m.Groups[1].Value).Distinct().ToArray();
        if(candidates.Length==1&&text==npmShim.Replace("{ENTRY}",candidates[0]).Replace("\r\n","\n"))script=Path.GetFullPath(Path.Combine(folder,candidates[0]));
        if(script!=null&&File.Exists(script))
        {
            var siblingNode=File.Exists(Path.Combine(folder,"node.exe"))?Path.Combine(folder,"node.exe"):FindExe("node.exe")??throw new FileNotFoundException("未找到 Node.js。");
            return new(siblingNode,[script,..effectiveArguments],"node-shim");
        }
        if(ResolveInstallerShim(agentId,text,folder,effectiveArguments) is {} installerResolved)
            return installerResolved;
        if(TryResolveSafeCmdWrapper(text,folder,effectiveArguments,out var genericResolved))
            return genericResolved;
        throw new IOException("脚本适配未识别。请选择实际 exe，或选择 Node.exe 并以入口脚本（.js/.cjs/.mjs）作为第一个参数。");
    }
    private static bool TryResolveSafeCmdWrapper(string normalizedText,string folder,string[] arguments,out CommandSpec resolved)
    {
        resolved=default!;
        var lines=normalizedText.Split('\n').Select(l=>l.Trim()).Where(l=>l.Length>0).ToArray();
        if(lines.Length==0||lines.Length>24)return false;
        for(var i=0;i<lines.Length-1;i++)
        {
            var line=lines[i];
            if(line.Equals("@echo off",StringComparison.OrdinalIgnoreCase))continue;
            if(line.StartsWith("rem ",StringComparison.OrdinalIgnoreCase)||line.Equals("rem",StringComparison.OrdinalIgnoreCase)||line.StartsWith("::",StringComparison.Ordinal))continue;
            if(System.Text.RegularExpressions.Regex.IsMatch(line,@"^(?:setlocal(?:\s+(?:enableextensions|enabledelayedexpansion))*|endlocal|exit\s+/b|\)|\)\s*else\s*\()$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))continue;
            if(System.Text.RegularExpressions.Regex.IsMatch(line,@"^:[A-Za-z0-9_-]+$"))continue;
            if(System.Text.RegularExpressions.Regex.IsMatch(line,@"^(?:goto|call)\s+:?[A-Za-z0-9_-]+$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))continue;
            if(line.IndexOfAny(['&','|','>','<','`'])>=0)return false;
            if(System.Text.RegularExpressions.Regex.IsMatch(line,@"^set\s+(?:""[A-Za-z0-9_]+=[^""]+""|[A-Za-z0-9_]+=\S+)$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))continue;
            if(System.Text.RegularExpressions.Regex.IsMatch(line,@"^if\s+(?:not\s+)?exist\s+""?[^""]+""?\s+(?:\(|set\s+(?:""[A-Za-z0-9_]+=[^""]+""|[A-Za-z0-9_]+=\S+))$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))continue;
            return false;
        }
        var last=lines[^1];
        const string npmTailPrefix="endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & ";
        if(last.StartsWith(npmTailPrefix,StringComparison.OrdinalIgnoreCase))last=last[npmTailPrefix.Length..].Trim();
        if(last.IndexOfAny(['&','|','>','<','`'])>=0)return false;

        var exeMatch=System.Text.RegularExpressions.Regex.Match(last,@"^@?""?(?:%~dp0|%dp0%)[\\/]?([^""]+\.exe)""?\s+%\*$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(exeMatch.Success)
        {
            var targetExe=Path.GetFullPath(Path.Combine(folder,exeMatch.Groups[1].Value.Replace('/',Path.DirectorySeparatorChar)));
            if(!File.Exists(targetExe))throw new FileNotFoundException("包装脚本指向的原生程序不存在："+targetExe);
            resolved=new(targetExe,[..arguments],"exe");
            return true;
        }

        var nodeMatch=System.Text.RegularExpressions.Regex.Match(last,@"^@?(?:""?(?:%node%|%_prog%|node(?:\.exe)?|(?:%~dp0|%dp0%)[\\/]?node\.exe)""?)\s+""?(?:%~dp0|%dp0%)[\\/]?([^""]+\.(?:js|cjs|mjs))""?\s+%\*$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(nodeMatch.Success)
        {
            var scriptPath=Path.GetFullPath(Path.Combine(folder,nodeMatch.Groups[1].Value.Replace('/',Path.DirectorySeparatorChar)));
            if(!File.Exists(scriptPath))return false;
            var nodeExe=File.Exists(Path.Combine(folder,"node.exe"))?Path.Combine(folder,"node.exe"):FindExe("node.exe")??throw new FileNotFoundException("未找到 Node.js。");
            resolved=new(nodeExe,[scriptPath,..arguments],"node-shim");
            return true;
        }
        return false;
    }
    public static string Terminal(string explicitPath)
    {
        if(!string.IsNullOrWhiteSpace(explicitPath)){if(File.Exists(explicitPath))return explicitPath;throw new FileNotFoundException("Terminal 路径不存在。");}
        var alias=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Microsoft","WindowsApps","wt.exe");
        if(File.Exists(alias))return alias;
        return TerminalDiscovery.Installs().FirstOrDefault()??throw new FileNotFoundException("未找到可用的 Terminal 入口。请启用执行别名，或在设置中选择已安装的 WindowsTerminal.exe / wt.exe。");
    }
}
