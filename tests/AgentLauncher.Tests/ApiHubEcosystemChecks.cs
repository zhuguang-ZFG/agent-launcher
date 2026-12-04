using System.Diagnostics;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubEcosystemChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("Ecosystem HubAutoCheckInSettings and HubPromptTemplate validate and deep copy", () =>
        {
            var auto = new HubAutoCheckInSettings();
            Equal(360, auto.IntervalMinutes);
            Assert(!auto.Enabled, "Default Enabled should be false");
            Assert(!auto.CheckInOnStartup, "Default CheckInOnStartup should be false");
            auto.Validate();

            new HubAutoCheckInSettings { Enabled = true, IntervalMinutes = 5, CheckInOnStartup = true }.Validate();
            new HubAutoCheckInSettings { Enabled = true, IntervalMinutes = 1440, CheckInOnStartup = false }.Validate();

            var autoCopy = auto.Copy();
            autoCopy.Enabled = true;
            autoCopy.IntervalMinutes = 60;
            autoCopy.CheckInOnStartup = true;
            Equal(360, auto.IntervalMinutes);
            Assert(!auto.Enabled, "Copy mutated original Enabled");

            Reject(() => new HubAutoCheckInSettings { IntervalMinutes = 4 }.Validate());
            Reject(() => new HubAutoCheckInSettings { IntervalMinutes = 1441 }.Validate());

            var prompt = new HubPromptTemplate
            {
                Name = "Clean Code",
                Content = "Always write unit tests.\nKeep functions concise.\t# comment",
                SyncClaude = true,
                SyncCodex = true,
                Enabled = true
            };
            prompt.Validate();

            var promptCopy = prompt.Copy();
            promptCopy.Name = "Changed";
            promptCopy.Content = "Changed content";
            promptCopy.Enabled = false;
            Equal("Clean Code", prompt.Name);
            Assert(prompt.Enabled, "Copy mutated original HubPromptTemplate");

            Reject(() => new HubPromptTemplate { Id = Guid.Empty, Name = "ok", Content = "ok" }.Validate());
            Reject(() => new HubPromptTemplate { Name = "", Content = "ok" }.Validate());
            Reject(() => new HubPromptTemplate { Name = "bad\nname", Content = "ok" }.Validate());
            Reject(() => new HubPromptTemplate { Name = new string('a', 81), Content = "ok" }.Validate());
            Reject(() => new HubPromptTemplate { Name = "ok", Content = "   " }.Validate());
            Reject(() => new HubPromptTemplate { Name = "ok", Content = "bad\u0001control" }.Validate());
            Reject(() => new HubPromptTemplate { Name = "ok", Content = new string('x', 262145) }.Validate());
        });

        test("Ecosystem Prompt preview is zero-write, apply preserves user markdown/BOM/CRLF, and restore is exact", () => InTemp((root, claudeDir, codexHome) =>
        {
            Directory.CreateDirectory(claudeDir);
            Directory.CreateDirectory(codexHome);

            var claudeMdPath = Path.Combine(claudeDir, "CLAUDE.md");
            var agentsMdPath = Path.Combine(codexHome, "AGENTS.md");

            var originalClaudeText = "# User Claude Rules\r\n\r\nDo not delete this section.\r\n";
            var originalClaudeBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(originalClaudeText)).ToArray();
            File.WriteAllBytes(claudeMdPath, originalClaudeBytes);

            var originalCodexText = "# Existing Codex Rules\n\nKeep everything outside markers.\n";
            var originalCodexBytes = Encoding.UTF8.GetBytes(originalCodexText);
            File.WriteAllBytes(agentsMdPath, originalCodexBytes);

            var templates = new List<HubPromptTemplate>
            {
                new()
                {
                    Name = "Shared Rules",
                    Content = "## Shared\n- Rule 1\n- Rule 2",
                    SyncClaude = true,
                    SyncCodex = true,
                    Enabled = true
                },
                new()
                {
                    Name = "Claude Only",
                    Content = "## Claude Specific\nUse concise output.",
                    SyncClaude = true,
                    SyncCodex = false,
                    Enabled = true
                },
                new()
                {
                    Name = "Disabled Prompt",
                    Content = "Should never appear",
                    SyncClaude = true,
                    SyncCodex = true,
                    Enabled = false
                }
            };

            var manager = new ApiHubEcosystemManager(root, claudeDir, codexHome);

            using var claudePreview = manager.PreviewPromptApply("claude", templates);
            Equal(claudeMdPath, claudePreview.ConfigPath);
            Assert(!Directory.Exists(root), "Preview created evidence directory");
            Assert(File.ReadAllBytes(claudeMdPath).SequenceEqual(originalClaudeBytes), "Preview modified CLAUDE.md");

            manager.ApplyPrompt(claudePreview);
            Equal("Applied", manager.InspectPrompt("claude").State);
            Assert(manager.InspectPrompt("claude").CanRestore, "Applied CLAUDE.md should be restorable");

            var appliedClaudeBytes = File.ReadAllBytes(claudeMdPath);
            Assert(appliedClaudeBytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "Apply lost UTF-8 BOM");
            var appliedClaudeText = Encoding.UTF8.GetString(appliedClaudeBytes, 3, appliedClaudeBytes.Length - 3);
            Assert(appliedClaudeText.Contains("\r\n", StringComparison.Ordinal), "Apply lost CRLF line endings");
            Assert(appliedClaudeText.Contains("# User Claude Rules\r\n\r\nDo not delete this section.", StringComparison.Ordinal), "Apply lost user markdown");
            Assert(appliedClaudeText.Contains("<!-- BEGIN AGENT-LAUNCHER PROMPT -->", StringComparison.Ordinal), "Prompt begin marker missing");
            Assert(appliedClaudeText.Contains("<!-- END AGENT-LAUNCHER PROMPT -->", StringComparison.Ordinal), "Prompt end marker missing");
            Assert(appliedClaudeText.Contains("## Shared", StringComparison.Ordinal), "Shared prompt missing in CLAUDE.md");
            Assert(appliedClaudeText.Contains("## Claude Specific", StringComparison.Ordinal), "Claude-specific prompt missing in CLAUDE.md");
            Assert(!appliedClaudeText.Contains("Should never appear", StringComparison.Ordinal), "Disabled prompt leaked into CLAUDE.md");

            using var codexPreview = manager.PreviewPromptApply("codex", templates);
            manager.ApplyPrompt(codexPreview);
            var appliedCodexText = File.ReadAllText(agentsMdPath);
            Assert(appliedCodexText.Contains("# Existing Codex Rules", StringComparison.Ordinal), "Codex user markdown lost");
            Assert(appliedCodexText.Contains("## Shared", StringComparison.Ordinal), "Shared prompt missing in AGENTS.md");
            Assert(!appliedCodexText.Contains("## Claude Specific", StringComparison.Ordinal), "Claude-only prompt leaked into AGENTS.md");

            manager.RestorePrompt("claude");
            manager.RestorePrompt("codex");
            Assert(File.ReadAllBytes(claudeMdPath).SequenceEqual(originalClaudeBytes), "Restore did not return exact CLAUDE.md bytes");
            Assert(File.ReadAllBytes(agentsMdPath).SequenceEqual(originalCodexBytes), "Restore did not return exact AGENTS.md bytes");
            Equal("Restored", manager.InspectPrompt("claude").State);
            Assert(!manager.InspectPrompt("claude").CanRestore, "Restored status should not offer restore");
        }));

        test("Ecosystem Prompt external edit blocks apply and restore without overwriting", () => InTemp((root, claudeDir, codexHome) =>
        {
            Directory.CreateDirectory(claudeDir);
            var claudeMdPath = Path.Combine(claudeDir, "CLAUDE.md");
            File.WriteAllText(claudeMdPath, "# Initial\n");

            var manager = new ApiHubEcosystemManager(root, claudeDir, codexHome);
            var template = new HubPromptTemplate { Name = "Base", Content = "Base rule", SyncClaude = true, Enabled = true };
            using var preview = manager.PreviewPromptApply("claude", template);
            manager.ApplyPrompt(preview);

            File.WriteAllText(claudeMdPath, "# Externally Modified\n");
            var externalBytes = File.ReadAllBytes(claudeMdPath);

            var status = manager.InspectPrompt("claude");
            Assert(!status.CanRestore, "External edit must block restore");
            Reject(() => manager.PreviewPromptApply("claude", template));
            Reject(() => manager.RestorePrompt("claude"));
            Assert(File.ReadAllBytes(claudeMdPath).SequenceEqual(externalBytes), "External edit was overwritten");
        }));

        test("Ecosystem Skills list and safe copy between Claude and Codex reject traversal", () => InTemp((_, claudeDir, codexHome) =>
        {
            var claudeSkills = Path.Combine(claudeDir, "skills");
            var codexSkills = Path.Combine(codexHome, "skills");
            var sourceSkill = Path.Combine(claudeSkills, "my-skill");
            Directory.CreateDirectory(Path.Combine(sourceSkill, "scripts"));
            Directory.CreateDirectory(codexSkills);

            File.WriteAllText(Path.Combine(sourceSkill, "SKILL.md"), "# My Skill\nHelpful skill.\n");
            File.WriteAllText(Path.Combine(sourceSkill, "scripts", "run.ps1"), "Write-Output 'ok'\n");

            var listed = ApiHubEcosystemManager.ListSkills(claudeDir, codexHome);
            Equal(1, listed.Count);
            Equal("my-skill", listed[0].Name);
            Equal("claude", listed[0].Client);
            Assert(listed[0].HasSkillMarkdown, "SKILL.md should be detected");
            Assert(listed[0].SizeBytes > 0, "Skill size should be positive");

            var copied = ApiHubEcosystemManager.CopySkill(sourceSkill, codexSkills);
            Equal("my-skill", copied.Name);
            Equal("codex", copied.Client);
            Assert(copied.HasSkillMarkdown, "Copied skill should contain SKILL.md");
            Assert(File.Exists(Path.Combine(codexSkills, "my-skill", "scripts", "run.ps1")), "Nested skill file missing after copy");

            // Reject overwrite when overwrite=false, allow when overwrite=true
            Reject(() => ApiHubEcosystemManager.CopySkill(sourceSkill, codexSkills, overwrite: false));
            var overwritten = ApiHubEcosystemManager.CopySkill(sourceSkill, codexSkills, overwrite: true);
            Equal("my-skill", overwritten.Name);

            // Reject path traversal
            Reject(() => ApiHubEcosystemManager.CopySkill(Path.Combine(claudeSkills, "..", "skills", "my-skill"), codexSkills));
            Reject(() => ApiHubEcosystemManager.CopySkill(sourceSkill, Path.Combine(codexHome, "..", "codex", "skills")));
            Reject(() => ApiHubEcosystemManager.ListSkills(Path.Combine(claudeDir, "..", "claude"), codexHome));
        }));

        test("Ecosystem Skills reject junction escape without touching its target", () => InTemp((_, claudeDir, codexHome) =>
        {
            var claudeSkills = Path.Combine(claudeDir, "skills");
            var codexSkills = Path.Combine(codexHome, "skills");
            Directory.CreateDirectory(claudeSkills);
            Directory.CreateDirectory(codexSkills);
            var outsideDir = Path.Combine(Path.GetDirectoryName(claudeDir)!, "outside-secret");
            Directory.CreateDirectory(outsideDir);
            var outsideFile = Path.Combine(outsideDir, "secret.txt");
            var outsideBytes = Encoding.UTF8.GetBytes("top-secret");
            File.WriteAllBytes(outsideFile, outsideBytes);

            var junctionSkill = Path.Combine(claudeSkills, "evil-junction");
            if (!TryCreateDirectoryJunction(junctionSkill, outsideDir, out var unavailableReason))
            {
                Console.WriteLine("SKIP Ecosystem Skills junction assertions: " + unavailableReason);
                return;
            }
            try
            {
                FixturePhase("junction attributes", () => Assert((File.GetAttributes(junctionSkill) & FileAttributes.ReparsePoint) != 0,
                    "Junction fixture is not a reparse point"));
                FixturePhase("junction copy refusal", () => Reject(() => ApiHubEcosystemManager.CopySkill(junctionSkill, codexSkills)));
                FixturePhase("junction listing", () =>
                {
                    var afterListing = ApiHubEcosystemManager.ListSkills(claudeDir, codexHome);
                    Assert(afterListing.All(s => s.Name != "evil-junction"), "Junction skill should be skipped during listing");
                });
                FixturePhase("junction target preservation", () =>
                {
                    Assert(!Directory.Exists(Path.Combine(codexSkills, "evil-junction")), "Rejected junction created a destination skill");
                    Assert(File.ReadAllBytes(outsideFile).SequenceEqual(outsideBytes), "Junction target content changed");
                    Assert(Directory.GetFileSystemEntries(outsideDir).Length == 1, "Junction target directory changed");
                });
            }
            finally { FixturePhase("junction cleanup", () => Directory.Delete(junctionSkill, recursive: false)); }
            Assert(File.ReadAllBytes(outsideFile).SequenceEqual(outsideBytes), "Junction cleanup changed its target content");
        }));

        test("Ecosystem Read-only Sessions index lists .jsonl metadata without reading contents", () => InTemp((_, claudeDir, codexHome) =>
        {
            var claudeProjectDir = Path.Combine(claudeDir, "projects", "work-repo");
            var codexSessionsDir = Path.Combine(codexHome, "sessions", "2026", "12");
            Directory.CreateDirectory(claudeProjectDir);
            Directory.CreateDirectory(codexSessionsDir);

            var secretContent = "{\"prompt\":\"SUPER_SECRET_PROMPT\",\"apiKey\":\"sk-ant-secret-12345\"}\n";
            var claudeSessionFile = Path.Combine(claudeProjectDir, "session-claude-001.jsonl");
            var codexSessionFile = Path.Combine(codexSessionsDir, "rollout-codex-002.jsonl");
            var ignoredNonJsonl = Path.Combine(claudeProjectDir, "notes.txt");

            File.WriteAllText(claudeSessionFile, secretContent);
            File.WriteAllText(codexSessionFile, secretContent);
            File.WriteAllText(ignoredNonJsonl, "ignored");

            var claudeBytesBefore = File.ReadAllBytes(claudeSessionFile);
            var codexBytesBefore = File.ReadAllBytes(codexSessionFile);

            var sessions = ApiHubEcosystemManager.ListRecentSessions(claudeDir, codexHome, maxItems: 50);
            Equal(2, sessions.Count);
            Assert(sessions.Any(s => s.Client == "claude" && s.SessionId == "session-claude-001" && s.ProjectOrTitle == "work-repo" && s.SizeBytes == claudeBytesBefore.Length), "Claude session metadata mismatch");
            Assert(sessions.Any(s => s.Client == "codex" && s.SessionId == "rollout-codex-002" && s.ProjectOrTitle == "2026/12" && s.SizeBytes == codexBytesBefore.Length), "Codex session metadata mismatch");
            Assert(sessions.All(s => !s.ProjectOrTitle.Contains("SUPER_SECRET_PROMPT", StringComparison.Ordinal) && !s.ProjectOrTitle.Contains("sk-ant-secret", StringComparison.Ordinal)), "Session metadata leaked file contents");
            Assert(File.ReadAllBytes(claudeSessionFile).SequenceEqual(claudeBytesBefore), "Session file was modified");
            Assert(File.ReadAllBytes(codexSessionFile).SequenceEqual(codexBytesBefore), "Codex session file was modified");

            var limited = ApiHubEcosystemManager.ListRecentSessions(claudeDir, codexHome, maxItems: 1);
            Equal(1, limited.Count);
        }));
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath, out string unavailableReason)
    {
        unavailableReason = "junction fixture creation is unavailable";
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(startInfo);
            if (process is null) throw new InvalidOperationException("Could not start junction fixture creation");
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                process.WaitForExit();
                throw new InvalidOperationException("Junction fixture creation timed out");
            }
            if (process.ExitCode == 0) return true;
            unavailableReason = "mklink /J refused fixture creation (exit " + process.ExitCode + ")";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            unavailableReason = "permission denied while starting junction fixture creation";
            return false;
        }
    }

    private static void FixturePhase(string phase, Action action)
    {
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidOperationException("Ecosystem fixture phase '" + phase + "' failed: " + error.Message, error);
        }
    }

    private static void InTemp(Action<string, string, string> action)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-ecosystem-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(baseDir, "evidence");
        var claudeDir = Path.Combine(baseDir, "claude");
        var codexHome = Path.Combine(baseDir, "codex");
        try { action(root, claudeDir, codexHome); }
        finally
        {
            FixturePhase("temporary directory cleanup", () =>
            {
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            });
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("invalid ecosystem operation was accepted");
    }

    private static void Equal<T>(T expected, T actual) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"unexpected value: expected {expected}, got {actual}");
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
