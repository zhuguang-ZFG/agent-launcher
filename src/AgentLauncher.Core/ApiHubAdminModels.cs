namespace AgentLauncher.Core;

public enum ApiHubAdminRole { User, Admin }

public sealed record ApiHubAdminUser
{
    public required Guid Id { get; init; }
    public required string Name { get; set; }
    public required ApiHubAdminRole Role { get; set; }
    public required bool Enabled { get; set; }
    public ApiHubAdminLimits SharedLimits { get; set; } = new();
    public ApiHubAdminUsage SharedLifetime { get; init; } = ApiHubAdminUsage.Empty();
    public List<ApiHubAdminUsageDay> SharedDays { get; init; } = [];
    public decimal? MigrationMaximumUsd { get; init; }
    public decimal? ImportedUsedUsd { get; init; }
}

public sealed record ApiHubAdminLimits
{
    public long? DailyTokens { get; init; }
    public decimal? DailyUsd { get; init; }
    public long? TotalTokens { get; init; }
    public decimal? TotalUsd { get; init; }
    public void Validate()
    {
        if (DailyTokens is <= 0 || TotalTokens is <= 0 || DailyUsd is <= 0 || TotalUsd is <= 0)
            throw new InvalidDataException("令牌日限额和总限额必须大于 0，留空表示不限。");
    }
}

public sealed record ApiHubAdminUsage
{
    public required long InputTokens { get; set; }
    public required long OutputTokens { get; set; }
    public required decimal KnownUsd { get; set; }
    public required bool UsageUnknown { get; set; }
    public required bool CostUnknown { get; set; }
    public long Images { get; set; }
    public void Validate()
    {
        if (InputTokens < 0 || OutputTokens < 0 || InputTokens > long.MaxValue - OutputTokens || KnownUsd < 0 || Images < 0)
            throw new InvalidDataException("令牌消费累计无效。");
    }
    public static ApiHubAdminUsage Empty() => new() { InputTokens = 0, OutputTokens = 0, KnownUsd = 0, UsageUnknown = false, CostUnknown = false };
}

public sealed record ApiHubAdminUsageDay
{
    public required DateOnly Date { get; init; }
    public required ApiHubAdminUsage Usage { get; init; }
}

public sealed record ApiHubAdminToken
{
    public required Guid Id { get; init; }
    public required Guid UserId { get; init; }
    public required string Name { get; set; }
    public required string KeyHash { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset? ExpiresAt { get; set; }
    public required bool Revoked { get; set; }
    public required List<string> Models { get; set; }
    public List<Guid>? AllowedUpstreamIds { get; init; }
    public string InferenceBlockedReason { get; set; } = "";
    public decimal? ImportedUsedUsd { get; init; }
    public required ApiHubAdminLimits Limits { get; set; }
    public required ApiHubAdminUsage Lifetime { get; init; }
    public required List<ApiHubAdminUsageDay> Days { get; init; }
}

public sealed record ApiHubAdminPending
{
    public required Guid Id { get; init; }
    public required Guid TokenId { get; init; }
    public required DateOnly Date { get; init; }
    public required HubModelPricing? Pricing { get; init; }
}

public sealed record ApiHubAdminAudit(DateTimeOffset At, Guid? ActorTokenId, string Action, Guid SubjectId);

public sealed record ApiHubAdminState
{
    public required int SchemaVersion { get; init; }
    public required bool LegacyAccessKeyEnabled { get; set; }
    public required DateOnly LatestDate { get; set; }
    public required List<ApiHubAdminUser> Users { get; init; }
    public required List<ApiHubAdminToken> Tokens { get; init; }
    public required List<ApiHubAdminPending> Pending { get; init; }
    public required List<ApiHubAdminAudit> Audit { get; init; }

    public void Validate()
    {
        if (SchemaVersion != 1 || LatestDate == default || Users is null || Users.Count is < 1 or > 64 || Tokens is null || Tokens.Count > 512
            || Pending is null || Pending.Count > 16 || Audit is null || Audit.Count > 500
            || Users.Any(user => user is null || user.Id == Guid.Empty || !ValidName(user.Name) || !Enum.IsDefined(user.Role))
            || Users.Select(user => user.Id).Distinct().Count() != Users.Count || !Users.Any(user => user.Enabled && user.Role == ApiHubAdminRole.Admin)
            || Tokens.Any(token => token is null || token.Id == Guid.Empty || !ValidName(token.Name) || !Users.Any(user => user.Id == token.UserId)
                || token.KeyHash is null || token.KeyHash.Length != 64 || !token.KeyHash.All(Uri.IsHexDigit) || token.CreatedAt == default
                || token.Limits is null || token.Lifetime is null || token.Days is null || token.Days.Count > 32 || token.Models is null || token.Models.Count > 256
                || token.Models.Any(model => !ValidModel(model)) || token.Models.Distinct(StringComparer.Ordinal).Count() != token.Models.Count)
            || Tokens.Any(token => token.AllowedUpstreamIds is { } upstreams && (upstreams.Count > 1024 || upstreams.Contains(Guid.Empty) || upstreams.Distinct().Count() != upstreams.Count)
                || token.InferenceBlockedReason is null || token.InferenceBlockedReason.Length > 128 || token.InferenceBlockedReason.Any(char.IsControl))
            || Tokens.Select(token => token.Id).Distinct().Count() != Tokens.Count || Tokens.Select(token => token.KeyHash).Distinct(StringComparer.Ordinal).Count() != Tokens.Count
            || Pending.Any(item => item is null || item.Id == Guid.Empty || !Tokens.Any(token => token.Id == item.TokenId && token.Days.Any(day => day.Date == item.Date)))
            || Pending.Select(item => item.Id).Distinct().Count() != Pending.Count
            || Pending.Select(item => item.TokenId).Distinct().Count() != Pending.Count
            || Audit.Any(item => item is null || item.At == default || !ValidName(item.Action)))
            throw new InvalidDataException("本机用户与令牌账本结构无效；原文件保留，网关拒绝新请求。");
        foreach (var token in Tokens)
        {
            token.Limits.Validate(); token.Lifetime.Validate();
            if (token.Days.Any(day => day is null || day.Date == default || day.Date > LatestDate || day.Usage is null)
                || token.Days.Select(day => day.Date).Distinct().Count() != token.Days.Count)
                throw new InvalidDataException("令牌日账本无效。");
            foreach (var day in token.Days) day.Usage.Validate();
        }
        foreach (var user in Users)
        {
            if (user.SharedLimits is null || user.SharedLifetime is null || user.SharedDays is null || user.SharedDays.Count > 32
                || user.MigrationMaximumUsd is < 0 || user.ImportedUsedUsd is < 0
                || user.SharedDays.Any(day => day is null || day.Date == default || day.Date > LatestDate || day.Usage is null)
                || user.SharedDays.Select(day => day.Date).Distinct().Count() != user.SharedDays.Count)
                throw new InvalidDataException("用户共享账本无效。");
            user.SharedLimits.Validate(); user.SharedLifetime.Validate();
            foreach (var day in user.SharedDays) day.Usage.Validate();
        }
        foreach (var pending in Pending) pending.Pricing?.Validate();
    }
    public static bool ValidName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 80 && value == value.Trim() && !value.Any(char.IsControl);
    public static bool ValidModel(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && value == value.Trim() && !value.Any(char.IsControl);
}

public sealed record ApiHubAdminPrincipal(Guid TokenId, Guid UserId, ApiHubAdminRole Role, string[] Models, Guid[]? AllowedUpstreamIds = null);
public sealed record ApiHubAdminIssuedToken(Guid Id, Guid UserId, string Name, string Key, DateTimeOffset? ExpiresAt);
public sealed record ApiHubAdminTokenView(Guid Id, Guid UserId, string Name, bool Revoked, DateTimeOffset? ExpiresAt, string[] Models,
    ApiHubAdminLimits Limits, ApiHubAdminUsage Lifetime, ApiHubAdminUsage Today, int PendingRequests, Guid[]? AllowedUpstreamIds = null, string InferenceBlockedReason = "");
public sealed record ApiHubAdminSnapshot(bool LegacyAccessKeyEnabled, ApiHubAdminUser[] Users, ApiHubAdminTokenView[] Tokens, ApiHubAdminAudit[] Audit);
public sealed record ApiHubAdminCreateUser(string Name, ApiHubAdminRole Role = ApiHubAdminRole.User, bool Enabled = true);
public sealed record ApiHubAdminUpdateUser(Guid Id, string Name, ApiHubAdminRole Role, bool Enabled);
public sealed record ApiHubAdminCreateToken(Guid UserId, string Name, string[] Models, ApiHubAdminLimits Limits, DateTimeOffset? ExpiresAt = null);
public sealed record ApiHubAdminUpdateToken(Guid Id, string Name, string[] Models, ApiHubAdminLimits Limits, DateTimeOffset? ExpiresAt = null);
public sealed record ApiHubAdminId(Guid Id);
public sealed record ApiHubAdminLegacy(bool Enabled);
public sealed record ApiHubAdminAcceptMigration(Guid UserId, ApiHubAdminLimits Limits);
