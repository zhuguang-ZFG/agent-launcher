using System.ComponentModel;
using System.IO;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

/// <summary>单文件只读 diff；Ok=false 时 Text 为空且 Error 给出可读原因。未跟踪文件 Ok=true 并给出提示文本。</summary>
internal sealed record LocalFileDiff(bool Ok, string Text, string Error)
{
    public static LocalFileDiff Fail(string error) => new(false, "", error);
}

// 本机只读 Git 改动核对。原 WorkspaceInsights 服务随远程/同步功能退场删除，这里只保留本机只读部分。
internal static class LocalWorkspaceChanges
{
    private const int TimeoutSeconds = 10;
    public const int MaxDiffLines = 400;
    // 与退场的 ReviewGit 一致：关闭路径转义与分页器，只读核对不带交互。
    private static readonly string[] GitConfig = ["-c", "core.quotepath=false", "-c", "core.pager=cat", "-c", "core.fsmonitor=false"];

    /// <summary>读取目录的分支与改动条目（porcelain v1 原始行，含 ## 分支行解析）。只读，不修改任何内容。</summary>
    public static WorkspaceChangeList ReadChanges(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return WorkspaceChangeList.Fail("工作目录为空，请先选择项目或为此项指定工作目录。");
        string root;
        try { root = Path.GetFullPath(directory); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return WorkspaceChangeList.Fail("工作目录路径无效。"); }
        if (!Directory.Exists(root)) return WorkspaceChangeList.Fail("工作目录不存在或尚未创建：" + root);
        var git = Commands.FindExe("git.exe");
        if (git is null || !File.Exists(git)) return WorkspaceChangeList.Fail("未找到 Git，无法查看工作区改动。");
        ProbeResult capture;
        try { capture = Probe(git, root, ["status", "--porcelain=v1", "-b"], CancellationToken.None); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or ArgumentException) { return WorkspaceChangeList.Fail("无法运行 Git：" + e.Message); }
        if (capture.TimedOut) return WorkspaceChangeList.Fail($"Git 状态读取超时（{TimeoutSeconds} 秒），已终止；请稍后重试。");
        if (capture.Truncated) return WorkspaceChangeList.Fail("改动列表超出读取边界，已停止；请直接在终端运行 git status 查看。");
        var text = capture.Output.Replace("\r\n", "\n");
        if (capture.ExitCode != 0)
        {
            var error = Clean(capture.Error);
            return WorkspaceChangeList.Fail(error.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) ? "该目录不是 Git 仓库，无法查看改动。" : "读取工作区改动失败：" + error);
        }
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var hasBranch = lines.Length > 0 && lines[0].StartsWith("## ", StringComparison.Ordinal);
        var branch = hasBranch ? lines[0][3..] : "未知分支";
        return new(true, branch, hasBranch ? lines[1..] : lines, "");
    }

    /// <summary>单文件只读 diff：git diff -- &lt;file&gt;（10s 有界）。未跟踪文件返回提示；仅暂存的改动回退 git diff --cached；
    /// 超过 MaxDiffLines 行截断并提示。绝不写入。</summary>
    public static async Task<LocalFileDiff> ReadDiffAsync(string directory, string file, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(directory)) return LocalFileDiff.Fail("工作目录为空，请先选择项目或为此项指定工作目录。");
        if (string.IsNullOrWhiteSpace(file)) return LocalFileDiff.Fail("文件路径为空，无法查看 diff。");
        string root;
        try { root = Path.GetFullPath(directory); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return LocalFileDiff.Fail("工作目录路径无效。"); }
        if (!Directory.Exists(root)) return LocalFileDiff.Fail("工作目录不存在或尚未创建：" + root);
        var git = Commands.FindExe("git.exe");
        if (git is null || !File.Exists(git)) return LocalFileDiff.Fail("未找到 Git，无法查看文件 diff。");
        // Porcelain v1 reports paths relative to the worktree root, including entries outside the pane's subdirectory.
        var top = await AgentProbe.RunAsync(Git(git, ["rev-parse", "--show-toplevel"]), root, TimeSpan.FromSeconds(TimeoutSeconds), 64 * 1024, cancellation);
        if (top.TimedOut || top.Truncated || top.ExitCode != 0) return LocalFileDiff.Fail("无法读取 Git 工作区根目录：" + Clean(top.Error));
        root = top.Output.TrimEnd('\r', '\n');
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) return LocalFileDiff.Fail("Git 工作区根目录不存在或无法访问。");
        // 先核对该文件的状态行：未跟踪文件没有 diff；X 位非空说明改动已暂存，工作区 diff 为空时回退 --cached。
        var status = await AgentProbe.RunAsync(Git(git, ["status", "--porcelain=v1", "--", file]), root, TimeSpan.FromSeconds(TimeoutSeconds), 64 * 1024, cancellation);
        if (status.TimedOut) return LocalFileDiff.Fail($"Git 状态读取超时（{TimeoutSeconds} 秒），已终止；请稍后重试。");
        if (status.ExitCode != 0) return LocalFileDiff.Fail("读取文件状态失败：" + Clean(status.Error));
        var line = status.Output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (line.StartsWith("?? ", StringComparison.Ordinal)) return new(true, "未跟踪，无 diff（新文件尚未纳入 Git；git diff 只覆盖已跟踪文件）。", "");
        var (text, diffError) = await CaptureDiffAsync(git, root, file, cancellation);
        if (text is null) return LocalFileDiff.Fail(diffError);
        if (text.Length == 0 && line.Length >= 2 && line[0] is not (' ' or '?'))
        {
            var (cachedText, cachedError) = await CaptureDiffAsync(git, root, file, cancellation, cached: true);
            if (cachedText is null) return LocalFileDiff.Fail(cachedError);
            text = cachedText;
        }
        if (text.Trim().Length == 0) return new(true, "该文件没有可显示的 diff（内容未变化或改动已提交）。", "");
        var (bounded, truncated) = TruncateLines(text, MaxDiffLines);
        return new(true, bounded + (truncated ? $"\n…（单文件 diff 超过 {MaxDiffLines} 行已截断，请在终端运行 git diff -- {file} 查看完整内容）" : ""), "");
    }

    // Text=null 表示失败（Error 给出可读原因）；Text="" 表示无 diff。只读，超时杀进程树由 AgentProbe 的 Job 保证。
    private static async Task<(string? Text, string Error)> CaptureDiffAsync(string git, string root, string file, CancellationToken cancellation, bool cached = false)
    {
        string[] args = cached ? ["diff", "--cached", "--", file] : ["diff", "--", file];
        var capture = await AgentProbe.RunAsync(Git(git, args), root, TimeSpan.FromSeconds(TimeoutSeconds), 1024 * 1024, cancellation);
        if (capture.TimedOut) return (null, $"Git diff 读取超时（{TimeoutSeconds} 秒），已终止；请稍后重试。");
        if (capture.Truncated) return (null, "diff 超出读取边界，已停止；请直接在终端运行 git diff 查看。");
        if (capture.ExitCode != 0) return (null, "读取 diff 失败：" + Clean(capture.Error));
        return (capture.Output.Replace("\r\n", "\n"), "");
    }

    /// <summary>行数截断（纯函数）：最多保留 maxLines 行内容（末尾换行不计行），并报告是否发生截断。</summary>
    public static (string Text, bool Truncated) TruncateLines(string text, int maxLines)
    {
        if (maxLines < 0) throw new ArgumentOutOfRangeException(nameof(maxLines), "行数上限不能为负。");
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var count = lines.Length; if (count > 0 && lines[^1].Length == 0) count--;
        if (count <= maxLines) return (text, false);
        return (string.Join("\n", lines.Take(maxLines)), true);
    }

    /// <summary>porcelain v1 行取文件路径：XY&lt;空格&gt;路径；重命名/复制取 " -&gt; " 之后的新路径；去掉外层引号。</summary>
    public static string ChangePath(string line)
    {
        if (line.Length < 4) return "";
        var path = line[3..];
        var arrow = path.IndexOf(" -> ", StringComparison.Ordinal);
        if (arrow >= 0) path = path[(arrow + 4)..];
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        return path;
    }

    private static CommandSpec Git(string git, IReadOnlyList<string> args) => new(git, [.. GitConfig, .. args], "exe");

    private static ProbeResult Probe(string git, string cwd, IReadOnlyList<string> args, CancellationToken ct) =>
        AgentProbe.RunAsync(Git(git, args), cwd, TimeSpan.FromSeconds(TimeoutSeconds), 1024 * 1024, ct).GetAwaiter().GetResult();

    private static string Clean(string error) => error.Replace("\r", " ").Replace("\n", " ").Trim();
}
