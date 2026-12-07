using AgentLauncher.Host.Authority;
using Microsoft.Win32;

namespace AgentLauncher.Host.Tests;

// Installer-side orchestration faults only. Elevation, the fixed SCM writer and
// the real apply entry are never invoked; every launch is a recorded fixture.
internal static class BootstrapProvisioningChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var parent = Directory.CreateDirectory(Path.Combine(scratch, "bootstrap-" + Guid.NewGuid().ToString("N"))).FullName;
        var plan = FreezePlan(Path.Combine(parent, "absent-coordinator"));
        var results = new List<OwnershipCheckResult>();

        Check("F06 bootstrap requires consent, an accepted digest and a reviewable plan before any elevation", evidence =>
        {
            var fixture = new Fixture(plan);
            var noConsent = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, false, fixture.Hooks());
            Require(noConsent.State == "machine-provisioning-required" && noConsent.ExitCode == 11 && noConsent.Error == "ConsentRequired" &&
                fixture.ObserveCalls == 0 && fixture.LaunchCalls == 0 && fixture.FileCalls == 0, "Missing consent reached observation or elevation.");
            var noDigest = BootstrapProvisioning.Provision(NewId(), null, true, fixture.Hooks());
            var badDigest = BootstrapProvisioning.Provision(NewId(), "not-a-digest", true, fixture.Hooks());
            Require(noDigest.State == "invalid-request" && noDigest.ExitCode == 2 && badDigest.State == "invalid-request" &&
                badDigest.ExitCode == 2 && fixture.ObserveCalls == 0 && fixture.LaunchCalls == 0, "A missing or malformed plan digest reached observation.");
            var changed = BootstrapProvisioning.Provision(NewId(), Hash("another plan"), true, fixture.Hooks());
            Require(changed.State == "machine-provisioning-required" && changed.ExitCode == 11 && changed.Error == "PlanChanged" &&
                changed.PlanDigest == plan.PlanDigest && fixture.ObserveCalls == 1 && fixture.LaunchCalls == 0 && fixture.FileCalls == 0,
                "A re-observed plan that no longer matches consent was accepted or written.");
            var blockedPlan = plan with { Plan = plan.Plan with { State = "blocked",
                Blockers = [new PlanBlocker("RecoveryRequired", "coordination-store", "synthetic")] } };
            var blockedFixture = new Fixture(blockedPlan);
            var blocked = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, blockedFixture.Hooks());
            Require(blocked.State == "recovery-required" && blocked.ExitCode == 4 && blocked.Error == "OwnerRecoveryRequired" &&
                blocked.Blockers.Length == 1 && blocked.Blockers[0].Code == "RecoveryRequired" &&
                blockedFixture.LaunchCalls == 0 && blockedFixture.FileCalls == 0, "A blocked plan was launched or lost its blockers.");
            evidence["refusals"] = new[] { "consent", "digest", "changed", "blocked" };
        });

        Check("F06 bootstrap refuses elevated and non-interactive sessions without observing or launching", evidence =>
        {
            var elevatedFixture = new Fixture(plan) { Elevated = true };
            var elevated = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, elevatedFixture.Hooks());
            Require(elevated.State == "invalid-request" && elevated.ExitCode == 2 && elevated.Error == "ElevatedContextRefused" &&
                elevatedFixture.ObserveCalls == 0 && elevatedFixture.LaunchCalls == 0 && elevatedFixture.FileCalls == 0,
                "An elevated session was allowed to drive installer provisioning.");
            var consoleFixture = new Fixture(plan) { Interactive = false };
            var console = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, consoleFixture.Hooks());
            Require(console.State == "machine-provisioning-required" && console.ExitCode == 11 &&
                console.Error == "InteractiveSessionRequired" && consoleFixture.ObserveCalls == 0 &&
                consoleFixture.LaunchCalls == 0 && consoleFixture.FileCalls == 0, "A non-interactive session could request UAC.");
            evidence["elevatedRefused"] = true;
            evidence["nonInteractiveRefused"] = true;
        });

        Check("F06 bootstrap pins the plan bytes and launches the fixed helper exactly once", evidence =>
        {
            var operationId = NewId();
            string? planPath = null;
            var fixture = new Fixture(plan)
            {
                Helper = @"C:\stage\AgentLauncher.Host.exe",
                OnLaunch = (executable, workingDirectory, arguments) =>
                {
                    Require(executable == @"C:\stage\AgentLauncher.Host.exe" && workingDirectory == AppContext.BaseDirectory,
                        "The helper executable or working directory was not the packaged entry.");
                    Require(arguments.Count == 9 && arguments.SequenceEqual(new[] { "authority", "apply", "--plan", arguments[3],
                        "--plan-digest", plan.PlanDigest, "--operation-id", operationId, "--accept-plan" }),
                        "The helper argument vector was not the fixed apply contract.");
                    planPath = arguments[3];
                    Require(!string.Equals(Path.GetDirectoryName(planPath), AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase),
                        "The plan file must not live beside the packaged entry.");
                    var writeBlocked = false;
                    try { using var _ = new FileStream(planPath!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                    catch (IOException) { writeBlocked = true; }
                    Require(writeBlocked, "The pinned plan file accepted a same-user rewrite during launch.");
                    var staged = AuthorityJson.Read<AuthorityPlanResult>(File.ReadAllBytes(planPath!));
                    Require(staged.PlanDigest == plan.PlanDigest && staged.Plan.State == "reviewable",
                        "The elevated helper would not read the accepted frozen plan.");
                },
            };
            var result = BootstrapProvisioning.Provision(operationId, plan.PlanDigest, true, fixture.Hooks());
            Require(result.State == "machine-provisioning-requested" && result.ExitCode == 0 && result.HelperExitCode == 0 &&
                result.PlanDigest == plan.PlanDigest && result.StatusState == "observed" && fixture.LaunchCalls == 1 &&
                fixture.StatusCalls == 1, "A single accepted launch did not return the original-user receipt.");
            Require(planPath is not null && !File.Exists(planPath), "The pinned plan file survived the launch window.");
            evidence["launchCount"] = fixture.LaunchCalls;
            evidence["planPinned"] = true;
        });

        Check("F06 bootstrap maps UAC denial and helper failure without replay", evidence =>
        {
            var cancelledFixture = new Fixture(plan) { Launch = new("cancelled", null, "Win32:1223") };
            var cancelled = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, cancelledFixture.Hooks());
            Require(cancelled.State == "machine-provisioning-required" && cancelled.ExitCode == 11 &&
                cancelled.Error == "UacDeclined" && cancelled.HelperExitCode is null &&
                cancelledFixture.LaunchCalls == 1 && cancelledFixture.StatusCalls == 0,
                "A declined UAC prompt was retried, reported as success or queried as a receipt.");
            var failedFixture = new Fixture(plan) { Launch = new("exited", 4, null) };
            var failed = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, failedFixture.Hooks());
            Require(failed.State == "recovery-required" && failed.ExitCode == 4 && failed.Error == "HelperExit:4" &&
                failedFixture.LaunchCalls == 1 && failedFixture.StatusCalls == 0,
                "A helper recovery exit was not preserved.");
            var unexpectedFixture = new Fixture(plan) { Launch = new("exited", 5, null) };
            var unexpected = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, unexpectedFixture.Hooks());
            Require(unexpected.State == "recovery-required" && unexpected.ExitCode == 4 && unexpected.Error == "HelperExit:5",
                "An unexpected helper exit was reported as installable.");
            var statusThrowFixture = new Fixture(plan) { StatusThrows = true };
            var statusThrow = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, statusThrowFixture.Hooks());
            Require(statusThrow.State == "machine-provisioning-requested" && statusThrow.ExitCode == 0 &&
                statusThrow.StatusError == "StatusUnavailable", "An advisory status failure overrode the helper receipt.");
            evidence["denialMapped"] = true;
            evidence["helperFailures"] = new[] { 4, 5 };
        });

        Check("F06 bootstrap refuses an unpackaged entry without requesting elevation", evidence =>
        {
            var missingFixture = new Fixture(plan) { Helper = null };
            var missing = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, missingFixture.Hooks());
            var wrongFixture = new Fixture(plan) { Helper = @"C:\stage\dotnet.exe" };
            var wrong = BootstrapProvisioning.Provision(NewId(), plan.PlanDigest, true, wrongFixture.Hooks());
            Require(missing.State == "machine-provisioning-required" && missing.Error == "PackagedEntryRequired" &&
                wrong.Error == "PackagedEntryRequired" && missingFixture.LaunchCalls == 0 && wrongFixture.LaunchCalls == 0 &&
                missingFixture.FileCalls == 0 && wrongFixture.FileCalls == 0, "An unpackaged entry could reach elevation.");
            evidence["unpackagedRefused"] = true;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> test)
        {
            var evidence = new Dictionary<string, object?> { ["syntheticSoftwareEvidence"] = true };
            try { test(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private sealed class Fixture(AuthorityPlanResult plan)
    {
        internal string? Helper { get; init; } = @"C:\stage\AgentLauncher.Host.exe";
        internal bool Elevated { get; init; }
        internal bool Interactive { get; init; } = true;
        internal bool StatusThrows { get; init; }
        internal BootstrapLaunch Launch { get; init; } = new("exited", 0, null);
        internal Action<string, string, IReadOnlyList<string>>? OnLaunch { get; init; }
        internal int ObserveCalls { get; private set; }
        internal int LaunchCalls { get; private set; }
        internal int FileCalls { get; private set; }
        internal int StatusCalls { get; private set; }

        internal BootstrapHooks Hooks() => new()
        {
            ObservePlan = () => { ObserveCalls++; return plan; },
            CreatePlanFile = (content, operationId) =>
            {
                FileCalls++;
                return BootstrapPlanFile.Create(content, operationId);
            },
            IsElevated = () => Elevated,
            IsInteractive = () => Interactive,
            ResolveHelperExecutable = () => Helper,
            LaunchElevated = (executable, workingDirectory, arguments) =>
            {
                LaunchCalls++;
                OnLaunch?.Invoke(executable, workingDirectory, arguments);
                return Launch;
            },
            ObserveStatus = operationId =>
            {
                StatusCalls++;
                if (StatusThrows) throw new InvalidOperationException("synthetic status failure");
                return new("observed", "identity-unverified", null);
            },
        };
    }

    private static AuthorityPlanResult FreezePlan(string absentCoordinator)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", false);
        var machineGuid = cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var payload = Path.Combine(Path.GetDirectoryName(absentCoordinator)!, "synthetic-payload-not-deployed");
        var plan = AuthorityPlanning.Create("provision", new(Environment.MachineName, machineGuid), NativeIdentity.Current().UserSid,
            FixedCoordinationStore.ObserveForPlanAt(absentCoordinator), new ServiceObservation("absent", "Win32:1060"),
            new PayloadObservation("Observed", Hash("synthetic payload"), Hash("synthetic manifest"), payload,
                Path.Combine(payload, "payload-manifest.json"), "admin-reviewed-digest", 9, 1024, null,
                "Synthetic static observation for installer orchestration; no runtime, service, administrator or protected-directory proof."));
        Require(plan.Plan.State == "reviewable" && plan.Plan.Blockers.IsEmpty, "Isolated fixture did not freeze a reviewable absent plan.");
        return plan;
    }

    private static string NewId() => Guid.NewGuid().ToString("D");
    private static string Hash(string value) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
