using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class GitWorkspaceService
{
    private const int DefaultTimeoutSeconds = 15;
    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "target", ".vs", ".vscode", ".idea", "artifacts", "__pycache__", ".venv", "venv"
    };

    public static IReadOnlyList<GitWorktreeEntry> ParseWorktreeListPorcelain(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];

        var entries = new List<GitWorktreeEntry>();
        var normalized = output.Replace("\r\n", "\n");
        var blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        foreach (var block in blocks)
        {
            string? path = null;
            var commit = "";
            var branch = "";
            var detached = false;

            foreach (var rawLine in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    path = line[9..].Trim();
                }
                else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
                {
                    commit = line[5..].Trim();
                }
                else if (line.StartsWith("branch ", StringComparison.Ordinal))
                {
                    var refName = line[7..].Trim();
                    branch = refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName[11..] : refName;
                }
                else if (line == "detached")
                {
                    detached = true;
                }
            }

            if (string.IsNullOrWhiteSpace(path)) continue;
            if (string.IsNullOrEmpty(branch) && detached) branch = "(detached)";
            entries.Add(new GitWorktreeEntry(path, branch, commit, entries.Count == 0));
        }

        return entries;
    }

    public static void ValidateBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            throw new ArgumentException("分支名称不能为空。", nameof(branchName));

        if (branchName.StartsWith('-'))
            throw new ArgumentException("分支名称不能以 '-' 开头，防止参数注入。", nameof(branchName));

        if (branchName.Contains("..", StringComparison.Ordinal) || branchName.Contains("@{", StringComparison.Ordinal))
            throw new ArgumentException("分支名称不能包含 '..' 或 '@{'。", nameof(branchName));

        if (branchName.StartsWith('/') || branchName.EndsWith('/') || branchName.Contains("//", StringComparison.Ordinal))
            throw new ArgumentException("分支名称不能以 '/' 开头或结尾，也不能包含连续 '//'。", nameof(branchName));

        if (branchName.StartsWith('.') || branchName.EndsWith('.') || branchName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("分支名称不能以 '.' 开头或结尾，也不能以 '.lock' 结尾。", nameof(branchName));

        foreach (var ch in branchName)
        {
            if (char.IsControl(ch) || ch is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\')
                throw new ArgumentException($"分支名称包含非法字符 '{ch}'。", nameof(branchName));
        }
    }

    public static IReadOnlyList<GitWorktreeEntry> ListWorktrees(string repoRoot)
    {
        var fullRoot = ValidateExistingDirectory(repoRoot, "仓库目录");
        var result = RunGit(fullRoot, ["-C", fullRoot, "worktree", "list", "--porcelain"]);
        if (result.ExitCode != 0)
            throw new IOException($"无法列出 Git Worktree：{CleanError(result.StdErr)}");

        return ParseWorktreeListPorcelain(result.StdOut);
    }

    public static GitWorktreeEntry CreateIsolatedWorktree(string repoRoot, string branchName, string targetDirectory)
    {
        var fullRoot = ValidateExistingDirectory(repoRoot, "仓库目录");
        ValidateBranchName(branchName);

        if (string.IsNullOrWhiteSpace(targetDirectory) || targetDirectory.Contains('\0'))
            throw new ArgumentException("目标目录路径无效。", nameof(targetDirectory));

        var fullTarget = Path.GetFullPath(targetDirectory);
        var targetRoot = Path.GetPathRoot(fullTarget);
        if (!string.IsNullOrEmpty(targetRoot) && string.Equals(fullTarget.TrimEnd('\\', '/'), targetRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("不能将磁盘根目录作为独立 Worktree 目录。", nameof(targetDirectory));

        if (string.Equals(fullTarget.TrimEnd('\\', '/'), fullRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("独立 Worktree 目录不能与主仓库目录相同。", nameof(targetDirectory));

        if (File.Exists(fullTarget))
            throw new IOException($"目标路径已存在同名文件：{fullTarget}");

        if (Directory.Exists(fullTarget) && Directory.EnumerateFileSystemEntries(fullTarget).Any())
            throw new IOException($"目标目录非空，无法创建独立 Worktree：{fullTarget}");

        var parentDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

        var branchExists = RunGit(fullRoot, ["-C", fullRoot, "show-ref", "--verify", "--quiet", $"refs/heads/{branchName}"]).ExitCode == 0;
        string[] args = branchExists
            ? ["-C", fullRoot, "worktree", "add", "--", fullTarget, branchName]
            : ["-C", fullRoot, "worktree", "add", "-b", branchName, "--", fullTarget];

        var addResult = RunGit(fullRoot, args);
        if (addResult.ExitCode != 0)
            throw new IOException($"创建独立 Worktree 失败：{CleanError(addResult.StdErr)}");

        var worktrees = ListWorktrees(fullRoot);
        var normalizedTarget = NormalizePathForCompare(fullTarget);
        var created = worktrees.FirstOrDefault(w => string.Equals(NormalizePathForCompare(w.WorktreePath), normalizedTarget, StringComparison.OrdinalIgnoreCase));
        return created ?? new GitWorktreeEntry(fullTarget, branchName, "", false);
    }

    public static void RemoveWorktree(string repoRoot, string worktreePath)
    {
        var fullRoot = ValidateExistingDirectory(repoRoot, "仓库目录");
        if (string.IsNullOrWhiteSpace(worktreePath) || worktreePath.Contains('\0'))
            throw new ArgumentException("Worktree 路径无效。", nameof(worktreePath));

        var fullWorktree = Path.GetFullPath(worktreePath);
        var result = RunGit(fullRoot, ["-C", fullRoot, "worktree", "remove", "--", fullWorktree]);
        if (result.ExitCode != 0)
            throw new IOException($"移除 Git Worktree 失败：{CleanError(result.StdErr)}");
    }

    public static GitRepoSummary GetRepoSummary(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitRepoSummary(false, "", 0, "", []);

        string fullRoot;
        try { fullRoot = Path.GetFullPath(repoRoot); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new GitRepoSummary(false, "", 0, "", []);
        }

        var inside = RunGit(fullRoot, ["-C", fullRoot, "rev-parse", "--is-inside-work-tree"]);
        if (inside.ExitCode != 0 || !string.Equals(inside.StdOut.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            return new GitRepoSummary(false, "", 0, "", []);

        var branchResult = RunGit(fullRoot, ["-C", fullRoot, "rev-parse", "--abbrev-ref", "HEAD"]);
        var currentBranch = branchResult.ExitCode == 0 ? branchResult.StdOut.Trim() : "";

        var statusResult = RunGit(fullRoot, ["-C", fullRoot, "status", "--porcelain"]);
        var changedCount = statusResult.ExitCode == 0
            ? statusResult.StdOut.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
            : 0;

        var diffResult = RunGit(fullRoot, ["-C", fullRoot, "diff", "--stat"]);
        var diffStat = diffResult.ExitCode == 0 ? diffResult.StdOut.Trim() : "";

        IReadOnlyList<GitWorktreeEntry> worktrees;
        try { worktrees = ListWorktrees(fullRoot); }
        catch (Exception e) when (e is not OutOfMemoryException) { worktrees = []; }

        return new GitRepoSummary(true, currentBranch, changedCount, diffStat, worktrees);
    }

    public static DetectedTechStack DetectTechStack(string directory)
    {
        var fullRoot = ValidateExistingDirectory(directory, "项目目录");

        var languages = new List<string>();
        var frameworks = new List<string>();
        var buildTools = new List<string>();

        static void AddUnique(List<string> list, string item)
        {
            if (!string.IsNullOrWhiteSpace(item) && !list.Contains(item, StringComparer.OrdinalIgnoreCase))
                list.Add(item);
        }

        var files = CollectShallowFiles(fullRoot, maxDepth: 2);

        var hasDotNet = files.Any(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        if (hasDotNet)
        {
            AddUnique(languages, "C#");
            AddUnique(frameworks, ".NET");
            AddUnique(buildTools, "dotnet CLI / MSBuild");
        }

        var packageJson = files.FirstOrDefault(f => string.Equals(Path.GetFileName(f), "package.json", StringComparison.OrdinalIgnoreCase));
        var hasTsConfig = files.Any(f => string.Equals(Path.GetFileName(f), "tsconfig.json", StringComparison.OrdinalIgnoreCase));
        if (packageJson is not null || hasTsConfig)
        {
            AddUnique(languages, hasTsConfig ? "TypeScript / JavaScript" : "JavaScript");
            if (files.Any(f => string.Equals(Path.GetFileName(f), "pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase)))
                AddUnique(buildTools, "pnpm");
            else if (files.Any(f => string.Equals(Path.GetFileName(f), "yarn.lock", StringComparison.OrdinalIgnoreCase)))
                AddUnique(buildTools, "Yarn");
            else
                AddUnique(buildTools, "npm / Node.js");

            if (packageJson is not null) InspectPackageJson(packageJson, languages, frameworks);
        }

        var hasPyProject = files.Any(f => string.Equals(Path.GetFileName(f), "pyproject.toml", StringComparison.OrdinalIgnoreCase));
        var hasRequirements = files.Any(f => string.Equals(Path.GetFileName(f), "requirements.txt", StringComparison.OrdinalIgnoreCase));
        if (hasPyProject || hasRequirements)
        {
            AddUnique(languages, "Python");
            AddUnique(buildTools, hasPyProject ? "pyproject / pip" : "pip");
        }

        if (files.Any(f => string.Equals(Path.GetFileName(f), "Cargo.toml", StringComparison.OrdinalIgnoreCase)))
        {
            AddUnique(languages, "Rust");
            AddUnique(buildTools, "Cargo");
        }

        if (files.Any(f => string.Equals(Path.GetFileName(f), "CMakeLists.txt", StringComparison.OrdinalIgnoreCase)))
        {
            AddUnique(languages, "C / C++");
            AddUnique(buildTools, "CMake");
        }

        if (files.Any(f => string.Equals(Path.GetFileName(f), "platformio.ini", StringComparison.OrdinalIgnoreCase)))
        {
            AddUnique(languages, "C / C++ (Embedded)");
            AddUnique(frameworks, "PlatformIO");
            AddUnique(buildTools, "PlatformIO CLI");
        }

        if (files.Any(f => f.EndsWith(".kicad_sch", StringComparison.OrdinalIgnoreCase)))
        {
            AddUnique(languages, "硬件原理图 / EDA");
            AddUnique(frameworks, "KiCad");
            AddUnique(buildTools, "KiCad");
        }

        var markdown = BuildSuggestedAgentsMarkdown(Path.GetFileName(fullRoot), languages, frameworks, buildTools);
        return new DetectedTechStack(languages, frameworks, buildTools, markdown);
    }

    private static List<string> CollectShallowFiles(string root, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                    results.Add(file);

                if (depth >= maxDepth) continue;
                foreach (var subDir in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(subDir);
                    if (SkipDirectories.Contains(name)) continue;
                    queue.Enqueue((subDir, depth + 1));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 跳过无权限或瞬态不可访问的子目录
            }
        }

        return results;
    }

    private static void InspectPackageJson(string path, List<string> languages, List<string> frameworks)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 512 * 1024) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var depKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var section in new[] { "dependencies", "devDependencies" })
            {
                if (doc.RootElement.TryGetProperty(section, out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in obj.EnumerateObject()) depKeys.Add(prop.Name);
                }
            }

            if (depKeys.Contains("typescript") && !languages.Any(l => l.Contains("TypeScript", StringComparison.OrdinalIgnoreCase)))
                languages.Insert(0, "TypeScript");
            if (depKeys.Contains("react")) AddUniqueIfMissing(frameworks, "React");
            if (depKeys.Contains("vue")) AddUniqueIfMissing(frameworks, "Vue");
            if (depKeys.Contains("next")) AddUniqueIfMissing(frameworks, "Next.js");
            if (depKeys.Contains("vite")) AddUniqueIfMissing(frameworks, "Vite");
            if (depKeys.Contains("electron")) AddUniqueIfMissing(frameworks, "Electron");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        static void AddUniqueIfMissing(List<string> list, string value)
        {
            if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
        }
    }

    private static string BuildSuggestedAgentsMarkdown(
        string projectName,
        IReadOnlyList<string> languages,
        IReadOnlyList<string> frameworks,
        IReadOnlyList<string> buildTools)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {projectName} AGENTS.md 指南");
        sb.AppendLine();
        sb.AppendLine("## 检测到的技术栈");
        sb.AppendLine($"- 语言：{(languages.Count > 0 ? string.Join("、", languages) : "未识别（请补充）")}");
        sb.AppendLine($"- 框架：{(frameworks.Count > 0 ? string.Join("、", frameworks) : "无 / 未识别")}");
        sb.AppendLine($"- 构建工具：{(buildTools.Count > 0 ? string.Join("、", buildTools) : "未识别（请补充）")}");
        sb.AppendLine();
        sb.AppendLine("## 开发与验证约定");
        sb.AppendLine("- 修改代码后请先运行对应构建与测试命令，确认无编译错误与警告。");
        sb.AppendLine("- 多 Agent 并行开发同一仓库时，请使用独立的 Git Worktree 工作目录，避免互相覆盖未提交改动。");
        sb.AppendLine("- 请勿提交临时构建产物、密钥或本机绝对路径配置。");
        return sb.ToString();
    }

    private static (int ExitCode, string StdOut, string StdErr) RunGit(string workingDirectory, IReadOnlyList<string> args)
    {
        var gitExe = Commands.FindExe("git.exe");
        if (string.IsNullOrWhiteSpace(gitExe) || !File.Exists(gitExe))
            throw new IOException("未找到 git.exe，请先安装 Git 并确保其位于 PATH 中。");

        var psi = new ProcessStartInfo(gitExe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new IOException("无法启动 git.exe 进程。");
        process.StandardInput.Close();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DefaultTimeoutSeconds));
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            process.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Git 命令执行超时（超过 {DefaultTimeoutSeconds} 秒），已终止。");
        }
    }

    private static string ValidateExistingDirectory(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            throw new ArgumentException($"{label}路径不能为空。", nameof(path));

        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"{label}不存在：{full}");

        return full;
    }

    private static string NormalizePathForCompare(string path) =>
        Path.GetFullPath(path).TrimEnd('\\', '/').Replace('/', '\\');

    private static string CleanError(string stderr)
    {
        var trimmed = (stderr ?? "").Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return string.IsNullOrEmpty(trimmed) ? "未知 Git 错误" : trimmed;
    }
}
