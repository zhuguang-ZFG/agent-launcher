using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

// One session belongs to the application, so a closed management window does not stop the gateway.
internal sealed class ApiHubSession : IAsyncDisposable
{
    internal ApiHubStore Store { get; }
    internal ApiHubState State { get; private set; }
    internal ApiHubBrowser Browser { get; }
    internal ApiHubClient Client { get; }
    internal ApiHubLocalGateway? Gateway { get; private set; }
    internal ApiHubAutoCheckInScheduler? AutoCheckInScheduler { get; private set; }
    internal bool IsRunning => Gateway?.IsRunning == true;
    internal string ClientConfigurationRoot { get; }
    internal GatewayUsageLedgerStore UsageLedger { get; }
    internal ApiHubAdminStore AdminStore { get; }
    internal ApiHubManagedClientCredentials ClientCredentials { get; }
    private readonly string sessionRoot;
    internal event Action<HubAutoCheckInBatchResult>? SummaryUpdated;
    private readonly SemaphoreSlim saveLock = new(1, 1);
    private readonly SemaphoreSlim gatewayLifecycle = new(1, 1);
    private readonly SemaphoreSlim shutdownLock = new(1, 1);
    private readonly SemaphoreSlim initializeLock = new(1, 1);
    private volatile bool stopping;
    private bool disposed;
    private bool initialized;

    internal string AutoCheckInStateText =>
        State.AutoCheckIn.Enabled
            ? $"已开启 · 每 {State.AutoCheckIn.IntervalMinutes} 分钟"
            : "已关闭";

    internal ApiHubSession(string root, IApiHubTransport? transport = null, ApiHubBrowser? browser = null)
    {
        Store = new(root);
        sessionRoot = System.IO.Path.GetFullPath(root);
        UsageLedger = new(sessionRoot);
        AdminStore = new(sessionRoot);
        ClientCredentials = new(sessionRoot);
        ClientConfigurationRoot = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), "client-config-transactions");
        State = Store.Load();
        Browser = browser ?? new(Store.ProfilesDirectory);
        Client = new(transport ?? Browser);
    }

    internal static bool ShouldAutoStartAtLaunch(string root, out string? diagnosticError)
    {
        diagnosticError = null;
        var fullRoot = System.IO.Path.GetFullPath(root);
        var primary = System.IO.Path.Combine(fullRoot, "api-hub.json");
        var backup = primary + ".bak";
        if (!System.IO.File.Exists(primary) && !System.IO.File.Exists(backup)) return false;
        try
        {
            return new ApiHubStore(fullRoot).Load().AutoCheckIn.Enabled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnosticError = ex.Message;
            return false;
        }
    }

    internal async Task InitializeAsync(CancellationToken ct = default)
    {
        if (stopping || disposed || initialized) return;
        await initializeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stopping || disposed || initialized) return;
            EnsureScheduler();
            if (State.AutoCheckIn.Enabled)
            {
                await AutoCheckInScheduler!.StartAsync(
                    TimeSpan.FromMinutes(State.AutoCheckIn.IntervalMinutes),
                    runImmediately: State.AutoCheckIn.CheckInOnStartup,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            initialized = true;
        }
        finally { initializeLock.Release(); }
    }

    private void EnsureScheduler()
    {
        if (AutoCheckInScheduler is not null) return;
        AutoCheckInScheduler = new ApiHubAutoCheckInScheduler(
            () => State.Accounts.Select(a => a.Copy()).ToArray(),
            Client, windowPolicyProvider: () => State.AutoCheckIn.WindowPolicy?.Copy());
        AutoCheckInScheduler.SummaryUpdated += OnSchedulerSummaryUpdated;
    }

    private async void OnSchedulerSummaryUpdated(HubAutoCheckInBatchResult batch)
    {
        try
        {
            if (!stopping)
            {
                await SaveAsync(state =>
                {
                    foreach (var site in batch.Summary.Sites)
                    {
                        var target = state.Accounts.FirstOrDefault(a => a.Id == site.AccountId);
                        if (target is not null && site.LastCheckedAt is not null)
                        {
                            target.LastStatus = site.LastStatus;
                            target.LastCheckedAt = site.LastCheckedAt;
                            target.CheckInPeriodEndsAt = site.CheckInPeriodEndsAt;
                        }
                    }
                });
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Ignore transient persistence failures during background check-in ticks.
        }
        SummaryUpdated?.Invoke(batch);
    }

    internal async Task UpdateAutoCheckInAsync(HubAutoCheckInSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        await SaveAsync(state => state.AutoCheckIn = settings.Copy());
        EnsureScheduler();
        await AutoCheckInScheduler!.StopAsync();
        if (State.AutoCheckIn.Enabled && !stopping)
        {
            await AutoCheckInScheduler.StartAsync(
                TimeSpan.FromMinutes(State.AutoCheckIn.IntervalMinutes),
                runImmediately: State.AutoCheckIn.CheckInOnStartup,
                cancellationToken: ct);
        }
    }

    internal ApiHubEcosystemManager EcosystemManager(string claudeDir, string codexHome) =>
        new(System.IO.Path.Combine(ClientConfigurationRoot, "ecosystem"), claudeDir, codexHome);

    internal HubClientConnection ResolveClientConnection(HubClientProfile profile, Func<Guid, string, string, string>? resolveLocalKey = null)
    {
        profile.Validate();
        HubClientConnection connection;
        if (profile.UseLocalGateway)
        {
            if (!IsRunning) throw new InvalidOperationException("请先启动本机聚合，再应用此客户端配置。");
            if (!State.LocalGateway.Upstreams.Any(upstream => upstream.Enabled && upstream.Protocol is "anthropic" or "openai" && upstream.Models.ContainsKey(profile.Model)))
                throw new InvalidOperationException("本机聚合没有此模型的已启用 Anthropic 或 OpenAI 上游，请先添加对应模型映射。count_tokens 仅支持原生 Anthropic 上游。");
            var key = resolveLocalKey is null ? ClientCredentials.Resolve(profile.Id, profile.Name, profile.Model, State.LocalGateway)
                : resolveLocalKey(profile.Id, profile.Name, profile.Model);
            connection = new() { BaseUrl = $"http://127.0.0.1:{State.LocalGateway.Port}", ApiKey = key, Model = profile.Model, AuthMode = profile.AuthMode };
        }
        else connection = new() { BaseUrl = profile.BaseUrl, ApiKey = Store.Unprotect(profile.EncryptedApiKey), Model = profile.Model, AuthMode = profile.AuthMode };
        connection.Validate(); return connection;
    }

    internal string ResolveCodexConnection(HubCodexProfile profile)
    {
        profile.Validate();
        if (profile.UseLocalGateway)
        {
            if (!IsRunning) throw new InvalidOperationException("请先启动本机聚合，再应用此 Codex 配置。");
            if (!State.LocalGateway.Upstreams.Any(upstream => upstream.Enabled && upstream.Protocol == "openai" && upstream.Models.ContainsKey(profile.Model)))
                throw new InvalidOperationException("本机聚合没有此模型的已启用 OpenAI 上游，请先添加对应模型映射。");
            return $"http://127.0.0.1:{State.LocalGateway.Port}/v1";
        }
        return HubUrls.Normalize(profile.BaseUrl);
    }

    internal ApiHubMcpSettings McpClaudeSettings(string claudeDir) =>
        new(System.IO.Path.Combine(ClientConfigurationRoot, "mcp"), claudeConfigPathOrDir: claudeDir);

    internal ApiHubMcpSettings McpCodexSettings(string codexHome) =>
        new(System.IO.Path.Combine(ClientConfigurationRoot, "mcp"), codexHome: codexHome);

    internal async Task SaveAsync(Action<ApiHubState> change)
    {
        await saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stopping) throw new InvalidOperationException("应用正在退出。");
            var next = State.Copy();
            change(next);
            next.Validate();
            await Task.Run(() => Store.Save(next)).ConfigureAwait(false);
            State = next;
        }
        finally
        {
            saveLock.Release();
        }
    }

    internal async Task StartAsync(CancellationToken ct)
    {
        await gatewayLifecycle.WaitAsync(ct);
        try
        {
            if (stopping) throw new InvalidOperationException("应用正在退出。");
            if (IsRunning) return;
            if (Gateway is not null) await Gateway.DisposeAsync();
            var gateway = new ApiHubLocalGateway(State.LocalGateway.Copy(), Store.Unprotect, sessionRoot, AdminStore);
            Gateway = gateway;
            try
            {
                await gateway.StartAsync(ct);
                if (stopping) { await gateway.DisposeAsync(); Gateway = null; throw new InvalidOperationException("应用正在退出。"); }
            }
            catch { await gateway.DisposeAsync(); Gateway = null; throw; }
        }
        finally { gatewayLifecycle.Release(); }
    }

    internal async Task<T> ApplyMigrationAsync<T>(Func<ApiHubStore, T> import)
    {
        ArgumentNullException.ThrowIfNull(import);
        await gatewayLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stopping) throw new InvalidOperationException("应用正在退出。");
            if (Gateway is not null) throw new InvalidOperationException("请先停止网关，再迁移配置。");
            await saveLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (stopping) throw new InvalidOperationException("应用正在退出。");
                // Import reads the durable state while all session saves and starts are excluded.
                try { return await Task.Run(() => import(Store)).ConfigureAwait(false); }
                finally { State = await Task.Run(Store.Load).ConfigureAwait(false); }
            }
            finally { saveLock.Release(); }
        }
        finally { gatewayLifecycle.Release(); }
    }

    internal Task ApplyMigrationAsync(Action<ApiHubStore> import) => ApplyMigrationAsync(store => { import(store); return true; });

    internal Task AcceptMigratedUserAsync(ApiHubAdminAcceptMigration request) => ApplyMigrationAsync(_ => AdminStore.AcceptMigration(request));
    internal Task ReconcileUserUsageAsync(Guid userId, ApiHubAdminUsage lifetime, ApiHubAdminUsage today) =>
        ApplyMigrationAsync(_ => AdminStore.ReconcileUser(userId, lifetime, today));

    internal async Task StopAsync()
    {
        await gatewayLifecycle.WaitAsync();
        try { if (Gateway is not null) { await Gateway.DisposeAsync(); Gateway = null; } }
        finally { gatewayLifecycle.Release(); }
    }

    internal async Task ReconcileGatewayUsageAsync(long inputTokens, long outputTokens, decimal totalUsd)
    {
        await gatewayLifecycle.WaitAsync();
        try
        {
            if (stopping) throw new InvalidOperationException("应用正在退出。");
            if (Gateway is not null) throw new InvalidOperationException("请先停止网关，再核对上游账单并登记今日总额。");
            await Task.Run(() => UsageLedger.ReconcileToday(inputTokens, outputTokens, totalUsd));
        }
        finally { gatewayLifecycle.Release(); }
    }

    internal async Task ReconcileTokenUsageAsync(Guid tokenId, ApiHubAdminUsage lifetime, ApiHubAdminUsage today)
    {
        await gatewayLifecycle.WaitAsync();
        try
        {
            if (stopping) throw new InvalidOperationException("应用正在退出。");
            if (Gateway is not null) throw new InvalidOperationException("请先停止网关，再核对令牌账单。");
            await Task.Run(() => AdminStore.Reconcile(tokenId, lifetime, today));
        }
        finally { gatewayLifecycle.Release(); }
    }

    internal void RequestStop()
    {
        stopping = true;
        AutoCheckInScheduler?.RequestStop();
        Gateway?.RequestStop();
        Browser.RequestStop();
    }

    public async ValueTask DisposeAsync()
    {
        stopping = true;
        Gateway?.RequestStop();
        await shutdownLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            await initializeLock.WaitAsync().ConfigureAwait(false);
            initializeLock.Release();
            if (AutoCheckInScheduler is not null)
            {
                AutoCheckInScheduler.SummaryUpdated -= OnSchedulerSummaryUpdated;
                await AutoCheckInScheduler.DisposeAsync().ConfigureAwait(false);
                AutoCheckInScheduler = null;
            }
            // An accepted SaveAsync publishes both the durable file and State before shutdown completes.
            await saveLock.WaitAsync().ConfigureAwait(false);
            saveLock.Release();
            await StopAsync().ConfigureAwait(false); await Browser.DisposeAsync().ConfigureAwait(false);
            await initializeLock.WaitAsync().ConfigureAwait(false);
            try { disposed = true; }
            finally { initializeLock.Release(); }
        }
        finally { shutdownLock.Release(); }
    }
}
