namespace AgentLauncher.Core;

public sealed record ContextCapsuleRequest(
    string ProjectDirectory = "",
    bool IncludeGitSummary = true,
    string? SerialOrBuildLog = null,
    string? HardwarePinoutMarkdown = null,
    int MaxBytes = 65536);

public sealed record ContextCapsuleResult(
    string Markdown,
    int ByteCount,
    bool Truncated,
    IReadOnlyList<string> IncludedSections);

public sealed record AgentRelayHandoffRequest(
    string BuilderAgentId = "",
    string ReviewerAgentId = "",
    string WorktreePath = "",
    string BranchName = "",
    string BuilderSummary = "",
    string DiffSummary = "",
    string TestOutput = "");
