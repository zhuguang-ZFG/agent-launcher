using System.Diagnostics;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ContextCapsuleService
{
    private const long MaxHardwarePinoutFileBytes = 1024L * 1024L;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ReadLogFile(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists || file.Length > 1024 * 1024) throw new InvalidDataException("日志文件不存在或超过 1 MiB，请先截取需要的部分。");
        return SensitiveTextRedactor.Redact(File.ReadAllText(file.FullName, Encoding.UTF8)).RedactedText;
    }

    public static ContextCapsuleResult BuildCapsule(ContextCapsuleRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "MaxBytes 必须大于 0。");

        var sb = new StringBuilder();
        var includedSections = new List<string>();

        sb.AppendLine("# Project Context Capsule");

        if (!string.IsNullOrWhiteSpace(request.ProjectDirectory))
        {
            var redactedDir = SensitiveTextRedactor.Redact(request.ProjectDirectory.Trim()).RedactedText;
            sb.AppendLine($"- Project Directory: `{redactedDir}`");
        }

        if (request.IncludeGitSummary && !string.IsNullOrWhiteSpace(request.ProjectDirectory))
        {
            var summary = ReadGitSummary(request.ProjectDirectory);
            if (summary.IsGitRepo)
            {
                includedSections.Add("GitSummary");
                sb.AppendLine();
                sb.AppendLine("## Git Summary");
                sb.AppendLine($"- Branch: `{summary.CurrentBranch}`");
                sb.AppendLine($"- Changed Files: {summary.ChangedFileCount}");

                if (!string.IsNullOrWhiteSpace(summary.DiffStatSummary))
                {
                    sb.AppendLine();
                    sb.AppendLine("### Diff Stat");
                    sb.AppendLine("```text");
                    sb.AppendLine(summary.DiffStatSummary.Trim());
                    sb.AppendLine("```");
                }

                if (summary.Worktrees.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("### Worktrees");
                    foreach (var wt in summary.Worktrees)
                    {
                        var wtPath = SensitiveTextRedactor.Redact(wt.WorktreePath).RedactedText;
                        var mainTag = wt.IsMain ? " [main]" : "";
                        sb.AppendLine($"- `{wt.BranchName}` -> `{wtPath}`{mainTag}");
                    }
                }
            }
        }

        var pinoutMarkdown = ResolveHardwarePinoutMarkdown(request);
        if (!string.IsNullOrWhiteSpace(pinoutMarkdown))
        {
            includedSections.Add("HardwarePinout");
            sb.AppendLine();
            sb.AppendLine("## Hardware Pinout");
            sb.AppendLine(pinoutMarkdown.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.SerialOrBuildLog))
        {
            var redactedLog = SensitiveTextRedactor.Redact(request.SerialOrBuildLog.Trim()).RedactedText;
            includedSections.Add("SerialOrBuildLog");
            sb.AppendLine();
            sb.AppendLine("## Serial / Build Log");
            sb.AppendLine("```text");
            sb.AppendLine(redactedLog);
            sb.AppendLine("```");
        }

        var markdown = sb.ToString().TrimEnd();
        return EnforceMaxBytes(markdown, request.MaxBytes, includedSections);
    }

    public static string BuildReviewerHandoffPrompt(AgentRelayHandoffRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var builderId = string.IsNullOrWhiteSpace(request.BuilderAgentId) ? "(未指定)" : request.BuilderAgentId.Trim();
        var reviewerId = string.IsNullOrWhiteSpace(request.ReviewerAgentId) ? "(未指定)" : request.ReviewerAgentId.Trim();
        var worktreePath = string.IsNullOrWhiteSpace(request.WorktreePath) ? "(未指定)" : request.WorktreePath.Trim();
        var branchName = string.IsNullOrWhiteSpace(request.BranchName) ? "(未指定)" : request.BranchName.Trim();

        var builderSummary = string.IsNullOrWhiteSpace(request.BuilderSummary)
            ? "（无）"
            : SensitiveTextRedactor.Redact(request.BuilderSummary.Trim()).RedactedText;
        var diffSummary = string.IsNullOrWhiteSpace(request.DiffSummary)
            ? "（无）"
            : SensitiveTextRedactor.Redact(request.DiffSummary.Trim()).RedactedText;
        var testOutput = string.IsNullOrWhiteSpace(request.TestOutput)
            ? "（无）"
            : SensitiveTextRedactor.Redact(request.TestOutput.Trim()).RedactedText;

        var sb = new StringBuilder();
        sb.AppendLine("# 只读代码审查交接任务（Builder -> Reviewer Relay）");
        sb.AppendLine();
        sb.AppendLine($"你是代码审查 Agent（`{reviewerId}`），请对构建 Agent（`{builderId}`）在隔离工作区中完成的变更进行**只读审查**。");
        sb.AppendLine();
        sb.AppendLine("## 严格只读约束");
        sb.AppendLine("- 仅允许在下方指定的隔离 Worktree 中检查文件、Git Diff 与测试输出。");
        sb.AppendLine("- **严禁修改、创建或删除任何文件**，也不要执行会改变工作区或仓库状态的写操作命令。");
        sb.AppendLine();
        sb.AppendLine("## 隔离工作区信息");
        sb.AppendLine($"- Worktree 路径：`{worktreePath}`");
        sb.AppendLine($"- 分支名称：`{branchName}`");
        sb.AppendLine();
        sb.AppendLine("## 构建摘要（Builder Summary）");
        sb.AppendLine(builderSummary);
        sb.AppendLine();
        sb.AppendLine("## 变更摘要（Diff Summary）");
        sb.AppendLine("```diff");
        sb.AppendLine(diffSummary);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 测试输出（Test Output）");
        sb.AppendLine("```text");
        sb.AppendLine(testOutput);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 审查要求");
        sb.AppendLine("1. 核对实现逻辑、边界条件、错误处理与潜在回归风险。");
        sb.AppendLine("2. 检查测试输出是否充分覆盖本次改动。");
        sb.AppendLine("3. 给出明确的审查结论（通过 / 需修改）以及按严重程度排列的问题清单。");

        return sb.ToString().TrimEnd();
    }

    private sealed record GitSummaryInfo(bool IsGitRepo, string CurrentBranch, int ChangedFileCount, string? DiffStatSummary, IReadOnlyList<GitWorktreeInfo> Worktrees);
    private sealed record GitWorktreeInfo(string WorktreePath, string BranchName, bool IsMain);

    private static GitSummaryInfo ReadGitSummary(string directory)
    {
        try
        {
            var dir = Path.GetFullPath(directory);
            if (!Directory.Exists(dir) || RunGit(dir, "rev-parse --is-inside-work-tree") is null)
                return new(false, "", 0, null, []);

            var branch = RunGit(dir, "rev-parse --abbrev-ref HEAD")?.Trim() ?? "";
            var changed = RunGit(dir, "status --porcelain")?.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length ?? 0;
            var diffStat = RunGit(dir, "diff --stat")?.Trim();
            var worktrees = new List<GitWorktreeInfo>();
            var porcelain = RunGit(dir, "worktree list --porcelain");
            if (!string.IsNullOrEmpty(porcelain))
            {
                string? worktreePath = null, branchName = null;
                foreach (var line in porcelain.Split('\n').Select(l => l.TrimEnd('\r')))
                {
                    if (line.StartsWith("worktree ", StringComparison.Ordinal)) { Flush(); worktreePath = line["worktree ".Length..]; }
                    else if (line.StartsWith("branch refs/heads/", StringComparison.Ordinal)) branchName = line["branch refs/heads/".Length..];
                    else if (line.Length == 0) Flush();
                }
                Flush();
                void Flush()
                {
                    if (worktreePath is null) return;
                    worktrees.Add(new(worktreePath, branchName ?? "(detached)", worktrees.Count == 0));
                    worktreePath = null; branchName = null;
                }
            }
            return new(true, branch, changed, string.IsNullOrEmpty(diffStat) ? null : diffStat, worktrees);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(false, "", 0, null, []);
        }
    }

    private static string? RunGit(string workingDirectory, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (process is null) return null;
        var stdout = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(5000))
        {
            try { process.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return null;
        }
        return process.ExitCode == 0 ? stdout : null;
    }

    private static string? ResolveHardwarePinoutMarkdown(ContextCapsuleRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.HardwarePinoutMarkdown))
            return request.HardwarePinoutMarkdown;

        if (string.IsNullOrWhiteSpace(request.ProjectDirectory) || request.ProjectDirectory.Contains('\0'))
            return null;

        string fullDirectory;
        try
        {
            fullDirectory = Path.GetFullPath(request.ProjectDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!Directory.Exists(fullDirectory) || IsReparsePoint(fullDirectory))
            return null;

        var pinoutPath = Path.GetFullPath(Path.Combine(fullDirectory, "hardware-pinout.md"));
        var parentDir = Path.GetDirectoryName(pinoutPath);
        if (string.IsNullOrEmpty(parentDir) ||
            !string.Equals(
                parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                fullDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!File.Exists(pinoutPath) || IsReparsePoint(pinoutPath))
            return null;

        var info = new FileInfo(pinoutPath);
        if (info.Length <= 0 || info.Length > MaxHardwarePinoutFileBytes)
            return null;

        return File.ReadAllText(pinoutPath, Encoding.UTF8);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static ContextCapsuleResult EnforceMaxBytes(string markdown, int maxBytes, IReadOnlyList<string> includedSections)
    {
        var fullByteCount = Utf8NoBom.GetByteCount(markdown);
        if (fullByteCount <= maxBytes)
            return new ContextCapsuleResult(markdown, fullByteCount, false, includedSections);

        var note = $"\n\n...[truncated to {maxBytes} bytes]";
        var noteBytes = Utf8NoBom.GetByteCount(note);

        if (maxBytes <= noteBytes)
        {
            var rawPrefix = SliceUtf8Prefix(markdown, maxBytes);
            return new ContextCapsuleResult(rawPrefix, Utf8NoBom.GetByteCount(rawPrefix), true, includedSections);
        }

        var budget = maxBytes - noteBytes;
        var prefix = SliceUtf8Prefix(markdown, budget).TrimEnd();
        var truncated = prefix + note;
        var finalBytes = Utf8NoBom.GetByteCount(truncated);
        return new ContextCapsuleResult(truncated, finalBytes, true, includedSections);
    }

    private static string SliceUtf8Prefix(string text, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(text))
            return "";

        var length = 0;
        var bytesUsed = 0;

        while (length < text.Length)
        {
            var step = char.IsHighSurrogate(text[length]) && length + 1 < text.Length && char.IsLowSurrogate(text[length + 1])
                ? 2
                : 1;
            var charBytes = Utf8NoBom.GetByteCount(text.AsSpan(length, step));
            if (bytesUsed + charBytes > maxBytes)
                break;

            bytesUsed += charBytes;
            length += step;
        }

        return text[..length];
    }
}
