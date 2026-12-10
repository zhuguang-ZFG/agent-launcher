using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

// Projection fixtures below are synthetic inputs to the pure assembly seam.
// They cannot supply native fixed-store validation or prove deployment success.
internal static class AuthorityStatusChecks
{
    private const string OperationId = "2d882da9-a217-4c93-965c-28b89584db8f";
    private const string ProductVersion = "0.1.0-alpha.1";

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemas)
    {
        var results = new List<OwnershipCheckResult>();
        var registry = ContractRegistry.Load(schemas);
        Check("F06 authority status requires verified store and native SCM absence", evidence =>
        {
            var result = AuthorityStatus.Create(OperationId, AbsentStore(), AbsentService());
            Require(result.State == "not-provisioned" && result.ExitCode == 0 && result.Blockers.IsEmpty && result.Error is null,
                "Complete fixed-store and SCM absence did not report not-provisioned.");
            Require(result.Provisioning is null && result.ProvisionedReceipt is null && result.CurrentHealth == "not-provisioned",
                "An absent installation invented a provisioning record or current health.");
            Closed(result);
            evidence["result"] = result;
        });
        Check("F06 authority status rejects incomplete absence and foreign service observations", evidence =>
        {
            var absent = AbsentStore();
            var stores = new[]
            {
                absent with { Anchors = [] },
                absent with { ParentIdentity = "another-parent" },
                absent with { Anchors = [absent.Anchors[0] with { SecurityDescriptorDigest = "" }] },
                absent with { TargetIdentity = "unexpected-leaf" },
                absent with { ErrorCode = "HostAuthorityUnavailable" },
            };
            foreach (var store in stores)
                Require(AuthorityStatus.Create(OperationId, store, AbsentService()).ExitCode == 4,
                    "Incomplete store evidence became a clean installation.");
            var services = new[]
            {
                new ServiceObservation("absent"),
                new ServiceObservation("absent", "Win32:5"),
                AbsentService() with { ServiceName = "foreign-service" },
                AbsentService() with { ImagePath = "foreign.exe" },
            };
            foreach (var service in services)
                Require(AuthorityStatus.Create(OperationId, absent, service).ExitCode == 4,
                    "An unverified SCM observation became a clean installation.");
            evidence["refusedObservations"] = stores.Length + services.Length;
        });
        Check("F06 authority status retains recovery for one-sided fixed resources", evidence =>
        {
            var cases = new[]
            {
                AuthorityStatus.Create(OperationId, PresentStore(), AbsentService()),
                AuthorityStatus.Create(OperationId, AbsentStore(), new ServiceObservation("running") { CurrentState = 4, ProcessId = 7 }),
                AuthorityStatus.Create(OperationId, AbsentStore(), new ServiceObservation("marked-for-delete", "Win32:1072")),
            };
            foreach (var result in cases)
            {
                Require(result.State == "RecoveryRequired" && result.ExitCode == 4 && result.Error == "RecoveryRequired",
                    "Orphaned machine state was treated as a clean or healthy installation.");
                Require(result.Provisioning is null && result.ProvisionedReceipt is null, "An orphan invented validated record data.");
                Closed(result);
            }
            evidence["results"] = cases;
        });
        Check("F06 authority status redacts records when trust operation or physical identity fails", evidence =>
        {
            var candidate = SyntheticIntent("provisioned", receipt: true);
            var cases = new[]
            {
                AuthorityStatus.Create(OperationId, PresentStore() with { State = "unavailable", ErrorCode = "HostAuthorityUnavailable" }, AbsentService(), candidate),
                AuthorityStatus.Create(OperationId, PresentStore(), AbsentService(), candidate, "OwnerRecoveryRequired"),
                AuthorityStatus.Create(OperationId, PresentStore(), AbsentService(), candidate with { OperationId = Guid.NewGuid().ToString("D") }),
                AuthorityStatus.Create(OperationId, PresentStore() with { TargetIdentity = "replaced-store" }, AbsentService(), candidate),
            };
            foreach (var result in cases)
            {
                Require(result.ExitCode == 4 && result.Provisioning is null && result.ProvisionedReceipt is null,
                    "A failed trust, operation, or store identity check exposed candidate record data.");
                Closed(result);
            }
            evidence["redactedCases"] = cases.Length;
        });
        Check("F06 authority status exposes the original phase without leaking frozen private paths", evidence =>
        {
            var result = AuthorityStatus.Create(OperationId, PresentStore(), AbsentService(), SyntheticIntent("payload-staging-intent"));
            Require(result.State == "RecoveryRequired" && result.ExitCode == 4 && result.Provisioning?.Phase == "payload-staging-intent" &&
                result.Provisioning.PlanDigest == Digest("plan") && result.ProvisionedReceipt is null,
                "One-sided deployment erased the validated original operation or its phase.");
            var text = Encoding.UTF8.GetString(AuthorityJson.Bytes(result));
            Require(!text.Contains("private", StringComparison.OrdinalIgnoreCase) && !text.Contains("handoffNonce", StringComparison.Ordinal),
                "Status exposed frozen source paths or the handoff nonce.");
            Closed(result);
            evidence["result"] = result;
        });
        Check("F06 authority status preserves a receipt without treating it as current service health", evidence =>
        {
            var original = SyntheticIntent("provisioned", receipt: true);
            foreach (var service in new[] { AbsentService(), ConfiguredService(original),
                ConfiguredService(original) with { State = "running", CurrentState = 4, ProcessId = 123 } })
            {
                var result = AuthorityStatus.Create(OperationId, PresentStore(), service, original);
                Require(result.ExitCode == 4 && result.State is "RecoveryRequired" or "unavailable" && result.Provisioning?.Phase == "provisioned" &&
                    result.ProvisionedReceipt?.PublishedAt == "2026-12-07T00:00:00.000Z" && result.CurrentHealth != "running-identity-verified",
                    "A historical receipt or SCM running bit became currently verified service health.");
                Closed(result);
            }
            evidence["historicalReceiptCases"] = 3;
        });
        Check("F06 verified provisioned status is authority-ready without execution", evidence =>
        {
            var original = SyntheticIntent("provisioned", receipt: true);
            var observed = AuthorityStatus.Create(OperationId, PresentStore(),
                ConfiguredService(original) with { State = "running", CurrentState = 4, ProcessId = 123 }, original);
            Require(observed.State == "unavailable" && observed.Provisioning?.Phase == "provisioned" &&
                observed.ProvisionedReceipt is not null && observed.CurrentHealth == "identity-unverified" &&
                !observed.AuthorityReady && !observed.ExecutionAvailable,
                "The historical receipt did not start closed pending service-process proof.");
            var verified = AuthorityStatus.VerifiedProvisioned(observed);
            Require(verified.State == "provisioned" && verified.CurrentHealth == "running-identity-verified" &&
                verified.AuthorityReady && !verified.ExecutionAvailable && verified.Blockers.IsEmpty && verified.Error is null,
                "Verified service-process proof did not enable authority-only admission.");
            var rejected = false;
            try { AuthorityStatus.VerifiedProvisioned(observed with { CurrentHealth = "not-provisioned" }); }
            catch (ContractError error) { rejected = error.Code == "InvalidContract"; }
            Require(rejected, "Unverified health was projected into authority readiness.");
            evidence["result"] = verified;
            evidence["rejectedHealth"] = "not-provisioned";
        });
        Check("F06 authority status reports configured progress and rejects changed SCM policy", evidence =>
        {
            var original = SyntheticIntent("service-configured");
            var service = ConfiguredService(original);
            var progress = AuthorityStatus.Create(OperationId, PresentStore(), service, original);
            Require(progress.State == "service-configured" && progress.ExitCode == 0 && progress.CurrentHealth == "not-ready" &&
                progress.Provisioning?.Phase == "service-configured", "A validated stopped deployment lost its non-ready progress state.");
            Closed(progress);
            foreach (var changed in new[] { service with { AccountName = "LocalSystem" }, service with { ImagePath = "foreign.exe" },
                service with { ServiceSidType = 1 }, service with { SecurityDescriptorSddl = null },
                service with { TagId = 1 }, service with { Dependencies = ["ForeignService"] }, service with { LoadOrderGroup = "foreign-group" } })
            {
                var result = AuthorityStatus.Create(OperationId, PresentStore(), changed, original);
                Require(result.State == "RecoveryRequired" && result.ExitCode == 4 && result.CurrentHealth != "running-identity-verified",
                    "Changed service identity, executable, SID, ACL, tag, dependency, or load group was accepted as valid progress.");
            }
            evidence["progress"] = progress;
            evidence["rejectedConfigurationChanges"] = 7;
        });
        Check("F06 authority status rejects noncanonical operation IDs before native observation", evidence =>
        {
            foreach (var invalid in new[] { "", "not-a-uuid", OperationId.ToUpperInvariant(), OperationId.Replace("-", ""), " " + OperationId, Guid.Empty.ToString("D") })
            {
                ExpectArgument(() => AuthorityStatus.Observe(invalid, registry, ProductVersion));
                ExpectArgument(() => AuthorityStatus.Create(invalid, AbsentStore(), AbsentService()));
            }
            evidence["rejectedOperationIds"] = 6;
        });
        Check("F06 authority status refuses interleaved fixed resource changes before reporting absence", evidence =>
        {
            var method = typeof(AuthorityStatus).GetMethod("CreateStableAbsence",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Require(method is not null, "Status lacks a repeated fixed-store and SCM observation before reporting absence.");
            var absent = AbsentStore();
            var scm = AbsentService();
            var stable = Invoke(absent, scm, absent, scm);
            Require(stable.State == "not-provisioned" && stable.ExitCode == 0, "Stable complete absence was refused.");
            var results = new[]
            {
                Invoke(absent, scm, PresentStore(), scm),
                Invoke(absent, scm, absent, new ServiceObservation("running") { CurrentState = 4, ProcessId = 123 }),
                Invoke(absent, scm, absent with { ParentIdentity = "replaced-parent" }, scm),
                Invoke(absent, new ServiceObservation("running") { CurrentState = 4, ProcessId = 123 }, PresentStore(), scm),
                Invoke(absent, scm, absent with { Anchors = [absent.Anchors[0] with { SecurityDescriptorDigest = Digest("changed-acl") }] }, scm),
            };
            foreach (var result in results)
            {
                Require(result.State == "unavailable" && result.ExitCode == 4 && result.Provisioning is null &&
                    result.ProvisionedReceipt is null, "Changing fixed observations became a clean installation.");
                Closed(result);
            }
            Closed(stable);
            evidence["changedObservationCases"] = results.Length;
            evidence["fixtureKind"] = "synthetic-observation-interleavings";

            AuthorityStatusResult Invoke(FixedCoordinationStore.PlanObservation firstStore, ServiceObservation firstService,
                FixedCoordinationStore.PlanObservation secondStore, ServiceObservation secondService) =>
                (AuthorityStatusResult)method!.Invoke(null, [OperationId, firstStore, firstService, secondStore, secondService])!;
        });
        Check("F06 authority status observes native absent fixed resources without writes", evidence =>
        {
            var beforeStore = FixedCoordinationStore.ObserveForPlan();
            var beforeService = CoordinatorServiceInspection.Observe();
            Require(beforeStore.State == "absent" && beforeService.State == "absent" && beforeService.Error == "Win32:1060",
                "This native negative-path check requires the actually absent fixed service and store; it never configures SCM.");
            var beforeScratch = Snapshot(scratch);
            var result = AuthorityStatus.Observe(OperationId, registry, ProductVersion);
            var afterStore = FixedCoordinationStore.ObserveForPlan();
            var afterService = CoordinatorServiceInspection.Observe();
            Require(result.State == "not-provisioned" && result.ExitCode == 0, "Native absence did not report not-provisioned.");
            Require(afterStore.State == "absent" && afterService.State == "absent" && afterService.Error == "Win32:1060" &&
                beforeStore.ParentIdentity == afterStore.ParentIdentity && beforeScratch.SequenceEqual(Snapshot(scratch)),
                "Read-only status changed the fixed resources, parent identity, or isolated scratch files.");
            Closed(result);
            evidence["nativeServiceError"] = afterService.Error;
            evidence["fixedStoreState"] = afterStore.State;
            evidence["result"] = result;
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
        var anchor = new FixedCoordinationStore.PlanAnchor(@"C:\private\ancestor", "volume|fileid128:1", Digest("anchor"));
        return new("absent", @"C:\private\ancestor\coordinator", [anchor], anchor.IdentityKey, null, null, null, null);
    }

    private static FixedCoordinationStore.PlanObservation PresentStore() => AbsentStore() with
    { State = "present", TargetIdentity = "volume|fileid128:2", SecurityDescriptorDigest = Digest("store-acl") };
    private static ServiceObservation AbsentService() => new("absent", "Win32:1060");

    private static MachineProvisioningIntent SyntheticIntent(string phase, bool receipt = false)
    {
        var payload = new PayloadObservation("Observed", Digest("payload"), Digest("manifest"), @"C:\private\payload",
            @"C:\private\payload\payload-manifest.json", "admin-reviewed-digest", 9, 1024, null, "synthetic projection only");
        var plan = AuthorityPlanning.Create("provision", new("fixture-machine", "23069952-af30-40c9-8e38-e47fa5612bb3"),
            "S-1-5-21-1-2-3-1001", AbsentStore(), AbsentService(), payload).Plan;
        var process = new ProcessEvidence(new(123, "2026-12-07T00:00:00.000Z", Digest("payload")), "1",
            AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName), "1", "fixture-boot");
        var intent = new MachineProvisioningIntent(2, "4876b995-cf18-4949-8492-0df6a3fce8e9", OperationId, Digest("plan"), Digest("request"),
            phase == "provisioned" ? 8 : phase == "service-configured" ? 5 : 2, phase, plan, "volume|fileid128:2", "volume|fileid128:3",
            "e251d6f7-d279-46fe-b6b9-b89fcb02be45", "12d0e572-098e-4a99-8e7a-0fae550b7d3a", process,
            Digest("nonce"), ServiceConfigurationDigest: Digest("scm"));
        return receipt ? intent with { ProvisionedReceipt = new(1, intent.ProvisioningId, OperationId, intent.PlanDigest,
            intent.RequestDigest, intent.HandoffNonce!, intent.AuthorityId, intent.AuthorityEpoch, intent.StoreIdentity, intent.LockIdentity,
            payload.PayloadDigest!, payload.ManifestDigest!, payload.PayloadDigest!, intent.ServiceConfigurationDigest!, process,
            "2026-12-07T00:00:00.000Z", "fixed-service-running-identity-verified") } : intent;
    }

    private static ServiceObservation ConfiguredService(MachineProvisioningIntent intent) => new("stopped")
    {
        ServiceName = AuthorityPlanning.ServiceName, AccountName = AuthorityPlanning.AccountName,
        ServiceSidType = 3, ImagePath = intent.FrozenPlan.Policy.ImagePath, StartType = 2, ServiceType = 0x10,
        ErrorControl = 1, TagId = 0, DisplayName = AuthorityPlanning.ServiceName, Dependencies = [], CurrentState = 1,
        SecurityDescriptorSddl = CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl,
    };

    private static string[] Snapshot(string scratch) => Directory.EnumerateFileSystemEntries(scratch, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(scratch, path) + (File.Exists(path)
            ? ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) : ":directory")).ToArray();
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Closed(AuthorityStatusResult result) => Require(!result.AuthorityReady && !result.ExecutionAvailable,
        "A status observation enabled authority or execution admission.");
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void ExpectArgument(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("A noncanonical operation ID was accepted.");
    }
}
