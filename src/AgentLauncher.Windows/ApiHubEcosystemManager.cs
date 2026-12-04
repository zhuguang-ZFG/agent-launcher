using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Core;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

public sealed class HubPromptPreview : IDisposable
{
    private readonly object sync = new();
    private readonly Guid owner;
    private byte[]? candidate;
    internal string TargetPath { get; }
    internal string BeforeHash { get; }
    internal string EvidenceFingerprint { get; }
    internal string CandidateHash { get; }
    public string TargetClient { get; }
    public string ConfigPath => TargetPath;
    public string Summary { get; }

    internal HubPromptPreview(Guid owner, string targetClient, string targetPath, string beforeHash, string evidenceFingerprint, byte[] candidate, string summary)
    {
        this.owner = owner;
        TargetClient = targetClient;
        TargetPath = targetPath;
        BeforeHash = beforeHash;
        EvidenceFingerprint = evidenceFingerprint;
        this.candidate = candidate;
        CandidateHash = ApiHubEcosystemManager.Hash(candidate);
        Summary = summary;
    }

    internal byte[] TakeCandidate(Guid expectedOwner)
    {
        lock (sync)
        {
            if (owner != expectedOwner || candidate is null)
                throw new InvalidDataException("提示词配置预览已取消、使用或失效。");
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

public sealed record HubPromptStatus(string State, string Message, bool CanRestore);

/// <summary>
/// Manages the CCS Configuration Ecosystem:
/// - Prompts (CLAUDE.md / AGENTS.md) with marker-bounded injection, per-target mutex, reparse checks, and DPAPI backup/restore.
/// - Skills (list and safe copy between Claude and Codex skills directories).
/// - Read-only Sessions index (metadata-only enumeration of .jsonl files).
/// </summary>
public sealed class ApiHubEcosystemManager
{
    private const int MaximumTargetBytes = 1024 * 1024;
    private const int MaximumEvidenceBytes = 4 * MaximumTargetBytes;
    private const long MaximumSkillCopyBytes = 10L * 1024 * 1024;
    private const int MaximumSkillCopyFiles = 1000;
    private const int MaximumSessionItems = 500;
    private const int MaximumEnumeratedSessionFiles = 2000;
    private const string PromptBeginMarker = "<!-- BEGIN AGENT-LAUNCHER PROMPT -->";
    private const string PromptEndMarker = "<!-- END AGENT-LAUNCHER PROMPT -->";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32 };
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly string evidenceRoot;
    private readonly string? claudePromptPath;
    private readonly string? codexPromptPath;
    private readonly Guid owner = Guid.NewGuid();

    public ApiHubEcosystemManager(string evidenceRoot, string? claudeDir = null, string? codexHome = null)
    {
        if (!Path.IsPathFullyQualified(evidenceRoot))
            throw new InvalidDataException("请明确选择提示词管理记录目录的绝对路径。");
        this.evidenceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceRoot));

        if (claudeDir is not null)
        {
            if (!Path.IsPathFullyQualified(claudeDir))
                throw new InvalidDataException("请明确选择 Claude 配置目录的绝对路径。");
            var fullClaudeDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(claudeDir));
            if (IsSameOrChild(this.evidenceRoot, fullClaudeDir) || IsSameOrChild(fullClaudeDir, this.evidenceRoot))
                throw new InvalidDataException("提示词管理记录目录不能与 Claude 配置目录重叠。");
            claudePromptPath = Path.Combine(fullClaudeDir, "CLAUDE.md");
        }

        if (codexHome is not null)
        {
            if (!Path.IsPathFullyQualified(codexHome))
                throw new InvalidDataException("请明确选择 CODEX_HOME 的绝对路径。");
            var fullCodexHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
            if (IsSameOrChild(this.evidenceRoot, fullCodexHome) || IsSameOrChild(fullCodexHome, this.evidenceRoot))
                throw new InvalidDataException("提示词管理记录目录必须存放在 CODEX_HOME 之外。");
            codexPromptPath = Path.Combine(fullCodexHome, "AGENTS.md");
        }

        if (claudePromptPath is null && codexPromptPath is null)
            throw new InvalidDataException("至少需要指定 Claude 配置目录或 CODEX_HOME 之一。");
    }

    public HubPromptPreview PreviewPromptApply(string targetClient, HubPromptTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return PreviewPromptApply(targetClient, [template]);
    }

    public HubPromptPreview PreviewPromptApply(string targetClient, IEnumerable<HubPromptTemplate> templates) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(templates);
        var normalizedClient = NormalizePromptClient(targetClient);
        var targetPath = RequirePromptTarget(normalizedClient);
        var list = ValidateTemplates(templates);

        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, normalizedClient);
            var current = ReadTargetBytes(targetPath);
            try
            {
                var currentHash = Hash(current);
                RequireApplicable(evidence, currentHash);

                var filtered = list
                    .Where(t => t.Enabled && (normalizedClient == "claude" ? t.SyncClaude : t.SyncCodex))
                    .ToList();
                var candidate = BuildPromptCandidate(current, filtered);
                if (candidate.Length > MaximumTargetBytes)
                {
                    CryptographicOperations.ZeroMemory(candidate);
                    throw new InvalidDataException("提示词配置文件超过大小限制。");
                }

                var summary = $"将同步 {filtered.Count} 个提示词模板到 {Path.GetFileName(targetPath)}（仅管理 {PromptBeginMarker} 区块，保留原有 Markdown 内容、BOM 与换行风格）。";
                return new HubPromptPreview(owner, normalizedClient, targetPath, currentHash, EvidenceFingerprint(targetPath), candidate, summary);
            }
            finally { Clear(current); }
        });
    });

    public void ApplyPrompt(HubPromptPreview preview) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(preview);
        var candidate = preview.TakeCandidate(owner);
        try
        {
            return WithLock(preview.TargetPath, () =>
            {
                var targetPath = preview.TargetPath;
                ValidatePaths(targetPath);
                var latest = ReadEvidence(targetPath, preview.TargetClient);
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
                        TargetClient = preview.TargetClient,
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
                        var newIdentity = ReplaceTarget(targetPath, candidate, currentHash);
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

    public HubPromptStatus InspectPrompt(string targetClient)
    {
        try
        {
            var normalizedClient = NormalizePromptClient(targetClient);
            var targetPath = RequirePromptTarget(normalizedClient);
            return WithLock(targetPath, () =>
            {
                ValidatePaths(targetPath);
                var evidence = ReadEvidence(targetPath, normalizedClient);
                var current = ReadTargetBytes(targetPath);
                try
                {
                    if (evidence is null)
                        return new HubPromptStatus("None", "尚未应用提示词配置。", false);
                    if (evidence.State == "Restored")
                        return new HubPromptStatus("Restored", "已恢复第一次接管前的提示词文件。", false);
                    var currentHash = Hash(current);
                    var identityMatches = CheckIdentityIfRequired(targetPath, evidence, current is not null);
                    var canRestore = identityMatches && CanRestore(evidence, currentHash);
                    return new HubPromptStatus(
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
            return new HubPromptStatus("Blocked", "提示词文件或加密恢复记录无法安全核对；原文件保留。", false);
        }
    }

    public void RestorePrompt(string targetClient) => Guard(() =>
    {
        var normalizedClient = NormalizePromptClient(targetClient);
        var targetPath = RequirePromptTarget(normalizedClient);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, normalizedClient) ?? throw new InvalidDataException("缺少提示词配置的管理证据。");
            var current = ReadTargetBytes(targetPath);
            try
            {
                var currentHash = Hash(current);
                if (!CheckIdentityIfRequired(targetPath, evidence, current is not null) || !CanRestore(evidence, currentHash))
                    throw new InvalidDataException("目标文件已被外部修改或恢复证据不匹配，停止恢复。");

                evidence.RestoreFrom = currentHash;
                evidence.State = "Restoring";
                WriteEvidence(evidence);

                if (currentHash != evidence.BaselineHash)
                {
                    var restoredIdentity = ReplaceTarget(targetPath, evidence.Baseline, currentHash);
                    evidence.TargetFileIdentity = restoredIdentity;
                }

                evidence.State = "Restored";
                WriteEvidence(evidence);
                return true;
            }
            finally { Clear(current); }
        });
    });

    public static IReadOnlyList<HubSkillSummary> ListSkills(string? claudeDir, string? codexHome)
    {
        var results = new List<HubSkillSummary>();
        if (!string.IsNullOrWhiteSpace(claudeDir))
            ScanSkillsRoot(claudeDir, "claude", results);
        if (!string.IsNullOrWhiteSpace(codexHome))
            ScanSkillsRoot(codexHome, "codex", results);
        return results
            .OrderBy(s => s.Client, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static HubSkillSummary CopySkill(string sourceSkillDir, string targetSkillsRoot, bool overwrite = false)
    {
        var fullSource = ValidateSafeDirectoryInput(sourceSkillDir, "源技能目录");
        var fullTargetRoot = ValidateSafeDirectoryInput(targetSkillsRoot, "目标技能根目录");

        RejectReparsePointsInAncestors(fullSource);
        RejectReparsePointsInAncestors(fullTargetRoot);

        if (!Directory.Exists(fullSource))
            throw new InvalidDataException("源技能目录不存在。");

        var skillName = Path.GetFileName(fullSource);
        if (string.IsNullOrWhiteSpace(skillName) || skillName is "." or "..")
            throw new InvalidDataException("源技能目录名称无效。");

        var targetSkillDir = Path.GetFullPath(Path.Combine(fullTargetRoot, skillName));
        if (!IsChildPath(targetSkillDir, fullTargetRoot))
            throw new InvalidDataException("目标技能路径越界。");
        if (string.Equals(fullSource, targetSkillDir, StringComparison.OrdinalIgnoreCase)
            || IsSameOrChild(targetSkillDir, fullSource)
            || IsSameOrChild(fullSource, targetSkillDir))
            throw new InvalidDataException("源技能目录与目标技能目录不能重叠。");

        RejectReparsePointsInAncestors(targetSkillDir);

        if (Directory.Exists(targetSkillDir))
        {
            if (!overwrite)
                throw new InvalidDataException($"目标技能目录已存在：{skillName}。");
        }
        else if (File.Exists(targetSkillDir))
        {
            throw new InvalidDataException("目标位置存在同名文件，无法复制技能目录。");
        }

        var files = new List<(string RelativePath, string SourceFile, long Length)>();
        var directories = new List<string>();
        long totalBytes = 0;
        CollectSkillEntries(fullSource, fullSource, directories, files, ref totalBytes, depth: 0);

        Directory.CreateDirectory(fullTargetRoot);
        RejectReparsePointsInAncestors(fullTargetRoot);

        var stagingDir = Path.Combine(fullTargetRoot, ".agent-launcher-skill-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(stagingDir);
            foreach (var relativeDir in directories)
            {
                var destSubDir = Path.GetFullPath(Path.Combine(stagingDir, relativeDir));
                if (!IsChildPath(destSubDir, stagingDir))
                    throw new InvalidDataException("技能子目录路径越界。");
                Directory.CreateDirectory(destSubDir);
            }

            foreach (var (relativePath, sourceFile, _) in files)
            {
                var destFile = Path.GetFullPath(Path.Combine(stagingDir, relativePath));
                if (!IsChildPath(destFile, stagingDir))
                    throw new InvalidDataException("技能文件路径越界。");
                File.Copy(sourceFile, destFile, overwrite: false);
            }

            if (Directory.Exists(targetSkillDir))
            {
                RejectReparsePointsInAncestors(targetSkillDir);
                Directory.Delete(targetSkillDir, recursive: true);
            }

            Directory.Move(stagingDir, targetSkillDir);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); }
                catch { }
            }
        }

        var hasSkillMarkdown = File.Exists(Path.Combine(targetSkillDir, "SKILL.md"));
        var targetClient = InferClientFromSkillsRoot(fullTargetRoot);
        return new HubSkillSummary(skillName, targetClient, targetSkillDir, hasSkillMarkdown, totalBytes);
    }

    /// <summary>
    /// Enumerates .jsonl session files in read-only metadata mode.
    /// Never opens or reads session file contents (zero prompt text or API key exposure).
    /// </summary>
    public static IReadOnlyList<HubSessionSummary> ListRecentSessions(string? claudeDir, string? codexHome, int maxItems = 50)
    {
        if (maxItems is < 1 or > MaximumSessionItems)
            throw new InvalidDataException($"会话索引数量必须在 1 到 {MaximumSessionItems} 之间。");

        var results = new List<HubSessionSummary>();
        if (!string.IsNullOrWhiteSpace(claudeDir))
            EnumerateClientSessions(claudeDir, "projects", "claude", results);
        if (!string.IsNullOrWhiteSpace(codexHome))
            EnumerateClientSessions(codexHome, "sessions", "codex", results);

        return results
            .OrderByDescending(s => s.UpdatedAt)
            .ThenBy(s => s.SessionId, StringComparer.OrdinalIgnoreCase)
            .Take(maxItems)
            .ToArray();
    }

    private static void ScanSkillsRoot(string clientRoot, string clientName, List<HubSkillSummary> results)
    {
        var fullClientRoot = ValidateSafeDirectoryInput(clientRoot, $"{clientName} 配置目录");
        var skillsRoot = Path.Combine(fullClientRoot, "skills");
        if (!Directory.Exists(skillsRoot))
            return;

        RejectReparsePointsInAncestors(skillsRoot);

        foreach (var entry in Directory.EnumerateDirectories(skillsRoot))
        {
            var info = new DirectoryInfo(entry);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            if (info.Name is "." or ".." || info.Name.Contains("..", StringComparison.Ordinal))
                continue;

            try
            {
                var files = new List<(string RelativePath, string SourceFile, long Length)>();
                var directories = new List<string>();
                long totalBytes = 0;
                CollectSkillEntries(info.FullName, info.FullName, directories, files, ref totalBytes, depth: 0);
                var hasSkillMd = File.Exists(Path.Combine(info.FullName, "SKILL.md"));
                results.Add(new HubSkillSummary(info.Name, clientName, info.FullName, hasSkillMd, totalBytes));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Skip inaccessible or unsafe skill subdirectories during listing.
            }
        }
    }

    private static void CollectSkillEntries(
        string rootDir,
        string currentDir,
        List<string> directories,
        List<(string RelativePath, string SourceFile, long Length)> files,
        ref long totalBytes,
        int depth)
    {
        if (depth > 8)
            throw new InvalidDataException("技能目录层级过深。");

        var dirInfo = new DirectoryInfo(currentDir);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("检测到技能目录包含重解析点/符号链接，已拒绝。");

        foreach (var subDir in Directory.EnumerateDirectories(currentDir))
        {
            var subInfo = new DirectoryInfo(subDir);
            if ((subInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("检测到技能子目录包含重解析点/符号链接，已拒绝。");

            var relative = Path.GetRelativePath(rootDir, subInfo.FullName);
            if (HasTraversalSegment(relative))
                throw new InvalidDataException("检测到非法相对路径。");

            directories.Add(relative);
            CollectSkillEntries(rootDir, subInfo.FullName, directories, files, ref totalBytes, depth + 1);
        }

        foreach (var filePath in Directory.EnumerateFiles(currentDir))
        {
            var fileInfo = new FileInfo(filePath);
            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("检测到技能文件包含重解析点/符号链接，已拒绝。");

            if (files.Count >= MaximumSkillCopyFiles)
                throw new InvalidDataException("技能目录包含的文件数量超过限制。");

            var length = fileInfo.Length;
            totalBytes += length;
            if (totalBytes > MaximumSkillCopyBytes)
                throw new InvalidDataException("技能目录总大小超过 10 MB 限制。");

            var relative = Path.GetRelativePath(rootDir, fileInfo.FullName);
            if (HasTraversalSegment(relative))
                throw new InvalidDataException("检测到非法相对路径。");

            files.Add((relative, fileInfo.FullName, length));
        }
    }

    private static void EnumerateClientSessions(string clientRoot, string subFolder, string clientName, List<HubSessionSummary> results)
    {
        if (!Path.IsPathFullyQualified(clientRoot) || HasTraversalSegment(clientRoot))
            throw new InvalidDataException($"{clientName} 配置目录路径无效。");

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientRoot));
        var sessionsRoot = Path.Combine(fullRoot, subFolder);
        if (!Directory.Exists(sessionsRoot))
            return;

        RejectReparsePointsInAncestors(sessionsRoot);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 5
        };

        var visited = 0;
        foreach (var filePath in Directory.EnumerateFiles(sessionsRoot, "*.jsonl", options))
        {
            if (++visited > MaximumEnumeratedSessionFiles)
                break;

            try
            {
                var fileInfo = new FileInfo(filePath);
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var sessionId = Path.GetFileNameWithoutExtension(fileInfo.Name);
                if (string.IsNullOrWhiteSpace(sessionId))
                    continue;

                var dirPath = Path.GetDirectoryName(fileInfo.FullName) ?? sessionsRoot;
                var relativeDir = Path.GetRelativePath(sessionsRoot, dirPath);
                var projectOrTitle = string.IsNullOrWhiteSpace(relativeDir) || relativeDir == "."
                    ? "(default)"
                    : relativeDir.Replace('\\', '/');

                var updatedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
                results.Add(new HubSessionSummary(clientName, sessionId, projectOrTitle, updatedAt, fileInfo.Length));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string ValidateSafeDirectoryInput(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || HasTraversalSegment(path))
            throw new InvalidDataException($"{label}路径无效或包含非法路径遍历。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool HasTraversalSegment(string path)
    {
        var segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment => segment == "..");
    }

    private static void RejectReparsePointsInAncestors(string path)
    {
        for (var current = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("检测到重解析点/符号链接，已拒绝操作。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string InferClientFromSkillsRoot(string fullTargetRoot)
    {
        if (fullTargetRoot.Contains($"{Path.DirectorySeparatorChar}.omp{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            return "omp";
        if (fullTargetRoot.Contains($"{Path.DirectorySeparatorChar}.pi{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            return "pi";
        var parent = Path.GetDirectoryName(fullTargetRoot);
        var parentName = parent is null ? "" : Path.GetFileName(parent);
        if (parentName.Contains("codex", StringComparison.OrdinalIgnoreCase))
            return "codex";
        if (parentName.Contains("claude", StringComparison.OrdinalIgnoreCase))
            return "claude";
        return "codex";
    }

    public static HubSkillSummary CreateSkillTemplate(string targetSkillsRoot, string skillName, string description)
    {
        var fullTargetRoot = ValidateSafeDirectoryInput(targetSkillsRoot, "目标技能根目录");
        RejectReparsePointsInAncestors(fullTargetRoot);
        var trimmedName = skillName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 64
            || trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || trimmedName.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("技能名称无效。");

        var skillDir = Path.GetFullPath(Path.Combine(fullTargetRoot, trimmedName));
        if (!IsChildPath(skillDir, fullTargetRoot))
            throw new InvalidDataException("目标技能路径越界。");
        if (Directory.Exists(skillDir))
            throw new InvalidDataException($"技能目录已存在：{trimmedName}");

        Directory.CreateDirectory(skillDir);
        var desc = string.IsNullOrWhiteSpace(description) ? $"Custom skill {trimmedName}" : description.Trim();
        var content = $"---\nname: {trimmedName}\ndescription: {desc}\n---\n\n# {trimmedName}\n\n{desc}\n";
        var mdPath = Path.Combine(skillDir, "SKILL.md");
        File.WriteAllText(mdPath, content, StrictUtf8);
        return new HubSkillSummary(trimmedName, InferClientFromSkillsRoot(fullTargetRoot), skillDir, true, StrictUtf8.GetByteCount(content));
    }

    private static byte[] BuildPromptCandidate(byte[]? current, IReadOnlyList<HubPromptTemplate> templates)
    {
        var hasBom = false;
        var newline = "\n";
        var existingText = "";

        if (current is not null)
        {
            if (current.Length > MaximumTargetBytes)
                throw new InvalidDataException("提示词配置文件超过大小限制。");
            hasBom = current.AsSpan().StartsWith(Utf8Bom);
            var offset = hasBom ? Utf8Bom.Length : 0;
            try
            {
                existingText = StrictUtf8.GetString(current, offset, current.Length - offset);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("提示词配置文件不是有效的 UTF-8 文本。");
            }
            if (existingText.Contains("\r\n", StringComparison.Ordinal))
                newline = "\r\n";
        }

        var normalizedExisting = existingText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var outside = StripManagedSection(normalizedExisting);

        var managed = new StringBuilder();
        if (templates.Count > 0)
        {
            managed.Append(PromptBeginMarker).Append('\n');
            for (var i = 0; i < templates.Count; i++)
            {
                if (i > 0) managed.Append("\n\n");
                var normalizedContent = templates[i].Content.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\r', '\n');
                managed.Append(normalizedContent);
            }
            managed.Append('\n').Append(PromptEndMarker).Append('\n');
        }

        var combined = CombineMarkdownSections(outside, managed.ToString());
        if (newline == "\r\n")
            combined = combined.Replace("\n", "\r\n", StringComparison.Ordinal);

        var bodyBytes = StrictUtf8.GetBytes(combined);
        if (!hasBom) return bodyBytes;
        var result = new byte[Utf8Bom.Length + bodyBytes.Length];
        Utf8Bom.CopyTo(result, 0);
        bodyBytes.CopyTo(result, Utf8Bom.Length);
        return result;
    }

    private static string StripManagedSection(string normalized)
    {
        var lines = normalized.Split('\n');
        var beginIndex = -1;
        var endIndex = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd('\r');
            if (trimmed == PromptBeginMarker)
            {
                if (beginIndex >= 0) throw new InvalidDataException("提示词文件包含重复的管理标记。");
                beginIndex = i;
            }
            else if (trimmed == PromptEndMarker)
            {
                if (beginIndex < 0 || endIndex >= 0) throw new InvalidDataException("提示词文件的管理标记不成对。");
                endIndex = i;
            }
        }
        if (beginIndex >= 0 && endIndex < 0)
            throw new InvalidDataException("提示词文件的管理标记缺少结束行。");
        if (beginIndex < 0)
            return normalized;

        var kept = new List<string>(lines.Length - (endIndex - beginIndex + 1));
        for (var i = 0; i < lines.Length; i++)
        {
            if (i >= beginIndex && i <= endIndex) continue;
            kept.Add(lines[i]);
        }
        return string.Join('\n', kept);
    }

    private static string CombineMarkdownSections(string outside, string managed)
    {
        if (managed.Length == 0)
            return outside;
        if (string.IsNullOrEmpty(outside))
            return managed;
        var trimmedOutside = outside.TrimEnd('\n');
        if (trimmedOutside.Length == 0)
            return managed;
        return trimmedOutside + "\n\n" + managed;
    }

    private static List<HubPromptTemplate> ValidateTemplates(IEnumerable<HubPromptTemplate> templates)
    {
        var list = templates.ToList();
        if (list.Count > 128 || list.Any(t => t is null))
            throw new InvalidDataException("提示词模板列表无效或超过数量限制。");
        var ids = new HashSet<Guid>();
        foreach (var template in list)
        {
            template.Validate();
            if (!ids.Add(template.Id))
                throw new InvalidDataException("提示词模板标识重复。");
        }
        return list;
    }

    private static string NormalizePromptClient(string targetClient) => targetClient?.Trim().ToLowerInvariant() switch
    {
        "claude" => "claude",
        "codex" => "codex",
        _ => throw new InvalidDataException("不支持的提示词目标客户端，仅支持 claude 或 codex。")
    };

    private string RequirePromptTarget(string normalizedClient) => normalizedClient switch
    {
        "claude" => claudePromptPath ?? throw new InvalidDataException("未配置 Claude 提示词目标目录。"),
        "codex" => codexPromptPath ?? throw new InvalidDataException("未配置 Codex 提示词目标目录。"),
        _ => throw new InvalidDataException("不支持的提示词目标客户端。")
    };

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
        throw new InvalidDataException("存在未完成或外部冲突的提示词管理事务，请先检查或恢复。");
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

    private Evidence? ReadEvidence(string targetPath, string targetClient)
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
                if (record.TargetClient != targetClient || record.TargetPath != targetPath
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
        Path.Combine(evidenceRoot, "prompt-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())) + ".json");

    private void ValidatePaths(string targetPath, string? tempPath = null)
    {
        var paths = new List<string> { targetPath, evidenceRoot, GetEvidencePath(targetPath) };
        if (tempPath is not null) paths.Add(tempPath);
        foreach (var path in paths)
            RejectReparsePointsInAncestors(path);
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
        using var mutex = new Mutex(false, @"Local\AgentLauncher-prompt-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())));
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
            throw new InvalidDataException("提示词配置操作无法安全完成：文件、预览或恢复证据已变化。请检查状态后重试，原文件已保留。", error);
        }
    }

    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or CryptographicException or ArgumentException or FormatException or InvalidOperationException or Win32Exception;

    internal static string Hash(byte[]? bytes) => bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidHash(string? hash) => hash == "missing" || hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static void Clear(byte[]? bytes) { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }

    private static bool IsSameOrChild(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsChildPath(string path, string parent) =>
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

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
            throw new InvalidDataException("提示词文件类型或身份无效。");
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
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.PromptSettingsBackup.v1");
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
        [JsonRequired] public string TargetClient { get; set; } = "";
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
