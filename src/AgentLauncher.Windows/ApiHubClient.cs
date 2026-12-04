using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using static AgentLauncher.Windows.ApiHubProtocols;

namespace AgentLauncher.Windows;

public sealed class ApiHubClient
{
    private const int MaxPages = 10;
    private const int PageSize = 100;
    private const int MaxItems = MaxPages * PageSize;
    private readonly IApiHubTransport transport;
    private readonly Func<DateTimeOffset> utcNow;
    public ApiHubClient(IApiHubTransport transport, Func<DateTimeOffset>? utcNow = null)
    { this.transport = transport; this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow); }

    public async Task<HubQuotaBalanceItem> ReadBalanceAsync(HubAccount account, CancellationToken ct = default)
    {
        var identity = await RequireIdentityAsync(account, ct);
        var bound = Bound(account, identity);
        var sub = IsSub(bound.Family);
        var response = await SendAsync(bound, "GET", sub ? "/api/v1/auth/me" : "/api/user/self", null, ct);
        // Balance fields and their owner must come from the same authenticated response.
        var balanceIdentity = Identity(response, bound.Family);
        if (!string.Equals(balanceIdentity.UserId, bound.UserId, StringComparison.Ordinal))
            throw new HubProtocolException(HubCheckInState.LoginRequired);
        var item = ApiHubBundleTransfer.ParseQuotaBalance(bound.Family, Data(response, sub).GetRawText());
        await RequireIdentityAsync(bound, ct);
        ct.ThrowIfCancellationRequested();
        return item with { AccountId = account.Id, Name = account.Name };
    }

    public async Task<HubIdentity> ReadIdentityAsync(HubAccount account, CancellationToken ct = default)
    {
        account.Validate();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (account.Family != "auto")
            {
                var path = IsSub(account.Family) ? "/api/v1/auth/me" : "/api/user/self";
                return Identity(await SendAsync(account, "GET", path, null, ct), account.Family);
            }
            var first = await SendAsync(account, "GET", "/api/user/self", null, ct);
            if (!IsAbsent(first))
            {
                HubIdentity? identity = null;
                try { identity = Identity(first, "new-api"); }
                catch (HubProtocolException error) when (error.State == HubCheckInState.Unsupported) { }
                if (identity is not null)
                {
                    // Public status only enriches an already authenticated identity.
                    // Its availability must not trigger another identity probe.
                    try
                    {
                        var site = await SendAsync(account, "GET", "/api/status", null, ct);
                        if (!IsAbsent(site))
                        {
                            var data = Data(site, false);
                            if (TryProperty(data, "check_in_enabled", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False) identity = identity with { Family = "veloera" };
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                    ct.ThrowIfCancellationRequested();
                    return identity;
                }
            }
            return Identity(await SendAsync(account, "GET", "/api/v1/auth/me", null, ct), "sub2api");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HubProtocolException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new IOException("无法读取账号身份，请检查浏览器登录和网络连接。"); }
    }

    public async Task<HubCheckInResult> CheckInAsync(HubAccount account, CancellationToken ct = default)
    {
        var dispatched = false;
        CheckStatus? status = null;
        HubAccount? bound = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            account.Validate();
            if (!account.Enabled) return Result(HubCheckInState.Disabled, "此账号已停用。");
            var identity = await RequireIdentityAsync(account, ct);
            bound = Bound(account, identity);
            status = await DetectStatusAsync(bound, ct);
            if (!status.Enabled) return Result(HubCheckInState.Disabled);
            if (status.Checked)
                return new(HubCheckInState.AlreadyChecked, status.PeriodKey is null
                    ? (identity.Summary.Length > 0 ? $"今日已签到（{identity.Summary}）。" : "今日已签到。")
                    : "当前站点周期已签到。", PeriodEndsAt: status.ValidUntil);
            // Browser login can change while the status is being read.
            var beforeIdentity = await RequireIdentityAsync(bound, ct);
            ct.ThrowIfCancellationRequested();
            if (status.ValidFrom is { } from && utcNow() < from || status.ValidUntil is { } until && utcNow() >= until)
                return Result(HubCheckInState.Failed, "签到周期已变化，请刷新后重试；尚未提交签到。");
            dispatched = true;
            var response = await SendAsync(bound, "POST", status.WritePath, status.Body, ct);
            Award? award = null;
            HubCheckInState? rejection = null;
            try { award = Mutation(response, status.Protocol); }
            catch (HubProtocolException error) when (error.State is HubCheckInState.LoginRequired or HubCheckInState.VerificationRequired or HubCheckInState.Disabled) { rejection = error.State; }
            catch (HubProtocolException) { }
            var (readback, afterIdentity) = await ReadBackAsync(bound, status, ct);
            if (rejection is { } rejected) return Result(rejected);
            if (award is null || readback is null || !readback.Checked || readback.PeriodKey != status.PeriodKey) return Result(HubCheckInState.Uncertain);
            if (award.Already)
            {
                var already = status.PeriodKey is null
                    ? (afterIdentity?.Summary is { Length: > 0 } s ? $"今日已签到（{s}）。" : "今日已签到。")
                    : "当前站点周期已签到。";
                return new(HubCheckInState.AlreadyChecked, already, PeriodEndsAt: status.ValidUntil);
            }
            var reward = EffectiveReward(award.Reward, beforeIdentity, afterIdentity);
            var afterSummary = afterIdentity?.Summary is { Length: > 0 } balanceSummary ? $"（{balanceSummary}）" : "";
            return new(HubCheckInState.Succeeded, $"签到成功，已回读确认{afterSummary}。", reward, status.ValidUntil);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(dispatched ? HubCheckInState.Uncertain : HubCheckInState.Cancelled);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (dispatched)
            {
                if (bound is not null && status is not null && !ct.IsCancellationRequested) _ = await ReadBackAsync(bound, status, ct);
                return Result(HubCheckInState.Uncertain);
            }
            return Result(error is HubProtocolException protocol ? protocol.State : HubCheckInState.Failed);
        }
    }

    private async Task<(CheckStatus? Status, HubIdentity? Identity)> ReadBackAsync(HubAccount account, CheckStatus status, CancellationToken ct)
    {
        try
        {
            var identity = await RequireIdentityAsync(account, ct);
            return (await ReadStatusAsync(account, status.Protocol, ct), identity);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return (null, null); }
    }

    private static string? EffectiveReward(string? reportedReward, HubIdentity before, HubIdentity? after)
    {
        if (reportedReward is { Length: > 0 } && (!decimal.TryParse(reportedReward, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed > 0))
            return reportedReward;
        if (before.PrimaryQuota is decimal beforeQuota && after?.PrimaryQuota is decimal afterQuota)
        {
            decimal? gain = before.UsedQuota is decimal beforeUsed && after.UsedQuota is decimal afterUsed && afterUsed >= beforeUsed
                ? (afterQuota - beforeQuota) + (afterUsed - beforeUsed)
                : before.UsedQuota is null && after.UsedQuota is null
                    ? afterQuota - beforeQuota
                    : null;
            if (gain is > 0) return gain.Value.ToString(CultureInfo.InvariantCulture);
        }
        return reportedReward;
    }

    private async Task<CheckStatus> DetectStatusAsync(HubAccount account, CancellationToken ct)
    {
        var protocols = account.Family switch
        {
            "sub2api" => new[] { "sub2api-pro", "sub2api-user", "xiaobai", "sub2api-chatflows" },
            _ => [account.Family]
        };
        foreach (var protocol in protocols)
        {
            try { return await ReadStatusAsync(account, protocol, ct); }
            catch (HubProtocolException error) when (error.Absent && protocols.Length > 1) { }
        }
        throw Invalid();
    }

    private async Task<CheckStatus> ReadStatusAsync(HubAccount account, string protocol, CancellationToken ct)
    {
        async Task<ApiHubResponse> Read(string path)
        {
            var response = await SendAsync(account, "GET", path, null, ct);
            if (IsAbsent(response)) throw new HubProtocolException(HubCheckInState.Unsupported, true);
            return response;
        }
        switch (protocol)
        {
            case "new-api": return NewStatus(await Read("/api/user/checkin"));
            case "veloera":
                if (!VeloeraEnabled(await Read("/api/status"))) return new("veloera", "/api/user/check_in_status", "/api/user/check_in", false, false);
                return VeloeraStatus(await Read("/api/user/check_in_status"));
            case "sub2api-pro": return ProStatus(await Read("/api/v1/redeem/checkin/status"));
            case "sub2api-user":
            case "sub2api-genius":
            case "sub2api-clawhud": return UserStatus(await Read(UserStatusPath()));
            case "xiaobai": return XiaobaiStatus(await Read("/checkin/api/status"));
            case "sub2api-chatflows": return ChatflowsStatus(await Read("/api/checkin/status"), utcNow());
            default: throw Invalid();
        }
    }

    public async Task<HubGatewaySnapshot> ReadGatewayAsync(HubAccount account, CancellationToken ct = default)
    {
        var identity = await RequireIdentityAsync(account, ct);
        var bound = Bound(account, identity);
        var sub = IsSub(bound.Family);
        var notices = new List<string>();
        async Task<HubGatewayRow[]> Rows(string path, string label, Func<JsonElement, HubGatewayRow[]> parse)
        {
            try { return parse(Data(await SendAsync(bound, "GET", path, null, ct), sub)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                notices.Add(label + "暂不可用，可能需要管理员权限或原站适配。"); return [];
            }
        }
        async Task<HubGatewayRow[]> PaginatedRows(Func<int, string> pathForPage, string label, bool channel, bool accounts = false)
        {
            try
            {
                var (items, truncated) = await ReadPaginatedItemsAsync(bound, sub, pathForPage, ct);
                if (truncated) notices.Add($"{label}列表超过 {MaxPages} 页（最多显示前 {MaxItems} 项），完整列表请打开原站。");
                return ToGatewayRows(items, sub, channel, accounts);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                notices.Add(label + "暂不可用，可能需要管理员权限或原站适配。"); return [];
            }
        }
        var models = await Rows(sub ? "/api/v1/usage/dashboard/models" : "/api/user/models", sub ? "模型用量" : "模型", data => Models(data, sub));
        var tokens = await PaginatedRows(page => TokenListPath(sub, page), "令牌", false);
        var channels = identity.IsAdmin
            ? await PaginatedRows(page => ChannelListPath(sub, page), "渠道", true)
            : [];
        var summary = identity.Summary;
        if (sub)
        {
            try
            {
                var usage = Data(await SendAsync(bound, "GET", "/api/v1/usage/dashboard/stats", null, ct), true);
                summary += " · 请求 " + NumberText(usage, "total_requests") + " · 实际扣费 " + NumberText(usage, "total_actual_cost");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException) { notices.Add("用量统计暂不可用。"); }
            if (identity.IsAdmin)
            {
                var accounts = await PaginatedRows(page => $"/api/v1/admin/accounts?page={page}&page_size={PageSize}", "上游账号", true, true);
                channels = [.. channels, .. accounts];
            }
            notices.Add("模型栏显示此账号的模型使用统计；完整可用模型和分组配置请打开原站。");
        }
        await RequireIdentityAsync(bound, ct);
        return new(identity, summary, models, tokens, channels, notices.ToArray());
    }

    public Task CreateTokenAsync(HubAccount account, string name, CancellationToken ct = default) =>
        CreateTokenAsync(account, new HubTokenCreateRequest(name), ct);

    public async Task CreateTokenAsync(HubAccount account, HubTokenCreateRequest request, CancellationToken ct = default)
    {
        if (request is null) throw new IOException("令牌参数无效。");
        try { request.Validate(); }
        catch (InvalidDataException error) { throw new IOException(error.Message, error); }
        var identity = await RequireIdentityAsync(account, ct);
        var bound = Bound(account, identity);
        var sub = IsSub(bound.Family);
        var (before, truncated) = await ReadPaginatedItemsAsync(bound, sub, page => TokenListPath(sub, page), ct);
        if (truncated)
            throw new IOException("令牌列表超过上限或分页不完整，请在原站创建令牌，以便完整核对同名项目。");
        if (before.Any(item => Text(item, "name") == request.Name)) throw new IOException("已有同名令牌，请刷新列表或使用新名称，避免重复创建。");
        var previousIds = before.Select(item => Id(item, "id")).ToHashSet(StringComparer.Ordinal);
        await RequireIdentityAsync(bound, ct);
        ct.ThrowIfCancellationRequested();
        try
        {
            var body = sub
                ? JsonSerializer.Serialize(new { name = request.Name })
                : JsonSerializer.Serialize(new { name = request.Name, expired_time = request.ExpiredTime, remain_quota = request.UnlimitedQuota ? 0 : request.RemainQuota, unlimited_quota = request.UnlimitedQuota });
            var response = await SendAsync(bound, "POST", sub ? "/api/v1/keys" : "/api/token/", body, ct);
            Success(response, sub);
            await RequireIdentityAsync(bound, ct);
            if (sub)
            {
                var created = Data(response, true);
                var createdId = Id(created, "id");
                var actual = Data(await SendAsync(bound, "GET", "/api/v1/keys/" + createdId, null, ct), true);
                if (Id(actual, "id") != createdId || Text(actual, "name") != request.Name) throw Invalid();
                CheckOwner(actual, bound.UserId);
            }
            else
            {
                var (actual, _) = await ReadPaginatedItemsAsync(bound, false, page => TokenListPath(false, page), ct);
                if (actual.Count(item => Text(item, "name") == request.Name && !previousIds.Contains(Id(item, "id"))) != 1) throw Invalid();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new IOException(HubProtocolException.MessageFor(HubCheckInState.Uncertain)); }
    }

    public async Task DeleteTokenAsync(HubAccount account, string tokenId, CancellationToken ct = default)
    {
        if (!long.TryParse(tokenId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || id.ToString(CultureInfo.InvariantCulture) != tokenId)
            throw new IOException("请选择有效的令牌。");
        var identity = await RequireIdentityAsync(account, ct);
        var bound = Bound(account, identity);
        var sub = IsSub(bound.Family);
        var readPath = sub ? "/api/v1/keys/" + tokenId : "/api/token/" + tokenId;
        var current = Data(await SendAsync(bound, "GET", readPath, null, ct), sub);
        if (Id(current, "id") != tokenId) throw Invalid();
        CheckOwner(current, bound.UserId);
        await RequireIdentityAsync(bound, ct);
        ct.ThrowIfCancellationRequested();
        try
        {
            Success(await SendAsync(bound, "DELETE", readPath, null, ct), sub);
            await RequireIdentityAsync(bound, ct);
            var afterResponse = await SendAsync(bound, "GET", readPath, null, ct);
            if (!IsAbsent(afterResponse))
            {
                if (afterResponse.StatusCode is 401 or 403 or 428) throw Invalid();
                if (afterResponse.StatusCode is >= 200 and < 300)
                {
                    var root = Parse(afterResponse.Body);
                    var stillExists = sub
                        ? TryNumber(root, "code", out var code) && code == 0 && TryProperty(root, "data", out var data) && data.ValueKind == JsonValueKind.Object
                        : TryProperty(root, "success", out var success) && success.ValueKind == JsonValueKind.True;
                    if (stillExists) throw Invalid();
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new IOException(HubProtocolException.MessageFor(HubCheckInState.Uncertain)); }
    }

    public async Task<string> TestChannelAsync(HubAccount account, string channelId, CancellationToken ct = default)
    {
        if (!long.TryParse(channelId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || id.ToString(CultureInfo.InvariantCulture) != channelId)
            throw new IOException("请选择有效的渠道。");
        var identity = await RequireIdentityAsync(account, ct);
        if (!identity.IsAdmin) throw new IOException("当前账号没有管理员权限。");
        var bound = Bound(account, identity);
        if (IsSub(bound.Family)) throw new IOException("此站点暂不支持渠道测试。");
        var sw = Stopwatch.StartNew();
        var response = await SendAsync(bound, "GET", "/api/channel/test/" + channelId, null, ct);
        sw.Stop();
        ThrowResponse(response);
        var root = Parse(response.Body);
        EnsureSuccess(root, false);
        var latencyMs = TryNumber(root, "time", out var seconds) && seconds >= 0
            ? (long)Math.Round(seconds * 1000m)
            : sw.ElapsedMilliseconds;
        return $"渠道测试成功 · 延迟 {latencyMs} ms";
    }

    public async Task<string> RedeemCodeAsync(HubAccount account, string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || key.Length > 256)
            throw new IOException("兑换码格式无效。");
        var identity = await RequireIdentityAsync(account, ct);
        var bound = Bound(account, identity);
        if (IsSub(bound.Family)) throw new IOException("此站点暂不支持兑换码充值。");
        await RequireIdentityAsync(bound, ct);
        ct.ThrowIfCancellationRequested();
        var dispatched = false;
        try
        {
            var body = JsonSerializer.Serialize(new { key = key.Trim() });
            dispatched = true;
            var response = await SendAsync(bound, "POST", "/api/user/topup", body, ct);
            ThrowResponse(response);
            var root = Parse(response.Body);
            EnsureSuccess(root, false);
            if (TryNumber(root, "data", out var quota))
                return $"兑换成功 · 增加额度 {quota.ToString(CultureInfo.InvariantCulture)}";
            return "兑换成功。";
        }
        catch (HubProtocolException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new IOException(HubProtocolException.MessageFor(dispatched ? HubCheckInState.Uncertain : HubCheckInState.Cancelled));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new IOException(HubProtocolException.MessageFor(dispatched ? HubCheckInState.Uncertain : HubCheckInState.Failed));
        }
    }

    public Task SetTokenEnabledAsync(HubAccount account, string tokenId, bool enabled, CancellationToken ct = default) => SetEnabledAsync(account, tokenId, enabled, false, ct);
    public Task SetChannelEnabledAsync(HubAccount account, string channelId, bool enabled, CancellationToken ct = default) => SetEnabledAsync(account, channelId, enabled, true, ct);

    private async Task SetEnabledAsync(HubAccount account, string itemId, bool enabled, bool channel, CancellationToken ct)
    {
        if (!long.TryParse(itemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || id.ToString(CultureInfo.InvariantCulture) != itemId) throw new IOException("请选择有效的令牌或渠道。");
        var identity = await RequireIdentityAsync(account, ct);
        if (channel && !identity.IsAdmin) throw new IOException("当前账号没有管理员权限。");
        if (channel && identity.Family == "veloera") throw new IOException("此站点的渠道操作请在原站管理页完成。");
        var bound = Bound(account, identity);
        var sub = IsSub(bound.Family);
        var readPath = sub ? (channel ? "/api/v1/admin/channels/" : "/api/v1/keys/") + itemId : (channel ? "/api/channel/" : "/api/token/") + itemId;
        var current = Data(await SendAsync(bound, "GET", readPath, null, ct), sub);
        if (Id(current, "id") != itemId) throw Invalid();
        if (!channel) CheckOwner(current, bound.UserId);
        var currentEnabled = Enabled(current, sub, channel);
        if (currentEnabled == enabled) return;
        await RequireIdentityAsync(bound, ct);
        ct.ThrowIfCancellationRequested();
        try
        {
            var body = sub ? JsonSerializer.Serialize(new { status = enabled ? "active" : channel ? "disabled" : "inactive" })
                : channel ? JsonSerializer.Serialize(new { status = enabled ? 1 : 2 }) : JsonSerializer.Serialize(new { id, status = enabled ? 1 : 2 });
            var path = sub ? readPath : channel ? readPath + "/status" : "/api/token/?status_only=true";
            var method = !sub && channel ? "POST" : "PUT";
            Success(await SendAsync(bound, method, path, body, ct), sub);
            await RequireIdentityAsync(bound, ct);
            var after = Data(await SendAsync(bound, "GET", readPath, null, ct), sub);
            if (Id(after, "id") != itemId || Enabled(after, sub, channel) != enabled) throw Invalid();
            if (!channel) CheckOwner(after, bound.UserId);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new IOException(HubProtocolException.MessageFor(HubCheckInState.Uncertain)); }
    }

    private async Task<HubIdentity> RequireIdentityAsync(HubAccount account, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(account.UserId)) throw new HubProtocolException(HubCheckInState.LoginRequired);
        var identity = await ReadIdentityAsync(account, ct);
        if (!string.Equals(identity.UserId, account.UserId, StringComparison.Ordinal)) throw new HubProtocolException(HubCheckInState.LoginRequired);
        return identity;
    }

    private async Task<ApiHubResponse> SendAsync(HubAccount account, string method, string path, string? body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return await transport.SendAsync(account, method, path, body, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new IOException("站点通信失败，请检查浏览器和网络连接。"); }
    }

    private static HubAccount Bound(HubAccount account, HubIdentity identity)
    {
        var copy = account.Copy(); copy.Family = identity.Family; return copy;
    }
    private static HubCheckInResult Result(HubCheckInState state, string? message = null) => new(state, message ?? HubProtocolException.MessageFor(state));
    private static string TokenListPath(bool sub, int page = 1) => sub ? $"/api/v1/keys?page={page}&page_size={PageSize}" : $"/api/token/?p={page}&page_size={PageSize}";
    private static string ChannelListPath(bool sub, int page = 1) => sub ? $"/api/v1/admin/channels?page={page}&page_size={PageSize}" : $"/api/channel/?p={page}&page_size={PageSize}";
    private static void CheckOwner(JsonElement data, string userId)
    {
        if (TryProperty(data, "user_id", out _) && Id(data, "user_id") != userId) throw new IOException("令牌不属于已确认的账号。");
    }
    private static bool Enabled(JsonElement data, bool sub, bool channel)
    {
        if (sub)
        {
            var status = Text(data, "status");
            if (status == "active") return true;
            if (status == (channel ? "disabled" : "inactive") || !channel && status is "expired" or "quota_exhausted") return false;
            throw Invalid();
        }
        if (!TryNumber(data, "status", out var numeric) || numeric is < 1 or > 4 || decimal.Truncate(numeric) != numeric) throw Invalid();
        return numeric == 1;
    }
    private async Task<(JsonElement[] Items, bool Truncated)> ReadPaginatedItemsAsync(
        HubAccount bound,
        bool sub,
        Func<int, string> pathForPage,
        CancellationToken ct)
    {
        var items = new List<JsonElement>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await SendAsync(bound, "GET", pathForPage(page), null, ct);
            var data = Data(response, sub);
            var pageItems = PageItems(data);
            var hasTotal = TryNumber(data, "total", out var total);

            var addedOnPage = 0;
            foreach (var item in pageItems)
            {
                var id = Id(item, "id");
                if (seenIds.Add(id))
                {
                    items.Add(item);
                    addedOnPage++;
                    if (items.Count >= MaxItems)
                    {
                        if (hasTotal && total > items.Count || !hasTotal && pageItems.Length >= PageSize)
                            truncated = true;
                        return (items.ToArray(), truncated);
                    }
                }
            }

            if (pageItems.Length == 0)
            {
                if (hasTotal && total > seenIds.Count) truncated = true;
                break;
            }

            if (hasTotal)
            {
                if (seenIds.Count >= total) break;
                if (page == MaxPages || addedOnPage == 0) { truncated = true; break; }
            }
            else
            {
                if (pageItems.Length < PageSize || addedOnPage == 0) break;
                if (page == MaxPages) { truncated = true; break; }
            }
        }

        return (items.ToArray(), truncated);
    }
    private static JsonElement[] PageItems(JsonElement data)
    {
        var items = data;
        if (data.ValueKind == JsonValueKind.Object && TryProperty(data, "items", out var nested)) items = nested;
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 1000) throw Invalid();
        return items.EnumerateArray().Take(PageSize).ToArray();
    }
    private static HubGatewayRow[] ToGatewayRows(JsonElement[] items, bool sub, bool channel, bool accounts = false)
    {
        return items.Select(item =>
        {
            var id = Id(item, "id");
            var name = Text(item, "name");
            var detail = accounts ? "上游账号 · " + Text(item, "platform") + " · " + Text(item, "status")
                : channel ? "渠道 · " + (sub ? Text(item, "billing_model_source") : "类型 " + NumberText(item, "type"))
                : sub ? "已用 " + NumberText(item, "quota_used") + " · 限额 " + NumberText(item, "quota") : "已用额度 " + NumberText(item, "used_quota");
            return new HubGatewayRow(accounts ? "account:" + id : id, name, detail, accounts ? null : Enabled(item, sub, channel));
        }).ToArray();
    }
    private static HubGatewayRow[] Models(JsonElement data, bool sub)
    {
        if (sub)
        {
            if (!TryProperty(data, "models", out var models) || models.ValueKind != JsonValueKind.Array || models.GetArrayLength() > 1000) throw Invalid();
            return models.EnumerateArray().Take(200).Select(item => new HubGatewayRow(Text(item, "model"), Text(item, "model"), "请求 " + NumberText(item, "requests") + " · 实际扣费 " + NumberText(item, "actual_cost"))).ToArray();
        }
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 10000) throw Invalid();
        return data.EnumerateArray().Take(500).Select(item =>
        {
            if (item.ValueKind != JsonValueKind.String) throw Invalid();
            var name = Clean(item.GetString()!, 160); return new HubGatewayRow(name, name, "可用模型");
        }).ToArray();
    }
}
