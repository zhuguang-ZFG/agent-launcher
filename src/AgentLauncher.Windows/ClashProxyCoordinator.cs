using System.Security.Cryptography;
using System.Text;

namespace AgentLauncher.Windows;

// Both production workspaces and isolated fixtures use the same persisted lease state machine.
internal sealed class ClashProxyCoordinator
{
    private readonly string root;
    private readonly string[] legacyPaths;
    private readonly Func<SystemProxySnapshot> readProxy;
    private readonly Action<SystemProxySnapshot> writeProxy;
    private readonly Func<ClashProxyLeaseRecord, bool> ownerAlive;
    internal string LeasePath => Path.Combine(root, "clash-proxy-lease.json");
    internal string MutexName { get; }

    internal static ClashProxyCoordinator ForUser(string userRoot, string userIdentity, string workspaceRoot,
        Func<SystemProxySnapshot> readProxy, Action<SystemProxySnapshot> writeProxy, Func<ClashProxyLeaseRecord, bool> ownerAlive)
        => new(Path.Combine(userRoot, "system-proxy"), userIdentity,
            [Path.Combine(workspaceRoot, "clash-proxy-lease.json"), Path.Combine(userRoot, "clash-proxy-lease.json")],
            readProxy, writeProxy, ownerAlive);

    internal ClashProxyCoordinator(string root, string userIdentity, string[] legacyPaths,
        Func<SystemProxySnapshot> readProxy, Action<SystemProxySnapshot> writeProxy, Func<ClashProxyLeaseRecord, bool> ownerAlive)
    {
        this.root = Path.GetFullPath(root);
        this.legacyPaths = legacyPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !path.Equals(LeasePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        this.readProxy = readProxy; this.writeProxy = writeProxy; this.ownerAlive = ownerAlive;
        // Global also coordinates separate Windows sessions belonging to the same SID.
        // The root is fixed per user in production; fixtures supply a private namespace.
        MutexName = @"Global\AgentLauncher-proxy-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(userIdentity + "\n" + this.root.ToUpperInvariant())));
    }

    internal string ReadyPath(string token) => Path.Combine(root, "clash-proxy-watch-" + token + ".ready");

    internal T Exclusive<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, MutexName);
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(3)); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("系统代理正在由另一个窗口更新，请稍后重试。");
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }

    internal ClashProxyLeaseRecord? Read() => Exclusive(() => Store.Read<ClashProxyLeaseRecord>(LeasePath));

    internal ClashProxyLeaseRecord Reserve(ClashProxyLeaseRecord created) => Exclusive(() =>
    {
        var previous = Store.Read<ClashProxyLeaseRecord>(LeasePath);
        if (previous is { Released: false } && ownerAlive(previous))
            throw new IOException("系统代理已有活动接管。请先在拥有它的代理中心中恢复原代理。");
        var legacy = legacyPaths.Select(path => (Path: path, Lease: Store.Read<ClashProxyLeaseRecord>(path)))
            .Where(item => item.Lease is { Released: false }).ToArray();
        // Do not adopt an old workspace lease while its old watchdog is still active.
        if (legacy.Any(item => ownerAlive(item.Lease!)))
            throw new IOException("旧版窗口仍持有系统代理。请先在旧窗口恢复系统代理并关闭它，再重试。");
        if (previous is { Released: false }) ReleaseRecord(previous, LeasePath);
        foreach (var item in legacy) ReleaseRecord(item.Lease!, item.Path);
        created.Original = readProxy(); created.Applying = true; created.Released = false;
        Store.Save(LeasePath, created);
        return created;
    });

    internal void Apply(string token) => Exclusive(() =>
    {
        var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
        if (current?.Token != token || current.Released) throw new IOException("代理接管已失效。");
        if (readProxy() != current.Original)
            throw new IOException("准备期间系统代理被其它程序修改，请重新检查后再接管。");
        writeProxy(current.Applied);
        current.Applying = false; Store.Save(LeasePath, current);
        return true;
    });

    internal bool Release(string token) => Exclusive(() =>
    {
        var current = Store.Read<ClashProxyLeaseRecord>(LeasePath);
        return current is { Released: false } && current.Token == token && ReleaseRecord(current, LeasePath);
    });

    private bool ReleaseRecord(ClashProxyLeaseRecord lease, string path)
    {
        var restored = ClashProxyLease.Restore(lease, readProxy, writeProxy, value => Store.Save(path, value));
        lease.Released = true; Store.Save(path, lease);
        return restored;
    }
}
