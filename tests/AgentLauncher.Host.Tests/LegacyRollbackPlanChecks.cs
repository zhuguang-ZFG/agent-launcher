using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class LegacyRollbackPlanChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string PackageDigest = "264777a17e2dffdee4f46bc4ad8f88acae0145f55e54462570ce20d0172a1a95";

    internal static void KeepReservation(string scratch, string schemas, Dictionary<string, object?> evidence)
    {
        RequireStoreMissing();
        var coordinator = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-held-" + Guid.NewGuid().ToString("N"))).FullName;
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), ProductVersion);
        var root = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-held-root-" + Guid.NewGuid().ToString("N"))).FullName;
        var project = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-held-project-" + Guid.NewGuid().ToString("N"))).FullName;
        var owner = authority.ClaimRoot(root);
        var operation = Guid.NewGuid().ToString("D");
        var claims = authority.HoldResources(owner.Binding, operation, true, project);
        Require(claims.Length == 2 && claims.All(claim => claim.State == "held" && claim.ClaimClass == "resource-reservation"),
            "The reservation fixture did not retain a slot and a project.");
        var ledgerPath = Path.Combine(root, "control.json");
        var ledger = LedgerBytes();
        File.WriteAllBytes(ledgerPath, ledger);
        var intent = authority.PrepareLegacyRollback(owner.Binding, Guid.NewGuid().ToString("D"), PackageDigest, 6, ledger, EnrolledBytes());
        var recordPath = Path.Combine(coordinator, ".chipdeck-authority.json");
        var published = File.ReadAllText(recordPath);
        Require(intent.Phase == "recovery-required" && intent.ExecutionClaimIds.Length == 0 &&
            claims.All(claim => Holds(intent, claim)) && RootHeld(intent, owner) &&
            intent.RequestDigest == HostAuthority.RecoveryRequestDigest(intent) && published.Contains("rootRecoveryIntent", StringComparison.Ordinal) &&
            published.Contains("\"data-root\"", StringComparison.Ordinal) && published.Contains("resource-reservation", StringComparison.Ordinal) &&
            !published.Contains("rollback-commit-intent", StringComparison.Ordinal) &&
            !published.Contains("legacy-only", StringComparison.Ordinal), "A held reservation did not stay referenced by recovery-required.");
        Require(claims.All(claim => claim.State == "held" && claim.ClaimClass == "resource-reservation"), "Preparing rollback released the reservation.");
        Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledger), "Preparing rollback rewrote the ledger.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "Preparing rollback deleted the root lock.");
        var otherRoot = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-held-other-" + Guid.NewGuid().ToString("N"))).FullName;
        var other = authority.ClaimRoot(otherRoot);
        ExpectCode(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), false, project), "ResourceBusy");
        ExpectCode(() => authority.HoldResources(owner.Binding, Guid.NewGuid().ToString("D"), true, null), "ResourceBusy");
        evidence["scope"] = "planned rollback keeps a held resource reservation, records recovery-required, and does not let another root take the project";
        evidence["phase"] = intent.Phase;
        evidence["resourceClaimIds"] = intent.ResourceCustody.Select(item => item.ClaimId).ToArray();
        evidence["rootFencingToken"] = intent.ResourceCustody.Single(item => item.ClaimId == owner.Binding.RootClaimId).FencingToken;
        evidence["executionClaimIds"] = intent.ExecutionClaimIds;
        evidence["projectStillHeld"] = true;
    }

    internal static void RecordBlockedRelease(string scratch, string schemas, Dictionary<string, object?> evidence)
    {
        var diagnosis = RequireStoreMissing();
        var coordinator = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-open-" + Guid.NewGuid().ToString("N"))).FullName;
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), ProductVersion);
        var root = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-open-root-" + Guid.NewGuid().ToString("N"))).FullName;
        var owner = authority.ClaimRoot(root);
        var ledgerPath = Path.Combine(root, "control.json");
        var ledger = LedgerBytes();
        var enrolled = EnrolledBytes();
        File.WriteAllBytes(ledgerPath, ledger);
        var operation = Guid.NewGuid().ToString("D");
        var intent = authority.PrepareLegacyRollback(owner.Binding, operation, PackageDigest, 6, ledger, enrolled);
        var recordPath = Path.Combine(coordinator, ".chipdeck-authority.json");
        var published = File.ReadAllBytes(recordPath);
        Require(intent.Phase == "recovery-required" && intent.OperationId == operation && intent.PackageManifestDigest == PackageDigest &&
            intent.LedgerSchemaVersion == 6 && intent.OriginalLedgerDigest == Convert.ToHexStringLower(SHA256.HashData(ledger)) &&
            intent.EnrolledLedgerDigest == Convert.ToHexStringLower(SHA256.HashData(enrolled)) && intent.OriginalLedgerDigest != intent.EnrolledLedgerDigest &&
            intent.PhysicalRootIdentity == owner.IdentityKey && intent.RootId == owner.Binding.RootId && intent.RootClaimId == owner.Binding.RootClaimId &&
            intent.ExecutionClaimIds.Length == 0 && RootHeld(intent, owner) && intent.ResourceCustody.Length == 1 &&
            intent.RequestDigest == HostAuthority.RecoveryRequestDigest(intent),
            "The recovery intent did not bind the original root and both ledger digests.");
        Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledger), "The recovery intent rewrote the ledger.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "The recovery intent deleted the root lock.");
        var replay = authority.PrepareLegacyRollback(owner.Binding, operation, PackageDigest, 6, ledger, enrolled);
        Require(Same(replay, intent) && File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published), "Replaying the rollback operation published a second result.");
        ExpectCode(() => authority.PrepareLegacyRollback(owner.Binding, operation, new string('a', 64), 6, ledger, enrolled), "OwnerRecoveryRequired");
        Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published), "A conflicting package digest replaced the original rollback result.");
        ExpectCode(() => authority.HoldResources(owner.Binding, Guid.NewGuid().ToString("D"), true, null), "ResourceBusy");
        evidence["scope"] = "planned rollback binds the root, package digest and schema 6 ledger, then stays recovery-required because the fixed coordination store is missing; the ledger and root lock are not released";
        evidence["phase"] = intent.Phase;
        evidence["packageManifestDigest"] = intent.PackageManifestDigest;
        evidence["originalLedgerDigest"] = intent.OriginalLedgerDigest;
        evidence["enrolledLedgerDigest"] = intent.EnrolledLedgerDigest;
        evidence["fixedStore"] = diagnosis.Detail;
        evidence["ledgerUnchanged"] = true;
    }

    internal static void RereadAfterExit(string scratch, string schemas, Dictionary<string, object?> evidence)
    {
        RequireStoreMissing();
        var registry = ContractRegistry.Load(schemas);
        var coordinator = Directory.CreateDirectory(Path.Combine(scratch, "rollback-reread-" + Guid.NewGuid().ToString("N"))).FullName;
        var root = Directory.CreateDirectory(Path.Combine(scratch, "rollback-reread-root-" + Guid.NewGuid().ToString("N"))).FullName;
        var project = Directory.CreateDirectory(Path.Combine(scratch, "rollback-reread-project-" + Guid.NewGuid().ToString("N"))).FullName;
        var ledgerPath = Path.Combine(root, "control.json");
        var ledger = LedgerBytes();
        RootRecoveryIntent prepared;
        byte[] published;
        using (var authority = HostAuthority.Open(coordinator, registry, ProductVersion))
        {
            var owner = authority.ClaimRoot(root);
            File.WriteAllBytes(ledgerPath, ledger);
            var claims = authority.HoldResources(owner.Binding, Guid.NewGuid().ToString("D"), true, project);
            prepared = authority.PrepareLegacyRollback(owner.Binding, Guid.NewGuid().ToString("D"), PackageDigest, 6, ledger, EnrolledBytes());
            published = File.ReadAllBytes(Path.Combine(coordinator, ".chipdeck-authority.json"));
            Require(prepared.Phase == "recovery-required" && claims.All(claim => claim.State == "held" && Holds(prepared, claim)) &&
                RootHeld(prepared, owner), "The reread fixture did not publish a held reservation.");
        }
        var recordPath = Path.Combine(coordinator, ".chipdeck-authority.json");
        var inspected = HostAuthority.InspectLegacyRollback(coordinator, registry, ProductVersion);
        Require(Same(inspected, prepared) && File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published),
            "Reading the recovery intent after the preparing host exited changed the record.");
        var recovered = HostAuthority.RecoverLegacyRollback(coordinator, registry, ProductVersion, prepared.OperationId, prepared.RequestDigest);
        Require(Same(recovered, prepared) && File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published),
            "Replaying the original recovery operation published another result.");
        ExpectCode(() => HostAuthority.RecoverLegacyRollback(coordinator, registry, ProductVersion, Guid.NewGuid().ToString("D"), prepared.RequestDigest),
            "OwnerRecoveryRequired");
        Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published), "A different recovery operation changed the authority record.");
        ExpectCode(() => HostAuthority.Open(coordinator, registry, ProductVersion), "OwnerRecoveryRequired");
        Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published) && File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledger),
            "Ordinary reopen rewrote the authority record or the ledger.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "Rereading recovery deleted the root lock.");
        var empty = Directory.CreateDirectory(Path.Combine(scratch, "rollback-reread-empty-" + Guid.NewGuid().ToString("N"))).FullName;
        ExpectCode(() => HostAuthority.InspectLegacyRollback(empty, registry, ProductVersion), "OwnerRecoveryRequired");
        Require(!File.Exists(Path.Combine(empty, ".chipdeck-authority.json")), "Inspecting an empty directory created an authority record.");
        evidence["scope"] = "after the preparing host exits, the same recovery-required intent can be read and replayed; a different operation and ordinary reopen leave the authority bytes, ledger and root lock in place";
        evidence["phase"] = recovered.Phase;
        evidence["bytesUnchanged"] = true;
        evidence["ledgerUnchanged"] = true;
        evidence["openRefused"] = true;
    }

    internal static void RefuseChangedRootFence(string scratch, string schemas, Dictionary<string, object?> evidence)
    {
        RequireStoreMissing();
        var registry = ContractRegistry.Load(schemas);
        var coordinator = Directory.CreateDirectory(Path.Combine(scratch, "rollback-fence-" + Guid.NewGuid().ToString("N"))).FullName;
        var root = Directory.CreateDirectory(Path.Combine(scratch, "rollback-fence-root-" + Guid.NewGuid().ToString("N"))).FullName;
        var project = Directory.CreateDirectory(Path.Combine(scratch, "rollback-fence-project-" + Guid.NewGuid().ToString("N"))).FullName;
        var ledgerPath = Path.Combine(root, "control.json");
        var ledger = LedgerBytes();
        RootRecoveryIntent prepared;
        long rootToken;
        using (var authority = HostAuthority.Open(coordinator, registry, ProductVersion))
        {
            var owner = authority.ClaimRoot(root);
            File.WriteAllBytes(ledgerPath, ledger);
            var claims = authority.HoldResources(owner.Binding, Guid.NewGuid().ToString("D"), true, project);
            prepared = authority.PrepareLegacyRollback(owner.Binding, Guid.NewGuid().ToString("D"), PackageDigest, 6, ledger, EnrolledBytes());
            rootToken = prepared.ResourceCustody.Single(item => item.ClaimId == owner.Binding.RootClaimId).FencingToken;
            Require(prepared.Phase == "recovery-required" && claims.All(claim => claim.State == "held" && Holds(prepared, claim)) &&
                RootHeld(prepared, owner) && rootToken > claims.Max(claim => claim.FencingToken),
                "The fencing fixture did not freeze the held root reservation.");
        }
        var recordPath = Path.Combine(coordinator, ".chipdeck-authority.json");
        Require(Same(HostAuthority.InspectLegacyRollback(coordinator, registry, ProductVersion), prepared),
            "The frozen root reservation did not read back before the token change.");
        var node = JsonNode.Parse(File.ReadAllBytes(recordPath))!.AsObject();
        var claim = node["resourceClaims"]!.AsArray().Single(item => item!["resourceKind"]!.GetValue<string>() == "data-root")!.AsObject();
        Require(claim["fencingToken"]!.GetValue<long>() == rootToken, "The published root reservation token did not match the intent.");
        claim["fencingToken"] = rootToken + 1;
        var tampered = JsonSerializer.SerializeToUtf8Bytes(node, AuthorityJson.Options);
        File.WriteAllBytes(recordPath, tampered);
        var stamped = File.ReadAllBytes(recordPath);
        ExpectCode(() => HostAuthority.InspectLegacyRollback(coordinator, registry, ProductVersion), "OwnerRecoveryRequired");
        Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(stamped) && File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledger),
            "Refusing the changed root fencing token rewrote the authority record or the ledger.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "Refusing the changed root fencing token deleted the root lock.");
        evidence["scope"] = "the recovery intent freezes the data-root reservation identity and fencing token; a changed token is refused and the authority bytes stay at the tampered value";
        evidence["phase"] = prepared.Phase;
        evidence["rootFencingToken"] = rootToken;
        evidence["tamperedToken"] = rootToken + 1;
        evidence["rewritten"] = false;
    }

    internal static void RefuseRepeatRecover(string scratch, string schemas, string node, Dictionary<string, object?> evidence)
    {
        RequireStoreMissing();
        var registry = ContractRegistry.Load(schemas);
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "rollback-repeat-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(directory, "root")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var ledgerPath = Path.Combine(root, "control.json");
        var ledger = LedgerBytes();
        RootRecoveryIntent prepared;
        var attemptId = "";
        using (var authority = HostAuthority.Open(coordinator, registry, ProductVersion))
        {
            var owner = authority.ClaimRoot(root);
            File.WriteAllBytes(ledgerPath, ledger);
            var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "F06 repeat recover attempt", project,
                PhysicalDirectory.Workspace(project), false, new CommandSpec(node, ["-e", "0"], "exe"), 0,
                PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
            attemptId = plan.Id.ToString("D");
            var bridge = Guid.NewGuid();
            var held = authority.HoldLegacyAttempt(owner.Binding, bridge, plan, LaunchPlanDigest.Compute(plan), FileDigest(node));
            prepared = authority.PrepareLegacyRollback(owner.Binding, Guid.NewGuid().ToString("D"), PackageDigest, 6, ledger, EnrolledBytes());
            var queried = authority.QueryLegacyAttempt(owner.Binding, bridge, held.Attempt);
            Require(prepared.Phase == "recovery-required" && prepared.ExecutionClaimIds.SequenceEqual(new[] { attemptId }) &&
                prepared.ExecutionPhases.SequenceEqual(new[] { "held" }) && queried.DurablePhase == "held" && RootHeld(prepared, owner),
                "The repeat-recover fixture did not freeze the held execution phase.");
        }
        var recordPath = Path.Combine(coordinator, ".chipdeck-authority.json");
        var published = File.ReadAllBytes(recordPath);
        var once = HostAuthority.RecoverLegacyRollback(coordinator, registry, ProductVersion, prepared.OperationId, prepared.RequestDigest);
        var twice = HostAuthority.RecoverLegacyRollback(coordinator, registry, ProductVersion, prepared.OperationId, prepared.RequestDigest);
        Require(Same(once, prepared) && Same(twice, prepared) && File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(published),
            "Repeating the original recovery operation changed the authority record.");
        var before = JsonNode.Parse(published)!.AsObject();
        var attempt = before["legacyAttempts"]!.AsArray().Single(item => item!["attemptId"]!.GetValue<string>() == attemptId)!.AsObject();
        Require(attempt["phase"]!.GetValue<string>() == "held" && before["processClaims"]!.AsArray().Count == 0,
            "Repeat recover activated the execution claim.");
        attempt["phase"] = "stopped";
        var tampered = JsonSerializer.SerializeToUtf8Bytes(before, AuthorityJson.Options);
        File.WriteAllBytes(recordPath, tampered);
        var stamped = File.ReadAllBytes(recordPath);
        ExpectCode(() => HostAuthority.InspectLegacyRollback(coordinator, registry, ProductVersion), "OwnerRecoveryRequired");
        var kept = JsonNode.Parse(File.ReadAllBytes(recordPath))!.AsObject();
        var keptAttempt = kept["legacyAttempts"]!.AsArray().Single(item => item!["attemptId"]!.GetValue<string>() == attemptId)!;
        Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(stamped) && keptAttempt["phase"]!.GetValue<string>() == "stopped" &&
            kept["rootRecoveryIntent"]!["executionPhases"]![0]!.GetValue<string>() == "held" &&
            File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledger),
            "Refusing the stopped execution phase rewrote the attempt back to held or changed the ledger.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "Repeat recover deleted the root lock.");
        evidence["scope"] = "repeat recover leaves the held execution claim in place; writing stopped into the attempt is refused and the frozen phase stays held";
        evidence["phase"] = twice.Phase;
        evidence["attemptPhase"] = "held";
        evidence["tamperedPhase"] = "stopped";
        evidence["revived"] = false;
    }

    internal static void RefuseUnsettledAttempt(string scratch, string schemas, string node, Dictionary<string, object?> evidence)
    {
        RequireStoreMissing();
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "rollback-plan-attempt-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(directory, "root")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), ProductVersion);
        var owner = authority.ClaimRoot(root);
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "F06 unsettled rollback attempt", project,
            PhysicalDirectory.Workspace(project), false, new CommandSpec(node, ["-e", "0"], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
        var bridge = Guid.NewGuid();
        var held = authority.HoldLegacyAttempt(owner.Binding, bridge, plan, LaunchPlanDigest.Compute(plan), FileDigest(node));
        var ledger = LedgerBytes();
        var intent = authority.PrepareLegacyRollback(owner.Binding, Guid.NewGuid().ToString("D"), PackageDigest, 6, ledger, EnrolledBytes());
        var record = File.ReadAllText(Path.Combine(coordinator, ".chipdeck-authority.json"));
        var queried = authority.QueryLegacyAttempt(owner.Binding, bridge, held.Attempt);
        Require(intent.Phase == "recovery-required" && intent.ExecutionClaimIds.SequenceEqual(new[] { plan.Id.ToString("D") }) &&
            queried.Resources.All(resource => Holds(intent, resource)) && RootHeld(intent, owner) &&
            queried.DurablePhase == "held" && queried.Resources.All(resource => resource.FencingToken > 0) &&
            !record.Contains("rollback-commit-intent", StringComparison.Ordinal) && !record.Contains("legacy-only", StringComparison.Ordinal),
            "An unsettled legacy attempt entered rollback commit or lost its reservation.");
        Require(File.Exists(Path.Combine(root, ".chipdeck-root.lock")), "Refusing commit deleted the root lock.");
        var otherRoot = Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName;
        var other = authority.ClaimRoot(otherRoot);
        ExpectCode(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), false, project), "ResourceBusy");
        evidence["scope"] = "an unsettled legacy attempt stays held; the intent remains recovery-required and does not enter rollback-commit-intent";
        evidence["phase"] = intent.Phase;
        evidence["executionClaimIds"] = intent.ExecutionClaimIds;
        evidence["durablePhase"] = queried.DurablePhase;
        evidence["enteredCommit"] = false;
    }

    private static FixedCoordinationStore.Diagnostic RequireStoreMissing()
    {
        var diagnosis = FixedCoordinationStore.Diagnose();
        Require(diagnosis.Error == "HostAuthorityUnavailable" && diagnosis.Detail == "missing",
            "The fixed coordination store was not missing: " + diagnosis.Error + "/" + diagnosis.Detail);
        return diagnosis;
    }

    private static byte[] LedgerBytes() => JsonSerializer.SerializeToUtf8Bytes(new Ledger
    {
        SchemaVersion = 6, BootId = Store.BootId(), Entries = [], TaskClaims = []
    }, Store.Json);

    private static byte[] EnrolledBytes() => Encoding.UTF8.GetBytes("{\"enrolled\":true,\"note\":\"not-a-ledger\"}");

    private static string FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static bool Same(RootRecoveryIntent left, RootRecoveryIntent right) =>
        left.OperationId == right.OperationId && left.RequestDigest == right.RequestDigest && left.Phase == right.Phase &&
        left.OriginalLedgerDigest == right.OriginalLedgerDigest && left.EnrolledLedgerDigest == right.EnrolledLedgerDigest &&
        left.OwnerDigest == right.OwnerDigest && left.ExecutionClaimIds.SequenceEqual(right.ExecutionClaimIds) &&
        left.ExecutionPhases.SequenceEqual(right.ExecutionPhases) && left.ResourceCustody.SequenceEqual(right.ResourceCustody);

    private static bool Holds(RootRecoveryIntent intent, SharedResourceClaim claim) =>
        intent.ResourceCustody.Any(item => item.ClaimId == claim.ClaimId && item.RootId == claim.RootId &&
            item.ResourceKind == claim.ResourceKind && item.ResourceIdentity == claim.ResourceIdentity && item.FencingToken == claim.FencingToken);

    private static bool Holds(RootRecoveryIntent intent, LegacyResourceReference resource) =>
        intent.ResourceCustody.Any(item => item.ClaimId == resource.ClaimId && item.RootId == intent.RootId &&
            item.ResourceKind == resource.ResourceKind && item.ResourceIdentity == resource.ResourceIdentity && item.FencingToken == resource.FencingToken);

    private static bool RootHeld(RootRecoveryIntent intent, RootOwner owner) =>
        intent.ResourceCustody.Count(item => item.ResourceKind == "data-root") == 1 &&
        intent.ResourceCustody.Any(item => item.ClaimId == owner.Binding.RootClaimId && item.RootId == owner.Binding.RootId &&
            item.ResourceKind == "data-root" && item.ResourceIdentity == owner.IdentityKey &&
            item.ResourceIdentity == intent.PhysicalRootIdentity && item.FencingToken >= 1);

    private static void ExpectCode(Action action, string expected)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == expected) { return; }
        throw new InvalidOperationException("Expected refusal " + expected + ".");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
