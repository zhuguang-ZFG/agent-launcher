using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

// Missing registry values are distinct from an empty string or a zero DWORD.
public sealed record SystemProxySnapshot(int? Enabled, string? Server, string? Bypass, string? PacUrl, int? AutoDetect);

public sealed class ClashProxyLeaseRecord
{
    public string Token { get; set; } = "";
    public int OwnerPid { get; set; }
    public long OwnerStartedUtc { get; set; }
    public string OwnerExecutable { get; set; } = "";
    public SystemProxySnapshot Original { get; set; } = new(null, null, null, null, null);
    public SystemProxySnapshot Applied { get; set; } = new(null, null, null, null, null);
    public bool Released { get; set; }
    public bool Applying { get; set; }
    public SystemProxySnapshot? RestoringFrom { get; set; }
    public int? KernelPid { get; set; }
    public long? KernelStartedUtc { get; set; }
}

public static class ClashProxyLease
{
    private static string LeasePath => Path.Combine(Store.Root, "clash-proxy-lease.json");
    private static string ReadyPath(string token) => Path.Combine(Store.Root, "clash-proxy-watch-" + token + ".ready");
    private static T Exclusive<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, @"Local\AgentLauncher-proxy-" + Store.Scope);
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(3)); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("系统代理正在由另一个窗口更新，请稍后重试。");
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }

    public static bool HasOwnedLease => Exclusive(() => Store.Read<ClashProxyLeaseRecord>(LeasePath) is { Released: false } lease
        && lease.OwnerPid == Environment.ProcessId && SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, Environment.ProcessPath));

    public static bool IsOwned => Exclusive(() => Store.Read<ClashProxyLeaseRecord>(LeasePath) is { Released: false } lease
        && lease.OwnerPid == Environment.ProcessId
        && SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, Environment.ProcessPath)
        && lease.Applied == ClashControllerService.ReadSystemProxySnapshot());

    public static async Task EnableAsync(int port, string bypass, Process? kernel = null, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var owner = Process.GetCurrentProcess();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var lease = Exclusive(() =>
        {
            var previous = Store.Read<ClashProxyLeaseRecord>(LeasePath);
            if (previous is { Released: false })
            {
                if (SameProcess(previous.OwnerPid, previous.OwnerStartedUtc, previous.OwnerExecutable))
                    throw new IOException("系统代理已有活动接管。请先在拥有它的窗口中恢复原代理。");
                Restore(previous, ClashControllerService.ReadSystemProxySnapshot, ClashControllerService.WriteSystemProxySnapshot, value => Store.Save(LeasePath, value));
                previous.Released = true;
                Store.Save(LeasePath, previous);
            }
            var created = new ClashProxyLeaseRecord
            {
                Token = token, OwnerPid = owner.Id, OwnerStartedUtc = owner.StartTime.ToUniversalTime().Ticks,
                OwnerExecutable = Environment.ProcessPath ?? throw new IOException("无法识别应用程序路径。"),
                Original = ClashControllerService.ReadSystemProxySnapshot(),
                Applied = new(1, $"127.0.0.1:{port}", bypass, null, 0), Applying = true,
                KernelPid = kernel?.Id, KernelStartedUtc = kernel?.StartTime.ToUniversalTime().Ticks
            };
            Store.Save(LeasePath, created);
            return created;
        });
        try
        {
            var psi = new ProcessStartInfo(Store.WorkerPath) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("clash-proxy-watchdog");
            psi.ArgumentList.Add(token);
            using var watcher = Process.Start(psi) ?? throw new IOException("无法启动代理恢复守护进程。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(ReadyPath(token)))
            {
                if (watcher.HasExited) throw new IOException("代理恢复守护进程未就绪，未修改系统代理。");
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
            Exclusive(() =>
            {
                var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
                if (current?.Token != token || current.Released) throw new IOException("代理接管已失效。");
                if (ClashControllerService.ReadSystemProxySnapshot() != lease.Original)
                    throw new IOException("准备期间系统代理被其他程序修改，请重新检查后再接管。");
                ClashControllerService.WriteSystemProxySnapshot(lease.Applied);
                current.Applying = false;
                Store.Save(LeasePath, current);
                return true;
            });
        }
        catch
        {
            Exclusive(() =>
            {
                var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
                if (current?.Token == token)
                {
                    Restore(current, ClashControllerService.ReadSystemProxySnapshot, ClashControllerService.WriteSystemProxySnapshot, value => Store.Save(LeasePath, value));
                    current.Released = true; Store.Save(LeasePath, current);
                }
                return true;
            });
            throw;
        }
    }

    public static bool RestoreOwned() => Exclusive(() =>
    {
        var lease = Store.Read<ClashProxyLeaseRecord>(LeasePath);
        if (lease is null || lease.Released || lease.OwnerPid != Environment.ProcessId) return false;
        using var owner = Process.GetCurrentProcess();
        if (lease.OwnerStartedUtc != owner.StartTime.ToUniversalTime().Ticks) return false;
        var restored = Restore(lease, ClashControllerService.ReadSystemProxySnapshot, ClashControllerService.WriteSystemProxySnapshot, value => Store.Save(LeasePath, value));
        lease.Released = true;
        Store.Save(LeasePath, lease);
        return restored;
    });

    // Shared with isolated tests: exact ownership includes bypass, PAC and absence of values.
    public static bool Restore(ClashProxyLeaseRecord lease, Func<SystemProxySnapshot> read, Action<SystemProxySnapshot> write,
        Action<ClashProxyLeaseRecord>? persist = null)
    {
        if (lease.Released) return false;
        var current = read();
        if (current != lease.Applied
            && !(lease.Applying && WriteStates(lease.Original, lease.Applied).Contains(current))
            && !(lease.RestoringFrom is { } source && WriteStates(source, lease.Original).Contains(current))) return false;
        // Persist the exact source before a multi-value registry write. A crash mid-restore can
        // only resume from one of this write's complete, known intermediate snapshots.
        lease.RestoringFrom = current;
        persist?.Invoke(lease);
        write(lease.Original);
        return true;
    }

    private static IEnumerable<SystemProxySnapshot> WriteStates(SystemProxySnapshot source, SystemProxySnapshot to)
    {
        yield return source;
        yield return source = source with { Enabled = to.Enabled };
        yield return source = source with { Server = to.Server };
        yield return source = source with { Bypass = to.Bypass };
        yield return source = source with { PacUrl = to.PacUrl };
        yield return source with { AutoDetect = to.AutoDetect };
    }

    public static async Task WatchOwnerAsync(string token)
    {
        if (token.Length != 48 || token.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("代理恢复令牌无效。");
        var lease = Store.Read<ClashProxyLeaseRecord>(LeasePath) ?? throw new IOException("找不到代理接管记录。");
        var expectedApp = Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe");
        if (lease.Token != token || lease.Released || !Path.GetFullPath(lease.OwnerExecutable).Equals(expectedApp, StringComparison.OrdinalIgnoreCase)
            || !SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, expectedApp))
            throw new IOException("代理接管记录的应用程序身份无法验证。");
        File.WriteAllText(ReadyPath(token), "ready", Encoding.UTF8);
        try
        {
            while (SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, expectedApp)
                && (lease.KernelPid is not int pid || SameProcess(pid, lease.KernelStartedUtc ?? 0, null)))
            {
                await Task.Delay(250).ConfigureAwait(false);
                var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
                if (current?.Token != token || current.Released) return;
            }
            Exclusive(() =>
            {
                var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
                if (current?.Token != token || current.Released) return false;
                var restored = Restore(current, ClashControllerService.ReadSystemProxySnapshot, ClashControllerService.WriteSystemProxySnapshot, value => Store.Save(LeasePath, value));
                current.Released = true;
                Store.Save(LeasePath, current);
                return restored;
            });
        }
        finally { File.Delete(ReadyPath(token)); }
    }

    private static bool SameProcess(int pid, long started, string? executable)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started
                && (executable is null || string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        // Access denied is unknown ownership; never treat it as proof that the owner died.
    }
}
