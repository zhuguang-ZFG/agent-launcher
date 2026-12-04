namespace AgentLauncher.Core;

public enum DeepCleanCategory
{
    SystemTemp,
    CrashDumpsAndWer,
    WindowsUpdateCache,
    ThumbnailCache,
    DevPackageCache,
    BrowserCache,
    LargeInstallers,
    EmptyDirectories
}

public sealed record DeepCleanCandidate(
    string Id,
    DeepCleanCategory Category,
    string Title,
    string Path,
    long EstimatedBytes,
    int FileCount,
    DateTimeOffset LastModifiedUtc,
    string RiskNote = "",
    bool Selected = true)
{
    public bool Selected { get; set; } = Selected;
    public bool DefaultSelected { get; } = Selected;
}

public sealed record DeepCleanScanOptions
{
    public IReadOnlyList<string>? TempRoots { get; init; }
    public IReadOnlyList<string>? CrashDumpRoots { get; init; }
    public IReadOnlyList<string>? WindowsUpdateRoots { get; init; }
    public IReadOnlyList<string>? ThumbnailCacheRoots { get; init; }
    public IReadOnlyList<string>? BrowserCacheRoots { get; init; }
    public IReadOnlyList<string>? DevCacheRoots { get; init; }
    public IReadOnlyList<string>? LargeFileRoots { get; init; }
    public IReadOnlyList<string>? EmptyDirRoots { get; init; }
    public long LargeFileThresholdBytes { get; init; } = 100L * 1024 * 1024;
    public int MinAgeDays { get; init; } = 7;
    public DateTimeOffset? UtcNow { get; init; }
}

public sealed record DeepCleanScanResult(
    DateTimeOffset ScannedAt,
    long TotalBytes,
    long SelectedBytes,
    IReadOnlyList<DeepCleanCandidate> Candidates);

public enum DeepCleanItemStatus { Completed, Previewed, Partial, Protected, InUse, Failed, Missing, PreviewPartial }

public sealed record DeepCleanItemResult(
    string CandidateId,
    string Title,
    string Path,
    DeepCleanItemStatus Status,
    int DeletedFiles,
    long FreedBytes,
    int SkippedProtected,
    int SkippedInUse,
    IReadOnlyList<string> Errors,
    string Message);

public sealed record StartupEntryInfo(
    string Name,
    string Command,
    string Location,
    bool IsSuspicious,
    string Reason);

public sealed record SecurityHygieneReport(
    double MemoryUsedPercent,
    long AvailableMemoryMb,
    long TotalMemoryMb,
    IReadOnlyList<StartupEntryInfo> StartupItems,
    int SuspiciousProcessCount,
    IReadOnlyList<string> Warnings);

public sealed record ProcessSummaryInfo(
    int ProcessId,
    string ProcessName,
    double MemoryMb,
    string ExecutablePath,
    bool IsSuspiciousTemp,
    bool IsProtected,
    DateTimeOffset? StartTimeUtc = null);

public sealed record HostsEntryInfo(
    string IpAddress,
    string HostName,
    bool IsLoopback);

public sealed record SystemProtectionStatus(
    bool? DomainFirewallEnabled,
    bool? PrivateFirewallEnabled,
    bool? PublicFirewallEnabled,
    int CustomHostsCount,
    IReadOnlyList<HostsEntryInfo> NonLoopbackHosts);
