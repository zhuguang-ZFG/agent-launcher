using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.Host.Tests;

// Software-only storage-kernel checks. These fixtures do not prove protected-directory
// creation, administrator deployment, SCM service handoff, or cross-SID authorization.
internal static class AuthorityProvisioningChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string RecordFile = ".chipdeck-authority.json";
    private const string LockFile = ".chipdeck-authority.lock";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var parent = ValidateScratch(scratch);
        var run = NewDirectory(parent, "provisioning");
        var registry = ContractRegistry.Load(schemaDirectory);
        var results = new List<OwnershipCheckResult>();

        Check("F06 provisioning intent stays in original authority record and is idempotent", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var original = Record(fixture.Directory);
            var prior = JsonNode.Parse(original)!;
            Require(prior["coordinationKind"]!.GetValue<string>() == "isolated", "A new isolated authority has no explicit coordination kind.");
            var intent = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            var bytes = Record(fixture.Directory);
            var record = JsonNode.Parse(bytes)!;
            Require(record["schemaVersion"]!.GetValue<int>() == 17 && record["coordinationKind"]!.GetValue<string>() == "provisioning",
                "Provisioning did not advance the original authority record to its explicit v17 state.");
            Require(intent.SchemaVersion == 2 && intent.Revision == 1 && intent.Phase == "intent-recorded" && intent.HandoffNonce is null,
                "The initial provisioning phase has an invalid revision or nonce.");
            Require(intent.OperationId == fixture.OperationId && intent.PlanDigest == fixture.Plan.PlanDigest &&
                intent.PlanDigest == WireJson.Digest(AuthorityJson.Bytes(intent.FrozenPlan)), "The stored plan digest is not canonical or changed its request.");
            Require(IsDigest(intent.RequestDigest) && Guid.TryParseExact(intent.ProvisioningId, "D", out _), "The request or provisioning identity is invalid.");
            Require(intent.AuthorityId == fixture.Authority.Descriptor.AuthorityId && intent.AuthorityEpoch == fixture.Authority.Descriptor.AuthorityEpoch &&
                intent.StoreIdentity == fixture.Authority.Descriptor.CoordinationStoreIdentity && intent.ProvisionerProcess == fixture.Authority.Process &&
                intent.LockIdentity == prior["lockIdentity"]!.GetValue<string>(), "The intent changed its original authority, lock, store or writer identity.");
            Require(record["machineProvisioningIntent"] is not null &&
                record["descriptor"]!.ToJsonString() == prior["descriptor"]!.ToJsonString(), "Provisioning used another record or replaced the authority descriptor.");
            var repeated = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            Require(AuthorityJson.Bytes(repeated).SequenceEqual(AuthorityJson.Bytes(intent)), "An identical retry returned another intent.");
            AssertRecord(fixture.Directory, bytes);
            AssertOnlyAuthorityFiles(fixture.Directory);
            Require(!bytes.SequenceEqual(original), "Preparing an intent did not persist it.");
            evidence["intent"] = intent;
            evidence["recordDigest"] = Hash(bytes);
        });

        Check("F06 lifecycle inventory reads the provisioned record without mutation", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var bytes = WriteSyntheticProvisionedRecord(fixture);
            var before = Directory.EnumerateFileSystemEntries(fixture.Directory).Order(StringComparer.Ordinal).ToArray();
            var inventory = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var after = Directory.EnumerateFileSystemEntries(fixture.Directory).Order(StringComparer.Ordinal).ToArray();
            Require(inventory.Phase == "provisioned" && inventory.Revision == 8 &&
                inventory.ProvisioningId.Length > 0 && inventory.OperationId == fixture.OperationId &&
                inventory.PlanDigest == fixture.Plan.PlanDigest &&
                inventory.PayloadDigest is { } payloadDigest && IsDigest(payloadDigest) &&
                inventory.ServiceConfigurationDigest is { } configurationDigest && IsDigest(configurationDigest) &&
                inventory.RecordDigest == Hash(bytes),
                "The lifecycle inventory did not reproduce the provisioned record bindings.");
            Require(inventory.MachineName == fixture.Plan.Plan.Machine.MachineName &&
                inventory.MachineGuid == fixture.Plan.Plan.Machine.MachineGuid &&
                inventory.ServiceSid == AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) &&
                inventory.ClientSids.SequenceEqual(fixture.Plan.Plan.Policy.ClientSids),
                "The lifecycle inventory lost the frozen machine, service or client policy.");
            Require(before.SequenceEqual(after, StringComparer.Ordinal) &&
                File.ReadAllBytes(Path.Combine(fixture.Directory, RecordFile)).SequenceEqual(bytes),
                "Reading lifecycle inventory changed the record or created another file.");
            evidence["inventory"] = inventory;
            evidence["recordDigest"] = inventory.RecordDigest;
        });

        Check("F06 lifecycle inventory reads durable install and retention ledgers", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var bytes = WriteSyntheticProvisionedRecord(fixture);
            var installOperation = Guid.NewGuid().ToString("D");
            var registration = new ProductInstallRegistration("install-fixture", NativeIdentity.Current().UserSid,
                "managed", "volume|fileid128:install", [new("root-1", "generation-1")], "1.0.0",
                Hash("package manifest"), "pending", installOperation);
            var pin = new RetentionPin("pin-fixture", "artifact-1", "evidence", "owner-1", ["artifact-2"],
                "2026-12-07T00:00:00.000Z", "artifact-2-committed");
            var node = JsonNode.Parse(bytes)!;
            node["productInstallRegistrations"] = JsonSerializer.SerializeToNode(new[] { registration }, AuthorityJson.Options);
            node["retentionPins"] = JsonSerializer.SerializeToNode(new[] { pin }, AuthorityJson.Options);
            File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), Encoding.UTF8.GetBytes(node.ToJsonString()));
            var inventory = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var readInstall = inventory.ProductInstalls.Single();
            var readPin = inventory.RetentionPins.Single();
            Require(readInstall.InstallId == registration.InstallId && readInstall.OwnerSid == registration.OwnerSid &&
                    readInstall.InstallKind == registration.InstallKind &&
                    readInstall.InstallRootIdentity == registration.InstallRootIdentity &&
                    readInstall.DataRootBindings.SequenceEqual([new LifecycleDataRootBinding("root-1", "generation-1")]) &&
                    readInstall.ProductVersion == registration.ProductVersion &&
                    readInstall.PackageManifestDigest == registration.PackageManifestDigest &&
                    readInstall.InstallState == registration.InstallState &&
                    readInstall.PendingOperationId == registration.PendingOperationId &&
                    readPin.Id == pin.Id && readPin.ArtifactOrGenerationId == pin.ArtifactOrGenerationId &&
                    readPin.Reason == pin.Reason && readPin.OwnerRef == pin.OwnerRef &&
                    readPin.DependencyRefs.SequenceEqual(pin.DependencyRefs) && readPin.CreatedAt == pin.CreatedAt &&
                    readPin.ReleaseCondition == pin.ReleaseCondition,
                "The lifecycle inventory lost durable install or retention records.");
            node["productInstallRegistrations"]![0]!["installState"] = "bogus";
            File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), Encoding.UTF8.GetBytes(node.ToJsonString()));
            ExpectCode(() => HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion), "RecoveryRequired");
            evidence["installs"] = inventory.ProductInstalls.Length;
            evidence["pins"] = inventory.RetentionPins.Length;
            evidence["invalidStateRefused"] = true;
        });

        Check("F06 provisioning manifest is client-readable, stable and tamper-evident", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var recordBytes = WriteSyntheticProvisionedRecord(fixture);
            var recordNode = JsonNode.Parse(recordBytes)!;
            var intent = AuthorityJson.Read<MachineProvisioningIntent>(Encoding.UTF8.GetBytes(
                recordNode["machineProvisioningIntent"]?.ToJsonString() ??
                throw new InvalidOperationException("The synthetic intent is absent.")));
            var endpoint = "ChipDeck-Authority-" + Hash("synthetic endpoint");
            var body = ProvisioningManifestContract.Create(intent, endpoint);
            var expectedInstallRoot = Path.Combine(intent.FrozenPlan.CoordinationStore.Path!, "bin",
                intent.ProvisionedReceipt!.PayloadDigest);
            Require(body.InstallRoot == expectedInstallRoot &&
                body.InstallRoot != intent.FrozenPlan.TargetPayload.PayloadDirectory &&
                body.InstallRoot == Path.Combine(Path.GetDirectoryName(fixture.Directory)!, "coordinator", "bin",
                    intent.ProvisionedReceipt.PayloadDigest),
                "The manifest install root did not name the deployed payload directory.");
            var manifestBytes = ProvisioningManifestContract.Bytes(body);
            using var lease = DirectoryLease.Open(fixture.Directory);
            var manifestOwner = new SecurityIdentifier(NativeIdentity.Current().UserSid);
            lease.PublishManifest(manifestBytes, manifestOwner);
            lease.PublishManifest(manifestBytes, manifestOwner);
            var published = lease.ReadManifest(manifestOwner) ?? throw new InvalidOperationException("The manifest is absent.");
            var manifest = ProvisioningManifestContract.Read(published);
            var clientRead = ProvisioningManifestContract.ReadForClient(
                Path.Combine(fixture.Directory, DirectoryLease.ManifestFile), manifestOwner);
            Require(AuthorityJson.Bytes(manifest.Body).SequenceEqual(AuthorityJson.Bytes(body)) &&
                AuthorityJson.Bytes(clientRead.Body).SequenceEqual(AuthorityJson.Bytes(body)) &&
                published.SequenceEqual(manifestBytes),
                "The published manifest did not reproduce the frozen operation or was not client-readable.");
            var tampered = published.ToArray();
            tampered[^2] ^= 1;
            File.WriteAllBytes(Path.Combine(fixture.Directory, DirectoryLease.ManifestFile), tampered);
            ExpectCode(() => ProvisioningManifestContract.Read(lease.ReadManifest(manifestOwner)!), "RecoveryRequired");
            evidence["manifest"] = manifest.Body;
            evidence["tamperRefused"] = true;
        });

        Check("F06 provisioning rejects changed requests and blocks root and resource admission", evidence =>

        {
            using var fixture = CreateFixture(run, registry);
            var intent = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            var bytes = Record(fixture.Directory);
            var changed = fixture.Plan.Plan with { TargetPayload = fixture.Plan.Plan.TargetPayload with { PayloadDigest = Hash("changed payload") } };
            var changedPlan = fixture.Plan with { Plan = changed, PlanDigest = WireJson.Digest(AuthorityJson.Bytes(changed)) };
            foreach (var request in new[]
            {
                (fixture.Plan, Guid.NewGuid().ToString("D")),
                (fixture.Plan with { PlanDigest = Hash("wrong digest") }, fixture.OperationId),
                (changedPlan, fixture.OperationId),
                (fixture.Plan with { Plan = changed }, fixture.OperationId),
            })
            {
                ExpectRefusal(() => fixture.Authority.PrepareProvisioning(request.Item1, request.Item2));
                AssertRecord(fixture.Directory, bytes);
            }
            var root = NewDirectory(run, "blocked-root");
            ExpectRefusal(() => fixture.Authority.ClaimRoot(root));
            var foreign = new RootOwnerBinding(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), intent.ProvisionerProcess.UserSid, intent.AuthorityId, intent.AuthorityEpoch, Guid.NewGuid().ToString("D"));
            ExpectRefusal(() => fixture.Authority.HoldResources(foreign, Guid.NewGuid().ToString("D"), true, null));
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Blocked root admission created root metadata.");
            AssertRecord(fixture.Directory, bytes);
            AssertOnlyAuthorityFiles(fixture.Directory);
            evidence["changedRequestsRefused"] = 4;
            evidence["rootFilesCreated"] = 0;
        });

        Check("F06 provisioning refuses prior root admission and held resources without rewriting", evidence =>
        {
            foreach (var holdResource in new[] { false, true })
            {
                using var fixture = CreateFixture(run, registry);
                var owner = fixture.Authority.ClaimRoot(NewDirectory(run, "existing-root"));
                if (holdResource) fixture.Authority.HoldResources(owner.Binding, Guid.NewGuid().ToString("D"), true, null);
                var bytes = Record(fixture.Directory);
                ExpectRefusal(() => fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId));
                AssertRecord(fixture.Directory, bytes);
            }
            evidence["rootAndResourceCases"] = 2;
        });

        Check("F06 provisioning handoff preserves original identity and stable request digest", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var intent = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            var original = Record(fixture.Directory);
            ExpectRefusal(() => fixture.Authority.PrepareProvisioningHandoff(Guid.NewGuid().ToString("D"), fixture.Plan.PlanDigest));
            ExpectRefusal(() => fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, Hash("wrong handoff digest")));
            AssertRecord(fixture.Directory, original);
            var ready = AdvanceSyntheticDeploymentToConfigured(fixture);
            var pending = fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, fixture.Plan.PlanDigest);
            Require(pending.Phase == "handoff-pending" && pending.Revision == 6 && IsNonce(pending.HandoffNonce), "Handoff did not persist its unique nonce and next revision.");
            Require(AuthorityJson.Bytes(pending).SequenceEqual(AuthorityJson.Bytes(
                ready with { Phase = "handoff-pending", Revision = 6, HandoffNonce = pending.HandoffNonce })),
                "Handoff changed immutable request, plan, authority, process, store or lock identity.");
            var bytes = Record(fixture.Directory);
            ExpectRefusal(() => fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId));
            ExpectRefusal(() => fixture.Authority.VerifyDiscovery());
            AssertRecord(fixture.Directory, bytes);
            using (var lease = DirectoryLease.Open(fixture.Directory))
            using (var free = lease.OpenExclusive(LockFile)) Require(free.Length == 0, "Handoff changed lock contents.");
            ExpectRefusal(() => HostAuthority.Open(fixture.Directory, registry, ProductVersion).Dispose());
            AssertRecord(fixture.Directory, bytes);
            evidence["pending"] = pending;
        });

        Check("F06 provisioning persists monotonic payload and SCM checkpoints in original authority record", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var original = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            var before = Record(fixture.Directory);
            ExpectRefusal(() => fixture.Authority.BeginScmCreation(fixture.OperationId, fixture.Plan.PlanDigest));
            AssertRecord(fixture.Directory, before);
            var staging = fixture.Authority.BeginPayloadStaging(fixture.OperationId, fixture.Plan.PlanDigest);
            Require(staging.Phase == "payload-staging-intent" && staging.Revision == 2 && staging.RequestDigest == original.RequestDigest,
                "Payload staging intent did not persist monotonically in the original request.");
            var stageReceipt = SyntheticStageReceipt(staging);
            var staged = fixture.Authority.CompletePayloadStagingForTest(fixture.OperationId, fixture.Plan.PlanDigest, stageReceipt);
            Require(staged.Phase == "payload-staged" && staged.Revision == 3 && staged.PayloadStage == stageReceipt,
                "The exact staging receipt was not persisted at payload-staged.");
            var scmIntent = fixture.Authority.BeginScmCreation(fixture.OperationId, fixture.Plan.PlanDigest);
            Require(scmIntent.Phase == "scm-create-intent" && scmIntent.Revision == 4 && scmIntent.PayloadStage == stageReceipt,
                "SCM create intent was not flushed before the native create call boundary.");
            var configured = fixture.Authority.CompleteScmRegistrationForTest(fixture.OperationId, fixture.Plan.PlanDigest, Hash("fixed scm configuration"));
            Require(configured.Phase == "service-configured" && configured.Revision == 5 && IsDigest(configured.ServiceConfigurationDigest!),
                "A readback-bound SCM configuration digest was not persisted.");
            var bytes = Record(fixture.Directory);
            var parsed = JsonNode.Parse(bytes)!;
            Require(parsed["machineProvisioningIntent"]!["payloadStage"] is not null &&
                parsed["machineProvisioningIntent"]!["serviceConfigurationDigest"]!.GetValue<string>() == configured.ServiceConfigurationDigest,
                "A deployment checkpoint was written outside the original authority record.");
            AssertOnlyAuthorityFiles(fixture.Directory);
            evidence["phases"] = new[] { "intent-recorded", "payload-staging-intent", "payload-staged", "scm-create-intent", "service-configured" };
            evidence["receipt"] = stageReceipt;
        });

        Check("F06 provisioning stage transitions reject wrong operation plan replay and malformed receipt unchanged", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            var staging = fixture.Authority.BeginPayloadStaging(fixture.OperationId, fixture.Plan.PlanDigest);
            var bytes = Record(fixture.Directory);
            ExpectRefusal(() => fixture.Authority.BeginPayloadStaging(Guid.NewGuid().ToString("D"), fixture.Plan.PlanDigest));
            ExpectRefusal(() => fixture.Authority.BeginPayloadStaging(fixture.OperationId, Hash("wrong plan")));
            var expectedReceipt = SyntheticStageReceipt(staging);
            foreach (var malformed in new[]
            {
                expectedReceipt with { OperationId = Guid.NewGuid().ToString("D") },
                expectedReceipt with { ProvisioningId = Guid.NewGuid().ToString("D") },
                expectedReceipt with { PlanDigest = Hash("wrong stage plan") },
                expectedReceipt with { PayloadDigest = Hash("wrong payload") },
                expectedReceipt with { RawManifestDigest = Hash("wrong manifest bytes") },
                expectedReceipt with { CanonicalManifestDigest = Hash("wrong canonical manifest") },
                expectedReceipt with { StoreIdentity = "different store" },
                expectedReceipt with { FileCount = expectedReceipt.FileCount + 1 },
                expectedReceipt with { TotalBytes = expectedReceipt.TotalBytes + 1 },
                expectedReceipt with { ClosureDigest = "not-a-digest" },
                expectedReceipt with { ManifestFileIdentity = "" },
            })
            {
                ExpectRefusal(() => fixture.Authority.CompletePayloadStagingForTest(fixture.OperationId, fixture.Plan.PlanDigest, malformed));
                AssertRecord(fixture.Directory, bytes);
            }
            var receipt = SyntheticStageReceipt(staging);
            fixture.Authority.CompletePayloadStagingForTest(fixture.OperationId, fixture.Plan.PlanDigest, receipt);
            var stagedBytes = Record(fixture.Directory);
            ExpectRefusal(() => fixture.Authority.CompletePayloadStagingForTest(fixture.OperationId, fixture.Plan.PlanDigest, receipt));
            ExpectRefusal(() => fixture.Authority.CompleteScmRegistrationForTest(fixture.OperationId, fixture.Plan.PlanDigest, Hash("out of order")));
            AssertRecord(fixture.Directory, stagedBytes);
            evidence["wrongOperationPlanAndReceiptRejected"] = 13;
            evidence["replayAndOutOfOrderRejected"] = 2;
        });

        Check("F06 provisioning inspection is stable and rejects mismatched request identity", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            AdvanceSyntheticDeploymentToConfigured(fixture);
            var expected = fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, fixture.Plan.PlanDigest);
            var bytes = Record(fixture.Directory);
            for (var index = 0; index < 2; index++)
            {
                var inspected = HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest);
                Require(AuthorityJson.Bytes(expected).SequenceEqual(AuthorityJson.Bytes(inspected)), "Inspection changed or replaced the original intent.");
                AssertRecord(fixture.Directory, bytes);
            }
            ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, Guid.NewGuid().ToString("D"), fixture.Plan.PlanDigest));
            ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, Hash("wrong inspect digest")));
            AssertRecord(fixture.Directory, bytes);
            evidence["stableInspections"] = 2;
        });

        Check("F06 provisioned record parsing revalidates final payload stage against the frozen plan", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var original = WriteSyntheticProvisionedRecord(fixture);
            var inspected = HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest);
            var stage = inspected.PayloadStage ?? throw new InvalidOperationException("The parsed final stage receipt is absent.");
            var receipt = inspected.ProvisionedReceipt ?? throw new InvalidOperationException("The parsed final receipt is absent.");
            Require(inspected.Phase == "provisioned" && inspected.Revision == 8,
                "A structurally valid synthetic final record did not parse as metadata.");
            Require(receipt.ServiceProcess.Identity.ExecutableDigest != receipt.PayloadDigest,
                "The synthetic entrypoint digest must differ from its payload manifest digest to exercise separate digest domains.");
            AssertRecord(fixture.Directory, original);
            var variants = new (string Name, Action<JsonNode> Mutate)[]
            {
                ("file-count", node => Intent(node)["payloadStage"]!["fileCount"] = stage.FileCount + 1),
                ("total-bytes", node => Intent(node)["payloadStage"]!["totalBytes"] = stage.TotalBytes + 1),
                ("store", node => Intent(node)["payloadStage"]!["storeIdentity"] = "different-final-stage-store"),
                ("payload-and-matching-receipt", node =>
                {
                    var changed = Hash("different-final-payload");
                    Intent(node)["payloadStage"]!["payloadDigest"] = changed;
                    Intent(node)["payloadStage"]!["canonicalManifestDigest"] = changed;
                    Intent(node)["provisionedReceipt"]!["payloadDigest"] = changed;
                    Intent(node)["provisionedReceipt"]!["canonicalManifestDigest"] = changed;
                }),
                ("manifest-and-matching-receipt", node =>
                {
                    var changed = Hash("different-final-manifest");
                    Intent(node)["payloadStage"]!["rawManifestDigest"] = changed;
                    Intent(node)["provisionedReceipt"]!["rawManifestDigest"] = changed;
                }),
                ("closure", node => Intent(node)["payloadStage"]!["closureDigest"] = "not-a-sha256"),
                ("manifest-file-identity", node => Intent(node)["payloadStage"]!["manifestFileIdentity"] = ""),
            };
            foreach (var variant in variants)
            {
                var node = JsonNode.Parse(original)!;
                variant.Mutate(node);
                var tampered = Encoding.UTF8.GetBytes(node.ToJsonString());
                File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), tampered);
                ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest));
                AssertRecord(fixture.Directory, tampered);
                AssertOnlyAuthorityFiles(fixture.Directory);
            }
            evidence["syntheticMetadataOnly"] = true;
            evidence["tamperedFinalStageFieldsRefused"] = variants.Select(variant => variant.Name).ToArray();
        });

        Check("F06 synthetic provisioned receipt remains bound to the original service writer and handoff", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var original = WriteSyntheticProvisionedRecord(fixture);
            var inspected = HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest);
            var receipt = inspected.ProvisionedReceipt ?? throw new InvalidOperationException("The parsed final receipt is absent.");
            Require(receipt.OperationId == fixture.OperationId && receipt.HandoffNonce == inspected.HandoffNonce &&
                inspected.ProvisionerProcess.UserSid == fixture.Plan.Plan.Policy.ClientSids[0],
                "The synthetic final metadata lost the original request, handoff, or provisioner.");
            AssertRecord(fixture.Directory, original);
            var variants = new (string Name, Action<JsonNode> Mutate)[]
            {
                ("receipt-service-process", node => Intent(node)["provisionedReceipt"]!["serviceProcess"]!["identity"]!["pid"] =
                    receipt.ServiceProcess.Identity.Pid + 1),
                ("record-service-process", node =>
                {
                    node["process"]!["identity"]!["pid"] = receipt.ServiceProcess.Identity.Pid + 1;
                    node["descriptor"]!["coordinatorProcessIdentity"]!["pid"] = receipt.ServiceProcess.Identity.Pid + 1;
                }),
                ("service-account", node =>
                {
                    Intent(node)["provisionedReceipt"]!["serviceProcess"]!["userSid"] = "S-1-5-18";
                    node["process"]!["userSid"] = "S-1-5-18";
                }),
                ("nonce", node => Intent(node)["provisionedReceipt"]!["handoffNonce"] = Hash("another-handoff")),
                ("operation", node => Intent(node)["provisionedReceipt"]!["operationId"] = Guid.NewGuid().ToString("D")),
                ("request", node => Intent(node)["provisionedReceipt"]!["requestDigest"] = Hash("another-request")),
                ("service-configuration", node => Intent(node)["provisionedReceipt"]!["serviceConfigurationDigest"] = Hash("another-scm-configuration")),
                ("authority-epoch", node => Intent(node)["provisionedReceipt"]!["authorityEpoch"] = Guid.NewGuid().ToString("D")),
            };
            foreach (var variant in variants)
            {
                var node = JsonNode.Parse(original)!;
                variant.Mutate(node);
                var tampered = Encoding.UTF8.GetBytes(node.ToJsonString());
                File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), tampered);
                ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest));
                AssertRecord(fixture.Directory, tampered);
                AssertOnlyAuthorityFiles(fixture.Directory);
            }
            evidence["syntheticMetadataOnly"] = true;
            evidence["tamperedFinalReceiptBindingsRefused"] = variants.Select(variant => variant.Name).ToArray();
        });

        Check("F06 provisioned service restart preserves authority and admitted root fences", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var original = WriteSyntheticProvisionedRecord(fixture);
            var originalNode = JsonNode.Parse(original)!;
            var authorityId = originalNode["descriptor"]!["authorityId"]!.GetValue<string>();
            var authorityEpoch = originalNode["descriptor"]!["authorityEpoch"]!.GetValue<string>();
            var recordedProcess = originalNode["process"]!.ToJsonString();
            fixture.Authority.Dispose();

            var firstRootPath = NewDirectory(run, "restart-root");
            using var firstRoot = DirectoryLease.Open(firstRootPath);
            RootAdmissionRequest request;
            using (var restarted = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                Require(restarted.Descriptor.AuthorityId == authorityId && restarted.Descriptor.AuthorityEpoch == authorityEpoch,
                    "Restart replaced the original authority identity.");
                Require(Record(fixture.Directory).SequenceEqual(original), "Restart rewrote the provisioned record before admitting a root.");
                request = RootRequest(restarted, firstRoot);
                var admitted = restarted.AdmitRoot(request, NativeIdentity.Current());
                Require(admitted.Owner == request.Owner && admitted.RecordDigest.Length == 64,
                    "Restarted service did not admit a root through the original authority.");
                var record = JsonNode.Parse(Record(fixture.Directory))!;
                Require(record["process"]!.ToJsonString() == recordedProcess,
                    "Root admission rewrote the historical service process evidence.");
                var claims = record["resourceClaims"]!.AsArray().Where(node => node!["resourceKind"]!.GetValue<string>() == "data-root").ToArray();
                Require(claims.Length == 1 && claims[0]!["fencingToken"]!.GetValue<long>() == 1,
                    "Root admission did not persist the first data-root fencing token.");
            }

            var admittedRecord = Record(fixture.Directory);
            using (var restarted = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                Require(Record(fixture.Directory).SequenceEqual(admittedRecord),
                    "Restart with an admitted root rewrote the stored record.");
                var replay = restarted.AdmitRoot(request, NativeIdentity.Current());
                Require(replay.Owner == request.Owner && Record(fixture.Directory).SequenceEqual(admittedRecord),
                    "Restart lost the admitted root or rewrote its idempotent receipt.");
                var secondRootPath = NewDirectory(run, "restart-root-second");
                using var secondRoot = DirectoryLease.Open(secondRootPath);
                var second = restarted.AdmitRoot(RootRequest(restarted, secondRoot), NativeIdentity.Current());
                var record = JsonNode.Parse(Record(fixture.Directory))!;
                var claims = record["resourceClaims"]!.AsArray().Where(node => node!["resourceKind"]!.GetValue<string>() == "data-root")!
                    .Select(node => node!["fencingToken"]!.GetValue<long>()).OrderBy(value => value).ToArray();
                Require(claims.SequenceEqual([1L, 2L]) && second.Owner.RootClaimId.Length > 0,
                    "Restart lost the monotonic data-root fence or reused a token.");
                Require(record["process"]!.ToJsonString() == recordedProcess && record["roots"]!.AsArray().Count == 2,
                    "Restart admission changed the historical process or root inventory.");
            }
            evidence["restarts"] = 1;
            evidence["rootAdmissions"] = 2;
            evidence["fencingTokens"] = new[] { 1L, 2L };
            evidence["authorityIdentityStable"] = true;
        });

        Check("F06 restart refuses admission while a data-root claim is unknown", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            fixture.Authority.Dispose();
            var rootPath = NewDirectory(run, "unknown-root");
            using var root = DirectoryLease.Open(rootPath);
            RootAdmissionRequest request;
            using (var restarted = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                request = RootRequest(restarted, root);
                restarted.AdmitRoot(request, NativeIdentity.Current());
            }
            var node = JsonNode.Parse(Record(fixture.Directory))!;
            var claim = node["resourceClaims"]!.AsArray().Single(value => value!["resourceKind"]!.GetValue<string>() == "data-root")!;
            claim["state"] = "unknown";
            File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), Encoding.UTF8.GetBytes(node.ToJsonString()));
            using (var restarted = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                var before = Record(fixture.Directory);
                ExpectCode(() => restarted.AdmitRoot(request, NativeIdentity.Current()), "OwnerRecoveryRequired");
                var other = RootRequest(restarted, root);
                ExpectCode(() => restarted.AdmitRoot(other, NativeIdentity.Current()), "OwnerRecoveryRequired");
                Require(Record(fixture.Directory).SequenceEqual(before),
                    "A refused unknown-claim admission rewrote the authority record.");
            }
            evidence["unknownReplayRefusal"] = "OwnerRecoveryRequired";
            evidence["unknownPhysicalRefusal"] = "OwnerRecoveryRequired";
            evidence["recordStable"] = true;
        });

        Check("F06 provisioning inspection rejects deleted or replaced coordination lock identities", evidence =>
        {
            foreach (var replace in new[] { false, true })
            {
                using var fixture = CreateFixture(run, registry);
                fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
                AdvanceSyntheticDeploymentToConfigured(fixture);
                var pending = fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, fixture.Plan.PlanDigest);
                var bytes = Record(fixture.Directory);
                using (var lease = DirectoryLease.Open(fixture.Directory))
                using (var originalLock = lease.OpenExclusive(LockFile))
                    Require(lease.GetOwnershipLockIdentity(originalLock, LockFile).Key == pending.LockIdentity,
                        "A valid handoff did not retain the original empty lock file identity.");

                var path = Path.Combine(fixture.Directory, LockFile);
                File.Delete(path);
                if (replace)
                {
                    using (var lease = DirectoryLease.Open(fixture.Directory))
                    using (var replacementLock = lease.OpenExclusive(LockFile))
                    {
                        Require(replacementLock.Length == 0, "The replacement lock fixture is not empty.");
                        Require(lease.GetOwnershipLockIdentity(replacementLock, LockFile).Key != pending.LockIdentity,
                            "The replacement file unexpectedly retained the original FILE_ID.");
                    }
                }
                ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion,
                    fixture.OperationId, fixture.Plan.PlanDigest));
                AssertRecord(fixture.Directory, bytes);
            }
            evidence["deletedAndReplacementLocksRefused"] = 2;
        });

        foreach (var phase in new[] { "intent-recorded", "payload-staging-intent", "payload-staged", "scm-create-intent", "service-configured", "handoff-pending" })
        {
            Check("F06 provisioning child exit retains " + phase + " and refuses open or empty recovery", evidence =>
            {
                var scope = NewDirectory(run, "child");
                var control = NewDirectory(scope, "control");
                var coordinator = Path.Combine(scope, "coordinator");
                var operationId = Guid.NewGuid().ToString("D");
                using var child = new ChildProcess(parent, schemaDirectory, phase, control, coordinator, operationId);
                var checkpoint = child.Checkpoint();
                Require(checkpoint.Process.Identity.Pid == child.Id, "Checkpoint belongs to another process.");
                NativeIdentity.Verify(checkpoint.Process);
                using var exit = NativeIdentity.ExitWitness.Capture(checkpoint.Process);
                var bytes = Record(coordinator);
                child.Exit();
                var inspected = HostAuthority.InspectProvisioning(coordinator, registry, ProductVersion, operationId, checkpoint.PlanDigest);
                Require(inspected.Phase == phase && inspected.ProvisionerProcess == checkpoint.Process,
                    "Child did not persist its original intent and writer through process exit.");
                AssertRecord(coordinator, bytes);
                using (var lease = DirectoryLease.Open(coordinator))
                using (var free = lease.OpenExclusive(LockFile)) Require(free.Length == 0, "Original writer lock was not available after exit.");
                ExpectRefusal(() => HostAuthority.Open(coordinator, registry, ProductVersion).Dispose());
                ExpectRefusal(() => HostAuthority.RecoverEmpty(coordinator, registry, ProductVersion, bytes, exit).Dispose());
                AssertRecord(coordinator, bytes);
                AssertOnlyAuthorityFiles(coordinator);
                evidence["childProcess"] = checkpoint.Process;
                evidence["exitCode"] = child.ExitCode;
                evidence["phase"] = inspected.Phase;
                evidence["requestDigest"] = inspected.RequestDigest;
            });
        }

        Check("F06 provisioning reads prior v1 intents without rewriting or ordinary recovery", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            var current = fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
            fixture.Authority.Dispose();
            var prior = current with { SchemaVersion = 1 };
            prior = prior with { RequestDigest = WireJson.Digest(AuthorityJson.Bytes(new
            {
                prior.SchemaVersion, prior.ProvisioningId, prior.OperationId, prior.PlanDigest, prior.FrozenPlan,
                prior.StoreIdentity, prior.LockIdentity, prior.AuthorityId, prior.AuthorityEpoch, prior.ProvisionerProcess,
            })) };
            var node = JsonNode.Parse(Record(fixture.Directory))!;
            node["machineProvisioningIntent"] = JsonNode.Parse(AuthorityJson.Bytes(prior));
            var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
            File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), bytes);
            var inspected = HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest);
            Require(inspected.SchemaVersion == 1 && inspected.Phase == "intent-recorded" && inspected.RequestDigest == prior.RequestDigest,
                "A previous v1 intent was silently upgraded or reinterpreted.");
            ExpectRefusal(() => HostAuthority.Open(fixture.Directory, registry, ProductVersion).Dispose());
            AssertRecord(fixture.Directory, bytes);
            evidence["priorIntentSchema"] = 1;
            evidence["recordRewritten"] = false;
        });

        Check("F06 provisioning rejects tampered phase revision nonce plan store lock and v14 records", evidence =>
        {
            var variants = new (string Name, Action<JsonNode> Mutate)[]
            {
                ("phase", node => Intent(node)["phase"] = "ready"),
                ("revision", node => Intent(node)["revision"] = 2),
                ("nonce-at-intent", node => Intent(node)["handoffNonce"] = Guid.NewGuid().ToString("D")),
                ("handoff-revision", node => Intent(node)["phase"] = "handoff-pending"),
                ("plan", node => Intent(node)["frozenPlan"]!["machine"]!["machineGuid"] = Guid.NewGuid().ToString("D")),
                ("store", node => Intent(node)["storeIdentity"] = "changed-store"),
                ("lock", node => Intent(node)["lockIdentity"] = "changed-lock"),
                ("request-digest", node => Intent(node)["requestDigest"] = Hash("changed request")),
                ("coordination-kind", node => node["coordinationKind"] = "isolated"),
                ("v14", node => node["schemaVersion"] = 14),
                ("handoff-nonce", node => Intent(node)["handoffNonce"] = "invalid-nonce"),
            };
            foreach (var variant in variants)
            {
                using var fixture = CreateFixture(run, registry);
                fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId);
                if (variant.Name == "handoff-nonce")
                {
                    AdvanceSyntheticDeploymentToConfigured(fixture);
                    fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, fixture.Plan.PlanDigest);
                }
                fixture.Authority.Dispose();
                var node = JsonNode.Parse(Record(fixture.Directory))!;
                variant.Mutate(node);
                var tampered = Encoding.UTF8.GetBytes(node.ToJsonString());
                File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), tampered);
                ExpectRefusal(() => HostAuthority.InspectProvisioning(fixture.Directory, registry, ProductVersion, fixture.OperationId, fixture.Plan.PlanDigest));
                ExpectRefusal(() => HostAuthority.Open(fixture.Directory, registry, ProductVersion).Dispose());
                AssertRecord(fixture.Directory, tampered);
                AssertOnlyAuthorityFiles(fixture.Directory);
            }
            evidence["tamperedFieldsRefused"] = variants.Select(variant => variant.Name).ToArray();
        });

        foreach (var phase in new[] { "intent-recorded", "payload-staging-intent" })
        {
            Check("F06 provisioning resume continues original " + phase + " record after original writer exit", evidence =>
            {
                var scope = NewDirectory(run, "resume");
                var control = NewDirectory(scope, "control");
                var coordinator = Path.Combine(scope, "coordinator");
                var operationId = Guid.NewGuid().ToString("D");
                using var child = new ChildProcess(parent, schemaDirectory, phase, control, coordinator, operationId);
                var checkpoint = child.Checkpoint();
                using var exit = NativeIdentity.ExitWitness.Capture(checkpoint.Process);
                var bytes = Record(coordinator);
                child.Exit();
                var before = HostAuthority.InspectProvisioning(coordinator, registry, ProductVersion, operationId, checkpoint.PlanDigest);
                Require(before.Phase == phase, "The child did not persist its expected phase.");
                MachineProvisioningIntent pending;
                {
                    using var resumed = HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                        operationId, checkpoint.PlanDigest, exit);
                    Require(resumed.Process.Identity.Pid != checkpoint.Process.Identity.Pid,
                        "The resumed writer did not bind the live process while retaining the recorded one.");
                    var intent = before;
                    if (phase == "intent-recorded") intent = resumed.BeginPayloadStaging(operationId, checkpoint.PlanDigest);
                    Require(intent.Phase == "payload-staging-intent" && intent.Revision == 2 && intent.RequestDigest == before.RequestDigest,
                        "A resumed writer did not continue the original request digest.");
                    intent = resumed.CompletePayloadStagingForTest(operationId, checkpoint.PlanDigest, SyntheticStageReceipt(intent));
                    Require(intent.Phase == "payload-staged" && intent.Revision == 3 && intent.ProvisionerProcess == checkpoint.Process,
                        "The resumed writer replaced the original provisioner identity.");
                    resumed.BeginScmCreation(operationId, checkpoint.PlanDigest);
                    resumed.CompleteScmRegistrationForTest(operationId, checkpoint.PlanDigest, Hash("synthetic fixed SCM configuration"));
                    pending = resumed.PrepareProvisioningHandoff(operationId, checkpoint.PlanDigest);
                    Require(pending.Phase == "handoff-pending" && pending.Revision == 6 && IsNonce(pending.HandoffNonce),
                        "A resumed writer did not publish the original handoff phase.");
                }
                var final = HostAuthority.InspectProvisioning(coordinator, registry, ProductVersion, operationId, checkpoint.PlanDigest);
                Require(final.Phase == "handoff-pending" && final.Revision == 6 && final.RequestDigest == before.RequestDigest &&
                    final.ProvisionerProcess == checkpoint.Process && final.LockIdentity == before.LockIdentity &&
                    final.StoreIdentity == before.StoreIdentity && final.HandoffNonce == pending.HandoffNonce,
                    "Resume changed the original request, plan, writer, store or lock identity.");
                Require(JsonNode.DeepEquals(JsonNode.Parse(bytes)!["descriptor"], JsonNode.Parse(Record(coordinator))!["descriptor"]),
                    "Resume replaced the original authority descriptor.");
                using (var lease = DirectoryLease.Open(coordinator))
                using (var free = lease.OpenExclusive(LockFile)) Require(free.Length == 0, "The resumed writer did not release the original lock.");
                AssertOnlyAuthorityFiles(coordinator);
                evidence["phase"] = phase;
                evidence["finalPhase"] = final.Phase;
                evidence["originalWriterPreserved"] = true;
                evidence["resumedWriterPid"] = Environment.ProcessId;
            });
        }

        Check("F06 provisioning resume refuses a live writer, another plan or operation, and post-handoff records", evidence =>
        {
            var scope = NewDirectory(run, "resume-refusal");
            var control = NewDirectory(scope, "control");
            var coordinator = Path.Combine(scope, "coordinator");
            var operationId = Guid.NewGuid().ToString("D");
            using var child = new ChildProcess(parent, schemaDirectory, "intent-recorded", control, coordinator, operationId);
            child.WaitForCheckpointFile();
            ChildCheckpoint checkpoint;
            using (var checkpointLease = child.HoldCheckpointForTest())
            {
                using var retryObserved = new ManualResetEventSlim();
                var retryCount = 0;
                var releaseCheckpoint = Task.Run(() =>
                {
                    retryObserved.Wait();
                    checkpointLease.Dispose();
                });
                try
                {
                    checkpoint = child.Checkpoint(() =>
                    {
                        Interlocked.Increment(ref retryCount);
                        retryObserved.Set();
                    });
                }
                finally
                {
                    retryObserved.Set();
                    releaseCheckpoint.GetAwaiter().GetResult();
                }
                Require(retryCount > 0, "Checkpoint reading did not retry after a Windows sharing or lock violation.");
            }
            using var exit = NativeIdentity.ExitWitness.Capture(checkpoint.Process);
            var bytes = Record(coordinator);
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                operationId, checkpoint.PlanDigest, exit).Dispose());
            AssertRecord(coordinator, bytes);
            child.Exit();
            var reviewed = HostAuthority.InspectProvisioning(coordinator, registry, ProductVersion, operationId,
                checkpoint.PlanDigest);
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                operationId, checkpoint.PlanDigest, exit,
                new AuthorityResumeExpectation(reviewed.Revision + 1, reviewed.Phase, Hash(bytes))).Dispose());
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                operationId, checkpoint.PlanDigest, exit,
                new AuthorityResumeExpectation(reviewed.Revision, reviewed.Phase, Hash("stale record bytes"))).Dispose());
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                operationId, checkpoint.PlanDigest, exit,
                new AuthorityResumeExpectation(reviewed.Revision,
                    reviewed.Phase == "intent-recorded" ? "payload-staged" : "intent-recorded", Hash(bytes))).Dispose());
            AssertRecord(coordinator, bytes);
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                operationId, Hash("another plan"), exit).Dispose());
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(coordinator, registry, ProductVersion,
                Guid.NewGuid().ToString("D"), checkpoint.PlanDigest, exit).Dispose());
            AssertRecord(coordinator, bytes);
            var settled = Record(coordinator);
            evidence["transientCheckpointSharingLockRetried"] = true;

            var handoffScope = NewDirectory(run, "resume-refusal");
            var handoffControl = NewDirectory(handoffScope, "control");
            var handoffCoordinator = Path.Combine(handoffScope, "coordinator");
            var handoffOperation = Guid.NewGuid().ToString("D");
            using var handoffChild = new ChildProcess(parent, schemaDirectory, "handoff-pending", handoffControl, handoffCoordinator, handoffOperation);
            var handoffCheckpoint = handoffChild.Checkpoint();
            using var handoffExit = NativeIdentity.ExitWitness.Capture(handoffCheckpoint.Process);
            var handoffBytes = Record(handoffCoordinator);
            handoffChild.Exit();
            ExpectRefusal(() => HostAuthority.ResumeProvisioningForTest(handoffCoordinator, registry, ProductVersion,
                handoffOperation, handoffCheckpoint.PlanDigest, handoffExit).Dispose());
            AssertRecord(handoffCoordinator, handoffBytes);
            evidence["liveWriterRefused"] = true;
            evidence["staleReviewedSnapshotRefused"] = 3;
            evidence["changedPlanAndOperationRefused"] = 2;
            evidence["postHandoffRefused"] = true;
            Require(settled.SequenceEqual(Record(coordinator)), "A refused resume rewrote the original record.");
        });

        Check("F06 stored payload revalidation re-proves the original staged closure and refuses drift", evidence =>
        {
            using var current = WindowsIdentity.GetCurrent();
            var owner = current.User ?? throw new InvalidOperationException("A fixture owner is required.");
            var variants = new List<string>();
            foreach (var variant in new[] { "accepted", "file-tamper", "replaced-target" })
            {
                var fixture = CreateStagedFixture(run, registry, owner);
                ProvisioningPayloadStager.RevalidateStoredPayloadForTest(fixture.Intent, fixture.Store, owner);
                if (variant == "file-tamper")
                {
                    var target = Path.Combine(fixture.Store, "bin", fixture.Receipt.PayloadDigest);
                    var file = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
                        .First(path => !string.Equals(Path.GetFileName(path), "payload-manifest.json", StringComparison.OrdinalIgnoreCase));
                    File.AppendAllText(file, "drift");
                    ExpectRefusal(() => ProvisioningPayloadStager.RevalidateStoredPayloadForTest(fixture.Intent, fixture.Store, owner));
                }
                else if (variant == "replaced-target")
                {
                    var target = Path.Combine(fixture.Store, "bin", fixture.Receipt.PayloadDigest);
                    Directory.Move(target, target + "-moved");
                    Directory.CreateDirectory(target);
                    ExpectRefusal(() => ProvisioningPayloadStager.RevalidateStoredPayloadForTest(fixture.Intent, fixture.Store, owner));
                }
                variants.Add(variant);
            }
            evidence["variants"] = variants.ToArray();
            evidence["productionTrust"] = false;
        });

        Check("F06 apply and resume entry validation never touches machine state", evidence =>
        {
            var plan = FreezePlan(Path.Combine(NewDirectory(run, "apply-plan"), "absent-coordinator"));
            var operationId = Guid.NewGuid().ToString("D");
            Require(AuthorityApply.IsCanonicalOperationId(operationId) && AuthorityApply.IsSha256(plan.PlanDigest),
                "Canonical identifiers were rejected.");
            Require(!AuthorityApply.IsCanonicalOperationId(operationId.ToUpperInvariant()) &&
                !AuthorityApply.IsCanonicalOperationId(Guid.Empty.ToString("D")) &&
                !AuthorityApply.IsSha256(plan.PlanDigest.ToUpperInvariant()) && !AuthorityApply.IsSha256("short"),
                "Non-canonical identifiers were accepted.");
            var invalid = new[]
            {
                AuthorityApply.Apply(plan, "not-a-uuid", plan.PlanDigest, registry, ProductVersion),
                AuthorityApply.Apply(plan, operationId, Hash("other plan"), registry, ProductVersion),
                AuthorityApply.Apply(plan, operationId, plan.PlanDigest.ToUpperInvariant(), registry, ProductVersion),
                AuthorityApply.Apply(null!, operationId, plan.PlanDigest, registry, ProductVersion),
                AuthorityApply.Apply(plan with { PlanDigest = Hash("tampered plan") }, operationId, Hash("tampered plan"),
                    registry, ProductVersion),
                AuthorityApply.Resume("not-a-uuid", plan.PlanDigest, registry, ProductVersion),
                AuthorityApply.Resume(operationId, "short", registry, ProductVersion),
            };
            Require(invalid.All(result => result.State == "invalid-plan" && result.ExitCode == 2 && result.Original is null),
                "Invalid apply or resume arguments did not fail closed as invalid-plan without observation.");
            evidence["invalidRequests"] = invalid.Length;
            evidence["machineStateTouched"] = false;
        });

        Check("F06 decommission apply retires the fixed service, payload and SCM into a tombstone", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var lifecycle = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = DecommissionPlan(fixture, lifecycle);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var effects = new RecordingDecommissionEffects();
            var result = AuthorityDecommissionApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest,
                registry, ProductVersion, effects, () => { });
            Require(result.State == "retired" && result.Phase == "committed" && result.ExitCode == 0 &&
                effects.Stops == 1 && effects.ServiceDeletes == 1 && effects.PayloadDeletes == 1,
                "Decommission did not complete the ordered stop/delete/payload/commit transaction.");
            var target = HostAuthority.ReadDecommission(fixture.Directory, operation, registry, ProductVersion);
            Require(target is { CoordinationKind: "retired", Provisioning: null } && target.Intent.Phase == "committed" &&
                target.Intent.PayloadState == "removed" && target.Intent.ScmState == "removed" &&
                target.Intent.OriginalRevision == lifecycle.Revision &&
                target.Intent.OriginalRecordDigest == lifecycle.RecordDigest,
                "The committed retirement tombstone lost its original record or effect states.");
            var status = AuthorityDecommissionApply.Status(operation, target!);
            Require(status.State == "retired" && status.ExitCode == 0 && status.CurrentHealth == "retired" &&
                status.Blockers.IsEmpty && !status.AuthorityReady && !status.ExecutionAvailable,
                "The committed retirement status was not a closed, non-authoritative tombstone.");
            evidence["phases"] = new[] { "intent-recorded", "scm-retiring", "scm-retired", "payload-removed", "committed" };
            evidence["effects"] = new { effects.Stops, effects.ServiceDeletes, effects.PayloadDeletes };
        });

        Check("F06 decommission resume continues a failed SCM retirement without replaying intent", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var lifecycle = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = DecommissionPlan(fixture, lifecycle);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var failing = new RecordingDecommissionEffects { FailServiceDelete = true };
            var failed = AuthorityDecommissionApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest,
                registry, ProductVersion, failing, () => { });
            Require(failed.State == "RecoveryRequired" && failed.Phase == "scm-retiring" &&
                failed.Error == "service-delete-failed",
                "A failed SCM delete did not stop at the persisted retiring phase.");
            var partial = HostAuthority.ReadDecommission(fixture.Directory, operation, registry, ProductVersion);
            Require(partial is { Intent.Phase: "scm-retiring" } && partial.Intent.Revision == 2,
                "The failed retirement did not persist its exact resumable phase.");
            var partialStatus = AuthorityDecommissionApply.Status(operation, partial!);
            Require(partialStatus.State == "RecoveryRequired" && partialStatus.ExitCode == 4 &&
                partialStatus.CurrentHealth == "retirement-incomplete",
                "An unfinished retirement was not reported as recoverable.");
            var resumed = AuthorityDecommissionApply.ResumeForTest(fixture.Directory, operation, plan.PlanDigest,
                registry, ProductVersion, new RecordingDecommissionEffects(), () => { });
            Require(resumed.State == "retired" && resumed.Phase == "committed",
                "Resume did not continue the persisted decommission intent.");
            evidence["failedPhase"] = failed.Phase;
            evidence["resumedPhase"] = resumed.Phase;
        });

        Check("F06 service activation commit is a no-op without an upgrade intent", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var before = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            fixture.Authority.Dispose();
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                service.CompleteFixedUpgrade();
                service.CompleteFixedUpgrade();
            }
            var after = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            Require(after.RecordDigest == before.RecordDigest && after.PayloadDigest == before.PayloadDigest &&
                HostAuthority.ReadUpgrade(fixture.Directory, before.OperationId, registry, ProductVersion) is null,
                "An activation without an upgrade intent changed the provisioning record.");
            evidence["upgradeIntent"] = "absent";
        });

        Check("F06 service upgrade commits the target payload through the fixed service handoff", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var original = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = UpgradePlan(fixture, original, out var targetPayload, out var targetImage);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var effects = new RecordingUpgradeEffects { OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload };
            var started = AuthorityUpgradeApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest, registry,
                ProductVersion, effects, () => { });
            Require(started.State == "started" && started.Phase == "handoff-pending" && started.Revision == 4 &&
                effects.Stops == 1 && effects.Stages == 1 && effects.Configures == 1 && effects.Starts == 1 &&
                effects.HealthChecks == 1 && effects.LastConfiguredImage == targetImage,
                "The upgrade did not stage and hand off the exact target payload once: " +
                started.State + "/" + started.Phase + "/" + started.Error + " detail=" + started.Detail + " effects=" +
                effects.Stops + "," + effects.Stages + "," + effects.Configures + "," + effects.Starts + "," + effects.HealthChecks);
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                service.AdvanceFixedUpgradeFromServiceForTest(targetImage);
                service.CompleteFixedUpgrade();
            }
            var upgraded = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(upgraded.Intent.Phase == "committed" && upgraded.Intent.Revision == 6 &&
                upgraded.Intent.TargetPayloadDigest == targetPayload && upgraded.Intent.TargetImagePath == targetImage &&
                upgraded.Intent.BinDirectoryIdentity == "fixture-bin-file-id" &&
                upgraded.Intent.TargetDirectoryIdentity == "fixture-upgrade-target-file-id" &&
                upgraded.Intent.ServiceProcess == upgraded.Provisioning.ProvisionedReceipt!.ServiceProcess,
                "The service-owned commit lost its target or live process binding.");
            var committed = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            Require(committed.PayloadDigest == targetPayload && committed.ImagePath == targetImage &&
                committed.ServiceConfigurationDigest == upgraded.Intent.TargetServiceConfigurationDigest &&
                committed.OperationId == original.OperationId && committed.RecordDigest == upgraded.RecordDigest,
                "The upgraded lifecycle inventory did not report the effective target payload and image.");
            var manifest = File.ReadAllText(Path.Combine(fixture.Directory, "provisioning-manifest.json"));
            Require(manifest.Contains(targetPayload, StringComparison.Ordinal) && !manifest.Contains(original.PayloadDigest!, StringComparison.Ordinal),
                "The upgrade did not replace the client manifest with the target payload.");
            evidence["phases"] = new[] { "intent-recorded", "payload-staged", "scm-configured", "handoff-pending", "new-started", "committed" };
            evidence["targetPayload"] = targetPayload;
            evidence["effects"] = new { effects.Stops, effects.Stages, effects.Configures, effects.Starts, effects.HealthChecks };
        });

        Check("F06 service upgrade resume continues a staged payload without replaying staging", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var original = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = UpgradePlan(fixture, original, out var targetPayload, out var targetImage);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var interrupted = new RecordingUpgradeEffects
            {
                OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload, FailConfigure = true,
            };
            var failed = AuthorityUpgradeApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest, registry,
                ProductVersion, interrupted, () => { });
            Require(failed.State == "RecoveryRequired" && interrupted.Stages == 1 && interrupted.Configures == 1,
                "A configuration interruption did not stop after the staged payload was published.");
            var staged = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(staged.Intent.Phase == "payload-staged" && staged.Intent.Revision == 2 &&
                staged.Intent.TargetDirectoryIdentity == "fixture-upgrade-target-file-id",
                "The interrupted upgrade did not persist its staged closure.");
            var resumedEffects = new RecordingUpgradeEffects
            {
                OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload,
            };
            var resumed = AuthorityUpgradeApply.ResumeForTest(fixture.Directory, operation, plan.PlanDigest, registry,
                ProductVersion, resumedEffects, () => { });
            Require(resumed.State == "started" && resumed.Phase == "handoff-pending" &&
                resumedEffects.Stops == 1 && resumedEffects.Stages == 0 && resumedEffects.Configures == 1 &&
                resumedEffects.LastConfiguredImage == targetImage,
                "Resume replayed payload staging instead of continuing the persisted closure: " +
                resumed.State + "/" + resumed.Phase + "/" + resumed.Error + " detail=" + resumed.Detail + " effects=" +
                resumedEffects.Stops + "," + resumedEffects.Stages + "," + resumedEffects.Configures);
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                service.AdvanceFixedUpgradeFromServiceForTest(targetImage);
                service.CompleteFixedUpgrade();
            }
            var committed = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(committed.Intent.Phase == "committed" && committed.Intent.Revision == 6,
                "The resumed upgrade did not reach the service-owned commit.");
            evidence["interruptedPhase"] = staged.Intent.Phase;
            evidence["resumedStageEffects"] = resumedEffects.Stages;
            evidence["resumedPhase"] = committed.Intent.Phase;
        });

        Check("F06 service upgrade resume restages an interrupted staging phase", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var original = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = UpgradePlan(fixture, original, out var targetPayload, out var targetImage);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            using (var interrupted = HostAuthority.ResumeUpgradeForTest(fixture.Directory, plan, operation,
                plan.PlanDigest, registry, ProductVersion, () => { }))
            {
                var staging = interrupted.BeginUpgradeTargetStaging(interrupted.Upgrade!);
                Require(staging.Phase == "payload-staged" && staging.Revision == 2 &&
                    staging.TargetDirectoryIdentity.Length == 0,
                    "The interrupted staging fixture did not persist an unbound payload phase.");
            }
            var persisted = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(persisted.Intent.Phase == "payload-staged" && persisted.Intent.TargetDirectoryIdentity.Length == 0,
                "The interrupted staging phase did not survive the writer exit.");
            var effects = new RecordingUpgradeEffects
            {
                OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload,
            };
            var resumed = AuthorityUpgradeApply.ResumeForTest(fixture.Directory, operation, plan.PlanDigest, registry,
                ProductVersion, effects, () => { });
            Require(resumed.State == "started" && resumed.Phase == "handoff-pending" &&
                effects.Stages == 1 && effects.Configures == 1 && effects.LastConfiguredImage == targetImage,
                "Resume did not re-stage an incomplete payload phase: " + resumed.State + "/" + resumed.Phase + "/" +
                resumed.Error + " detail=" + resumed.Detail + " effects=" + effects.Stages + "," +
                effects.Configures + "," + effects.LastConfiguredImage);
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                service.AdvanceFixedUpgradeFromServiceForTest(targetImage);
                service.CompleteFixedUpgrade();
            }
            var committed = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(committed.Intent.Phase == "committed" && committed.Intent.Revision == 6,
                "The restaged upgrade did not reach the service-owned commit.");
            evidence["persistedPhase"] = persisted.Intent.Phase;
            evidence["restageEffects"] = effects.Stages;
            evidence["resumedPhase"] = committed.Intent.Phase;
        });

        Check("F06 service upgrade rolls back to the original payload when target health fails", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var original = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = UpgradePlan(fixture, original, out var targetPayload, out var targetImage);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var effects = new RecordingUpgradeEffects
            {
                OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload, FailTargetHealth = true,
            };
            var rolled = AuthorityUpgradeApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest, registry,
                ProductVersion, effects, () => { });
            Require(rolled.State == "rolled-back" && rolled.Phase == "rolled-back" &&
                effects.Stops == 2 && effects.Configures == 2 && effects.Starts == 2 && effects.HealthChecks == 2 &&
                effects.LastConfiguredImage == original.ImagePath,
                "A target health failure did not restore the original service configuration: " +
                rolled.State + "/" + rolled.Phase + "/" + rolled.Error + " detail=" + rolled.Detail + " effects=" +
                effects.Stops + "," + effects.Configures + "," + effects.Starts + "," + effects.HealthChecks);
            var rollback = HostAuthority.ReadUpgrade(fixture.Directory, operation, registry, ProductVersion)!;
            Require(rollback.Intent.Phase == "rollback-started" && rollback.Intent.Revision == 7 &&
                rollback.Intent.ServiceProcess is null && rollback.Intent.RollbackServiceProcess is null,
                "Rollback was not persisted before the original service supplied its process proof.");
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                var completed = service.CompleteUpgradeRollbackFromServiceForTest(original.ImagePath!);
                Require(completed.Phase == "rolled-back" && completed.Revision == 8 &&
                    completed.RollbackServiceProcess == service.Process,
                    "The restored service did not commit the rollback phase.");
            }
            var restored = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            Require(restored.PayloadDigest == original.PayloadDigest &&
                restored.ServiceConfigurationDigest == original.ServiceConfigurationDigest &&
                restored.ImagePath == original.ImagePath,
                "Rollback did not restore the effective original payload and image.");
            evidence["failedTargetImage"] = targetImage;
            evidence["restoredImage"] = restored.ImagePath;
            evidence["effects"] = new { effects.Stops, effects.Configures, effects.Starts, effects.HealthChecks };
        });

        Check("F06 decommission after an upgrade removes both target and superseded payloads", evidence =>
        {
            using var fixture = CreateFixture(run, registry);
            WriteSyntheticProvisionedRecord(fixture);
            var original = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            var plan = UpgradePlan(fixture, original, out var targetPayload, out var targetImage);
            var operation = Guid.NewGuid().ToString("D");
            fixture.Authority.Dispose();
            var effects = new RecordingUpgradeEffects { OriginalPayload = original.PayloadDigest!, TargetPayload = targetPayload };
            var started = AuthorityUpgradeApply.ApplyForTest(fixture.Directory, plan, operation, plan.PlanDigest, registry,
                ProductVersion, effects, () => { });
            Require(started.State == "started", "The prerequisite upgrade did not start: " +
                started.State + "/" + started.Phase + "/" + started.Error);
            using (var service = HostAuthority.AcquireProvisionedServiceForTest(fixture.Directory, registry, ProductVersion))
            {
                service.AdvanceFixedUpgradeFromServiceForTest(targetImage);
                service.CompleteFixedUpgrade();
            }
            var upgraded = HostAuthority.ReadLifecycleInventory(fixture.Directory, registry, ProductVersion);
            Require(upgraded.PayloadDigest == targetPayload, "The prerequisite upgrade did not commit.");
            var decommissionPlan = DecommissionPlan(fixture, upgraded);
            var retirement = Guid.NewGuid().ToString("D");
            var retiredEffects = new RecordingDecommissionEffects();
            var retired = AuthorityDecommissionApply.ApplyForTest(fixture.Directory, decommissionPlan, retirement,
                decommissionPlan.PlanDigest, registry, ProductVersion, retiredEffects, () => { });
            Require(retired.State == "retired" && retired.Phase == "committed" && retiredEffects.PayloadDeletes == 2,
                "Decommission did not remove the upgraded target and the superseded payload: " +
                retired.State + "/" + retired.Phase + "/" + retired.Error + " detail=" + retired.Detail +
                " deletes=" + retiredEffects.PayloadDeletes + " serviceDeletes=" + retiredEffects.ServiceDeletes);
            var tombstone = HostAuthority.ReadDecommission(fixture.Directory, retirement, registry, ProductVersion)!;
            Require(tombstone.Intent.PayloadDigest == targetPayload &&
                tombstone.Intent.PreviousPayloadDigest == original.PayloadDigest,
                "The retirement tombstone lost the superseded payload identity.");
            evidence["removedPayloads"] = new[] { tombstone.Intent.PreviousPayloadDigest, tombstone.Intent.PayloadDigest };
            evidence["payloadDeletes"] = retiredEffects.PayloadDeletes;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            Console.Error.WriteLine("START " + name);
            var evidence = new Dictionary<string, object?> { ["scope"] = "isolated-software-provisioning-intent-kernel",
                ["deploymentProof"] = false, ["scmEffects"] = 0, ["protectedDirectoryCreationProof"] = false, ["crossSidProof"] = false };
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
            Console.Error.WriteLine($"END {name} (passed={results[^1].Passed})");
        }
    }

    internal static int RunChild(string[] args)
    {
        string? control = null;
        try
        {
            Require(args.Length == 6 && args[0] is ("intent-recorded" or "payload-staging-intent" or "payload-staged" or
                "scm-create-intent" or "service-configured" or "handoff-pending"), "Invalid provisioning child mode.");
            var scratch = ValidateScratch(args[1]);
            var registry = ContractRegistry.Load(args[2]);
            control = ValidateChildPath(scratch, args[3], true);
            var coordinator = ValidateChildPath(scratch, args[4], false);
            Require(!Directory.Exists(coordinator) && !File.Exists(coordinator) && Guid.TryParseExact(args[5], "D", out _), "Child coordinator must be absent and operation ID canonical.");
            var plan = FreezePlan(coordinator);
            Directory.CreateDirectory(coordinator);
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var initial = authority.PrepareProvisioning(plan, args[5]);
            if (args[0] != "intent-recorded")
            {
                authority.BeginPayloadStaging(args[5], plan.PlanDigest);
                if (args[0] != "payload-staging-intent")
                {
                    authority.CompletePayloadStagingForTest(args[5], plan.PlanDigest, SyntheticStageReceipt(initial));
                    if (args[0] != "payload-staged")
                    {
                        authority.BeginScmCreation(args[5], plan.PlanDigest);
                        if (args[0] != "scm-create-intent")
                        {
                            authority.CompleteScmRegistrationForTest(args[5], plan.PlanDigest, Hash("synthetic fixed SCM configuration"));
                            if (args[0] == "handoff-pending") authority.PrepareProvisioningHandoff(args[5], plan.PlanDigest);
                        }
                    }
                }
            }
            var checkpoint = Path.Combine(control, "checkpoint.json");
            File.WriteAllBytes(checkpoint + ".tmp", AuthorityJson.Bytes(new ChildCheckpoint(NativeIdentity.Current(), plan.PlanDigest)));
            File.Move(checkpoint + ".tmp", checkpoint);
            WaitUntil(() => File.Exists(Path.Combine(control, "release")), "Parent did not release the child checkpoint.");
            Environment.Exit(77);
            return 77;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            try { Console.Error.WriteLine(error); } catch (IOException) { }
            if (control is not null) File.WriteAllText(Path.Combine(control, "failure.txt"), error.ToString());
            return 1;
        }
    }

    private static RootAdmissionRequest RootRequest(HostAuthority authority, DirectoryLease root)
    {
        var process = NativeIdentity.Current();
        return new(new RootOwnerBinding(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"), process.UserSid, authority.Descriptor.AuthorityId,
            authority.Descriptor.AuthorityEpoch, Guid.NewGuid().ToString("D"), process.LogonSessionId),
            root.Path, root.IdentityKey, SyntheticLockIdentity(), Guid.NewGuid().ToString("D"));
    }

    private static string SyntheticLockIdentity() =>
        @"\\?\volume{" + Guid.NewGuid().ToString("D").ToLowerInvariant() + @"}\|fileid128:" + Hash("synthetic root lock")[..32];

    private static Fixture CreateFixture(string parent, ContractRegistry registry)
    {
        var scope = NewDirectory(parent, "fixture");
        var coordinator = Path.Combine(scope, "coordinator");
        var plan = FreezePlan(coordinator);
        Directory.CreateDirectory(coordinator);
        return new(coordinator, plan, Guid.NewGuid().ToString("D"), HostAuthority.Open(coordinator, registry, ProductVersion));
    }

    private static MachineProvisioningIntent AdvanceSyntheticDeploymentToConfigured(Fixture fixture) =>
        AdvanceSyntheticDeploymentToConfigured(fixture.Authority, fixture.Plan, fixture.OperationId,
            fixture.Authority.PrepareProvisioning(fixture.Plan, fixture.OperationId));

    private static MachineProvisioningIntent AdvanceSyntheticDeploymentToConfigured(HostAuthority authority,
        AuthorityPlanResult plan, string operationId, MachineProvisioningIntent intent)
    {
        authority.BeginPayloadStaging(operationId, plan.PlanDigest);
        intent = authority.CompletePayloadStagingForTest(operationId, plan.PlanDigest, SyntheticStageReceipt(intent));
        authority.BeginScmCreation(operationId, plan.PlanDigest);
        return authority.CompleteScmRegistrationForTest(operationId, plan.PlanDigest, Hash("synthetic fixed SCM configuration"));
    }

    private static ProvisioningPayloadStageReceipt SyntheticStageReceipt(MachineProvisioningIntent intent) =>
        new(1, intent.ProvisioningId, intent.OperationId, intent.PlanDigest, intent.FrozenPlan.TargetPayload.PayloadDigest!,
            intent.FrozenPlan.TargetPayload.ManifestDigest!, intent.FrozenPlan.TargetPayload.PayloadDigest!, intent.StoreIdentity,
            "fixture-bin-file-id", "fixture-payload-file-id", "fixture-manifest-file-id", Hash("synthetic closure"),
            intent.FrozenPlan.TargetPayload.FileCount, Math.Max(1, intent.FrozenPlan.TargetPayload.TotalBytes));

    // Serialized data-parser fixture only. This never invokes the production
    // service handoff writer and cannot supply native SCM, token, or payload proof.
    private static byte[] WriteSyntheticProvisionedRecord(Fixture fixture)
    {
        AdvanceSyntheticDeploymentToConfigured(fixture);
        var pending = fixture.Authority.PrepareProvisioningHandoff(fixture.OperationId, fixture.Plan.PlanDigest);
        var service = pending.ProvisionerProcess with
        {
            UserSid = AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName),
            Identity = pending.ProvisionerProcess.Identity with { ExecutableDigest = Hash("synthetic service entrypoint") },
        };
        var stage = pending.PayloadStage ?? throw new InvalidOperationException("The synthetic stage receipt is absent.");
        var receipt = new ProvisioningReceipt(1, pending.ProvisioningId, pending.OperationId, pending.PlanDigest,
            pending.RequestDigest, pending.HandoffNonce!, pending.AuthorityId, pending.AuthorityEpoch, pending.StoreIdentity,
            pending.LockIdentity, stage.PayloadDigest, stage.RawManifestDigest, stage.CanonicalManifestDigest,
            pending.ServiceConfigurationDigest!, service, "2026-12-07T00:00:00.000Z", "fixed-service-running-identity-verified");
        var final = pending with { Revision = 8, Phase = "provisioned", ProvisionedReceipt = receipt };
        var node = JsonNode.Parse(Record(fixture.Directory))!;
        node["machineProvisioningIntent"] = JsonNode.Parse(AuthorityJson.Bytes(final));
        node["process"] = JsonNode.Parse(AuthorityJson.Bytes(service));
        node["descriptor"]!["coordinatorProcessIdentity"] = JsonNode.Parse(AuthorityJson.Bytes(service.Identity));
        node["descriptor"]!["bootIdentity"] = service.BootIdentity;
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        File.WriteAllBytes(Path.Combine(fixture.Directory, RecordFile), bytes);
        return bytes;
    }

    private static AuthorityPlanResult FreezePlan(string absentCoordinator)
    {
        var payload = Path.Combine(Path.GetDirectoryName(absentCoordinator)!, "synthetic-payload-not-deployed");
        return FreezePlan(absentCoordinator, new PayloadObservation("Observed", Hash("synthetic payload"), Hash("synthetic manifest"),
            payload, Path.Combine(payload, "payload-manifest.json"), "admin-reviewed-digest", 9, 1024, null,
            "Synthetic static observation for software intent persistence; no runtime, service, administrator or protected-directory proof."));
    }

    private static AuthorityPlanResult FreezePlan(string absentCoordinator, PayloadObservation payload)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", false);
        var machineGuid = cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var plan = AuthorityPlanning.Create("provision", new(Environment.MachineName, machineGuid), NativeIdentity.Current().UserSid,
            FixedCoordinationStore.ObserveForPlanAt(absentCoordinator), new ServiceObservation("absent", "Win32:1060"), payload);
        Require(plan.Plan.State == "reviewable" && plan.Plan.Blockers.IsEmpty, "Isolated fixture did not freeze a reviewable absent plan.");
        return plan;
    }

    private static StagedFixture CreateStagedFixture(string parent, ContractRegistry registry, SecurityIdentifier owner)
    {
        var scope = NewDirectory(parent, "staged");
        var store = Path.Combine(scope, "store");
        var source = ProvisioningPayloadStagerChecks.CreateSyntheticPayload(scope, "source");
        var plan = FreezePlan(store, CoordinatorPayloadInspection.InspectAt(source));
        Directory.CreateDirectory(store);
        using var authority = HostAuthority.Open(store, registry, ProductVersion);
        var operationId = Guid.NewGuid().ToString("D");
        var initial = authority.PrepareProvisioning(plan, operationId);
        authority.BeginPayloadStaging(operationId, plan.PlanDigest);
        var receipt = ProvisioningPayloadStager.StageForTest(source, store, initial.ProvisioningId, operationId, plan.PlanDigest, owner);
        var staged = authority.CompletePayloadStagingForTest(operationId, plan.PlanDigest, receipt);
        return new(store, source, receipt, staged);
    }

    private static JsonNode Intent(JsonNode node) => node["machineProvisioningIntent"] ?? throw new InvalidOperationException("Intent is absent.");
    private static byte[] Record(string directory) => File.ReadAllBytes(Path.Combine(directory, RecordFile));
    private static void AssertRecord(string directory, byte[] expected) => Require(Record(directory).SequenceEqual(expected), "A refused request rewrote original authority bytes.");
    private static void AssertOnlyAuthorityFiles(string directory) => Require(Directory.EnumerateFileSystemEntries(directory)
        .Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(new[] { RecordFile, LockFile }.Order(StringComparer.Ordinal)),
        "Provisioning created a parallel journal, root metadata or another durable file.");
    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsDigest(string value) => value.Length == 64 && value.All(character => character is >= 'a' and <= 'f' or >= '0' and <= '9');
    private static bool IsNonce(string? value) => value is not null &&
        (Guid.TryParseExact(value, "D", out var nonce) && nonce != Guid.Empty || IsDigest(value));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void ExpectCode(Action action, string code)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected authority contract refusal " + code + ".");
    }
    private static void ExpectRefusal(Action action)
    {
        try { action(); }
        catch (ContractError) { return; }
        throw new InvalidOperationException("Expected an authority contract refusal.");
    }
    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string ValidateScratch(string path)
    {
        Require(Path.IsPathFullyQualified(path) && Directory.Exists(path), "Scratch must exist and be absolute.");
        var temporary = PhysicalDirectory.Resolve(Path.GetTempPath()).Path.TrimEnd(Path.DirectorySeparatorChar);
        var physical = PhysicalDirectory.Resolve(path).Path.TrimEnd(Path.DirectorySeparatorChar);
        Require(physical.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Scratch must be under TEMP.");
        Require(Path.GetRelativePath(temporary, physical).Split(Path.DirectorySeparatorChar)[0].StartsWith("AgentLauncher-tests-", StringComparison.Ordinal),
            "Scratch must use an isolated AgentLauncher-tests parent.");
        for (var ancestor = new DirectoryInfo(path); ancestor is not null; ancestor = ancestor.Parent)
        {
            Require((ancestor.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch ancestors cannot be reparse points.");
            if (string.Equals(ancestor.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary, StringComparison.OrdinalIgnoreCase)) break;
        }
        return physical;
    }
    private static string ValidateChildPath(string scratch, string path, bool exists)
    {
        Require(Path.IsPathFullyQualified(path), "Child path must be absolute.");
        var actual = exists ? ValidateScratch(path) : Path.GetFullPath(path);
        var existingParent = exists ? actual : ValidateScratch(Path.GetDirectoryName(actual)!);
        Require(actual.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            (exists || existingParent.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)), "Child path escapes scratch.");
        return actual;
    }
    private static AuthorityPlanResult DecommissionPlan(Fixture fixture, AuthorityLifecycleInventory lifecycle)
    {
        var store = new FixedCoordinationStore.PlanObservation("present", fixture.Directory, [], null,
            lifecycle.StoreIdentity, null, null, null);
        var service = new ServiceObservation("stopped")
        {
            ServiceName = lifecycle.ServiceName, AccountName = lifecycle.AccountName,
            ImagePath = lifecycle.ImagePath, CurrentState = 1,
        };
        var result = AuthorityPlanning.Create("decommission",
            new(lifecycle.MachineName, lifecycle.MachineGuid), lifecycle.ClientSids[0], store, service,
            fixture.Plan.Plan.TargetPayload, lifecycle);
        Require(result.Plan.State == "reviewable" && result.Plan.Blockers.IsEmpty,
            "The synthetic decommission plan was not reviewable.");
        return result;
    }

    private static AuthorityPlanResult UpgradePlan(Fixture fixture, AuthorityLifecycleInventory lifecycle,
        out string targetPayload, out string targetImage)
    {
        targetPayload = Hash("upgrade target payload");
        var target = new PayloadObservation("Observed", targetPayload, Hash("upgrade target manifest"),
            Path.Combine(fixture.Directory, "upgrade-payload"),
            Path.Combine(fixture.Directory, "upgrade-payload", "payload-manifest.json"), "admin-reviewed-digest",
            3, 2048, null, "Synthetic content-addressed upgrade target.", lifecycle.ProtocolVersion,
            (int)lifecycle.ResourceNamespaceVersion);
        var store = new FixedCoordinationStore.PlanObservation("present", fixture.Directory, [], null,
            lifecycle.StoreIdentity, null, null, null);
        var service = new ServiceObservation("running")
        {
            ServiceName = lifecycle.ServiceName, AccountName = lifecycle.AccountName,
            ImagePath = lifecycle.ImagePath, CurrentState = 4,
        };
        var result = AuthorityPlanning.Create("service-upgrade",
            new(lifecycle.MachineName, lifecycle.MachineGuid), lifecycle.ClientSids[0], store, service, target, lifecycle);
        Require(result.Plan.State == "reviewable" && result.Plan.Blockers.IsEmpty,
            "The synthetic service-upgrade plan was not reviewable: " +
            string.Join(",", result.Plan.Blockers.Select(blocker => blocker.Subject)));
        targetImage = ProvisioningManifestContract.ImagePath(fixture.Directory, targetPayload);
        Require(result.Plan.Policy.ImagePath == targetImage, "The frozen upgrade image path does not bind the target payload.");
        return result;
    }

    private sealed class RecordingUpgradeEffects : IUpgradeEffects
    {
        internal string OriginalPayload = "";
        internal string TargetPayload = "";
        internal int Stops;
        internal int Stages;
        internal int Configures;
        internal int Starts;
        internal int HealthChecks;
        internal int Deletes;
        internal bool FailConfigure;
        internal bool FailTargetHealth;
        internal string? LastConfiguredImage;

        public UpgradeEffectResult StopService(string payloadDigest)
        {
            Stops++;
            return UpgradeEffectResult.Ok("stopped");
        }

        public UpgradeEffectResult StagePayload(UpgradeIntent intent,
            out ProvisioningPayloadStager.UpgradePayloadStage? stage)
        {
            Stages++;
            stage = new("fixture-bin-file-id", "fixture-upgrade-target-file-id", intent.TargetManifestDigest,
                intent.FileCount, intent.TotalBytes);
            return UpgradeEffectResult.Ok("staged");
        }

        public UpgradeEffectResult ConfigureService(string storePath, string payloadDigest, string imagePath)
        {
            Configures++;
            LastConfiguredImage = imagePath;
            if (FailConfigure) throw new IOException("synthetic configuration interruption");
            return UpgradeEffectResult.Ok("configured");
        }

        public UpgradeEffectResult StartService()
        {
            Starts++;
            return UpgradeEffectResult.Ok("started");
        }

        public UpgradeEffectResult VerifyHealth(string operationId, string expectedPayloadDigest)
        {
            HealthChecks++;
            return FailTargetHealth && expectedPayloadDigest == TargetPayload
                ? UpgradeEffectResult.Failed("unhealthy", "target-health-failed")
                : UpgradeEffectResult.Ok("running");
        }

        public UpgradeEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
            string targetIdentity)
        {
            Deletes++;
            return UpgradeEffectResult.Ok("removed");
        }
    }

    private sealed class RecordingDecommissionEffects : IDecommissionEffects
    {
        internal int Stops;
        internal int ServiceDeletes;
        internal int PayloadDeletes;
        internal bool FailServiceDelete;

        public DecommissionEffectResult StopService(string payloadDigest)
        {
            Stops++;
            return DecommissionEffectResult.Ok("stopped");
        }

        public DecommissionEffectResult DeleteService(string payloadDigest)
        {
            ServiceDeletes++;
            return FailServiceDelete
                ? DecommissionEffectResult.Failed("service-delete-failed", "service-delete-failed")
                : DecommissionEffectResult.Ok("removed");
        }

        public DecommissionEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
            string targetIdentity)
        {
            PayloadDeletes++;
            return DecommissionEffectResult.Ok("removed");
        }
    }

    private static void WaitUntil(Func<bool> completed, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!completed())
        {
            if (watch.Elapsed >= Deadline) throw new TimeoutException(message);
            Thread.Sleep(20);
        }
    }

    private sealed record Fixture(string Directory, AuthorityPlanResult Plan, string OperationId, HostAuthority Authority) : IDisposable
    {
        public void Dispose() => Authority.Dispose();
    }
    private sealed record StagedFixture(string Store, string Source, ProvisioningPayloadStageReceipt Receipt,
        MachineProvisioningIntent Intent);
    private sealed record ChildCheckpoint(ProcessEvidence Process, string PlanDigest);
    private sealed class ChildProcess : IDisposable
    {
        private readonly Process process;
        private readonly string control;
        private readonly Task<string> output;
        private readonly Task<string> errors;
        internal int Id => process.Id;
        internal int ExitCode => process.ExitCode;

        internal ChildProcess(string scratch, string schemas, string phase, string control, string coordinator, string operationId)
        {
            this.control = control;
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Current dotnet executable is unavailable."))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = scratch,
            };
            foreach (var argument in new[] { typeof(AuthorityProvisioningChecks).Assembly.Location, "--provisioning-child", phase, scratch, schemas, control, coordinator, operationId })
                start.ArgumentList.Add(argument);
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated provisioning child.");
            _ = process.Handle; // Retain the exact child object; cleanup never selects a process by name.
            output = process.StandardOutput.ReadToEndAsync();
            errors = process.StandardError.ReadToEndAsync();
        }
        internal ChildCheckpoint Checkpoint(Action? onSharingViolation = null)
        {
            var file = Path.Combine(control, "checkpoint.json");
            WaitUntil(() => File.Exists(file) || process.HasExited, "Provisioning child did not reach its checkpoint.");
            if (!File.Exists(file)) throw new InvalidOperationException("Provisioning child failed: " +
                (File.Exists(Path.Combine(control, "failure.txt")) ? File.ReadAllText(Path.Combine(control, "failure.txt")) :
                    $"no checkpoint (exit {process.ExitCode}; stderr={errors.GetAwaiter().GetResult()}; stdout={output.GetAwaiter().GetResult()})"));
            var watch = Stopwatch.StartNew();
            IOException? lastReadError = null;
            while (watch.Elapsed < Deadline)
            {
                try { return AuthorityJson.Read<ChildCheckpoint>(File.ReadAllBytes(file)); }
                catch (IOException error) when (IsSharingOrLockViolation(error))
                {
                    lastReadError = error;
                    onSharingViolation?.Invoke();
                    Thread.Sleep(20);
                }
            }
            throw new IOException("Provisioning child checkpoint remained unavailable after transient read retries.", lastReadError);
        }
        private static bool IsSharingOrLockViolation(IOException error) =>
            error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
        internal void WaitForCheckpointFile()
        {
            var file = Path.Combine(control, "checkpoint.json");
            WaitUntil(() => File.Exists(file) || process.HasExited, "Provisioning child did not publish its checkpoint file.");
            Require(File.Exists(file), "Provisioning child exited without publishing its checkpoint file.");
        }
        internal FileStream HoldCheckpointForTest() => new(Path.Combine(control, "checkpoint.json"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        internal void Exit()
        {
            File.WriteAllText(Path.Combine(control, "release"), "release");
            Require(process.WaitForExit((int)Deadline.TotalMilliseconds), "Provisioning child did not exit within its deadline.");
            Require(process.ExitCode == 77, "Provisioning child exit failed: " + errors.GetAwaiter().GetResult() + output.GetAwaiter().GetResult());
        }
        public void Dispose()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                Require(process.WaitForExit((int)Deadline.TotalMilliseconds), "Own provisioning child did not terminate.");
            }
            process.Dispose();
        }
    }
}
