namespace AgentLauncher.Core;

public sealed class HubAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Family { get; set; } = "auto";
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int? EarliestCheckInHour { get; set; }
    public bool RequireReloginBeforeCheckIn { get; set; }
    public string LastStatus { get; set; } = "未检查";
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? CheckInPeriodEndsAt { get; set; }
    public HubAccount Copy() => (HubAccount)MemberwiseClone();
    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || UserId is null || UserId.Length > 128 || UserName is null || UserName.Length > 200 || LastStatus is null || LastStatus.Length > 500)
            throw new InvalidDataException("账号名称或身份格式无效。");
        if (Family is not ("auto" or "new-api" or "veloera" or "sub2api" or "sub2api-pro" or "sub2api-user" or "sub2api-chatflows" or "xiaobai"))
            throw new InvalidDataException("不支持的站点类型。");
        if (EarliestCheckInHour is < 0 or > 23)
            throw new InvalidDataException("最早签到小时必须在 0 到 23 之间。");
        _ = HubUrls.Normalize(BaseUrl);
    }
}

public enum HubCheckInState { Succeeded, AlreadyChecked, LoginRequired, VerificationRequired, Unsupported, Disabled, Failed, Uncertain, Cancelled }
public sealed record HubCheckInResult(HubCheckInState State, string Message, string? Reward = null, DateTimeOffset? PeriodEndsAt = null);
public sealed record HubIdentity(string UserId, string UserName, string Family, bool IsAdmin, string Summary = "", decimal? PrimaryQuota = null, decimal? UsedQuota = null);
public sealed record HubGatewayRow(string Id, string Name, string Detail, bool? Enabled = null);
public sealed record HubGatewaySnapshot(HubIdentity Identity, string Summary, HubGatewayRow[] Models, HubGatewayRow[] Tokens, HubGatewayRow[] Channels, string[] Notices);

public sealed class HubUpstream
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string EncryptedApiKey { get; set; } = "";
    public string EncryptedRequestOverrides { get; set; } = "";
    public bool AllowInsecureHttp { get; set; }
    public int Weight { get; set; } = 1;
    public string Protocol { get; set; } = "openai";
    public string AuthMode { get; set; } = "bearer";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.Ordinal);
    public HubUpstream Copy() => new() { Id = Id, Name = Name, BaseUrl = BaseUrl, EncryptedApiKey = EncryptedApiKey, EncryptedRequestOverrides = EncryptedRequestOverrides, AllowInsecureHttp = AllowInsecureHttp, Weight = Weight, Protocol = Protocol, AuthMode = AuthMode, Enabled = Enabled, Models = new(Models, StringComparer.Ordinal) };
    public void Validate()
    {
        if (Weight is < 1 or > 1000)
            throw new InvalidDataException("上游权重必须在 1 到 1000 之间。");
        if (Protocol is not ("openai" or "anthropic" or "gemini") || AuthMode is not ("bearer" or "api-key") || Protocol == "openai" && AuthMode != "bearer")
            throw new InvalidDataException("上游协议或认证方式无效。");
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || string.IsNullOrWhiteSpace(EncryptedApiKey) || EncryptedApiKey.Length > 32768 || EncryptedRequestOverrides is null || EncryptedRequestOverrides.Length > 32768 || Models is null || Models.Count is < 1 or > 256
            || Models.Any(pair => !ValidModel(pair.Key) || !ValidModel(pair.Value))) throw new InvalidDataException("上游名称、密钥或模型映射无效。");
        _ = HubUrls.NormalizeUpstream(BaseUrl, AllowInsecureHttp);
    }
    private static bool ValidModel(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && !value.Any(char.IsControl);
}

public sealed class HubLocalGatewaySettings
{
    public int Port { get; set; } = 18473;
    public string EncryptedAccessKey { get; set; } = "";
    public List<HubUpstream> Upstreams { get; set; } = [];
    public HubRoutingStrategy RoutingStrategy { get; set; } = HubRoutingStrategy.Sequential;
    public GatewayBudgetPolicy? BudgetPolicy { get; set; }
    public HubLocalGatewaySettings Copy() => new()
    {
        Port = Port,
        EncryptedAccessKey = EncryptedAccessKey,
        Upstreams = Upstreams.Select(item => item.Copy()).ToList(),
        RoutingStrategy = RoutingStrategy,
        BudgetPolicy = BudgetPolicy?.Copy()
    };
    public void Validate()
    {
        if (Port is < 1024 or > 65535 || EncryptedAccessKey is null || EncryptedAccessKey.Length > 32768 || Upstreams is null || Upstreams.Count > 1024 || Upstreams.Any(item => item is null) || Upstreams.Select(item => item.Id).Distinct().Count() != Upstreams.Count)
            throw new InvalidDataException("本机网关端口或上游配置无效。");
        foreach (var upstream in Upstreams) upstream.Validate();
        BudgetPolicy?.Validate();
    }
}

public sealed class ApiHubState
{
    public int SchemaVersion { get; set; } = 2;
    public List<HubAccount> Accounts { get; set; } = [];
    public HubLocalGatewaySettings LocalGateway { get; set; } = new();
    public List<HubClientProfile> ClientProfiles { get; set; } = [];
    public List<HubCodexProfile> CodexProfiles { get; set; } = [];
    public List<HubMcpServer> McpServers { get; set; } = [];
    public List<HubPromptTemplate> Prompts { get; set; } = [];
    public HubAutoCheckInSettings AutoCheckIn { get; set; } = new();
    public List<HubMultiClientProfile> MultiClientProfiles { get; set; } = [];
    public ApiHubState Copy() => new()
    {
        SchemaVersion = SchemaVersion,
        Accounts = Accounts.Select(item => item.Copy()).ToList(),
        LocalGateway = LocalGateway.Copy(),
        ClientProfiles = ClientProfiles.Select(item => item.Copy()).ToList(),
        CodexProfiles = CodexProfiles.Select(item => item.Copy()).ToList(),
        McpServers = McpServers.Select(item => item.Copy()).ToList(),
        Prompts = Prompts.Select(item => item.Copy()).ToList(),
        AutoCheckIn = AutoCheckIn.Copy(),
        MultiClientProfiles = MultiClientProfiles.Select(item => item.Copy()).ToList()
    };
    public void Validate()
    {
        if (SchemaVersion != 2 || Accounts is null || Accounts.Count > 500 || Accounts.Any(item => item is null) || Accounts.Select(item => item.Id).Distinct().Count() != Accounts.Count || LocalGateway is null
            || ClientProfiles is null || ClientProfiles.Count > 128 || ClientProfiles.Any(item => item is null) || ClientProfiles.Select(item => item.Id).Distinct().Count() != ClientProfiles.Count
            || CodexProfiles is null || CodexProfiles.Count > 128 || CodexProfiles.Any(item => item is null) || CodexProfiles.Select(item => item.Id).Distinct().Count() != CodexProfiles.Count
            || McpServers is null || McpServers.Count > 128 || McpServers.Any(item => item is null) || McpServers.Select(item => item.Id).Distinct().Count() != McpServers.Count
            || Prompts is null || Prompts.Count > 128 || Prompts.Any(item => item is null) || Prompts.Select(item => item.Id).Distinct().Count() != Prompts.Count
            || AutoCheckIn is null
            || MultiClientProfiles is null || MultiClientProfiles.Count > 128 || MultiClientProfiles.Any(item => item is null) || MultiClientProfiles.Select(item => item.Id).Distinct().Count() != MultiClientProfiles.Count)
            throw new InvalidDataException("账号与网关配置版本或结构无效，原文件保留。");
        foreach (var account in Accounts) account.Validate();
        foreach (var profile in ClientProfiles) profile.Validate();
        foreach (var codex in CodexProfiles) codex.Validate();
        foreach (var mcp in McpServers) mcp.Validate();
        foreach (var prompt in Prompts) prompt.Validate();
        foreach (var multiClient in MultiClientProfiles) multiClient.Validate();
        AutoCheckIn.Validate();
        LocalGateway.Validate();
    }
}

public sealed record HubUpstreamHealth(
    Guid UpstreamId,
    string Name,
    string State,
    int ConsecutiveFailures,
    long LastLatencyMs,
    DateTimeOffset? CooldownUntil,
    string LastErrorCode);

public sealed record HubUsageLogEntry(
    DateTimeOffset Timestamp,
    string Protocol,
    string ModelAlias,
    string UpstreamName,
    int StatusCode,
    long LatencyMs,
    long? InputTokens,
    long? OutputTokens,
    string? ErrorCode,
    long? ImageCount = null);

public sealed record HubTokenCreateRequest(
    string Name,
    bool UnlimitedQuota = true,
    long RemainQuota = 0,
    long ExpiredTime = -1)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name != Name.Trim() || Name.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(Name) > 50)
            throw new InvalidDataException("令牌名称不能为空，且最多 50 字节。");
        if (!UnlimitedQuota && RemainQuota < 0)
            throw new InvalidDataException("剩余额度不能为负数。");
        if (RemainQuota < 0)
            throw new InvalidDataException("剩余额度不能为负数。");
        if (ExpiredTime < -1)
            throw new InvalidDataException("过期时间无效。");
    }
}

public static class HubUrls
{
    public static string NormalizeUpstream(string value, bool allowInsecureHttp)
    {
        if (allowInsecureHttp && !string.IsNullOrWhiteSpace(value) && value.Length <= 2048 && !value.Any(char.IsControl)
            && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == "http"
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return uri.AbsoluteUri.TrimEnd('/');
        return Normalize(value);
    }
    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(char.IsControl) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("请输入 HTTPS 站点地址（本机服务可使用 HTTP），不含账号、查询参数或片段。");
        return uri.AbsoluteUri.TrimEnd('/');
    }
}
