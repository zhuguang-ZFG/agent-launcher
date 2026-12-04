using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class SecurityCenterChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("H2.7 security snapshot preserves unknown protection and query errors", () =>
        {
            WithFixture(fixture =>
            {
                fixture.Snapshot = new(DateTimeOffset.UtcNow, null, [], [], [], [], ["Defender access denied"]);
                var snapshot = fixture.Service.ReadSnapshotAsync().GetAwaiter().GetResult();
                Require(snapshot.Defender is null && snapshot.Errors.Length == 1 && snapshot.FirewallProfiles.Length == 0, "query failure must not become a healthy or disabled zero value");
            });
        });
        test("H2.7 custom scan passes exact argv and persists real nonzero failure", () =>
        {
            WithFixture(fixture =>
            {
                var path = Path.Combine(fixture.Root, "';$(do-not-run); files"); Directory.CreateDirectory(path);
                fixture.ScanResult = new(2, "Scan failed: service disabled", "0x800106ba");
                var result = fixture.Service.ScanAsync(SecurityScanKind.Custom, path).GetAwaiter().GetResult();
                var command = fixture.Commands.Single(command => command.Arguments.Contains("-File"));
                Require(command.Arguments.SequenceEqual(new[] { "-Scan", "-ScanType", "3", "-File", path, "-DisableRemediation" }), "scan target must remain a single literal argument");
                Require(result.ExitCode == 2 && result.Outcome == SecurityScanOutcome.NeedsAttention && result.Output.Contains("0x800106ba", StringComparison.Ordinal), "preserve failure evidence");
                Require(fixture.Service.ReadScanHistory().Single() == result, "persist the actual scan result");
            });
        });
        test("H2.7 scan zero exit does not claim no threats and invalid target never starts", () =>
        {
            WithFixture(fixture =>
            {
                Reject(() => fixture.Service.ScanAsync(SecurityScanKind.Custom, "relative").GetAwaiter().GetResult());
                Require(fixture.Commands.Count == 0, "invalid target must not start a command");
                var result = fixture.Service.ScanAsync(SecurityScanKind.Quick, null).GetAwaiter().GetResult();
                Require(result.Outcome == SecurityScanOutcome.Completed && result.Summary.Contains("已按系统策略处理", StringComparison.Ordinal), "exit zero includes remediated threats");
            });
        });
        test("H2.7 scan cancellation remains pending until owned scan exits and prevents overlapping starts", () =>
        {
            WithFixture(fixture =>
            {
                var pending = new TaskCompletionSource<SecurityCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                fixture.ScanTask = pending.Task;
                var scan = fixture.Service.ScanAsync(SecurityScanKind.Quick, null);
                Reject(() => fixture.Service.ScanAsync(SecurityScanKind.Quick, null).GetAwaiter().GetResult());
                fixture.Service.CancelScanAsync().GetAwaiter().GetResult();
                Require(!scan.IsCompleted && fixture.Commands.Any(command => command.Arguments.SequenceEqual(new[] { "-Scan", "-Cancel" })), "cancellation command cannot fabricate completed scan");
                pending.SetResult(new(0, "scan process ended", ""));
                var result = scan.GetAwaiter().GetResult();
                Require(result.Outcome == SecurityScanOutcome.FinishedAfterCancelRequest, "cancel request must not become a clean scan");
                Reject(() => fixture.Service.CancelScanAsync().GetAwaiter().GetResult());
            });
        });
        test("H2.7 firewall preview is read only and hostile program text travels as JSON data", () =>
        {
            WithFixture(fixture =>
            {
                var path = fixture.CreateExecutable("应用';$(do-not-run).exe");
                var plan = fixture.Service.PreviewAddRuleAsync(path, "Outbound", "Block", "Private").GetAwaiter().GetResult();
                Require(!Directory.Exists(fixture.Records) && fixture.Mutations == 0, "preview must not write a receipt or mutate firewall");
                fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                var command = fixture.Commands.Last();
                var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
                Require(!script.Contains(path, StringComparison.Ordinal) && command.Input is not null, "user path cannot be interpolated into script");
                using var input = JsonDocument.Parse(command.Input!);
                Require(input.RootElement.GetProperty("Rule").GetProperty("Program").GetString() == path, "JSON data preserves exact program text");
                Require(fixture.SawPreparedReceipt, "write rollback evidence before requesting mutation");
            });
        });
        test("H2.7 firewall apply and rollback preserve prior state and reject later drift", () =>
        {
            WithFixture(fixture =>
            {
                var plan = fixture.Service.PreviewAddRuleAsync(fixture.CreateExecutable("one.exe"), "Outbound", "Block", "Private").GetAwaiter().GetResult();
                var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                Require(receipt.Phase == "Applied" && fixture.State != "null", "must read back applied state");
                fixture.State = "{\"externallyChanged\":true}";
                Reject(() => fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult());
                Require(fixture.State.Contains("externallyChanged", StringComparison.Ordinal), "rollback cannot overwrite external changes");
                fixture.State = receipt.ResultStateJson!;
                var rolledBack = fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult();
                Require(rolledBack.Phase == "RolledBack" && fixture.State == "null", "rollback removes only this exact created rule");
                Reject(() => fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult());
            });
        });
        test("H2.7 firewall preview conflict and unauthorized execution never report success", () =>
        {
            WithFixture(fixture =>
            {
                var plan = fixture.Service.PreviewAddRuleAsync(fixture.CreateExecutable("two.exe"), "Inbound", "Allow", "Public").GetAwaiter().GetResult();
                fixture.Administrator = false;
                Reject(() => fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult());
                Require(fixture.Mutations == 0 && !Directory.Exists(fixture.Records), "permission denied must stop before mutation");
                fixture.Administrator = true; fixture.State = "{\"alreadyExists\":true}";
                Reject(() => fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult());
                Require(fixture.Service.ReadFirewallHistory().Single().Phase == "Unconfirmed", "retain evidence without a false applied result");
            });
        });
        foreach (var interruption in new[] { "after-rollback-intent", "after-firewall-rollback" })
            test("H2.7 firewall interrupted rollback resumes from " + interruption, () => WithFixture(fixture =>
            {
                var plan = fixture.Service.PreviewAddRuleAsync(fixture.CreateExecutable("retry.exe"), "Outbound", "Block", "Private").GetAwaiter().GetResult();
                var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                fixture.Service.FaultInjector = phase => { if (phase == interruption) throw new IOException("injected rollback interruption"); };
                Reject(() => fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult());
                var pending = fixture.Service.ReadFirewallHistory().Single();
                Require(pending.Phase == "RollingBack", "persist intent before touching the firewall");
                Require(fixture.State == (interruption == "after-rollback-intent" ? receipt.ResultStateJson : plan.ExpectedStateJson), "interrupt at the intended boundary");
                var restarted = fixture.CreateService();
                var restored = restarted.RollbackFirewallAsync(pending).GetAwaiter().GetResult();
                Require(restored.Phase == "RolledBack" && fixture.State == plan.ExpectedStateJson, "fresh service must finish the original rollback");
                Require(fixture.Mutations == 2 && fixture.SawRollbackIntent, "perform exactly one apply and one system rollback, with durable intent visible");
            }));
        test("H2.7 interrupted firewall rollback rejects external edits and unknown readback", () => WithFixture(fixture =>
        {
            var plan = fixture.Service.PreviewAddRuleAsync(fixture.CreateExecutable("drift.exe"), "Outbound", "Block", "Private").GetAwaiter().GetResult();
            var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
            fixture.Service.FaultInjector = phase => { if (phase == "after-firewall-rollback") throw new IOException("injected interruption"); };
            Reject(() => fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult());
            var pending = fixture.Service.ReadFirewallHistory().Single(); var restarted = fixture.CreateService();
            fixture.State = "{\"externallyChanged\":true}";
            Reject(() => restarted.RollbackFirewallAsync(pending).GetAwaiter().GetResult());
            Require(fixture.State.Contains("externallyChanged", StringComparison.Ordinal) && fixture.Mutations == 2, "never replace unrelated state during retry");
            fixture.State = plan.ExpectedStateJson; fixture.TargetReadFails = true;
            Reject(() => restarted.RollbackFirewallAsync(pending).GetAwaiter().GetResult());
            Require(restarted.ReadFirewallHistory().Single().Phase == "RollingBack", "failed readback cannot complete the receipt");
            fixture.TargetReadFails = false;
            Require(restarted.RollbackFirewallAsync(pending).GetAwaiter().GetResult().Phase == "RolledBack" && fixture.Mutations == 2, "known original state finishes without a second rollback mutation");
        }));
        test("H2.7 applied firewall receipt cannot adopt original state without rollback intent", () => WithFixture(fixture =>
        {
            var plan = fixture.Service.PreviewAddRuleAsync(fixture.CreateExecutable("external-restore.exe"), "Outbound", "Block", "Private").GetAwaiter().GetResult();
            var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult(); fixture.State = plan.ExpectedStateJson;
            Reject(() => fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult());
            Require(fixture.Service.ReadFirewallHistory().Single().Phase == "Applied" && fixture.Mutations == 1, "do not convert an external change into successful rollback");
        }));
        test("H2.7 administrator security launch explicitly carries the current data directory", () =>
        {
            var start = SecurityCenterService.CreateAdministratorStartInfo();
            Require(start.UseShellExecute && start.Verb == "runas" && start.Arguments.Length == 0, "use structured shell elevation without concatenated arguments");
            Require(start.ArgumentList.SequenceEqual(new[] { "--security-center", "--data-directory", Store.Root }), "elevated safety history must use the current resolved data directory");
        });
        test("H2.7 firewall rejects arbitrary names actions stale previews and modified receipts", () =>
        {
            WithFixture(fixture =>
            {
                var path = fixture.CreateExecutable("three.exe");
                Reject(() => fixture.Service.PreviewRemoveRuleAsync("system-rule").GetAwaiter().GetResult());
                Reject(() => fixture.Service.PreviewAddRuleAsync(path, "Outbound", "Block; calc", "Any").GetAwaiter().GetResult());
                Require(fixture.Commands.Count == 0, "invalid arguments must never reach PowerShell");
                var plan = fixture.Service.PreviewAddRuleAsync(path, "Outbound", "Block", "Any").GetAwaiter().GetResult();
                Reject(() => fixture.Service.ExecuteFirewallPlanAsync(plan with { CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-11) }).GetAwaiter().GetResult());
                Reject(() => fixture.Service.ExecuteFirewallPlanAsync(plan with { TargetName = "system-rule" }).GetAwaiter().GetResult());
                var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                Reject(() => fixture.Service.RollbackFirewallAsync(receipt with { ResultStateJson = "null" }).GetAwaiter().GetResult());
                Require(fixture.Mutations == 1, "tampered receipt must not invoke rollback");
            });
        });
        test("H2.7 firewall profile rollback restores exact prior local state", () =>
        {
            WithFixture(fixture =>
            {
                fixture.State = "{\"Name\":\"Private\",\"Enabled\":\"NotConfigured\"}";
                var plan = fixture.Service.PreviewEnableProfileAsync("Private").GetAwaiter().GetResult();
                var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                Require(fixture.State.Contains("True", StringComparison.Ordinal), "enabled local profile");
                fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult();
                Require(fixture.State == plan.ExpectedStateJson, "restore NotConfigured rather than coercing it to False");
            });
        });
        test("H2.7 removing an owned application rule can restore its exact original definition", () =>
        {
            WithFixture(fixture =>
            {
                var path = fixture.CreateExecutable("remove.exe");
                var rule = new SecurityFirewallRule("AgentLauncher.Security." + Guid.NewGuid().ToString("N"), "AgentLauncher · remove.exe", path, "Inbound", "Allow", "Domain", "True");
                fixture.State = JsonSerializer.Serialize(rule, Store.Json);
                var original = fixture.State;
                var plan = fixture.Service.PreviewRemoveRuleAsync(rule.Name).GetAwaiter().GetResult();
                var receipt = fixture.Service.ExecuteFirewallPlanAsync(plan).GetAwaiter().GetResult();
                Require(fixture.State == "null", "remove only the selected owned rule");
                fixture.Service.RollbackFirewallAsync(receipt).GetAwaiter().GetResult();
                Require(fixture.State == original, "restore the full supported original rule");
            });
        });
        test("H2.7 scan evidence redacts credential-shaped tool output", () =>
        {
            WithFixture(fixture =>
            {
                const string secret = "sk-12345678901234567890";
                fixture.ScanResult = new(2, "Error reading " + secret, "Authorization: Bearer test-secret-12345678");
                var result = fixture.Service.ScanAsync(SecurityScanKind.Quick, null).GetAwaiter().GetResult();
                Require(!result.Output.Contains(secret, StringComparison.Ordinal) && !result.Output.Contains("test-secret-12345678", StringComparison.Ordinal), "scan errors must not persist tokens");
                Require(fixture.Service.ReadScanHistory().Single().Output.Contains("REDACTED", StringComparison.Ordinal), "persist redacted output while retaining exit code");
            });
        });
    }

    private sealed class Fixture
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-security-" + Guid.NewGuid().ToString("N"));
        public string Records => Path.Combine(Root, "records");
        public SecurityCenterService Service { get; }
        public List<SecurityCommand> Commands { get; } = [];
        public SecurityCenterSnapshot Snapshot { get; set; } = new(DateTimeOffset.UtcNow, null, [], [], [], [], []);
        public SecurityCommandResult ScanResult { get; set; } = new(0, "scan completed", "");
        public Task<SecurityCommandResult>? ScanTask { get; set; }
        public bool Administrator { get; set; } = true;
        public string State { get; set; } = "null";
        public int Mutations { get; private set; }
        public bool SawPreparedReceipt { get; private set; }
        public bool SawRollbackIntent { get; private set; }
        public bool TargetReadFails { get; set; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Service = CreateService();
        }
        public SecurityCenterService CreateService() => new(RunAsync, () => Administrator, () => Path.Combine(Root, "MpCmdRun.exe"), Records);
        public string CreateExecutable(string name) { var path = Path.Combine(Root, name); File.WriteAllBytes(path, []); return path; }
        private Task<SecurityCommandResult> RunAsync(SecurityCommand command, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            if (command.Arguments.Contains("-Cancel")) return Task.FromResult(new SecurityCommandResult(0, "cancel requested", ""));
            if (command.Arguments.Contains("-Scan")) return ScanTask ?? Task.FromResult(ScanResult);
            var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
            if (script.Contains("# security-snapshot", StringComparison.Ordinal)) return Task.FromResult(new SecurityCommandResult(0, JsonSerializer.Serialize(Snapshot, Store.Json), ""));
            if (TargetReadFails) return Task.FromResult(new SecurityCommandResult(1, "", "target readback failed"));
            if (!script.Contains("# security-mutation", StringComparison.Ordinal)) return Task.FromResult(new SecurityCommandResult(0, State, ""));
            using var document = JsonDocument.Parse(command.Input!); var data = document.RootElement;
            var rollback = data.GetProperty("Rollback").GetBoolean();
            if (rollback && data.GetProperty("AllowCompletedRollback").GetBoolean() && data.GetProperty("OriginalState").GetString() == State)
                return Task.FromResult(new SecurityCommandResult(0, State, ""));
            if (data.GetProperty("ExpectedState").GetString() != State) return Task.FromResult(new SecurityCommandResult(1, "", "target changed"));
            SawPreparedReceipt |= Directory.Exists(Records) && Directory.EnumerateFiles(Records, "firewall-*.json").Any(path => Store.Read<SecurityFirewallReceipt>(path)?.Phase == "Prepared");
            SawRollbackIntent |= rollback && Directory.Exists(Records) && Directory.EnumerateFiles(Records, "firewall-*.json").Any(path => Store.Read<SecurityFirewallReceipt>(path)?.Phase == "RollingBack");
            Mutations++;
            if (rollback) State = data.GetProperty("OriginalState").GetString()!;
            else if (data.GetProperty("Kind").GetString() == "Profile") State = "{\"Name\":\"Private\",\"Enabled\":\"True\"}";
            else if (data.GetProperty("Operation").GetString() == "RemoveApplicationRule") State = "null";
            else State = data.GetProperty("Rule").GetRawText();
            return Task.FromResult(new SecurityCommandResult(0, State, ""));
        }
    }

    private static void WithFixture(Action<Fixture> action)
    {
        var fixture = new Fixture();
        try { action(fixture); }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return; }
        throw new InvalidOperationException("Expected operation to reject.");
    }
}
