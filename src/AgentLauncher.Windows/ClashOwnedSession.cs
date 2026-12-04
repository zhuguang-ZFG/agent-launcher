using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ClashOwnedSession : IAsyncDisposable
{
    private readonly ClashRuntimeProfile runtime;
    private readonly ManagedToolProcess kernel;
    private readonly string executable;
    private readonly string secret;
    private readonly int kernelPid;
    private readonly long kernelStartedUtc;
    private readonly Action<int, long> restoreProxy;
    private readonly SemaphoreSlim disposal = new(1, 1);
    private string effectiveConfig;
    private bool disposalStarted;
    private bool kernelStopped;
    private bool proxyReleased;
    private bool kernelDisposed;
    private bool controllerDisposed;
    private bool disposed;
    public ClashControllerClient Controller { get; }
    public ClashProfileEntry Profile { get; private set; }
    public int MixedPort { get; }
    public int ControllerPort => Controller.Port;
    public string Mode { get; private set; }
    public Process Process => kernel.Process;
    public Task<int> Completion => kernel.Completion;
    public string RuntimeDirectory => runtime.DirectoryPath;

    private ClashOwnedSession(string executable, ClashRuntimeProfile runtime, ManagedToolProcess kernel, ClashControllerClient controller,
        ClashProfileEntry profile, string effectiveConfig, string secret, int mixedPort, string mode, Action<int, long> restoreProxy)
    {
        this.executable = executable; this.runtime = runtime; this.kernel = kernel; Controller = controller; Profile = profile;
        this.effectiveConfig = effectiveConfig; this.secret = secret; MixedPort = mixedPort; Mode = mode; this.restoreProxy = restoreProxy;
        kernelPid = kernel.Process.Id; kernelStartedUtc = kernel.Process.StartTime.ToUniversalTime().Ticks;
    }

    public static Task<ClashOwnedSession> StartAsync(string executable, ClashProfileEntry profile, int mixedPort, int controllerPort,
        string mode = "rule", Action<string>? log = null, CancellationToken ct = default)
        => StartCoreAsync(executable, profile, mixedPort, controllerPort, mode, log, p => ClashRuntimeProfile.PrepareAsync(p, ct),
            (pid, started) => ClashProxyLease.RestoreOwned(pid, started), ct);

    private static async Task<ClashOwnedSession> StartCoreAsync(string executable, ClashProfileEntry profile, int mixedPort, int controllerPort,
        string mode, Action<string>? log, Func<ClashProfileEntry, Task<ClashRuntimeProfile>> prepare, Action<int, long> restoreProxy, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException("请选择已安装的 Mihomo 内核。", executable);
        EnsurePortsAvailable(mixedPort, controllerPort);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var content = ClashConfigComposer.Compose(ClashProfileMaterializer.ReadEffectiveSource(profile), mixedPort, controllerPort, secret, mode);
        var runtime = await prepare(profile with { EncryptedConfig = ClashProfileSecrets.Protect(content) }).ConfigureAwait(false);
        ManagedToolProcess? process = null; ClashControllerClient? controller = null;
        try
        {
            ClashGeoDataAssets.CopyAvailable(Path.Combine(Store.Root, "clash-assets"), runtime.DirectoryPath);
            await ValidateAsync(executable, runtime.DirectoryPath, runtime.ConfigPath, ct).ConfigureAwait(false);
            process = new ManagedToolProcess(StartInfo(executable, runtime.DirectoryPath, runtime.ConfigPath), text => log?.Invoke(SanitizeLog(text, secret)));
            controller = new ClashControllerClient(controllerPort, secret);
            var session = new ClashOwnedSession(executable, runtime, process, controller, profile, content, secret, mixedPort, mode, restoreProxy);
            await session.WaitReadyAsync(ct).ConfigureAwait(false);
            await session.RestoreSelectionsAsync(profile, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (process is not null) await process.DisposeAsync().ConfigureAwait(false);
            controller?.Dispose(); runtime.Dispose(); throw;
        }
    }

    private static ProcessStartInfo StartInfo(string executable, string directory, string config, bool validate = false)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory };
        start.ArgumentList.Add("-d"); start.ArgumentList.Add(directory);
        start.ArgumentList.Add("-f"); start.ArgumentList.Add(config);
        if (validate) start.ArgumentList.Add("-t");
        // Do not inherit a broad path exemption from another proxy tool.
        start.Environment.Remove("SAFE_PATHS");
        return start;
    }

    private static async Task ValidateAsync(string executable, string directory, string config, CancellationToken ct)
    {
        await using var validation = new ManagedToolProcess(StartInfo(executable, directory, config, true));
        var exit = await validation.Completion.WaitAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        if (exit != 0) throw new InvalidDataException($"Mihomo 配置验证失败（退出码 {exit}），当前运行配置未更改。请检查节点、规则和资源文件。");
    }

    private async Task WaitReadyAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (Completion.IsCompleted) throw new IOException("Mihomo 在 Controller 就绪前退出，请检查端口和配置资源。");
            try
            {
                _ = await Controller.VersionAsync(deadline.Token).ConfigureAwait(false);
                var config = await Controller.ConfigsAsync(deadline.Token).ConfigureAwait(false);
                if (config.GetProperty("mixed-port").GetInt32() != MixedPort || config.GetProperty("allow-lan").GetBoolean()
                    || (config.TryGetProperty("tun", out var tun) && tun.TryGetProperty("enable", out var enable) && enable.GetBoolean()))
                    throw new InvalidDataException("内核运行配置未通过端口与隔离检查。");
                return;
            }
            catch (HttpRequestException) { await Task.Delay(100, deadline.Token).ConfigureAwait(false); }
        }
    }

    public async Task SwitchProfileAsync(ClashProfileEntry profile, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposalStarted, this);
        if (Completion.IsCompleted) throw new IOException("内核已经退出，无法热切换。");
        var candidate = ClashConfigComposer.Compose(ClashProfileMaterializer.ReadEffectiveSource(profile), MixedPort, ControllerPort, secret, Mode);
        var candidatePath = Path.Combine(runtime.DirectoryPath, "candidate.yaml");
        await File.WriteAllTextAsync(candidatePath, candidate, new UTF8Encoding(false), ct).ConfigureAwait(false);
        try
        {
            await ValidateAsync(executable, runtime.DirectoryPath, candidatePath, ct).ConfigureAwait(false);
            try
            {
                await Controller.ReloadAsync(candidatePath, ct).ConfigureAwait(false);
                await WaitReadyAsync(ct).ConfigureAwait(false);
                await RestoreSelectionsAsync(profile, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(runtime.ConfigPath, candidate, new UTF8Encoding(false), ct).ConfigureAwait(false);
                effectiveConfig = candidate; Profile = profile;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    await File.WriteAllTextAsync(runtime.ConfigPath, effectiveConfig, new UTF8Encoding(false), CancellationToken.None).ConfigureAwait(false);
                    await Controller.ReloadAsync(runtime.ConfigPath).ConfigureAwait(false);
                    await WaitReadyAsync(CancellationToken.None).ConfigureAwait(false);
                    await RestoreSelectionsAsync(Profile, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollback) when (rollback is not OutOfMemoryException)
                {
                    await DisposeAsync().ConfigureAwait(false);
                    throw new IOException("配置切换失败且回滚无法确认；已停止本应用内核并恢复所拥有的系统代理。", new AggregateException(ex, rollback));
                }
                throw new IOException("配置切换失败；已重新加载上一份配置。", ex);
            }
        }
        finally { if (File.Exists(candidatePath)) File.Delete(candidatePath); }
    }

    public async Task SetModeAsync(string mode, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposalStarted, this);
        var updated = ClashConfigComposer.Compose(effectiveConfig, MixedPort, ControllerPort, secret, mode);
        await Controller.SetModeAsync(mode, ct).ConfigureAwait(false);

        JsonElement reply;
        try { reply = await Controller.ConfigsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException))
        {
            throw new IOException("内核已接收模式请求，但无法核对实际模式，未保存。" + ex.Message, ex);
        }
        var actual = reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("mode", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (actual is not ("rule" or "global" or "direct"))
            throw new InvalidDataException("内核未报告可识别的运行模式，未保存。请核对内核状态。");
        if (actual != mode)
            throw new InvalidDataException($"内核报告「{actual}」，不是所选的「{mode}」。未保存。");

        Mode = actual;
        effectiveConfig = updated;
        try { await File.WriteAllTextAsync(runtime.ConfigPath, updated, new UTF8Encoding(false), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"本次运行使用「{actual}」，但临时配置未保存；下次启动设置未修改。{ex.Message}", ex);
        }
    }

    private async Task RestoreSelectionsAsync(ClashProfileEntry profile, CancellationToken ct)
    {
        if (profile.SelectedNodes.Count == 0) return;
        var proxies = await Controller.ProxiesAsync(ct).ConfigureAwait(false);
        foreach (var pair in profile.SelectedNodes)
            if (proxies.Groups.Any(g => g.Name == pair.Key && g.AllNodes.Contains(pair.Value)))
                await Controller.SelectProxyAsync(pair.Key, pair.Value, ct).ConfigureAwait(false);
    }

    public static async Task ValidateProfileAsync(string executable, ClashProfileEntry profile, CancellationToken ct = default)
    {
        var content = ClashConfigComposer.Compose(ClashProfileMaterializer.ReadEffectiveSource(profile), 18081, 19091, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        using var runtime = await ClashRuntimeProfile.PrepareAsync(profile with { EncryptedConfig = ClashProfileSecrets.Protect(content) }, ct).ConfigureAwait(false);
        ClashGeoDataAssets.CopyAvailable(Path.Combine(Store.Root, "clash-assets"), runtime.DirectoryPath);
        await ValidateAsync(executable, runtime.DirectoryPath, runtime.ConfigPath, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // Closing and owner-driven Closed may overlap. Preserve completed stages so
        // a locked runtime file can be retried after the Process object is disposed.
        await disposal.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposalStarted = true;
            if (!kernelStopped) { await kernel.StopAsync().ConfigureAwait(false); kernelStopped = true; }
            if (!proxyReleased) { restoreProxy(kernelPid, kernelStartedUtc); proxyReleased = true; }
            if (!kernelDisposed) { await kernel.DisposeAsync().ConfigureAwait(false); kernelDisposed = true; }
            if (!controllerDisposed) { Controller.Dispose(); controllerDisposed = true; }
            runtime.Dispose();
            disposed = true;
        }
        finally { disposal.Release(); }
    }

    private static void EnsurePortsAvailable(int mixed, int controller)
    {
        if (mixed is < 1024 or > 65535 || controller is < 1024 or > 65535 || mixed == controller) throw new ArgumentException("需要两个不同的 1024–65535 端口。");
        using var mixedTcp = Bind(mixed, SocketType.Stream, ProtocolType.Tcp, "混合端口");
        using var mixedUdp = Bind(mixed, SocketType.Dgram, ProtocolType.Udp, "混合端口");
        using var controllerTcp = Bind(controller, SocketType.Stream, ProtocolType.Tcp, "Controller");

        static Socket Bind(int port, SocketType type, ProtocolType protocol, string role)
        {
            var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                if (type == SocketType.Stream) socket.Listen(1);
                return socket;
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                throw new IOException($"无法绑定{role} {protocol.ToString().ToUpperInvariant()} 127.0.0.1:{port}。端口可能已占用或被系统保留，请选择其他端口；现有代理未更改。", ex);
            }
        }
    }

    public static string SanitizeLog(string text, string secret = "")
    {
        if (secret.Length > 0) text = text.Replace(secret, "[密钥已隐藏]", StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"https?://[^\s\""']+", "[URL 已隐藏]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(text, @"(?i)(password|secret|token|authorization)(\s*[:=]\s*)[^\s,}]+", "$1$2[已隐藏]");
    }

#if INTEGRATION_TESTS
    public static async Task ValidateForTestingAsync(string executable, ClashProfileEntry profile, string dataRoot, string? geoDataSource = null)
    {
        var content = ClashConfigComposer.Compose(ClashProfileMaterializer.ReadEffectiveSource(profile), 18081, 19091, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        using var runtime = ClashRuntimeProfile.CreateForTesting(profile with { EncryptedConfig = ClashProfileSecrets.Protect(content) }, dataRoot);
        if (geoDataSource is not null) ClashGeoDataAssets.CopyAvailable(geoDataSource, runtime.DirectoryPath);
        await ValidateAsync(executable, runtime.DirectoryPath, runtime.ConfigPath, CancellationToken.None).ConfigureAwait(false);
    }

    public static Task<ClashOwnedSession> StartForTestingAsync(string executable, ClashProfileEntry profile, int mixed, int controller, string dataRoot, Action<string>? log = null,
        Action<int, long>? restoreProxy = null)
        => StartCoreAsync(executable, profile, mixed, controller, "rule", log, p => Task.FromResult(ClashRuntimeProfile.CreateForTesting(p, dataRoot)),
            restoreProxy ?? ((_, _) => { }), CancellationToken.None);
#endif
}
