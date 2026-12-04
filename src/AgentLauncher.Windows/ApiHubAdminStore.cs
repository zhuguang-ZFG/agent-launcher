using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ApiHubAdminException(int statusCode, string code) : IOException(code)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class ApiHubAdminStore
{
    private readonly string path;
    private readonly string mutexName;
    private static readonly Guid LocalAdminId = new("53344668-07fd-4b32-9e47-aab47352e19f");
    public ApiHubAdminStore(string root)
    {
        path = Path.Combine(Path.GetFullPath(root), "api-hub-admin.json");
        mutexName = @"Local\AgentLauncher-api-hub-admin-" + Hash(path.ToUpperInvariant());
    }

    public void Initialize() => WithLock(() => { if (!File.Exists(path)) Save(Read()); return true; });
    public bool IsMigrationPending => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "new-api-migration.pending.json"))
        || Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!, "new-api-migration.pending.json"));
    public bool LegacyAccessKeyEnabled => WithLock(() => Read().LegacyAccessKeyEnabled);

    public ApiHubAdminSnapshot Snapshot(Guid? actorTokenId = null, DateTimeOffset? now = null) => WithLock(() =>
    {
        var state = Read(); RequireAdmin(state, actorTokenId);
        var today = DateOnly.FromDateTime((now ?? DateTimeOffset.Now).LocalDateTime);
        return new ApiHubAdminSnapshot(state.LegacyAccessKeyEnabled, state.Users.ToArray(), state.Tokens.Select(token =>
            new ApiHubAdminTokenView(token.Id, token.UserId, token.Name, token.Revoked, token.ExpiresAt, token.Models.ToArray(), token.Limits,
                token.Lifetime, token.Days.SingleOrDefault(day => day.Date == today)?.Usage ?? ApiHubAdminUsage.Empty(),
                state.Pending.Count(item => item.TokenId == token.Id), token.AllowedUpstreamIds?.ToArray(), token.InferenceBlockedReason)).ToArray(), state.Audit.ToArray());
    });

    public (string Name, string Owner, ApiHubAdminUsage Lifetime, ApiHubAdminUsage Today, int PendingRequests, GatewayLedgerReview Review)
        ReadTokenReconciliationReview(Guid tokenId, DateTimeOffset? now = null) => WithLock(() =>
    {
        var (state, review) = ReadReconciliationState(GatewayLedgerScope.Token, tokenId, now);
        var token = Token(state, tokenId);
        var owner = state.Users.Single(user => user.Id == token.UserId);
        var day = token.Days.SingleOrDefault(item => item.Date == review.Date)?.Usage ?? ApiHubAdminUsage.Empty();
        return (token.Name, owner.Name, token.Lifetime, day, state.Pending.Count(item => item.TokenId == tokenId), review);
    });

    public (string Name, ApiHubAdminUsage Lifetime, ApiHubAdminUsage Today, GatewayLedgerReview Review)
        ReadUserReconciliationReview(Guid userId, DateTimeOffset? now = null) => WithLock(() =>
    {
        var (state, review) = ReadReconciliationState(GatewayLedgerScope.SharedUser, userId, now);
        var user = state.Users.SingleOrDefault(item => item.Id == userId) ?? throw new ApiHubAdminException(404, "user_not_found");
        var pending = state.Pending.Count(item => state.Tokens.Any(token => token.Id == item.TokenId && token.UserId == userId));
        if (pending != 0) throw new InvalidDataException($"用户「{user.Name}」有 {pending} 条在途记录，请先逐一核对其令牌账本。");
        var day = user.SharedDays.SingleOrDefault(item => item.Date == review.Date)?.Usage ?? ApiHubAdminUsage.Empty();
        return (user.Name, user.SharedLifetime, day, review);
    });

    private (ApiHubAdminState State, GatewayLedgerReview Review) ReadReconciliationState(GatewayLedgerScope scope, Guid subjectId, DateTimeOffset? now)
    {
        var state = Read(captureRevision: true, out var revision);
        var today = AccountingDate(now);
        RequireReconciliationAvailable(state, today);
        return (state, new GatewayLedgerReview(path, today, revision, scope, subjectId));
    }

    public ApiHubAdminPrincipal Authenticate(string key, DateTimeOffset? now = null) => WithLock(() =>
    {
        if (key.Length is < 32 or > 8192) throw new ApiHubAdminException(401, "invalid_api_key");
        var supplied = Convert.FromHexString(Hash(key));
        try
        {
            var state = Read();
            var token = state.Tokens.FirstOrDefault(item => CryptographicOperations.FixedTimeEquals(supplied, Convert.FromHexString(item.KeyHash)));
            if (token is null) throw new ApiHubAdminException(401, "invalid_api_key");
            return Principal(state, token.Id, now ?? DateTimeOffset.UtcNow);
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    });

    public void AuthorizeModel(Guid tokenId, string model) => WithLock(() =>
    {
        var principal = Principal(Read(), tokenId, DateTimeOffset.UtcNow);
        if (!principal.Models.Contains(model, StringComparer.Ordinal)) throw new ApiHubAdminException(403, "model_not_allowed");
        return true;
    });

    public ApiHubAdminUser CreateUser(ApiHubAdminCreateUser request, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    {
        var user = new ApiHubAdminUser { Id = Guid.NewGuid(), Name = request.Name, Role = request.Role, Enabled = request.Enabled };
        state.Users.Add(user); Audit(state, actorTokenId, "create_user", user.Id); return user;
    });
    public void UpdateUser(ApiHubAdminUpdateUser request, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    {
        var user = state.Users.SingleOrDefault(item => item.Id == request.Id) ?? throw new ApiHubAdminException(404, "user_not_found");
        user.Name = request.Name; user.Role = request.Role; user.Enabled = request.Enabled;
        Audit(state, actorTokenId, "update_user", user.Id); return true;
    });

    public ApiHubAdminIssuedToken CreateToken(ApiHubAdminCreateToken request, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    {
        if (!state.Users.Any(user => user.Id == request.UserId && user.Enabled)) throw new ApiHubAdminException(400, "user_unavailable");
        if (request.ExpiresAt <= DateTimeOffset.UtcNow) throw new ApiHubAdminException(400, "expiry_must_be_future");
        var key = "ahl_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var token = new ApiHubAdminToken
        {
            Id = Guid.NewGuid(), UserId = request.UserId, Name = request.Name, KeyHash = Hash(key), CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = request.ExpiresAt, Revoked = false, Models = request.Models?.ToList() ?? [], Limits = request.Limits,
            Lifetime = ApiHubAdminUsage.Empty(), Days = []
        };
        state.Tokens.Add(token); Audit(state, actorTokenId, "create_token", token.Id);
        return new ApiHubAdminIssuedToken(token.Id, token.UserId, token.Name, key, token.ExpiresAt);
    });
    public ApiHubAdminIssuedToken CreateScopedClientToken(Guid userId, string name, string[] models, Guid[] upstreamIds) => Mutate(null, state =>
    {
        var user = state.Users.SingleOrDefault(item => item.Id == userId && item.Enabled && item.Role == ApiHubAdminRole.User)
            ?? throw new ApiHubAdminException(400, "client_user_unavailable");
        if (upstreamIds.Length == 0 || models.Length == 0) throw new ApiHubAdminException(400, "client_scope_required");
        var key = "ahl_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var token = new ApiHubAdminToken
        {
            Id = Guid.NewGuid(), UserId = user.Id, Name = name, KeyHash = Hash(key), CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = null, Revoked = false, Models = models.ToList(), AllowedUpstreamIds = upstreamIds.ToList(), Limits = new(),
            InferenceBlockedReason = user.MigrationMaximumUsd is not null && user.SharedLimits.TotalUsd is null ? "migration_billing_acceptance_required" : "",
            Lifetime = ApiHubAdminUsage.Empty(), Days = []
        };
        state.Tokens.Add(token); Audit(state, null, "create_scoped_client_token", token.Id);
        return new ApiHubAdminIssuedToken(token.Id, user.Id, token.Name, key, null);
    });
    public void UpdateToken(ApiHubAdminUpdateToken request, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    {
        var token = Token(state, request.Id);
        if (token.Revoked) throw new ApiHubAdminException(409, "token_revoked");
        if (request.ExpiresAt <= DateTimeOffset.UtcNow) throw new ApiHubAdminException(400, "expiry_must_be_future");
        token.Name = request.Name; token.Models = request.Models?.ToList() ?? []; token.Limits = request.Limits; token.ExpiresAt = request.ExpiresAt;
        Audit(state, actorTokenId, "update_token", token.Id); return true;
    });
    public void RevokeToken(Guid id, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    { Token(state, id).Revoked = true; Audit(state, actorTokenId, "revoke_token", id); return true; });
    public void SetLegacyAccess(bool enabled, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    { state.LegacyAccessKeyEnabled = enabled; Audit(state, actorTokenId, enabled ? "enable_legacy_key" : "disable_legacy_key", Guid.Empty); return true; });

    public Guid BeginRequest(Guid tokenId, string model, HubModelPricing? price, DateTimeOffset? now = null, Guid? upstreamId = null, long? expectedImages = null) => WithLock(() =>
    {
        var at = now ?? DateTimeOffset.Now; var state = Read(); var principal = Principal(state, tokenId, at);
        if (IsMigrationPending) throw new ApiHubAdminException(503, "migration_incomplete");
        if (!principal.Models.Contains(model, StringComparer.Ordinal)) throw new ApiHubAdminException(403, "model_not_allowed");
        var today = DateOnly.FromDateTime(at.LocalDateTime);
        if (today < state.LatestDate) throw new ApiHubAdminException(503, "token_ledger_clock_rollback");
        state.LatestDate = today;
        var token = Token(state, tokenId); var day = Day(state, token, today);
        if (token.AllowedUpstreamIds is { } allowed && (upstreamId is null || !allowed.Contains(upstreamId.Value)))
            throw new ApiHubAdminException(403, "upstream_not_allowed");
        if (token.InferenceBlockedReason.Length > 0) throw new ApiHubAdminException(429, token.InferenceBlockedReason);
        var user = state.Users.Single(item => item.Id == token.UserId);
        if (user.MigrationMaximumUsd is not null && user.SharedLimits.TotalUsd is null)
            throw new ApiHubAdminException(429, "migration_billing_acceptance_required");
        var userDay = UserDay(state, user, today);
        if (expectedImages is { } images)
        {
            ValidateImageAllowance(token.Limits, token.Lifetime, day.Usage, price, images, "token");
            ValidateImageAllowance(user.SharedLimits, user.SharedLifetime, userDay.Usage, price, images, "user");
        }
        if (HasLimits(user.SharedLimits))
        {
            if (state.Pending.Any(item => state.Tokens.Any(other => other.Id == item.TokenId && other.UserId == user.Id)))
                throw new ApiHubAdminException(429, "user_accounting_pending");
            ValidateAllowance(user.SharedLimits, user.SharedLifetime, userDay.Usage, "user");
            if ((user.SharedLimits.DailyUsd is not null || user.SharedLimits.TotalUsd is not null) && price is null)
                throw new ApiHubAdminException(429, "user_price_missing");
        }
        if (state.Pending.Any(item => item.TokenId == tokenId)) throw new ApiHubAdminException(429, "token_accounting_pending");
        if (state.Pending.Count >= 16) throw new ApiHubAdminException(503, "token_ledger_busy");
        ValidateAllowance(token.Limits, token.Lifetime, day.Usage, "token");
        if ((token.Limits.DailyUsd is not null || token.Limits.TotalUsd is not null) && price is null) throw new ApiHubAdminException(429, "token_price_missing");
        var id = Guid.NewGuid(); state.Pending.Add(new() { Id = id, TokenId = tokenId, Date = today, Pricing = price });
        Save(state); return id;
    });

    public void CancelBeforeSubmission(Guid requestId) => WithLock(() =>
    {
        var state = Read(); var item = Pending(state, requestId); state.Pending.Remove(item); Save(state); return true;
    });
    public void CompleteRequest(Guid requestId, HubUsageLogEntry? entry) => WithLock(() =>
    {
        var state = Read(); var item = Pending(state, requestId); var token = Token(state, item.TokenId);
        AddUsage(token.Lifetime, entry, item.Pricing); AddUsage(token.Days.Single(day => day.Date == item.Date).Usage, entry, item.Pricing);
        var user = state.Users.Single(user => user.Id == token.UserId);
        AddUsage(user.SharedLifetime, entry, item.Pricing); AddUsage(UserDay(state, user, item.Date).Usage, entry, item.Pricing);
        state.Pending.Remove(item); Save(state); return true;
    });

    public void Reconcile(Guid tokenId, ApiHubAdminUsage lifetime, ApiHubAdminUsage todayUsage, DateTimeOffset? now = null) =>
        ReconcileTokenCore(tokenId, lifetime, todayUsage, now, null);

    public void ReconcileReviewed(GatewayLedgerReview review, Guid tokenId, ApiHubAdminUsage lifetime,
        ApiHubAdminUsage todayUsage, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        ReconcileTokenCore(tokenId, lifetime, todayUsage, now, review);
    }

    private void ReconcileTokenCore(Guid tokenId, ApiHubAdminUsage lifetime, ApiHubAdminUsage todayUsage,
        DateTimeOffset? now, GatewayLedgerReview? review) => ReconcileLedger(review, GatewayLedgerScope.Token, tokenId, now, (state, today) =>
    {
        state.LatestDate = today; var token = Token(state, tokenId); var day = Day(state, token, today);
        // Verified lifetime totals settle older reservations without inventing their daily split.
        foreach (var pending in state.Pending.Where(item => item.TokenId == tokenId && item.Date != today))
        {
            var historical = token.Days.Single(item => item.Date == pending.Date).Usage;
            historical.UsageUnknown = true; historical.CostUnknown = true;
        }
        SetVerified(token.Lifetime, lifetime); SetVerified(day.Usage, todayUsage);
        // A token reconciliation cannot establish how the user's aggregate split changed.
        // This also prevents removing a killed request's reservation from silently restoring shared credit.
        var user = state.Users.Single(item => item.Id == token.UserId);
        user.SharedLifetime.UsageUnknown = true; user.SharedLifetime.CostUnknown = true;
        var sharedDay = UserDay(state, user, today); sharedDay.Usage.UsageUnknown = true; sharedDay.Usage.CostUnknown = true;
        if (token.Lifetime.InputTokens < day.Usage.InputTokens || token.Lifetime.OutputTokens < day.Usage.OutputTokens || token.Lifetime.KnownUsd < day.Usage.KnownUsd)
            throw new InvalidDataException("总累计不能小于今日累计。");
        state.Pending.RemoveAll(item => item.TokenId == tokenId); Audit(state, null, "reconcile_token_usage", tokenId);
    });

    private static void SetVerified(ApiHubAdminUsage target, ApiHubAdminUsage verified)
    {
        verified.Validate();
        if (verified.InputTokens < target.InputTokens || verified.OutputTokens < target.OutputTokens || verified.KnownUsd < target.KnownUsd)
            throw new InvalidDataException("核对后的总额不得小于已知累计。");
        target.InputTokens = verified.InputTokens; target.OutputTokens = verified.OutputTokens; target.KnownUsd = verified.KnownUsd;
        target.Images = Math.Max(target.Images, verified.Images);
        target.UsageUnknown = false; target.CostUnknown = false;
    }
    public void AcceptMigration(ApiHubAdminAcceptMigration request, Guid? actorTokenId = null) => Mutate(actorTokenId, state =>
    {
        request.Limits.Validate();
        var user = state.Users.SingleOrDefault(item => item.Id == request.UserId) ?? throw new ApiHubAdminException(404, "user_not_found");
        if (user.MigrationMaximumUsd is not { } ceiling || request.Limits.TotalUsd is not { } total || total > ceiling || request.Limits.DailyUsd > total)
            throw new ApiHubAdminException(400, "migration_budget_exceeds_source_balance");
        if (state.Pending.Any(item => state.Tokens.Any(token => token.Id == item.TokenId && token.UserId == user.Id)))
            throw new ApiHubAdminException(409, "user_accounting_pending");
        user.SharedLimits = request.Limits;
        foreach (var token in state.Tokens.Where(item => item.UserId == user.Id && item.InferenceBlockedReason == "migration_billing_acceptance_required"))
            token.InferenceBlockedReason = "";
        Audit(state, actorTokenId, "accept_local_migration_budget", user.Id); return true;
    });
    public void ReconcileUser(Guid userId, ApiHubAdminUsage lifetime, ApiHubAdminUsage todayUsage, DateTimeOffset? now = null) =>
        ReconcileUserCore(userId, lifetime, todayUsage, now, null);

    public void ReconcileUserReviewed(GatewayLedgerReview review, Guid userId, ApiHubAdminUsage lifetime,
        ApiHubAdminUsage todayUsage, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        ReconcileUserCore(userId, lifetime, todayUsage, now, review);
    }

    private void ReconcileUserCore(Guid userId, ApiHubAdminUsage lifetime, ApiHubAdminUsage todayUsage,
        DateTimeOffset? now, GatewayLedgerReview? review) => ReconcileLedger(review, GatewayLedgerScope.SharedUser, userId, now, (state, today) =>
    {
        var user = state.Users.SingleOrDefault(item => item.Id == userId) ?? throw new ApiHubAdminException(404, "user_not_found");
        if (state.Pending.Any(item => state.Tokens.Any(token => token.Id == item.TokenId && token.UserId == user.Id)))
            throw new InvalidDataException("请先逐一核对此用户令牌的在途记录。");
        state.LatestDate = today; var day = UserDay(state, user, today);
        SetVerified(user.SharedLifetime, lifetime); SetVerified(day.Usage, todayUsage);
        if (lifetime.InputTokens < todayUsage.InputTokens || lifetime.OutputTokens < todayUsage.OutputTokens || lifetime.KnownUsd < todayUsage.KnownUsd)
            throw new InvalidDataException("总累计不能小于今日累计。");
        Audit(state, null, "reconcile_user_usage", user.Id);
    });

    private void ReconcileLedger(GatewayLedgerReview? review, GatewayLedgerScope scope, Guid subjectId, DateTimeOffset? now,
        Action<ApiHubAdminState, DateOnly> change) => WithLock(() =>
    {
        var state = Read(review is not null, out var revision);
        var today = AccountingDate(now);
        review?.RequireCurrent(path, today, revision, scope, subjectId);
        if (review is not null) RequireReconciliationAvailable(state, today);
        else if (today < state.LatestDate) throw new InvalidDataException("系统日期早于账本日期。");
        change(state, today);
        Save(state);
        return true;
    });
    private void RequireReconciliationAvailable(ApiHubAdminState state, DateOnly today)
    {
        if (IsMigrationPending) throw new InvalidDataException("网关迁移尚未完成，不能核对账本。请先完成迁移，再重新打开核对窗口。");
        if (today < state.LatestDate) throw new InvalidDataException("系统日期早于账本日期。");
    }

    private static DateOnly AccountingDate(DateTimeOffset? now) => DateOnly.FromDateTime((now ?? DateTimeOffset.Now).LocalDateTime);
    private static bool HasLimits(ApiHubAdminLimits limits) => limits.DailyTokens is not null || limits.TotalTokens is not null || limits.DailyUsd is not null || limits.TotalUsd is not null;
    private static void ValidateImageAllowance(ApiHubAdminLimits limits, ApiHubAdminUsage total, ApiHubAdminUsage day, HubModelPricing? price, long images, string subject)
    {
        if (limits.DailyTokens is not null || limits.TotalTokens is not null) throw new ApiHubAdminException(429, subject + "_usage_unit_unsupported");
        decimal expectedCost;
        try { expectedCost = ApiHubAdminUsageAccounting.ImageReservation(price, images); }
        catch (InvalidDataException) { throw new ApiHubAdminException(429, "budget_image_price_missing"); }
        if (limits.TotalUsd is { } totalLimit && total.KnownUsd + expectedCost > totalLimit || limits.DailyUsd is { } dayLimit && day.KnownUsd + expectedCost > dayLimit)
            throw new ApiHubAdminException(429, subject + "_quota_exceeded");
    }
    private static void ValidateAllowance(ApiHubAdminLimits limits, ApiHubAdminUsage total, ApiHubAdminUsage day, string subject)
    {
        if (total.UsageUnknown || day.UsageUnknown || (limits.TotalUsd is not null && total.CostUnknown) || (limits.DailyUsd is not null && day.CostUnknown))
            throw new ApiHubAdminException(429, subject + "_accounting_unknown");
        if (limits.TotalTokens is { } tt && checked(total.InputTokens + total.OutputTokens) >= tt || limits.DailyTokens is { } dt && checked(day.InputTokens + day.OutputTokens) >= dt
            || limits.TotalUsd is { } tu && total.KnownUsd >= tu || limits.DailyUsd is { } du && day.KnownUsd >= du)
            throw new ApiHubAdminException(429, subject + "_quota_exceeded");
    }
    private static ApiHubAdminUsageDay UserDay(ApiHubAdminState state, ApiHubAdminUser user, DateOnly today)
    {
        var day = user.SharedDays.SingleOrDefault(item => item.Date == today);
        if (day is not null) return day;
        while (user.SharedDays.Count >= 32)
        {
            var oldest = user.SharedDays.Where(item => !state.Pending.Any(pending => pending.Date == item.Date && state.Tokens.Any(token => token.Id == pending.TokenId && token.UserId == user.Id)))
                .OrderBy(item => item.Date).FirstOrDefault() ?? throw new InvalidDataException("用户未结算历史达到保留边界。");
            user.SharedDays.Remove(oldest);
        }
        day = new() { Date = today, Usage = ApiHubAdminUsage.Empty() }; user.SharedDays.Add(day); return day;
    }
    private static ApiHubAdminUsageDay Day(ApiHubAdminState state, ApiHubAdminToken token, DateOnly today)
    {
        var day = token.Days.SingleOrDefault(item => item.Date == today);
        if (day is not null) return day;
        while (token.Days.Count >= 32)
        {
            var oldest = token.Days.Where(item => !state.Pending.Any(pending => pending.TokenId == token.Id && pending.Date == item.Date)).OrderBy(item => item.Date).FirstOrDefault()
                ?? throw new InvalidDataException("令牌未结算历史达到保留边界。");
            token.Days.Remove(oldest);
        }
        day = new() { Date = today, Usage = ApiHubAdminUsage.Empty() }; token.Days.Add(day); return day;
    }
    private static void AddUsage(ApiHubAdminUsage usage, HubUsageLogEntry? entry, HubModelPricing? price)
    {
        var input = entry?.InputTokens is >= 0 ? entry.InputTokens.Value : 0;
        var output = entry?.OutputTokens is >= 0 ? entry.OutputTokens.Value : 0;
        usage.InputTokens = checked(usage.InputTokens + input); usage.OutputTokens = checked(usage.OutputTokens + output);
        usage.Images = checked(usage.Images + (entry?.ImageCount ?? 0));
        var known = ApiHubAdminUsageAccounting.Known(entry); var cost = ApiHubAdminUsageAccounting.Cost(entry, price);
        usage.UsageUnknown |= !known; usage.CostUnknown |= cost is null;
        if (cost is { } knownCost) usage.KnownUsd += knownCost;
    }
    private static ApiHubAdminToken Token(ApiHubAdminState state, Guid id) => state.Tokens.SingleOrDefault(item => item.Id == id) ?? throw new ApiHubAdminException(404, "token_not_found");
    private static ApiHubAdminPending Pending(ApiHubAdminState state, Guid id) => state.Pending.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("令牌在途记录缺失。");
    private static ApiHubAdminPrincipal Principal(ApiHubAdminState state, Guid tokenId, DateTimeOffset now)
    {
        var token = Token(state, tokenId); var user = state.Users.Single(item => item.Id == token.UserId);
        if (token.Revoked || !user.Enabled || token.ExpiresAt <= now) throw new ApiHubAdminException(401, "invalid_api_key");
        return new(token.Id, user.Id, user.Role, token.Models.ToArray(), token.AllowedUpstreamIds?.ToArray());
    }
    private static void RequireAdmin(ApiHubAdminState state, Guid? tokenId)
    {
        if (tokenId is { } id && Principal(state, id, DateTimeOffset.UtcNow).Role != ApiHubAdminRole.Admin)
            throw new ApiHubAdminException(403, "admin_required");
    }
    private static void Audit(ApiHubAdminState state, Guid? actor, string action, Guid subject)
    {
        if (state.Audit.Count >= 500) state.Audit.RemoveAt(0);
        state.Audit.Add(new(DateTimeOffset.UtcNow, actor, action, subject));
    }
    private T Mutate<T>(Guid? actor, Func<ApiHubAdminState, T> change) => WithLock(() =>
    { var state = Read(); RequireAdmin(state, actor); var result = change(state); Save(state); return result; });
    private ApiHubAdminState Read() => Read(captureRevision: false, out _);
    private ApiHubAdminState Read(bool captureRevision, out GatewayLedgerFileRevision? revision)
    {
        revision = null;
        var backup = File.Exists(path + ".bak"); if (backup) _ = ReadFile(path + ".bak", captureRevision: false, out _);
        if (!File.Exists(path))
        {
            if (backup || Directory.Exists(path)) throw new InvalidDataException("本机用户与令牌主文件缺失。");
            return new() { SchemaVersion = 1, LegacyAccessKeyEnabled = true, LatestDate = DateOnly.FromDateTime(DateTime.Now),
                Users = [new() { Id = LocalAdminId, Name = "本机管理员", Role = ApiHubAdminRole.Admin, Enabled = true }], Tokens = [], Pending = [], Audit = [] };
        }
        return ReadFile(path, captureRevision, out revision);
    }
    private static ApiHubAdminState ReadFile(string file, bool captureRevision, out GatewayLedgerFileRevision? revision)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, captureRevision ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("本机用户与令牌文件超过大小上限。");
        revision = captureRevision ? GatewayLedgerFileRevision.Capture(stream) : null;
        try
        {
            using var document = JsonDocument.Parse(stream); Unique(document.RootElement);
            var state = document.RootElement.Deserialize<ApiHubAdminState>(Store.Json) ?? throw new InvalidDataException("本机用户与令牌文件为空。");
            state.Validate(); return state;
        }
        catch (JsonException error) { throw new InvalidDataException("本机用户与令牌文件损坏。", error); }
    }
    private void Save(ApiHubAdminState state)
    {
        state.Validate();
        if (JsonSerializer.SerializeToUtf8Bytes(state, Store.Json).Length > 8 * 1024 * 1024) throw new InvalidDataException("本机用户与令牌文件超过大小上限。");
        Store.Save(path, state);
    }
    internal ApiHubAdminState PrepareMigration(IReadOnlyCollection<ApiHubAdminUser> users, IReadOnlyCollection<ApiHubAdminToken> tokens) => WithLock(() =>
    {
        var state = Read();
        foreach (var user in users)
            if (!state.Users.Any(item => item.Id == user.Id)) state.Users.Add(user);
        foreach (var token in tokens)
            if (!state.Tokens.Any(item => item.Id == token.Id)) state.Tokens.Add(token);
        // Imported API keys must never gain this application's administrative privileges.
        if (tokens.Any(token => state.Users.Any(user => user.Id == token.UserId && user.Role == ApiHubAdminRole.Admin)))
            throw new InvalidDataException("迁移 API 令牌不能继承管理 API 权限。");
        if (tokens.Count > 0) state.LegacyAccessKeyEnabled = false;
        Audit(state, null, "import_new_api_configuration", Guid.Empty); state.Validate(); return state;
    });
    private static void Unique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject()) { if (!names.Add(property.Name)) throw new InvalidDataException("管理数据字段重复。"); Unique(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Unique(item);
    }
    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, mutexName); bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("本机用户与令牌账本正在写入。");
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
