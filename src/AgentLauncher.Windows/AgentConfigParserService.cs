using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class AgentConfigParserService
{
    private static readonly string[] SecretKeyMarkers =
    [
        "KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "AUTH", "HEADER", "CREDENTIAL", "COOKIE"
    ];

    private static readonly string[] KnownSecretPrefixes =
    [
        "sk-ant-", "sk-proj-", "sk-", "AIza", "ghp_", "gho_", "xoxb-", "xoxp-"
    ];

    public static IReadOnlyList<AgentConfigSummary> InspectAndParseAll(string? userProfileOverride = null)
    {
        var home = ResolveUserProfile(userProfileOverride);
        return
        [
            ParseClaude(home),
            ParseCodex(home),
            ParseGemini(home),
            ParseOpenCode(home),
            ParseAntigravity(home),
            ParseOmp(home),
            ParsePi(home)
        ];
    }

    private static string ResolveUserProfile(string? userProfileOverride)
    {
        if (!string.IsNullOrWhiteSpace(userProfileOverride))
        {
            return Path.GetFullPath(userProfileOverride);
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile) ? "." : Path.GetFullPath(profile);
    }

    private static AgentConfigSummary ParseClaude(string home)
    {
        var settingsPath = Path.Combine(home, ".claude", "settings.json");
        var claudeJsonPath = Path.Combine(home, ".claude.json");
        var exists = File.Exists(settingsPath) || File.Exists(claudeJsonPath);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("claude", "Claude Code", settingsPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var mcpNames = new HashSet<string>(StringComparer.Ordinal);

        if (File.Exists(settingsPath))
        {
            try
            {
                var root = ParseJsonObject(settingsPath);
                if (root is not null)
                {
                    model = GetJsonString(root, "model");
                    CollectMcpServerNames(root["mcpServers"] as JsonObject, mcpNames);

                    if (root["apiKeyHelper"] is JsonValue helperVal && helperVal.TryGetValue<string>(out var helper) && !string.IsNullOrWhiteSpace(helper))
                    {
                        fields["apiKeyHelper"] = helper.Trim();
                        authStatus = "已配置 (Helper)";
                    }

                    if (root["env"] is JsonObject env)
                    {
                        foreach (var kv in env)
                        {
                            var rawVal = kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "";
                            if (string.IsNullOrWhiteSpace(rawVal)) continue;

                            if (string.Equals(kv.Key, "ANTHROPIC_BASE_URL", StringComparison.OrdinalIgnoreCase))
                            {
                                endpoint = SanitizeEndpoint(rawVal);
                                fields[kv.Key] = endpoint;
                            }
                            else if (string.Equals(kv.Key, "ANTHROPIC_MODEL", StringComparison.OrdinalIgnoreCase))
                            {
                                if (string.IsNullOrWhiteSpace(model)) model = rawVal.Trim();
                                fields[kv.Key] = SanitizeValue(kv.Key, rawVal);
                            }
                            else if (IsSecretKeyName(kv.Key))
                            {
                                var masked = MaskSecret(rawVal);
                                fields[kv.Key] = masked;
                                if (kv.Key is "ANTHROPIC_AUTH_TOKEN" or "ANTHROPIC_API_KEY" or "CLAUDE_CODE_OAUTH_TOKEN")
                                {
                                    authStatus = $"已配置 ({masked})";
                                }
                            }
                            else
                            {
                                fields[kv.Key] = SanitizeValue(kv.Key, rawVal);
                            }
                        }

                        if (string.IsNullOrWhiteSpace(model))
                        {
                            model = GetJsonString(env, "ANTHROPIC_DEFAULT_SONNET_MODEL");
                            if (string.IsNullOrWhiteSpace(model)) model = GetJsonString(env, "ANTHROPIC_DEFAULT_OPUS_MODEL");
                            if (string.IsNullOrWhiteSpace(model)) model = GetJsonString(env, "ANTHROPIC_DEFAULT_HAIKU_MODEL");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"settings.json: {RedactError(ex.Message)}");
            }
        }

        if (File.Exists(claudeJsonPath))
        {
            try
            {
                var claudeJson = ParseJsonObject(claudeJsonPath);
                if (claudeJson is not null)
                {
                    CollectMcpServerNames(claudeJson["mcpServers"] as JsonObject, mcpNames);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($".claude.json: {RedactError(ex.Message)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(model)) fields["model"] = model;
        fields["mcpServerCount"] = mcpNames.Count.ToString();

        return new AgentConfigSummary(
            "claude",
            "Claude Code",
            File.Exists(settingsPath) ? settingsPath : claudeJsonPath,
            true,
            endpoint,
            model,
            authStatus,
            mcpNames.Count,
            fields,
            string.Join("; ", errors));
    }

    private static AgentConfigSummary ParseCodex(string home)
    {
        var configPath = Path.Combine(home, ".codex", "config.toml");
        var authPath = Path.Combine(home, ".codex", "auth.json");
        var hasConfig = File.Exists(configPath);
        var hasAuth = File.Exists(authPath);
        var exists = hasConfig || hasAuth;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("codex", "Codex", configPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var mcpCount = 0;

        if (hasConfig)
        {
            try
            {
                var toml = ParseSimpleToml(ReadUtf8Text(configPath));
                var root = toml.GetValueOrDefault("") ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                model = root.GetValueOrDefault("model") ?? "";
                var provider = root.GetValueOrDefault("model_provider") ?? "";
                if (!string.IsNullOrWhiteSpace(model)) fields["model"] = model;
                if (!string.IsNullOrWhiteSpace(provider)) fields["model_provider"] = provider;

                if (root.TryGetValue("model_reasoning_effort", out var effort) && !string.IsNullOrWhiteSpace(effort))
                {
                    fields["model_reasoning_effort"] = effort;
                }

                if (!string.IsNullOrWhiteSpace(provider) &&
                    toml.TryGetValue($"model_providers.{provider}", out var activeProviderSection))
                {
                    if (activeProviderSection.TryGetValue("base_url", out var url) && !string.IsNullOrWhiteSpace(url))
                    {
                        endpoint = SanitizeEndpoint(url);
                        fields["base_url"] = endpoint;
                    }
                    if (activeProviderSection.TryGetValue("wire_api", out var wireApi) && !string.IsNullOrWhiteSpace(wireApi))
                    {
                        fields["wire_api"] = wireApi;
                    }
                    if (activeProviderSection.TryGetValue("env_key", out var envKey) && !string.IsNullOrWhiteSpace(envKey))
                    {
                        fields["env_key"] = envKey;
                    }
                }

                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    foreach (var section in toml)
                    {
                        if (section.Key.StartsWith("model_providers.", StringComparison.OrdinalIgnoreCase) &&
                            section.Value.TryGetValue("base_url", out var url) &&
                            !string.IsNullOrWhiteSpace(url))
                        {
                            endpoint = SanitizeEndpoint(url);
                            fields["base_url"] = endpoint;
                            break;
                        }
                    }
                }

                foreach (var kv in root)
                {
                    if (IsSecretKeyName(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        var masked = MaskSecret(kv.Value);
                        fields[kv.Key] = masked;
                        authStatus = $"已配置 ({masked})";
                    }
                }

                var mcpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sectionName in toml.Keys)
                {
                    if (sectionName.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = sectionName["mcp_servers.".Length..].Split('.')[0];
                        if (!string.IsNullOrWhiteSpace(name)) mcpNames.Add(name);
                    }
                    else if (sectionName.StartsWith("mcp.servers.", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = sectionName["mcp.servers.".Length..].Split('.')[0];
                        if (!string.IsNullOrWhiteSpace(name)) mcpNames.Add(name);
                    }
                }
                mcpCount = mcpNames.Count;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"config.toml: {RedactError(ex.Message)}");
            }
        }

        if (hasAuth)
        {
            fields["auth.json"] = "存在";
            try
            {
                var authObj = ParseJsonObject(authPath);
                if (authObj is not null)
                {
                    var apiKey = GetJsonString(authObj, "OPENAI_API_KEY");
                    if (!string.IsNullOrWhiteSpace(apiKey))
                    {
                        var masked = MaskSecret(apiKey);
                        fields["OPENAI_API_KEY"] = masked;
                        authStatus = $"已配置 ({masked})";
                    }
                    else if (authObj["tokens"] is JsonObject tokens && tokens.Count > 0)
                    {
                        authStatus = "已配置 (OAuth)";
                    }
                    else
                    {
                        authStatus = "已配置 (auth.json)";
                    }
                }
                else
                {
                    authStatus = "已配置 (auth.json)";
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                authStatus = "auth.json 解析异常";
                errors.Add($"auth.json: {RedactError(ex.Message)}");
            }
        }

        fields["mcpServerCount"] = mcpCount.ToString();
        return new AgentConfigSummary(
            "codex",
            "Codex",
            hasConfig ? configPath : authPath,
            true,
            endpoint,
            model,
            authStatus,
            mcpCount,
            fields,
            string.Join("; ", errors));
    }

    private static AgentConfigSummary ParseGemini(string home)
    {
        var envPath = Path.Combine(home, ".gemini", ".env");
        var settingsPath = Path.Combine(home, ".gemini", "settings.json");
        var hasEnv = File.Exists(envPath);
        var hasSettings = File.Exists(settingsPath);
        var exists = hasEnv || hasSettings;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("gemini", "Gemini CLI", envPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var mcpCount = 0;

        if (hasEnv)
        {
            try
            {
                foreach (var (key, value) in ParseEnvFile(ReadUtf8Text(envPath)))
                {
                    if (string.IsNullOrWhiteSpace(value)) continue;

                    if (key is "GOOGLE_GEMINI_BASE_URL" or "GEMINI_BASE_URL")
                    {
                        endpoint = SanitizeEndpoint(value);
                        fields[key] = endpoint;
                    }
                    else if (key is "GEMINI_MODEL" or "GOOGLE_GEMINI_MODEL")
                    {
                        model = value.Trim();
                        fields[key] = model;
                    }
                    else if (IsSecretKeyName(key))
                    {
                        var masked = MaskSecret(value);
                        fields[key] = masked;
                        if (key is "GEMINI_API_KEY" or "GOOGLE_API_KEY")
                        {
                            authStatus = $"已配置 ({masked})";
                        }
                    }
                    else
                    {
                        fields[key] = SanitizeValue(key, value);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($".env: {RedactError(ex.Message)}");
            }
        }

        if (hasSettings)
        {
            try
            {
                var root = ParseJsonObject(settingsPath);
                if (root is not null)
                {
                    if (root["mcpServers"] is JsonObject mcpServers)
                    {
                        mcpCount = mcpServers.Count;
                    }

                    if (string.IsNullOrWhiteSpace(model))
                    {
                        model = root["model"] is JsonObject modelObj
                            ? GetJsonString(modelObj, "name")
                            : GetJsonString(root, "model");
                        if (!string.IsNullOrWhiteSpace(model)) fields["model"] = model;
                    }

                    var selectedAuth = GetJsonString(root, "selectedAuthType");
                    if (string.IsNullOrWhiteSpace(selectedAuth) &&
                        root["security"] is JsonObject sec &&
                        sec["auth"] is JsonObject authObj)
                    {
                        selectedAuth = GetJsonString(authObj, "selectedType");
                    }

                    if (!string.IsNullOrWhiteSpace(selectedAuth))
                    {
                        fields["selectedAuthType"] = selectedAuth;
                        if (authStatus == "未配置") authStatus = $"已配置 ({selectedAuth})";
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"settings.json: {RedactError(ex.Message)}");
            }
        }

        fields["mcpServerCount"] = mcpCount.ToString();
        return new AgentConfigSummary(
            "gemini",
            "Gemini CLI",
            hasEnv ? envPath : settingsPath,
            true,
            endpoint,
            model,
            authStatus,
            mcpCount,
            fields,
            string.Join("; ", errors));
    }

    private static AgentConfigSummary ParseOpenCode(string home)
    {
        var configPath = Path.Combine(home, ".config", "opencode", "opencode.json");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(configPath))
        {
            return new AgentConfigSummary("opencode", "OpenCode", configPath, false, "", "", "未配置", 0, fields, "");
        }

        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var mcpCount = 0;
        var parseError = "";

        try
        {
            var root = ParseJsonObject(configPath);
            if (root is not null)
            {
                model = GetJsonString(root, "model");
                if (!string.IsNullOrWhiteSpace(model)) fields["model"] = model;

                var smallModel = GetJsonString(root, "small_model");
                if (!string.IsNullOrWhiteSpace(smallModel)) fields["small_model"] = smallModel;

                if (root["mcp"] is JsonObject mcpObj) mcpCount += mcpObj.Count;
                if (root["mcpServers"] is JsonObject mcpServersObj) mcpCount += mcpServersObj.Count;

                if (root["provider"] is JsonObject providers)
                {
                    fields["providerCount"] = providers.Count.ToString();
                    foreach (var providerEntry in providers)
                    {
                        if (providerEntry.Value is not JsonObject providerObj) continue;

                        var optionsObj = providerObj["options"] as JsonObject;
                        var candidateUrl = GetJsonString(optionsObj, "baseURL");
                        if (string.IsNullOrWhiteSpace(candidateUrl)) candidateUrl = GetJsonString(optionsObj, "baseUrl");
                        if (string.IsNullOrWhiteSpace(candidateUrl)) candidateUrl = GetJsonString(providerObj, "baseURL");
                        if (string.IsNullOrWhiteSpace(candidateUrl)) candidateUrl = GetJsonString(providerObj, "baseUrl");

                        if (string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(candidateUrl))
                        {
                            endpoint = SanitizeEndpoint(candidateUrl);
                            fields[$"provider.{providerEntry.Key}.baseURL"] = endpoint;
                        }

                        var apiKey = GetJsonString(optionsObj, "apiKey");
                        if (string.IsNullOrWhiteSpace(apiKey)) apiKey = GetJsonString(providerObj, "apiKey");
                        if (string.IsNullOrWhiteSpace(apiKey)) apiKey = GetJsonString(optionsObj, "key");
                        if (!string.IsNullOrWhiteSpace(apiKey))
                        {
                            var masked = MaskSecret(apiKey);
                            fields[$"provider.{providerEntry.Key}.apiKey"] = masked;
                            if (authStatus == "未配置") authStatus = $"已配置 ({masked})";
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            parseError = RedactError(ex.Message);
        }

        fields["mcpServerCount"] = mcpCount.ToString();
        return new AgentConfigSummary("opencode", "OpenCode", configPath, true, endpoint, model, authStatus, mcpCount, fields, parseError);
    }

    private static AgentConfigSummary ParseAntigravity(string home)
    {
        var mcpPath = Path.Combine(home, ".gemini", "antigravity", "mcp_config.json");
        var settingsPath = Path.Combine(home, ".gemini", "settings.json");
        var hasMcp = File.Exists(mcpPath);
        var hasSettings = File.Exists(settingsPath);
        var exists = hasMcp || hasSettings;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("antigravity", "Antigravity", mcpPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var authStatus = "本地配置";
        var model = "";
        var mcpNames = new HashSet<string>(StringComparer.Ordinal);

        if (hasMcp)
        {
            try
            {
                var root = ParseJsonObject(mcpPath);
                if (root is not null)
                {
                    CollectMcpServerNames(root["mcpServers"] as JsonObject, mcpNames);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"mcp_config.json: {RedactError(ex.Message)}");
            }
        }

        if (hasSettings)
        {
            try
            {
                var root = ParseJsonObject(settingsPath);
                if (root is not null)
                {
                    CollectMcpServerNames(root["mcpServers"] as JsonObject, mcpNames);
                    var selectedAuth = GetJsonString(root, "selectedAuthType");
                    if (!string.IsNullOrWhiteSpace(selectedAuth))
                    {
                        fields["selectedAuthType"] = selectedAuth;
                        authStatus = $"已配置 ({selectedAuth})";
                    }
                    model = root["model"] is JsonObject modelObj
                        ? GetJsonString(modelObj, "name")
                        : GetJsonString(root, "model");
                    if (!string.IsNullOrWhiteSpace(model)) fields["model"] = model;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"settings.json: {RedactError(ex.Message)}");
            }
        }

        fields["mcpServerCount"] = mcpNames.Count.ToString();
        return new AgentConfigSummary(
            "antigravity",
            "Antigravity",
            hasMcp ? mcpPath : settingsPath,
            true,
            "",
            model,
            authStatus,
            mcpNames.Count,
            fields,
            string.Join("; ", errors));
    }

    private static AgentConfigSummary ParseOmp(string home)
    {
        var agentDir = Path.Combine(home, ".omp", "agent");
        var configPath = Path.Combine(agentDir, "config.yml");
        var modelsPath = Path.Combine(agentDir, "models.yml");
        var pluginsPkgPath = Path.Combine(home, ".omp", "plugins", "package.json");
        var installedPluginsPath = Path.Combine(home, ".omp", "plugins", "installed_plugins.json");
        var exists = File.Exists(configPath) || File.Exists(modelsPath) || Directory.Exists(agentDir);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("omp", "Oh My Pi (OMP)", configPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var providerNames = new List<string>();

        if (File.Exists(configPath))
        {
            try
            {
                var lines = File.ReadAllLines(configPath, Encoding.UTF8);
                var inRoles = false;
                foreach (var raw in lines)
                {
                    var trimmed = raw.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                    if (!raw.StartsWith(' ') && !raw.StartsWith('\t'))
                    {
                        inRoles = trimmed.StartsWith("modelRoles:", StringComparison.Ordinal);
                        var colon = trimmed.IndexOf(':');
                        if (!inRoles && colon > 0)
                        {
                            var k = trimmed[..colon].Trim();
                            var v = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                            if (!string.IsNullOrEmpty(v)) fields[k] = SanitizeValue(k, v);
                        }
                        continue;
                    }
                    if (inRoles)
                    {
                        var colon = trimmed.IndexOf(':');
                        if (colon > 0)
                        {
                            var role = trimmed[..colon].Trim();
                            var target = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                            fields[$"role.{role}"] = target;
                            if (string.Equals(role, "default", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(target))
                                model = target;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"config.yml: {RedactError(ex.Message)}");
            }
        }

        if (File.Exists(modelsPath))
        {
            try
            {
                var lines = File.ReadAllLines(modelsPath, Encoding.UTF8);
                var currentProvider = "";
                foreach (var raw in lines)
                {
                    var trimmed = raw.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                    var indent = raw.Length - raw.TrimStart(' ').Length;
                    if (indent == 2 && trimmed.EndsWith(':'))
                    {
                        currentProvider = trimmed[..^1].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(currentProvider)) providerNames.Add(currentProvider);
                    }
                    else if (indent >= 4 && trimmed.StartsWith("baseUrl:", StringComparison.OrdinalIgnoreCase))
                    {
                        var url = trimmed["baseUrl:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(url))
                        {
                            var clean = SanitizeEndpoint(url);
                            if (string.IsNullOrEmpty(endpoint)) endpoint = clean;
                            if (!string.IsNullOrEmpty(currentProvider)) fields[$"provider.{currentProvider}.baseUrl"] = clean;
                        }
                    }
                    else if (indent >= 4 && trimmed.StartsWith("apiKey:", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = trimmed["apiKey:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(key))
                        {
                            var masked = key.StartsWith('$') ? key : MaskSecret(key);
                            if (authStatus == "未配置") authStatus = $"已配置 ({masked})";
                            if (!string.IsNullOrEmpty(currentProvider)) fields[$"provider.{currentProvider}.apiKey"] = masked;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"models.yml: {RedactError(ex.Message)}");
            }
        }

        var skillsCount = SafeCountSubdirs(Path.Combine(agentDir, "skills"));
        var extCount = SafeCountFiles(Path.Combine(agentDir, "extensions"), "*.js", "*.ts");
        var promptsCount = SafeCountFiles(Path.Combine(agentDir, "prompts"), "*.md", "*.txt");
        var pluginCount = 0;
        if (File.Exists(pluginsPkgPath))
        {
            try
            {
                var pkg = ParseJsonObject(pluginsPkgPath);
                if (pkg?["dependencies"] is JsonObject deps) pluginCount += deps.Count;
            }
            catch { }
        }
        if (File.Exists(installedPluginsPath))
        {
            try
            {
                var inst = ParseJsonObject(installedPluginsPath);
                if (inst?["plugins"] is JsonObject plugs) pluginCount += plugs.Count;
            }
            catch { }
        }

        fields["providers"] = providerNames.Count.ToString();
        fields["skills"] = skillsCount.ToString();
        fields["extensions"] = extCount.ToString();
        fields["prompts"] = promptsCount.ToString();
        fields["plugins"] = pluginCount.ToString();

        return new AgentConfigSummary(
            "omp",
            "Oh My Pi (OMP)",
            File.Exists(configPath) ? configPath : agentDir,
            true,
            endpoint,
            model,
            authStatus,
            0,
            fields,
            string.Join("; ", errors));
    }

    private static AgentConfigSummary ParsePi(string home)
    {
        var agentDir = Path.Combine(home, ".pi", "agent");
        var settingsPath = Path.Combine(agentDir, "settings.json");
        var modelsPath = Path.Combine(agentDir, "models.json");
        var mcpPath = Path.Combine(agentDir, "mcp.json");
        var exists = File.Exists(settingsPath) || File.Exists(modelsPath) || File.Exists(mcpPath) || Directory.Exists(agentDir);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!exists)
        {
            return new AgentConfigSummary("pi", "Pi Coding Agent", settingsPath, false, "", "", "未配置", 0, fields, "");
        }

        var errors = new List<string>();
        var endpoint = "";
        var model = "";
        var authStatus = "未配置";
        var mcpNames = new HashSet<string>(StringComparer.Ordinal);
        var packageCount = 0;

        if (File.Exists(settingsPath))
        {
            try
            {
                var root = ParseJsonObject(settingsPath);
                if (root is not null)
                {
                    var defProvider = GetJsonString(root, "defaultProvider");
                    var defModel = GetJsonString(root, "defaultModel");
                    model = string.IsNullOrEmpty(defProvider) ? defModel : $"{defProvider}/{defModel}";
                    if (!string.IsNullOrWhiteSpace(model)) fields["defaultModel"] = model;
                    if (root["packages"] is JsonArray pkgs)
                    {
                        packageCount = pkgs.Count;
                        fields["packages"] = string.Join(", ", pkgs.Select(p => p?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).Take(8));
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"settings.json: {RedactError(ex.Message)}");
            }
        }

        if (File.Exists(modelsPath))
        {
            try
            {
                var root = ParseJsonObject(modelsPath);
                if (root?["providers"] is JsonObject providers)
                {
                    fields["providers"] = providers.Count.ToString();
                    foreach (var kv in providers)
                    {
                        if (kv.Value is not JsonObject pObj) continue;
                        var baseUrl = GetJsonString(pObj, "baseUrl");
                        if (!string.IsNullOrEmpty(baseUrl))
                        {
                            var clean = SanitizeEndpoint(baseUrl);
                            if (string.IsNullOrEmpty(endpoint)) endpoint = clean;
                            fields[$"provider.{kv.Key}.baseUrl"] = clean;
                        }
                        var apiKey = GetJsonString(pObj, "apiKey");
                        if (!string.IsNullOrEmpty(apiKey))
                        {
                            var masked = MaskSecret(apiKey);
                            if (authStatus == "未配置") authStatus = $"已配置 ({masked})";
                            fields[$"provider.{kv.Key}.apiKey"] = masked;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"models.json: {RedactError(ex.Message)}");
            }
        }

        if (File.Exists(mcpPath))
        {
            try
            {
                var root = ParseJsonObject(mcpPath);
                if (root is not null) CollectMcpServerNames(root["mcpServers"] as JsonObject, mcpNames);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add($"mcp.json: {RedactError(ex.Message)}");
            }
        }

        fields["packageCount"] = packageCount.ToString();
        fields["skills"] = SafeCountSubdirs(Path.Combine(agentDir, "skills")).ToString();
        fields["extensions"] = SafeCountFiles(Path.Combine(agentDir, "extensions"), "*.js", "*.ts").ToString();
        fields["prompts"] = SafeCountFiles(Path.Combine(agentDir, "prompts"), "*.md", "*.txt").ToString();
        fields["mcpServerCount"] = mcpNames.Count.ToString();

        return new AgentConfigSummary(
            "pi",
            "Pi Coding Agent",
            File.Exists(settingsPath) ? settingsPath : agentDir,
            true,
            endpoint,
            model,
            authStatus,
            mcpNames.Count,
            fields,
            string.Join("; ", errors));
    }

    private static int SafeCountSubdirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).Count() : 0; }
        catch { return 0; }
    }

    private static int SafeCountFiles(string dir, params string[] patterns)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            return patterns.Sum(p => Directory.EnumerateFiles(dir, p, SearchOption.TopDirectoryOnly).Count());
        }
        catch { return 0; }
    }

    public static string MaskSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return "";
        var trimmed = secret.Trim();
        if (trimmed.Length <= 8) return "已配置";

        var prefix = "";
        foreach (var known in KnownSecretPrefixes)
        {
            if (trimmed.StartsWith(known, StringComparison.OrdinalIgnoreCase))
            {
                prefix = trimmed[..known.Length];
                break;
            }
        }

        if (prefix.Length == 0)
        {
            prefix = trimmed[..Math.Min(3, trimmed.Length)];
        }

        if (prefix.Length + 4 >= trimmed.Length) return "已配置";
        return $"{prefix}••••{trimmed[^4..]}";
    }

    private static string SanitizeEndpoint(string raw)
    {
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var builder = new UriBuilder(uri) { UserName = "", Password = "" };
                trimmed = builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            }
            else if (!string.IsNullOrEmpty(uri.Query))
            {
                trimmed = uri.GetLeftPart(UriPartial.Path);
            }
        }

        return SensitiveTextRedactor.Redact(trimmed).RedactedText;
    }

    private static string SanitizeValue(string key, string raw)
    {
        if (IsSecretKeyName(key)) return MaskSecret(raw);
        return SensitiveTextRedactor.Redact(raw.Trim()).RedactedText;
    }

    private static string RedactError(string message)
        => SensitiveTextRedactor.Redact(message).RedactedText;

    private static bool IsSecretKeyName(string key)
    {
        foreach (var marker in SecretKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string ReadUtf8Text(string path)
        => File.ReadAllText(path, Encoding.UTF8);

    private static JsonObject? ParseJsonObject(string path)
    {
        var text = ReadUtf8Text(path);
        var node = JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 32
        });
        return node as JsonObject;
    }

    private static string GetJsonString(JsonObject? obj, string propertyName)
    {
        if (obj is null) return "";
        return obj[propertyName] is JsonValue jv && jv.TryGetValue<string>(out var value)
            ? value.Trim()
            : "";
    }

    private static void CollectMcpServerNames(JsonObject? mcpObj, HashSet<string> target)
    {
        if (mcpObj is null) return;
        foreach (var kv in mcpObj)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key)) target.Add(kv.Key);
        }
    }

    private static IEnumerable<(string Key, string Value)> ParseEnvFile(string content)
    {
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (trimmed.StartsWith("export ", StringComparison.Ordinal))
            {
                trimmed = trimmed["export ".Length..].TrimStart();
            }

            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            var key = trimmed[..eq].Trim();
            var value = trimmed[(eq + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            yield return (key, value);
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ParseSimpleToml(string content)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [""] = new(StringComparer.OrdinalIgnoreCase)
        };
        var currentSection = "";

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var header = line.Trim('[', ']').Trim();
                if (!sections.ContainsKey(header))
                {
                    sections[header] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                currentSection = header;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim().Trim('"', '\'');
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 &&
                ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
            {
                val = val[1..^1];
            }

            sections[currentSection][key] = val;
        }

        return sections;
    }

    private static string StripTomlComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (c == '\\' && inDouble)
            {
                escaped = true;
                continue;
            }
            if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '#' && !inDouble && !inSingle) return line[..i];
        }
        return line;
    }
}
