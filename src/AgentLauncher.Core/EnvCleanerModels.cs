namespace AgentLauncher.Core;

public enum CleanerLevel
{
    TempSafe,
    BuildCache,
    BrowserCache
}

public sealed record CleanerCandidate(
    string Id,
    CleanerLevel Level,
    string Category,
    string Path,
    long EstimatedBytes,
    int FileCount,
    DateTimeOffset LastModifiedUtc,
    bool Selected = true)
{
    public bool Selected { get; set; } = Selected;
}

public sealed record CleanerScanOptions
{
    public IReadOnlyList<string>? TempRoots { get; init; }
    public IReadOnlyList<string>? WorkspaceRoots { get; init; }
    public IReadOnlyList<string>? WebView2Roots { get; init; }
    public int MinAgeDays { get; init; } = 7;
    public bool IncludeTempSafe { get; init; } = true;
    public bool IncludeBuildCache { get; init; } = true;
    public bool IncludeBrowserCache { get; init; } = true;
    public DateTimeOffset? UtcNow { get; init; }
}

public sealed record CleanerScanResult(
    DateTimeOffset ScannedAt,
    long TotalBytes,
    IReadOnlyList<CleanerCandidate> Candidates);

public sealed record CleanerExecuteResult(
    int DeletedFiles,
    long FreedBytes,
    int SkippedProtected,
    IReadOnlyList<string> Errors,
    bool DryRun = false,
    int SkippedInUse = 0)
{
    public IReadOnlyList<DeepCleanItemResult> Items { get; init; } = [];
}
