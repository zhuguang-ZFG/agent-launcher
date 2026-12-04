using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class AgentPolicyManager
{
    private const int MaximumSettingsBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32 };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly ClaudePermissionPreset[] BuiltinPresets =
    [
        new(
            "readonly-audit",
            "只读安全审计",
            "仅允许只读检索工具（Read、Grep、Glob），禁止文件写入与高危删除命令。",
            ["Read", "Grep", "Glob"],
            ["Bash(rm:*)", "Bash(del:*)", "Write"]),
        new(
            "dev-standard-guardrails",
            "研发标准护栏",
            "允许读写与常规测试及 Git 状态检查，拦截 rm -rf、format、reg delete 等破坏性命令。",
            ["Read", "Edit", "Bash(dotnet test:*)", "Bash(git status:*)"],
            ["Bash(rm -rf:*)", "Bash(format:*)", "Bash(reg delete:*)"]),
        new(
            "pre-commit-test-hook",
            "提交前测试 Hook",
            "在 PreToolUse 与 Stop 阶段注入提交前测试与变更核对提醒 Hook 模板。",
            [],
            [],
            """
            {
              "PreToolUse": [
                {
                  "matcher": "Bash",
                  "hooks": [
                    {
                      "type": "command",
                      "command": "echo [AgentLauncher] 提交前请确认已运行相关测试。"
                    }
                  ]
                }
              ],
              "Stop": [
                {
                  "hooks": [
                    {
                      "type": "command",
                      "command": "echo [AgentLauncher] 会话结束提醒：请核对未提交变更与测试结果。"
                    }
                  ]
                }
              ]
            }
            """)
    ];

    public static IReadOnlyList<ClaudePermissionPreset> GetBuiltinClaudePresets() => BuiltinPresets;

    public static AgentPolicyApplyPreview PreviewApplyClaudePolicy(string claudeSettingsPath, ClaudePermissionPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var fullPath = ValidateTargetPath(claudeSettingsPath);
        ValidatePreset(preset);

        var (root, addedAllow, addedDeny, addedHooks) = BuildMergedDocument(fullPath, preset);
        var previewNode = root.DeepClone().AsObject();
        MaskSensitiveValues(previewNode);
        var maskedJson = previewNode.ToJsonString(WriteOptions);
        var summary = $"将向 {Path.GetFileName(fullPath)} 应用策略「{preset.Name}」：新增允许规则 {addedAllow} 条、拒绝规则 {addedDeny} 条、Hook {addedHooks} 项（已保留原有 env、model 与未知字段）。";
        return new AgentPolicyApplyPreview(fullPath, summary, maskedJson);
    }

    public static void ApplyClaudePolicy(string claudeSettingsPath, ClaudePermissionPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var fullPath = ValidateTargetPath(claudeSettingsPath);
        ValidatePreset(preset);

        WithFileLock(fullPath, () =>
        {
            EnsureNoReparsePoints(fullPath);
            var (root, _, _, _) = BuildMergedDocument(fullPath, preset);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(root, WriteOptions);
            if (bytes.Length > MaximumSettingsBytes)
                throw new InvalidDataException("合并后的 Claude 配置超过大小限制。");

            var directory = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidDataException("Claude 配置路径缺少父目录。");
            Directory.CreateDirectory(directory);
            EnsureNoReparsePoints(fullPath);

            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                RetrySharing(() =>
                {
                    if (File.Exists(fullPath))
                        File.Replace(tempPath, fullPath, fullPath + ".bak");
                    else
                        File.Move(tempPath, fullPath);
                    return true;
                });
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            return true;
        });
    }

    public static string BuildCodexPolicyTomlSection(CodexApprovalPolicy approval, CodexSandboxPolicy sandbox)
    {
        var approvalValue = approval switch
        {
            CodexApprovalPolicy.Untrusted => "untrusted",
            CodexApprovalPolicy.OnFailure => "on-failure",
            CodexApprovalPolicy.OnRequest => "on-request",
            CodexApprovalPolicy.Never => "never",
            _ => throw new ArgumentOutOfRangeException(nameof(approval), "不支持的 Codex 审批策略。")
        };
        var sandboxValue = sandbox switch
        {
            CodexSandboxPolicy.ReadOnly => "read-only",
            CodexSandboxPolicy.WorkspaceWrite => "workspace-write",
            CodexSandboxPolicy.DangerFullAccess => "danger-full-access",
            _ => throw new ArgumentOutOfRangeException(nameof(sandbox), "不支持的 Codex 沙箱策略。")
        };
        return $"approval_policy = \"{approvalValue}\"\nsandbox_mode = \"{sandboxValue}\"\n";
    }

    private static (JsonObject Root, int AddedAllow, int AddedDeny, int AddedHooks) BuildMergedDocument(string fullPath, ClaudePermissionPreset preset)
    {
        EnsureNoReparsePoints(fullPath);
        byte[]? existingBytes = null;
        if (File.Exists(fullPath))
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaximumSettingsBytes)
                throw new InvalidDataException("Claude 配置文件超过大小限制。");
            existingBytes = File.ReadAllBytes(fullPath);
        }

        var root = ParseSettingsObject(existingBytes);

        var permissions = GetOrCreateObject(root, "permissions", "Claude 配置的 permissions 节点必须为对象。");
        var allowArray = GetOrCreateArray(permissions, "allow", "Claude 配置的 permissions.allow 节点必须为数组。");
        var denyArray = GetOrCreateArray(permissions, "deny", "Claude 配置的 permissions.deny 节点必须为数组。");

        var addedAllow = MergeUniqueStrings(allowArray, preset.AllowRules);
        var addedDeny = MergeUniqueStrings(denyArray, preset.DenyRules);
        var addedHooks = 0;

        if (!string.IsNullOrWhiteSpace(preset.HooksJsonFragment))
        {
            var fragment = ParseHooksFragment(preset.HooksJsonFragment);
            var hooks = GetOrCreateObject(root, "hooks", "Claude 配置的 hooks 节点必须为对象。");
            foreach (var pair in fragment)
            {
                if (pair.Value is not JsonArray incomingList)
                    throw new InvalidDataException($"Hook 模板事件「{pair.Key}」必须为数组。");
                var targetList = GetOrCreateArray(hooks, pair.Key, $"Claude 配置的 hooks.{pair.Key} 节点必须为数组。");
                foreach (var item in incomingList)
                {
                    if (item is null) continue;
                    var exists = targetList.Any(existing => existing is not null && JsonNode.DeepEquals(existing, item));
                    if (!exists)
                    {
                        targetList.Add(item.DeepClone());
                        addedHooks++;
                    }
                }
            }
        }

        return (root, addedAllow, addedDeny, addedHooks);
    }

    private static int MergeUniqueStrings(JsonArray target, IReadOnlyList<string> rules)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in target)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
                existing.Add(text);
        }

        var added = 0;
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule)) continue;
            if (existing.Add(rule))
            {
                target.Add(JsonValue.Create(rule));
                added++;
            }
        }
        return added;
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName, string errorMessage)
    {
        if (parent.TryGetPropertyValue(propertyName, out var node))
            return node as JsonObject ?? throw new InvalidDataException(errorMessage);
        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
    }

    private static JsonArray GetOrCreateArray(JsonObject parent, string propertyName, string errorMessage)
    {
        if (parent.TryGetPropertyValue(propertyName, out var node))
            return node as JsonArray ?? throw new InvalidDataException(errorMessage);
        var created = new JsonArray();
        parent[propertyName] = created;
        return created;
    }

    private static JsonObject ParseSettingsObject(byte[]? current)
    {
        if (current is null) return new JsonObject();
        if (current.Length == 0 || current.Length > MaximumSettingsBytes)
            throw new InvalidDataException("Claude 配置为空或超过大小限制。");
        try
        {
            var offset = current.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
            var json = StrictUtf8.GetString(current, offset, current.Length - offset);
            using var document = JsonDocument.Parse(json, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Claude 配置根节点必须为对象。");
            RejectDuplicateProperties(document.RootElement);
            return JsonNode.Parse(json, documentOptions: DocumentOptions)!.AsObject();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Claude 配置不是有效且无歧义的 UTF-8 JSON 对象。");
        }
    }

    private static JsonObject ParseHooksFragment(string fragmentJson)
    {
        try
        {
            using var document = JsonDocument.Parse(fragmentJson, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Hook 模板根节点必须为 JSON 对象。");
            RejectDuplicateProperties(document.RootElement);
            return JsonNode.Parse(fragmentJson, documentOptions: DocumentOptions)!.AsObject();
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Hook 模板不是有效的 JSON 对象。");
        }
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Claude 配置包含重复属性。");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                RejectDuplicateProperties(item);
        }
    }

    private static void MaskSensitiveValues(JsonObject root)
    {
        if (root.TryGetPropertyValue("env", out var envNode) && envNode is JsonObject envObject)
        {
            foreach (var key in envObject.Select(p => p.Key).ToArray())
            {
                if (IsSensitiveKey(key) && envObject[key] is JsonValue val && val.TryGetValue<string>(out var s) && s.Length > 0)
                    envObject[key] = "***";
            }
        }
        foreach (var key in root.Select(p => p.Key).ToArray())
        {
            if (IsSensitiveKey(key) && root[key] is JsonValue val && val.TryGetValue<string>(out var s) && s.Length > 0)
                root[key] = "***";
        }
    }

    private static bool IsSensitiveKey(string key) =>
        key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
        || key.Contains("KEY", StringComparison.OrdinalIgnoreCase)
        || key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
        || key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
        || key.Contains("AUTH", StringComparison.OrdinalIgnoreCase)
        || key.Contains("HEADER", StringComparison.OrdinalIgnoreCase);

    private static string ValidateTargetPath(string? claudeSettingsPath)
    {
        if (string.IsNullOrWhiteSpace(claudeSettingsPath) || claudeSettingsPath.Contains('\0'))
            throw new InvalidDataException("Claude 配置路径无效。");
        if (claudeSettingsPath.StartsWith(@"\\?\", StringComparison.Ordinal) || claudeSettingsPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("不支持设备路径作为 Claude 配置目标。");
        if (!Path.IsPathFullyQualified(claudeSettingsPath))
            throw new InvalidDataException("Claude 配置路径必须为绝对路径。");
        return Path.GetFullPath(claudeSettingsPath);
    }

    private static void ValidatePreset(ClaudePermissionPreset preset)
    {
        if (string.IsNullOrWhiteSpace(preset.Id) || string.IsNullOrWhiteSpace(preset.Name))
            throw new InvalidDataException("策略预设标识或名称无效。");
        if (preset.AllowRules is null || preset.DenyRules is null)
            throw new InvalidDataException("策略预设规则列表不能为空。");
    }

    private static void EnsureNoReparsePoints(string fullPath)
    {
        if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("目标文件为重解析点或符号链接，已拒绝操作。");

        for (var dir = new DirectoryInfo(Path.GetDirectoryName(fullPath)!); dir is not null; dir = dir.Parent)
        {
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("目标路径包含重解析点目录，已拒绝操作。");
        }
    }

    private static T WithFileLock<T>(string path, Func<T> operation)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\AgentLauncher-claude-policy-" + key);
        bool owned;
        try { owned = mutex.WaitOne(2000); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("Claude 配置正在写入，请稍后重试。");
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static T RetrySharing<T>(Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (IOException e) when (attempt < 5 && (e.HResult & 0xFFFF) is 32 or 33) { Thread.Sleep(10); }
        }
    }
}
