using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ApiHubLocalGateway : IAsyncDisposable
{
    private const int MaximumConnections = 16;
    private const int MaximumHeaderBytes = 16 * 1024;
    private const int MaximumBodyBytes = 8 * 1024 * 1024;
    private const long MaximumResponseBytes = 64L * 1024 * 1024;
    private const int MaximumUsageCaptureBytes = 1024 * 1024;
    private const int MaximumUsageLogs = 500;
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(30);
    private readonly HubLocalGatewaySettings settings;
    private readonly Func<string, string> unprotect;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly object usageSync = new();
    private readonly Queue<HubUsageLogEntry> usageLogs = new();
    private readonly GatewayUsageLedgerStore usageLedger;
    private readonly ApiHubAdminStore? adminStore;
    private Runtime? runtime;
    private bool disposed;

    public ApiHubLocalGateway(HubLocalGatewaySettings settings, Func<string, string> unprotect, string? usageLedgerDirectory = null, ApiHubAdminStore? adminStore = null)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.unprotect = unprotect ?? throw new ArgumentNullException(nameof(unprotect));
        usageLedger = usageLedgerDirectory is null ? new() : new(usageLedgerDirectory);
        this.adminStore = adminStore;
    }

    public bool IsRunning => runtime is { Stopping.IsCancellationRequested: false } current && !current.Accepting.IsCompleted;
    public string BaseUrl => $"http://127.0.0.1:{runtime?.Port ?? settings.Port}/v1";
    public string AnthropicBaseUrl => $"http://127.0.0.1:{runtime?.Port ?? settings.Port}";

    public HubUpstreamHealth[] GetUpstreamHealth() => runtime?.GetHealthSnapshot() ?? [];
    public void ResetUpstreamHealth() => runtime?.ResetHealth();
    public HubUsageLogEntry[] GetUsageLogs()
    {
        lock (usageSync) return usageLogs.ToArray();
    }

    public GatewayBudgetStatus GetBudgetStatus()
    {
        var status = usageLedger.GetStatus(runtime?.BudgetPolicy ?? settings.BudgetPolicy);
        return runtime?.AccountingFailed == true ? status with
        {
            Allowed = false, IsTripped = true, IsUsageKnown = false, IsCostKnown = false,
            ErrorCode = "budget_ledger_unavailable", Reason = "日账本结算失败；请停止网关，修复存储并核对上游账单后重启。"
        } : status;
    }

    private void RecordUsage(HubUsageLogEntry entry)
    {
        lock (usageSync)
        {
            if (usageLogs.Count >= MaximumUsageLogs) usageLogs.Dequeue();
            usageLogs.Enqueue(entry);
        }
    }
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsRunning) return;
            await StopCoreAsync().ConfigureAwait(false);
            settings.Validate();
            adminStore?.Initialize();
            if (adminStore?.IsMigrationPending == true) throw new InvalidDataException("New API 迁移尚未完成；请重新导入原来源以恢复。");
            if (settings.BudgetPolicy is { } budget && (budget.DailyTokenLimit is not null || budget.DailyUsdLimit is not null) && !usageLedger.IsPersistent)
                throw new InvalidDataException("启用预算必须指定持久日账本目录。");
            var key = unprotect(settings.EncryptedAccessKey);
            if (!ValidKey(key, 32)) throw new InvalidDataException("本机访问密钥无效，请重新生成密钥。");
            var routes = new Dictionary<(string Protocol, string Model), List<Route>>();
            var health = new List<UpstreamHealthState>();
            foreach (var upstream in settings.Upstreams.Where(upstream => upstream.Enabled))
            {
                var upstreamKey = unprotect(upstream.EncryptedApiKey);
                var overrides = upstream.EncryptedRequestOverrides.Length == 0 ? new ApiHubAdminRequestOverrides()
                    : JsonSerializer.Deserialize<ApiHubAdminRequestOverrides>(unprotect(upstream.EncryptedRequestOverrides), Store.Json)
                        ?? throw new InvalidDataException("请求覆盖规则为空。");
                overrides.Validate();
                if (!ValidKey(upstreamKey, 1)) throw new InvalidDataException("上游 API 密钥无效，请重新保存密钥。");
                var baseUrl = HubUrls.NormalizeUpstream(upstream.BaseUrl, upstream.AllowInsecureHttp);
                if (upstream.Protocol == "gemini")
                {
                    if (baseUrl.EndsWith("/v1beta", StringComparison.Ordinal))
                        baseUrl = baseUrl[..^"/v1beta".Length];
                }
                else
                {
                    if (!baseUrl.EndsWith("/v1", StringComparison.Ordinal)) baseUrl += "/v1";
                }
                var upstreamHealth = new UpstreamHealthState(upstream.Id, upstream.Name);
                health.Add(upstreamHealth);
                foreach (var model in upstream.Models)
                {
                    var keyTuple = (upstream.Protocol, model.Key);
                    if (!routes.TryGetValue(keyTuple, out var list))
                    {
                        list = [];
                        routes[keyTuple] = list;
                    }
                    list.Add(new Route(upstreamHealth, upstream.Protocol, baseUrl, upstreamKey, model.Value, upstream.AuthMode, overrides, upstream.Weight));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var next = new Runtime(settings.Port, KeyHash(key), routes, health, RecordUsage, usageLedger, adminStore, settings.RoutingStrategy, settings.BudgetPolicy?.Copy(), cancellationToken);
            try
            {
                next.Listener.Start(MaximumConnections);
                cancellationToken.ThrowIfCancellationRequested();
                next.Accepting = AcceptAsync(next);
                runtime = next;
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        RequestStop();
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    public void RequestStop()
    {
        var current = runtime;
        if (current is null) return;
        RequestStop(current);
    }

    private static void RequestStop(Runtime current)
    {
        // App.OnExit cannot await; cancellation closes active client sockets synchronously.
        try { current.Stopping.Cancel(); }
        catch (ObjectDisposedException) { }
        current.Listener.Stop();
    }

    private async Task StopCoreAsync()
    {
        var current = runtime;
        if (current is null) return;
        RequestStop(current);
        try { await current.Accepting.ConfigureAwait(false); }
        finally { runtime = null; current.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    private static bool ValidKey(string value, int minimum) => value is not null && value.Length >= minimum && value.Length <= 8192 && value.All(character => character is >= '!' and <= '~');

    private static byte[] KeyHash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task AcceptAsync(Runtime current)
    {
        // This accept loop alone owns the list; request continuations never mutate it.
        var active = new List<Task>();
        try
        {
            while (!current.Stopping.IsCancellationRequested)
            {
                var client = await current.Listener.AcceptTcpClientAsync(current.Stopping.Token).ConfigureAwait(false);
                client.NoDelay = true;
                foreach (var completed in active.Where(task => task.IsCompleted).ToArray())
                {
                    await completed.ConfigureAwait(false);
                    active.Remove(completed);
                }
                if (active.Count < MaximumConnections) active.Add(ServeAsync(current, client));
                else
                {
                    using (client)
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(current.Stopping.Token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(2));
                        await TryErrorAsync(client.GetStream(), 503, "gateway_busy", timeout.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (current.Stopping.IsCancellationRequested) { }
        catch (SocketException) when (current.Stopping.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (current.Stopping.IsCancellationRequested) { }
        finally
        {
            current.Stopping.Cancel();
            current.Listener.Stop();
            await Task.WhenAll(active).ConfigureAwait(false);
        }
    }

    private static async Task ServeAsync(Runtime current, TcpClient client)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(current.Stopping.Token))
        {
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var stream = client.GetStream();
            using var closeOnStop = current.Stopping.Token.Register(client.Dispose);
            var responseStarted = false;
            var anthropic = false;
            Task? disconnect = null;
            Guid? pendingUsage = null;
            Guid? pendingTokenUsage = null;
            var submitted = false;
            var budgetHeld = false;
            void RecordRequestUsage(HubUsageLogEntry entry)
            {
                current.RecordUsage(entry);
                if (pendingTokenUsage is { } tokenId)
                {
                    try { current.AdminStore!.CompleteRequest(tokenId, entry); pendingTokenUsage = null; }
                    catch (Exception error) when (error is not OutOfMemoryException) { current.AccountingFailed = true; }
                }
                if (pendingUsage is not { } id) return;
                try { current.UsageLedger.CompleteRequest(id, entry); pendingUsage = null; }
                catch (Exception error) when (error is not OutOfMemoryException) { current.AccountingFailed = true; }
            }
            try
            {
                Request request;
                using (var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    headerTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    request = await ReadHeadersAsync(stream, headerTimeout.Token).ConfigureAwait(false);
                }
                anthropic = request.IsAnthropic;
                ValidateRequest(current, request);
                byte[] body;
                using (var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    bodyTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                    body = await ReadBodyAsync(stream, request, bodyTimeout.Token).ConfigureAwait(false);
                }
                // One request per TCP connection. EOF or pipelining cancels upstream work.
                disconnect = WatchDisconnectAsync(stream, deadline);
                if (request.IsAdmin)
                {
                    if (request.Principal is not { } admin || current.AdminStore is null) throw new RequestFailure(403, "admin_required");
                    byte[] adminResponse;
                    try { adminResponse = ApiHubAdminApi.Execute(current.AdminStore, admin, request.Path, body); }
                    catch (ApiHubAdminException) { throw; }
                    catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
                    { throw new RequestFailure(400, "invalid_admin_request"); }
                    responseStarted = true;
                    await JsonResponseAsync(stream, 200, adminResponse, deadline.Token).ConfigureAwait(false); return;
                }
                if (request.Path == "/v1/models")
                {
                    responseStarted = true;
                    var modelList = request.Principal is { } principal ? ModelList(current.Routes, principal) : current.Models;
                    await JsonResponseAsync(stream, 200, modelList, deadline.Token).ConfigureAwait(false);
                    return;
                }
                var protocol = request.IsAnthropic ? "anthropic" : request.IsGemini ? "gemini" : "openai";
                var resolved = ResolveRoutes(current, protocol, request, body);
                using var parsedBody = resolved.ParsedBody;
                var imageRequest = request.Endpoint == "/v1/images/generations";
                var embeddingRequest = request.Endpoint == "/v1/embeddings";
                long? expectedImages = imageRequest ? parsedBody!.RootElement.TryGetProperty("n", out var requestedCount) && requestedCount.ValueKind != JsonValueKind.Null ? requestedCount.GetInt64() : 1 : null;
                if (request.Principal is { } authorized) current.AdminStore!.AuthorizeModel(authorized.TokenId, resolved.ModelAlias);
                var now = DateTimeOffset.UtcNow;
                var authorizedRoutes = resolved.Routes.Where(route => request.Principal?.AllowedUpstreamIds is not { } allowed || allowed.Contains(route.Health.UpstreamId)).ToList();
                if (authorizedRoutes.Count == 0) throw new RequestFailure(403, "upstream_not_allowed");
                var healthyRoutes = authorizedRoutes.Where(route => route.Health.IsHealthy(now)).ToList();
                if (healthyRoutes.Count == 0)
                {
                    RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, resolved.Routes[0].UpstreamName, 503, 0, null, null, "upstream_unavailable"));
                    throw new RequestFailure(503, "upstream_unavailable");
                }
                if (current.RoutingStrategy == HubRoutingStrategy.LeastLatency && healthyRoutes.Count > 1)
                {
                    healthyRoutes = healthyRoutes
                        .Select((r, idx) => (Route: r, Index: idx, Health: r.Health.Snapshot(now)))
                        .OrderBy(x => x.Health.ConsecutiveFailures)
                        .ThenBy(x => x.Health.LastLatencyMs > 0 ? 0 : 1)
                        .ThenBy(x => x.Health.LastLatencyMs > 0 ? x.Health.LastLatencyMs : long.MaxValue)
                        .ThenBy(x => x.Index)
                        .Select(x => x.Route)
                        .ToList();
                }
                else if (current.RoutingStrategy == HubRoutingStrategy.Weighted && healthyRoutes.Count > 1)
                {
                    var snapshots = healthyRoutes
                        .Select((r, idx) => (Route: r, Index: idx, Health: r.Health.Snapshot(now)))
                        .ToList();
                    var minFailures = snapshots.Min(x => x.Health.ConsecutiveFailures);
                    var candidates = snapshots.Where(x => x.Health.ConsecutiveFailures == minFailures).ToList();
                    var winner = candidates.Count == 1
                        ? candidates[0].Route
                        : current.SelectWeightedRoute(candidates);
                    healthyRoutes = [winner, .. snapshots.Where(x => !ReferenceEquals(x.Route, winner)).Select(x => x.Route)];
                }

                // Never automatically replay a submitted request to another upstream after SendAsync begins.
                var route = healthyRoutes[0];
                if (current.RoutingStrategy == HubRoutingStrategy.Weighted && healthyRoutes.Count > 1)
                {
                    var selectedId = current.Weighted.Select(protocol + ":" + resolved.ModelAlias, healthyRoutes.Select(item => (item.Health.UpstreamId, item.Weight)).ToArray());
                    route = healthyRoutes.Single(item => item.Health.UpstreamId == selectedId);
                }
                {
                    var isCrossProtocolAnthropicToOpenAi = request.IsAnthropic && request.Endpoint == "/v1/messages" && route.Protocol == "openai";
                    var attemptBody = request.IsGemini
                        ? body
                        : isCrossProtocolAnthropicToOpenAi
                            ? ApiHubCrossProtocolTranslator.TranslateAnthropicToOpenAiRequest(resolved.ParsedBody!, route.Model)
                            : RewriteModel(resolved.ParsedBody!, route.Model);
                    if (route.Overrides.Parameters.Count > 0)
                    {
                        var adjusted = JsonNode.Parse(attemptBody) as JsonObject ?? throw new RequestFailure(400, "invalid_request");
                        foreach (var pair in route.Overrides.Parameters) adjusted[pair.Key] = JsonNode.Parse(pair.Value.GetRawText());
                        attemptBody = JsonSerializer.SerializeToUtf8Bytes(adjusted);
                        if (attemptBody.Length > MaximumBodyBytes) throw new RequestFailure(413, "request_too_large");
                    }
                    var targetUri = request.IsGemini
                        ? route.BaseUrl + "/v1beta/models/" + Uri.EscapeDataString(route.Model) + request.GeminiAction + request.Query
                        : isCrossProtocolAnthropicToOpenAi
                            ? route.BaseUrl + "/chat/completions"
                            : route.BaseUrl + request.Path[3..];
                    using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, targetUri)
                    {
                        Version = HttpVersion.Version11,
                        VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                        Content = new ByteArrayContent(attemptBody)
                    };
                    if (request.IsGemini)
                    {
                        if (route.AuthMode == "api-key") upstreamRequest.Headers.Add("x-goog-api-key", route.Key);
                        else upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", route.Key);
                    }
                    else if (route.AuthMode == "api-key") upstreamRequest.Headers.Add("x-api-key", route.Key);
                    else upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", route.Key);
                    if (request.IsAnthropic && !isCrossProtocolAnthropicToOpenAi)
                    {
                        upstreamRequest.Headers.Add("anthropic-version", request.Headers["anthropic-version"]);
                        if (request.Headers.TryGetValue("anthropic-beta", out var beta)) upstreamRequest.Headers.Add("anthropic-beta", beta);
                    }
                    upstreamRequest.Headers.ConnectionClose = true;
                    upstreamRequest.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                    upstreamRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    foreach (var pair in route.Overrides.Headers)
                    {
                        upstreamRequest.Headers.Remove(pair.Key);
                        if (pair.Value.Length > 0) upstreamRequest.Headers.Add(pair.Key, pair.Value);
                    }

                    var inference = request.Endpoint != "/v1/messages/count_tokens";
                    if (inference && current.BudgetPolicy is { } policy && (policy.DailyTokenLimit is not null || policy.DailyUsdLimit is not null))
                    {
                        await current.BudgetSerial.WaitAsync(deadline.Token).ConfigureAwait(false);
                        budgetHeld = true;
                    }
                    if (inference && current.AccountingFailed) throw new RequestFailure(503, "budget_ledger_unavailable");
                    try { if (inference) pendingUsage = current.UsageLedger.BeginRequest(resolved.ModelAlias, current.BudgetPolicy, expectedImages: expectedImages); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        var status = current.UsageLedger.GetStatus(current.BudgetPolicy);
                        var code = error.Message is "budget_price_missing" or "budget_exceeded" or "budget_accounting_unknown" or "budget_image_price_missing" or "budget_usage_unit_unsupported" or "budget_price_unit_mismatch" ? error.Message
                            : status.ErrorCode.Length > 0 ? status.ErrorCode : "budget_ledger_unavailable";
                        RecordRequestUsage(new(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, "budget-guard", code == "budget_ledger_unavailable" ? 503 : 429, 0, null, null, code));
                        throw new RequestFailure(code == "budget_ledger_unavailable" ? 503 : 429, code);
                    }

                    if (inference && request.Principal is { } tokenPrincipal)
                    {
                        var price = GatewayBudgetGuard.MatchPricing(resolved.ModelAlias, current.BudgetPolicy?.Pricing ?? []);
                        pendingTokenUsage = current.AdminStore!.BeginRequest(tokenPrincipal.TokenId, resolved.ModelAlias, price, upstreamId: route.Health.UpstreamId, expectedImages: expectedImages);
                    }

                    var attemptSw = Stopwatch.StartNew();
                    HttpResponseMessage upstream;
                    try
                    {
                        using var upstreamTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        upstreamTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                        submitted = true;
                        upstream = await current.Client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, upstreamTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        attemptSw.Stop();
                        RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 504, attemptSw.ElapsedMilliseconds, null, null, "request_timeout"));
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        attemptSw.Stop();
                        route.Health.RecordFailure(attemptSw.ElapsedMilliseconds, "upstream_timeout", DateTimeOffset.UtcNow);
                        RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 504, attemptSw.ElapsedMilliseconds, null, null, "upstream_timeout"));
                        throw new RequestFailure(504, "request_timeout");
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or SocketException)
                    {
                        attemptSw.Stop();
                        route.Health.RecordFailure(attemptSw.ElapsedMilliseconds, "upstream_unavailable", DateTimeOffset.UtcNow);
                        RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 502, attemptSw.ElapsedMilliseconds, null, null, "upstream_unavailable"));
                        throw new RequestFailure(502, "upstream_unavailable");
                    }

                    using (upstream)
                    {
                        if (!upstream.IsSuccessStatusCode)
                        {
                            attemptSw.Stop();
                            var status = (int)upstream.StatusCode;
                            var errorStatus = status is >= 400 and <= 599 ? status : 502;
                            if (route.Overrides.ErrorStatusCodes.TryGetValue(errorStatus, out var mappedStatus)) errorStatus = mappedStatus;
                            var failoverStatus = status is 429 or 502 or 503 or 504;
                            var errorCode = failoverStatus ? "http_" + status : "upstream_error";
                            if (failoverStatus) route.Health.RecordFailure(attemptSw.ElapsedMilliseconds, errorCode, DateTimeOffset.UtcNow,
                                status == 429 && current.BudgetPolicy is { } cooldownPolicy ? TimeSpan.FromSeconds(cooldownPolicy.CooldownSecondsOn429) : null);
                            RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, errorStatus, attemptSw.ElapsedMilliseconds, null, null, errorCode));
                            throw new RequestFailure(errorStatus, "upstream_error");
                        }
                        if (upstream.Content.Headers.ContentLength > MaximumResponseBytes || upstream.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                        {
                            attemptSw.Stop();
                            RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 502, attemptSw.ElapsedMilliseconds, null, null, "unsupported_upstream_response"));
                            throw new RequestFailure(502, "unsupported_upstream_response");
                        }
                        var mediaType = upstream.Content.Headers.ContentType?.MediaType;
                        var isEventStream = mediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
                        if ((imageRequest || embeddingRequest) && isEventStream) throw new RequestFailure(502, "unsupported_upstream_response");
                        var contentType = isEventStream ? "text/event-stream" : "application/json";
                        var responseLatencyMs = attemptSw.ElapsedMilliseconds;
                        void RecordBodyFailure(string code)
                        {
                            if (!deadline.IsCancellationRequested)
                                route.Health.RecordFailure(attemptSw.ElapsedMilliseconds, code, DateTimeOffset.UtcNow);
                        }
                        if (isCrossProtocolAnthropicToOpenAi)
                        {
                            if (upstream.StatusCode == HttpStatusCode.NoContent)
                            {
                                attemptSw.Stop();
                                route.Health.RecordFailure(attemptSw.ElapsedMilliseconds, "unsupported_upstream_response", DateTimeOffset.UtcNow);
                                RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 502, attemptSw.ElapsedMilliseconds, null, null, "unsupported_upstream_response"));
                                throw new RequestFailure(502, "unsupported_upstream_response");
                            }

                            await using var translatedSource = await upstream.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                            if (isEventStream)
                            {
                                responseStarted = true;
                                await WriteAsync(stream, "HTTP/1.1 " + (int)upstream.StatusCode + " OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n\r\n", deadline.Token).ConfigureAwait(false);
                                string? translatedStreamError = null;
                                long? inTok = null;
                                long? outTok = null;
                                try
                                {
                                    (inTok, outTok) = await ApiHubCrossProtocolTranslator.TranslateOpenAiStreamToAnthropicAsync(translatedSource, stream, resolved.ModelAlias, MaximumResponseBytes, deadline.Token).ConfigureAwait(false);
                                    route.Health.RecordSuccess(responseLatencyMs);
                                }
                                catch (ApiHubCrossProtocolTranslator.UpstreamReadException ex)
                                {
                                    translatedStreamError = ex.Code;
                                    RecordBodyFailure(translatedStreamError);
                                    throw;
                                }
                                catch (InvalidDataException ex) when (ex.Message == "upstream_response_too_large")
                                {
                                    translatedStreamError = "upstream_response_too_large";
                                    RecordBodyFailure(translatedStreamError);
                                    throw new RequestFailure(502, "upstream_response_too_large");
                                }
                                catch (JsonException)
                                {
                                    translatedStreamError = "invalid_upstream_json";
                                    RecordBodyFailure(translatedStreamError);
                                    throw new RequestFailure(502, "invalid_upstream_json");
                                }
                                catch (Exception ex) when (ex is not OutOfMemoryException)
                                {
                                    translatedStreamError ??= ex is RequestFailure rf ? rf.Code : "stream_interrupted";
                                    throw;
                                }
                                finally
                                {
                                    attemptSw.Stop();
                                    RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, (int)upstream.StatusCode, attemptSw.ElapsedMilliseconds, inTok, outTok, translatedStreamError));
                                }
                                return;
                            }
                            else
                            {
                                using var buffered = new MemoryStream();
                                var readBuffer = new byte[16 * 1024];
                                while (true)
                                {
                                    using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                                    idleTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                                    var read = await translatedSource.ReadAsync(readBuffer, idleTimeout.Token).ConfigureAwait(false);
                                    if (read == 0) break;
                                    if (buffered.Length + read > MaximumResponseBytes)
                                    {
                                        attemptSw.Stop();
                                        RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 502, attemptSw.ElapsedMilliseconds, null, null, "upstream_response_too_large"));
                                        throw new RequestFailure(502, "upstream_response_too_large");
                                    }
                                    buffered.Write(readBuffer, 0, read);
                                }

                                byte[] translated;
                                long? inTok;
                                long? outTok;
                                try
                                {
                                    translated = ApiHubCrossProtocolTranslator.TranslateOpenAiToAnthropicResponse(buffered.ToArray(), resolved.ModelAlias, out inTok, out outTok);
                                }
                                catch (JsonException)
                                {
                                    attemptSw.Stop();
                                    RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 502, attemptSw.ElapsedMilliseconds, null, null, "invalid_upstream_json"));
                                    throw new RequestFailure(502, "invalid_upstream_json");
                                }

                                responseStarted = true;
                                attemptSw.Stop();
                                route.Health.RecordSuccess(attemptSw.ElapsedMilliseconds);
                                RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, (int)upstream.StatusCode, attemptSw.ElapsedMilliseconds, inTok, outTok, null));
                                await JsonResponseAsync(stream, (int)upstream.StatusCode, translated, deadline.Token).ConfigureAwait(false);
                                return;
                            }
                        }

                        responseStarted = true;
                        if (upstream.StatusCode == HttpStatusCode.NoContent)
                        {
                            attemptSw.Stop();
                            route.Health.RecordSuccess(responseLatencyMs);
                            RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, 204, attemptSw.ElapsedMilliseconds, null, null, null));
                            await WriteAsync(stream, "HTTP/1.1 204 No Content\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n", deadline.Token).ConfigureAwait(false);
                            return;
                        }
                        await WriteAsync(stream, "HTTP/1.1 " + (int)upstream.StatusCode + " OK\r\nContent-Type: " + contentType + "\r\nTransfer-Encoding: chunked\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n\r\n", deadline.Token).ConfigureAwait(false);
                        await using var source = await upstream.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                        var buffer = new byte[16 * 1024];
                        long total = 0;
                        MemoryStream? usageCapture = isEventStream ? null : new MemoryStream();
                        var usageCaptureLimit = imageRequest ? 16 * 1024 * 1024 : MaximumUsageCaptureBytes;
                        var eventUsage = isEventStream ? new GatewayTokenUsage(route.Protocol) : null;
                        string? streamError = null;
                        try
                        {
                            while (true)
                            {
                                using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                                idleTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                                int read;
                                try { read = await source.ReadAsync(buffer, idleTimeout.Token).ConfigureAwait(false); }
                                catch (Exception error) when (!deadline.IsCancellationRequested && (error is IOException or HttpRequestException or OperationCanceledException))
                                {
                                    streamError = error is OperationCanceledException ? "upstream_timeout" : "stream_interrupted";
                                    RecordBodyFailure(streamError);
                                    throw;
                                }
                                if (read == 0) break;
                                total += read;
                                if (total > (imageRequest ? 16 * 1024 * 1024 : MaximumResponseBytes))
                                {
                                    streamError = "upstream_response_too_large";
                                    RecordBodyFailure(streamError);
                                    throw new RequestFailure(502, "upstream_response_too_large");
                                }
                                eventUsage?.Append(buffer.AsSpan(0, read));
                                if (usageCapture is not null && usageCapture.Length + read <= usageCaptureLimit)
                                    usageCapture.Write(buffer, 0, read);
                                else if (usageCapture is not null)
                                {
                                    usageCapture.Dispose();
                                    usageCapture = null;
                                }
                                await WriteAsync(stream, read.ToString("x", CultureInfo.InvariantCulture) + "\r\n", deadline.Token).ConfigureAwait(false);
                                await stream.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                                await WriteAsync(stream, "\r\n", deadline.Token).ConfigureAwait(false);
                            }
                            route.Health.RecordSuccess(responseLatencyMs);
                            await WriteAsync(stream, "0\r\n\r\n", deadline.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            streamError ??= ex is RequestFailure rf ? rf.Code : "stream_interrupted";
                            throw;
                        }
                        finally
                        {
                            attemptSw.Stop();
                            var (inputTokens, outputTokens) = streamError is not null ? (null, null)
                                : eventUsage is not null ? eventUsage.Complete()
                                : usageCapture is not null ? GatewayTokenUsage.ReadJson(route.Protocol, usageCapture.GetBuffer().AsMemory(0, (int)usageCapture.Length), embeddingRequest)
                                : (null, null);
                            var imageCount = imageRequest && streamError is null && usageCapture is not null
                                ? GatewayTokenUsage.ReadImageCount(usageCapture.GetBuffer().AsMemory(0, (int)usageCapture.Length)) : null;
                            if (imageRequest && imageCount is null) streamError ??= "image_result_missing";
                            usageCapture?.Dispose();
                            RecordRequestUsage(new HubUsageLogEntry(DateTimeOffset.UtcNow, protocol, resolved.ModelAlias, route.UpstreamName, (int)upstream.StatusCode, attemptSw.ElapsedMilliseconds, inputTokens, outputTokens, streamError, imageCount));
                        }
                        return;
                    }
                }
            }
            catch (ApiHubAdminException error)
            {
                if (!responseStarted) await TryErrorAsync(stream, error.StatusCode, error.Code, current.Stopping.Token, anthropic).ConfigureAwait(false);
            }
            catch (RequestFailure error)
            {
                if (!responseStarted) await TryErrorAsync(stream, error.Status, error.Code, current.Stopping.Token, anthropic).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!responseStarted) await TryErrorAsync(stream, 504, "request_timeout", current.Stopping.Token, anthropic).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Never reflect exception messages or untrusted upstream error bodies.
                if (!responseStarted) await TryErrorAsync(stream, 502, "upstream_unavailable", current.Stopping.Token, anthropic).ConfigureAwait(false);
            }
            finally
            {
                if (pendingTokenUsage is { } tokenRemaining)
                {
                    try
                    {
                        if (submitted) current.AdminStore!.CompleteRequest(tokenRemaining, null);
                        else current.AdminStore!.CancelBeforeSubmission(tokenRemaining);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { current.AccountingFailed = true; }
                }
                if (pendingUsage is { } remaining)
                {
                    try
                    {
                        if (submitted) current.UsageLedger.CompleteRequest(remaining, null);
                        else current.UsageLedger.CancelBeforeSubmission(remaining);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { current.AccountingFailed = true; }
                }
                if (budgetHeld) current.BudgetSerial.Release();
                deadline.Cancel();
                if (disconnect is not null) await disconnect.ConfigureAwait(false);
            }
        }
    }

    private static async Task WatchDisconnectAsync(NetworkStream stream, CancellationTokenSource deadline)
    {
        try { await stream.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        finally { deadline.Cancel(); }
    }

    private static byte[] ModelList(Dictionary<(string Protocol, string Model), List<Route>> routes, ApiHubAdminPrincipal? principal = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "list",
            data = routes.Where(pair => principal is null || principal.Models.Contains(pair.Key.Model, StringComparer.Ordinal)
                && pair.Value.Any(route => principal.AllowedUpstreamIds is null || principal.AllowedUpstreamIds.Contains(route.Health.UpstreamId)))
                .GroupBy(pair => pair.Key.Model, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new { id = group.Key, @object = "model", created = 0, owned_by = "local-gateway",
                    supported_protocols = group.Select(pair => pair.Key.Protocol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() })
        });

    private static async Task<Request> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var count = 0;
        var end = -1;
        while (end < 0)
        {
            if (count == buffer.Length) throw new RequestFailure(431, "headers_too_large");
            var previous = count;
            var read = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (read == 0) throw new RequestFailure(400, "incomplete_request");
            count += read;
            for (var index = Math.Max(0, previous - 3); index <= count - 4; index++)
            {
                if (buffer[index] == 13 && buffer[index + 1] == 10 && buffer[index + 2] == 13 && buffer[index + 3] == 10)
                { end = index + 4; break; }
            }
        }
        if (buffer.AsSpan(0, end).ContainsAnyExceptInRange((byte)0, (byte)127)) throw new RequestFailure(400, "invalid_headers");
        var lines = Encoding.ASCII.GetString(buffer, 0, end - 4).Split("\r\n", StringSplitOptions.None);
        var start = lines[0].Split(' ');
        if (start.Length != 3 || start[2] != "HTTP/1.1" || start[0].Length == 0 || start[1].Length == 0 || start.Any(value => value.Any(char.IsControl)))
            throw new RequestFailure(400, "invalid_request_line");
        if (lines.Length > 65) throw new RequestFailure(431, "too_many_headers");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || !line[..colon].All(character => char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character)) || line[(colon + 1)..].Any(character => character < ' ' || character > '~')
                || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim(' ')))
                throw new RequestFailure(400, "invalid_headers");
        }
        return new Request(start[0], start[1], headers, buffer[end..count]);
    }

    private static void ValidateRequest(Runtime current, Request request)
    {
        if (current.AdminStore?.IsMigrationPending == true) throw new RequestFailure(503, "migration_incomplete");
        var headers = request.Headers;
        if (!headers.TryGetValue("Host", out var host) || !(host.Equals("127.0.0.1:" + current.Port, StringComparison.OrdinalIgnoreCase) || host.Equals("localhost:" + current.Port, StringComparison.OrdinalIgnoreCase)))
            throw new RequestFailure(400, "invalid_host");
        if (headers.ContainsKey("Origin") || headers.Keys.Any(name => name.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
            throw new RequestFailure(403, "browser_requests_forbidden");
        var hasBearer = headers.TryGetValue("Authorization", out var authorization);
        var hasApiKey = request.IsAnthropic && headers.TryGetValue("x-api-key", out _);
        var hasGoogApiKey = request.IsGemini && headers.TryGetValue("x-goog-api-key", out _);
        if (!hasBearer && !hasApiKey && !hasGoogApiKey) throw new RequestFailure(401, "invalid_api_key");
        if (hasBearer)
        {
            if (!authorization!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) throw new RequestFailure(401, "invalid_api_key");
            request.Principal = ValidateAccessKey(current, authorization[7..]);
        }
        if (hasApiKey)
        {
            var principal = ValidateAccessKey(current, headers["x-api-key"]);
            if (hasBearer && principal?.TokenId != request.Principal?.TokenId) throw new RequestFailure(401, "ambiguous_api_key");
            request.Principal = principal;
        }
        if (hasGoogApiKey)
        {
            var principal = ValidateAccessKey(current, headers["x-goog-api-key"]);
            if (hasBearer && principal?.TokenId != request.Principal?.TokenId) throw new RequestFailure(401, "ambiguous_api_key");
            request.Principal = principal;
        }
        if (request.IsAdmin)
        {
            if (!ApiHubAdminApi.IsRead(request.Path) && !ApiHubAdminApi.IsWrite(request.Path)) throw new RequestFailure(404, "unknown_endpoint");
            if (request.Principal?.Role != ApiHubAdminRole.Admin) throw new RequestFailure(403, "admin_required");
        }
        else if (request.IsAnthropic)
        {
            if (request.Path != request.Endpoint && request.Path != request.Endpoint + "?beta=true") throw new RequestFailure(404, "unknown_endpoint");
        }
        else if (request.IsGemini)
        {
            if (request.Path != request.Endpoint && request.Path != request.Endpoint + "?alt=sse") throw new RequestFailure(404, "unknown_endpoint");
        }
        else if (request.Path is not ("/v1/models" or "/v1/chat/completions" or "/v1/responses" or "/v1/embeddings" or "/v1/images/generations")) throw new RequestFailure(404, "unknown_endpoint");
        if (request.Method != (request.Path == "/v1/models" || ApiHubAdminApi.IsRead(request.Path) ? "GET" : "POST")) throw new RequestFailure(405, "method_not_allowed");
        if (request.IsAnthropic)
        {
            if (!headers.TryGetValue("anthropic-version", out var version) || !DateOnly.TryParseExact(version, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new RequestFailure(400, "invalid_anthropic_version");
            if (headers.TryGetValue("anthropic-beta", out var beta) && (beta.Length is < 1 or > 1024 || beta.Split(',').Any(value => value.Trim(' ').Length == 0 || !value.Trim(' ').All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))))
                throw new RequestFailure(400, "invalid_anthropic_beta");
        }
        if (headers.ContainsKey("Transfer-Encoding")) throw new RequestFailure(400, "unsupported_transfer_encoding");
        if (headers.ContainsKey("Expect")) throw new RequestFailure(417, "expectation_not_supported");
        if (headers.TryGetValue("Content-Encoding", out var encoding) && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) throw new RequestFailure(415, "unsupported_content_encoding");
        if (!headers.TryGetValue("Content-Length", out var value))
        {
            if (request.Method == "POST") throw new RequestFailure(411, "content_length_required");
            request.Length = 0;
        }
        else
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length < 0) throw new RequestFailure(400, "invalid_content_length");
            if (length > MaximumBodyBytes) throw new RequestFailure(413, "request_too_large");
            if (request.IsAdmin && length > 65536) throw new RequestFailure(413, "admin_request_too_large");
            request.Length = (int)length;
        }
        if (request.Method == "GET" && request.Length != 0 || request.InitialBody.Length > request.Length) throw new RequestFailure(400, "unexpected_body");
        if (request.Method == "POST" && headers.TryGetValue("Content-Type", out var contentType) && (!MediaTypeHeaderValue.TryParse(contentType, out var parsed) || !string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)))
            throw new RequestFailure(415, "json_required");
    }

    private static async Task<byte[]> ReadBodyAsync(NetworkStream stream, Request request, CancellationToken token)
    {
        var body = new byte[request.Length];
        request.InitialBody.CopyTo(body, 0);
        await stream.ReadExactlyAsync(body.AsMemory(request.InitialBody.Length), token).ConfigureAwait(false);
        return body;
    }

    private static ApiHubAdminPrincipal? ValidateAccessKey(Runtime current, string key)
    {
        var supplied = KeyHash(key);
        try
        {
            if (CryptographicOperations.FixedTimeEquals(supplied, current.AccessKeyHash) && current.AdminStore?.LegacyAccessKeyEnabled != false) return null;
            if (current.AdminStore is not null) return current.AdminStore.Authenticate(key);
            throw new RequestFailure(401, "invalid_api_key");
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    private static ResolvedRoutes ResolveRoutes(Runtime current, string protocol, Request request, byte[] body)
    {
        JsonDocument? json = null;
        try
        {
            json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new RequestFailure(400, "invalid_json_body");
            if (request.Endpoint is "/v1/embeddings" or "/v1/images/generations")
            {
                if (json.RootElement.TryGetProperty("stream", out var streaming) && streaming.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)) throw new RequestFailure(400, "streaming_not_supported_for_endpoint");
                if (request.Endpoint == "/v1/images/generations")
                {
                    if (!json.RootElement.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prompt.GetString())) throw new RequestFailure(400, "image_prompt_required");
                    if (json.RootElement.EnumerateObject().Count(item => item.NameEquals("n")) > 1
                        || json.RootElement.TryGetProperty("n", out var count) && count.ValueKind != JsonValueKind.Null && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt64(out var n) || n is < 1 or > 10)) throw new RequestFailure(400, "invalid_image_count");
                }
                else if (!json.RootElement.TryGetProperty("input", out var input) || !(input.ValueKind == JsonValueKind.String && input.GetString()!.Length > 0 || input.ValueKind == JsonValueKind.Array && input.GetArrayLength() > 0))
                    throw new RequestFailure(400, "embedding_input_required");
            }
            string modelAlias;
            if (request.IsGemini)
            {
                modelAlias = request.GeminiModelAlias!;
            }
            else
            {
                var models = json.RootElement.EnumerateObject().Where(property => property.NameEquals("model")).ToArray();
                if (models.Length != 1 || models[0].Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(models[0].Value.GetString())) throw new RequestFailure(400, "model_required");
                modelAlias = models[0].Value.GetString()!;
            }
            if (!current.Routes.TryGetValue((protocol, modelAlias), out var routes) || routes.Count == 0)
            {
                if (protocol == "anthropic" && request.Endpoint == "/v1/messages" &&
                    current.Routes.TryGetValue(("openai", modelAlias), out var openAiRoutes) && openAiRoutes.Count > 0)
                {
                    routes = openAiRoutes;
                }
                else
                {
                    throw new RequestFailure(404, "unknown_model");
                }
            }
            var result = new ResolvedRoutes(modelAlias, routes, request.IsGemini ? null : json);
            if (request.IsGemini) json.Dispose();
            return result;
        }
        catch (JsonException)
        {
            json?.Dispose();
            throw new RequestFailure(400, "invalid_json_body");
        }
        catch
        {
            json?.Dispose();
            throw;
        }
    }

    private static byte[] RewriteModel(JsonDocument json, string targetModel)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (property.NameEquals("model")) writer.WriteString("model", targetModel);
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static async Task TryErrorAsync(NetworkStream stream, int status, string code, CancellationToken token, bool anthropic = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var body = anthropic
                ? JsonSerializer.SerializeToUtf8Bytes(new { type = "error", error = new { type = AnthropicErrorType(status), message = code } })
                : JsonSerializer.SerializeToUtf8Bytes(new { error = new { message = code, type = "gateway_error", code } });
            await JsonResponseAsync(stream, status, body, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static string AnthropicErrorType(int status) => status switch
    {
        401 => "authentication_error", 403 => "permission_error", 404 => "not_found_error",
        429 => "rate_limit_error", 529 => "overloaded_error", >= 400 and < 500 => "invalid_request_error", _ => "api_error"
    };

    private static async Task JsonResponseAsync(NetworkStream stream, int status, byte[] body, CancellationToken token)
    {
        var authenticate = status == 401 ? "WWW-Authenticate: Bearer\r\n" : "";
        await WriteAsync(stream, "HTTP/1.1 " + status + " " + (status == 200 ? "OK" : "Error") + "\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" + authenticate + "\r\n", token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }

    private static Task WriteAsync(NetworkStream stream, string value, CancellationToken token) => stream.WriteAsync(Encoding.ASCII.GetBytes(value), token).AsTask();
    private sealed record Route(UpstreamHealthState Health, string Protocol, string BaseUrl, string Key, string Model, string AuthMode, ApiHubAdminRequestOverrides Overrides, int Weight)
    {
        public string UpstreamName => Health.Name;
    }
    private sealed record ResolvedRoutes(string ModelAlias, List<Route> Routes, JsonDocument? ParsedBody);

    private sealed class UpstreamHealthState(Guid upstreamId, string name)
    {
        private readonly object sync = new();
        private int consecutiveFailures;
        private long lastLatencyMs;
        private DateTimeOffset? cooldownUntil;
        private string lastErrorCode = "";

        public Guid UpstreamId { get; } = upstreamId;
        public string Name { get; } = name;

        public bool IsHealthy(DateTimeOffset now)
        {
            lock (sync)
            {
                if (cooldownUntil is { } until && until > now) return false;
                return true;
            }
        }

        public void RecordSuccess(long latencyMs)
        {
            lock (sync)
            {
                consecutiveFailures = 0;
                cooldownUntil = null;
                lastErrorCode = "";
                lastLatencyMs = latencyMs;
            }
        }

        public void RecordFailure(long latencyMs, string errorCode, DateTimeOffset now, TimeSpan? explicitCooldown = null)
        {
            lock (sync)
            {
                consecutiveFailures++;
                lastLatencyMs = latencyMs;
                lastErrorCode = errorCode;
                if (explicitCooldown is { } duration) cooldownUntil = now.Add(duration);
                else if (consecutiveFailures >= 2) cooldownUntil = now.Add(CooldownDuration);
            }
        }

        public void Reset()
        {
            lock (sync)
            {
                consecutiveFailures = 0;
                cooldownUntil = null;
                lastErrorCode = "";
            }
        }

        public HubUpstreamHealth Snapshot(DateTimeOffset now)
        {
            lock (sync)
            {
                var inCooldown = cooldownUntil is { } until && until > now;
                return new HubUpstreamHealth(
                    UpstreamId,
                    Name,
                    inCooldown ? "Cooldown" : "Healthy",
                    consecutiveFailures,
                    lastLatencyMs,
                    inCooldown ? cooldownUntil : null,
                    lastErrorCode);
            }
        }
    }

    private sealed class Request
    {
        public string Method { get; }
        public string Path { get; }
        public string Endpoint { get; }
        public string Query { get; }
        public bool IsAnthropic => Endpoint is "/v1/messages" or "/v1/messages/count_tokens";
        public bool IsGemini { get; }
        public bool IsAdmin => Endpoint.StartsWith("/admin/v1/", StringComparison.Ordinal);
        public ApiHubAdminPrincipal? Principal { get; set; }
        public string? GeminiModelAlias { get; }
        public string? GeminiAction { get; }
        public Dictionary<string, string> Headers { get; }
        public byte[] InitialBody { get; }
        public int Length { get; set; }

        public Request(string method, string path, Dictionary<string, string> headers, byte[] initialBody)
        {
            Method = method;
            Path = path;
            var queryIndex = path.IndexOf('?');
            Endpoint = queryIndex >= 0 ? path[..queryIndex] : path;
            Query = queryIndex >= 0 ? path[queryIndex..] : "";
            Headers = headers;
            InitialBody = initialBody;
            if (Endpoint.StartsWith("/v1beta/models/", StringComparison.Ordinal))
            {
                var rest = Endpoint["/v1beta/models/".Length..];
                var colon = rest.IndexOf(':');
                if (colon > 0)
                {
                    var alias = rest[..colon];
                    var action = rest[colon..];
                    if (!alias.Contains('/') && action is ":generateContent" or ":streamGenerateContent")
                    {
                        IsGemini = true;
                        GeminiModelAlias = alias;
                        GeminiAction = action;
                    }
                }
            }
        }
    }
    private sealed class RequestFailure(int status, string code) : Exception(code)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
    }

    private sealed class Runtime : IDisposable
    {
        public int Port { get; }
        public byte[] AccessKeyHash { get; }
        public Dictionary<(string Protocol, string Model), List<Route>> Routes { get; }
        public List<UpstreamHealthState> Health { get; }
        public Action<HubUsageLogEntry> RecordUsage { get; }
        public GatewayUsageLedgerStore UsageLedger { get; }
        public ApiHubAdminStore? AdminStore { get; }
        public SemaphoreSlim BudgetSerial { get; } = new(1, 1);
        public HubWeightedRouteSelector Weighted { get; } = new();
        public volatile bool AccountingFailed;
        public HubRoutingStrategy RoutingStrategy { get; }
        public GatewayBudgetPolicy? BudgetPolicy { get; }
        private readonly object weightSync = new();
        private readonly Dictionary<Guid, int> currentWeights = new();
        public byte[] Models { get; }
        public TcpListener Listener { get; }
        public CancellationTokenSource Stopping { get; }
        public HttpClient Client { get; }
        public Task Accepting { get; set; } = Task.CompletedTask;

        public Runtime(
            int port,
            byte[] accessKeyHash,
            Dictionary<(string Protocol, string Model), List<Route>> routes,
            List<UpstreamHealthState> health,
            Action<HubUsageLogEntry> recordUsage,
            GatewayUsageLedgerStore usageLedger,
            ApiHubAdminStore? adminStore,
            HubRoutingStrategy routingStrategy,
            GatewayBudgetPolicy? budgetPolicy,
            CancellationToken token)
        {
            Port = port;
            AccessKeyHash = accessKeyHash;
            Routes = routes;
            Health = health;
            RecordUsage = recordUsage;
            UsageLedger = usageLedger;
            AdminStore = adminStore;
            RoutingStrategy = routingStrategy;
            BudgetPolicy = budgetPolicy;
            Models = ModelList(routes);
            Listener = new TcpListener(IPAddress.Loopback, port);
            Listener.Server.ExclusiveAddressUse = true;
            Stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
            Client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(15), MaxConnectionsPerServer = MaximumConnections,
                MaxResponseHeadersLength = 16, MaxResponseDrainSize = 0,
                PooledConnectionLifetime = TimeSpan.Zero
            }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public HubUpstreamHealth[] GetHealthSnapshot()
        {
            var now = DateTimeOffset.UtcNow;
            return Health.Select(item => item.Snapshot(now)).ToArray();
        }

        public Route SelectWeightedRoute(List<(Route Route, int Index, HubUpstreamHealth Health)> candidates)
        {
            lock (weightSync)
            {
                var totalWeight = 0;
                (Route Route, int Index, HubUpstreamHealth Health, int CurrentWeight)? best = null;
                foreach (var candidate in candidates)
                {
                    totalWeight += candidate.Route.Weight;
                    var id = candidate.Route.Health.UpstreamId;
                    var updated = (currentWeights.TryGetValue(id, out var existing) ? existing : 0) + candidate.Route.Weight;
                    currentWeights[id] = updated;
                    if (best is null || IsBetterWeightedCandidate(updated, candidate.Health.LastLatencyMs, candidate.Index, best.Value))
                        best = (candidate.Route, candidate.Index, candidate.Health, updated);
                }
                var winner = best!.Value;
                currentWeights[winner.Route.Health.UpstreamId] = winner.CurrentWeight - totalWeight;
                return winner.Route;
            }
        }

        private static bool IsBetterWeightedCandidate(int currentWeight, long latency, int index, (Route Route, int Index, HubUpstreamHealth Health, int CurrentWeight) best)
        {
            if (currentWeight != best.CurrentWeight) return currentWeight > best.CurrentWeight;
            var candLatencyOrder = latency > 0 ? 0 : 1;
            var bestLatencyOrder = best.Health.LastLatencyMs > 0 ? 0 : 1;
            if (candLatencyOrder != bestLatencyOrder) return candLatencyOrder < bestLatencyOrder;
            var candLatency = latency > 0 ? latency : long.MaxValue;
            var bestLatency = best.Health.LastLatencyMs > 0 ? best.Health.LastLatencyMs : long.MaxValue;
            if (candLatency != bestLatency) return candLatency < bestLatency;
            return index < best.Index;
        }

        public void ResetHealth()
        {
            foreach (var item in Health) item.Reset();
            lock (weightSync) currentWeights.Clear();
        }

        public void Dispose()
        {
            Listener.Stop();
            Client.Dispose();
            Stopping.Dispose();
            BudgetSerial.Dispose();
            CryptographicOperations.ZeroMemory(AccessKeyHash);
            Routes.Clear();
        }
    }
}
