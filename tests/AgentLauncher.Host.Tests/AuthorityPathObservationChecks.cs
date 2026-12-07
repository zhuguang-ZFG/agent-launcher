using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class AuthorityPathObservationChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, "authority-path-" + Guid.NewGuid().ToString("N"))).FullName;
        var results = new List<OwnershipCheckResult>();
        Check("F06 authority plan observes native relative leaf absence without writes", evidence =>
        {
            var path = Path.Combine(root, "absent");
            var before = Snapshot(root);
            var observed = FixedCoordinationStore.ObserveForPlanAt(path);
            Require(observed.State == "absent" && observed.TargetIdentity is null && observed.ParentIdentity is not null,
                "An absent leaf did not retain verified parent identity.");
            Require(observed.Anchors.Length > 0 && observed.ErrorCode is null, "Ancestor evidence is missing.");
            Require(before == Snapshot(root) && !Directory.Exists(path), "Observation initialized or changed the fixed directory.");
            evidence["observation"] = observed;
        });
        Check("F06 authority plan observes present identity and descriptor without writes", evidence =>
        {
            var path = Directory.CreateDirectory(Path.Combine(root, "present")).FullName;
            File.WriteAllText(Path.Combine(path, "sentinel.txt"), "preserve authority bytes");
            var before = Snapshot(root);
            var observed = FixedCoordinationStore.ObserveForPlanAt(path);
            using var lease = DirectoryLease.Open(path);
            Require(observed.State == "present" && observed.TargetIdentity == lease.IdentityKey,
                "Present observation did not freeze the physical directory identity.");
            Require(observed.SecurityDescriptorDigest?.Length == 64, "Present observation omitted its descriptor digest.");
            Require(before == Snapshot(root), "Present observation changed files or access control.");
            evidence["observation"] = observed;
        });
        Check("F06 authority plan observation leases reject writers without creating files", evidence =>
        {
            var before = Snapshot(root);
            using var lease = DirectoryLease.OpenForPlan(root, false);
            Refuse(() => { using var writer = lease.OpenExclusive("must-not-create.lock"); });
            Refuse(() => lease.Publish("must-not-publish.json", []));
            Require(before == Snapshot(root), "A plan lease exposed a mutation path.");
            evidence["identity"] = lease.IdentityKey;
        });
        Check("F06 authority plan does not report a denied-access descriptor as absent", evidence =>
        {
            var path = Directory.CreateDirectory(Path.Combine(root, "denied")).FullName;
            var info = new DirectoryInfo(path);
            var original = info.GetAccessControl(AccessControlSections.Access);
            var originalDescriptor = original.GetSecurityDescriptorBinaryForm();
            var originalRules = AccessRules(original);
            var denied = info.GetAccessControl(AccessControlSections.Access);
            using var token = WindowsIdentity.GetCurrent();
            denied.AddAccessRule(new FileSystemAccessRule(token.User!, FileSystemRights.ReadAttributes,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
            var originalEntries = Directory.EnumerateFileSystemEntries(path).ToArray();
            info.SetAccessControl(denied);
            try
            {
                var actualAcl = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
                var descriptor = actualAcl.GetSecurityDescriptorBinaryForm();
                Require(actualAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                    .Any(rule => rule.AccessControlType == AccessControlType.Deny && rule.IdentityReference == token.User &&
                        (rule.FileSystemRights & FileSystemRights.ReadAttributes) != 0),
                    "The isolated target did not retain the expected explicit deny ACE.");
                var observed = FixedCoordinationStore.ObserveForPlanAt(path);
                Require(observed.State is "present" or "unavailable",
                    "A path with an explicit deny ACE was incorrectly reported absent.");
                if (observed.State == "present")
                    Require(observed.SecurityDescriptorDigest == Convert.ToHexString(SHA256.HashData(descriptor)).ToLowerInvariant(),
                        "The present observation did not bind the actual deny descriptor.");
                Require(descriptor.AsSpan().SequenceEqual(info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group |
                    AccessControlSections.Access).GetSecurityDescriptorBinaryForm()),
                    "Read-only observation changed the directory ACL.");
                evidence["observation"] = observed;
                evidence["denyDescriptorDigest"] = Convert.ToHexString(SHA256.HashData(descriptor)).ToLowerInvariant();
            }
            finally
            {
                // GetAccessControl returns an unmodified object; SetAccessControl
                // persists only marked sections. Explicitly mark the original DACL
                // for restoration rather than passing an unchanged object back.
                var restore = new DirectorySecurity();
                restore.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Access);
                info.SetAccessControl(restore);
            }
            Require(originalEntries.SequenceEqual(Directory.EnumerateFileSystemEntries(path)), "Observation changed target content.");
            var restored = info.GetAccessControl(AccessControlSections.Access);
            Require(originalRules.SequenceEqual(AccessRules(restored)) && original.AreAccessRulesProtected == restored.AreAccessRulesProtected,
                "The denial fixture did not restore its original access rules.");
        });
        Check("F06 authority plan refuses reparse leaves and ancestors as unavailable", evidence =>
        {
            var target = Directory.CreateDirectory(Path.Combine(root, "junction-target")).FullName;
            var junction = Path.Combine(root, "junction");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "/d", "/c", "mklink", "/J", junction, target }
            }) ?? throw new IOException("Could not start the junction fixture.");
            if (!process.WaitForExit(8000))
            {
                process.Kill();
                process.WaitForExit();
                throw new IOException("The junction fixture helper did not exit.");
            }
            Require(process.ExitCode == 0, "Could not create the isolated junction fixture.");
            try
            {
                var leaf = FixedCoordinationStore.ObserveForPlanAt(junction);
                var ancestor = FixedCoordinationStore.ObserveForPlanAt(Path.Combine(junction, "missing"));
                Require(leaf.State == "unavailable" && ancestor.State == "unavailable", "A reparse path was accepted or classified absent.");
                Require(!Directory.Exists(Path.Combine(target, "missing")), "Reparse observation created a target.");
                evidence["leaf"] = leaf;
                evidence["ancestor"] = ancestor;
            }
            finally { Directory.Delete(junction); }
        });
        Check("F06 authority plan refuses file leaves and unnormalized paths as unavailable", evidence =>
        {
            var file = Path.Combine(root, "file-leaf");
            File.WriteAllText(file, "preserve non-directory leaf");
            var before = Snapshot(root);
            var observed = FixedCoordinationStore.ObserveForPlanAt(file);
            var alias = FixedCoordinationStore.ObserveForPlanAt(root + "\\.\\missing");
            var missingParent = FixedCoordinationStore.ObserveForPlanAt(Path.Combine(root, "missing-parent", "missing-leaf"));
            Require(observed.State == "unavailable" && alias.State == "unavailable" && missingParent.State == "unavailable",
                "An unsupported leaf, alias or missing ancestor was mistaken for verified leaf absence.");
            Require(before == Snapshot(root), "An unavailable observation changed fixture bytes or ACLs.");
            evidence["file"] = observed;
            evidence["alias"] = alias;
            evidence["missingParent"] = missingParent;
        });
        Check("F06 authority plan ignores environment spoofing and writes no alternate store", evidence =>
        {
            var names = new[] { "ProgramData", "ALLUSERSPROFILE", "AGENT_LAUNCHER_TEST_ROOT", "CHIPDECK_COORDINATION_DIRECTORY" };
            var original = names.Select(Environment.GetEnvironmentVariable).ToArray();
            var expected = FixedCoordinationStore.ResolvePath();
            var before = Snapshot(root);
            try
            {
                foreach (var name in names) Environment.SetEnvironmentVariable(name, root);
                var observed = FixedCoordinationStore.ObserveForPlan();
                Require(observed.Path == expected && FixedCoordinationStore.ResolvePath() == expected, "Environment redirected the production trust anchor.");
                Require(before == Snapshot(root), "Production observation wrote an alternate authority store.");
                evidence["observation"] = observed;
            }
            finally
            {
                for (var index = 0; index < names.Length; index++) Environment.SetEnvironmentVariable(names[index], original[index]);
            }
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> check)
        {
            var evidence = new Dictionary<string, object?>();
            try { check(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static string Snapshot(string root) => string.Join("\n", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(root, path) + "|" +
            ((File.GetAttributes(path) & FileAttributes.Directory) != 0 ? "directory" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))) + "|" +
            (File.GetAttributes(path) & ~FileAttributes.Archive) + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" + Descriptor(path)));

    private static string Descriptor(string path)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        var bytes = (File.GetAttributes(path) & FileAttributes.Directory) != 0
            ? new DirectoryInfo(path).GetAccessControl(sections).GetSecurityDescriptorBinaryForm()
            : new FileInfo(path).GetAccessControl(sections).GetSecurityDescriptorBinaryForm();
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string[] AccessRules(DirectorySecurity security) => security.GetAccessRules(true, true, typeof(SecurityIdentifier))
        .OfType<FileSystemAccessRule>().Select(rule => string.Join("|", rule.IdentityReference.Value,
            rule.FileSystemRights, rule.AccessControlType, rule.InheritanceFlags, rule.PropagationFlags, rule.IsInherited))
        .Order(StringComparer.Ordinal).ToArray();

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static void Refuse(Action action)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return; }
        throw new InvalidOperationException("An observation lease accepted a metadata writer.");
    }
}
