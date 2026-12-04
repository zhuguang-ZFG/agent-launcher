namespace AgentLauncher.Core;

public sealed record GitWorktreeEntry(
    string WorktreePath,
    string BranchName,
    string CommitHash,
    bool IsMain);

public sealed record GitRepoSummary(
    bool IsGitRepo,
    string CurrentBranch,
    int ChangedFileCount,
    string DiffStatSummary,
    IReadOnlyList<GitWorktreeEntry> Worktrees);

public sealed record DetectedTechStack(
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> Frameworks,
    IReadOnlyList<string> BuildTools,
    string SuggestedAgentRulesMarkdown);
