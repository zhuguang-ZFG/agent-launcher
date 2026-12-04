namespace AgentLauncher.Core;

public sealed record CcSwitchProviderMapping(string SourceId, string AppType, string Name, string Status,
    string Detail, Guid? UpstreamId, int ModelCount);
public sealed record CcSwitchSkillMapping(string SourceId, string Name, string SourceDirectory,
    string ManagedRelativeDirectory, int FileCount, string Status);
public sealed record CcSwitchMigrationSummary(string SourcePath, string SourceFingerprint, DateTimeOffset CapturedAt,
    Dictionary<string, int> TableCounts, CcSwitchProviderMapping[] Providers, CcSwitchSkillMapping[] Skills,
    int ArchivedFileCount, long ArchivedBytes, int McpCount, int PromptCount, string[] Notices);
public sealed record CcSwitchMigrationReceipt(Guid Id, DateTimeOffset At, string SourceFingerprint,
    string BeforeStateHash, string AfterStateHash, string ArchiveRelativePath, string ManagedSkillsRelativePath,
    string Phase, CcSwitchMigrationSummary Summary);
