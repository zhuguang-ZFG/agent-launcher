namespace AgentLauncher.Core;

public sealed record AgentConfigSummary(
    string AgentId,
    string DisplayName,
    string ConfigPath,
    bool Exists,
    string ActiveEndpoint,
    string ActiveModel,
    string AuthStatus,
    int McpServerCount,
    IReadOnlyDictionary<string, string> ParsedFields,
    string ParseError);
