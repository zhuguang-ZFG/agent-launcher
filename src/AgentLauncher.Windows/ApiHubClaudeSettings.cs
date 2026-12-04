using AgentLauncher.Core;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentLauncher.Windows;

public static class ApiHubClaudeSettings
{
    private const int MaximumBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32 };

    public static Dictionary<string, string> BuildLaunchEnvironment(HubClientConnection connection)
    {
        connection.Validate();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_BASE_URL"] = HubUrls.Normalize(connection.BaseUrl),
            ["ANTHROPIC_AUTH_TOKEN"] = connection.AuthMode == "bearer" ? connection.ApiKey : "",
            ["ANTHROPIC_API_KEY"] = connection.AuthMode == "api-key" ? connection.ApiKey : "",
            ["CLAUDE_CODE_OAUTH_TOKEN"] = "", ["ANTHROPIC_CUSTOM_HEADERS"] = ""
        };
        foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL" }) env[key] = connection.Model;
        foreach (var key in new[] { "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_USE_ANTHROPIC_AWS", "CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD" }) env[key] = "0";
        return env;
    }

    public static byte[] Apply(byte[]? current, HubClientConnection connection)
    {
        if (connection is null) throw new InvalidDataException("客户端连接配置无效。");
        connection.Validate();
        try
        {
            var root = Read(current);
            if (root.ContainsKey("forceLoginMethod") || root.ContainsKey("forceLoginOrgUUID") || root.ContainsKey("forceLoginGatewayUrl"))
                throw new InvalidDataException("Claude 配置包含登录策略，无法应用网关配置。");
            JsonObject env;
            if (root.TryGetPropertyValue("env", out var existing))
                env = existing as JsonObject ?? throw new InvalidDataException("Claude 环境配置必须为对象。");
            else
            {
                env = new JsonObject();
                root["env"] = env;
            }

            root["model"] = connection.Model;
            foreach (var pair in BuildLaunchEnvironment(connection)) env[pair.Key] = pair.Value;

            var result = JsonSerializer.SerializeToUtf8Bytes(root);
            if (result.Length > MaximumBytes) throw new InvalidDataException("Claude 配置超过大小限制。");
            return result;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException or InvalidOperationException)
        {
            // Parser errors can include original configuration values; never retain them.
            throw new InvalidDataException("Claude 配置不是有效且无歧义的 UTF-8 JSON 对象。");
        }
    }

    private static JsonObject Read(byte[]? current)
    {
        if (current is null) return new JsonObject();
        if (current.Length == 0 || current.Length > MaximumBytes)
            throw new InvalidDataException("Claude 配置为空或超过大小限制。");
        var offset = current.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var json = StrictUtf8.GetString(current, offset, current.Length - offset);
        using var document = JsonDocument.Parse(json, DocumentOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Claude 配置根节点必须为对象。");
        RejectDuplicateProperties(document.RootElement);
        return JsonNode.Parse(json, documentOptions: DocumentOptions)!.AsObject();
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Claude 配置包含重复属性。");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
        }
    }
}
