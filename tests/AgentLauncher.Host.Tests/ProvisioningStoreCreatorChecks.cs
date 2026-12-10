using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class ProvisioningStoreCreatorChecks
{
    // Synthetic virtual-service SID: no account or SCM service is created by these tests.
    private static readonly SecurityIdentifier ServiceSid = new("S-1-5-80-10001-10002-10003-10004-10005");
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var root = NewDirectory(ValidateScratch(scratch), "provisioning-store-creator");
        using var identity = WindowsIdentity.GetCurrent();
        var fixtureOwner = identity.User ?? throw new InvalidOperationException("The fixture requires the current user SID.");
        var results = new List<OwnershipCheckResult>();
        Check("F06 provisioning creator fixes protected administrator owner group and service metadata rights", evidence =>
        {
            var descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid);
            Require(descriptor.Owner == Administrators && descriptor.Group == Administrators &&
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
                "The production descriptor does not fix administrator owner/group and a protected DACL.");
            var rules = descriptor.DiscretionaryAcl!.Cast<CommonAce>().ToArray();
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            Require(rules.Length == 6 && rules.All(ace => ace.AceQualifier == AceQualifier.AccessAllowed &&
                (ace.SecurityIdentifier == Administrators || ace.SecurityIdentifier == SystemSid ||
                 ace.SecurityIdentifier == ServiceSid || ace.SecurityIdentifier == users)),
                "The production descriptor contains an unexpected writer or entry.");
            Require(rules.Count(ace => ace.SecurityIdentifier == users && ace.AceFlags == AceFlags.None &&
                unchecked((uint)ace.AccessMask) == 0x00100020) == 1,
                "The production descriptor does not grant exactly one traverse-only user ACE.");
            Require(rules.Where(ace => ace.SecurityIdentifier == ServiceSid && (ace.AceFlags & AceFlags.InheritOnly) == 0)
                .All(ace => (unchecked((uint)ace.AccessMask) & 0x000D0000) == 0),
                "The service receives DELETE, WRITE_DAC, or WRITE_OWNER on the trust anchor.");
            Require(rules.Any(ace => ace.SecurityIdentifier == ServiceSid && ace.AceFlags == AceFlags.None &&
                unchecked((uint)ace.AccessMask) == 0x001200EB), "The service directory rights are not the fixed read/traverse/add-file/delete-child mask.");
            Require(rules.Any(ace => ace.SecurityIdentifier == ServiceSid &&
                ace.AceFlags == (AceFlags.ObjectInherit | AceFlags.InheritOnly) && unchecked((uint)ace.AccessMask) == 0x40010116),
                "The record write ACE is not restricted to files.");
            evidence["productionDescriptorSddl"] = descriptor.GetSddlForm(AccessControlSections.All);
            evidence["machineDeploymentAttempted"] = false;
            evidence["actualAdministratorOwnerCreationVerified"] = false;
        });
        Check("F06 provisioning creator refuses descriptor owner group protection and ordinary writer drift", evidence =>
        {
            var descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            descriptor.Owner = fixtureOwner;
            Refuse(() => ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid));
            descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            descriptor.Group = fixtureOwner;
            Refuse(() => ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid));
            descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            descriptor.SetFlags(descriptor.ControlFlags & ~ControlFlags.DiscretionaryAclProtected);
            Refuse(() => ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid));
            descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            descriptor.DiscretionaryAcl!.InsertAce(descriptor.DiscretionaryAcl.Count,
                new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x2,
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), false, null));
            Refuse(() => ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid));
            descriptor = ProvisioningStoreCreator.BuildProtectedDescriptor(ServiceSid);
            descriptor.DiscretionaryAcl!.InsertAce(descriptor.DiscretionaryAcl.Count,
                new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x10000, ServiceSid, false, null));
            Refuse(() => ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid));
            evidence["rejected"] = new[] { "owner", "group", "unprotected-DACL", "ordinary-user-write", "service-anchor-delete" };
        });
        Check("F06 provisioning retained parent creates expected absent leaf with original physical identity only", evidence =>
        {
            var parentPath = NewDirectory(root, "absent");
            var beforeAcl = Descriptor(parentPath);
            using var parent = DirectoryLease.Open(parentPath);
            using (var created = Create(parent, "store", fixtureOwner))
            using (var independentlyOpened = DirectoryLease.Open(Path.Combine(parentPath, "store")))
            {
                Require(created.IdentityKey == independentlyOpened.IdentityKey && created.IdentityKey != parent.IdentityKey,
                    "The returned lease does not identify the exact newly created directory.");
                Require(created.Path.Equals(independentlyOpened.Path, StringComparison.OrdinalIgnoreCase), "The returned path is not the created child.");
                Require(Directory.GetFileSystemEntries(created.Path).Length == 0, "Creation wrote authority, payload, or unrelated files.");
                var descriptor = RawDescriptor(created.Path);
                ProvisioningStoreCreator.VerifyDescriptorPolicy(descriptor, ServiceSid, fixtureOwner, fixtureOwner);
                evidence["physicalIdentity"] = created.IdentityKey;
                evidence["fixtureDescriptorSddl"] = descriptor.GetSddlForm(AccessControlSections.All);
            }
            Require(Descriptor(parentPath) == beforeAcl && Directory.GetFileSystemEntries(parentPath).Select(Path.GetFileName).SequenceEqual(["store"]),
                "Creation changed its parent ACL or created an additional object.");
            evidence["fixtureOwnerSid"] = fixtureOwner.Value;
            evidence["productionTrustAnchor"] = false;
        });
        Check("F06 provisioning creator rejects unsafe leaf names and nonservice SID without side effects", evidence =>
        {
            var parentPath = NewDirectory(root, "invalid");
            using var parent = DirectoryLease.Open(parentPath);
            var before = Snapshot(parentPath);
            foreach (var leaf in new[] { "", ".", "..", @"nested\store", "nested/store", "store:alternate", "store.", "store " })
                Refuse(() => { using var refused = Create(parent, leaf, fixtureOwner); });
            foreach (var sid in new[] { fixtureOwner, SystemSid, new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null) })
                Refuse(() => { using var refused = ProvisioningStoreCreator.CreateExpectedAbsentForTest(parent, "invalid-sid", sid, fixtureOwner); });
            Require(Snapshot(parentPath) == before, "Rejected inputs created or changed objects.");
            evidence["additionalObjects"] = 0;
        });
        Check("F06 provisioning creator directory collision preserves original bytes ACL and identity", evidence =>
        {
            var parentPath = NewDirectory(root, "directory-collision");
            var existing = NewDirectory(parentPath, "store");
            File.WriteAllText(Path.Combine(existing, "sentinel.bin"), "existing-directory-payload");
            using var expected = DirectoryLease.Open(existing);
            var before = Snapshot(parentPath);
            using var parent = DirectoryLease.Open(parentPath);
            Refuse(() => { using var refused = Create(parent, Path.GetFileName(existing), fixtureOwner); });
            using var after = DirectoryLease.Open(existing);
            Require(after.IdentityKey == expected.IdentityKey && Snapshot(parentPath) == before,
                "A directory collision took over, rewrote, or changed access to the existing object.");
            evidence["retainedIdentity"] = expected.IdentityKey;
        });
        Check("F06 provisioning creator file collision preserves original bytes and ACL", evidence =>
        {
            var parentPath = NewDirectory(root, "file-collision");
            File.WriteAllText(Path.Combine(parentPath, "store"), "existing-file-payload");
            var before = Snapshot(parentPath);
            using var parent = DirectoryLease.Open(parentPath);
            Refuse(() => { using var refused = Create(parent, "store", fixtureOwner); });
            Require(Snapshot(parentPath) == before && !Directory.Exists(Path.Combine(parentPath, "store")),
                "A file collision changed original bytes or access control.");
            evidence["retainedBytes"] = "existing-file-payload";
        });
        Check("F06 provisioning creator junction collision preserves target bytes ACL and reparse point", evidence =>
        {
            var parentPath = NewDirectory(root, "junction-collision");
            var target = NewDirectory(parentPath, "target");
            File.WriteAllText(Path.Combine(target, "sentinel.bin"), "junction-target-payload");
            var junction = Path.Combine(parentPath, "store");
            CreateJunction(junction, target);
            try
            {
                var before = Snapshot(target);
                var parentAcl = Descriptor(parentPath);
                var junctionAcl = Descriptor(junction);
                using var parent = DirectoryLease.Open(parentPath);
                Refuse(() => { using var refused = Create(parent, "store", fixtureOwner); });
                Require((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0 && Snapshot(target) == before &&
                    Descriptor(parentPath) == parentAcl && Descriptor(junction) == junctionAcl,
                    "A junction collision followed, replaced, or changed its original target.");
                evidence["retainedTargetSnapshot"] = before;
            }
            finally { Directory.Delete(junction); }
        });
        Check("F06 provisioning concurrent retained parent creators elect one FILE_CREATE winner", evidence =>
        {
            var parentPath = NewDirectory(root, "race");
            using var firstParent = DirectoryLease.Open(parentPath);
            using var secondParent = DirectoryLease.Open(parentPath);
            using var ready = new CountdownEvent(2);
            using var go = new ManualResetEventSlim(false);
            var attempts = new[] { firstParent, secondParent }.Select(parent => Task.Run(() =>
            {
                ready.Signal();
                if (!go.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Creation race was not released.");
                try
                {
                    using var created = Create(parent, "store", fixtureOwner);
                    return (Created: true, Identity: (string?)created.IdentityKey, Error: (string?)null);
                }
                catch (ContractError error) when (error.Code == "OwnerRecoveryRequired")
                { return (Created: false, Identity: (string?)null, Error: error.Code); }
            })).ToArray();
            Require(ready.Wait(TimeSpan.FromSeconds(10)), "Creation contenders did not become ready.");
            go.Set();
            Require(Task.WaitAll(attempts, TimeSpan.FromSeconds(20)), "Creation contenders did not finish.");
            var outcomes = attempts.Select(task => task.Result).ToArray();
            Require(outcomes.Count(outcome => outcome.Created) == 1 && outcomes.Count(outcome => outcome.Error == "OwnerRecoveryRequired") == 1,
                "Concurrent expected-absent creation did not produce exactly one winner and one refusal: " +
                string.Join("; ", outcomes.Select(outcome => (outcome.Created ? "created" : outcome.Error ?? "no-code") + ":" + outcome.Identity)));
            using var retained = DirectoryLease.Open(Path.Combine(parentPath, "store"));
            Require(retained.IdentityKey == outcomes.Single(outcome => outcome.Created).Identity &&
                Directory.GetFileSystemEntries(retained.Path).Length == 0, "The race replaced the winner or added metadata.");
            evidence["concurrencyKind"] = "two actual native calls from separate retained parent leases in the same process";
            evidence["outcomes"] = outcomes.Select(outcome => new { outcome.Created, outcome.Identity, outcome.Error }).ToArray();
        });
        Check("F06 provisioning postcreate verification fault retains original directory bytes and ACL", evidence =>
        {
            var parentPath = NewDirectory(root, "postcreate-fault");
            var target = Path.Combine(parentPath, "store");
            var checkpointReached = false;
            string? createdIdentity = null;
            string? createdAcl = null;
            using var parent = DirectoryLease.Open(parentPath);
            Refuse(() =>
            {
                using var refused = ProvisioningStoreCreator.CreateExpectedAbsentForTest(parent, "store", ServiceSid, fixtureOwner, () =>
                {
                    checkpointReached = true;
                    using var observed = DirectoryLease.Open(target);
                    createdIdentity = observed.IdentityKey;
                    createdAcl = Descriptor(target);
                    File.WriteAllText(Path.Combine(target, "uncommitted-evidence.bin"), "preserve-after-verification-fault");
                    throw new IOException("Deterministic isolated postcreate verification fault.");
                });
            });
            Require(checkpointReached && Directory.Exists(target), "The failed verification removed the created directory.");
            using var retained = DirectoryLease.Open(target);
            Require(retained.IdentityKey == createdIdentity && Descriptor(target) == createdAcl &&
                File.ReadAllText(Path.Combine(target, "uncommitted-evidence.bin")) == "preserve-after-verification-fault",
                "Postcreate failure deleted, recreated, or changed the directory, its ACL, or evidence bytes.");
            var beforeRetry = Snapshot(parentPath);
            Refuse(() => { using var refused = Create(parent, "store", fixtureOwner); });
            Require(Snapshot(parentPath) == beforeRetry, "A retry took over or cleaned the failed creation.");
            Require(Directory.GetFileSystemEntries(parentPath).Select(Path.GetFileName).SequenceEqual(["store"]),
                "Postcreate failure wrote a separate journal or additional object.");
            evidence["retainedIdentity"] = retained.IdentityKey;
            evidence["faultPoint"] = "after native FILE_CREATED; before postcreate physical and ACL verification";
            evidence["cleanupAttemptedByCreator"] = false;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?> { ["isolatedTemporaryRoot"] = root, ["serviceMutationAttempted"] = false };
            Console.Error.WriteLine("BEGIN " + name);
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
            Console.Error.WriteLine($"END {name} (passed={results[^1].Passed})");
        }
    }

    private static DirectoryLease Create(DirectoryLease parent, string leaf, SecurityIdentifier owner) =>
        ProvisioningStoreCreator.CreateExpectedAbsentForTest(parent, leaf, ServiceSid, owner);

    private static string ValidateScratch(string path)
    {
        var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        Require(Directory.Exists(full) && full.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Scratch must be inside TEMP.");
        Require(Path.GetRelativePath(temporary, full).Split(Path.DirectorySeparatorChar)[0].StartsWith("AgentLauncher-tests-", StringComparison.Ordinal),
            "Scratch must use the isolated AgentLauncher-tests parent.");
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            Require((current.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch ancestors cannot be reparse points.");
            if (current.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(temporary, StringComparison.OrdinalIgnoreCase)) break;
        }
        return full;
    }

    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static RawSecurityDescriptor RawDescriptor(string path) => new(Convert.FromHexString(Descriptor(path)), 0);
    private static string Descriptor(string path) => Convert.ToHexString((Directory.Exists(path)
        ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access)
        : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access)).GetSecurityDescriptorBinaryForm());
    private static string Snapshot(string path) => Descriptor(path) + "\n" + string.Join("\n", Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal).Select(entry =>
        Directory.Exists(entry) ? Path.GetFileName(entry) + ":directory:" + Snapshot(entry) :
            Path.GetFileName(entry) + ":file:" + Descriptor(entry) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry)))));
    private static void CreateJunction(string junction, string target)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", junction, target }
        }) ?? throw new IOException("Could not start the isolated junction fixture.");
        if (!process.WaitForExit(8000))
        {
            process.Kill();
            process.WaitForExit();
            throw new IOException("The isolated junction fixture did not exit.");
        }
        Require(process.ExitCode == 0, "Could not create the isolated junction fixture.");
    }
    private static void Refuse(Action action)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return; }
        throw new InvalidOperationException("Expected OwnerRecoveryRequired.");
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
