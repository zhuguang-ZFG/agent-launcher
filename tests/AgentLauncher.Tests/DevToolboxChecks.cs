using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class DevToolboxChecks
{
    public static void Run(Action<string, Action> test)
    {
        void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }

        test("ParseNetstatOutput parses IPv4 and IPv6 listening ports and skips non-listening rows", () =>
        {
            const string sample = """
                Active Connections

                  Proto  Local Address          Foreign Address        State           PID
                  TCP    0.0.0.0:135            0.0.0.0:0              LISTENING       1120
                  TCP    127.0.0.1:8080         0.0.0.0:0              LISTENING       4321
                  TCP    127.0.0.1:5000         127.0.0.1:51000        ESTABLISHED     4321
                  TCP    [::]:443               [::]:0                 LISTENING       888
                  TCP    [::1]:18473            [::]:0                 LISTENING       9001
                  UDP    0.0.0.0:5353           *:*                                    2210
                  UDP    [::1]:5355             *:*                                    2211
                """;

            var ports = DevToolboxService.ParseNetstatOutput(sample);
            Assert(ports.Count == 6, $"expected 6 listening entries, got {ports.Count}");
            Assert(ports[0] is { Protocol: "TCP", LocalAddress: "0.0.0.0", Port: 135, ProcessId: 1120 }, "first TCP IPv4 row");
            Assert(ports.Any(p => p is { Protocol: "TCP", LocalAddress: "::", Port: 443, ProcessId: 888 }), "IPv6 [::]:443");
            Assert(ports.Any(p => p is { Protocol: "TCP", LocalAddress: "::1", Port: 18473, ProcessId: 9001 }), "IPv6 [::1]:18473");
            Assert(ports.Any(p => p is { Protocol: "TCP", LocalAddress: "127.0.0.1", Port: 8080, ProcessId: 4321 }), "IPv4 127.0.0.1:8080");
            Assert(ports.Any(p => p is { Protocol: "UDP", LocalAddress: "0.0.0.0", Port: 5353, ProcessId: 2210 }), "UDP IPv4");
            Assert(ports.Any(p => p is { Protocol: "UDP", LocalAddress: "::1", Port: 5355, ProcessId: 2211 }), "UDP IPv6");
            Assert(!ports.Any(p => p.Port == 5000), "ESTABLISHED row must be excluded");
        });

        test("TryPlanListeningPortRelease refuses multiple owners and captures one confirmed process", () =>
        {
            Assert(!DevToolboxService.TryPlanListeningPortRelease(8080,
                [new ListeningPortInfo("TCP", "127.0.0.1", 8080, 100), new ListeningPortInfo("TCP", "::1", 8080, 200)],
                out _, out var multiple), "two processes on one port must not be killed together");
            Assert(multiple.Contains("2", StringComparison.Ordinal), multiple);

            Assert(!DevToolboxService.TryPlanListeningPortRelease(135,
                [new ListeningPortInfo("TCP", "0.0.0.0", 135, 4)],
                out _, out var system), "PID 4 must be refused");
            Assert(system.Contains("系统", StringComparison.Ordinal), system);

            var child = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 20 127.0.0.1",
                CreateNoWindow = true,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("failed to start fixture process");
            try
            {
                Assert(DevToolboxService.TryPlanListeningPortRelease(9,
                    [new ListeningPortInfo("TCP", "127.0.0.1", 9, child.Id), new ListeningPortInfo("UDP", "0.0.0.0", 9, child.Id)],
                    out var snapshot, out var ready) && snapshot is not null, ready);
                Assert(string.Equals(snapshot!.ProcessName, child.ProcessName, StringComparison.OrdinalIgnoreCase)
                    && snapshot.StartTimeUtc is not null
                    && Path.IsPathFullyQualified(snapshot.ExecutablePath)
                    && !snapshot.IsProtected, "captured listener must keep name, start time and path");
                var mismatched = snapshot with { ProcessName = snapshot.ProcessName + "-replaced" };
                Assert(!SystemDeepCleanerService.TryTerminateProcessSafe(mismatched, out var refused), refused);
                Assert(!child.HasExited, "a mismatched confirmation must not kill the process");
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(); } catch { }
                child.Dispose();
            }
        });

        test("RunEnvironmentDoctor detects tools in isolated temp directory", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-doctor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                File.WriteAllText(Path.Combine(tempRoot, "git.exe"), "");
                File.WriteAllText(Path.Combine(tempRoot, "node.cmd"), "");
                File.WriteAllText(Path.Combine(tempRoot, "claude.exe"), "");

                var checks = DevToolboxService.RunEnvironmentDoctor([tempRoot], includeSystemPath: false);
                var git = checks.Single(c => c.Name == "git");
                var node = checks.Single(c => c.Name == "node");
                var claude = checks.Single(c => c.Name == "claude");
                var codex = checks.Single(c => c.Name == "codex");
                var ssh = checks.Single(c => c.Name == "ssh-keys");

                Assert(git.Status == DoctorCheckStatus.Ok, "git should be Ok");
                Assert(node.Status == DoctorCheckStatus.Ok, "node should be Ok");
                Assert(claude.Status == DoctorCheckStatus.Ok, "claude should be Ok");
                Assert(codex.Status == DoctorCheckStatus.Missing, "codex should be Missing when isolated");
                Assert(ssh.Category == "SSH 凭据", "ssh check should be included");
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });

        test("ProjectEnvProfile validation, copy, and BuildSandboxEnvironment decryption & rejection", () =>
        {
            var profile = new ProjectEnvProfile
            {
                Id = Guid.NewGuid(),
                ProjectPath = @"D:\Projects\Demo",
                Entries =
                [
                    new ProjectEnvEntry { Key = "API_KEY", EncryptedValue = "enc:secret-token", IsSecret = true },
                    new ProjectEnvEntry { Key = "APP_ENV", EncryptedValue = "development", IsSecret = false }
                ]
            };

            profile.Validate();
            var copy = profile.Copy();
            copy.Entries[0].EncryptedValue = "mutated";
            Assert(profile.Entries[0].EncryptedValue == "enc:secret-token", "Copy must deep-clone entries");

            var env = DevToolboxService.BuildSandboxEnvironment(
                profile,
                cipher => cipher.StartsWith("enc:", StringComparison.Ordinal) ? cipher[4..] : throw new InvalidOperationException("bad"));

            Assert(env["API_KEY"] == "secret-token", "secret should be decrypted");
            Assert(env["APP_ENV"] == "development", "non-secret should pass through");

            void ExpectInvalid(Action action, string label)
            {
                var threw = false;
                try { action(); }
                catch (InvalidDataException) { threw = true; }
                Assert(threw, label);
            }

            ExpectInvalid(() =>
            {
                var bad = new ProjectEnvProfile
                {
                    Id = Guid.NewGuid(),
                    ProjectPath = @"D:\Projects\Demo",
                    Entries = [new ProjectEnvEntry { Key = "BAD=KEY", EncryptedValue = "1", IsSecret = false }]
                };
                DevToolboxService.BuildSandboxEnvironment(bad, s => s);
            }, "key with '=' must be rejected");

            ExpectInvalid(() =>
            {
                var hijack = new ProjectEnvProfile
                {
                    Id = Guid.NewGuid(),
                    ProjectPath = @"D:\Projects\Demo",
                    Entries = [new ProjectEnvEntry { Key = "PATH", EncryptedValue = @"C:\evil", IsSecret = false }]
                };
                DevToolboxService.BuildSandboxEnvironment(hijack, s => s);
            }, "PATH hijack must be rejected by default");

            ExpectInvalid(() =>
            {
                var ldPreload = new ProjectEnvProfile
                {
                    Id = Guid.NewGuid(),
                    ProjectPath = @"D:\Projects\Demo",
                    Entries = [new ProjectEnvEntry { Key = "LD_PRELOAD", EncryptedValue = "evil.so", IsSecret = false }]
                };
                DevToolboxService.BuildSandboxEnvironment(ldPreload, s => s);
            }, "LD_PRELOAD hijack must be rejected by default");
        });
    }
}
