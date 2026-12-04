using System.Text.Json;

namespace AgentLauncher.Core;

// Deliberately bounded static request rules. Dynamic expressions remain in the migration archive.
public sealed class ApiHubAdminRequestOverrides
{
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, JsonElement> Parameters { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<int, int> ErrorStatusCodes { get; set; } = [];
    private static readonly HashSet<string> AllowedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent", "Accept", "OpenAI-Beta", "Originator", "Session-Id", "Thread-Id", "X-Client-Request-Id",
        "X-Codex-Beta-Features", "X-Codex-Turn-Metadata", "X-Codex-Window-Id", "X-OpenAI-Internal-Codex-Responses-Lite",
        "anthropic-version", "anthropic-beta", "x-app", "x-opencode-session"
    };
    private static readonly HashSet<string> AllowedParameters = new(StringComparer.Ordinal)
    {
        "reasoning_effort", "temperature", "top_p", "max_tokens", "max_completion_tokens", "max_output_tokens",
        "parallel_tool_calls", "stream_options", "thinking", "reasoning", "service_tier", "store"
    };
    public void Validate()
    {
        if (Headers is null || Headers.Count > 32 || Parameters is null || Parameters.Count > 32 || ErrorStatusCodes is null || ErrorStatusCodes.Count > 64
            || Headers.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Headers.Count
            || Headers.Any(pair => !AllowedHeaders.Contains(pair.Key) || pair.Value is null || pair.Value.Length > 4096
                || pair.Value.Any(c => c < ' ' || c > '~') || pair.Value.Contains('{') || pair.Value.Contains('$'))
            || Parameters.Any(pair => !AllowedParameters.Contains(pair.Key) || pair.Value.ValueKind == JsonValueKind.Undefined)
            || ErrorStatusCodes.Any(pair => pair.Key is < 400 or > 599 || pair.Value is < 400 or > 599)
            || JsonSerializer.SerializeToUtf8Bytes(this).Length > 12000)
            throw new InvalidDataException("不支持的静态请求覆盖规则。");
    }
}
