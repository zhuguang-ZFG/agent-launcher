namespace AgentLauncher.Core;

public sealed record ProxyKernelInfo(
    string Name,
    string ExecutablePath,
    string Kind);

public sealed record HostMappingEntry(
    string IpAddress,
    string Hostname,
    string Comment = "");

public sealed record UnifiedScheduleSummary(
    bool AutoCheckInEnabled,
    int PendingCheckInCount,
    int DueFlashcardCount,
    int CleanerCandidateCount,
    string SummaryText);
