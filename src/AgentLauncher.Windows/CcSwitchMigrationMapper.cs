using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

internal static class CcSwitchMigrationMapper
{
    internal static (ApiHubState State, CcSwitchProviderMapping[] Mappings, int Prompts) Project(CcSwitchSourceSnapshot source, ApiHubState current, ApiHubStore protector)
    {
        var next = current.Copy(); var mappings = new List<CcSwitchProviderMapping>();
        foreach (var row in source.Tables.GetValueOrDefault("providers") ?? [])
        {
            var app = Text(row, "app_type"); var sourceId = Text(row, "id"); var name = SafeName(app + " · " + Text(row, "name"));
            var id = Identity(source.SourcePath, "provider", app + ":" + sourceId);
            string? rejectedCredential = null;
            try
            {
                using var document = JsonDocument.Parse(Text(row, "settings_config"));
                using var metadata = JsonDocument.Parse(First(Text(row, "meta"), "{}"));
                var config = document.RootElement;
                var meta = metadata.RootElement;
                if (RequiresManagedAuthentication(row, meta))
                {
                    mappings.Add(ArchiveSubscription(next, protector, sourceId, app, name, id, config, meta));
                    continue;
                }
                var connection = ConfiguredConnection(app, config, meta);
                var baseUrl = HubUrls.Normalize(connection.BaseUrl);
                if (IsSubscriptionEndpoint(new Uri(baseUrl)))
                {
                    mappings.Add(ArchiveSubscription(next, protector, sourceId, app, name, id, config, meta, connection));
                    continue;
                }
                var overrideJson = ProjectedOverrides(app, config, meta);
                if (!IsStaticCredential(connection.ApiKey))
                {
                    rejectedCredential = connection.ApiKey;
                    throw new InvalidDataException("凭据为脚本、环境引用、占位值或非法 HTTP 字符；仅加密归档，不执行表达式或启用静态上游。");
                }
                var models = connection.Models.Distinct(StringComparer.Ordinal).Where(model => !string.IsNullOrWhiteSpace(model)).ToArray();
                if (models.Length is 0 or > 256 || models.Any(model => model.Length > 160 || model.Any(char.IsControl))) throw new InvalidDataException("没有可明确映射的模型列表。");
                var aliases = models.ToDictionary(model => Alias(id, model), model => model, StringComparer.Ordinal);
                var upstream = new HubUpstream { Id = id, Name = "CCS " + name, BaseUrl = baseUrl, EncryptedApiKey = protector.Protect(connection.ApiKey), Protocol = connection.Protocol,
                    AuthMode = connection.AuthMode, Enabled = true, Models = aliases, EncryptedRequestOverrides = overrideJson.Length == 0 ? "" : protector.Protect(overrideJson) };
                upstream.Name = SafeName(upstream.Name); upstream.Validate();
                var existing = next.LocalGateway.Upstreams.FirstOrDefault(item => item.Id == id);
                if (existing is not null)
                {
                    var same = MatchesUpstream(existing, upstream.Name, baseUrl, connection, aliases, overrideJson, protector);
                    mappings.Add(new(sourceId, app, name, same ? "已导入" : "冲突，仅归档", same ? "固定导入 ID 已存在，本次不重复添加或覆盖。" : "目标已存在不同配置，保留目标；源的全部字段仍归档。", id, models.Length));
                    continue;
                }
                var primary = models[0];
                if (app == "claude")
                {
                    var profile = overrideJson.Length == 0
                        ? new HubClientProfile { Id = id, Name = upstream.Name, BaseUrl = baseUrl, EncryptedApiKey = upstream.EncryptedApiKey, Model = primary, AuthMode = connection.AuthMode }
                        : new HubClientProfile { Id = id, Name = upstream.Name, UseLocalGateway = true, Model = Alias(id, primary), AuthMode = "bearer" };
                    profile.Validate();
                    if (next.ClientProfiles.Any(item => item.Id == id)) throw new InvalidDataException("目标客户端 ID 冲突，保留目标。");
                    next.ClientProfiles.Add(profile);
                }
                else if (app == "codex")
                {
                    var profile = new HubCodexProfile { Id = id, Name = upstream.Name, ProfileName = "ccs-" + id.ToString("N")[..16], UseLocalGateway = true,
                        Model = Alias(id, primary), ApiKeyEnvironmentVariable = "AGENT_LAUNCHER_API_KEY" };
                    profile.Validate();
                    if (next.CodexProfiles.Any(item => item.Id == id)) throw new InvalidDataException("目标客户端 ID 冲突，保留目标。");
                    next.CodexProfiles.Add(profile);
                }
                else
                {
                    var profile = new HubMultiClientProfile { Id = id, Name = upstream.Name, ClientKind = app is "gemini" or "agy" ? HubMultiClientKind.GeminiCli : HubMultiClientKind.CustomCli,
                        UseLocalGateway = true, Model = Alias(id, primary), AuthMode = app is "gemini" or "agy" ? "api-key" : "bearer" };
                    profile.Validate();
                    if (next.MultiClientProfiles.Any(item => item.Id == id)) throw new InvalidDataException("目标客户端 ID 冲突，保留目标。");
                    next.MultiClientProfiles.Add(profile);
                }
                next.LocalGateway.Upstreams.Add(upstream);
                mappings.Add(new(sourceId, app, name, "可导入", app == "claude" ? "Claude 主模型与上游；角色模型/扩展设置完整归档，未改外部客户端。"
                    : app == "codex" ? "Codex 经本机网关访问加密上游；推理/上下文/存储等原生设置仅归档。"
                    : "上游及通用客户端配置；原生 CLI 的工具、OAuth、路由等扩展仅归档。", id, models.Length));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
            {
                var legacy = next.LocalGateway.Upstreams.FirstOrDefault(item => item.Id == id);
                var detail = SafeReason(ex);
                if (rejectedCredential is not null && legacy is not null && protector.Unprotect(legacy.EncryptedApiKey) == rejectedCredential)
                {
                    // Upgrade only this source-owned projection. Preserve the expression in encrypted evidence, never execute it.
                    legacy.Enabled = false;
                    detail = "旧版误投影的静态上游已禁用；原凭据表达式完整加密保留，不执行。";
                }
                mappings.Add(new(sourceId, app, name, "仅归档", detail, null, 0));
            }
        }
        var prompts = 0;
        foreach (var row in source.Tables.GetValueOrDefault("prompts") ?? [])
        {
            var id = Identity(source.SourcePath, "prompt", Text(row, "app_type") + ":" + Text(row, "id"));
            if (next.Prompts.Any(item => item.Id == id)) continue;
            var content = Text(row, "content");
            if (SensitiveTextRedactor.Redact(content, new RedactionOptions(RedactPrivatePaths: false, RedactEmailsAndPhones: false)).ReplacementCount != 0) continue;
            var app = Text(row, "app_type");
            var prompt = new HubPromptTemplate { Id = id, Name = SafeName("CCS " + Text(row, "name")), Content = content, Enabled = Flag(row, "enabled"),
                SyncClaude = app == "claude", SyncCodex = app == "codex", SyncOmp = app == "omp", SyncPi = app == "pi" };
            try { prompt.Validate(); next.Prompts.Add(prompt); prompts++; }
            catch (InvalidDataException) { /* Original content remains in the encrypted source archive. */ }
        }
        if (next.LocalGateway.Upstreams.Count > current.LocalGateway.Upstreams.Count && next.LocalGateway.EncryptedAccessKey.Length == 0)
            next.LocalGateway.EncryptedAccessKey = protector.Protect(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        next.Validate(); return (next, mappings.ToArray(), prompts);
    }

    internal static HubMcpServer[] McpServers(CcSwitchSourceSnapshot source, string client)
    {
        if (client is not ("claude" or "codex")) throw new ArgumentException("只支持受控 Claude/Codex MCP 配置应用。");
        var servers = new List<HubMcpServer>();
        foreach (var row in source.Tables.GetValueOrDefault("mcp_servers") ?? [])
        {
            if (!Flag(row, "enabled_" + client)) continue;
            using var document = JsonDocument.Parse(Text(row, "server_config")); var config = document.RootElement;
            if (config.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object && headers.EnumerateObject().Any())
                throw new InvalidDataException("源 MCP 包含当前客户端管理器无法保真的 headers；已归档，未应用。");
            var server = new HubMcpServer { Id = Identity(source.SourcePath, "mcp", Text(row, "id")), Name = Text(row, "id"), Transport = First(Text(config, "type"), "stdio"),
                Command = Text(config, "command"), Url = Text(config, "url"), Enabled = true, SyncClaude = client == "claude", SyncCodex = client == "codex", SyncPi = false };
            if (config.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array) server.Arguments = args.EnumerateArray().Select(item => item.GetString() ?? throw new InvalidDataException("MCP 参数不是字符串。")).ToList();
            if (config.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object) server.Environment = env.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.GetString() ?? throw new InvalidDataException("MCP 环境值不是字符串。"), StringComparer.Ordinal);
            server.Validate(); servers.Add(server);
        }
        return servers.ToArray();
    }

    private static bool RequiresManagedAuthentication(JsonElement row, JsonElement metadata)
    {
        if (IsManagedType(Text(row, "provider_type")) || IsManagedType(Text(metadata, "provider_type"))
            || IsManagedType(Text(metadata, "providerType")) || Text(metadata, "githubAccountId").Length != 0) return true;
        var binding = Object(metadata, "authBinding");
        // In CC Switch a missing source defaults to provider_config; an explicit unknown source is not a static key.
        return binding.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => false,
            JsonValueKind.Object => binding.TryGetProperty("source", out var source) &&
                (source.ValueKind != JsonValueKind.String || source.GetString() != "provider_config"),
            _ => true
        };

        static bool IsManagedType(string type) => type.Contains("oauth", StringComparison.OrdinalIgnoreCase)
            || type.Contains("copilot", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSubscriptionEndpoint(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        if (host.Equals("githubcopilot.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase)) return true;
        if (!host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase)) return false;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        const string codexPath = "/backend-api/codex";
        return path.Equals(codexPath, StringComparison.Ordinal) || path.StartsWith(codexPath + "/", StringComparison.Ordinal);
    }

    private static CcSwitchProviderMapping ArchiveSubscription(ApiHubState state, ApiHubStore protector, string sourceId,
        string app, string name, Guid id, JsonElement config, JsonElement metadata, Connection? connection = null)
    {
        var upstream = state.LocalGateway.Upstreams.FirstOrDefault(item => item.Id == id);
        var claude = app == "claude" ? state.ClientProfiles.FirstOrDefault(item => item.Id == id) : null;
        var codex = app == "codex" ? state.CodexProfiles.FirstOrDefault(item => item.Id == id) : null;
        var multi = app is not ("claude" or "codex") ? state.MultiClientProfiles.FirstOrDefault(item => item.Id == id) : null;
        if (upstream is null && claude is null && codex is null && multi is null)
            return new(sourceId, app, name, "仅归档", "需要原订阅登录或认证绑定不受支持；不会导入静态密钥。", null, 0);

        var conflict = new CcSwitchProviderMapping(sourceId, app, name, "冲突，仅归档", "订阅认证不能导入；已有配置不同或无法核对，请手动检查。", null, 0);
        if (upstream is null || upstream.Weight != 1 || upstream.AllowInsecureHttp) return conflict;
        try
        {
            var original = connection ?? ConfiguredConnection(app, config, metadata);
            var url = HubUrls.Normalize(original.BaseUrl);
            var models = original.Models.Where(model => !string.IsNullOrWhiteSpace(model)).Distinct(StringComparer.Ordinal).ToArray();
            if (models.Length == 0) return conflict;
            var overrideJson = ProjectedOverrides(app, config, metadata);
            var expectedName = SafeName("CCS " + name);
            var aliases = models.ToDictionary(model => Alias(id, model), model => model, StringComparer.Ordinal);
            if (!MatchesUpstream(upstream, expectedName, url, original, aliases, overrideJson, protector)) return conflict;

            var alias = Alias(id, models[0]);
            if (claude is not null && (claude.Name != expectedName || (overrideJson.Length == 0
                ? claude.UseLocalGateway || claude.BaseUrl != url || claude.Model != models[0] || claude.AuthMode != original.AuthMode
                    || protector.Unprotect(claude.EncryptedApiKey) != original.ApiKey
                : !claude.UseLocalGateway || claude.Model != alias || claude.AuthMode != "bearer"))) return conflict;
            if (codex is not null && (codex.Name != expectedName || !codex.UseLocalGateway || codex.Model != alias
                || codex.ProfileName != "ccs-" + id.ToString("N")[..16] || codex.ApiKeyEnvironmentVariable != "AGENT_LAUNCHER_API_KEY")) return conflict;
            if (multi is not null && (multi.Name != expectedName || !multi.UseLocalGateway || multi.Model != alias
                || multi.CustomConfigPath is not null || multi.EnvironmentPreset != "openai"
                || (app is "gemini" or "agy" ? multi.ClientKind != HubMultiClientKind.GeminiCli || multi.AuthMode != "api-key"
                    : multi.ClientKind != HubMultiClientKind.CustomCli || multi.AuthMode != "bearer"))) return conflict;

            var changed = upstream.Enabled || claude is not null || codex is not null || multi is not null;
            // Confirmation uses the normal migration transaction, keeping the original Hub configuration for restore.
            upstream.Enabled = false;
            if (claude is not null) state.ClientProfiles.Remove(claude);
            if (codex is not null) state.CodexProfiles.Remove(codex);
            if (multi is not null) state.MultiClientProfiles.Remove(multi);
            return new(sourceId, app, name, "仅归档", changed
                ? "确认导入后停用旧订阅上游并移除其未修改的 Hub 客户端配置。" : "旧订阅上游已停用；不会重新启用。", null, 0);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException or CryptographicException or InvalidOperationException)
        {
            return conflict;
        }
    }

    private static bool MatchesUpstream(HubUpstream existing, string name, string url, Connection connection,
        Dictionary<string, string> aliases, string overrideJson, ApiHubStore protector) =>
        existing.Name == name && existing.BaseUrl == url && existing.Protocol == connection.Protocol && existing.AuthMode == connection.AuthMode
        && existing.Models.Count == aliases.Count && aliases.All(pair => existing.Models.TryGetValue(pair.Key, out var model) && model == pair.Value)
        && protector.Unprotect(existing.EncryptedApiKey) == connection.ApiKey
        && (existing.EncryptedRequestOverrides.Length == 0 ? "" : protector.Unprotect(existing.EncryptedRequestOverrides)) == overrideJson;

    private static Connection ConfiguredConnection(string app, JsonElement config, JsonElement metadata)
    {
        var connection = Extract(app, config);
        var field = Text(metadata, "apiKeyField");
        return app == "claude" && field is ("ANTHROPIC_API_KEY" or "ANTHROPIC_AUTH_TOKEN")
            ? connection with { ApiKey = Text(Object(config, "env"), field), AuthMode = field == "ANTHROPIC_API_KEY" ? "api-key" : "bearer" }
            : connection;
    }

    private static string ProjectedOverrides(string app, JsonElement config, JsonElement metadata)
    {
        var overrides = RequestOverrides(app, config, metadata);
        return overrides.Headers.Count == 0 ? "" : JsonSerializer.Serialize(overrides, Store.Json);
    }

    private sealed record Connection(string BaseUrl, string ApiKey, string Protocol, string AuthMode, string[] Models);
    private static Connection Extract(string app, JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object) throw new InvalidDataException("配置不是对象，原文仅归档。");
        if (app is "claude" or "agy" or "gemini")
        {
            var env = Object(config, "env");
            if (app == "claude") return new(Text(env, "ANTHROPIC_BASE_URL"), First(Text(env, "ANTHROPIC_AUTH_TOKEN"), Text(env, "ANTHROPIC_API_KEY")), "anthropic",
                Text(env, "ANTHROPIC_AUTH_TOKEN").Length > 0 ? "bearer" : "api-key", new[] { First(Text(env, "ANTHROPIC_MODEL"), Text(env, "ANTHROPIC_DEFAULT_SONNET_MODEL"), Text(env, "ANTHROPIC_DEFAULT_OPUS_MODEL")) }
                    .Concat(env.ValueKind == JsonValueKind.Object ? env.EnumerateObject().Where(pair => pair.Name.EndsWith("_MODEL", StringComparison.Ordinal) && pair.Value.ValueKind == JsonValueKind.String).Select(pair => pair.Value.GetString()!) : []).ToArray());
            return new(First(Text(env, "GOOGLE_GEMINI_BASE_URL"), Text(env, "GEMINI_BASE_URL")), Text(env, "GEMINI_API_KEY"), "gemini", "api-key",
                [First(Text(env, "GEMINI_MODEL"), Text(Object(config, "config"), "model"))]);
        }
        if (app is "codex" or "grokbuild")
        {
            var toml = Scalars(Text(config, "config"));
            if (app == "codex")
            {
                var selected = Get(toml, "model_provider");
                var prefix = "model_providers." + selected + ".";
                var wire = Get(toml, prefix + "wire_api");
                if (wire is not ("responses" or "chat" or "")) throw new InvalidDataException("Codex wire_api 无法可靠映射。");
                return new(Get(toml, prefix + "base_url"), First(Text(Object(config, "auth"), "OPENAI_API_KEY"), Get(toml, prefix + "experimental_bearer_token")), "openai", "bearer", [Get(toml, "model")]);
            }
            var backend = Unique(toml, "api_backend");
            if (backend is not ("responses" or "openai" or "chat")) throw new InvalidDataException("Grokbuild 后端无法可靠映射。");
            return new(Unique(toml, "base_url"), Unique(toml, "api_key"), "openai", "bearer", [Unique(toml, "model")]);
        }
        if (app is "kimi" or "kimicode")
        {
            var provider = app == "kimi" ? Object(config, "provider") : config;
            var kind = Text(provider, "type");
            if (kind is not ("openai" or "anthropic")) throw new InvalidDataException("Kimi 原生或 OAuth 认证未映射，配置完整归档。");
            return new(Text(provider, "base_url"), Text(provider, "api_key"), kind, kind == "anthropic" ? "api-key" : "bearer", Models(config));
        }
        if (app is "omp" or "pi" or "openclaw" or "dsh" or "zcode" or "opencode")
        {
            var options = Object(config, "options"); var protocol = First(Text(config, "api"), Text(config, "kind"));
            var mapped = protocol switch { "openai" or "openai-compatible" or "openai-completions" or "openai-responses" => "openai", "anthropic" or "anthropic-messages" => "anthropic", _ => throw new InvalidDataException("客户端协议无法可靠映射，配置完整归档。") };
            return new(First(Text(config, "baseUrl"), Text(config, "baseURL"), Text(options, "baseURL")), First(Text(config, "apiKey"), Text(options, "apiKey")), mapped,
                mapped == "anthropic" && !Flag(config, "authHeader") ? "api-key" : "bearer", Models(config));
        }
        throw new InvalidDataException("该客户端类型暂不支持原生配置投影，全部字段已纳入归档。");
    }

    private static string[] Models(JsonElement config)
    {
        if (!config.TryGetProperty("models", out var models)) return [Text(config, "model")];
        if (models.ValueKind == JsonValueKind.Array) return models.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : First(Text(item, "id"), Text(item, "model"))).ToArray();
        if (models.ValueKind == JsonValueKind.Object) return models.EnumerateObject().Select(pair => First(Text(pair.Value, "model"), pair.Name)).ToArray();
        return [];
    }

    private static Dictionary<string, string> Scalars(string toml)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal); var section = "";
        foreach (var raw in toml.Split('\n'))
        {
            var line = StripComment(raw).Trim(); if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']') || line.StartsWith("[[", StringComparison.Ordinal)) throw new InvalidDataException("TOML 表结构无法无损投影，原文完整归档。");
                section = string.Join(".", TomlTableKeys(line[1..^1])) + "."; continue;
            }
            var index = line.IndexOf('='); if (index < 1) throw new InvalidDataException("TOML 语句无法明确识别，原文完整归档。");
            var key = section + line[..index].Trim(); var value = line[(index + 1)..].Trim();
            if (result.ContainsKey(key)) throw new InvalidDataException("TOML 存在重复配置键。");
            if (value.StartsWith("\"\"\"", StringComparison.Ordinal) || value.StartsWith("'''", StringComparison.Ordinal)) throw new InvalidDataException("多行 TOML 字符串保留在原文归档。");
            if (value.StartsWith('"')) result[key] = JsonSerializer.Deserialize<string>(value) ?? "";
            else if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') result[key] = value[1..^1];
            else result[key] = value;
        }
        return result;
    }
    private static string StripComment(string line)
    {
        var single = false; var quoted = false; var escape = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i]; if (escape) { escape = false; continue; }
            if (quoted && ch == '\\') { escape = true; continue; }
            if (ch == '"' && !single) quoted = !quoted; else if (ch == '\'' && !quoted) single = !single;
            else if (ch == '#' && !single && !quoted) return line[..i];
        }
        return line;
    }
    private static string[] TomlTableKeys(string text)
    {
        var keys = new List<string>(); var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index == text.Length) throw new InvalidDataException("TOML 表名为空。");
            var start = index;
            if (text[index] is '\'' or '"')
            {
                var quote = text[index++]; var escaped = false; var closed = false;
                while (index < text.Length)
                {
                    var ch = text[index++]; if (escaped) { escaped = false; continue; }
                    if (quote == '"' && ch == '\\') { escaped = true; continue; }
                    if (ch == quote) { closed = true; break; }
                }
                if (!closed) throw new InvalidDataException("TOML 表名引号未闭合。");
                var token = text[start..index]; keys.Add(quote == '"' ? JsonSerializer.Deserialize<string>(token) ?? "" : token[1..^1]);
            }
            else
            {
                while (index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] is '_' or '-')) index++;
                if (index == start) throw new InvalidDataException("TOML 表名无法识别。");
                keys.Add(text[start..index]);
            }
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index == text.Length) break;
            if (text[index++] != '.' || index == text.Length) throw new InvalidDataException("TOML 表名分隔无效。");
        }
        if (keys.Count == 0 || keys.Any(key => key.Length == 0 || key.Any(char.IsControl))) throw new InvalidDataException("TOML 表名无效。");
        return keys.ToArray();
    }
    private static string Unique(Dictionary<string, string> values, string key)
    {
        var candidates = values.Where(pair => pair.Key == key || pair.Key.EndsWith("." + key, StringComparison.Ordinal)).Select(pair => pair.Value).Distinct(StringComparer.Ordinal).ToArray();
        return candidates.Length == 1 ? candidates[0] : throw new InvalidDataException("TOML 包含缺失或多个不同连接值，原文完整归档。");
    }
    private static string Get(Dictionary<string, string> values, string key) => values.GetValueOrDefault(key) ?? "";
    internal static bool IsStaticCredential(string value) => value.Length is >= 1 and <= 8192 && value.All(character => character is >= '!' and <= '~')
        && !value.StartsWith('!') && !value.StartsWith('$') && !value.StartsWith('%') && !value.Contains("${", StringComparison.Ordinal)
        && value is not ("null" or "undefined" or "YOUR_API_KEY" or "your-api-key" or "placeholder" or "sk-placeholder" or "replace-me");
    private static ApiHubAdminRequestOverrides RequestOverrides(string app, JsonElement config, JsonElement metadata)
    {
        var result = new ApiHubAdminRequestOverrides();
        foreach (var value in new[] { config, Object(config, "options") })
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
                foreach (var pair in headers.EnumerateObject()) result.Headers.Add(pair.Name, pair.Value.GetString() ?? throw new InvalidDataException("请求头不是固定字符串。"));
        var userAgent = Text(metadata, "customUserAgent");
        if (userAgent.Length > 0) result.Headers["User-Agent"] = userAgent;
        if (app == "codex")
        {
            var scalars = Scalars(Text(config, "config"));
            foreach (var pair in scalars)
            {
                var marker = pair.Key.IndexOf(".http_headers", StringComparison.Ordinal);
                if (marker < 0) continue;
                var suffix = pair.Key[(marker + ".http_headers".Length)..];
                if (suffix.StartsWith('.')) result.Headers.Add(suffix[1..].Trim('"', '\''), pair.Value);
                else if (suffix.Length == 0)
                    foreach (var header in InlineHeaders(pair.Value)) result.Headers.Add(header.Key, header.Value);
            }
        }
        result.Validate(); return result;
    }
    private static IEnumerable<KeyValuePair<string, string>> InlineHeaders(string text)
    {
        if (!text.StartsWith('{') || !text.EndsWith('}')) throw new InvalidDataException("请求头内联表无法可靠解析。");
        var entries = new List<string>(); var start = 1; var single = false; var quoted = false; var escape = false;
        for (var index = 1; index < text.Length - 1; index++)
        {
            var ch = text[index]; if (escape) { escape = false; continue; }
            if (quoted && ch == '\\') { escape = true; continue; }
            if (ch == '"' && !single) quoted = !quoted; else if (ch == '\'' && !quoted) single = !single;
            else if (ch == ',' && !single && !quoted) { entries.Add(text[start..index]); start = index + 1; }
        }
        if (single || quoted) throw new InvalidDataException("请求头字符串未闭合。");
        entries.Add(text[start..^1]);
        foreach (var entry in entries.Where(entry => !string.IsNullOrWhiteSpace(entry)))
        {
            var index = entry.IndexOf('='); if (index < 1) throw new InvalidDataException("请求头内联项无效。");
            var name = entry[..index].Trim().Trim('"', '\''); var value = entry[(index + 1)..].Trim();
            var decoded = value.StartsWith('"') ? JsonSerializer.Deserialize<string>(value) : value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : null;
            yield return new(name, decoded ?? throw new InvalidDataException("请求头值必须是固定字符串。"));
        }
    }
    private static JsonElement Object(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var result) ? result : default;
    internal static string Text(JsonElement value, string key) => CcSwitchMigrationSource.Text(value, key);
    private static string First(params string[] candidates) => candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    internal static bool Flag(JsonElement value, string key) => Text(value, key) is "1" or "True" or "true";
    internal static Guid Identity(string source, string kind, string id) => new(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(source).ToUpperInvariant() + "\0" + kind + "\0" + id)).AsSpan(0, 16));
    private static string Alias(Guid id, string model) => "ccs-" + id.ToString("N")[..12] + "-" + (model.Length <= 100 ? model : model[..80] + "-" + CcSwitchMigrationSource.Hash(Encoding.UTF8.GetBytes(model))[..16]);
    internal static string SafeName(string value)
    {
        var safe = SensitiveTextRedactor.Redact(value, new RedactionOptions(RedactPrivatePaths: false, RedactEmailsAndPhones: false)).RedactedText;
        safe = new string(safe.Where(ch => !char.IsControl(ch)).ToArray()); return safe.Length <= 80 ? safe : safe[..80];
    }
    private static string SafeReason(Exception error) => error is JsonException ? "原始 JSON/TOML 无法可靠解析，原文完整归档。" : SafeName(error.Message);
}
