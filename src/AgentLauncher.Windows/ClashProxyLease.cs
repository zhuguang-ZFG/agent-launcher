using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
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
    private static readonly Lazy<ClashProxyCoordinator> Shared = new(CreateCoordinator);
    private static ClashProxyCoordinator Coordinator => Shared.Value;

    private static ClashProxyCoordinator CreateCoordinator()
    {
        var user = WindowsIdentity.GetCurrent().User?.Value ?? throw new IOException("无法读取当前用户身份。");
#if INTEGRATION_TESTS
        if (!Path.IsPathFullyQualified(Store.Root) || !Store.Root.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Isolated proxy test root required.");
        return ClashProxyCoordinator.ForUser(Store.Root, user, Store.Root, ClashControllerService.ReadSystemProxySnapshot,
            _ => throw new InvalidOperationException("Integration builds cannot write the real system proxy."), IsOwnerAlive);
#else
        // Internet Settings belongs to the Windows user, not to an application workspace.
        var userRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentLauncher");
        return ClashProxyCoordinator.ForUser(userRoot, user, Store.Root,
            ClashControllerService.ReadSystemProxySnapshot, ClashControllerService.WriteSystemProxySnapshot, IsOwnerAlive);
#endif
    }

    private static bool IsOwnerAlive(ClashProxyLeaseRecord lease) => SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, lease.OwnerExecutable);

    public static bool HasOwnedLease => Coordinator.Exclusive(() => Coordinator.Read() is { Released: false } lease
        && lease.OwnerPid == Environment.ProcessId && SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, Environment.ProcessPath));

    public static bool IsOwned => Coordinator.Exclusive(() => Coordinator.Read() is { Released: false } lease
        && lease.OwnerPid == Environment.ProcessId
        && SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, Environment.ProcessPath)
        && lease.Applied == ClashControllerService.ReadSystemProxySnapshot());

    public static async Task EnableAsync(int port, string bypass, Process? kernel = null, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var owner = Process.GetCurrentProcess();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var lease = Coordinator.Reserve(new ClashProxyLeaseRecord
        {
            Token = token, OwnerPid = owner.Id, OwnerStartedUtc = owner.StartTime.ToUniversalTime().Ticks,
            OwnerExecutable = Environment.ProcessPath ?? throw new IOException("无法识别应用程序路径。"),
            Applied = new(1, $"127.0.0.1:{port}", bypass, null, 0), Applying = true,
            KernelPid = kernel?.Id, KernelStartedUtc = kernel?.StartTime.ToUniversalTime().Ticks
        });
        try
        {
            var psi = new ProcessStartInfo(Store.WorkerPath) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("clash-proxy-watchdog");
            psi.ArgumentList.Add(token);
            using var watcher = Process.Start(psi) ?? throw new IOException("无法启动代理恢复守护进程。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(Coordinator.ReadyPath(token)))
            {
                if (watcher.HasExited) throw new IOException("代理恢复守护进程未就绪，未修改系统代理。");
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
            Coordinator.Apply(lease.Token);
        }
        catch
        {
            Coordinator.Release(token);
            throw;
        }
    }

    public static bool RestoreOwned(int? kernelPid = null, long? kernelStartedUtc = null) => Coordinator.Exclusive(() =>
    {
        var lease = Coordinator.Read();
        if (lease is null || lease.Released || lease.OwnerPid != Environment.ProcessId) return false;
        if (kernelPid is not null && (lease.KernelPid != kernelPid || lease.KernelStartedUtc != kernelStartedUtc)) return false;
        using var owner = Process.GetCurrentProcess();
        if (lease.OwnerStartedUtc != owner.StartTime.ToUniversalTime().Ticks) return false;
        return Coordinator.Release(lease.Token);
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
        var lease = Coordinator.Read() ?? throw new IOException("找不到代理接管记录。");
        var expectedApp = Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe");
        if (lease.Token != token || lease.Released || !Path.GetFullPath(lease.OwnerExecutable).Equals(expectedApp, StringComparison.OrdinalIgnoreCase)
            || !SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, expectedApp))
            throw new IOException("代理接管记录的应用程序身份无法验证。");
        File.WriteAllText(Coordinator.ReadyPath(token), "ready", Encoding.UTF8);
        try
        {
            while (SameProcess(lease.OwnerPid, lease.OwnerStartedUtc, expectedApp)
                && (lease.KernelPid is not int pid || SameProcess(pid, lease.KernelStartedUtc ?? 0, null)))
            {
                await Task.Delay(250).ConfigureAwait(false);
                var current = Coordinator.Read();
                if (current?.Token != token || current.Released) return;
            }
            Coordinator.Release(token);
        }
        finally { File.Delete(Coordinator.ReadyPath(token)); }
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
