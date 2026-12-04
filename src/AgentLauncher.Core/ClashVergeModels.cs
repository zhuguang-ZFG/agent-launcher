namespace AgentLauncher.Core;

public sealed record ClashProfileEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string SubscriptionUrl { get; set; } = "";
    public string LocalConfigPath { get; set; } = "";
    public string EncryptedSubscriptionUrl { get; set; } = "";
    public string EncryptedConfig { get; set; } = "";
    public string EncryptedEnhancements { get; set; } = "";
    public bool AutoUpdate { get; set; }
    public int UpdateIntervalMinutes { get; set; } = 1440;
    public DateTimeOffset? LastRefreshAttemptUtc { get; set; }
    public string LastRefreshError { get; set; } = "";
    public Dictionary<string, string> SelectedNodes { get; set; } = new(StringComparer.Ordinal);
    public int NodeCount { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool IsActive { get; set; }
}

public sealed record ClashProxyGroupInfo(
    string Name,
    string Type,
    string CurrentNode,
    IReadOnlyList<string> AllNodes);

public sealed record ClashProxyNodeInfo(
    string Name,
    string Type,
    int? DelayMs,
    bool Alive);

public sealed record ClashRuntimeState(
    bool IsKernelRunning,
    bool SystemProxyEnabled,
    int MixedPort,
    int ControllerPort,
    string Mode,
    Guid? ActiveProfileId);

public sealed record ClashConnectionInfo(
    string Id,
    string Host,
    string Network,
    string Type,
    string Rule,
    string Chain,
    long UploadBytes,
    long DownloadBytes);

public sealed record ClashConnectionsSnapshot(
    long UploadTotalBytes,
    long DownloadTotalBytes,
    IReadOnlyList<ClashConnectionInfo> Connections);

public sealed class ClashStoreState
{
    public List<ClashProfileEntry> Profiles { get; set; } = [];
    public Guid? ActiveProfileId { get; set; }
    public int MixedPort { get; set; } = 7890;
    public int ControllerPort { get; set; } = 9090;
    public string Mode { get; set; } = "rule";
    public bool AutoEnableSystemProxy { get; set; }
}

public sealed record ClashVergeImportCandidate(string SourceId, string Name, string ConfigPath, bool IsCurrent, string EncryptedSubscriptionUrl)
{
    public string EncryptedEnhancements { get; init; } = "";
    public bool AutoUpdate { get; init; }
    public int UpdateIntervalMinutes { get; init; } = 1440;
    public Dictionary<string, string> SelectedNodes { get; init; } = new(StringComparer.Ordinal);
}
public sealed record ClashVergeArchiveFile(string RelativePath, string EncryptedContent);
public sealed record ClashVergeImportSummary(int ProfilesImported, int FilesArchived, Guid? ActiveProfileId);
