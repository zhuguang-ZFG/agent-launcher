using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32;

namespace AgentLauncher.Host.Tests;

// Synthetic orchestration faults only. These sessions never install or start SCM
// services and cannot supply native payload/registration/administrator proofs.
internal static class ProvisioningApplyChecks
{
    private static readonly string[] Steps = ["create-original", "begin-payload", "stage-payload", "commit-payload",
        "begin-scm", "register-service", "commit-scm", "prepare-handoff", "start-service"];

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, "apply-" + Guid.NewGuid().ToString("N"))).FullName;
        var plan = FreezePlan(Path.Combine(root, "absent-store"));
        var results = new List<OwnershipCheckResult>();

        Check("F06 first apply requires the exact accepted plan before observation or effects", () =>
        {
            var requests = new (AuthorityPlanResult Plan, string Id, string Accepted)[]
            {
                (plan, NewId(), Hash("another plan")), (plan, "not-an-id", plan.PlanDigest),
                (plan with { PlanDigest = Hash("changed") }, NewId(), Hash("changed")),
                (plan with { AuthorityReady = true }, NewId(), plan.PlanDigest),
                (plan with { Plan = plan.Plan with { State = "blocked" } }, NewId(), plan.PlanDigest),
            };
            foreach (var request in requests)
            {
                var backend = new Fixture();
                var outcome = HostAuthority.ApplyProvisioningForTest(request.Plan, request.Id, request.Accepted, backend);
                Require(outcome.State == "recovery-required" && outcome.FailedStage == "validate-request" &&
                    !outcome.OutcomeUnknown && backend.Calls.Count == 0, "Unaccepted or invalid input reached an observation or mutation.");
            }
        });

        Check("F06 first apply stages and hands off once without claiming service readiness", () =>
        {
            var backend = new Fixture();
            var operationId = NewId();
            var outcome = Apply(backend, operationId);
            Require(backend.Calls.SequenceEqual(new[] { "read-original" }.Concat(Steps).Append("dispose")), "First apply violated intent/effect/publication/handoff order.");
            Require(outcome.State == "start-requested" && outcome.OperationId == operationId && outcome.PlanDigest == plan.PlanDigest &&
                outcome.OriginalPhase is null && !outcome.QueryOnly && !outcome.AuthorityReady && !outcome.ExecutionAvailable &&
                backend.StartCalls == 1 && backend.Disposals == 1 && backend.Handles == 0 && backend.Original?.Phase == "handoff-pending",
                "A start request was replayed, leaked custody or became a provisioned/readiness receipt.");
        });

        Check("F06 first apply fault at every boundary stops effects and preserves query only replay", () =>
        {
            foreach (var step in Steps)
            foreach (var afterEffect in new[] { false, true })
            {
                var backend = new Fixture { FaultAt = step, AfterEffect = afterEffect };
                var operationId = NewId();
                var outcome = Apply(backend, operationId);
                var expected = Steps.Take(Array.IndexOf(Steps, step) + 1);
                Require(backend.Calls.Where(Steps.Contains).SequenceEqual(expected), "A failed step allowed later effects or was attempted twice.");
                Require(outcome.State == "recovery-required" && outcome.FailedStage == step && outcome.OutcomeUnknown &&
                    outcome.OriginalPhase is null && !outcome.AuthorityReady && !outcome.ExecutionAvailable &&
                    backend.Handles == 0 && backend.Disposals == 1, "A partial/uncertain result lost recovery classification or retained handles.");
                if (backend.Original is not { } original) continue;
                var bytes = AuthorityJson.Bytes(original);
                var starts = backend.StartCalls;
                backend.FaultAt = null;
                backend.Calls.Clear();
                var repeat = Apply(backend, operationId);
                Require(repeat.QueryOnly && repeat.OriginalPhase == original.Phase && backend.Calls.SequenceEqual(["read-original"]) &&
                    starts == backend.StartCalls && bytes.SequenceEqual(AuthorityJson.Bytes(backend.Original!)),
                    "A repeat request resumed an uncertain effect or changed the original record.");
            }
        });

        Check("F06 first apply reads every original phase without creating restarting or repairing", () =>
        {
            foreach (var phase in new[] { "intent-recorded", "payload-staging-intent", "payload-staged", "scm-create-intent",
                "service-configured", "handoff-pending", "service-owned", "provisioned" })
            {
                var operationId = NewId();
                var backend = new Fixture { Original = Intent(plan, operationId) with { Phase = phase } };
                var before = AuthorityJson.Bytes(backend.Original);
                var outcome = Apply(backend, operationId);
                Require(outcome.State == "original-operation-observed" && outcome.QueryOnly && outcome.OriginalPhase == phase &&
                    !outcome.AuthorityReady && !outcome.ExecutionAvailable && backend.Calls.SequenceEqual(["read-original"]) &&
                    before.SequenceEqual(AuthorityJson.Bytes(backend.Original!)), "Reading an original phase executed a repair/start or invented health.");
            }
        });

        Check("F06 first apply refuses conflicting original identity and frozen plan without writes", () =>
        {
            var operationId = NewId();
            var original = Intent(plan, operationId);
            var conflicts = new[] { original with { OperationId = NewId() }, original with { PlanDigest = Hash("other") },
                original with { SchemaVersion = 1 }, original with { Phase = "PRIVATE-INVALID-PHASE" },
                original with { FrozenPlan = plan.Plan with { Changes = ["PRIVATE-CHANGED-PLAN"] } } };
            foreach (var conflict in conflicts)
            {
                var backend = new Fixture { Original = conflict };
                var before = AuthorityJson.Bytes(conflict);
                var outcome = Apply(backend, operationId);
                Require(outcome.State == "recovery-required" && !outcome.QueryOnly && outcome.FailedStage == "read-original" &&
                    !outcome.OutcomeUnknown && backend.Calls.SequenceEqual(["read-original"]) &&
                    before.SequenceEqual(AuthorityJson.Bytes(backend.Original!)), "A conflicting original was adopted or mutated.");
            }
        });

        Check("F06 first apply unavailable original never falls through to fresh creation", () =>
        {
            foreach (var error in new Exception[] { new IOException("PRIVATE-LOCK"), new UnauthorizedAccessException("PRIVATE-ACL"),
                new ContractError("OwnerRecoveryRequired", "PRIVATE-RECORD"), new OperationCanceledException("PRIVATE-CANCEL") })
            {
                var backend = new Fixture { FaultAt = "read-original", Fault = error };
                var outcome = Apply(backend, NewId());
                Require(outcome.State == "recovery-required" && outcome.FailedStage == "read-original" &&
                    !outcome.OutcomeUnknown && backend.Calls.SequenceEqual(["read-original"]), "An unreadable/busy original became an empty environment.");
                Require(!Encoding.UTF8.GetString(AuthorityJson.Bytes(outcome)).Contains("PRIVATE-", StringComparison.Ordinal), "A fault disclosed raw paths or exception text.");
            }
        });

        Check("F06 first apply SCM refusal retains original stage and prevents handoff or start", () =>
        {
            foreach (var install in new[]
            {
                new CoordinatorServiceInstallResult("recovery-required", "PRIVATE-SCM", 1073, "create", false),
                new CoordinatorServiceInstallResult("recovery-required", "PRIVATE-SCM", 5, "security", true),
                new CoordinatorServiceInstallResult("created-stopped", null, null, null, true, true),
                new CoordinatorServiceInstallResult("created-stopped", "PRIVATE-INCONSISTENT", null, null, true),
            })
            {
                var backend = new Fixture { Install = install };
                var outcome = Apply(backend, NewId());
                Require(outcome.State == "recovery-required" && outcome.FailedStage == "register-service" &&
                    outcome.NativeError == install.NativeError && backend.StartCalls == 0 && backend.Original?.Phase == "scm-create-intent" &&
                    backend.Handles == 0 && backend.Disposals == 1 && !backend.Calls.Contains("commit-scm"), "SCM refusal advanced or cleaned away uncertain state.");
                Require(!Encoding.UTF8.GetString(AuthorityJson.Bytes(outcome)).Contains("PRIVATE-", StringComparison.Ordinal), "SCM diagnostics escaped the fixed outcome.");
            }
        });

        Check("F06 first apply failed or uncertain startup stays nonready and never retries", () =>
        {
            foreach (var start in new[]
            {
                new CoordinatorServiceStartResult("recovery-required", "ServiceStartFailed", 1056, true),
                new CoordinatorServiceStartResult("recovery-required", "ServiceStartOutcomeUnknown", null, true),
                new CoordinatorServiceStartResult("start-requested", null, null, true, true, true),
                new CoordinatorServiceStartResult("start-requested", null, null, false),
                new CoordinatorServiceStartResult("PRIVATE-STATE", "PRIVATE-ERROR", null, true),
            })
            {
                var backend = new Fixture { Start = start };
                var operationId = NewId();
                var outcome = Apply(backend, operationId);
                Require(outcome.State == "recovery-required" && outcome.FailedStage == "start-service" && outcome.OutcomeUnknown &&
                    outcome.NativeError == start.NativeError && !outcome.AuthorityReady && !outcome.ExecutionAvailable &&
                    backend.StartCalls == 1 && backend.Handles == 0, "A failed/invalid startup response became ready or triggered another start.");
                Require(Apply(backend, operationId).QueryOnly && backend.StartCalls == 1, "Startup was replayed after the lease was gone.");
            }
        });

        Check("F06 first apply cleanup faults cannot report success or hide the original failed step", () =>
        {
            foreach (var fault in new[] { false, true })
            {
                var backend = new Fixture { CleanupFault = true, FaultAt = fault ? "commit-scm" : null };
                var outcome = Apply(backend, NewId());
                Require(outcome.State == "recovery-required" && outcome.CleanupFailed && outcome.OutcomeUnknown &&
                    outcome.FailedStage == (fault ? "commit-scm" : "cleanup") && backend.Handles == 0 && backend.Disposals == 1,
                    "Cleanup failure became success, erased the primary stage or retried disposal.");
            }
        });

        Check("F06 first apply cancellation after an effect remains recovery required with no replay", () =>
        {
            foreach (var step in Steps)
            {
                var backend = new Fixture { FaultAt = step, AfterEffect = true, Fault = new OperationCanceledException("PRIVATE-CANCELLED") };
                var operationId = NewId();
                var outcome = Apply(backend, operationId);
                Require(outcome.State == "recovery-required" && outcome.OutcomeUnknown && outcome.Error == "HostCommandOutcomeUnknown" &&
                    outcome.FailedStage == step && backend.Handles == 0 && !outcome.AuthorityReady && !outcome.ExecutionAvailable,
                    "An exception after an effect was reported as confirmed cancellation or lost custody cleanup.");
                var starts = backend.StartCalls;
                backend.FaultAt = null;
                Require(Apply(backend, operationId).QueryOnly && starts == backend.StartCalls, "Cancellation replayed the original effect.");
            }
        });

        Check("F06 first apply fatal memory fault propagates after cleanup without replacement", () =>
        {
            var fault = new OutOfMemoryException("synthetic fatal fault");
            var backend = new Fixture { FaultAt = "stage-payload", Fault = fault, AfterEffect = true, CleanupFault = true };
            try { Apply(backend, NewId()); throw new InvalidOperationException("Fatal error was swallowed."); }
            catch (OutOfMemoryException error)
            {
                Require(ReferenceEquals(error, fault) && backend.Handles == 0 && backend.Disposals == 1 &&
                    !backend.Calls.Contains("commit-payload"), "Cleanup replaced the fatal error or let execution continue.");
            }
        });

        Check("F06 fixed first apply rejects synthetic paths without reaching machine creation", () =>
        {
            var registry = ContractRegistry.Load(schemaDirectory);
            var outcome = HostAuthority.ApplyFixedProvisioning(plan, NewId(), plan.PlanDigest, registry, "0.1.0-alpha.1");
            Require(outcome.State == "recovery-required" && outcome.FailedStage == "read-original" &&
                !outcome.OutcomeUnknown && !Directory.Exists(plan.Plan.CoordinationStore.Path), "The production entry accepted a synthetic path/backend.");
        });
        return results;

        ProvisioningApplyResult Apply(Fixture backend, string operationId) => HostAuthority.ApplyProvisioningForTest(plan, operationId, plan.PlanDigest, backend);
        void Check(string name, Action action)
        {
            try { action(); results.Add(new(name, true, null, new Dictionary<string, object?> { ["fixtureKind"] = "synthetic-apply-faults-no-native-deployment" })); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.GetType().Name + ": " + error.Message, new Dictionary<string, object?>())); }
        }
    }

    private sealed class Fixture : IProvisioningApplyBackend, IProvisioningApplySession
    {
        internal readonly List<string> Calls = [];
        internal string? FaultAt;
        internal bool AfterEffect;
        internal Exception Fault = new IOException("PRIVATE-UNCERTAIN-EFFECT");
        internal bool CleanupFault;
        internal int Handles;
        internal int Disposals;
        internal int StartCalls;
        internal MachineProvisioningIntent? Original;
        internal CoordinatorServiceInstallResult Install = new("created-stopped", null, null, null, true);
        internal CoordinatorServiceStartResult Start = new("start-requested", null, null, true);
        private bool writerHeld;
        private bool payloadHeld;
        private bool registrationHeld;

        public MachineProvisioningIntent? ReadOriginal(AuthorityPlanResult plan, string operationId)
        { Visit("read-original", () => { }); return Original; }
        public IProvisioningApplySession Create(AuthorityPlanResult plan, string operationId)
        {
            try { Visit("create-original", () => { Original = Intent(plan, operationId); writerHeld = true; Handles++; }); return this; }
            catch { Dispose(); throw; }
        }
        public void BeginPayloadStaging() => Visit("begin-payload", () => Publish("payload-staging-intent", 2));
        public void StagePayload() => Visit("stage-payload", () => { payloadHeld = true; Handles++; });
        public void CommitPayloadStaging() => Visit("commit-payload", () => { Require(payloadHeld, "Missing staged proof."); Publish("payload-staged", 3); });
        public void BeginScmCreation() => Visit("begin-scm", () => Publish("scm-create-intent", 4));
        public CoordinatorServiceInstallResult RegisterService()
        { Visit("register-service", () => { registrationHeld = true; Handles++; }); return Install; }
        public void CommitScmRegistration() => Visit("commit-scm", () => { Require(registrationHeld, "Missing original SCM handle."); Publish("service-configured", 5); });
        public void PrepareHandoff() => Visit("prepare-handoff", () =>
        {
            Require(payloadHeld && registrationHeld && writerHeld, "Missing handoff custody.");
            Publish("handoff-pending", 6); writerHeld = false; Handles--;
        });
        public CoordinatorServiceStartResult StartService()
        {
            Visit("start-service", () =>
            {
                Require(!writerHeld && payloadHeld && registrationHeld && Original?.Phase == "handoff-pending", "Start preceded durable handoff or lost custody.");
                StartCalls++;
            });
            return Start;
        }
        public void Dispose()
        {
            Calls.Add("dispose"); Disposals++; Handles = 0; writerHeld = payloadHeld = registrationHeld = false;
            if (CleanupFault) throw new IOException("PRIVATE-CLEANUP");
        }
        private void Publish(string phase, long revision)
        { Require(writerHeld && Original is not null, "Writer custody is gone."); Original = Original! with { Phase = phase, Revision = revision }; }
        private void Visit(string step, Action effect)
        {
            Calls.Add(step);
            if (FaultAt == step && !AfterEffect) throw Fault;
            effect();
            if (FaultAt == step && AfterEffect) throw Fault;
        }
    }

    private static MachineProvisioningIntent Intent(AuthorityPlanResult plan, string operationId) =>
        new(2, NewId(), operationId, plan.PlanDigest, Hash("synthetic request"), 1, "intent-recorded", plan.Plan,
            "synthetic-store", "synthetic-lock", NewId(), NewId(), NativeIdentity.Current());

    private static AuthorityPlanResult FreezePlan(string target)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", false);
        var payload = Path.Combine(Path.GetDirectoryName(target)!, "synthetic-not-deployed");
        var plan = AuthorityPlanning.Create("provision", new(Environment.MachineName,
            cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string),
            NativeIdentity.Current().UserSid, FixedCoordinationStore.ObserveForPlanAt(target), new("absent", "Win32:1060"),
            new("Observed", Hash("synthetic-payload"), Hash("synthetic-manifest"), payload, Path.Combine(payload, "payload-manifest.json"),
                "admin-reviewed-digest", 9, 1024, null, "Synthetic apply ordering/fault fixture, not a native deployment proof."));
        Require(plan.Plan.State == "reviewable", "The isolated plan fixture is blocked.");
        return plan;
    }

    private static string NewId() => Guid.NewGuid().ToString("D");
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
