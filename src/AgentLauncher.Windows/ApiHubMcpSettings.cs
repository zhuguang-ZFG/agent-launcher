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

public sealed class HubMcpPreview : IDisposable
{
    private readonly object sync = new();
    private readonly Guid owner;
    private byte[]? candidate;
    internal string TargetPath { get; }
    internal string BeforeHash { get; }
    internal string EvidenceFingerprint { get; }
    internal string CandidateHash { get; }
    internal string TargetKind { get; }
    public string ConfigPath => TargetPath;
    public string Summary { get; }

    internal HubMcpPreview(Guid owner, string targetKind, string targetPath, string beforeHash, string evidenceFingerprint, byte[] candidate, string summary)
    {
        this.owner = owner;
        TargetKind = targetKind;
        TargetPath = targetPath;
        BeforeHash = beforeHash;
        EvidenceFingerprint = evidenceFingerprint;
        this.candidate = candidate;
        CandidateHash = ApiHubMcpSettings.Hash(candidate);
        Summary = summary;
    }

    internal byte[] TakeCandidate(Guid expectedOwner)
    {
        lock (sync)
        {
            if (owner != expectedOwner || candidate is null)
                throw new InvalidDataException("MCP 配置预览已取消、使用或失效。");
            var result = candidate;
            candidate = null;
            return result;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (candidate is not null) CryptographicOperations.ZeroMemory(candidate);
            candidate = null;
        }
    }
}

public sealed record HubMcpStatus(string State, string Message, bool CanRestore);

/// <summary>
/// Safely projects enabled MCP servers to Claude Code (.claude.json) and Codex (config.toml)
/// with per-target mutexes, reparse-point checks, DPAPI-protected original backups, atomic replacement,
/// and external-edit conflict detection.
/// </summary>
public sealed class ApiHubMcpSettings
{
    private const int MaximumTargetBytes = 1024 * 1024;
    private const int MaximumEvidenceBytes = 4 * MaximumTargetBytes;
    private const string CodexBeginMarker = "# BEGIN AGENT-LAUNCHER MCP";
    private const string CodexEndMarker = "# END AGENT-LAUNCHER MCP";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32 };
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly string evidenceRoot;
    private readonly string? claudeTargetPath;
    private readonly string? codexTargetPath;
    private readonly Guid owner = Guid.NewGuid();

    internal Action<string>? FaultInjector { get; set; }

    public ApiHubMcpSettings(string evidenceRoot, string? claudeConfigPathOrDir = null, string? codexHome = null)
    {
        if (!Path.IsPathFullyQualified(evidenceRoot))
            throw new InvalidDataException("请明确选择 MCP 管理记录目录的绝对路径。");
        this.evidenceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceRoot));

        if (claudeConfigPathOrDir is not null)
        {
            if (!Path.IsPathFullyQualified(claudeConfigPathOrDir))
                throw new InvalidDataException("请明确选择 Claude 配置路径的绝对路径。");
            var fullClaude = Path.TrimEndingDirectorySeparator(Path.GetFullPath(claudeConfigPathOrDir));
            claudeTargetPath = ResolveClaudeMcpPath(fullClaude);
            if (IsSameOrChild(this.evidenceRoot, Path.GetDirectoryName(claudeTargetPath)!)
                || IsSameOrChild(Path.GetDirectoryName(claudeTargetPath)!, this.evidenceRoot))
            {
                if (IsSameOrChild(this.evidenceRoot, claudeTargetPath) || IsSameOrChild(claudeTargetPath, this.evidenceRoot))
                    throw new InvalidDataException("MCP 管理记录目录不能与 Claude 配置文件重叠。");
            }
        }

        if (codexHome is not null)
        {
            if (!Path.IsPathFullyQualified(codexHome))
                throw new InvalidDataException("请明确选择 CODEX_HOME 的绝对路径。");
            var fullCodexHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
            if (IsSameOrChild(this.evidenceRoot, fullCodexHome) || IsSameOrChild(fullCodexHome, this.evidenceRoot))
                throw new InvalidDataException("MCP 管理记录目录必须存放在 CODEX_HOME 之外。");
            codexTargetPath = Path.Combine(fullCodexHome, "config.toml");
        }

        if (claudeTargetPath is null && codexTargetPath is null)
            throw new InvalidDataException("至少需要指定 Claude 配置路径或 CODEX_HOME 之一。");
    }

    public static string ResolveClaudeMcpPath(string claudeConfigPathOrDir)
    {
        if (!Path.IsPathFullyQualified(claudeConfigPathOrDir))
            throw new InvalidDataException("请明确选择 Claude 配置路径的绝对路径。");
        var fullClaude = Path.TrimEndingDirectorySeparator(Path.GetFullPath(claudeConfigPathOrDir));
        if (fullClaude.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return fullClaude;
        var parent = Path.GetDirectoryName(fullClaude);
        if (string.IsNullOrEmpty(parent))
            throw new InvalidDataException("Claude 配置目录没有上级目录，无法定位 .claude.json。");
        return Path.Combine(parent, ".claude.json");
    }

    public HubMcpPreview PreviewClaude(IEnumerable<HubMcpServer> servers) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(servers);
        var targetPath = RequireClaudeTarget();
        var list = ValidateServers(servers);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, "claude");
            var current = ReadTargetBytes(targetPath);
            try
            {
                var currentHash = Hash(current);
                RequireApplicable(evidence, currentHash);
                var filtered = list.Where(s => s.Enabled && s.SyncClaude).ToList();
                var candidate = BuildClaudeCandidate(current, filtered);
                if (candidate.Length > MaximumTargetBytes)
                {
                    CryptographicOperations.ZeroMemory(candidate);
                    throw new InvalidDataException("Claude MCP 配置超过大小限制。");
                }
                var summary = $"将同步 {filtered.Count} 个 MCP 服务器到 {Path.GetFileName(targetPath)}（仅更新 mcpServers 字段，保留其余配置、BOM 与换行风格）。";
                return new HubMcpPreview(owner, "claude", targetPath, currentHash, EvidenceFingerprint(targetPath), candidate, summary);
            }
            finally { Clear(current); }
        });
    });

    public HubMcpPreview PreviewCodex(IEnumerable<HubMcpServer> servers) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(servers);
        var targetPath = RequireCodexTarget();
        var list = ValidateServers(servers);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, "codex");
            var current = ReadTargetBytes(targetPath);
            try
            {
                var currentHash = Hash(current);
                RequireApplicable(evidence, currentHash);
                var filtered = list.Where(s => s.Enabled && s.SyncCodex).ToList();
                var candidate = BuildCodexCandidate(current, filtered, evidence?.State == "Applied");
                if (candidate.Length > MaximumTargetBytes)
                {
                    CryptographicOperations.ZeroMemory(candidate);
                    throw new InvalidDataException("Codex MCP 配置超过大小限制。");
                }
                var summary = $"将同步 {filtered.Count} 个 MCP 服务器到 {Path.GetFileName(targetPath)}（仅管理 {CodexBeginMarker} 区块，保留其余 TOML 内容）。";
                return new HubMcpPreview(owner, "codex", targetPath, currentHash, EvidenceFingerprint(targetPath), candidate, summary);
            }
            finally { Clear(current); }
        });
    });

    public void Apply(HubMcpPreview preview) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(preview);
        var candidate = preview.TakeCandidate(owner);
        try
        {
            return WithLock(preview.TargetPath, () =>
            {
                var targetPath = preview.TargetPath;
                ValidatePaths(targetPath);
                var latest = ReadEvidence(targetPath, preview.TargetKind);
                var current = ReadTargetBytes(targetPath);
                try
                {
                    var currentHash = Hash(current);
                    if (preview.BeforeHash != currentHash || preview.EvidenceFingerprint != EvidenceFingerprint(targetPath))
                        throw new InvalidDataException("预览后的文件或管理记录已改变，请重新预览。");
                    RequireApplicable(latest, currentHash);

                    var baseline = latest is not null && latest.State == "Applied" ? latest.Baseline : current?.ToArray();
                    var baselineHash = Hash(baseline);
                    var evidence = new Evidence
                    {
                        TargetKind = preview.TargetKind,
                        TargetPath = targetPath,
                        State = "Prepared",
                        Baseline = baseline,
                        BaselineHash = baselineHash,
                        BeforeHash = currentHash,
                        AfterHash = preview.CandidateHash,
                        RestoreFrom = preview.CandidateHash,
                        TargetFileIdentity = ""
                    };

                    try
                    {
                        WriteEvidence(evidence);
#if INTEGRATION_TESTS
                        FaultInjector?.Invoke("Prepared");
#endif
                        var newIdentity = ReplaceTarget(targetPath, candidate, currentHash);
#if INTEGRATION_TESTS
                        FaultInjector?.Invoke("Published");
#endif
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
                finally { Clear(current); }
            });
        }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    });

    public HubMcpStatus InspectClaude() => InspectInternal(RequireClaudeTarget(), "claude");
    public HubMcpStatus InspectCodex() => InspectInternal(RequireCodexTarget(), "codex");

    public void RestoreClaude() => RestoreInternal(RequireClaudeTarget(), "claude");
    public void RestoreCodex() => RestoreInternal(RequireCodexTarget(), "codex");

    private HubMcpStatus InspectInternal(string targetPath, string targetKind)
    {
        try
        {
            return WithLock(targetPath, () =>
            {
                ValidatePaths(targetPath);
                var evidence = ReadEvidence(targetPath, targetKind);
                var current = ReadTargetBytes(targetPath);
                try
                {
                    if (evidence is null)
                        return Status("None", "尚未应用 MCP 配置。", false);
                    if (evidence.State == "Restored")
                        return Status("Restored", "已恢复第一次接管前的 MCP 配置。", false);
                    var currentHash = Hash(current);
                    var identityMatches = CheckIdentityIfRequired(targetPath, evidence, current is not null);
                    var canRestore = identityMatches && CanRestore(evidence, currentHash);
                    return Status(
                        evidence.State,
                        canRestore
                            ? "已保存加密原始备份，文件身份与内容匹配，可安全恢复。"
                            : "目标文件已被外部修改，或恢复证据不匹配；保留原文件并停止修改。",
                        canRestore);
                }
                finally { Clear(current); }
            });
        }
        catch (Exception error) when (IsExpected(error))
        {
            return Status("Blocked", "MCP 配置或加密恢复记录无法安全核对；原文件保留。", false);
        }
    }

    private void RestoreInternal(string targetPath, string targetKind) => Guard(() => WithLock(targetPath, () =>
    {
        ValidatePaths(targetPath);
        var evidence = ReadEvidence(targetPath, targetKind) ?? throw new InvalidDataException("缺少 MCP 配置的管理证据。");
        var current = ReadTargetBytes(targetPath);
        try
        {
            var currentHash = Hash(current);
            if (!CheckIdentityIfRequired(targetPath, evidence, current is not null) || !CanRestore(evidence, currentHash))
                throw new InvalidDataException("目标文件已被外部修改或恢复证据不匹配，停止恢复。");

            evidence.RestoreFrom = currentHash;
            evidence.State = "Restoring";
            WriteEvidence(evidence);
#if INTEGRATION_TESTS
            FaultInjector?.Invoke("RestoreIntentWritten");
#endif
            if (currentHash != evidence.BaselineHash)
            {
                var restoredIdentity = ReplaceTarget(targetPath, evidence.Baseline, currentHash);
                evidence.TargetFileIdentity = restoredIdentity;
            }
#if INTEGRATION_TESTS
            FaultInjector?.Invoke("RestoreReplaced");
#endif
            evidence.State = "Restored";
            WriteEvidence(evidence);
            return true;
        }
        finally { Clear(current); }
    }));

    private static bool CheckIdentityIfRequired(string targetPath, Evidence evidence, bool targetExists)
    {
        if (evidence.State == "Applied")
        {
            if (!targetExists || string.IsNullOrEmpty(evidence.TargetFileIdentity))
                return false;
            using var stream = OpenExistingForRead(targetPath);
            if (stream is null) return false;
            return Identity(stream) == evidence.TargetFileIdentity;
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
        throw new InvalidDataException("存在未完成或外部冲突的 MCP 管理事务，请先检查或恢复。");
    }

    private static List<HubMcpServer> ValidateServers(IEnumerable<HubMcpServer> servers)
    {
        var list = servers.ToList();
        if (list.Count > 128 || list.Any(s => s is null))
            throw new InvalidDataException("MCP 服务器列表无效或超过数量限制。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        foreach (var server in list)
        {
            server.Validate();
            if (!ids.Add(server.Id))
                throw new InvalidDataException("MCP 服务器标识重复。");
            if (server.Enabled && !names.Add(server.Name))
                throw new InvalidDataException($"启用的 MCP 服务器名称重复：{server.Name}");
        }
        return list;
    }

    private static byte[] BuildClaudeCandidate(byte[]? current, IReadOnlyList<HubMcpServer> servers)
    {
        var hasBom = false;
        var newline = "\n";
        JsonObject root;

        if (current is null)
        {
            root = new JsonObject();
        }
        else
        {
            if (current.Length == 0 || current.Length > MaximumTargetBytes)
                throw new InvalidDataException("Claude 配置文件为空或超过大小限制。");
            hasBom = current.AsSpan().StartsWith(Utf8Bom);
            var offset = hasBom ? Utf8Bom.Length : 0;
            var text = StrictUtf8.GetString(current, offset, current.Length - offset);
            newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

            try
            {
                using var doc = JsonDocument.Parse(text, DocumentOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Claude 配置根节点必须为对象。");
                RejectDuplicateProperties(doc.RootElement);
                root = JsonNode.Parse(text, documentOptions: DocumentOptions)!.AsObject();
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException or InvalidOperationException)
            {
                throw new InvalidDataException("Claude 配置不是有效的 UTF-8 JSON 对象。");
            }
        }

        var mcpServers = new JsonObject();
        foreach (var server in servers)
        {
            var entry = new JsonObject();
            if (server.Transport == "stdio")
            {
                entry["type"] = "stdio";
                entry["command"] = server.Command;
                var args = new JsonArray();
                foreach (var arg in server.Arguments)
                    args.Add(arg);
                entry["args"] = args;
            }
            else
            {
                entry["type"] = server.Transport;
                entry["url"] = server.Url.Trim();
            }

            if (server.Environment.Count > 0)
            {
                var env = new JsonObject();
                foreach (var (key, value) in server.Environment.OrderBy(p => p.Key, StringComparer.Ordinal))
                    env[key] = value;
                entry["env"] = env;
            }
            mcpServers[server.Name] = entry;
        }

        root["mcpServers"] = mcpServers;

        var serialized = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
        if (newline == "\r\n")
            serialized = serialized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        if (current is null || StrictUtf8.GetString(current, hasBom ? 3 : 0, current.Length - (hasBom ? 3 : 0)).EndsWith('\n'))
            serialized += newline;

        var bodyBytes = StrictUtf8.GetBytes(serialized);
        if (!hasBom) return bodyBytes;
        var result = new byte[Utf8Bom.Length + bodyBytes.Length];
        Utf8Bom.CopyTo(result, 0);
        bodyBytes.CopyTo(result, Utf8Bom.Length);
        return result;
    }

    private static byte[] BuildCodexCandidate(byte[]? current, IReadOnlyList<HubMcpServer> servers, bool ownsManagedBlock)
    {
        var hasBom = false;
        var newline = "\n";
        var existingText = "";

        if (current is not null)
        {
            if (current.Length > MaximumTargetBytes)
                throw new InvalidDataException("Codex 配置文件超过大小限制。");
            hasBom = current.AsSpan().StartsWith(Utf8Bom);
            var offset = hasBom ? Utf8Bom.Length : 0;
            try
            {
                existingText = StrictUtf8.GetString(current, offset, current.Length - offset);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Codex 配置文件不是有效的 UTF-8 文本。");
            }
            if (existingText.Contains("\r\n", StringComparison.Ordinal))
                newline = "\r\n";
        }

        var outside = StripManagedSection(existingText);
        if (!ownsManagedBlock && outside != existingText)
            throw new InvalidDataException("Codex 配置已有 MCP 管理标记，但缺少匹配的管理记录；为保留未知内容，停止接管。");
        RejectDuplicateExternalTomlServers(outside, servers);

        var managed = new StringBuilder();
        if (servers.Count > 0)
        {
            managed.Append(CodexBeginMarker).Append('\n');
            for (var i = 0; i < servers.Count; i++)
            {
                var server = servers[i];
                if (i > 0) managed.Append('\n');
                managed.Append("[mcp_servers.").Append(FormatTomlKey(server.Name)).Append("]\n");
                if (server.Transport == "stdio")
                {
                    managed.Append("command = ").Append(QuoteToml(server.Command)).Append('\n');
                    managed.Append("args = [");
                    for (var a = 0; a < server.Arguments.Count; a++)
                    {
                        if (a > 0) managed.Append(", ");
                        managed.Append(QuoteToml(server.Arguments[a]));
                    }
                    managed.Append("]\n");
                }
                else
                {
                    managed.Append("url = ").Append(QuoteToml(server.Url.Trim())).Append('\n');
                }

                if (server.Environment.Count > 0)
                {
                    managed.Append("\n[mcp_servers.").Append(FormatTomlKey(server.Name)).Append(".env]\n");
                    foreach (var (key, value) in server.Environment.OrderBy(p => p.Key, StringComparer.Ordinal))
                        managed.Append(FormatTomlKey(key)).Append(" = ").Append(QuoteToml(value)).Append('\n');
                }
            }
            managed.Append(CodexEndMarker).Append('\n');
        }

        var managedText = managed.ToString();
        if (newline == "\r\n") managedText = managedText.Replace("\n", "\r\n", StringComparison.Ordinal);
        var combined = CombineTomlSections(outside, managedText);

        var bodyBytes = StrictUtf8.GetBytes(combined);
        if (!hasBom) return bodyBytes;
        var result = new byte[Utf8Bom.Length + bodyBytes.Length];
        Utf8Bom.CopyTo(result, 0);
        bodyBytes.CopyTo(result, Utf8Bom.Length);
        return result;
    }

    private static string StripManagedSection(string text) =>
        ApiHubMcpToml.RemoveManagedBlock(text, CodexBeginMarker, CodexEndMarker);

    private static void RejectDuplicateExternalTomlServers(string outsideToml, IReadOnlyList<HubMcpServer> servers) =>
        ApiHubMcpToml.RejectCollisions(outsideToml, servers.Select(server => server.Name));

    private static string CombineTomlSections(string outside, string managed)
    {
        if (managed.Length == 0) return outside;
        if (outside.Length == 0) return managed;
        var newline = managed.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return outside + (outside.EndsWith(newline + newline, StringComparison.Ordinal) ? "" : outside.EndsWith('\n') ? newline : newline + newline) + managed;
    }

    private static string FormatTomlKey(string key) =>
        key.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')
            ? key
            : QuoteToml(key);

    private static string QuoteToml(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < ' ' || character == '\u007f')
                        builder.Append("\\u").Append(((int)character).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    private string ReplaceTarget(string targetPath, byte[]? bytes, string expectedHash)
    {
        ValidatePaths(targetPath);
        var current = ReadTargetBytes(targetPath);
        try { if (Hash(current) != expectedHash) throw new InvalidDataException("目标文件在替换前发生变化。"); }
        finally { Clear(current); }

        if (bytes is null)
        {
            if (File.Exists(targetPath))
            {
                using var deleting = OpenExistingForDelete(targetPath) ?? throw new InvalidDataException("待删除的目标文件已消失。");
                DeleteByHandle(deleting.SafeFileHandle);
            }
            return "";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        ValidatePaths(targetPath);
        var temp = targetPath + ".agent-launcher-" + Guid.NewGuid().ToString("N") + ".tmp";
        ValidatePaths(targetPath, temp);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            ValidatePaths(targetPath, temp);
            current = ReadTargetBytes(targetPath);
            try { if (Hash(current) != expectedHash) throw new InvalidDataException("目标文件在原子替换前发生变化。"); }
            finally { Clear(current); }

            if (File.Exists(targetPath)) File.Replace(temp, targetPath, null);
            else File.Move(temp, targetPath);

            using var published = OpenExistingForRead(targetPath) ?? throw new InvalidDataException("无法读取已发布的目标文件身份。");
            return Identity(published);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private Evidence? ReadEvidence(string targetPath, string targetKind)
    {
        var path = GetEvidencePath(targetPath);
        var bytes = ReadBounded(path, MaximumEvidenceBytes);
        if (bytes is null) return null;
        try
        {
            var envelope = Deserialize<Envelope>(bytes);
            if (envelope.SchemaVersion != 1 || envelope.TargetPath != targetPath
                || envelope.ProtectedPayload is not { Length: > 0 })
                throw new InvalidDataException();
            var encrypted = Convert.FromBase64String(envelope.ProtectedPayload);
            byte[]? plain = null;
            try
            {
                plain = Transform(encrypted, decrypt: true);
                var record = Deserialize<Evidence>(plain);
                if (record.TargetKind != targetKind || record.TargetPath != targetPath
                    || record.State is not ("Prepared" or "Applied" or "Restoring" or "Restored")
                    || record.Baseline?.Length > MaximumTargetBytes
                    || record.BaselineHash != Hash(record.Baseline)
                    || !ValidHash(record.BeforeHash) || !ValidHash(record.AfterHash) || record.AfterHash == "missing"
                    || record.RestoreFrom is null || record.TargetFileIdentity is null
                    || (record.State is "Restoring" or "Restored" && !ValidHash(record.RestoreFrom)))
                {
                    Clear(record.Baseline);
                    throw new InvalidDataException();
                }
                return record;
            }
            finally { Clear(encrypted); Clear(plain); }
        }
        finally { Clear(bytes); }
    }

    private void WriteEvidence(Evidence evidence)
    {
        var path = GetEvidencePath(evidence.TargetPath);
        ValidatePaths(evidence.TargetPath);
        Directory.CreateDirectory(evidenceRoot);
        ValidatePaths(evidence.TargetPath);
        var plain = JsonSerializer.SerializeToUtf8Bytes(evidence, Store.Json);
        byte[]? encrypted = null;
        try
        {
            encrypted = Transform(plain, decrypt: false);
            var envelope = new Envelope
            {
                SchemaVersion = 1,
                TargetPath = evidence.TargetPath,
                ProtectedPayload = Convert.ToBase64String(encrypted)
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Store.Json);
            if (bytes.Length > MaximumEvidenceBytes) throw new InvalidDataException();
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                ValidatePaths(evidence.TargetPath);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { Clear(bytes); if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { Clear(plain); Clear(encrypted); }
    }

    private byte[]? ReadTargetBytes(string targetPath) => ReadBounded(targetPath, MaximumTargetBytes);

    private static byte[]? ReadBounded(string path, int maximum)
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(path)) throw new InvalidDataException();
            return null;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximum) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private string EvidenceFingerprint(string targetPath)
    {
        var bytes = ReadBounded(GetEvidencePath(targetPath), MaximumEvidenceBytes);
        try { return Hash(bytes); }
        finally { Clear(bytes); }
    }

    private string GetEvidencePath(string targetPath) =>
        Path.Combine(evidenceRoot, "mcp-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())) + ".json");

    private void ValidatePaths(string targetPath, string? tempPath = null)
    {
        var paths = new List<string> { targetPath, evidenceRoot, GetEvidencePath(targetPath) };
        if (tempPath is not null) paths.Add(tempPath);
        foreach (var path in paths)
        {
            for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("检测到重解析点/符号链接，已拒绝 MCP 配置操作。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
    }

    private static T Deserialize<T>(byte[] bytes) where T : class
    {
        using var document = JsonDocument.Parse(bytes, DocumentOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        RejectDuplicateProperties(document.RootElement);
        return document.RootElement.Deserialize<T>(Store.Json) ?? throw new InvalidDataException();
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
        }
    }

    private static T WithLock<T>(string targetPath, Func<T> action)
    {
        using var mutex = new Mutex(false, @"Local\AgentLauncher-mcp-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())));
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException();
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (IsExpected(error))
        {
            throw new InvalidDataException("MCP 配置操作无法安全完成：文件、预览或恢复证据已变化。请检查状态后重试，原文件已保留。", error);
        }
    }

    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or CryptographicException or ArgumentException or FormatException or InvalidOperationException or Win32Exception;

    private string RequireClaudeTarget() => claudeTargetPath ?? throw new InvalidDataException("未配置 Claude MCP 目标路径。");
    private string RequireCodexTarget() => codexTargetPath ?? throw new InvalidDataException("未配置 Codex MCP 目标路径。");

    internal static string Hash(byte[]? bytes) => bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidHash(string? hash) => hash == "missing" || hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static void Clear(byte[]? bytes) { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    private static HubMcpStatus Status(string state, string message, bool canRestore) => new(state, message, canRestore);
    private static bool IsSameOrChild(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase)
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
            if (error is 2 or 3) return null;
            throw new Win32Exception(error);
        }
        try
        {
            _ = Identity(handle);
            return new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    private static string Identity(FileStream stream) => Identity(stream.SafeFileHandle);
    private static string Identity(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & (0x10U | 0x40U | 0x400U)) != 0 || info.NumberOfLinks != 1 || (info.FileIndexHigh | info.FileIndexLow) == 0)
            throw new InvalidDataException("MCP 配置文件类型或身份无效。");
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
        if (input.Length is 0 or > envelopeLimit) throw new InvalidDataException();
        var source = new Blob { Size = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.McpSettingsBackup.v1");
        var entropy = new Blob { Size = entropyBytes.Length, Data = Marshal.AllocHGlobal(entropyBytes.Length) };
        var output = new Blob();
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length);
            Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);
            var valid = decrypt
                ? CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptProtectData(ref source, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!valid || output.Size is <= 0 or > envelopeLimit) throw new CryptographicException();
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

    private sealed class Envelope
    {
        [JsonRequired] public int SchemaVersion { get; set; }
        [JsonRequired] public string TargetPath { get; set; } = "";
        [JsonRequired] public string ProtectedPayload { get; set; } = "";
    }

    private sealed class Evidence
    {
        [JsonRequired] public string TargetKind { get; set; } = "";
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
