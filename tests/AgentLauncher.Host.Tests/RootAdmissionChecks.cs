using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Tests;

// Isolated root-admission checks. The service record is exercised without a
// deployed SCM service, protected machine store, administrator token or user
// root mutation; only the authenticated metadata transition is proven here.
internal static class RootAdmissionChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string RecordFile = ".chipdeck-authority.json";

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var parent = ValidateScratch(scratch);
        var registry = ContractRegistry.Load(schemaDirectory);
        var results = new List<OwnershipCheckResult>();

        Check("F06 isolated root admission persists a data-root claim and never writes the root", evidence =>
        {
            var run = NewDirectory(parent, "root-admission");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            using var root = DirectoryLease.Open(rootPath);
            var before = Directory.EnumerateFileSystemEntries(rootPath).ToArray();
            var request = Request(authority, root);
            var ownerLogonSessionId = NativeIdentity.Current().LogonSessionId;
            Require(request.Owner.OwnerLogonSessionId == ownerLogonSessionId, "Root owner identity lost the authenticated logon session.");
            var admitted = authority.AdmitRoot(request, NativeIdentity.Current());
            Require(admitted.Owner == request.Owner && admitted.RecordDigest.Length == 64,
                "Admission returned another binding or digest.");

            var bytes = File.ReadAllBytes(Path.Combine(coordination, RecordFile));
            var record = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            Require(record["rootAdmissionStarted"]!.GetValue<bool>(), "Admission did not persist its root fence.");
            var roots = record["roots"]!.AsArray();
            Require(roots.Count == 1 && roots[0]!.ToJsonString().Contains(request.Owner.RootId, StringComparison.Ordinal),
                "The original authority record does not contain the admitted root binding.");
            var claim = record["resourceClaims"]!.AsArray().Single(node => node!["resourceKind"]!.GetValue<string>() == "data-root")!;
            Require(claim["claimId"]!.GetValue<string>() == request.Owner.RootClaimId &&
                claim["resourceIdentity"]!.GetValue<string>() == request.PhysicalIdentity &&
                claim["rootId"]!.GetValue<string>() == request.Owner.RootId &&
                claim["restoreGeneration"]!.GetValue<string>() == request.Owner.RestoreGeneration &&
                claim["ownerSid"]!.GetValue<string>() == request.Owner.UserSid &&
                claim["claimClass"]!.GetValue<string>() == "resource-reservation" &&
                claim["state"]!.GetValue<string>() == "held" && claim["fencingToken"]!.GetValue<long>() == 1,
                "The persisted data-root reservation lost its physical identity or fencing token.");
            Require(Directory.EnumerateFileSystemEntries(rootPath).SequenceEqual(before) && !Directory.EnumerateFileSystemEntries(rootPath).Any(),
                "Root admission wrote root metadata under the coordination token.");
            evidence["rootFilesCreated"] = 0;
            evidence["recordDigest"] = admitted.RecordDigest;
            evidence["fencingToken"] = 1;
        });

        Check("F06 root admission is idempotent only for the same binding and physical root", evidence =>
        {
            var run = NewDirectory(parent, "root-idempotent");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            using var root = DirectoryLease.Open(rootPath);
            var request = Request(authority, root);
            var first = authority.AdmitRoot(request, NativeIdentity.Current());
            var bytes = File.ReadAllBytes(Path.Combine(coordination, RecordFile));
            var repeated = authority.AdmitRoot(request, NativeIdentity.Current());
            Require(repeated == first && File.ReadAllBytes(Path.Combine(coordination, RecordFile)).SequenceEqual(bytes),
                "An identical admission retry rewrote the record or returned another receipt.");
            var changed = request with { Owner = request.Owner with { RootId = Guid.NewGuid().ToString("D") } };
            ExpectRefusal(() => authority.AdmitRoot(changed, NativeIdentity.Current()), "OperationConflict");
            var samePhysical = request with
            {
                Owner = request.Owner with { RootId = Guid.NewGuid().ToString("D"), OwnerId = Guid.NewGuid().ToString("D"),
                    RootClaimId = Guid.NewGuid().ToString("D") }
            };
            ExpectRefusal(() => authority.AdmitRoot(samePhysical, NativeIdentity.Current()), "OperationConflict");
            var brace = request.PhysicalIdentity.IndexOf('}');
            var caseOnlyIdentity = request.PhysicalIdentity[..11] +
                request.PhysicalIdentity[11..brace].ToUpperInvariant() + request.PhysicalIdentity[brace..];
            var caseOnly = request with
            {
                Owner = request.Owner with { RootId = Guid.NewGuid().ToString("D"), OwnerId = Guid.NewGuid().ToString("D"),
                    RootClaimId = Guid.NewGuid().ToString("D") },
                PhysicalIdentity = caseOnlyIdentity
            };
            ExpectRefusal(() => authority.AdmitRoot(caseOnly, NativeIdentity.Current()), "OperationConflict");
            Require(File.ReadAllBytes(Path.Combine(coordination, RecordFile)).SequenceEqual(bytes),
                "A refused duplicate admission rewrote the authority record.");
            evidence["duplicateRefusals"] = 3;
            evidence["recordStable"] = true;
        });

        Check("F06 workspace process identity binds to the authenticated root owner session", evidence =>
        {
            var ownerProcess = NativeIdentity.Current();
            var owner = new RootOwnerBinding(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), ownerProcess.UserSid, Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ownerProcess.LogonSessionId);
            var coordinator = ownerProcess with { LogonSessionId = ownerProcess.LogonSessionId == "0" ? "1" : "0" };
            RootProcess.ValidateOwnerProcess(ownerProcess, owner, coordinator);
            var wrongOwner = owner with { OwnerLogonSessionId = ownerProcess.LogonSessionId == "0" ? "1" : "0" };
            ExpectRefusal(() => RootProcess.ValidateOwnerProcess(ownerProcess, wrongOwner, coordinator), "OwnerIdentityMismatch");
            var legacyOwner = owner with { OwnerLogonSessionId = null };
            ExpectRefusal(() => RootProcess.ValidateOwnerProcess(ownerProcess, legacyOwner, coordinator), "OwnerIdentityMismatch");
            evidence["ownerSessionVerified"] = true;
            evidence["coordinatorSessionDifferent"] = true;
        });

        Check("F06 root admission binds the request to the authenticated process and authority identity", evidence =>
        {
            var run = NewDirectory(parent, "root-identity");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            using var root = DirectoryLease.Open(rootPath);
            using var other = DirectoryLease.Open(NewDirectory(run, "other-root"));
            var request = Request(authority, root);
            var foreign = NativeIdentity.Current() with { UserSid = "S-1-5-32-544" };
            ExpectRefusal(() => authority.AdmitRoot(request, foreign), "OwnerIdentityMismatch");
            var wrongOwnerLogonSessionId = request.Owner.OwnerLogonSessionId == "0" ? "1" : "0";
            var wrongLogonSession = request with { Owner = request.Owner with { OwnerLogonSessionId = wrongOwnerLogonSessionId } };
            ExpectRefusal(() => authority.AdmitRoot(wrongLogonSession, NativeIdentity.Current()), "OwnerIdentityMismatch");
            var wrongEpoch = request with { Owner = request.Owner with { AuthorityEpoch = Guid.NewGuid().ToString("D") } };
            ExpectRefusal(() => authority.AdmitRoot(wrongEpoch, NativeIdentity.Current()), "OwnerIdentityMismatch");

            var wrongPath = request with { RootPath = "relative\\root" };
            ExpectRefusal(() => authority.AdmitRoot(wrongPath, NativeIdentity.Current()), "InvalidInput");
            var wrongIdentity = request with { PhysicalIdentity = "not-a-physical-identity" };
            ExpectRefusal(() => authority.AdmitRoot(wrongIdentity, NativeIdentity.Current()), "InvalidInput");
            var staleIdentity = request with { PhysicalIdentity = other.IdentityKey };
            ExpectRefusal(() => authority.AdmitRoot(staleIdentity, NativeIdentity.Current()), "InvalidInput");
            var stalePath = request with { RootPath = other.Path };
            ExpectRefusal(() => authority.AdmitRoot(stalePath, NativeIdentity.Current()), "InvalidInput");
            Require(!Directory.EnumerateFileSystemEntries(rootPath).Any(), "A refused admission wrote the root directory.");
            Require(!File.Exists(Path.Combine(coordination, RecordFile)) || File.ReadAllText(Path.Combine(coordination, RecordFile)).Length > 0,
                "A refused admission corrupted the authority record.");
            evidence["identityRefusals"] = 7;
            evidence["rootFilesCreated"] = 0;
        });

        Check("F06 authenticated pipe exposes the same root admission command", evidence =>
        {
            var run = NewDirectory(parent, "root-pipe");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            using var root = DirectoryLease.Open(rootPath);
            authority.EnsureRootAdmissionQueryServerForTest();
            var request = Request(authority, root);
            var endpoint = AuthorityPipeServer.QueryEndpoint(authority.Descriptor.Endpoint);
            var outcome = AuthorityPipeClient.AdmitRootAsync(authority.Descriptor with { Endpoint = endpoint },
                authority.Process, request, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Require(outcome.Owner == request.Owner && outcome.RecordDigest.Length == 64,
                "The authenticated pipe did not return the persisted admission.");
            var replay = AuthorityPipeClient.AdmitRootAsync(authority.Descriptor with { Endpoint = endpoint },
                authority.Process, request, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Require(replay == outcome, "The authenticated pipe replayed the admission with another receipt.");
            var foreignOwner = request with { Owner = request.Owner with { UserSid = "S-1-5-32-544" } };
            ExpectRefusal(() => AuthorityPipeClient.AdmitRootAsync(authority.Descriptor with { Endpoint = endpoint },
                authority.Process, foreignOwner, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(), "OwnerIdentityMismatch");
            var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(Path.Combine(coordination, RecordFile)))!;
            Require(record["rootAdmissionStarted"]!.GetValue<bool>() && record["roots"]!.AsArray().Count == 1,
                "The pipe path did not persist the root admission.");
            evidence["endpoint"] = "query";
            evidence["roundTrip"] = true;
            evidence["replayStable"] = true;
        });

        Check("F06 client ClaimRoot publishes only the root after service admission", evidence =>
        {
            var run = NewDirectory(parent, "root-client");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            authority.EnsureRootAdmissionQueryServerForTest();
            using var lease = DirectoryLease.Open(rootPath);
            var client = new CoordinatorClient(authority.Descriptor, authority.Process, registry, ProductVersion,
                TimeSpan.FromSeconds(3));
            using var owner = client.ClaimRootAsync(rootPath).GetAwaiter().GetResult();
            Require(owner.Binding.RootId == owner.Descriptor.DataRoot.RootId &&
                owner.Binding.RootClaimId == owner.Descriptor.HostClaimId &&
                owner.Descriptor.Endpoint == authority.Descriptor.Endpoint, "The client published an owner with another identity.");
            Require(owner.LockIdentity.StartsWith(lease.VolumeIdentity + "|fileid128:", StringComparison.Ordinal),
                "The client did not capture the actual root lock identity.");
            var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(Path.Combine(coordination, RecordFile)))!;
            var roots = record["roots"]!.AsArray();
            Require(roots.Count == 1 && roots[0]!["rootId"]!.GetValue<string>() == owner.Binding.RootId,
                "The service did not persist the client root binding.");
            var claim = record["resourceClaims"]!.AsArray().Single(node => node!["resourceKind"]!.GetValue<string>() == "data-root")!;
            Require(claim["rootId"]!.GetValue<string>() == owner.Binding.RootId &&
                claim["resourceIdentity"]!.GetValue<string>() == lease.IdentityKey &&
                claim["fencingToken"]!.GetValue<long>() == 1,
                "The service admission did not persist the client's canonical data-root claim.");
            Require(File.Exists(Path.Combine(rootPath, ".chipdeck-root.json")) &&
                File.Exists(Path.Combine(rootPath, ".chipdeck-owner.json")) &&
                File.Exists(Path.Combine(rootPath, ".chipdeck-root.lock")) &&
                !File.Exists(Path.Combine(rootPath, RecordFile)),
                "The client root files were not published exactly once.");
            evidence["clientClaim"] = true;
            evidence["rootFilesCreated"] = 3;
            evidence["fencingToken"] = 1;
        });

        Check("F06 client ClaimRoot publishes nothing before service admission", evidence =>
        {
            var run = NewDirectory(parent, "root-client-failure");
            var coordination = NewDirectory(run, "coordination");
            var rootPath = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            var recordPath = Path.Combine(coordination, RecordFile);
            var before = File.ReadAllBytes(recordPath);
            var client = new CoordinatorClient(authority.Descriptor, authority.Process, registry, ProductVersion,
                TimeSpan.FromMilliseconds(300));
            ExpectRefusal(() => client.ClaimRootAsync(rootPath).GetAwaiter().GetResult(), "HostAuthorityUnavailable");
            var entries = Directory.EnumerateFileSystemEntries(rootPath).Select(Path.GetFileName).ToArray();
            Require(entries.SequenceEqual([".chipdeck-root.lock"]) &&
                new FileInfo(Path.Combine(rootPath, ".chipdeck-root.lock")).Length > 0,
                "A failed service admission published owner metadata or lost the prepared intent.");
            Require(before.SequenceEqual(File.ReadAllBytes(recordPath)),
                "A failed client admission mutated the coordination record.");
            evidence["failedAdmission"] = "HostAuthorityUnavailable";
            evidence["rootFilesCreated"] = 1;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>
            {
                ["scope"] = "isolated-current-user-root-admission",
                ["administratorDeploymentProof"] = false,
                ["nativeServiceStarted"] = false,
            };
            Console.Error.WriteLine("START " + name);
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.ToString(), evidence)); }
            Console.Error.WriteLine($"END {name} (passed={results[^1].Passed})");
        }
    }

    private static RootAdmissionRequest Request(HostAuthority authority, DirectoryLease root)
    {
        var process = NativeIdentity.Current();
        return new(new RootOwnerBinding(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"), process.UserSid, authority.Descriptor.AuthorityId,
            authority.Descriptor.AuthorityEpoch, Guid.NewGuid().ToString("D"), process.LogonSessionId),
            root.Path, root.IdentityKey, @"\\?\volume{" + Guid.NewGuid().ToString("D").ToLowerInvariant() + "}\\|fileid128:" + HashHex()[..32], Guid.NewGuid().ToString("D"));
    }

    private static string HashHex() => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray()));

    private static string ValidateScratch(string path)
    {
        var physical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.IsPathFullyQualified(path) && Directory.Exists(path) &&
            physical.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetRelativePath(temporary, physical).Split(Path.DirectorySeparatorChar)[0]
                .StartsWith("AgentLauncher-tests-", StringComparison.Ordinal), "Scratch must be an isolated AgentLauncher-tests directory under TEMP.");
        for (var ancestor = new DirectoryInfo(physical); ancestor is not null; ancestor = ancestor.Parent)
        {
            Require((ancestor.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch cannot traverse a reparse point.");
            if (StringComparer.OrdinalIgnoreCase.Equals(ancestor.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary)) break;
        }
        return physical;
    }

    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent,
        prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;

    private static void ExpectRefusal(Action action, string expectedCode)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == expectedCode) { return; }
        throw new InvalidOperationException("Expected authority contract refusal with " + expectedCode + ".");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
