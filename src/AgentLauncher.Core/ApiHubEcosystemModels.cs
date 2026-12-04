namespace AgentLauncher.Core;

public sealed class HubAutoCheckInSettings
{
    public bool Enabled { get; set; }
    public int IntervalMinutes { get; set; } = 360;
    public bool CheckInOnStartup { get; set; }
    public HubCheckInWindowPolicy? WindowPolicy { get; set; }

    public HubAutoCheckInSettings Copy() => new()
    {
        Enabled = Enabled,
        IntervalMinutes = IntervalMinutes,
        CheckInOnStartup = CheckInOnStartup,
        WindowPolicy = WindowPolicy?.Copy()
    };

    public void Validate()
    {
        WindowPolicy?.Validate();
        if (IntervalMinutes is < 5 or > 1440)
            throw new InvalidDataException("自动签到间隔必须在 5 到 1440 分钟之间。");
    }
}

public sealed class HubPromptTemplate
{
    private const int MaximumNameLength = 80;
    private const int MaximumContentLength = 262144;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
    public bool SyncClaude { get; set; } = true;
    public bool SyncCodex { get; set; } = true;
    public bool SyncOmp { get; set; }
    public bool SyncPi { get; set; }
    public bool Enabled { get; set; } = true;

    public HubPromptTemplate Copy() => new()
    {
        Id = Id,
        Name = Name,
        Content = Content,
        SyncClaude = SyncClaude,
        SyncCodex = SyncCodex,
        SyncOmp = SyncOmp,
        SyncPi = SyncPi,
        Enabled = Enabled
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("提示词模板标识无效。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaximumNameLength || Name.Any(char.IsControl))
            throw new InvalidDataException("提示词模板名称无效。");
        if (string.IsNullOrWhiteSpace(Content) || Content.Length > MaximumContentLength
            || Content.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("提示词模板内容无效或超过大小限制。");
    }
}

public sealed record HubSkillSummary(
    string Name,
    string Client,
    string DirectoryPath,
    bool HasSkillMarkdown,
    long SizeBytes);

public sealed record HubSessionSummary(
    string Client,
    string SessionId,
    string ProjectOrTitle,
    DateTimeOffset UpdatedAt,
    long SizeBytes);
