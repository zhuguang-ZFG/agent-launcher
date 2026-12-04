namespace AgentLauncher.Core;

public sealed record ClaudePermissionPreset(
    string Id,
    string Name,
    string Description,
    string[] AllowRules,
    string[] DenyRules,
    string? HooksJsonFragment = null);

public enum CodexSandboxPolicy
{
    ReadOnly,
    WorkspaceWrite,
    DangerFullAccess
}

public enum CodexApprovalPolicy
{
    Untrusted,
    OnFailure,
    OnRequest,
    Never
}

public sealed record AgentPolicyApplyPreview(
    string TargetPath,
    string Summary,
    string MaskedJsonOrToml);
