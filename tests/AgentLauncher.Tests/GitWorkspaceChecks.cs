using System.Diagnostics;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class GitWorkspaceChecks
{
    public static void Run(Action<string, Action> test)
    {
        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AssertThrows<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }
            throw new Exception(message);
        }

        test("ParseWorktreeListPorcelain parses main, branch, and detached worktrees", () =>
        {
            const string sample = """
                worktree D:/repos/demo
                HEAD 0123456789abcdef0123456789abcdef01234567
                branch refs/heads/main

                worktree D:/repos/demo-feat
                HEAD abcdef0123456789abcdef0123456789abcdef01
                branch refs/heads/feature/ui-v2

                worktree D:/repos/demo-detached
                HEAD 1111111111111111111111111111111111111111
                detached
                """;

            var items = GitWorkspaceService.ParseWorktreeListPorcelain(sample);
            Assert(items.Count == 3, $"expected 3 worktrees, got {items.Count}");
            Assert(items[0] is { WorktreePath: "D:/repos/demo", BranchName: "main", CommitHash: "0123456789abcdef0123456789abcdef01234567", IsMain: true }, "main worktree mismatch");
            Assert(items[1] is { WorktreePath: "D:/repos/demo-feat", BranchName: "feature/ui-v2", IsMain: false }, "feature worktree mismatch");
            Assert(items[2] is { WorktreePath: "D:/repos/demo-detached", BranchName: "(detached)", IsMain: false }, "detached worktree mismatch");
            Assert(GitWorkspaceService.ParseWorktreeListPorcelain("").Count == 0, "empty input should return empty list");
        });

        test("ValidateBranchName rejects unsafe flags, traversal, and control chars", () =>
        {
            GitWorkspaceService.ValidateBranchName("feature/worktree-1");
            GitWorkspaceService.ValidateBranchName("fix_123");

            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("--upload-pack=evil"), "should reject --flag");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("-b"), "should reject -flag");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("feat..main"), "should reject ..");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("feat\nnext"), "should reject control char");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("feat\0x"), "should reject NUL char");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("bad branch"), "should reject whitespace");
            AssertThrows<ArgumentException>(() => GitWorkspaceService.ValidateBranchName("bad.lock"), "should reject .lock suffix");
        });

        test("DetectTechStack identifies .NET, Node, Python, Rust, CMake, PlatformIO, and KiCad markers", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-stack-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var dotnetDir = Path.Combine(tempRoot, "dotnet-app");
                Directory.CreateDirectory(dotnetDir);
                File.WriteAllText(Path.Combine(dotnetDir, "Demo.csproj"), "<Project />");
                var dotnetStack = GitWorkspaceService.DetectTechStack(dotnetDir);
                Assert(dotnetStack.Languages.Contains("C#"), "expected C#");
                Assert(dotnetStack.BuildTools.Any(t => t.Contains("dotnet", StringComparison.OrdinalIgnoreCase)), "expected dotnet build tool");
                Assert(dotnetStack.SuggestedAgentRulesMarkdown.Contains("AGENTS.md", StringComparison.Ordinal), "expected AGENTS.md header");

                var nodeDir = Path.Combine(tempRoot, "node-app");
                Directory.CreateDirectory(nodeDir);
                File.WriteAllText(Path.Combine(nodeDir, "package.json"), "{\"dependencies\":{\"react\":\"^18.0.0\"}}");
                var nodeStack = GitWorkspaceService.DetectTechStack(nodeDir);
                Assert(nodeStack.Frameworks.Contains("React"), "expected React");
                Assert(nodeStack.BuildTools.Any(t => t.Contains("npm", StringComparison.OrdinalIgnoreCase)), "expected npm");

                var embeddedDir = Path.Combine(tempRoot, "embedded-app");
                Directory.CreateDirectory(embeddedDir);
                File.WriteAllText(Path.Combine(embeddedDir, "platformio.ini"), "[env:esp32]");
                File.WriteAllText(Path.Combine(embeddedDir, "board.kicad_sch"), "(kicad_sch)");
                File.WriteAllText(Path.Combine(embeddedDir, "Cargo.toml"), "[package]");
                File.WriteAllText(Path.Combine(embeddedDir, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)");
                File.WriteAllText(Path.Combine(embeddedDir, "pyproject.toml"), "[project]");
                var mixedStack = GitWorkspaceService.DetectTechStack(embeddedDir);
                Assert(mixedStack.Frameworks.Contains("PlatformIO"), "expected PlatformIO");
                Assert(mixedStack.Frameworks.Contains("KiCad"), "expected KiCad");
                Assert(mixedStack.Languages.Contains("Rust"), "expected Rust");
                Assert(mixedStack.Languages.Contains("Python"), "expected Python");
                Assert(mixedStack.BuildTools.Contains("CMake"), "expected CMake");
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });

        test("GitWorkspaceService manages isolated worktree lifecycle when git is available", () =>
        {
            var gitExe = Commands.FindExe("git.exe");
            if (gitExe is null) return;

            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-git-" + Guid.NewGuid().ToString("N"));
            var repoDir = Path.Combine(tempRoot, "repo");
            var worktreeDir = Path.Combine(tempRoot, "wt-isolated");
            Directory.CreateDirectory(repoDir);

            try
            {
                RunGitFixture(gitExe, repoDir, "init");
                RunGitFixture(gitExe, repoDir, "config", "user.email", "tests@example.com");
                RunGitFixture(gitExe, repoDir, "config", "user.name", "AgentLauncher Tests");
                File.WriteAllText(Path.Combine(repoDir, "README.md"), "# Test Repo\n");
                RunGitFixture(gitExe, repoDir, "add", "README.md");
                RunGitFixture(gitExe, repoDir, "commit", "-m", "initial commit");

                var created = GitWorkspaceService.CreateIsolatedWorktree(repoDir, "feat/test-wt", worktreeDir);
                Assert(Directory.Exists(worktreeDir), "worktree directory should exist");
                Assert(created.BranchName == "feat/test-wt", $"expected feat/test-wt, got {created.BranchName}");

                var list = GitWorkspaceService.ListWorktrees(repoDir);
                Assert(list.Count == 2, $"expected 2 worktrees, got {list.Count}");
                Assert(list.Any(w => w.BranchName == "feat/test-wt" && !w.IsMain), "expected isolated worktree in list");

                File.WriteAllText(Path.Combine(repoDir, "README.md"), "# Modified\n");
                var summary = GitWorkspaceService.GetRepoSummary(repoDir);
                Assert(summary.IsGitRepo, "expected IsGitRepo = true");
                Assert(summary.ChangedFileCount >= 1, "expected ChangedFileCount >= 1");

                GitWorkspaceService.RemoveWorktree(repoDir, worktreeDir);
                var afterRemove = GitWorkspaceService.ListWorktrees(repoDir);
                Assert(afterRemove.Count == 1, $"expected 1 worktree after remove, got {afterRemove.Count}");
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });
    }

    private static void RunGitFixture(string gitExe, string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(gitExe)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 git.exe");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} 失败：{stderr}");
    }
}
