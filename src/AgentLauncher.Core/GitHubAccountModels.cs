namespace AgentLauncher.Core;

public sealed record GitHubAccountRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get; set; } = "";
    public string Login { get; set; } = "";
    public long? GitHubUserId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public string HtmlUrl { get; set; } = "";
    public string EncryptedToken { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset AddedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastVerifiedUtc { get; set; }
}

public sealed record GitHubRepoSummary(
    string Name,
    string FullName,
    string Description,
    string HtmlUrl,
    string CloneUrl,
    bool Private,
    string Language,
    int StargazersCount,
    DateTimeOffset UpdatedAt);

public sealed class GitHubAccountStoreState
{
    public List<GitHubAccountRecord> Accounts { get; set; } = [];
    public Guid? ActiveAccountId { get; set; }
}
