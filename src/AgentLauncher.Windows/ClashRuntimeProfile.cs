using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ClashRuntimeOwner
{
    public string Token { get; set; } = "";
    public int Pid { get; set; }
    public long StartedUtc { get; set; }
    public string Executable { get; set; } = "";
}

public sealed class ClashRuntimeProfile : IDisposable
{
    private readonly string directory;
    public string ConfigPath => Path.Combine(directory, "config.yaml");
    public string DirectoryPath => directory;
    private ClashRuntimeProfile(string path) { directory = path; }

    private static string RuntimeRoot(string? dataRoot = null) => Path.Combine(dataRoot ?? Store.Root, "clash-runtime");
    private static string PathFor(string token, string? dataRoot = null)
    {
        if (token.Length != 48 || token.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("代理临时配置令牌无效。");
        return Path.Combine(RuntimeRoot(dataRoot), token);
    }

    public static async Task<ClashRuntimeProfile> PrepareAsync(ClashProfileEntry profile, CancellationToken ct = default)
    {
        CleanupStale();
        var runtime = Allocate(profile, null, out var token, out var content);
        try
        {
            var start = new ProcessStartInfo(Store.WorkerPath) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("clash-profile-watchdog"); start.ArgumentList.Add(token);
            using var watcher = Process.Start(start) ?? throw new IOException("无法启动临时配置清理进程。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(Path.Combine(runtime.directory, "ready")))
            {
                if (watcher.HasExited) throw new IOException("临时配置清理进程未就绪，未解密到磁盘。");
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
            File.WriteAllText(runtime.ConfigPath, content, new UTF8Encoding(false));
            return runtime;
        }
        catch { runtime.Dispose(); throw; }
    }

    private static ClashRuntimeProfile Allocate(ClashProfileEntry profile, string? dataRoot, out string token, out string content)
    {
        if (profile.EncryptedConfig.Length == 0 || profile.LocalConfigPath.Length != 0 || profile.SubscriptionUrl.Length != 0)
            throw new InvalidDataException("所选配置尚未加密，请先迁移旧明文配置。");
        content = ClashProfileSecrets.Unprotect(profile.EncryptedConfig);
        token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var runtimeRoot = RuntimeRoot(dataRoot);
        EnsurePrivateDirectory(runtimeRoot);
        var path = PathFor(token, dataRoot); EnsurePrivateDirectory(path);
        using var owner = Process.GetCurrentProcess();
        Store.Save(Path.Combine(path, "owner.json"), new ClashRuntimeOwner
        { Token = token, Pid = owner.Id, StartedUtc = owner.StartTime.ToUniversalTime().Ticks, Executable = Environment.ProcessPath! });
        return new ClashRuntimeProfile(path);
    }

    private static void EnsurePrivateDirectory(string path)
    {
        for (var parent = new DirectoryInfo(Path.GetFullPath(path)); parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("代理临时目录不能经过符号链接。");
        var sid = WindowsIdentity.GetCurrent().User ?? throw new IOException("无法读取当前用户身份。");
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false); security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var directory = new DirectoryInfo(path);
        if (!directory.Exists) directory.Create(security); else directory.SetAccessControl(security);
    }

    public static Task WatchOwnerAsync(string token) => WatchOwnerCoreAsync(token, null, Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe"));

    private static async Task WatchOwnerCoreAsync(string token, string? dataRoot, string expected)
    {
        var path = PathFor(token, dataRoot);
        var record = Store.Read<ClashRuntimeOwner>(Path.Combine(path, "owner.json")) ?? throw new IOException("临时配置所有者记录不存在。");
        if (record.Token != token || !string.Equals(record.Executable, expected, StringComparison.OrdinalIgnoreCase) || !OwnerAlive(record))
            throw new IOException("临时配置应用程序身份无法验证。");
        File.WriteAllText(Path.Combine(path, "ready"), "ready");
        while (Directory.Exists(path) && OwnerAlive(record)) await Task.Delay(250).ConfigureAwait(false);
        if (Directory.Exists(path)) DeleteExact(path);
    }

    private static bool OwnerAlive(ClashRuntimeOwner record)
    {
        try
        {
            using var owner = Process.GetProcessById(record.Pid);
            return !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == record.StartedUtc
                && string.Equals(owner.MainModule?.FileName, record.Executable, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    public static void CleanupStale(string? dataRoot = null)
    {
        var root = RuntimeRoot(dataRoot); if (!Directory.Exists(root)) return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("代理临时目录不能是符号链接。");
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            var token = Path.GetFileName(path); if (token.Length != 48 || token.Any(c => !Uri.IsHexDigit(c))) continue;
            var owner = Store.Read<ClashRuntimeOwner>(Path.Combine(path, "owner.json"));
            if (owner is not null && owner.Token == token && !OwnerAlive(owner)) DeleteExact(path);
        }
    }

    private static void DeleteExact(string path)
    {
        if (!Directory.Exists(path)) return;
        var exact = Path.GetFullPath(path);
        var parent = Directory.GetParent(exact);
        var token = Path.GetFileName(exact);
        if (parent?.Name != "clash-runtime" || token.Length != 48 || token.Any(c => !Uri.IsHexDigit(c))) throw new IOException("临时目录身份无效，拒绝删除。");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("拒绝清理链接目录。");
        // Kernels may create provider caches. Delete only this random, verified directory;
        // remove directory links themselves without ever walking their targets.
        void RemoveContents(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
                if (directory != exact || Path.GetFileName(file) != "owner.json") File.Delete(file);
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) RemoveContents(child);
                Directory.Delete(child, recursive: false);
            }
        }
        RemoveContents(exact); File.Delete(Path.Combine(exact, "owner.json")); Directory.Delete(exact, recursive: false);
    }

    public void Dispose()
    {
        try { DeleteExact(directory); }
        catch (DirectoryNotFoundException) { }
        catch (FileNotFoundException) { }
    }

#if INTEGRATION_TESTS
    public static Task WatchOwnerForTestingAsync(string token, string dataRoot)
    {
        if (!Path.IsPathFullyQualified(dataRoot) || !dataRoot.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Isolated root required.");
        return WatchOwnerCoreAsync(token, dataRoot, Environment.ProcessPath!);
    }

    public static ClashRuntimeProfile CreateForTesting(ClashProfileEntry profile, string dataRoot)
    {
        if (!Path.IsPathFullyQualified(dataRoot) || !dataRoot.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Isolated root required.");
        var runtime = Allocate(profile, dataRoot, out _, out var content);
        File.WriteAllText(runtime.ConfigPath, content, new UTF8Encoding(false)); return runtime;
    }
#endif
}
