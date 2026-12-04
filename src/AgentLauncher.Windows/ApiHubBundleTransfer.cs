using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ApiHubBundleTransfer
{
    public const int MaximumBundleBytes = 8 * 1024 * 1024;
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltSizeBytes = 16;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int KeySizeBytes = 32;
    private const int MinimumPassphraseLength = 8;
    private const decimal NewApiQuotaUnitsPerUsd = 500_000m;

    public static string ExportEncryptedBundle(ApiHubState state, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(state);
        ValidatePassphrase(passphrase);
        ValidateImportedState(state);
        var sanitized = StripSecrets(state);
        ValidateImportedState(sanitized);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(sanitized);
        if (plaintext.Length > MaximumBundleBytes / 2) throw new InvalidDataException("配置元数据过大，无法导出。");
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[plaintext.Length];
        var key = DeriveKey(passphrase, salt);

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);

            var bundle = new HubEncryptedBundle
            {
                FormatVersion = HubEncryptedBundle.CurrentFormatVersion,
                SaltBase64 = Convert.ToBase64String(salt),
                NonceBase64 = Convert.ToBase64String(nonce),
                TagBase64 = Convert.ToBase64String(tag),
                CiphertextBase64 = Convert.ToBase64String(ciphertext)
            };

            return JsonSerializer.Serialize(bundle);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static ApiHubState ImportEncryptedBundle(string json, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("加密配置包内容不能为空。");
        if (json.Length > MaximumBundleBytes || Encoding.UTF8.GetByteCount(json) > MaximumBundleBytes)
            throw new InvalidDataException("加密配置包超过 8 MiB 大小限制。");
        ValidatePassphrase(passphrase);

        HubEncryptedBundle? bundle;
        try
        {
            bundle = JsonSerializer.Deserialize<HubEncryptedBundle>(json);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("加密配置包 JSON 格式无效。", error);
        }

        if (bundle is null)
            throw new InvalidDataException("加密配置包内容无效。");
        bundle.Validate();

        byte[] salt;
        byte[] nonce;
        byte[] tag;
        byte[] ciphertext;
        try
        {
            salt = Convert.FromBase64String(bundle.SaltBase64);
            nonce = Convert.FromBase64String(bundle.NonceBase64);
            tag = Convert.FromBase64String(bundle.TagBase64);
            ciphertext = Convert.FromBase64String(bundle.CiphertextBase64);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("加密配置包 Base64 数据无效。", error);
        }

        if (salt.Length != SaltSizeBytes || nonce.Length != NonceSizeBytes || tag.Length != TagSizeBytes)
            throw new InvalidDataException("加密配置包密钥参数长度无效。");

        var key = DeriveKey(passphrase, salt);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);

            ApiHubState? imported;
            try
            {
                imported = JsonSerializer.Deserialize<ApiHubState>(plaintext);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("解密后的配置数据格式无效。", error);
            }

            if (imported is null)
                throw new InvalidDataException("解密后的配置数据为空。");
            ValidateImportedState(imported);
            var sanitized = StripSecrets(imported);
            ValidateImportedState(sanitized);
            return sanitized;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static HubQuotaBalanceItem ParseQuotaBalance(string family, string userJson)
    {
        if (string.IsNullOrWhiteSpace(family))
            throw new InvalidDataException("站点类型不能为空。");
        if (string.IsNullOrWhiteSpace(userJson))
            throw new InvalidDataException("用户额度响应内容不能为空。");

        using var doc = JsonDocument.Parse(userJson, new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("用户额度数据格式无效。");

        var data = root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object
            ? dataProp
            : root;

        var name = ReadSafeText(data, "username");
        if (string.IsNullOrEmpty(name))
            name = ReadSafeText(data, "email");

        var isSub = family.StartsWith("sub2api", StringComparison.Ordinal) || family == "xiaobai";
        if (isSub)
        {
            if (!TryReadDecimal(data, "balance", out var balance))
                throw new InvalidDataException("Sub2API 用户余额字段缺失或无效。");

            decimal? usedBalance = TryReadDecimal(data, "used_balance", out var ub) ? ub : null;
            return new HubQuotaBalanceItem(Guid.Empty, name, balance, usedBalance, false, false, "站点 balance 字段（USD）；已用仅读取 used_balance。");
        }

        if (!TryReadDecimal(data, "quota", out var quota))
            throw new InvalidDataException("New API 用户额度字段缺失或无效。");

        decimal? usedQuota = TryReadDecimal(data, "used_quota", out var uqVal) ? uqVal : null;
        var unlimited = data.TryGetProperty("unlimited_quota", out var unlimProp)
            && unlimProp.ValueKind is JsonValueKind.True or JsonValueKind.False
            && unlimProp.GetBoolean();

        var remainingUsd = quota / NewApiQuotaUnitsPerUsd;
        var usedUsd = usedQuota / NewApiQuotaUnitsPerUsd;
        return new HubQuotaBalanceItem(Guid.Empty, name, remainingUsd, usedUsd, unlimited, true, "默认按 500000 quota = 1 USD 折算，仅供参考；站点可能使用其他倍率。");
    }

    public static byte[] TranslateOpenAiToAnthropicRequest(JsonDocument openAiDoc, string targetModel)
    {
        ArgumentNullException.ThrowIfNull(openAiDoc);
        if (string.IsNullOrWhiteSpace(targetModel))
            throw new ArgumentException("目标模型名称不能为空。", nameof(targetModel));

        var root = openAiDoc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("OpenAI 请求体必须为 JSON 对象。");

        var anthropic = new JsonObject
        {
            ["model"] = targetModel
        };

        var systemBuilder = new StringBuilder();
        var anthropicMessages = new JsonArray();

        if (root.TryGetProperty("messages", out var messagesProp) && messagesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var msg in messagesProp.EnumerateArray())
            {
                if (msg.ValueKind != JsonValueKind.Object) continue;
                var role = msg.TryGetProperty("role", out var roleProp) && roleProp.ValueKind == JsonValueKind.String
                    ? roleProp.GetString() ?? "user"
                    : "user";

                if (role is "system" or "developer")
                {
                    if (msg.TryGetProperty("content", out var sysContent))
                    {
                        var text = ExtractText(sysContent);
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (systemBuilder.Length > 0) systemBuilder.Append('\n');
                            systemBuilder.Append(text);
                        }
                    }
                    continue;
                }

                if (role == "tool")
                {
                    var toolCallId = msg.TryGetProperty("tool_call_id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString() ?? ""
                        : "";
                    var resultContent = msg.TryGetProperty("content", out var tcProp) ? ExtractText(tcProp) : "";

                    anthropicMessages.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "tool_result",
                                ["tool_use_id"] = toolCallId,
                                ["content"] = resultContent
                            }
                        }
                    });
                    continue;
                }

                if (role == "assistant")
                {
                    var assistantMsg = BuildAnthropicAssistantMessage(msg);
                    if (assistantMsg is not null)
                        anthropicMessages.Add(assistantMsg);
                    continue;
                }

                // user or fallback
                if (msg.TryGetProperty("content", out var userContent))
                {
                    var convertedContent = ConvertOpenAiUserContent(userContent);
                    anthropicMessages.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = convertedContent
                    });
                }
            }
        }

        if (systemBuilder.Length > 0)
            anthropic["system"] = systemBuilder.ToString();

        anthropic["messages"] = anthropicMessages;

        if (root.TryGetProperty("max_tokens", out var maxTokensProp) && maxTokensProp.ValueKind == JsonValueKind.Number)
            anthropic["max_tokens"] = JsonNode.Parse(maxTokensProp.GetRawText());
        else if (root.TryGetProperty("max_completion_tokens", out var maxCompProp) && maxCompProp.ValueKind == JsonValueKind.Number)
            anthropic["max_tokens"] = JsonNode.Parse(maxCompProp.GetRawText());
        else
            anthropic["max_tokens"] = 4096;

        if (root.TryGetProperty("temperature", out var tempProp) && tempProp.ValueKind == JsonValueKind.Number)
            anthropic["temperature"] = JsonNode.Parse(tempProp.GetRawText());

        if (root.TryGetProperty("top_p", out var topPProp) && topPProp.ValueKind == JsonValueKind.Number)
            anthropic["top_p"] = JsonNode.Parse(topPProp.GetRawText());

        if (root.TryGetProperty("stream", out var streamProp) && streamProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            anthropic["stream"] = streamProp.GetBoolean();

        if (root.TryGetProperty("stop", out var stopProp))
        {
            if (stopProp.ValueKind == JsonValueKind.String)
                anthropic["stop_sequences"] = new JsonArray(JsonValue.Create(stopProp.GetString()));
            else if (stopProp.ValueKind == JsonValueKind.Array)
                anthropic["stop_sequences"] = JsonNode.Parse(stopProp.GetRawText());
        }

        if (root.TryGetProperty("tools", out var toolsProp) && toolsProp.ValueKind == JsonValueKind.Array && toolsProp.GetArrayLength() > 0)
        {
            var anthropicTools = new JsonArray();
            foreach (var tool in toolsProp.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                if (!tool.TryGetProperty("function", out var fnProp) || fnProp.ValueKind != JsonValueKind.Object) continue;
                if (!fnProp.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) continue;

                var toolObj = new JsonObject
                {
                    ["name"] = nameProp.GetString()
                };
                if (fnProp.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                    toolObj["description"] = descProp.GetString();

                if (fnProp.TryGetProperty("parameters", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Object)
                    toolObj["input_schema"] = JsonNode.Parse(paramsProp.GetRawText());
                else
                    toolObj["input_schema"] = new JsonObject { ["type"] = "object" };

                anthropicTools.Add(toolObj);
            }

            if (anthropicTools.Count > 0)
                anthropic["tools"] = anthropicTools;
        }

        if (root.TryGetProperty("tool_choice", out var toolChoiceProp))
        {
            if (toolChoiceProp.ValueKind == JsonValueKind.String)
            {
                var mapped = toolChoiceProp.GetString() switch
                {
                    "auto" => "auto",
                    "required" => "any",
                    "none" => "none",
                    _ => null
                };
                if (mapped is not null)
                    anthropic["tool_choice"] = new JsonObject { ["type"] = mapped };
            }
            else if (toolChoiceProp.ValueKind == JsonValueKind.Object
                && toolChoiceProp.TryGetProperty("function", out var fnChoice)
                && fnChoice.ValueKind == JsonValueKind.Object
                && fnChoice.TryGetProperty("name", out var fnChoiceName)
                && fnChoiceName.ValueKind == JsonValueKind.String)
            {
                anthropic["tool_choice"] = new JsonObject
                {
                    ["type"] = "tool",
                    ["name"] = fnChoiceName.GetString()
                };
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(anthropic);
    }

    public static byte[] TranslateAnthropicResponseToOpenAi(
        byte[] anthropicJsonBytes,
        string modelAlias,
        out long? inputTokens,
        out long? outputTokens)
    {
        ArgumentNullException.ThrowIfNull(anthropicJsonBytes);

        using var doc = JsonDocument.Parse(anthropicJsonBytes, new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Anthropic 响应体必须为 JSON 对象。");

        var rawId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()
            : null;
        var openAiId = !string.IsNullOrEmpty(rawId) && rawId.StartsWith("chatcmpl_", StringComparison.Ordinal)
            ? rawId
            : "chatcmpl_" + (string.IsNullOrEmpty(rawId) ? Guid.NewGuid().ToString("N") : rawId);

        inputTokens = null;
        outputTokens = null;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            if (usageProp.TryGetProperty("input_tokens", out var inProp) && inProp.ValueKind == JsonValueKind.Number && inProp.TryGetInt64(out var inVal))
                inputTokens = inVal;
            if (usageProp.TryGetProperty("output_tokens", out var outProp) && outProp.ValueKind == JsonValueKind.Number && outProp.TryGetInt64(out var outVal))
                outputTokens = outVal;
        }

        var textBuilder = new StringBuilder();
        var toolCalls = new JsonArray();

        if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentProp.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var type = block.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                    ? typeProp.GetString()
                    : null;

                if (type == "text" && block.TryGetProperty("text", out var txtProp) && txtProp.ValueKind == JsonValueKind.String)
                {
                    textBuilder.Append(txtProp.GetString());
                }
                else if (type == "tool_use")
                {
                    var tcId = block.TryGetProperty("id", out var tcIdProp) && tcIdProp.ValueKind == JsonValueKind.String
                        ? tcIdProp.GetString() ?? ("call_" + Guid.NewGuid().ToString("N")[..12])
                        : "call_" + Guid.NewGuid().ToString("N")[..12];
                    var fnName = block.TryGetProperty("name", out var fnNameProp) && fnNameProp.ValueKind == JsonValueKind.String
                        ? fnNameProp.GetString() ?? ""
                        : "";
                    var fnArgs = block.TryGetProperty("input", out var inputProp)
                        ? inputProp.GetRawText()
                        : "{}";

                    toolCalls.Add(new JsonObject
                    {
                        ["id"] = tcId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = fnName,
                            ["arguments"] = fnArgs
                        }
                    });
                }
            }
        }

        var stopReason = root.TryGetProperty("stop_reason", out var srProp) && srProp.ValueKind == JsonValueKind.String
            ? srProp.GetString()
            : null;
        var finishReason = stopReason switch
        {
            "tool_use" => "tool_calls",
            "max_tokens" => "length",
            "end_turn" or "stop_sequence" => "stop",
            _ => toolCalls.Count > 0 ? "tool_calls" : "stop"
        };

        var messageObj = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = textBuilder.Length > 0
                ? JsonValue.Create(textBuilder.ToString())
                : toolCalls.Count == 0 ? JsonValue.Create("") : null
        };
        if (toolCalls.Count > 0)
            messageObj["tool_calls"] = toolCalls;

        var openAi = new JsonObject
        {
            ["id"] = openAiId,
            ["object"] = "chat.completion",
            ["model"] = modelAlias,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = messageObj,
                    ["finish_reason"] = finishReason
                }
            },
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = inputTokens ?? 0L,
                ["completion_tokens"] = outputTokens ?? 0L,
                ["total_tokens"] = (inputTokens ?? 0L) + (outputTokens ?? 0L)
            }
        };

        return JsonSerializer.SerializeToUtf8Bytes(openAi);
    }

    private static void ValidatePassphrase(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinimumPassphraseLength)
            throw new ArgumentException($"加密口令长度至少需要 {MinimumPassphraseLength} 个字符。", nameof(passphrase));
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySizeBytes);

    private static ApiHubState StripSecrets(ApiHubState state)
    {
        var copy = state.Copy();
        copy.LocalGateway.EncryptedAccessKey = "";
        foreach (var upstream in copy.LocalGateway.Upstreams)
        { upstream.EncryptedApiKey = ""; upstream.EncryptedRequestOverrides = ""; }
        foreach (var profile in copy.ClientProfiles)
            profile.EncryptedApiKey = "";
        foreach (var profile in copy.MultiClientProfiles)
            profile.EncryptedApiKey = "";
        // These free-form executable fields can contain credentials without any recognizable key.
        copy.McpServers.Clear();
        foreach (var account in copy.Accounts) { account.LastStatus = "导入后需重新登录"; account.LastCheckedAt = null; }
        return copy;
    }

    private static void ValidateImportedState(ApiHubState state)
    {
        if (state.SchemaVersion != 2
            || state.Accounts is null || state.Accounts.Count > 500 || state.Accounts.Any(item => item is null)
            || state.Accounts.Select(item => item.Id).Distinct().Count() != state.Accounts.Count
            || state.LocalGateway is null
            || state.ClientProfiles is null || state.ClientProfiles.Count > 128 || state.ClientProfiles.Any(item => item is null)
            || state.ClientProfiles.Select(item => item.Id).Distinct().Count() != state.ClientProfiles.Count
            || state.CodexProfiles is null || state.CodexProfiles.Count > 128 || state.CodexProfiles.Any(item => item is null)
            || state.CodexProfiles.Select(item => item.Id).Distinct().Count() != state.CodexProfiles.Count
            || state.McpServers is null || state.McpServers.Count > 128 || state.McpServers.Any(item => item is null)
            || state.McpServers.Select(item => item.Id).Distinct().Count() != state.McpServers.Count
            || state.Prompts is null || state.Prompts.Count > 128 || state.Prompts.Any(item => item is null)
            || state.Prompts.Select(item => item.Id).Distinct().Count() != state.Prompts.Count
            || state.AutoCheckIn is null
            || state.MultiClientProfiles is null || state.MultiClientProfiles.Count > 128 || state.MultiClientProfiles.Any(item => item is null)
            || state.MultiClientProfiles.Select(item => item.Id).Distinct().Count() != state.MultiClientProfiles.Count)
        {
            throw new InvalidDataException("导入的账号与网关配置版本或结构无效。");
        }

        foreach (var account in state.Accounts) account.Validate();
        foreach (var codex in state.CodexProfiles) codex.Validate();
        foreach (var mcp in state.McpServers) mcp.Validate();
        foreach (var prompt in state.Prompts) prompt.Validate();
        state.AutoCheckIn.Validate();

        ValidateGatewayWithoutSecrets(state.LocalGateway);
        foreach (var profile in state.ClientProfiles)
            ValidateClientProfileWithoutSecrets(profile);
        foreach (var profile in state.MultiClientProfiles)
        {
            var metadata = profile.Copy();
            if (!metadata.UseLocalGateway) _ = HubUrls.Normalize(metadata.BaseUrl);
            metadata.UseLocalGateway = true; metadata.BaseUrl = ""; metadata.EncryptedApiKey = "";
            metadata.Validate();
        }
    }

    private static void ValidateGatewayWithoutSecrets(HubLocalGatewaySettings gateway)
    {
        gateway.BudgetPolicy?.Validate();
        if (gateway.Port is < 1024 or > 65535
            || gateway.EncryptedAccessKey is null
            || gateway.Upstreams is null || gateway.Upstreams.Count > 1024 || gateway.Upstreams.Any(item => item is null)
            || gateway.Upstreams.Select(item => item.Id).Distinct().Count() != gateway.Upstreams.Count)
        {
            throw new InvalidDataException("导入的本机网关端口或上游配置无效。");
        }

        foreach (var upstream in gateway.Upstreams)
        {
            if (upstream.Weight is < 1 or > 1000 || upstream.Protocol is not ("openai" or "anthropic" or "gemini")
                || upstream.AuthMode is not ("bearer" or "api-key")
                || upstream.Protocol == "openai" && upstream.AuthMode != "bearer")
            {
                throw new InvalidDataException("导入的上游协议或认证方式无效。");
            }
            if (upstream.Id == Guid.Empty
                || string.IsNullOrWhiteSpace(upstream.Name) || upstream.Name.Length > 80
                || upstream.Models is null || upstream.Models.Count is < 1 or > 256
                || upstream.Models.Any(pair => !IsValidModelText(pair.Key) || !IsValidModelText(pair.Value)))
            {
                throw new InvalidDataException("导入的上游名称或模型映射无效。");
            }
            _ = HubUrls.NormalizeUpstream(upstream.BaseUrl, upstream.AllowInsecureHttp);
        }
    }

    // Import never manufactures credentials or changes existing identities/global runtime settings.
    public static string MergeSafeMetadata(ApiHubState destination, ApiHubState imported)
    {
        ValidateImportedState(imported);
        var accounts = 0; var clients = 0; var codex = 0; var multi = 0; var prompts = 0;
        foreach (var item in imported.Accounts.Where(item => destination.Accounts.All(existing => existing.Id != item.Id)))
        {
            var copy = item.Copy(); copy.Enabled = false; copy.RequireReloginBeforeCheckIn = true;
            copy.LastCheckedAt = null; copy.LastStatus = "导入后需重新登录"; destination.Accounts.Add(copy); accounts++;
        }
        foreach (var item in imported.ClientProfiles.Where(item => item.UseLocalGateway && destination.ClientProfiles.All(existing => existing.Id != item.Id)))
        { destination.ClientProfiles.Add(item.Copy()); clients++; }
        foreach (var item in imported.CodexProfiles.Where(item => destination.CodexProfiles.All(existing => existing.Id != item.Id && existing.ProfileName != item.ProfileName)))
        { destination.CodexProfiles.Add(item.Copy()); codex++; }
        foreach (var item in imported.MultiClientProfiles.Where(item => item.UseLocalGateway && destination.MultiClientProfiles.All(existing => existing.Id != item.Id)))
        { var copy = item.Copy(); copy.CustomConfigPath = null; destination.MultiClientProfiles.Add(copy); multi++; }
        foreach (var item in imported.Prompts.Where(item => destination.Prompts.All(existing => existing.Id != item.Id)))
        { var copy = item.Copy(); copy.Enabled = false; destination.Prompts.Add(copy); prompts++; }
        destination.Validate();
        var skipped = imported.LocalGateway.Upstreams.Count + imported.ClientProfiles.Count(item => !item.UseLocalGateway) + imported.MultiClientProfiles.Count(item => !item.UseLocalGateway);
        return $"新增账号 {accounts}（停用，需重新登录），本机客户端 {clients + multi}，Codex 配置 {codex}，提示词 {prompts}（停用）。\n跳过 {skipped} 项缺少密钥的上游/直连配置；同 ID 或同 Codex profile 的现有记录保持不变。\n本机访问密钥、网关端口、预算与自动签到设置保持当前值；客户端应用前仍须检查对应模型映射和本机凭据。";
    }

    private static void ValidateClientProfileWithoutSecrets(HubClientProfile profile)
    {
        if (profile.Id == Guid.Empty
            || string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 80 || profile.Name.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(profile.Model) || profile.Model.Length > 160 || profile.Model.Any(char.IsControl)
            || profile.AuthMode is not ("bearer" or "api-key"))
        {
            throw new InvalidDataException("导入的客户端配置无效。");
        }

        if (profile.UseLocalGateway)
        {
            if (profile.BaseUrl != "" || profile.EncryptedApiKey != "")
                throw new InvalidDataException("导入的本地网关客户端配置不能保留外部地址或密钥。");
            return;
        }

        var normalized = HubUrls.Normalize(profile.BaseUrl);
        var path = Uri.UnescapeDataString(new Uri(normalized).AbsolutePath).TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("导入的客户端网关地址应为服务根地址或前缀，不含 API 端点路径。");
        }
    }

    private static bool IsValidModelText(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && !value.Any(char.IsControl);

    private static string ReadSafeText(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static bool TryReadDecimal(JsonElement obj, string propertyName, out decimal value)
    {
        value = 0m;
        if (!obj.TryGetProperty(propertyName, out var prop))
            return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out value))
            return true;
        return false;
    }

    private static JsonObject? BuildAnthropicAssistantMessage(JsonElement msg)
    {
        var blocks = new JsonArray();
        if (msg.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
        {
            var text = contentProp.GetString();
            if (!string.IsNullOrEmpty(text))
                blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        if (msg.TryGetProperty("tool_calls", out var toolCallsProp) && toolCallsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsProp.EnumerateArray())
            {
                if (tc.ValueKind != JsonValueKind.Object) continue;
                var tcId = tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString() ?? ("toolu_" + Guid.NewGuid().ToString("N")[..12])
                    : "toolu_" + Guid.NewGuid().ToString("N")[..12];
                if (!tc.TryGetProperty("function", out var fnProp) || fnProp.ValueKind != JsonValueKind.Object) continue;
                var fnName = fnProp.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString() ?? ""
                    : "";
                var fnArgs = fnProp.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String
                    ? argsProp.GetString() ?? "{}"
                    : "{}";

                JsonNode inputNode;
                try
                {
                    inputNode = JsonNode.Parse(fnArgs) as JsonObject ?? new JsonObject();
                }
                catch (JsonException)
                {
                    inputNode = new JsonObject();
                }

                blocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = tcId,
                    ["name"] = fnName,
                    ["input"] = inputNode
                });
            }
        }

        if (blocks.Count == 0)
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "" });

        return new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = blocks
        };
    }

    private static JsonNode ConvertOpenAiUserContent(JsonElement contentProp)
    {
        if (contentProp.ValueKind == JsonValueKind.String)
            return JsonValue.Create(contentProp.GetString() ?? "")!;

        if (contentProp.ValueKind != JsonValueKind.Array)
            return JsonValue.Create("")!;

        var blocks = new JsonArray();
        foreach (var item in contentProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "text" && item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = txt.GetString() ?? ""
                });
            }
            else if (type == "image_url" && item.TryGetProperty("image_url", out var imgObj) && imgObj.ValueKind == JsonValueKind.Object
                && imgObj.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                var url = urlProp.GetString() ?? "";
                if (TryParseDataUrl(url, out var mediaType, out var base64Data))
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = mediaType,
                            ["data"] = base64Data
                        }
                    });
                }
            }
        }
        return blocks;
    }

    private static bool TryParseDataUrl(string url, out string mediaType, out string base64Data)
    {
        mediaType = "image/png";
        base64Data = "";
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;
        var commaIndex = url.IndexOf(',');
        if (commaIndex <= 5) return false;
        var meta = url[5..commaIndex];
        if (!meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            return false;
        mediaType = meta[..^7];
        if (string.IsNullOrWhiteSpace(mediaType))
            mediaType = "image/png";
        base64Data = url[(commaIndex + 1)..];
        return base64Data.Length > 0;
    }

    private static string ExtractText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array)
            return "";
        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String && typeProp.GetString() == "text"
                && item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(textProp.GetString());
            }
        }
        return sb.ToString();
    }
}
