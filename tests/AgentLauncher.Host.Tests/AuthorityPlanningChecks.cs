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
        null, "synthetic static closure");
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
