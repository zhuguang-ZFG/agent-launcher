using System.Diagnostics;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ContextCapsuleChecks
{
    public static void Run(Action<string, Action> test)
    {
        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static string CreateTempDir(string suffix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AgentLauncher-tests-{suffix}-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void CleanupDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        test("ContextCapsuleService.BuildCapsule assembles git summary, hardware pinout file, and redacted log", () =>
        {
            var tempRoot = CreateTempDir("capsule-assemble");
            try
            {
                File.WriteAllText(Path.Combine(tempRoot, "hardware-pinout.md"), "## MCU\n- STM32H743VIT6\n- UART1: PA9/PA10\n");

                using (var gitInit = Process.Start(new ProcessStartInfo("git", "init")
                {
                    WorkingDirectory = tempRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }))
                {
                    gitInit?.WaitForExit();
                }

                var request = new ContextCapsuleRequest(
                    ProjectDirectory: tempRoot,
                    IncludeGitSummary: true,
                    SerialOrBuildLog: "Connecting with Authorization: Bearer super_secret_token_123456\nAPI key sk-proj-1234567890abcdef",
                    HardwarePinoutMarkdown: null,
                    MaxBytes: 65536);

                var result = ContextCapsuleService.BuildCapsule(request);

                Assert(!result.Truncated, "Capsule should not be truncated under 65536 bytes");
                Assert(result.ByteCount == Encoding.UTF8.GetByteCount(result.Markdown), "ByteCount matches UTF-8 byte count");
                Assert(result.IncludedSections.Contains("GitSummary"), "GitSummary section included");
                Assert(result.IncludedSections.Contains("HardwarePinout"), "HardwarePinout section included from hardware-pinout.md");
                Assert(result.IncludedSections.Contains("SerialOrBuildLog"), "SerialOrBuildLog section included");
                Assert(result.Markdown.Contains("STM32H743VIT6"), "Pinout content included");
                Assert(!result.Markdown.Contains("super_secret_token_123456"), "Bearer token must be redacted");
                Assert(!result.Markdown.Contains("sk-proj-1234567890abcdef"), "API key must be redacted");
                Assert(result.Markdown.Contains("[REDACTED_TOKEN]") && result.Markdown.Contains("[REDACTED_API_KEY]"), "Redaction placeholders present");
            }
            finally
            {
                CleanupDir(tempRoot);
            }
        });

        test("ContextCapsuleService.BuildCapsule enforces MaxBytes with clean UTF-8 truncation note", () =>
        {
            var tempRoot = CreateTempDir("capsule-truncate");
            try
            {
                var hugeLog = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"[LOG {i:D3}] 中文日志输出与构建诊断信息 abcdefghijklmnopqrstuvwxyz"));
                var request = new ContextCapsuleRequest(
                    ProjectDirectory: tempRoot,
                    IncludeGitSummary: false,
                    SerialOrBuildLog: hugeLog,
                    HardwarePinoutMarkdown: "## Board\n- ESP32-S3",
                    MaxBytes: 512);

                var result = ContextCapsuleService.BuildCapsule(request);

                Assert(result.Truncated, "Capsule must be marked truncated");
                Assert(result.ByteCount <= 512, $"ByteCount {result.ByteCount} must not exceed MaxBytes 512");
                Assert(result.ByteCount == Encoding.UTF8.GetByteCount(result.Markdown), "ByteCount matches UTF-8 length after truncation");
                Assert(result.Markdown.Contains("truncated to 512 bytes"), "Clean truncation note must be present");
            }
            finally
            {
                CleanupDir(tempRoot);
            }
        });

        test("ContextCapsuleService.BuildReviewerHandoffPrompt generates read-only Chinese review prompt", () =>
        {
            var tempWorktree = CreateTempDir("capsule-worktree");
            try
            {
                var prompt = ContextCapsuleService.BuildReviewerHandoffPrompt(new AgentRelayHandoffRequest(
                    BuilderAgentId: "builder-01",
                    ReviewerAgentId: "reviewer-01",
                    WorktreePath: tempWorktree,
                    BranchName: "feat/phase-h-capsule",
                    BuilderSummary: "实现项目上下文胶囊与交接提示词生成。",
                    DiffSummary: "M src/AgentLauncher.Windows/ContextCapsuleService.cs",
                    TestOutput: "All 3 checks passed. Token=ghp_123456789012345678901234567890"));

                Assert(prompt.Contains("只读"), "Prompt must specify read-only review");
                Assert(prompt.Contains("严禁修改"), "Prompt must forbid modifying files");
                Assert(prompt.Contains("builder-01") && prompt.Contains("reviewer-01"), "Agent IDs must appear");
                Assert(prompt.Contains(tempWorktree), "Isolated worktree path must appear");
                Assert(prompt.Contains("feat/phase-h-capsule"), "Branch name must appear");
                Assert(!prompt.Contains("ghp_123456789012345678901234567890"), "Secrets in test output must be redacted");
                Assert(prompt.Contains("[REDACTED_API_KEY]"), "Redaction placeholder expected in test output");
            }
            finally
            {
                CleanupDir(tempWorktree);
            }
        });
    }
}
