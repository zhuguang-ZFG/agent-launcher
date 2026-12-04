using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentLauncher.Core;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

/// <summary>
/// Manages safe transactional configuration updates and launch environment injection for
/// Gemini CLI, OpenCode, and generic/Pi/Kimi CLI clients with per-target mutexes,
/// reparse-point checks, DPAPI-encrypted backups, atomic replacement, and secret masking.
/// </summary>
public sealed class ApiHubMultiClientSettings
{
    private const int MaximumTargetBytes = 1024 * 1024;
    private const int MaximumEvidenceBytes = 4 * MaximumTargetBytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32 };
    private static readonly JsonWriterOptions IndentedWriterOptions = new() { Indented = true };
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly string evidenceRoot;
    private readonly string? geminiDir;
    private readonly string? opencodeDir;
    private readonly string? customDir;
    private readonly Guid owner = Guid.NewGuid();
    private readonly object previewSync = new();
    private readonly Dictionary<HubMultiClientPreview, StagedPreview> stagedPreviews = new();

    public ApiHubMultiClientSettings(
        string evidenceRoot,
        string? geminiDir = null,
        string? opencodeDir = null,
        string? customDir = null,
        string? userHome = null,
        string? xdgConfigHome = null)
    {
        if (!Path.IsPathFullyQualified(evidenceRoot))
            throw new InvalidDataException("请明确选择多客户端管理记录目录的绝对路径。");

        this.evidenceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceRoot));
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home)) throw new InvalidDataException("客户端用户目录必须为绝对路径。");
        var configHome = xdgConfigHome ?? (userHome is null ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") : null);
        if (string.IsNullOrWhiteSpace(configHome)) configHome = Path.Combine(home, ".config");
        if (!Path.IsPathFullyQualified(configHome)) throw new InvalidDataException("XDG_CONFIG_HOME 必须为绝对路径。");
        this.geminiDir = NormalizeOptionalDir(geminiDir ?? Path.Combine(home, ".gemini"), "Gemini CLI 目录");
        this.opencodeDir = NormalizeOptionalDir(opencodeDir ?? Path.Combine(configHome, "opencode"), "OpenCode 目录");
        this.customDir = NormalizeOptionalDir(customDir ?? Path.Combine(home, ".agent-cli"), "自定义 CLI 目录");
    }

    private string? NormalizeOptionalDir(string? dir, string label)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return null;
        if (!Path.IsPathFullyQualified(dir))
            throw new InvalidDataException($"请明确选择{label}的绝对路径。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (IsSameOrChild(evidenceRoot, full) || IsSameOrChild(full, evidenceRoot))
            throw new InvalidDataException($"多客户端管理记录目录不能与{label}重叠。");
        return full;
    }

    public HubMultiClientPreview PreviewApply(
        HubMultiClientProfile profile,
        string apiKey,
        int localGatewayPort = 18473) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ValidateApiKey(apiKey);
        var (effectiveBaseUrl, effectivePort) = ResolveEndpoint(profile, localGatewayPort);
        var targetPath = ResolveTargetPath(profile);

        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, profile.ClientKind);
            var current = ReadTargetBytes(targetPath);
            try
            {
                var currentHash = Hash(current);
                RequireApplicable(evidence, currentHash);

                var (candidate, maskedContent, summary, preservedNotes) = BuildCandidate(
                    profile,
                    targetPath,
                    current,
                    effectiveBaseUrl,
                    effectivePort,
                    apiKey);

                if (candidate.Length > MaximumTargetBytes)
                {
                    Clear(candidate);
                    throw new InvalidDataException("目标配置文件超过大小限制。");
                }

                var preview = new HubMultiClientPreview(
                    profile.ClientKind,
                    targetPath,
                    summary,
                    maskedContent,
                    preservedNotes);

                lock (previewSync)
                {
                    stagedPreviews[preview] = new StagedPreview(
                        owner,
                        profile.ClientKind,
                        targetPath,
                        currentHash,
                        EvidenceFingerprint(targetPath),
                        candidate);
                }

                return preview;
            }
            finally
            {
                Clear(current);
            }
        });
    });

    public void Apply(HubMultiClientPreview preview) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(preview);
        StagedPreview staged;
        lock (previewSync)
        {
            if (!stagedPreviews.Remove(preview, out staged!) || staged.Owner != owner)
                throw new InvalidDataException("多客户端配置预览无效、已过期或已使用，请重新预览。");
        }

        try
        {
            return WithLock(staged.TargetPath, () =>
            {
                var targetPath = staged.TargetPath;
                ValidatePaths(targetPath);
                var latest = ReadEvidence(targetPath, staged.ClientKind);
                var current = ReadTargetBytes(targetPath);
                try
                {
                    var currentHash = Hash(current);
                    if (staged.BeforeHash != currentHash || staged.EvidenceFingerprint != EvidenceFingerprint(targetPath))
                        throw new InvalidDataException("预览后的目标文件或恢复记录已变化，请重新预览。");
                    RequireApplicable(latest, currentHash);

                    var baseline = latest is not null && latest.State == "Applied"
                        ? latest.Baseline?.ToArray()
                        : current?.ToArray();
                    var baselineHash = Hash(baseline);
                    var afterHash = Hash(staged.Candidate);

                    var evidence = new Evidence
                    {
                        ClientKind = staged.ClientKind.ToString(),
                        TargetPath = targetPath,
                        State = "Prepared",
                        Baseline = baseline,
                        BaselineHash = baselineHash,
                        BeforeHash = currentHash,
                        AfterHash = afterHash,
                        RestoreFrom = afterHash,
                        TargetFileIdentity = ""
                    };

                    try
                    {
                        WriteEvidence(evidence);
                        var newIdentity = ReplaceTarget(targetPath, staged.Candidate, currentHash);
                        evidence.State = "Applied";
                        evidence.TargetFileIdentity = newIdentity;
                        WriteEvidence(evidence);
                    }
                    finally
                    {
                        Clear(baseline);
                    }

                    return true;
                }
                finally
                {
                    Clear(current);
                }
            });
        }
        finally
        {
            Clear(staged.Candidate);
        }
    });

    public void CancelPreview(HubMultiClientPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        lock (previewSync)
        {
            if (stagedPreviews.Remove(preview, out var staged)) Clear(staged.Candidate);
        }
    }

    public HubMultiClientStatus Inspect(HubMultiClientKind clientKind, string? customConfigPath = null)
    {
        try
        {
            var targetPath = ResolveTargetPath(clientKind, customConfigPath);
            return WithLock(targetPath, () =>
            {
                ValidatePaths(targetPath);
                var evidence = ReadEvidence(targetPath, clientKind);
                var current = ReadTargetBytes(targetPath, out var currentIdentity);
                try
                {
                    if (evidence is null)
                        return new HubMultiClientStatus("None", "尚未应用多客户端配置。", false);
                    if (evidence.State == "Restored")
                        return new HubMultiClientStatus("Restored", "已恢复第一次接管前的原文件。", false);

                    var currentHash = Hash(current);
                    var identityMatches = CheckIdentityIfRequired(evidence, currentHash, currentIdentity);
                    var canRestore = identityMatches && CanRestore(evidence, currentHash);
                    return new HubMultiClientStatus(
                        evidence.State,
                        canRestore
                            ? "已保存 DPAPI 加密原始备份，文件身份与内容匹配，可安全恢复。"
                            : "目标文件已被外部修改，或恢复证据不匹配；保留原文件并停止修改。",
                        canRestore);
                }
                finally
                {
                    Clear(current);
                }
            });
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new HubMultiClientStatus("Blocked", "多客户端配置或加密恢复记录无法安全核对；原文件保留。", false);
        }
    }

    public void Restore(HubMultiClientKind clientKind, string? customConfigPath = null) => Guard(() =>
    {
        var targetPath = ResolveTargetPath(clientKind, customConfigPath);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, clientKind)
                ?? throw new InvalidDataException("缺少多客户端配置的加密备份证据。");
            var current = ReadTargetBytes(targetPath, out var currentIdentity);
            try
            {
                var currentHash = Hash(current);
                if (!CheckIdentityIfRequired(evidence, currentHash, currentIdentity) || !CanRestore(evidence, currentHash))
                    throw new InvalidDataException("目标文件已被外部修改或恢复证据不匹配，停止恢复。");

                if (evidence.State != "Restoring")
                {
                    evidence.RestoreFrom = currentHash;
                    evidence.TargetFileIdentity = currentIdentity;
                    evidence.State = "Restoring";
                    WriteEvidence(evidence);
                }

                if (currentHash != evidence.BaselineHash)
                {
                    var restoredIdentity = ReplaceTarget(targetPath, evidence.Baseline, currentHash, evidence.TargetFileIdentity);
                    evidence.TargetFileIdentity = restoredIdentity;
                }

                evidence.State = "Restored";
                WriteEvidence(evidence);
                return true;
            }
            finally
            {
                Clear(current);
            }
        });
    });

    public static Dictionary<string, string> BuildLaunchEnvironment(
        HubMultiClientProfile profile,
        string apiKey,
        int localGatewayPort)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ValidateApiKey(apiKey);
        var (effectiveBaseUrl, _) = ResolveEndpoint(profile, localGatewayPort);

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (profile.ClientKind)
        {
            case HubMultiClientKind.GeminiCli:
                env["GEMINI_API_KEY"] = apiKey;
                env["GOOGLE_GEMINI_BASE_URL"] = effectiveBaseUrl;
                env["GEMINI_MODEL"] = profile.Model;
                break;

            case HubMultiClientKind.OpenCode:
                env["OPENAI_API_KEY"] = apiKey;
                env["OPENAI_BASE_URL"] = AppendV1IfMissing(effectiveBaseUrl);
                env["OPENCODE_MODEL"] = profile.Model;
                var config = new JsonObject();
                ConfigureOpenCode(config, AppendV1IfMissing(effectiveBaseUrl), "{env:OPENAI_API_KEY}", profile.Model);
                env["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
                break;

            case HubMultiClientKind.CustomCli:
                if (profile.EnvironmentPreset == "kimi")
                {
                    env["KIMI_API_KEY"] = apiKey;
                    env["KIMI_BASE_URL"] = AppendV1IfMissing(effectiveBaseUrl);
                    env["KIMI_MODEL_NAME"] = profile.Model;
                    break;
                }
                env["OPENAI_API_KEY"] = apiKey;
                env["OPENAI_BASE_URL"] = AppendV1IfMissing(effectiveBaseUrl);
                env["MODEL"] = profile.Model;
                break;

            default:
                throw new InvalidDataException("不支持的多客户端类型。");
        }

        return env;
    }

    private static (string BaseUrl, int Port) ResolveEndpoint(HubMultiClientProfile profile, int localGatewayPort)
    {
        if (profile.UseLocalGateway)
        {
            if (localGatewayPort is < 1024 or > 65535)
                throw new InvalidDataException("本机网关端口无效。");
            return ($"http://127.0.0.1:{localGatewayPort}", localGatewayPort);
        }

        return (HubUrls.Normalize(profile.BaseUrl), localGatewayPort);
    }

    private static string AppendV1IfMissing(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/v1";
    }

    private static void ValidateApiKey(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 8192 || apiKey.Any(c => c < ' ' || c > '~'))
            throw new InvalidDataException("客户端 API 密钥无效。");
    }

    public string ResolveTargetPath(HubMultiClientProfile profile) =>
        ResolveTargetPath(profile.ClientKind, profile.CustomConfigPath);

    private string ResolveTargetPath(HubMultiClientKind clientKind, string? customConfigPath)
    {
        if (!string.IsNullOrWhiteSpace(customConfigPath))
        {
            if (!Path.IsPathFullyQualified(customConfigPath))
                throw new InvalidDataException("自定义配置文件路径必须为绝对路径。");
            var full = Path.GetFullPath(customConfigPath);
            if (IsSameOrChild(evidenceRoot, full) || IsSameOrChild(full, evidenceRoot))
                throw new InvalidDataException("多客户端管理记录目录不能与目标配置文件重叠。");
            return full;
        }

        return clientKind switch
        {
            HubMultiClientKind.GeminiCli => Path.Combine(
                geminiDir ?? throw new InvalidDataException("未配置 Gemini CLI 目录。"),
                ".env"),
            HubMultiClientKind.OpenCode => Path.Combine(
                opencodeDir ?? throw new InvalidDataException("未配置 OpenCode 目录。"),
                "opencode.json"),
            HubMultiClientKind.CustomCli => Path.Combine(
                customDir ?? throw new InvalidDataException("未配置自定义 CLI 目录。"),
                "agent-env.json"),
            _ => throw new InvalidDataException("不支持的多客户端类型。")
        };
    }

    private static (byte[] Candidate, string MaskedContent, string Summary, string PreservedNotes) BuildCandidate(
        HubMultiClientProfile profile,
        string targetPath,
        byte[]? current,
        string effectiveBaseUrl,
        int localGatewayPort,
        string apiKey)
    {
        var maskedKey = MaskSecret(apiKey);
        var fileName = Path.GetFileName(targetPath);
        var isJson = fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

        return profile.ClientKind switch
        {
            HubMultiClientKind.GeminiCli => isJson
                ? throw new InvalidDataException("Gemini CLI 从 .env 读取 API 环境变量；请选择 .env 文件或绑定到启动项目。")
                : BuildEnvCandidate(
                    current,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["GEMINI_API_KEY"] = apiKey,
                        ["GOOGLE_GEMINI_BASE_URL"] = effectiveBaseUrl,
                        ["GEMINI_MODEL"] = profile.Model
                    },
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["GEMINI_API_KEY"] = maskedKey,
                        ["GOOGLE_GEMINI_BASE_URL"] = effectiveBaseUrl,
                        ["GEMINI_MODEL"] = profile.Model
                    },
                    $"将更新 Gemini CLI 配置 {fileName}（GEMINI_API_KEY、GOOGLE_GEMINI_BASE_URL、GEMINI_MODEL）。密钥已脱敏。",
                    "保留原有无关环境变量、注释、BOM 与换行风格；原始文件已通过 DPAPI 加密备份。"),

            HubMultiClientKind.OpenCode => BuildOpenCodeJsonCandidate(
                current,
                AppendV1IfMissing(effectiveBaseUrl),
                apiKey,
                maskedKey,
                profile.Model,
                fileName),

            HubMultiClientKind.CustomCli => BuildEnvironmentCandidate(current,
                BuildLaunchEnvironment(profile, apiKey, localGatewayPort), BuildLaunchEnvironment(profile, maskedKey, localGatewayPort), isJson),

            _ => throw new InvalidDataException("不支持的多客户端类型。")
        };
    }

    private static (byte[] Candidate, string MaskedContent, string Summary, string PreservedNotes) BuildOpenCodeJsonCandidate(
        byte[]? current,
        string baseUrl,
        string apiKey,
        string maskedKey,
        string model,
        string fileName)
    {
        var (root, hasBom, newline) = ParseJsonObject(current, "OpenCode");
        ConfigureOpenCode(root, baseUrl, apiKey, model);
        var provider = GetOrCreateObject(root, "provider", "OpenCode");
        var custom = GetOrCreateObject(provider, "custom", "OpenCode");
        var options = GetOrCreateObject(custom, "options", "OpenCode");

        var candidate = SerializeJsonObject(root, hasBom, newline);

        options["apiKey"] = maskedKey;
        var masked = StrictUtf8.GetString(SerializeJsonObject(root, hasBom: false, newline));
        var summary = $"将更新 OpenCode 配置 {fileName}（provider.custom.options.baseURL、apiKey 与 model）。密钥已脱敏。";
        const string notes = "保留其余 provider、MCP、权限等 JSON 字段与 BOM/换行风格；原始文件已通过 DPAPI 加密备份。";
        return (candidate, masked, summary, notes);
    }

    private static void ConfigureOpenCode(JsonObject root, string baseUrl, string apiKey, string model)
    {
        if (root.ContainsKey("providers")) throw new InvalidDataException("检测到 OpenCode v2 配置；当前适配器支持 v1，请保留原配置并选择对应版本客户端。");
        var provider = GetOrCreateObject(root, "provider", "OpenCode");
        var custom = GetOrCreateObject(provider, "custom", "OpenCode");
        if (custom["npm"] is { } package && package.GetValue<string>() != "@ai-sdk/openai-compatible")
            throw new InvalidDataException("OpenCode custom provider 已使用其他协议包，停止覆盖；请先重命名该 provider。");
        custom["npm"] = "@ai-sdk/openai-compatible";
        var options = GetOrCreateObject(custom, "options", "OpenCode");
        options["baseURL"] = baseUrl;
        options["apiKey"] = apiKey;
        var modelId = model.StartsWith("custom/", StringComparison.Ordinal) ? model[7..] : model;
        if (string.IsNullOrWhiteSpace(modelId)) throw new InvalidDataException("OpenCode 上游模型名称不能为空。");
        var models = GetOrCreateObject(custom, "models", "OpenCode");
        if (!models.ContainsKey(modelId)) models[modelId] = new JsonObject { ["name"] = modelId };
        root["model"] = "custom/" + modelId;
    }

    private static (byte[] Candidate, string MaskedContent, string Summary, string PreservedNotes) BuildEnvironmentCandidate(
        byte[]? current, Dictionary<string, string> environment, Dictionary<string, string> masked, bool isJson)
    {
        const string summary = "保存启动环境交接文件；请使用“绑定到启动项目”让受管进程实际接收这些变量。";
        const string notes = "保留无关内容；此文件是交接数据，不会自动改变其他终端进程的环境。";
        if (!isJson) return BuildEnvCandidate(current, environment, masked, summary, notes);
        var (root, bom, newline) = ParseJsonObject(current, "CLI 环境");
        foreach (var (key, value) in environment) root[key] = value;
        var candidate = SerializeJsonObject(root, bom, newline);
        foreach (var (key, value) in masked) root[key] = value;
        return (candidate, StrictUtf8.GetString(SerializeJsonObject(root, false, newline)), summary, notes);
    }

    private static (byte[] Candidate, string MaskedContent, string Summary, string PreservedNotes) BuildEnvCandidate(
        byte[]? current,
        Dictionary<string, string> updates,
        Dictionary<string, string> maskedUpdates,
        string summary,
        string preservedNotes)
    {
        var hasBom = false;
        var newline = "\n";
        var trailingNewline = true;
        var lines = new List<string>();

        if (current is not null)
        {
            if (current.Length > MaximumTargetBytes)
                throw new InvalidDataException("目标 .env 文件超过大小限制。");
            hasBom = current.AsSpan().StartsWith(Utf8Bom);
            var offset = hasBom ? Utf8Bom.Length : 0;
            var rawText = StrictUtf8.GetString(current, offset, current.Length - offset);
            newline = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            trailingNewline = rawText.Length == 0 || rawText.EndsWith('\n');
            var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal);
            var split = normalized.Split('\n');
            var count = trailingNewline && split.Length > 0 && split[^1].Length == 0
                ? split.Length - 1
                : split.Length;
            for (var i = 0; i < count; i++)
                lines.Add(split[i]);
        }

        var candidateText = RenderEnvLines(lines, updates, newline, trailingNewline);
        var maskedText = RenderEnvLines(lines, maskedUpdates, newline, trailingNewline);

        var bodyBytes = StrictUtf8.GetBytes(candidateText);
        var candidate = hasBom ? [.. Utf8Bom, .. bodyBytes] : bodyBytes;
        return (candidate, maskedText, summary, preservedNotes);
    }

    private static string RenderEnvLines(
        List<string> originalLines,
        Dictionary<string, string> updates,
        string newline,
        bool trailingNewline)
    {
        var remaining = new Dictionary<string, string>(updates, StringComparer.Ordinal);
        var output = new List<string>(originalLines.Count + updates.Count);

        foreach (var line in originalLines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                output.Add(line);
                continue;
            }

            var eqIndex = line.IndexOf('=');
            if (eqIndex <= 0)
            {
                output.Add(line);
                continue;
            }

            var keyPart = line[..eqIndex].Trim();
            if (keyPart.StartsWith("export ", StringComparison.Ordinal))
            {
                var exportedKey = keyPart["export ".Length..].Trim();
                if (updates.ContainsKey(exportedKey))
                {
                    if (remaining.Remove(exportedKey, out var exportedVal)) output.Add($"export {exportedKey}={FormatEnvValue(exportedVal)}");
                    continue;
                }
            }
            else if (updates.ContainsKey(keyPart))
            {
                if (remaining.Remove(keyPart, out var val)) output.Add($"{keyPart}={FormatEnvValue(val)}");
                continue;
            }

            output.Add(line);
        }

        foreach (var (key, val) in remaining)
            output.Add($"{key}={FormatEnvValue(val)}");

        var joined = string.Join(newline, output);
        if (output.Count > 0 && trailingNewline)
            joined += newline;
        return joined;
    }

    private static string FormatEnvValue(string value) =>
        value.Any(c => char.IsWhiteSpace(c) || c is '#' or '"' or '\'')
            ? $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : value;

    private static string MaskSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return "****";
        if (secret.Length <= 8)
            return new string('*', secret.Length);
        return secret[..4] + new string('*', Math.Min(12, secret.Length - 8)) + secret[^4..];
    }

    private static (JsonObject Root, bool HasBom, string Newline) ParseJsonObject(byte[]? current, string label)
    {
        if (current is null)
            return (new JsonObject(), false, "\n");
        if (current.Length == 0 || current.Length > MaximumTargetBytes)
            throw new InvalidDataException($"{label} 配置文件为空或超过大小限制。");

        var hasBom = current.AsSpan().StartsWith(Utf8Bom);
        var offset = hasBom ? Utf8Bom.Length : 0;
        var text = StrictUtf8.GetString(current, offset, current.Length - offset);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        try
        {
            using var doc = JsonDocument.Parse(text, DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{label} 配置根节点必须为 JSON 对象。");
            RejectDuplicateProperties(doc.RootElement);
            var root = JsonNode.Parse(text, documentOptions: DocumentOptions)!.AsObject();
            return (root, hasBom, newline);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException($"{label} 配置不是有效的 UTF-8 JSON 对象。");
        }
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string key, string label)
    {
        if (parent.TryGetPropertyValue(key, out var existing))
        {
            if (existing is JsonObject obj)
                return obj;
            throw new InvalidDataException($"{label} 配置字段 {key} 必须为 JSON 对象。");
        }

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static byte[] SerializeJsonObject(JsonObject root, bool hasBom, string newline)
    {
        using var stream = new MemoryStream();
        if (hasBom)
            stream.Write(Utf8Bom);
        using (var writer = new Utf8JsonWriter(stream, IndentedWriterOptions))
            root.WriteTo(writer);

        var bytes = stream.ToArray();
        if (newline == "\r\n")
        {
            var offset = hasBom ? Utf8Bom.Length : 0;
            var text = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            var body = StrictUtf8.GetBytes(text);
            return hasBom ? [.. Utf8Bom, .. body] : body;
        }

        return bytes;
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("配置文件包含重复的 JSON 属性。");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                RejectDuplicateProperties(item);
        }
    }

    private static bool CheckIdentityIfRequired(Evidence evidence, string currentHash, string currentIdentity)
    {
        // A completed restore only needs its evidence finalized; never rewrite that baseline.
        if (evidence.State == "Applied" || evidence.State == "Restoring" && currentHash != evidence.BaselineHash)
        {
            return !string.IsNullOrEmpty(evidence.TargetFileIdentity)
                && currentIdentity == evidence.TargetFileIdentity;
        }
        return true;
    }

    private static bool CanRestore(Evidence evidence, string currentHash) => evidence.State switch
    {
        "Prepared" => currentHash == evidence.BeforeHash || currentHash == evidence.AfterHash,
        "Applied" => currentHash == evidence.AfterHash,
        "Restoring" => currentHash == evidence.RestoreFrom || currentHash == evidence.BaselineHash,
        _ => false
    };

    private static void RequireApplicable(Evidence? evidence, string currentHash)
    {
        if (evidence is null) return;
        if (evidence.State == "Restored") return;
        if (evidence.State == "Applied" && currentHash == evidence.AfterHash) return;
        throw new InvalidDataException("存在未完成或外部冲突的多客户端管理事务，请先检查或恢复。");
    }

    private string GetEvidencePath(string targetPath) =>
        Path.Combine(evidenceRoot, "multiclient-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())) + ".json");

    private string EvidenceFingerprint(string targetPath)
    {
        var path = GetEvidencePath(targetPath);
        return Hash(ReadBounded(path, MaximumEvidenceBytes)) + ":" + Hash(ReadBounded(path + ".bak", MaximumEvidenceBytes));
    }

    private Evidence? ReadEvidence(string targetPath, HubMultiClientKind expectedKind)
    {
        var path = GetEvidencePath(targetPath);
        var primaryExists = File.Exists(path);
        var backupExists = File.Exists(path + ".bak");
        if (backupExists)
            _ = ReadEvidenceFile(path + ".bak", targetPath, expectedKind);
        if (!primaryExists)
        {
            if (backupExists)
                throw new InvalidDataException("恢复记录主文件缺失但备份仍存在。");
            return null;
        }
        return ReadEvidenceFile(path, targetPath, expectedKind);
    }

    private static Evidence ReadEvidenceFile(string path, string targetPath, HubMultiClientKind expectedKind)
    {
        var bytes = ReadBounded(path, MaximumEvidenceBytes)!;
        var envelope = Deserialize<Envelope>(bytes);
        if (envelope.SchemaVersion != 1 || envelope.TargetPath != targetPath
            || envelope.ProtectedPayload is not { Length: > 0 and <= 3 * MaximumTargetBytes })
            throw new InvalidDataException();

        var encrypted = Convert.FromBase64String(envelope.ProtectedPayload);
        byte[]? plaintext = null;
        try
        {
            plaintext = Transform(encrypted, decrypt: true);
            var evidence = Deserialize<Evidence>(plaintext);
            if (evidence.ClientKind != expectedKind.ToString()
                || evidence.TargetPath != targetPath
                || evidence.State is not ("Prepared" or "Applied" or "Restoring" or "Restored")
                || evidence.Baseline?.Length > MaximumTargetBytes
                || evidence.BaselineHash != Hash(evidence.Baseline)
                || !ValidHash(evidence.BeforeHash)
                || !ValidHash(evidence.AfterHash)
                || evidence.AfterHash == "missing"
                || evidence.RestoreFrom is null
                || evidence.TargetFileIdentity is null)
            {
                Clear(evidence.Baseline);
                throw new InvalidDataException();
            }
            return evidence;
        }
        finally
        {
            Clear(encrypted);
            Clear(plaintext);
        }
    }

    private void WriteEvidence(Evidence evidence)
    {
        var path = GetEvidencePath(evidence.TargetPath);
        ValidatePaths(evidence.TargetPath);
        Directory.CreateDirectory(evidenceRoot);
        ValidatePaths(evidence.TargetPath);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(evidence, Store.Json);
        byte[]? encrypted = null;
        try
        {
            encrypted = Transform(plaintext, decrypt: false);
            var envelope = new Envelope
            {
                SchemaVersion = 1,
                TargetPath = evidence.TargetPath,
                ProtectedPayload = Convert.ToBase64String(encrypted)
            };
            Store.Save(path, envelope);
        }
        finally
        {
            Clear(plaintext);
            Clear(encrypted);
        }
    }

    private string ReplaceTarget(string targetPath, byte[]? bytes, string expectedHash, string? expectedIdentity = null)
    {
        ValidatePaths(targetPath);
        var current = ReadTargetBytes(targetPath, out var currentIdentity);
        try
        {
            if (Hash(current) != expectedHash || expectedIdentity is not null && currentIdentity != expectedIdentity)
                throw new InvalidDataException("目标文件在替换前发生外部变更。");
        }
        finally
        {
            Clear(current);
        }

        if (bytes is null)
        {
            using var deleting = OpenExistingForDelete(targetPath);
            current = deleting is null ? null : ReadTargetStream(deleting);
            try
            {
                currentIdentity = deleting is null ? "" : Identity(deleting);
                if (Hash(current) != expectedHash || expectedIdentity is not null && currentIdentity != expectedIdentity)
                    throw new InvalidDataException("目标文件在删除前发生外部变更。");
                if (deleting is not null)
                    DeleteByHandle(deleting.SafeFileHandle);
            }
            finally { Clear(current); }
            return "";
        }

        var parentDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(parentDir);
        ValidatePaths(targetPath);

        var temp = targetPath + ".agent-launcher-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }

            ValidatePaths(targetPath);
            current = ReadTargetBytes(targetPath, out currentIdentity);
            try
            {
                if (Hash(current) != expectedHash || expectedIdentity is not null && currentIdentity != expectedIdentity)
                    throw new InvalidDataException("目标文件在原子替换前发生外部变更。");
            }
            finally
            {
                Clear(current);
            }

            if (File.Exists(targetPath))
                File.Replace(temp, targetPath, null);
            else
                File.Move(temp, targetPath);

            using var verify = OpenExistingForRead(targetPath)
                ?? throw new InvalidDataException("替换后无法重新打开目标文件。");
            return Identity(verify);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static byte[]? ReadTargetBytes(string targetPath) => ReadTargetBytes(targetPath, out _);

    private static byte[]? ReadTargetBytes(string targetPath, out string identity)
    {
        using var stream = OpenExistingForRead(targetPath);
        identity = stream is null ? "" : Identity(stream);
        return stream is null ? null : ReadTargetStream(stream);
    }

    private static byte[] ReadTargetStream(FileStream stream)
    {
        if (stream.Length > MaximumTargetBytes) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static byte[]? ReadBounded(string path, int maximum)
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(path))
                throw new InvalidDataException();
            return null;
        }
        using var stream = OpenExistingForRead(path);
        if (stream is null)
            return null;
        if (stream.Length > maximum)
            throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private void ValidatePaths(string targetPath)
    {
        var evidencePath = GetEvidencePath(targetPath);
        foreach (var path in new[] { targetPath, evidenceRoot, evidencePath, evidencePath + ".bak" })
        {
            var item = path;
            while (item is not null)
            {
                try
                {
                    if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("拒绝通过符号链接或目录联接访问配置文件。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                item = Path.GetDirectoryName(item);
            }
        }
    }

    private static T Deserialize<T>(byte[] bytes) where T : class
    {
        using var document = JsonDocument.Parse(bytes, DocumentOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException();
        RejectDuplicateProperties(document.RootElement);
        return document.RootElement.Deserialize<T>(Store.Json) ?? throw new InvalidDataException();
    }

    private static T WithLock<T>(string targetPath, Func<T> action)
    {
        using var mutex = new Mutex(false, @"Local\AgentLauncher-multiclient-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())));
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
            throw new IOException("等待多客户端配置锁超时。");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (IsExpected(error))
        {
            throw new InvalidDataException("多客户端配置操作无法安全完成：文件、预览或恢复证据已变化。原文件已保留。", error);
        }
    }

    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or CryptographicException or ArgumentException or FormatException or InvalidOperationException or Win32Exception;

    private static string Hash(byte[]? bytes) => bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidHash(string? hash) => hash == "missing" || hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static void Clear(byte[]? bytes) { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }

    private static bool IsSameOrChild(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static FileStream? OpenExistingForRead(string path) => OpenExisting(path, deleteAccess: false);
    private static FileStream? OpenExistingForDelete(string path) => OpenExisting(path, deleteAccess: true);

    private static FileStream? OpenExisting(string path, bool deleteAccess)
    {
        const uint genericRead = 0x80000000;
        const uint delete = 0x00010000;
        const uint shareRead = 1;
        const uint openReparsePoint = 0x00200000;
        var access = genericRead | (deleteAccess ? delete : 0);
        var handle = CreateFile(path, access, shareRead, IntPtr.Zero, 3U, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3)
                return null;
            throw new Win32Exception(error);
        }
        try
        {
            _ = Identity(handle);
            return new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string Identity(FileStream stream) => Identity(stream.SafeFileHandle);
    private static string Identity(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & (0x10U | 0x40U | 0x400U)) != 0 || info.NumberOfLinks != 1 || (info.FileIndexHigh | info.FileIndexLow) == 0)
            throw new InvalidDataException("目标配置文件类型或身份无效。");
        return info.VolumeSerialNumber.ToString("X8") + info.FileIndexHigh.ToString("X8") + info.FileIndexLow.ToString("X8")
            + info.CreationTimeHigh.ToString("X8") + info.CreationTimeLow.ToString("X8");
    }

    private static void DeleteByHandle(SafeFileHandle handle)
    {
        var info = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(info, 1);
            if (!SetFileInformationByHandle(handle, 4, info, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    private static byte[] Transform(byte[] input, bool decrypt)
    {
        const int envelopeLimit = 3 * MaximumTargetBytes;
        if (input.Length is 0 or > envelopeLimit)
            throw new InvalidDataException();
        var source = new Blob { Size = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.MultiClientSettingsBackup.v1");
        var entropy = new Blob { Size = entropyBytes.Length, Data = Marshal.AllocHGlobal(entropyBytes.Length) };
        var output = new Blob();
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length);
            Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);
            var valid = decrypt
                ? CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptProtectData(ref source, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!valid || output.Size is <= 0 or > envelopeLimit)
                throw new CryptographicException();
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.Copy(new byte[source.Size], 0, source.Data, source.Size);
            Marshal.FreeHGlobal(source.Data);
            Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero)
            {
                if (output.Size is > 0 and <= envelopeLimit)
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                _ = LocalFree(output.Data);
            }
        }
    }

    private sealed record StagedPreview(
        Guid Owner,
        HubMultiClientKind ClientKind,
        string TargetPath,
        string BeforeHash,
        string EvidenceFingerprint,
        byte[] Candidate);

    private sealed class Envelope
    {
        [JsonRequired] public int SchemaVersion { get; set; }
        [JsonRequired] public string TargetPath { get; set; } = "";
        [JsonRequired] public string ProtectedPayload { get; set; } = "";
    }

    private sealed class Evidence
    {
        [JsonRequired] public string ClientKind { get; set; } = "";
        [JsonRequired] public string TargetPath { get; set; } = "";
        [JsonRequired] public string State { get; set; } = "";
        [JsonRequired] public byte[]? Baseline { get; set; }
        [JsonRequired] public string BaselineHash { get; set; } = "";
        [JsonRequired] public string BeforeHash { get; set; } = "";
        [JsonRequired] public string AfterHash { get; set; } = "";
        [JsonRequired] public string RestoreFrom { get; set; } = "";
        [JsonRequired] public string TargetFileIdentity { get; set; } = "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh,
            LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, IntPtr information, uint size);
}
