using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiLaunchEnvironmentChecks
{
    public static void Run(Action<string, Action> test, string root)
    {
        var folder = Path.Combine(root, "api-launch-environment-" + Guid.NewGuid().ToString("N"));
        var protector = new ApiHubStore(Path.Combine(folder, "protection"));
        const string secret = "fixture-launch-secret-$&quoted-98765";
        Dictionary<string, string> Protect(Dictionary<string, string> values) => values.ToDictionary(
            pair => pair.Key, pair => protector.Protect(JsonSerializer.Serialize(pair.Value)), StringComparer.OrdinalIgnoreCase);

        test("F15 API launch environment rejects reserved variables and malformed ciphertext before creating a process", () =>
        {
            foreach (var key in new[] { "PATH", "HOME", "NODE_OPTIONS", "DOTNET_STARTUP_HOOKS", "AGENT_LAUNCHER_TEST_ROOT", "GIT_CONFIG_GLOBAL", "OMP_CONFIG", "INVALID=KEY", "1INVALID" })
                Reject(() => LaunchEnvironment.Validate(new Dictionary<string, string> { [key] = "v1:fixture" }));
            Reject(() => LaunchEnvironment.Validate(new Dictionary<string, string>()));
            Reject(() => LaunchEnvironment.Validate(new Dictionary<string, string> { ["OPENAI_API_KEY"] = "\0" }));
            Reject(() => LaunchEnvironment.Validate(Enumerable.Range(0, 33).ToDictionary(index => "VALUE_" + index, _ => "v1:fixture")));
            LaunchEnvironment.Validate(null);
            var lowerCase = Protect(new() { ["_custom_key"] = secret, ["camelCaseKey"] = "fixture" });
            LaunchEnvironment.Validate(lowerCase);
            Assert(ApiLaunchEnvironment.Decrypt(new CommandSpec("unused.exe", [], "exe") { EncryptedEnvironment = lowerCase })!["_custom_key"] == secret,
                "Valid custom key names were rejected or changed");
            Assert(ApiLaunchEnvironment.Decrypt(new CommandSpec("unused.exe", [], "exe")) is null, "Legacy command gained an environment");
            foreach (var invalid in new[] { "v1:not-base64", protector.Protect("{}"), protector.Protect("null"), protector.Protect(JsonSerializer.Serialize("bad\0value")) })
            {
                var command = new CommandSpec("unused.exe", [], "exe") { EncryptedEnvironment = new() { ["OPENAI_API_KEY"] = invalid } };
                Reject(() => ApiLaunchEnvironment.Decrypt(command));
            }
        });

        test("F15 Codex binding rejects stale templates and profile drift and holds the file until launch lease disposal", () =>
        {
            var targetRoot = Path.Combine(folder, "codex-binding");
            var home = Path.Combine(targetRoot, "home");
            var manager = new ApiHubCodexSettings(Path.Combine(targetRoot, "evidence"), home);
            var candidate = ApiHubCodexProfile.CreateCandidate("fixture", "https://first.example.invalid/v1", "fixture-model", "OPENAI_API_KEY");
            var changedCandidate = ApiHubCodexProfile.CreateCandidate("fixture", "https://changed.example.invalid/v1", "changed-model", "OPENAI_API_KEY");
            Reject(() => manager.RequireAppliedCandidate("fixture", candidate));
            using var preview = manager.Preview("fixture", candidate);
            manager.Apply(preview);
            manager.RequireAppliedCandidate("fixture", candidate);
            Reject(() => manager.RequireAppliedCandidate("fixture", changedCandidate));
            var path = Path.Combine(home, "fixture.config.toml");
            var binding = new CodexProfileBinding("fixture", path, Convert.ToHexString(SHA256.HashData(candidate)));
            var command = new CommandSpec("unused.exe", ["--profile", "fixture"], "exe")
                { CodexBinding = binding, EncryptedEnvironment = Protect(new() { ["CODEX_HOME"] = home, ["OPENAI_API_KEY"] = secret }) };
            var environment = ApiLaunchEnvironment.Decrypt(command);
            Reject(() => ApiLaunchEnvironment.LockConfiguration(command, new Dictionary<string, string> { ["CODEX_HOME"] = targetRoot }));
            Reject(() => ApiLaunchEnvironment.LockConfiguration(command with { Arguments = ["--profile", "other"] }, environment));
            using (var lease = ApiLaunchEnvironment.LockConfiguration(command, environment))
            {
                Assert(lease is not null, "Codex binding did not retain a read lease");
                Assert(File.ReadAllBytes(path).SequenceEqual(candidate), "Profile unreadable while launch lease held");
                RejectIo(() => File.WriteAllBytes(path, changedCandidate));
                RejectIo(() => File.Delete(path));
                RejectIo(() => manager.Restore("fixture"));
                Assert(File.ReadAllBytes(path).SequenceEqual(candidate), "Blocked profile mutation changed content");
            }
            File.WriteAllBytes(path, changedCandidate);
            Reject(() => ApiLaunchEnvironment.LockConfiguration(command, environment));
            Reject(() => manager.RequireAppliedCandidate("fixture", candidate));
            File.WriteAllBytes(path, candidate);
            manager.Restore("fixture");
            Assert(!File.Exists(path), "Disposed launch lease still blocked profile restore");
            Assert(ApiLaunchEnvironment.LockConfiguration(new CommandSpec("unused.exe", [], "exe"), null) is null, "Unbound command acquired a profile lease");
        });

        test("F15 Claude project bindings reset conflicting providers credentials and model aliases", () =>
        {
            foreach (var auth in new[] { "bearer", "api-key" })
            {
                var connection = new HubClientConnection { BaseUrl = "https://fixture.example.invalid", ApiKey = secret, Model = "fixture-model", AuthMode = auth };
                var environment = ApiHubClaudeSettings.BuildLaunchEnvironment(connection);
                Assert(environment["CLAUDE_CODE_OAUTH_TOKEN"] == "" && environment["ANTHROPIC_CUSTOM_HEADERS"] == "", "Prior authentication sources not reset");
                Assert(environment["ANTHROPIC_AUTH_TOKEN"] == (auth == "bearer" ? secret : "") && environment["ANTHROPIC_API_KEY"] == (auth == "api-key" ? secret : ""), "Selected authentication is inconsistent");
                foreach (var key in new[] { "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_USE_ANTHROPIC_AWS", "CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD" })
                    Assert(environment[key] == "0", "Conflicting Claude provider retained: " + key);
                foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL" })
                    Assert(environment[key] == connection.Model, "Claude model alias did not follow binding");
                using var disk = JsonDocument.Parse(ApiHubClaudeSettings.Apply(null, connection));
                var diskEnvironment = disk.RootElement.GetProperty("env");
                Assert(environment.All(pair => diskEnvironment.GetProperty(pair.Key).GetString() == pair.Value), "Disk and project binding use different Claude adapters");
                var encrypted = Protect(environment);
                var decrypted = ApiLaunchEnvironment.Decrypt(new CommandSpec("unused.exe", [], "exe") { EncryptedEnvironment = encrypted })!;
                Assert(environment.All(pair => decrypted[pair.Key] == pair.Value), "Ciphertext roundtrip lost blank reset values");
            }
        });

        test("F15 API bindings resolve and freeze encrypted environment independently with no plaintext in saved commands", () =>
        {
            var encrypted = Protect(new() { ["OPENAI_API_KEY"] = secret, ["OPENAI_BASE_URL"] = "https://fixture.example.invalid/v1" });
            var profile = new AgentProfile { Executable = Environment.ProcessPath!, Arguments = ["--fixture-only"], EncryptedEnvironment = encrypted, ApiBindingName = "Fixture API" };
            var profileCopy = profile.Copy();
            var resolved = Commands.Resolve("codex", profile);
            Assert(LaunchEnvironment.Equal(resolved.EncryptedEnvironment, encrypted), "Resolve lost API binding");
            var queue = new QueueEntry { Command = resolved };
            var frozen = queue.Copy();
            var captured = JsonSerializer.Serialize(frozen, Store.Json);
            encrypted["OPENAI_API_KEY"] = protector.Protect(JsonSerializer.Serialize("changed-draft-secret"));
            resolved.EncryptedEnvironment!["OPENAI_BASE_URL"] = protector.Protect(JsonSerializer.Serialize("https://changed.example.invalid/v1"));
            Assert(ApiLaunchEnvironment.Decrypt(frozen.Command)!["OPENAI_API_KEY"] == secret, "Frozen queue environment aliased draft");
            Assert(ApiLaunchEnvironment.Decrypt(frozen.Command)!["OPENAI_BASE_URL"] == "https://fixture.example.invalid/v1", "Queue copy aliased resolved command");
            Assert(profileCopy.EncryptedEnvironment!["OPENAI_API_KEY"] != encrypted["OPENAI_API_KEY"], "Profile copy aliased environment");
            Assert(JsonSerializer.Serialize(frozen, Store.Json) == captured, "Frozen queue serialization changed after source edits");
            Assert(!captured.Contains(secret, StringComparison.Ordinal) && !JsonSerializer.Serialize(profileCopy, Store.Json).Contains(secret, StringComparison.Ordinal), "Plaintext secret leaked into frozen persistence");
            Assert(!frozen.Command.Arguments.Any(argument => argument.Contains(secret, StringComparison.Ordinal)), "Secret leaked to argv");
            var restored = JsonSerializer.Deserialize<QueueEntry>(captured, Store.Json)!;
            Assert(ApiLaunchEnvironment.Decrypt(restored.Command)!["OPENAI_API_KEY"] == secret, "Saved command did not restore its environment");
            var legacy = JsonSerializer.Serialize(new CommandSpec("fixture.exe", [], "exe"), Store.Json);
            Assert(!legacy.Contains("EncryptedEnvironment", StringComparison.Ordinal), "Null environment changed legacy command digest bytes");
            Directory.CreateDirectory(folder);
            var saved = Path.Combine(folder, "frozen-command.json");
            File.WriteAllText(saved, captured, new UTF8Encoding(false));
            Assert(!File.ReadAllText(saved).Contains(secret, StringComparison.Ordinal), "Persisted queue contains plaintext secret");
        });

        test("G1 API environment reaches suspended Job-owned child with JSON Unicode and shell characters intact", () =>
        {
            Directory.CreateDirectory(folder);
            var output = Path.Combine(folder, "child-result.json");
            var script = Path.Combine(folder, "verify-environment.ps1");
            File.WriteAllText(script, """
                param([string]$OutputPath, [string]$ExpectedHash)
                $ErrorActionPreference = 'Stop'
                $joined = [Environment]::GetEnvironmentVariable('OPENAI_API_KEY') + "`n" + [Environment]::GetEnvironmentVariable('OPENCODE_CONFIG_CONTENT') + "`n" + [Environment]::GetEnvironmentVariable('MODEL')
                $digest = [System.Security.Cryptography.SHA256]::Create()
                try { $actual = [BitConverter]::ToString($digest.ComputeHash([Text.Encoding]::UTF8.GetBytes($joined))).Replace('-', '') }
                finally { $digest.Dispose() }
                $result = @{ EnvironmentMatches = ($actual -ceq $ExpectedHash) }
                [IO.File]::WriteAllText($OutputPath, ($result | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
                if (-not $result.EnvironmentMatches) { exit 7 }
                """, new UTF8Encoding(true));
            var values = new Dictionary<string, string>
            {
                ["OPENAI_API_KEY"] = secret,
                ["OPENCODE_CONFIG_CONTENT"] = "{\"model\":\"custom/模型\",\"note\":\"a b; & $() \\\\ tail\"}\n",
                ["MODEL"] = "fixture/model quoted & ;"
            };
            var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(values["OPENAI_API_KEY"] + "\n" + values["OPENCODE_CONFIG_CONTENT"] + "\n" + values["MODEL"])));
            var parentKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var command = new CommandSpec(powershell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-OutputPath", output, "-ExpectedHash", expected], "exe")
                { EncryptedEnvironment = Protect(values) };
            using var rootJob = new Job(@"Local\AL-api-env-root-" + Guid.NewGuid(), root: true);
            using var childJob = new Job(@"Local\AL-api-env-child-" + Guid.NewGuid());
            using var process = new ProtectedProcess(command, folder, rootJob, childJob, createNoWindow: true, environment: ApiLaunchEnvironment.Decrypt(command));
            try
            {
                Assert(childJob.Members().Contains(process.Process.Id), "Child not inside Job before resume");
                Assert(!File.Exists(output), "Child ran before explicit resume");
                process.Resume();
                Assert(process.Process.WaitForExit(15000), "Environment consumer timed out");
                Assert(process.Process.ExitCode == 0, "Environment consumer reported mismatched values");
                using var result = JsonDocument.Parse(File.ReadAllText(output));
                Assert(result.RootElement.GetProperty("EnvironmentMatches").GetBoolean(), "Environment altered at native process boundary");
                Assert(!File.ReadAllText(output).Contains(secret, StringComparison.Ordinal), "Child result leaked secret");
                Assert(Environment.GetEnvironmentVariable("OPENAI_API_KEY") == parentKey, "Launch changed parent process environment");
            }
            finally
            {
                if (!process.Process.HasExited) { Native.Check(Native.TerminateJobObject(childJob.Handle, 9)); process.Process.WaitForExit(5000); }
            }
        });
    }

    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid API launch environment was accepted");
    }

    private static void RejectIo(Action action)
    {
        try { action(); } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Active Codex profile lease allowed mutation");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
