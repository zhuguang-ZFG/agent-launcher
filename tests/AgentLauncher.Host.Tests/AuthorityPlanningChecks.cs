using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Principal;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class AuthorityPlanningChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run()
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 authority plan binds verified absence and fixed machine policy", evidence =>
        {
            var anchor = new FixedCoordinationStore.PlanAnchor("C:\\ProgramData", "volume|fileid128:1", Digest("anchor"));
            var store = new FixedCoordinationStore.PlanObservation("absent", "C:\\ProgramData\\ChipDeck.Coordinator.v1", [anchor],
                anchor.IdentityKey, null, null, null, null);
            var service = new ServiceObservation("absent", "Win32:1060", "OpenService failed (1060).");
            var payload = CompletePayload();
            var result = AuthorityPlanning.Create("provision", new("fixture-machine", Guid.NewGuid().ToString()), CurrentSid(), store, service, payload);
            Require(result.Plan.Blockers.IsEmpty && result.Plan.Precondition.ExpectedAbsent, "A fully observed isolated provision plan did not freeze expected absence.");
            Require(result.AuthorityReady is false && result.ExecutionAvailable is false,
                "A read-only plan became execution authority.");
            Require(result.Plan.Policy.ServiceName == "ChipDeck.Coordinator.v1" && result.Plan.Policy.AccountName == @"NT SERVICE\ChipDeck.Coordinator.v1" &&
                result.Plan.Policy.StartType == "automatic" && result.Plan.Policy.SidType == "restricted" &&
                result.Plan.Policy.ExpectedServiceType == 0x10 && result.Plan.Policy.ExpectedSidType == 3 && result.Plan.Policy.ExpectedStartType == 2 &&
                result.Plan.Policy.ImagePath!.Contains(payload.PayloadDigest!, StringComparison.Ordinal),
                "The frozen fixed service policy or payload-derived image path changed.");
            Require(result.Plan.PolicyDigest.Length == 64 && result.PlanDigest.Length == 64 &&
                result.Plan.Policy.ServiceSid == AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName), "The service policy digest or virtual service SID is invalid.");
            var roundtripped = AuthorityJson.Read<AuthorityPlanResult>(AuthorityJson.Bytes(result));
            Require(roundtripped.PlanDigest == result.PlanDigest &&
                WireJson.Digest(AuthorityJson.Bytes(roundtripped.Plan)) == result.PlanDigest,
                "The CLI plan file could not be read back without changing its canonical digest.");
            evidence["planDigest"] = result.PlanDigest;
            evidence["policy"] = result.Plan.Policy;
        });
        Check("F06 authority plan refuses incomplete ancestor and descriptor evidence", evidence =>
        {
            var good = AbsentStore();
            var missingDigest = good with { Anchors = [good.Anchors[0] with { SecurityDescriptorDigest = "" }] };
            var missingParent = good with { ParentIdentity = null };
            foreach (var store in new[] { missingDigest, missingParent })
            {
                var result = AuthorityPlanning.Create("provision", Machine(), CurrentSid(), store, AbsentService(), CompletePayload());
                Require(result.Plan.Blockers.Any(blocker => blocker.Code == "EvidenceIncomplete") && !result.Plan.Precondition.ExpectedAbsent,
                    "Incomplete physical ancestor evidence was accepted as expected absence.");
            }
            evidence["cases"] = 2;
        });
        Check("F06 authority plan requires recovery for an existing unbound store or service", evidence =>
        {
            var present = AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2", SecurityDescriptorDigest = Digest("target") };
            var existingStore = AuthorityPlanning.Create("provision", Machine(), CurrentSid(), present, AbsentService(), CompletePayload());
            var existingService = AuthorityPlanning.Create("provision", Machine(), CurrentSid(), AbsentStore(),
                new ServiceObservation("stopped") { CurrentState = 1, ImagePath = "foreign.exe" }, CompletePayload());
            Require(existingStore.Plan.Blockers.Any(blocker => blocker.Code == "RecoveryRequired") &&
                existingService.Plan.Blockers.Any(blocker => blocker.Code == "RecoveryRequired"),
                "An existing unbound fixed resource was treated as a clean installation.");
            evidence["store"] = existingStore.Plan.Blockers;
            evidence["service"] = existingService.Plan.Blockers;
        });
        Check("F06 authority plan blocks missing target closure and non-provision actions", evidence =>
        {
            var missing = CompletePayload() with { State = "EvidenceIncomplete", PayloadDigest = null, ManifestDigest = null, Error = "PayloadMissing" };
            var noPayload = AuthorityPlanning.Create("provision", Machine(), CurrentSid(), AbsentStore(), AbsentService(), missing);
            var upgrade = AuthorityPlanning.Create("service-upgrade", Machine(), CurrentSid(), AbsentStore(), AbsentService(), CompletePayload());
            Require(noPayload.Plan.Blockers.Any(blocker => blocker.Code == "EvidenceIncomplete") &&
                noPayload.Plan.State == "blocked" && noPayload.Plan.Precondition.ExpectedAbsent,
                "An absent payload produced a successful plan or erased independently proven store absence.");
            Require(upgrade.Plan.Blockers.Any(blocker => blocker.Subject == "original-provisioning") && upgrade.Plan.State == "blocked",
                "An upgrade without original provisioning identity was made executable.");
            evidence["missingPayload"] = noPayload.Plan.Blockers;
            evidence["upgrade"] = upgrade.Plan.Blockers;
        });
        Check("F06 decommission plan freezes the original record and blocks on live inventory", evidence =>
        {
            var machine = Machine();
            var store = AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2",
                SecurityDescriptorDigest = Digest("target") };
            var service = new ServiceObservation("stopped");
            var lifecycle = Lifecycle(machine, store.TargetIdentity!, roots:
                [new("root-1", "generation-1", "owner-1", "epoch-1", CurrentSid()!, "root-claim-1")],
                claims:
                [
                    new("resource", "claim-held", "held", "root-1", Guid.NewGuid().ToString("D"), CurrentSid()),
                    new("process", "claim-exited", "exited", "root-1", Guid.NewGuid().ToString("D"), CurrentSid()),
                ]);
            var result = AuthorityPlanning.Create("decommission", machine, CurrentSid(), store, service,
                CompletePayload(), lifecycle);
            Require(result.Plan.Lifecycle == lifecycle && result.Plan.State == "blocked" &&
                !result.AuthorityReady && !result.ExecutionAvailable &&
                result.Plan.Precondition.ProvisioningId == lifecycle.ProvisioningId &&
                result.Plan.Precondition.Revision == lifecycle.Revision &&
                result.Plan.Precondition.RecordDigest == lifecycle.RecordDigest &&
                result.Plan.Precondition.CurrentPayloadDigest == lifecycle.PayloadDigest,
                "Decommission did not freeze the original record or became executable.");
            Require(result.Plan.Blockers.Any(blocker => blocker.Code == "OwnerBusy" && blocker.Subject == "roots") &&
                result.Plan.Blockers.Any(blocker => blocker.Code == "ClaimHeld" && blocker.Subject == "resource:claim-held") &&
                !result.Plan.Blockers.Any(blocker => blocker.Subject == "process:claim-exited") &&
                !result.Plan.Blockers.Any(blocker => blocker.Subject is "install-registration" or "retention-pins") &&
                !result.Plan.Blockers.Any(blocker => blocker.Subject == "decommission-apply"),
                "Decommission did not enumerate live owners/claims or invented missing ledger evidence.");
            var clear = Lifecycle(machine, store.TargetIdentity!);
            var reviewable = AuthorityPlanning.Create("decommission", machine, CurrentSid(), store, service,
                CompletePayload(), clear);
            Require(reviewable.Plan.State == "reviewable" && reviewable.Plan.Blockers.IsEmpty &&
                reviewable.Plan.Lifecycle == clear,
                "A clean original record did not produce a reviewable decommission plan.");
            var ledger = Lifecycle(machine, store.TargetIdentity!, installs:
                [new("install-1", CurrentSid()!, "managed", "volume|fileid128:3", [new("root-1", "generation-1")],
                    "1.0.0", Digest("package"), "active", null)],
                pins:
                [new("pin-1", "artifact-1", "evidence", "owner-1", ["artifact-2"],
                    "2026-12-07T00:00:00.000Z", "artifact-2-committed")]);
            var held = AuthorityPlanning.Create("decommission", machine, CurrentSid(), store, service,
                CompletePayload(), ledger);
            Require(held.Plan.State == "blocked" &&
                held.Plan.Blockers.Any(blocker => blocker.Code == "OwnerBusy" && blocker.Subject == "install:install-1") &&
                held.Plan.Blockers.Any(blocker => blocker.Code == "ClaimHeld" && blocker.Subject == "retention-pin:pin-1") &&
                held.Plan.Lifecycle == ledger,
                "Decommission did not block on durable install registrations and retention pins.");
            var serialized = AuthorityJson.Read<AuthorityPlanResult>(AuthorityJson.Bytes(held));
            Require(serialized.PlanDigest == held.PlanDigest &&
                WireJson.Digest(AuthorityJson.Bytes(serialized.Plan)) == held.PlanDigest &&
                serialized.Plan.Lifecycle is { ProductInstalls.Length: 1, RetentionPins.Length: 1 } restored &&
                restored.ProductInstalls[0].InstallId == "install-1" &&
                restored.RetentionPins[0].DependencyRefs.SequenceEqual(["artifact-2"]),
                "A serialized decommission plan did not preserve its ledger inventory or canonical digest.");
            Require(result.Plan.Changes.Any(change => change.Contains("tombstone", StringComparison.Ordinal)),
                "Decommission plan omitted the final tombstone step.");
            evidence["blockers"] = result.Plan.Blockers;
            evidence["ledgerBlockers"] = held.Plan.Blockers;
            evidence["lifecycle"] = result.Plan.Lifecycle;
        });
        Check("F06 decommission plan refuses an unreadable original record without inventing inventory", evidence =>
        {
            var result = AuthorityPlanning.Create("decommission", Machine(), CurrentSid(),
                AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2" },
                new ServiceObservation("stopped"), CompletePayload(), null, "HostAuthorityUnavailable");
            Require(result.Plan.Lifecycle is null && result.Plan.State == "blocked" &&
                result.Plan.Blockers.Any(blocker => blocker.Code == "HostAuthorityUnavailable" &&
                    blocker.Subject == "original-provisioning") && !result.AuthorityReady,
                "An unreadable original record produced a decommission inventory or readiness.");
            evidence["blockers"] = result.Plan.Blockers;
        });
        Check("F06 repair plan continues only a stopped original provisioning phase", evidence =>
        {
            var machine = Machine();
            var store = AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2",
                SecurityDescriptorDigest = Digest("target") };
            var lifecycle = Lifecycle(machine, store.TargetIdentity!, phase: "payload-staged");
            var stopped = AuthorityPlanning.Create("repair", machine, CurrentSid(), store,
                new ServiceObservation("stopped"), CompletePayload(), lifecycle);
            Require(stopped.Plan.State == "reviewable" && stopped.Plan.Blockers.IsEmpty &&
                stopped.Plan.Lifecycle == lifecycle &&
                stopped.Plan.Precondition.ProvisioningId == lifecycle.ProvisioningId &&
                stopped.Plan.Precondition.RecordDigest == lifecycle.RecordDigest &&
                stopped.Plan.Changes.Any(change => change.Contains("不新建操作", StringComparison.Ordinal)),
                "A stopped original provisioning phase did not produce a reviewable repair plan.");
            var running = AuthorityPlanning.Create("repair", machine, CurrentSid(), store,
                new ServiceObservation("running"), CompletePayload(), lifecycle);
            Require(running.Plan.State == "blocked" && running.Plan.Blockers.Any(blocker =>
                    blocker.Code == "RecoveryRequired" && blocker.Subject == "scm-writer"),
                "Repair planning did not refuse a live service writer.");
            var owned = Lifecycle(machine, store.TargetIdentity!, phase: "handoff-pending");
            var postHandoff = AuthorityPlanning.Create("repair", machine, CurrentSid(), store,
                new ServiceObservation("stopped"), CompletePayload(), owned);
            Require(postHandoff.Plan.State == "blocked" && postHandoff.Plan.Blockers.Any(blocker =>
                    blocker.Subject == "original-provisioning"),
                "Repair planning crossed a post-handoff record.");
            evidence["reviewable"] = stopped.PlanDigest;
            evidence["refused"] = new[] { running.Plan.Blockers, postHandoff.Plan.Blockers };
        });
        Check("F06 repair apply refuses a plan that does not bind the original operation", evidence =>
        {
            var machine = Machine();
            var store = AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2",
                SecurityDescriptorDigest = Digest("target") };
            var lifecycle = Lifecycle(machine, store.TargetIdentity!, phase: "payload-staged");
            var plan = AuthorityPlanning.Create("repair", machine, CurrentSid(), store,
                new ServiceObservation("stopped"), CompletePayload(), lifecycle);
            var registry = ContractRegistry.LoadEmbedded();
            var roundtripped = AuthorityJson.Read<AuthorityPlanResult>(AuthorityJson.Bytes(plan));
            Require(roundtripped.PlanDigest == plan.PlanDigest &&
                WireJson.Digest(AuthorityJson.Bytes(roundtripped.Plan)) == plan.PlanDigest,
                "A serialized review plan did not preserve the canonical digest, so the CLI would reject a valid repair.");
            var wrongAction = AuthorityApply.Repair(plan with { Plan = plan.Plan with { Action = "provision" } },
                lifecycle.OperationId, plan.PlanDigest, registry, "0.1.0-alpha.1");
            var wrongDigest = AuthorityApply.Repair(plan, lifecycle.OperationId, Digest("another-plan"), registry, "0.1.0-alpha.1");
            var wrongOperation = AuthorityApply.Repair(plan, Guid.NewGuid().ToString("D"), plan.PlanDigest, registry, "0.1.0-alpha.1");
            var blocked = AuthorityApply.Repair(plan with { Plan = plan.Plan with { State = "blocked" } },
                lifecycle.OperationId, plan.PlanDigest, registry, "0.1.0-alpha.1");
            var tampered = AuthorityApply.Repair(plan with { Plan = plan.Plan with {
                    Changes = plan.Plan.Changes.Add("tampered after review") } },
                lifecycle.OperationId, plan.PlanDigest, registry, "0.1.0-alpha.1");
            Require(new[] { wrongAction, wrongDigest, wrongOperation, blocked, tampered }.All(result =>
                    result.State == "invalid-plan" && result.Error == "InvalidRequest"),
                "Repair apply accepted a plan that did not bind the original operation, was not reviewable, or its content no longer matched its digest.");
            evidence["refusals"] = 5;
        });
        Check("F06 service-upgrade plan binds old and target payload without claiming apply", evidence =>
        {
            var machine = Machine();
            var store = AbsentStore() with { State = "present", TargetIdentity = "volume|fileid128:2",
                SecurityDescriptorDigest = Digest("target") };
            var service = new ServiceObservation("stopped") { ImagePath = "C:\\fixture\\bin\\AgentLauncher.Host.exe" };
            var lifecycle = Lifecycle(machine, store.TargetIdentity!, claims:
                [new("process", "claim-running", "running", "root-1", Guid.NewGuid().ToString("D"), CurrentSid())]);
            var target = CompletePayload() with { PayloadDigest = Digest("upgrade-payload"),
                ManifestDigest = Digest("upgrade-manifest") };
            var result = AuthorityPlanning.Create("service-upgrade", machine, CurrentSid(), store, service, target, lifecycle);
            Require(result.Plan.Lifecycle == lifecycle && result.Plan.State == "blocked" &&
                result.Plan.Precondition.ProvisioningId == lifecycle.ProvisioningId &&
                result.Plan.Precondition.CurrentPayloadDigest == lifecycle.PayloadDigest &&
                result.Plan.Policy.ImagePath!.Contains(target.PayloadDigest!, StringComparison.Ordinal),
                "Service-upgrade did not bind the original record and target payload.");
            Require(result.Plan.Blockers.Any(blocker => blocker.Code == "ClaimHeld" &&
                    blocker.Subject == "process:claim-running") &&
                result.Plan.Blockers.All(blocker => blocker.Subject != "protocol-compatibility" &&
                    blocker.Subject != "upgrade-apply"),
                "Service-upgrade did not block only on live work after apply became available.");
            var incompatible = AuthorityPlanning.Create("service-upgrade", machine, CurrentSid(), store,
                service, target with { ProtocolVersion = 2 }, lifecycle);
            Require(incompatible.Plan.Blockers.Any(blocker => blocker.Subject == "protocol-compatibility"),
                "An incompatible target protocol was accepted.");
            var same = AuthorityPlanning.Create("service-upgrade", machine, CurrentSid(), store, service,
                CompletePayload(), lifecycle);
            Require(same.Plan.Blockers.Any(blocker => blocker.Subject == "target-payload" &&
                    blocker.Detail.Contains("相同", StringComparison.Ordinal)),
                "A same-payload upgrade was accepted as a target change.");
            evidence["blockers"] = result.Plan.Blockers;
            evidence["samePayloadBlocker"] = same.Plan.Blockers;
        });
        Check("F06 authority plan rejects arbitrary actions and unverified caller identities", evidence =>
        {
            ExpectArgument(() => AuthorityPlanning.Create("run-command", Machine(), CurrentSid(), AbsentStore(), AbsentService(), CompletePayload()));
            var noSid = AuthorityPlanning.Create("provision", Machine(), null, AbsentStore(), AbsentService(), CompletePayload());
            Require(noSid.Plan.Blockers.Any(blocker => blocker.Subject == "client-policy") && noSid.Plan.Policy.ClientSids.IsEmpty,
                "An unverifiable caller was included in the machine client allowlist.");
            evidence["invalidAction"] = "refused";
            evidence["missingSidBlockers"] = noSid.Plan.Blockers;
        });
        Check("F06 authority plan digest binds every frozen precondition and policy", evidence =>
        {
            var machine = Machine();
            var store = AbsentStore();
            var service = AbsentService();
            var payload = CompletePayload();
            var first = AuthorityPlanning.Create("provision", machine, CurrentSid(), store, service, payload);
            Require(first.PlanDigest == WireJson.Digest(AuthorityJson.Bytes(first.Plan)) &&
                first.Plan.PolicyDigest == WireJson.Digest(AuthorityJson.Bytes(first.Plan.Policy)), "Plan or policy digest is not canonical JSON SHA256.");
            Require(first.PlanDigest == AuthorityPlanning.Create("provision", machine, CurrentSid(), store, service, payload).PlanDigest,
                "Unchanged observations produced another plan digest.");
            var variants = new[]
            {
                first.Plan with { Action = "repair" },
                first.Plan with { Machine = machine with { MachineGuid = Guid.NewGuid().ToString() } },
                first.Plan with { CoordinationStore = store with { ParentIdentity = "changed-parent" } },
                first.Plan with { CoordinationStore = store with { Anchors = [store.Anchors[0] with { SecurityDescriptorDigest = Digest("changed-acl") }] } },
                first.Plan with { Service = service with { ImagePath = "changed.exe" } },
                first.Plan with { TargetPayload = payload with { PayloadDigest = Digest("another-payload") } },
                first.Plan with { Policy = first.Plan.Policy with { ClientSids = ["S-1-5-18"] } },
            };
            Require(variants.All(plan => WireJson.Digest(AuthorityJson.Bytes(plan)) != first.PlanDigest),
                "A frozen machine, path, ACL, service, payload or client policy change did not change the plan digest.");
            evidence["boundDimensions"] = variants.Length;
            evidence["digest"] = first.PlanDigest;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static FixedCoordinationStore.PlanObservation AbsentStore()
    {
        var anchor = new FixedCoordinationStore.PlanAnchor("C:\\ProgramData", "volume|fileid128:1", Digest("anchor"));
        return new("absent", "C:\\ProgramData\\ChipDeck.Coordinator.v1", ImmutableArray.Create(anchor), anchor.IdentityKey,
            null, null, null, null);
    }

    private static ServiceObservation AbsentService() => new("absent", "Win32:1060");
    private static MachinePlanIdentity Machine() => new("fixture-machine", Guid.NewGuid().ToString());
    private static PayloadObservation CompletePayload() => new("Observed", Digest("payload"), Digest("manifest"),
        "C:\\fixture\\coordinator-payload", "C:\\fixture\\coordinator-payload\\payload-manifest.json", "admin-reviewed-digest", 9, 1024,
        null, "synthetic static closure", 1, 1);
    private static AuthorityLifecycleInventory Lifecycle(MachinePlanIdentity machine, string storeIdentity,
        LifecycleRootInventory[]? roots = null, LifecycleClaimInventory[]? claims = null, string phase = "provisioned",
        LifecycleInstallInventory[]? installs = null, LifecycleRetentionPinInventory[]? pins = null) =>
        new(1, machine.MachineName, machine.MachineGuid, Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"), Digest("plan"), Digest("request"), 8, phase, storeIdentity,
            Digest("lock"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Digest("payload"),
            Digest("configuration"), AuthorityPlanning.ServiceName, AuthorityPlanning.AccountName,
            AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName), "C:\\fixture\\bin\\AgentLauncher.Host.exe",
            CurrentSid() is { } sid ? [sid] : [], roots ?? [], claims ?? [], [], [], false, null, null,
            Digest("record"), installs ?? [], pins ?? [], 1, 1);

    private static string? CurrentSid()
    {
        try { using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query); return identity.User?.Value; }
        catch (PlatformNotSupportedException) { return "S-1-5-21-1-2-3-1001"; }
    }
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void ExpectArgument(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("An unsupported authority action was accepted.");
    }
}
