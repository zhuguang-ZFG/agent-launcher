using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Security.AccessControl;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal sealed record OwnershipCheckResult(string Name, bool Passed, string? Error, Dictionary<string, object?> Evidence);

internal static class OwnershipChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string AuthorityFile = ".chipdeck-authority.json";
    private const string IdentityFile = ".chipdeck-root.json";
    private const string OwnerFile = ".chipdeck-owner.json";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var parent = ValidateScratch(scratch);
        var runDirectory = NewDirectory(parent, "ownership");
        var registry = ContractRegistry.Load(schemaDirectory);
        var checks = new List<OwnershipCheckResult>();

        Check("F06 ownership actual process token and boot identities reject forged evidence", evidence =>
        {
            var current = NativeIdentity.Current();
            var inspected = NativeIdentity.Inspect(Environment.ProcessId);
            using var process = Process.GetCurrentProcess();
            using var token = WindowsIdentity.GetCurrent();
            Require(current == inspected, "Current and inspected OS process evidence disagree.");
            Require(current.Identity.Pid == Environment.ProcessId && current.Identity.Pid > 0, "Evidence has no real current PID.");
            Require(current.CreationFileTime == process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture),
                "Creation FILETIME differs from the actual process handle.");
            Require(current.UserSid == token.User?.Value, "User SID differs from the actual Windows token.");
            Require(Guid.TryParse(current.BootIdentity, out _) && !string.IsNullOrWhiteSpace(current.LogonSessionId), "Boot or logon identity is missing.");
            Require(current.Identity.ExecutableDigest == HashFile(Environment.ProcessPath!), "Executable digest differs from the current binary.");
            NativeIdentity.Verify(current);
            ProcessEvidence[] forged =
            [
                current with { CreationFileTime = (ulong.Parse(current.CreationFileTime, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture) },
                current with { Identity = current.Identity with { ExecutableDigest = new string('0', 64) } },
                current with { Identity = current.Identity with { StartedAt = "2000-01-01T00:00:00.000Z" } },
                current with { UserSid = "S-1-5-18" == current.UserSid ? "S-1-5-19" : "S-1-5-18" },
                current with { LogonSessionId = current.LogonSessionId + "-forged" },
                current with { BootIdentity = Guid.NewGuid().ToString() },
            ];
            foreach (var invalid in forged) ExpectCode(() => NativeIdentity.Verify(invalid), "OwnerIdentityMismatch");
            evidence["process"] = current;
            evidence["forgedIdentitiesRefused"] = forged.Length;
        });

        Check("F06 ownership directory aliases retain one physical identity and exclusive lock", evidence =>
        {
            var root = NewDirectory(runDirectory, "directory");
            using var first = DirectoryLease.Open(root);
            using var alias = DirectoryLease.Open(Path.Combine(root, "."));
            Require(first.IdentityKey == alias.IdentityKey && first.VolumeIdentity == alias.VolumeIdentity && first.RealPathIdentity == alias.RealPathIdentity,
                "A path alias acquired another physical identity.");
            first.Verify();
            alias.Verify();
            var content = Encoding.UTF8.GetBytes("do not truncate lock contents");
            File.WriteAllBytes(Path.Combine(root, "fixture.lock"), content);
            using (var locked = first.OpenExclusive("fixture.lock"))
            {
                Require(locked.Length == content.Length, "Opening an existing lock truncated its bytes.");
                ExpectCode(() => { using var blocked = alias.OpenExclusive("fixture.lock"); }, "ResourceBusy");
                ExpectRefusal(() => Directory.Move(root, root + "-renamed"));
            }
            Require(File.ReadAllBytes(Path.Combine(root, "fixture.lock")).SequenceEqual(content), "Exclusive lock changed existing contents.");
            ExpectRefusal(() => { using var invalid = first.OpenExclusive("../outside.lock"); });
            first.Publish("fixture.json", Encoding.UTF8.GetBytes("{\"revision\":1}"));
            Require(first.Read("fixture.json")!.SequenceEqual(Encoding.UTF8.GetBytes("{\"revision\":1}")), "Published bytes do not roundtrip.");
            ExpectRefusal(() => first.Read("fixture.json", 1));
            evidence["identityKey"] = first.IdentityKey;
            evidence["realPathIdentity"] = first.RealPathIdentity;
            evidence["lockDigest"] = HashFile(Path.Combine(root, "fixture.lock"));
        });

        Check("F06 fixed discovery ignores user-controlled environment and does not initialize an alternate root", evidence =>
        {
            var expected = FixedCoordinationStore.Diagnose();
            var trustedPath = FixedCoordinationStore.ResolvePath();
            var scope = NewDirectory(runDirectory, "spoofed-program-data");
            var candidate = Path.Combine(scope, Path.GetFileName(trustedPath));
            Require(FixedCoordinationStore.ClassifyFailure(candidate) == "missing", "An absent coordinator was not distinguished from an ACL refusal.");
            Directory.CreateDirectory(candidate);
            File.WriteAllText(Path.Combine(candidate, AuthorityFile), "preserve-fixture-bytes");
            var before = Snapshot(candidate);
            var oldProgramData = Environment.GetEnvironmentVariable("ProgramData");
            var oldAllUsersProfile = Environment.GetEnvironmentVariable("ALLUSERSPROFILE");
            try
            {
                Environment.SetEnvironmentVariable("ProgramData", scope);
                Environment.SetEnvironmentVariable("ALLUSERSPROFILE", scope);
                Require(FixedCoordinationStore.ResolvePath() == trustedPath, "The machine coordination path depended on the environment.");
                Require(FixedCoordinationStore.Diagnose() == expected, "The fixed store diagnostic depended on the environment.");
                if (expected.Error is null)
                {
                    using var verified = FixedCoordinationStore.OpenVerified();
                    Require(verified.Path == trustedPath, "The live lease did not retain the fixed directory.");
                    verified.Verify();
                }
                else
                {
                    ExpectCode(() => { using var unavailable = HostAuthority.OpenFixed(registry, ProductVersion); }, "HostAuthorityUnavailable");
                }
                AssertSnapshot(candidate, before);
                Require(Directory.GetFileSystemEntries(scope).Length == 1, "Discovery created an alternate coordination namespace.");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ProgramData", oldProgramData);
                Environment.SetEnvironmentVariable("ALLUSERSPROFILE", oldAllUsersProfile);
            }
            evidence["fixedStoreError"] = expected.Error;
            evidence["fixedStoreDetail"] = expected.Detail;
        });

        Check("F06 fixed ACL accepts bounded coordinator rights and refuses broader or inherited writers", evidence =>
        {
            var coordinator = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            CoordinationAcl.VerifyStore(new RawSecurityDescriptor("O:SYD:P(A;OICI;FA;;;SY)(A;;0x1200eb;;;LS)(A;OIIO;0x13019f;;;LS)(A;;FR;;;BU)"), coordinator);
            string[] unsafeDescriptors =
            [
                "O:S-1-5-19D:P(A;;FA;;;SY)", // unprivileged owner can change its own DACL
                "O:SYD:(A;;FA;;;SY)", // unprotected DACL
                "O:SYD:NO_ACCESS_CONTROL", // null DACL
                "O:SYD:P(A;OIIO;FW;;;BU)", // unrelated user writes child metadata
                "O:SYD:P(A;;0x40000;;;LS)", // even the coordinator cannot change the store DACL
                "O:SYD:P(A;;SD;;;LS)", // or delete the namespace itself
                "O:SYD:P(A;OIIO;0x40000;;;LS)", // the coordinator cannot inherit child DACL control
                "O:SYD:P(A;CIIO;0x80000;;;LS)", // the coordinator cannot inherit subdirectory ownership control
            ];
            foreach (var sddl in unsafeDescriptors)
                ExpectCode(() => CoordinationAcl.VerifyStore(new RawSecurityDescriptor(sddl), coordinator), "HostAuthorityUnavailable");
            CoordinationAcl.VerifyAnchor(new RawSecurityDescriptor("O:SYD:(A;;0x12019f;;;WD)(A;OICIIO;GA;;;CO)(A;OICI;FA;;;SY)"));
            ExpectCode(() => CoordinationAcl.VerifyAnchor(new RawSecurityDescriptor("O:SYD:(A;;0x40;;;WD)")), "HostAuthorityUnavailable");
            evidence["unsafeDescriptorsRefused"] = unsafeDescriptors.Length + 1;
        });

        Check("F06 fixed metadata trust checks the actual file owner and independent writers", evidence =>
        {
            using var token = WindowsIdentity.GetCurrent();
            var coordinator = token.User ?? throw new InvalidOperationException("No token SID.");
            var name = Path.Combine(NewDirectory(runDirectory, "fixed-file-acl"), AuthorityFile);
            File.WriteAllText(name, "original coordination evidence");
            var before = HashFile(name);
            var file = new FileInfo(name);
            Require(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) == coordinator, "The fresh metadata fixture is not owned by the current user.");
            var security = new FileSecurity();
            // Keep the actual owner; persisting it again unnecessarily requests WRITE_OWNER.
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(coordinator, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete, AccessControlType.Allow));
            file.SetAccessControl(security);
            Require(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) == coordinator, "Changing the metadata DACL changed its owner.");
            using (var original = File.OpenRead(name))
            {
                CoordinationAcl.VerifyRecord(original.SafeFileHandle, coordinator);
                var different = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
                Require(coordinator != different, "The fixture needs a distinct well-known SID for the negative ACL case.");
                ExpectCode(() => CoordinationAcl.VerifyRecord(original.SafeFileHandle, different), "HostAuthorityUnavailable");
            }
            var unrelated = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            security.AddAccessRule(new FileSystemAccessRule(unrelated, FileSystemRights.WriteData, AccessControlType.Allow));
            file.SetAccessControl(security);
            using (var broadened = File.OpenRead(name))
                ExpectCode(() => CoordinationAcl.VerifyRecord(broadened.SafeFileHandle, coordinator), "HostAuthorityUnavailable");
            Require(HashFile(name) == before, "ACL verification changed the metadata bytes.");
            evidence["unchangedSha256"] = before;
        });

        Check("F06 fixed discovery rejects ordinary user-owned coordination storage without changing bytes", evidence =>
        {
            using var token = WindowsIdentity.GetCurrent();
            var sid = token.User ?? throw new InvalidOperationException("No token SID.");
            var directory = new DirectoryInfo(NewDirectory(runDirectory, "user-owned-coordinator"));
            Require(directory.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) == sid, "The fresh directory fixture is not owned by the current user.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            // Test ordinary ownership without requesting redundant ownership mutation rights.
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            directory.SetAccessControl(security);
            Require(directory.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) == sid, "Changing the directory DACL changed its owner.");
            using var physical = DirectoryLease.Open(directory.FullName);
            var marker = Path.Combine(directory.FullName, AuthorityFile);
            File.WriteAllText(marker, "not-an-authoritative-record");
            var before = Snapshot(directory.FullName);
            ExpectCode(() => { using var refused = DirectoryLease.OpenFixed(directory.FullName, sid); }, "HostAuthorityUnavailable");
            Require(FixedCoordinationStore.ClassifyFailure(directory.FullName) == "identity-or-acl-unverified",
                "An existing directory with untrusted ownership was reported missing.");
            AssertSnapshot(directory.FullName, before);
            evidence["preservedDigest"] = before[AuthorityFile];
        });

        Check("F06 fixed discovery refuses a real junction accepted by root discovery", evidence =>
        {
            var scope = NewDirectory(runDirectory, "fixed-junction");
            var target = NewDirectory(scope, "target");
            var junction = Path.Combine(scope, "junction");
            File.WriteAllText(Path.Combine(target, AuthorityFile), "junction-target-sentinel");
            var before = Snapshot(target);
            using var child = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ArgumentList = { "/c", "mklink", "/J", junction, target },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException("Could not start the junction fixture helper.");
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit((int)Deadline.TotalMilliseconds))
            {
                child.Kill();
                child.WaitForExit();
                throw new InvalidOperationException("The junction fixture helper did not exit.");
            }
            try
            {
                Require(child.ExitCode == 0, "Could not create the junction fixture: " + errors.GetAwaiter().GetResult() + output.GetAwaiter().GetResult());
                using var direct = DirectoryLease.Open(target);
                using var alias = DirectoryLease.Open(junction);
                Require(alias.IdentityKey == direct.IdentityKey, "Root discovery did not resolve the fixture junction.");
                ExpectCode(() => { using var refused = DirectoryLease.OpenFixed(junction); }, "HostAuthorityUnavailable");
                Require(FixedCoordinationStore.ClassifyFailure(junction) == "unsupported-path", "A rejected junction was not identified as an unsupported path.");
                AssertSnapshot(target, before);
                evidence["preservedDigest"] = before[AuthorityFile];
            }
            finally
            {
                if (Directory.Exists(junction)) Directory.Delete(junction);
            }
        });

        Check("F06 ownership hardlinked metadata and traversal cannot alter an external sentinel", evidence =>
        {
            var scope = NewDirectory(runDirectory, "hardlink");
            var root = NewDirectory(scope, "root");
            var sentinel = Path.Combine(scope, "sentinel.json");
            var metadata = Path.Combine(root, IdentityFile);
            File.WriteAllBytes(sentinel, Encoding.UTF8.GetBytes("{\"sentinel\":\"preserve 芯舟\"}"));
            var digest = HashFile(sentinel);
            Native.Check(CreateHardLink(metadata, sentinel, IntPtr.Zero));
            Require(HashFile(metadata) == digest, "Fixture hard link does not reference the sentinel contents.");
            using var directory = DirectoryLease.Open(root);
            var replacement = Encoding.UTF8.GetBytes("{\"replaced\":true}");
            ExpectRefusal(() => directory.Read(IdentityFile));
            Require(HashFile(sentinel) == digest && HashFile(metadata) == digest, "Refused hard-link read altered sentinel bytes.");
            ExpectRefusal(() => directory.Publish(IdentityFile, replacement));
            Require(HashFile(sentinel) == digest && HashFile(metadata) == digest, "Refused hard-link publish altered or replaced sentinel metadata.");
            ExpectRefusal(() => { using var invalid = directory.OpenExclusive(IdentityFile); });
            Require(HashFile(sentinel) == digest && HashFile(metadata) == digest, "Refused hard-link lock altered sentinel bytes.");
            var traversal = "../sentinel.json";
            ExpectRefusal(() => directory.Read(traversal));
            ExpectRefusal(() => directory.Publish(traversal, replacement));
            ExpectRefusal(() => { using var invalid = directory.OpenExclusive(traversal); });
            Require(HashFile(sentinel) == digest && HashFile(metadata) == digest, "Traversal altered the external sentinel.");
            Require(Directory.GetFiles(root).Length == 1 && Directory.GetFiles(scope).SequenceEqual(new[] { sentinel }),
                "Rejected operations left unexpected metadata or temporary files.");
            evidence["sentinel"] = sentinel;
            evidence["metadata"] = metadata;
            evidence["sentinelSha256Before"] = digest;
            evidence["sentinelSha256After"] = HashFile(sentinel);
            evidence["refusedOperations"] = 6;
        });

        Check("F06 ownership two processes racing one coordinator have exactly one winner", evidence =>
        {
            var scope = NewDirectory(runDirectory, "race");
            var coordinator = NewDirectory(scope, "coordinator");
            var firstControl = NewDirectory(scope, "first");
            var secondControl = NewDirectory(scope, "second");
            using var first = new ChildProcess(parent, schemaDirectory, "race", firstControl, coordinator, "");
            using var second = new ChildProcess(parent, schemaDirectory, "race", secondControl, coordinator, "");
            first.WaitFile("ready.json");
            second.WaitFile("ready.json");
            File.WriteAllText(Path.Combine(firstControl, "go"), "go");
            File.WriteAllText(Path.Combine(secondControl, "go"), "go");
            var outcomes = new[] { first.Outcome(), second.Outcome() };
            Require(outcomes.Count(item => item.Acquired) == 1 && outcomes.Count(item => item.ErrorCode == "ResourceBusy") == 1,
                "The coordinator race did not produce one winner and one ResourceBusy loser.");
            Require(outcomes.Select(item => item.Process.Identity.Pid).Distinct().Count() == 2, "Race outcomes were not produced by independent processes.");
            var winner = outcomes.Single(item => item.Acquired);
            NativeIdentity.Verify(winner.Process);
            Require(winner.Authority?.State == "starting" && winner.ExecutionAvailable == false, "Race winner admitted execution.");
            var hashes = Snapshot(coordinator);
            File.WriteAllText(Path.Combine(firstControl, "release"), "release");
            File.WriteAllText(Path.Combine(secondControl, "release"), "release");
            first.RequireExit(0);
            second.RequireExit(0);
            AssertSnapshot(coordinator, hashes);
            evidence["outcomes"] = outcomes;
            evidence["winnerCount"] = 1;
            evidence["metadataHashes"] = hashes;
        });

        Check("F06 ownership two roots share one authority and retain distinct starting owners", evidence =>
        {
            var scope = NewDirectory(runDirectory, "two-roots");
            var coordinator = NewDirectory(scope, "coordinator");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var first = authority.ClaimRoot(NewDirectory(scope, "first-root"));
            var second = authority.ClaimRoot(NewDirectory(scope, "second-root"));
            Require(first.Descriptor.OwnerId != second.Descriptor.OwnerId && first.Binding.RootId != second.Binding.RootId,
                "Independent roots share an owner or root identity.");
            foreach (var owner in new[] { first, second })
            {
                Require(owner.Binding.HostAuthorityId == authority.Descriptor.AuthorityId && owner.Binding.AuthorityEpoch == authority.Descriptor.AuthorityEpoch,
                    "Root owner opened a second authority domain.");
                Require(owner.Descriptor.State == "starting" && authority.Descriptor.State == "starting" && !authority.ExecutionAvailable,
                    "Ownership foundation advertised ready or executable state.");
                Require(Guid.TryParse(owner.Binding.RestoreGeneration, out _), "Restore generation is not a UUID.");
                authority.Validate(owner.Binding);
                registry.Validate("OwnerDescriptor", JsonSerializer.SerializeToElement(owner.Descriptor, Json));
                registry.Validate("RootOwnerBinding", JsonSerializer.SerializeToElement(owner.Binding, Json));
            }
            registry.Validate("HostAuthorityDescriptor", JsonSerializer.SerializeToElement(authority.Descriptor, Json));
            using var directory = DirectoryLease.Open(coordinator);
            var endpoint = "ChipDeck-Authority-" + Hash(Encoding.UTF8.GetBytes(directory.IdentityKey));
            Require(authority.Descriptor.Endpoint == endpoint, "Endpoint is not bound to the physical coordination store.");
            evidence["authority"] = authority.Descriptor;
            evidence["owners"] = new[] { first.Descriptor, second.Descriptor };
            evidence["metadataHashes"] = Snapshot(coordinator);
        });

        Check("F06 ownership root path alias returns the existing owner without rewriting claims", evidence =>
        {
            var scope = NewDirectory(runDirectory, "alias");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var owner = authority.ClaimRoot(root);
            var rootHashes = Snapshot(root);
            var authorityHashes = Snapshot(coordinator);
            var alias = authority.ClaimRoot(Path.Combine(root, "."));
            Require(ReferenceEquals(owner, alias) && owner.Binding == alias.Binding, "An alias created another owner or claim.");
            AssertSnapshot(root, rootHashes);
            AssertSnapshot(coordinator, authorityHashes);
            evidence["binding"] = owner.Binding;
            evidence["metadataHashes"] = rootHashes;
            evidence["alias"] = Path.Combine(root, ".");
            evidence["junctionTest"] = "not-exercised; lexical alias resolving to the same retained physical directory was verified";
        });

        Check("F06 ownership different coordinators cannot claim one live physical root", evidence =>
        {
            var scope = NewDirectory(runDirectory, "other-coordinator");
            var root = NewDirectory(scope, "root");
            using var first = HostAuthority.Open(NewDirectory(scope, "first"), registry, ProductVersion);
            using var second = HostAuthority.Open(NewDirectory(scope, "second"), registry, ProductVersion);
            var owner = first.ClaimRoot(root);
            var hashes = Snapshot(root);
            ExpectCode(() => second.ClaimRoot(Path.Combine(root, ".")), "ResourceBusy");
            first.Validate(owner.Binding);
            AssertSnapshot(root, hashes);
            Require(!first.ExecutionAvailable && !second.ExecutionAvailable, "A rejected coordinator made execution available.");
            evidence["activeBinding"] = owner.Binding;
            evidence["metadataHashes"] = hashes;
        });

        Check("F06 ownership abrupt starting owner exit retains records and requires recovery", evidence =>
        {
            var scope = NewDirectory(runDirectory, "crash");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            var control = NewDirectory(scope, "control");
            using var child = new ChildProcess(parent, schemaDirectory, "crash", control, coordinator, root);
            var outcome = child.Outcome();
            Require(outcome.Acquired && outcome.Owner?.State == "starting" && outcome.Authority?.State == "starting", "Crash child did not reach starting ownership.");
            NativeIdentity.Verify(outcome.Process);
            var authorityHashes = Snapshot(coordinator);
            var rootHashes = Snapshot(root);
            File.WriteAllText(Path.Combine(control, "release"), "exit");
            child.RequireExit(77);
            child.RequireDrained();
            ExpectRefusal(() => NativeIdentity.Verify(outcome.Process));
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            using var other = HostAuthority.Open(NewDirectory(scope, "other"), registry, ProductVersion);
            ExpectCode(() => other.ClaimRoot(root), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, authorityHashes);
            AssertSnapshot(root, rootHashes);
            evidence["crashedProcess"] = outcome.Process;
            evidence["exitCode"] = 77;
            evidence["authorityHashes"] = authorityHashes;
            evidence["rootHashes"] = rootHashes;
        });

        Check("F06 explicit empty authority rollover requires original exit and unchanged bytes", evidence =>
        {
            var scope = NewDirectory(runDirectory, "empty-rollover");
            var coordinator = NewDirectory(scope, "coordinator");
            var control = NewDirectory(scope, "control");
            using var child = new ChildProcess(parent, schemaDirectory, "empty-exit", control, coordinator, scope);
            var outcome = child.Outcome();
            Require(outcome.Acquired && outcome.Authority?.State == "starting", "Child did not acquire the empty authority.");
            var original = outcome.Authority!;
            using var witness = NativeIdentity.ExitWitness.Capture(outcome.Process);
            using var other = NativeIdentity.ExitWitness.Capture(NativeIdentity.Current());
            var recordPath = Path.Combine(coordinator, AuthorityFile);
            var expected = File.ReadAllBytes(recordPath);
            var initial = Snapshot(coordinator);
            ExpectCode(() => NativeIdentity.ExitWitness.Capture(outcome.Process with { CreationFileTime = "1" }).Dispose(), "OwnerRecoveryRequired");
            File.WriteAllText(Path.Combine(control, "release"), "unlock");
            child.WaitFile("unlocked");
            ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, initial);
            File.WriteAllText(Path.Combine(control, "exit"), "exit");
            child.RequireExit(77);
            child.RequireDrained();
            ExpectCode(() => HostAuthority.Open(coordinator, registry, ProductVersion).Dispose(), "OwnerRecoveryRequired");
            ExpectCode(() => Recover(expected, other).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, initial);
            File.AppendAllText(recordPath, "\n");
            var altered = Snapshot(coordinator);
            ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, altered);
            File.Move(recordPath, recordPath + ".held");
            var missing = Snapshot(coordinator);
            ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, missing);
            File.Move(recordPath + ".held", recordPath);
            File.WriteAllBytes(recordPath, expected);
            var lockPath = Path.Combine(coordinator, ".chipdeck-authority.lock");
            File.Move(lockPath, lockPath + ".held");
            ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            Require(!File.Exists(lockPath), "Refused recovery recreated a missing authority lock.");
            File.Move(lockPath + ".held", lockPath);
            var originalLock = Path.Combine(scope, "original-authority.lock");
            File.Move(lockPath, originalLock);
            try
            {
                File.WriteAllBytes(lockPath, []);
                var replaced = Snapshot(coordinator);
                ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
                AssertSnapshot(coordinator, replaced);
            }
            finally
            {
                File.Delete(lockPath);
                File.Move(originalLock, lockPath);
            }
            using (var heldRecord = new FileStream(recordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, initial);
            using (var recovered = Recover(expected, witness))
            {
                var current = recovered.Descriptor;
                Require(current.AuthorityId == original.AuthorityId && current.AuthorityEpoch != original.AuthorityEpoch &&
                    current.CoordinationStoreIdentity == original.CoordinationStoreIdentity && current.Endpoint == original.Endpoint &&
                    current.CoordinatorProcessIdentity == NativeIdentity.Current().Identity && current.State == "starting" &&
                    !recovered.ExecutionAvailable, "Rollover failed to preserve the machine identity or fence the original epoch.");
                evidence["previousEpoch"] = original.AuthorityEpoch;
                evidence["nextEpoch"] = current.AuthorityEpoch;
            }
            var rolled = Snapshot(coordinator);
            ExpectCode(() => Recover(expected, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, rolled);
            evidence["authorityId"] = original.AuthorityId;
            evidence["exitCode"] = 77;

            HostAuthority Recover(ReadOnlyMemory<byte> bytes, NativeIdentity.ExitWitness exit) =>
                HostAuthority.RecoverEmpty(coordinator, registry, ProductVersion, bytes, exit);
        });

        Check("F06 root intent before machine claim blocks empty authority rollover", evidence =>
        {
            var scope = NewDirectory(runDirectory, "pre-claim-intent-crash");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            var control = NewDirectory(scope, "control");
            using var child = new ChildProcess(parent, schemaDirectory, "root-intent", control, coordinator, root);
            var outcome = child.Outcome();
            Require(outcome.Acquired && outcome.Authority?.State == "starting", "Child did not reach the root-intent checkpoint.");
            using var witness = NativeIdentity.ExitWitness.Capture(outcome.Process);
            var record = File.ReadAllBytes(Path.Combine(coordinator, AuthorityFile));
            using (var parsed = JsonDocument.Parse(record))
                Require(parsed.RootElement.GetProperty("roots").GetArrayLength() == 0, "Machine binding already existed at the root-intent checkpoint.");
            var before = Snapshot(coordinator);
            File.WriteAllText(Path.Combine(control, "release"), "exit");
            child.RequireExit(77);
            child.RequireDrained();
            var rootLock = Path.Combine(root, ".chipdeck-root.lock");
            var intent = File.ReadAllBytes(rootLock);
            Require(intent.Length != 0, "The root was not durably fenced before the crash.");
            ExpectCode(() => HostAuthority.RecoverEmpty(coordinator, registry, ProductVersion, record, witness).Dispose(), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, before);
            Require(File.ReadAllBytes(rootLock).AsSpan().SequenceEqual(intent), "Refusal changed the original root intent.");
            evidence["rootIntentSha256"] = Hash(intent);
            evidence["exitCode"] = 77;
        });

        Check("F06 ownership crash after persisted root claim preserves intent and blocks takeover", evidence =>
        {
            var scope = NewDirectory(runDirectory, "claim-intent-crash");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            var control = NewDirectory(scope, "control");
            using var child = new ChildProcess(parent, schemaDirectory, "claim-intent", control, coordinator, root);
            var outcome = child.Outcome();
            Require(outcome.Acquired && outcome.Binding is not null && outcome.Owner is null && outcome.Authority?.State == "starting" && !outcome.ExecutionAvailable,
                "Checkpoint child did not report a persisted claim before owner publication.");
            NativeIdentity.Verify(outcome.Process);
            using var witness = NativeIdentity.ExitWitness.Capture(outcome.Process);
            var originalRecord = File.ReadAllBytes(Path.Combine(coordinator, AuthorityFile));
            using (var persisted = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(coordinator, AuthorityFile))))
            {
                var claims = persisted.RootElement.GetProperty("roots").EnumerateArray()
                    .Select(value => JsonSerializer.Deserialize<RootOwnerBinding>(value, Json)).ToArray();
                Require(claims.Length == 1 && claims[0] == outcome.Binding, "The checkpoint ran before the exact root claim was persisted.");
            }
            Require(!File.Exists(Path.Combine(root, IdentityFile)) && !File.Exists(Path.Combine(root, OwnerFile)),
                "The checkpoint ran after root identity or owner publication.");
            var authorityHashes = Snapshot(coordinator);
            var rootHashes = Snapshot(root);
            File.WriteAllText(Path.Combine(control, "release"), "exit");
            child.RequireExit(77);
            child.RequireDrained();
            var rootLock = Path.Combine(root, ".chipdeck-root.lock");
            var authorityLock = Path.Combine(coordinator, ".chipdeck-authority.lock");
            var intentBytes = File.ReadAllBytes(rootLock);
            var authorityLockBytes = File.ReadAllBytes(authorityLock);
            Require(intentBytes.Length is > 0 and <= 65536, "Crashed claim has no bounded durable intent in its root lock.");
            using (var intent = JsonDocument.Parse(intentBytes))
            {
                Require(intent.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
                    JsonSerializer.Deserialize<RootOwnerBinding>(intent.RootElement.GetProperty("binding"), Json) == outcome.Binding &&
                    intent.RootElement.GetProperty("coordinationStoreIdentity").GetString() == outcome.Authority!.CoordinationStoreIdentity,
                    "Durable root intent does not identify the checkpoint claim and its coordination store.");
            }
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            ExpectCode(() => HostAuthority.RecoverEmpty(coordinator, registry, ProductVersion, originalRecord, witness).Dispose(), "OwnerRecoveryRequired");
            AssertUnchanged();
            using var other = HostAuthority.Open(NewDirectory(scope, "other-coordinator"), registry, ProductVersion);
            ExpectCode(() => other.ClaimRoot(root), "OwnerRecoveryRequired");
            AssertUnchanged();
            evidence["crashedProcess"] = outcome.Process;
            evidence["binding"] = outcome.Binding;
            evidence["exitCode"] = 77;
            evidence["intentLength"] = intentBytes.Length;
            evidence["intentSha256"] = Hash(intentBytes);
            evidence["authorityLockSha256"] = Hash(authorityLockBytes);
            evidence["authorityHashes"] = authorityHashes;
            evidence["rootMetadataHashes"] = rootHashes;

            void AssertUnchanged()
            {
                AssertSnapshot(coordinator, authorityHashes);
                AssertSnapshot(root, rootHashes);
                Require(File.ReadAllBytes(rootLock).SequenceEqual(intentBytes) && File.ReadAllBytes(authorityLock).SequenceEqual(authorityLockBytes),
                    "A refused recovery rewrote or cleared durable lock intent bytes.");
                Require(!File.Exists(Path.Combine(root, IdentityFile)) && !File.Exists(Path.Combine(root, OwnerFile)),
                    "A refused recovery fabricated root identity or owner metadata.");
            }
        });

        Check("F06 ownership malformed and future root metadata remains unchanged on refusal", evidence =>
        {
            var scope = NewDirectory(runDirectory, "root-metadata");
            var seedRoot = NewDirectory(scope, "seed-root");
            using (var seed = HostAuthority.Open(NewDirectory(scope, "seed-coordinator"), registry, ProductVersion)) seed.ClaimRoot(seedRoot);
            var identity = File.ReadAllBytes(Path.Combine(seedRoot, IdentityFile));
            var owner = File.ReadAllBytes(Path.Combine(seedRoot, OwnerFile));
            var variants = new (string Name, string File, byte[] Bytes, string Code)[]
            {
                ("malformed-identity", IdentityFile, Encoding.UTF8.GetBytes("{broken"), "OwnerRecoveryRequired"),
                ("future-identity", IdentityFile, Edit(identity, "schemaVersion", JsonValue.Create(999)), "OwnerVersionConflict"),
                ("unknown-identity-field", IdentityFile, Edit(identity, "unexpected", JsonValue.Create(true)), "OwnerRecoveryRequired"),
                ("duplicate-identity-field", IdentityFile, Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"schemaVersion\":1}"), "OwnerRecoveryRequired"),
                ("oversized-identity", IdentityFile, new byte[65537], "OwnerRecoveryRequired"),
                ("orphan-owner", OwnerFile, owner, "OwnerRecoveryRequired"),
                ("malformed-owner", OwnerFile, Encoding.UTF8.GetBytes("{broken"), "OwnerRecoveryRequired"),
                ("unexplained-data", "user-data.json", Encoding.UTF8.GetBytes("{\"preserve\":true}"), "OwnerRecoveryRequired"),
            };
            var results = new List<object>();
            foreach (var variant in variants)
            {
                var root = NewDirectory(scope, variant.Name);
                File.WriteAllBytes(Path.Combine(root, variant.File), variant.Bytes);
                var before = Snapshot(root);
                using var authority = HostAuthority.Open(NewDirectory(scope, variant.Name + "-coordinator"), registry, ProductVersion);
                ExpectCode(() => authority.ClaimRoot(root), variant.Code);
                AssertSnapshot(root, before);
                Require(!authority.ExecutionAvailable, "Invalid metadata opened execution.");
                results.Add(new { variant.Name, variant.Code, hashes = before });
            }
            evidence["variants"] = results;
        });

        Check("F06 ownership malformed and future authority records are never reset", evidence =>
        {
            var scope = NewDirectory(runDirectory, "authority-metadata");
            var seedDirectory = NewDirectory(scope, "seed");
            using (var seed = HostAuthority.Open(seedDirectory, registry, ProductVersion)) { }
            var original = File.ReadAllBytes(Path.Combine(seedDirectory, AuthorityFile));
            var variants = new (string Name, byte[] Bytes, string Code)[]
            {
                ("malformed", Encoding.UTF8.GetBytes("{broken"), "OwnerRecoveryRequired"),
                ("old-authority-format", Edit(original, "schemaVersion", JsonValue.Create(1)), "OwnerVersionConflict"),
                ("previous-authority-format", Edit(original, "schemaVersion", JsonValue.Create(4)), "OwnerVersionConflict"),
                ("missing-topology-format", Edit(original, "schemaVersion", JsonValue.Create(5)), "OwnerVersionConflict"),
                ("missing-workspace-writer-format", Edit(original, "schemaVersion", JsonValue.Create(6)), "OwnerVersionConflict"),
                ("missing-device-generation-format", Edit(original, "schemaVersion", JsonValue.Create(7)), "OwnerVersionConflict"),
                ("missing-root-admission-format", Edit(original, "schemaVersion", JsonValue.Create(8)), "OwnerVersionConflict"),
                ("missing-terminal-process-format", Edit(original, "schemaVersion", JsonValue.Create(9)), "OwnerVersionConflict"),
                ("missing-lock-identity-format", Edit(original, "schemaVersion", JsonValue.Create(10)), "OwnerVersionConflict"),
                ("missing-legacy-attempt-format", Edit(original, "schemaVersion", JsonValue.Create(11)), "OwnerVersionConflict"),
                ("missing-legacy-batch-format", Edit(original, "schemaVersion", JsonValue.Create(12)), "OwnerVersionConflict"),
                ("missing-explicit-join-format", Edit(original, "schemaVersion", JsonValue.Create(13)), "OwnerVersionConflict"),
                ("missing-provisioning-mode-format", Edit(original, "schemaVersion", JsonValue.Create(14)), "OwnerVersionConflict"),
                ("future", Edit(original, "schemaVersion", JsonValue.Create(999)), "OwnerVersionConflict"),
                ("unknown-field", Edit(original, "unexpected", JsonValue.Create(true)), "OwnerRecoveryRequired"),
                ("duplicate-field", Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"schemaVersion\":1}"), "OwnerRecoveryRequired"),
                ("oversized", new byte[65537], "OwnerRecoveryRequired"),
            };
            var results = new List<object>();
            foreach (var variant in variants)
            {
                var directory = NewDirectory(scope, variant.Name);
                File.WriteAllBytes(Path.Combine(directory, AuthorityFile), variant.Bytes);
                var before = Snapshot(directory);
                ExpectCode(() => { using var authority = HostAuthority.Open(directory, registry, ProductVersion); }, variant.Code);
                AssertSnapshot(directory, before);
                results.Add(new { variant.Name, variant.Code, hashes = before });
            }
            evidence["variants"] = results;
        });

        Check("F06 ownership every stale binding dimension is refused without metadata changes", evidence =>
        {
            var scope = NewDirectory(runDirectory, "stale");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var owner = authority.ClaimRoot(root);
            var original = owner.Binding;
            RootOwnerBinding[] stale =
            [
                original with { RootId = Guid.NewGuid().ToString() },
                original with { RestoreGeneration = Guid.NewGuid().ToString() },
                original with { OwnerId = Guid.NewGuid().ToString() },
                original with { OwnerEpoch = Guid.NewGuid().ToString() },
                original with { UserSid = "S-1-5-18" == original.UserSid ? "S-1-5-19" : "S-1-5-18" },
                original with { HostAuthorityId = Guid.NewGuid().ToString() },
                original with { AuthorityEpoch = Guid.NewGuid().ToString() },
                original with { RootClaimId = Guid.NewGuid().ToString() },
            ];
            var rootHashes = Snapshot(root);
            var authorityHashes = Snapshot(coordinator);
            foreach (var binding in stale) ExpectCode(() => authority.Validate(binding), "OwnerEpochStale");
            authority.Validate(original);
            AssertSnapshot(root, rootHashes);
            AssertSnapshot(coordinator, authorityHashes);
            evidence["binding"] = original;
            evidence["staleBindingsRefused"] = stale.Length;
            evidence["metadataHashes"] = rootHashes;
        });

        Check("F06 ownership disposal closes admission while durable claims still require recovery", evidence =>
        {
            var scope = NewDirectory(runDirectory, "dispose");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var owner = authority.ClaimRoot(root);
            var authorityHashes = Snapshot(coordinator);
            var rootHashes = Snapshot(root);
            authority.Dispose();
            ExpectRefusal(() => authority.Validate(owner.Binding));
            ExpectRefusal(() => authority.ClaimRoot(NewDirectory(scope, "later-root")));
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            using var other = HostAuthority.Open(NewDirectory(scope, "other-coordinator"), registry, ProductVersion);
            ExpectCode(() => other.ClaimRoot(root), "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, authorityHashes);
            AssertSnapshot(root, rootHashes);
            evidence["binding"] = owner.Binding;
            evidence["rootHashes"] = rootHashes;
            evidence["authorityHashes"] = authorityHashes;
        });

        Check("F06 missing machine record with existing lock cannot reset occupancy", evidence =>
        {
            var scope = NewDirectory(runDirectory, "missing-machine-record");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            var record = Path.Combine(coordinator, AuthorityFile);
            var moved = Path.Combine(scope, AuthorityFile);
            var lockPath = Path.Combine(coordinator, ".chipdeck-authority.lock");
            using (var authority = HostAuthority.Open(coordinator, registry, ProductVersion))
            {
                var binding = authority.ClaimRoot(root).Binding;
                var slot = authority.HoldResources(binding, Guid.NewGuid().ToString("D"), true, null).Single();
                evidence["heldClaimId"] = slot.ClaimId;
                Require(slot.State == "held", "Fixture did not occupy the original slot.");
            }
            var rootHashes = Snapshot(root);
            var original = File.ReadAllBytes(record);
            var lockBytes = File.ReadAllBytes(lockPath);
            File.Move(record, moved);
            ExpectCode(() => HostAuthority.Open(coordinator, registry, ProductVersion).Dispose(), "OwnerRecoveryRequired");
            Require(!File.Exists(record) && File.ReadAllBytes(moved).AsSpan().SequenceEqual(original) &&
                File.ReadAllBytes(lockPath).AsSpan().SequenceEqual(lockBytes), "Refused recovery recreated or changed original authority metadata.");
            AssertSnapshot(root, rootHashes);
        });

        Check("F06 ownership incompatible persistent product versions refuse startup unchanged", evidence =>
        {
            var scope = NewDirectory(runDirectory, "version");
            var coordinator = NewDirectory(scope, "coordinator");
            using (var authority = HostAuthority.Open(coordinator, registry, ProductVersion)) { }
            var before = Snapshot(coordinator);
            ExpectCode(() => { using var next = HostAuthority.Open(coordinator, registry, "99.0.0"); }, "OwnerVersionConflict");
            AssertSnapshot(coordinator, before);
            evidence["metadataHashes"] = before;
        });

        Check("F06 ownership authenticated pipe describes the actual OS peer without mutation", evidence =>
        {
            var scope = NewDirectory(runDirectory, "pipe-authenticated");
            var coordinator = NewDirectory(scope, "coordinator");
            var root = NewDirectory(scope, "root");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var owner = authority.ClaimRoot(root);
            var process = NativeIdentity.Current();
            var rootHashes = Snapshot(root);
            var authorityHashes = Snapshot(coordinator);
            using var discoveryDirectory = DirectoryLease.Open(coordinator);
            using (var server = new AuthorityPipeServer(authority, [process]))
            {
                var description = Discover(discoveryDirectory, process);
                Require(description.Descriptor == authority.Descriptor && description.Process == process && !description.ExecutionAvailable,
                    "Authenticated pipe returned another descriptor, OS peer, or execution state.");
                NativeIdentity.Verify(description.Process);
                evidence["description"] = description;
                var wrongPin = process with { Identity = process.Identity with { ExecutableDigest = new string('0', 64) } };
                ExpectCode(() => Discover(discoveryDirectory, wrongPin), "OwnerIdentityMismatch");
            }
            authority.Validate(owner.Binding);
            AssertSnapshot(root, rootHashes);
            AssertSnapshot(coordinator, authorityHashes);
            evidence["metadataHashes"] = authorityHashes;

            var empty = NewDirectory(scope, "empty-discovery");
            using (var emptyDirectory = DirectoryLease.Open(empty))
                ExpectCode(() => Discover(emptyDirectory, process), "HostAuthorityUnavailable");
            Require(!Directory.EnumerateFileSystemEntries(empty).Any(), "Read-only discovery initialized an empty store.");
            if (FixedCoordinationStore.Diagnose().Detail == "missing")
                ExpectCode(() => HostAuthority.DiscoverFixedAsync(registry, ProductVersion, process, TimeSpan.FromSeconds(2))
                    .GetAwaiter().GetResult(), "HostAuthorityUnavailable");

            var expected = authority.Descriptor;
            using (var runningServer = new AuthorityPipeServer(authority, [process]))
            {
                authority.Dispose();
                NativeIdentity.Verify(process);
                ExpectCode(() => AuthorityPipeClient.DescribeAsync(expected, process, TimeSpan.FromSeconds(2)).WaitAsync(Deadline).GetAwaiter().GetResult(),
                    "HostAuthorityUnavailable");
            }
            AuthorityDescription Discover(DirectoryLease directory, ProcessEvidence trusted) =>
                HostAuthority.DiscoverAsync(directory, registry, ProductVersion, trusted, TimeSpan.FromSeconds(2))
                    .WaitAsync(Deadline).GetAwaiter().GetResult();
            // The previous pipe is closed, so endpoint occupation cannot mask a disposed-authority check.
            ExpectRefusal(() => { using var invalid = new AuthorityPipeServer(authority, [process]); });
            AssertSnapshot(root, rootHashes);
            AssertSnapshot(coordinator, authorityHashes);
            evidence["disposedAuthorityRefusedExistingAndNewServers"] = true;

            var tamperCoordinator = NewDirectory(scope, "tamper-coordinator");
            using var tamperedAuthority = HostAuthority.Open(tamperCoordinator, registry, ProductVersion);
            var tamperRoot = NewDirectory(scope, "tamper-root");
            tamperedAuthority.ClaimRoot(tamperRoot);
            var tamperRootHashes = Snapshot(tamperRoot);
            var tamperDescriptor = tamperedAuthority.Descriptor;
            using (var tamperServer = new AuthorityPipeServer(tamperedAuthority, [process]))
            {
                var beforeTamper = AuthorityPipeClient.DescribeAsync(tamperDescriptor, process, TimeSpan.FromSeconds(2)).WaitAsync(Deadline).GetAwaiter().GetResult();
                Require(beforeTamper.Descriptor == tamperDescriptor, "Fixture diagnostic endpoint was not healthy before tampering.");
                var record = Path.Combine(tamperCoordinator, AuthorityFile);
                var changed = Edit(File.ReadAllBytes(record), "productVersion", JsonValue.Create("99.0.0"));
                File.WriteAllBytes(record, changed);
                var changedHashes = Snapshot(tamperCoordinator);
                using (var tamperedStore = DirectoryLease.Open(tamperCoordinator))
                    ExpectCode(() => Discover(tamperedStore, process), "OwnerVersionConflict");
                ExpectCode(() => AuthorityPipeClient.DescribeAsync(tamperDescriptor, process, TimeSpan.FromSeconds(2)).WaitAsync(Deadline).GetAwaiter().GetResult(),
                    "HostAuthorityUnavailable");
                NativeIdentity.Verify(process);
                ExpectRefusal(tamperedAuthority.VerifyDiscovery);
                AssertSnapshot(tamperCoordinator, changedHashes);
                AssertSnapshot(tamperRoot, tamperRootHashes);
                evidence["tamperedAuthorityHashes"] = changedHashes;
                evidence["tamperedRecordRefusedWithoutRepair"] = true;
            }
        });

        Check("F06 ownership pipe refuses wrong PID digest authority epoch and endpoint", evidence =>
        {
            var scope = NewDirectory(runDirectory, "pipe-pins");
            using var authority = HostAuthority.Open(NewDirectory(scope, "coordinator"), registry, ProductVersion);
            var process = NativeIdentity.Current();
            using var server = new AuthorityPipeServer(authority, [process]);
            var badPid = process with { Identity = process.Identity with { Pid = int.MaxValue } };
            var badDigest = process with { Identity = process.Identity with { ExecutableDigest = new string('0', 64) } };
            var variants = new (string Name, HostAuthorityDescriptor Descriptor, ProcessEvidence Process)[]
            {
                ("pid", authority.Descriptor with { CoordinatorProcessIdentity = badPid.Identity }, badPid),
                ("digest", authority.Descriptor with { CoordinatorProcessIdentity = badDigest.Identity }, badDigest),
                ("authority-id", authority.Descriptor with { AuthorityId = Guid.NewGuid().ToString() }, process),
                ("authority-epoch", authority.Descriptor with { AuthorityEpoch = Guid.NewGuid().ToString() }, process),
                ("endpoint", authority.Descriptor with { Endpoint = "ChipDeck-Authority-" + Hash(Guid.NewGuid().ToByteArray()) }, process),
            };
            foreach (var variant in variants)
                ExpectRefusal(() => AuthorityPipeClient.DescribeAsync(variant.Descriptor, variant.Process, TimeSpan.FromMilliseconds(400)).WaitAsync(Deadline).GetAwaiter().GetResult());
            var healthy = AuthorityPipeClient.DescribeAsync(authority.Descriptor, process, TimeSpan.FromSeconds(2)).WaitAsync(Deadline).GetAwaiter().GetResult();
            Require(healthy.Descriptor == authority.Descriptor && !healthy.ExecutionAvailable, "Rejected callers broke the healthy diagnostic endpoint.");
            evidence["refusedPins"] = variants.Select(item => item.Name).ToArray();
            evidence["actualProcess"] = process;
        });

        Check("F06 ownership pipe rejects an unauthorized OS client without descriptor disclosure", evidence =>
        {
            var scope = NewDirectory(runDirectory, "pipe-denied");
            using var authority = HostAuthority.Open(NewDirectory(scope, "coordinator"), registry, ProductVersion);
            var current = NativeIdentity.Current();
            var wrongClient = current with
            {
                CreationFileTime = (ulong.Parse(current.CreationFileTime, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture),
            };
            ExpectRefusal(() => { using var invalid = new AuthorityPipeServer(authority, []); });
            var wrongSid = current with { UserSid = current.UserSid == "S-1-5-18" ? "S-1-5-19" : "S-1-5-18" };
            ExpectRefusal(() => { using var invalid = new AuthorityPipeServer(authority, [wrongSid]); });
            using var server = new AuthorityPipeServer(authority, [wrongClient]);
            ExpectCode(() => AuthorityPipeClient.DescribeAsync(authority.Descriptor, current, TimeSpan.FromSeconds(2)).WaitAsync(Deadline).GetAwaiter().GetResult(),
                "HostAuthorityUnavailable");
            evidence["actualClient"] = current;
            evidence["allowedCreationFileTime"] = wrongClient.CreationFileTime;
            evidence["descriptorReturned"] = false;
            evidence["crossSid"] = "not-exercised; no second Windows SID was provisioned";
        });

        Check("F06 ownership an unresponsive actual pipe peer fails within the caller deadline", evidence =>
        {
            var scope = NewDirectory(runDirectory, "pipe-timeout");
            using var authority = HostAuthority.Open(NewDirectory(scope, "coordinator"), registry, ProductVersion);
            var process = NativeIdentity.Current();
            using var silent = new NamedPipeServerStream(authority.Descriptor.Endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            var connection = silent.WaitForConnectionAsync();
            var watch = Stopwatch.StartNew();
            var request = AuthorityPipeClient.DescribeAsync(authority.Descriptor, process, TimeSpan.FromMilliseconds(400));
            Require(connection.Wait(TimeSpan.FromSeconds(2)), "The silent peer never accepted the real pipe connection.");
            ExpectCode(() => request.WaitAsync(Deadline).GetAwaiter().GetResult(), "HostAuthorityUnavailable");
            Require(watch.Elapsed < TimeSpan.FromSeconds(3), "An unresponsive peer exceeded the bounded diagnostic deadline.");
            evidence["actualServer"] = process;
            evidence["elapsedMilliseconds"] = watch.ElapsedMilliseconds;
            evidence["timeoutMilliseconds"] = 400;
        });

        Check("F06 ownership sixteen public slots arbitrate two claimed roots with durable replay and conflict", evidence =>
        {
            var scope = NewDirectory(runDirectory, "resource-slots");
            var coordinator = NewDirectory(scope, "coordinator");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var first = authority.ClaimRoot(NewDirectory(scope, "first-root"));
            var initialOperation = Guid.NewGuid().ToString("D");
            var initialClaims = authority.HoldResources(first.Binding, initialOperation, true, null);
            Require(initialClaims.Length == 1 && initialClaims[0].OperationId == initialOperation &&
                initialClaims[0].State == "held" && Guid.TryParse(initialClaims[0].ClaimId, out _) &&
                !string.IsNullOrWhiteSpace(initialClaims[0].ResourceKind),
                "The first public agent-slot claim is incomplete or not held.");
            var afterFirstHold = ReadResourceRecord(coordinator);
            Require(afterFirstHold.Claims.Length == 1 && SameClaim(afterFirstHold.Claims[0], initialClaims[0]),
                "The first resource hold was not durably visible in the authority record.");

            var second = authority.ClaimRoot(NewDirectory(scope, "second-root"));
            var afterSecondRoot = ReadResourceRecord(coordinator);
            Require(afterSecondRoot.Roots.Length == 2 && afterSecondRoot.Roots.Contains(first.Binding) &&
                afterSecondRoot.Roots.Contains(second.Binding),
                "Adding a second root did not persist both root claims.");
            Require(afterSecondRoot.Claims.Length == 1 && SameClaim(afterSecondRoot.Claims[0], initialClaims[0]),
                "Adding a second root after a persisted resource hold dropped the original claim.");

            var usedOperations = new List<string> { initialOperation };
            for (var index = 0; index < 14; index++)
            {
                var owner = index % 2 == 0 ? first : second;
                var operation = Guid.NewGuid().ToString("D");
                var claims = authority.HoldResources(owner.Binding, operation, true, null);
                Require(claims.Length == 1 && claims[0].OperationId == operation && claims[0].State == "held",
                    "A distinct operation did not receive exactly one held slot.");
                usedOperations.Add(operation);
            }
            Require(ReadResourceRecord(coordinator).Claims.Length == 15,
                "The authority did not retain exactly fifteen claimed slots.");

            var finalists = new[]
            {
                (Binding: first.Binding, Operation: Guid.NewGuid().ToString("D")),
                (Binding: second.Binding, Operation: Guid.NewGuid().ToString("D")),
            };
            var outcomes = new (SharedResourceClaim[]? Claims, string? ErrorCode)[finalists.Length];
            using var start = new Barrier(finalists.Length);
            var contenders = new Thread[finalists.Length];
            for (var index = 0; index < finalists.Length; index++)
            {
                var finalist = finalists[index];
                var slot = index;
                contenders[index] = new Thread(() =>
                {
                    try
                    {
                        if (!start.SignalAndWait(Deadline)) throw new TimeoutException("Final-slot contenders did not meet at the barrier.");
                        outcomes[slot] = (authority.HoldResources(finalist.Binding, finalist.Operation, true, null), null);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        outcomes[slot] = (null, error is ContractError contract
                            ? contract.Code
                            : error.GetType().Name + ": " + error.Message);
                    }
                });
            }
            foreach (var contender in contenders) contender.Start();
            foreach (var contender in contenders) Require(contender.Join(Deadline), "A final-slot contender did not finish within its deadline.");
            var winnerIndex = Array.FindIndex(outcomes, item => item.Claims is not null);
            Require(winnerIndex >= 0 && outcomes.Count(item => item.Claims is not null) == 1 &&
                outcomes[winnerIndex].Claims!.Length == 1 && outcomes[winnerIndex].Claims![0].State == "held",
                "The final slot did not have exactly one held winner.");
            Require(outcomes.Where((_, index) => index != winnerIndex).Single().ErrorCode == "ResourceBusy",
                "The losing final-slot contender did not fail with ResourceBusy.");
            var winner = finalists[winnerIndex];
            var winnerClaim = outcomes[winnerIndex].Claims![0];
            Require(winnerClaim.OperationId == winner.Operation, "The winning claim belongs to another operation.");

            var replay = authority.HoldResources(winner.Binding, winner.Operation, true, null);
            Require(replay.Length == 1 && SameClaim(replay[0], winnerClaim),
                "Retrying the winning request did not return its original claim.");
            var changedProject = NewDirectory(scope, "changed-project");
            ExpectCode(() => authority.HoldResources(winner.Binding, winner.Operation, false, changedProject), "OperationConflict");

            var durable = ReadResourceRecord(coordinator);
            Require(durable.Roots.Length == 2 && durable.Roots.Contains(first.Binding) && durable.Roots.Contains(second.Binding),
                "Resource holds rewrote or dropped the durable root claims.");
            Require(durable.Claims.Length == 16 && durable.Claims.All(claim => claim.State == "held") &&
                durable.Claims.Select(claim => claim.ClaimId).Distinct(StringComparer.Ordinal).Count() == 16,
                "The authority record does not contain sixteen distinct held claims.");
            Require(durable.Claims.Select(claim => claim.OperationId).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(usedOperations.Append(winner.Operation)),
                "The durable claims do not cover exactly the requested operations.");
            Require(durable.Claims.Any(claim => SameClaim(claim, initialClaims[0])),
                "The first persisted claim was dropped from the authority record.");

            var hashes = Snapshot(coordinator);
            authority.Dispose();
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, hashes);
            evidence["slotClaims"] = durable.Claims;
            evidence["roots"] = durable.Roots;
            evidence["winner"] = winnerClaim;
            evidence["loserError"] = "ResourceBusy";
            evidence["replayClaimId"] = replay[0].ClaimId;
            evidence["authorityHashes"] = hashes;
        });

        Check("F06 ownership shared project alias denies across roots without consuming a slot", evidence =>
        {
            var scope = NewDirectory(runDirectory, "resource-project");
            var coordinator = NewDirectory(scope, "coordinator");
            var physical = NewDirectory(scope, "project");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var holder = authority.ClaimRoot(NewDirectory(scope, "holder-root"));
            var other = authority.ClaimRoot(NewDirectory(scope, "other-root"));
            var projectOperation = Guid.NewGuid().ToString("D");
            var projectClaims = authority.HoldResources(holder.Binding, projectOperation, false, physical);
            Require(projectClaims.Length == 1 && projectClaims[0].OperationId == projectOperation &&
                projectClaims[0].State == "held" && !string.IsNullOrWhiteSpace(projectClaims[0].ResourceKind),
                "The physical project claim is incomplete or not held.");
            Require(ReadResourceRecord(coordinator).Claims.Any(claim => SameClaim(claim, projectClaims[0])),
                "The project claim was not durably visible in the authority record.");

            var beforeDenial = Snapshot(coordinator);
            var alias = Path.Combine(physical, ".");
            var deniedOperation = Guid.NewGuid().ToString("D");
            ExpectCode(() => authority.HoldResources(other.Binding, deniedOperation, true, alias), "ResourceBusy");
            AssertSnapshot(coordinator, beforeDenial);
            Require(ReadResourceRecord(coordinator).Claims.Length == 1,
                "A denied cross-root request changed the durable resource claims.");

            var unrelated = authority.ClaimRoot(NewDirectory(scope, "unrelated-root"));
            var slots = new List<SharedResourceClaim>();
            for (var index = 0; index < 16; index++)
            {
                var operation = Guid.NewGuid().ToString("D");
                var claims = authority.HoldResources(unrelated.Binding, operation, true, null);
                Require(claims.Length == 1 && claims[0].OperationId == operation && claims[0].State == "held",
                    "The denied request consumed one of the sixteen agent slots.");
                slots.Add(claims[0]);
            }

            var durable = ReadResourceRecord(coordinator);
            Require(durable.Roots.Length == 3, "The authority record does not retain all three claimed roots.");
            Require(durable.Claims.Length == 17 && durable.Claims.All(claim => claim.State == "held") &&
                durable.Claims.Select(claim => claim.ClaimId).Distinct(StringComparer.Ordinal).Count() == 17,
                "The authority record does not contain the project claim plus sixteen distinct slot claims.");
            Require(durable.Claims.Any(claim => SameClaim(claim, projectClaims[0])),
                "The project claim was dropped after independent root claims.");
            Require(durable.Claims.Count(claim => slots.Any(slot => slot.ClaimId == claim.ClaimId)) == 16,
                "Not all remaining slots were durably claimed by the unrelated root.");

            var hashes = Snapshot(coordinator);
            authority.Dispose();
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, hashes);
            evidence["projectClaim"] = projectClaims[0];
            evidence["deniedRequestError"] = "ResourceBusy";
            evidence["deniedSnapshotUnchanged"] = true;
            evidence["slotsAfterDenial"] = slots.Count;
            evidence["authorityHashes"] = hashes;
        });

        Check("F06 device and DUT exclusions arbitrate with slots and projects without partial admission", evidence =>
        {
            var scope = NewDirectory(runDirectory, "resource-devices");
            var coordinator = NewDirectory(scope, "coordinator");
            var project = NewDirectory(scope, "project");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var a = authority.ClaimRoot(NewDirectory(scope, "root-a")).Binding;
            var b = authority.ClaimRoot(NewDirectory(scope, "root-b")).Binding;
            var dut = Guid.NewGuid().ToString("D");
            var otherDut = Guid.NewGuid().ToString("D");
            var serial = new DeviceClaimIdentity("fixture-serial", dut, 2, 4);
            var probe = new DeviceClaimIdentity("fixture-probe", dut, 1, 4);
            var operation = Guid.NewGuid().ToString("D");
            var held = authority.HoldResources(a, operation, false, null, [serial, probe]);
            Require(held.Length == 3 && held.Count(claim => claim.ResourceKind == "dut") == 1,
                "One shared DUT must cover both independently identified endpoints.");
            var before = Snapshot(coordinator);
            Require(authority.HoldResources(a, operation, false, null, [probe, serial]).SequenceEqual(held), "Reordered exact replay changed claims.");
            ExpectCode(() => authority.HoldResources(a, operation, false, null, [serial]), "OperationConflict");
            var retry = Guid.NewGuid().ToString("D");
            ExpectCode(() => authority.HoldResources(b, retry, true, project, [new("fixture-other-port", dut, 0, 4)]), "ResourceBusy");
            ExpectCode(() => authority.HoldResources(b, retry, true, project, [serial with { DutId = otherDut }]), "ResourceBusy");
            ExpectCode(() => authority.HoldResources(b, retry, true, project, [serial, serial with { DutId = otherDut }]), "InvalidInput");
            AssertSnapshot(coordinator, before);
            var admitted = authority.HoldResources(b, retry, true, project, [new("fixture-independent", otherDut, 0, 0)]);
            Require(admitted.Length == 4 && admitted[0].FencingToken == held[^1].FencingToken + 1 &&
                ReadResourceRecord(coordinator).Claims.SequenceEqual(held.Concat(admitted)), "The denied batch consumed claims or fencing tokens.");
            var mapped = Guid.NewGuid().ToString("D");
            var firstEndpoint = new DeviceClaimIdentity("fixture-mapped-one", Guid.NewGuid().ToString("D"), 0, 0);
            var secondEndpoint = new DeviceClaimIdentity("fixture-mapped-two", Guid.NewGuid().ToString("D"), 0, 0);
            var original = authority.HoldResources(a, mapped, false, null, [firstEndpoint, secondEndpoint]);
            var beforeSwap = Snapshot(coordinator);
            Require(authority.HoldResources(a, mapped, false, null, [secondEndpoint, firstEndpoint]).SequenceEqual(original),
                "Reordering original endpoint/DUT pairs changed the receipt.");
            ExpectCode(() => authority.HoldResources(a, mapped, false, null,
                [firstEndpoint with { DutId = secondEndpoint.DutId }, secondEndpoint with { DutId = firstEndpoint.DutId }]), "OperationConflict");
            AssertSnapshot(coordinator, beforeSwap);
            using (var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(coordinator, AuthorityFile))))
            {
                var persisted = record.RootElement.GetProperty("deviceTopology").EnumerateArray()
                    .Single(item => item.GetProperty("operationId").GetString() == mapped);
                Require(persisted.GetProperty("endpoints").Deserialize<DeviceClaimIdentity[]>(Json)!.SequenceEqual([firstEndpoint, secondEndpoint]),
                    "The original endpoint/DUT pairs were not published with the claims.");
            }
            evidence["sharedDutClaims"] = held;
            evidence["independentBatch"] = admitted;
        });

        Check("F06 device submission checks both fences and live generations before dispatch", evidence =>
        {
            var scope = NewDirectory(runDirectory, "device-submit");
            var coordinator = NewDirectory(scope, "coordinator");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var a = authority.ClaimRoot(NewDirectory(scope, "root-a")).Binding;
            var b = authority.ClaimRoot(NewDirectory(scope, "root-b")).Binding;
            var endpoint = new DeviceClaimIdentity("fixture-endpoint", Guid.NewGuid().ToString("D"), 5, 9);
            var operation = Guid.NewGuid().ToString("D");
            var held = authority.HoldResources(a, operation, false, null, [endpoint]);
            var device = held.Single(claim => claim.ResourceKind == "device");
            var dut = held.Single(claim => claim.ResourceKind == "dut");
            var exact = new DeviceSubmission(operation, endpoint, device.ClaimId, device.FencingToken, dut.ClaimId, dut.FencingToken);
            var effects = 0;
            var before = Snapshot(coordinator);
            ExpectCode(() => authority.HoldResources(a, operation, false, null, [endpoint with { DutGeneration = 10 }]), "OperationConflict");
            ExpectCode(() => authority.HoldResources(b, Guid.NewGuid().ToString("D"), false, null, [endpoint with { DeviceGeneration = 6 }]), "ResourceBusy");
            ExpectCode(() => Send(b, exact, endpoint), "OperationConflict");
            ExpectCode(() => Send(a, exact with { DeviceFencingToken = exact.DeviceFencingToken + 1 }, endpoint), "OperationConflict");
            ExpectCode(() => Send(a, exact with { DutFencingToken = exact.DutFencingToken + 1 }, endpoint), "OperationConflict");
            ExpectCode(() => Send(a, exact, endpoint with { DeviceGeneration = 6 }), "PreviewStale");
            ExpectCode(() => Send(a, exact, endpoint with { DutGeneration = 10 }), "PreviewStale");
            Require(effects == 0, "Stale or foreign submission entered the adapter.");
            Send(a, exact, endpoint);
            AssertSnapshot(coordinator, before);
            authority.BeginRootDrain(a);
            ExpectCode(() => Send(a, exact, endpoint), "ResourceBusy");
            Require(effects == 1 && ReadResourceRecord(coordinator).Claims.SequenceEqual(held),
                "Drain dispatched another device action or discarded the outstanding claim.");
            evidence["authorizedSubmissions"] = effects;

            void Send(RootOwnerBinding owner, DeviceSubmission submitted, DeviceClaimIdentity current) =>
                authority.SubmitDeviceCommand(owner, submitted, () => current, () => { effects++; });
        });

        Check("F06 device settlement retains incomplete batches and fences late submissions", evidence =>
        {
            var scope = NewDirectory(runDirectory, "device-settlement");
            var coordinator = NewDirectory(scope, "coordinator");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion);
            var a = authority.ClaimRoot(NewDirectory(scope, "root-a")).Binding;
            var b = authority.ClaimRoot(NewDirectory(scope, "root-b")).Binding;
            var first = new DeviceClaimIdentity("fixture-a", Guid.NewGuid().ToString("D"), 1, 2);
            var second = first with { DeviceIdentity = "fixture-b" };
            var operation = Guid.NewGuid().ToString("D");
            var competitor = Guid.NewGuid().ToString("D");
            var held = authority.HoldResources(a, operation, true, null, [first, second]);
            var device = held.Single(claim => claim.ResourceKind == "device" && claim.ResourceIdentity == first.DeviceIdentity);
            var dut = held.Single(claim => claim.ResourceKind == "dut");
            var candidate = new DeviceSubmission(operation, first, device.ClaimId, device.FencingToken, dut.ClaimId, dut.FencingToken);
            ExpectCode(() => authority.SettleDeviceBatch(a, operation, [candidate]), "RecoveryConflict");
            ExpectCode(() => authority.FenceDeviceBatch(b, operation), "OperationConflict");
            var frozen = authority.FenceDeviceBatch(a, operation);
            Require(frozen.Length == 2 && frozen.Contains(candidate), "The stop set lost the original endpoint bindings.");
            var before = Snapshot(coordinator);
            ExpectCode(() => authority.SubmitDeviceCommand(a, candidate, () => first,
                () => throw new InvalidOperationException("A fenced device command entered the adapter.")), "OperationConflict");
            ExpectCode(() => authority.SettleDeviceBatch(a, operation, [candidate]), "EvidenceIncomplete");
            ExpectCode(() => authority.SettleDeviceBatch(a, operation, [candidate, candidate]), "EvidenceIncomplete");
            ExpectCode(() => authority.SettleDeviceBatch(a, operation, [frozen[0], frozen[1] with { DutFencingToken = dut.FencingToken + 1 }]), "EvidenceIncomplete");
            ExpectCode(() => authority.HoldResources(b, competitor, false, null, [first with { DeviceGeneration = 2 }]), "ResourceBusy");
            AssertSnapshot(coordinator, before);
            Require(ReadResourceRecord(coordinator).Claims.Where(claim => claim.ResourceKind != "agent-slot").All(claim => claim.State == "unknown"),
                "Incomplete evidence cleared or reactivated a device claim.");
            authority.BeginRootDrain(a);
            authority.SettleDeviceBatch(a, operation, frozen.Reverse().ToArray());
            var released = authority.HoldResources(a, operation, true, null, [first, second]);
            Require(released.All(claim => claim.State == (claim.ResourceKind == "agent-slot" ? "held" : "released")),
                "Closure evidence released the slot or failed to release the device batch.");
            var next = authority.HoldResources(b, competitor, false, null, [first with { DeviceGeneration = 2 }]);
            var after = Snapshot(coordinator);
            authority.SettleDeviceBatch(a, operation, frozen);
            Require(authority.FenceDeviceBatch(a, operation).Length == 0,
                "Replaying an old fence asked the adapter to close a released endpoint.");
            AssertSnapshot(coordinator, after);
            Require(next.All(claim => claim.FencingToken > held[^1].FencingToken && claim.State == "held"),
                "The next owner inherited an old fence.");
            evidence["settledEndpoints"] = frozen.Length;
        });

        Check("F06 ownership two roots reserve one physical volume without allocating fixture bytes", evidence =>
        {
            var scope = NewDirectory(runDirectory, "shared-volume");
            var coordinator = NewDirectory(scope, "coordinator");
            var firstPath = NewDirectory(scope, "first-root");
            var secondPath = NewDirectory(scope, "second-root");
            using var lease = DirectoryLease.Open(firstPath);
            Require(Native.GetDiskFreeSpaceEx(lease.Path, out var available, out _, out var totalFree), "Could not read physical volume capacity.");
            var free = Math.Min(available, totalFree);
            Require(free >= 16UL * 1024 * 1024 && free < (ulong)VolumeReservation.MaximumBytes, "Fixture needs bounded observable capacity.");
            var size = (long)(free - free / 4); // each fits alone; two such reservations cannot fit
            var expires = DateTimeOffset.UtcNow.AddMinutes(2);
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion, new VolumeAdmissionPolicy(4096, 4096));
            var first = authority.ClaimRoot(firstPath);
            var operation = Guid.NewGuid().ToString("D");
            var held = authority.ReserveVolume(first.Binding, operation, firstPath, "fixture-build", 1, size, expires);
            var second = authority.ClaimRoot(secondPath);
            using var secondLease = DirectoryLease.Open(secondPath);
            Require(held.VolumeIdentity == lease.VolumeIdentity && held.VolumeIdentity == secondLease.VolumeIdentity && held.ConsumedBytes == 0,
                "Reservation did not identify the measured common volume.");
            var before = Snapshot(coordinator);
            Require(authority.ReserveVolume(first.Binding, operation, Path.Combine(firstPath, "."), "fixture-build", 1, size, expires) == held,
                "The original reservation was not returned after another root joined.");
            ExpectCode(() => authority.ReserveVolume(first.Binding, operation, firstPath, "fixture-build", 1, size - 1, expires),
                "StorageReservationConflict");
            ExpectCode(() => authority.ReserveVolume(second.Binding, operation, secondPath, "fixture-build", 1, size, expires),
                "StorageCapacityExceeded");
            var expired = held with { State = "unknown", ExpiresAt = DateTimeOffset.UnixEpoch };
            var policy = new VolumeAdmissionPolicy(4096, 4096);
            ExpectCode(() => policy.RequireCapacity(16_384, [expired with { MaxBytes = 8192 }], held.VolumeIdentity, 1), "StorageCapacityExceeded");
            policy.RequireCapacity(16_384, [expired with { MaxBytes = 8192, ConsumedBytes = 1 }], held.VolumeIdentity, 1);
            AssertSnapshot(coordinator, before);
            using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(coordinator, AuthorityFile)));
            var durable = record.RootElement.GetProperty("volumeReservations")[0].Deserialize<VolumeReservation>(Json);
            Require(durable == held, "The first reservation was not present with all fields in the published record.");
            authority.Dispose();
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            AssertSnapshot(coordinator, before);
            evidence["reservation"] = held;
            evidence["observedFreeBytes"] = free;
        });

        Check("F06 ownership root drain fences new holds and preserves other roots and original claims", evidence =>
        {
            var scope = NewDirectory(runDirectory, "drain-fence");
            var coordinator = NewDirectory(scope, "coordinator");
            var firstPath = NewDirectory(scope, "first-root");
            var secondPath = NewDirectory(scope, "second-root");
            using var authority = HostAuthority.Open(coordinator, registry, ProductVersion, new VolumeAdmissionPolicy(4096, 4096));
            var first = authority.ClaimRoot(firstPath);
            var second = authority.ClaimRoot(secondPath);
            var operation = Guid.NewGuid().ToString("D");
            var held = authority.HoldResources(first.Binding, operation, true, null).Single();
            var expires = DateTimeOffset.UtcNow.AddMinutes(1);
            var volume = authority.ReserveVolume(first.Binding, operation, firstPath, "fixture-build", 1, 4096, expires);
            var before = Snapshot(coordinator);
            ExpectCode(() => authority.BeginRootDrain(first.Binding with { OwnerEpoch = Guid.NewGuid().ToString("D") }), "OwnerEpochStale");
            var drain = authority.BeginRootDrain(first.Binding);
            var record = File.ReadAllBytes(Path.Combine(firstPath, OwnerFile));
            Require(drain.State == "draining" && JsonSerializer.Deserialize<OwnerDescriptor>(record, Json) == drain,
                "Drain was not persisted under the original owner identity.");
            ExpectCode(() => authority.HoldResources(first.Binding, Guid.NewGuid().ToString("D"), true, null), "ResourceBusy");
            ExpectCode(() => authority.ReserveVolume(first.Binding, Guid.NewGuid().ToString("D"), firstPath, "fixture-build", 1, 4096, expires), "ResourceBusy");
            Require(authority.HoldResources(first.Binding, operation, true, null).Single() == held, "Drain lost an existing claim.");
            Require(authority.ReserveVolume(first.Binding, operation, firstPath, "fixture-build", 1, 4096, expires) == volume,
                "Drain lost an existing reservation.");
            Require(authority.BeginRootDrain(first.Binding) == drain, "Repeat drain changed the owner identity.");
            AssertSnapshot(coordinator, before);
            var other = authority.HoldResources(second.Binding, operation, true, null).Single();
            Require(other.RootId == second.Binding.RootId && other.ClaimId != held.ClaimId, "Drain blocked or redirected another root's claim.");
            authority.Dispose();
            ExpectCode(() => { using var reopened = HostAuthority.Open(coordinator, registry, ProductVersion); }, "OwnerRecoveryRequired");
            Require(File.ReadAllBytes(Path.Combine(firstPath, OwnerFile)).AsSpan().SequenceEqual(record), "Refused recovery erased the drain fence.");
            evidence["drainedOwner"] = drain;
            evidence["otherClaim"] = other;
        });

        return checks;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            Console.Error.WriteLine("START " + name);
            var evidence = new Dictionary<string, object?> { ["executionEffects"] = 0, ["scope"] = "isolated-ownership-foundation" };
            try
            {
                action(evidence);
                checks.Add(new(name, true, null, evidence));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                checks.Add(new(name, false, error.GetType().Name + ": " + error.Message, evidence));
            }
            Console.Error.WriteLine($"END {name} (passed={checks[^1].Passed})");
        }
    }

    internal static int RunChild(string[] args)
    {
        string? control = null;
        try
        {
            Require(args.Length == 6 && args[0] is "race" or "crash" or "claim-intent" or "empty-exit" or "root-intent",
                "Invalid ownership child arguments.");
            var scratch = ValidateScratch(args[1]);
            var registry = ContractRegistry.Load(args[2]);
            control = ValidateChildDirectory(scratch, args[3]);
            var coordinator = ValidateChildDirectory(scratch, args[4]);
            var process = NativeIdentity.Current();
            if (args[0] == "race")
            {
                WriteJson(Path.Combine(control, "ready.json"), process);
                WaitUntil(() => File.Exists(Path.Combine(control, "go")), "Race was not released.");
            }
            HostAuthority authority;
            try { authority = HostAuthority.Open(coordinator, registry, ProductVersion); }
            catch (ContractError error)
            {
                WriteJson(Path.Combine(control, "outcome.json"), new ChildOutcome(false, process, null, null, null, false, error.Code));
                return 0;
            }
            using (authority)
            {
                if (args[0] == "root-intent")
                {
                    authority.ClaimRoot(ValidateChildDirectory(scratch, args[5]), null, () =>
                    {
                        WriteJson(Path.Combine(control, "outcome.json"), new ChildOutcome(true, process, authority.Descriptor, null, null,
                            authority.ExecutionAvailable, null));
                        WaitUntil(() => File.Exists(Path.Combine(control, "release")), "Parent did not release the root-intent checkpoint.");
                        Environment.Exit(77);
                    });
                    throw new InvalidOperationException("The root-intent checkpoint did not terminate the child.");
                }
                if (args[0] == "claim-intent")
                {
                    authority.ClaimRoot(ValidateChildDirectory(scratch, args[5]), binding =>
                    {
                        WriteJson(Path.Combine(control, "outcome.json"), new ChildOutcome(true, process, authority.Descriptor, null, binding,
                            authority.ExecutionAvailable, null));
                        WaitUntil(() => File.Exists(Path.Combine(control, "release")), "Parent did not release the persisted-claim checkpoint.");
                        Environment.Exit(77);
                    });
                    throw new InvalidOperationException("The persisted-claim checkpoint did not terminate the child.");
                }
                RootOwner? owner = args[0] == "crash" ? authority.ClaimRoot(ValidateChildDirectory(scratch, args[5])) : null;
                WriteJson(Path.Combine(control, "outcome.json"), new ChildOutcome(true, process, authority.Descriptor, owner?.Descriptor, owner?.Binding,
                    authority.ExecutionAvailable, null));
                WaitUntil(() => File.Exists(Path.Combine(control, "release")), "Parent did not release the ownership child.");
                if (args[0] == "crash") Environment.Exit(77);
                if (args[0] == "empty-exit")
                {
                    authority.Dispose();
                    File.WriteAllText(Path.Combine(control, "unlocked"), "unlocked");
                    WaitUntil(() => File.Exists(Path.Combine(control, "exit")), "Parent did not release the empty coordinator process.");
                    Environment.Exit(77);
                }
            }
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (control is not null) WriteJson(Path.Combine(control, "failure.json"), new { error = error.GetType().Name + ": " + error.Message });
            return 1;
        }
    }

    private static string ValidateScratch(string path)
    {
        Require(Path.IsPathFullyQualified(path) && Directory.Exists(path), "Scratch must be an existing absolute directory.");
        var temporary = PhysicalDirectory.Resolve(Path.GetTempPath()).Path.TrimEnd(Path.DirectorySeparatorChar);
        var physical = PhysicalDirectory.Resolve(path).Path.TrimEnd(Path.DirectorySeparatorChar);
        Require(physical.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Scratch must be inside TEMP.");
        var relative = Path.GetRelativePath(temporary, physical).Split(Path.DirectorySeparatorChar)[0];
        Require(relative.StartsWith("AgentLauncher-tests-", StringComparison.Ordinal), "Scratch is outside the isolated test parent.");
        for (var ancestor = new DirectoryInfo(path); ancestor is not null; ancestor = ancestor.Parent)
        {
            Require((ancestor.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch ancestors cannot be reparse points.");
            if (string.Equals(ancestor.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary, StringComparison.OrdinalIgnoreCase)) break;
        }
        return physical;
    }

    private static string ValidateChildDirectory(string scratch, string path)
    {
        var physical = ValidateScratch(path);
        Require(physical.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Child directory escapes its scratch boundary.");
        return physical;
    }

    private static string NewDirectory(string parent, string prefix)
    {
        var path = Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] Edit(byte[] original, string name, JsonNode? value)
    {
        var document = JsonNode.Parse(original)!.AsObject();
        document[name] = value;
        return Encoding.UTF8.GetBytes(document.ToJsonString(Json));
    }

    private static (RootOwnerBinding[] Roots, SharedResourceClaim[] Claims) ReadResourceRecord(string directory)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, AuthorityFile)));
        var roots = document.RootElement.GetProperty("roots").EnumerateArray()
            .Select(value => JsonSerializer.Deserialize<RootOwnerBinding>(value.GetRawText(), Json)!)
            .ToArray();
        var claims = document.RootElement.GetProperty("resourceClaims").EnumerateArray()
            .Select(value => JsonSerializer.Deserialize<SharedResourceClaim>(value.GetRawText(), Json)!)
            .ToArray();
        return (roots, claims);
    }

    private static bool SameClaim(SharedResourceClaim left, SharedResourceClaim right) => left == right;

    private static Dictionary<string, string> Snapshot(string directory) => Directory.GetFiles(directory)
        .Where(path => !path.EndsWith(".lock", StringComparison.Ordinal))
        .ToDictionary(path => Path.GetFileName(path), HashFile, StringComparer.Ordinal);

    private static void AssertSnapshot(string directory, Dictionary<string, string> expected)
    {
        var actual = Snapshot(directory);
        Require(actual.Count == expected.Count && expected.All(item => actual.TryGetValue(item.Key, out var hash) && hash == item.Value),
            "Refusal or disposal rewrote, removed, or added durable metadata.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder imagePath, ref uint size);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void WriteJson<T>(string path, T value)
    {
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value, Json));
        File.Move(path + ".tmp", path);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectCode(Action action, string expected)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == expected) { return; }
        throw new InvalidOperationException("Expected refusal " + expected + ".");
    }

    private static void ExpectRefusal(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return; }
        throw new InvalidOperationException("Expected the unsafe operation to refuse.");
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

    private sealed record ChildOutcome(bool Acquired, ProcessEvidence Process, HostAuthorityDescriptor? Authority,
        OwnerDescriptor? Owner, RootOwnerBinding? Binding, bool ExecutionAvailable, string? ErrorCode);

    private sealed class ChildProcess : IDisposable
    {
        private readonly Job job;
        private readonly HostedProcess child;
        private readonly Process process;
        private readonly string control;

        public ChildProcess(string scratch, string schemas, string mode, string control, string coordinator, string root)
        {
            this.control = control;
            job = new Job(@"Local\ChipDeck-tests-ownership-" + Guid.NewGuid().ToString("N"));
            try
            {
                Require(job.CreatedNew, "Fixture Job already existed.");
                var size = Marshal.SizeOf<Native.ExtendedLimits>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Native.Check(Native.QueryInformationJobObject(job.Handle, 9, buffer, (uint)size, IntPtr.Zero));
                    var limits = Marshal.PtrToStructure<Native.ExtendedLimits>(buffer);
                    limits.Basic.Flags |= 0x2000;
                    Marshal.StructureToPtr(limits, buffer, false);
                    Native.Check(Native.SetInformationJobObject(job.Handle, 9, buffer, (uint)size));
                }
                finally { Marshal.FreeHGlobal(buffer); }
                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Current executable is unavailable.");
                var command = new CommandSpec(executable,
                    [typeof(OwnershipChecks).Assembly.Location, "--ownership-child", mode, scratch, schemas, control, coordinator, root], "exe");
                child = HostedProcess.Prepare(command, control, [job], HashFile(executable));
                try
                {
                    process = Process.GetProcessById(child.ProcessId);
                    _ = process.Handle;
                    Require(process.StartTime.ToUniversalTime().ToFileTimeUtc() == child.CreationTime, "Child process identity changed before Resume.");
                    child.Resume();
                }
                catch { child.Dispose(); throw; }
            }
            catch { job.Dispose(); throw; }
        }

        public void WaitFile(string name)
        {
            var path = Path.Combine(control, name);
            WaitUntil(() => File.Exists(path) || process.HasExited, "Ownership child did not publish " + name + ".");
            if (!File.Exists(path))
            {
                var failure = Path.Combine(control, "failure.json");
                throw new InvalidOperationException(File.Exists(failure) ? File.ReadAllText(failure) : "Ownership child exited without " + name + ".");
            }
        }

        public ChildOutcome Outcome()
        {
            WaitFile("outcome.json");
            var outcome = JsonSerializer.Deserialize<ChildOutcome>(File.ReadAllBytes(Path.Combine(control, "outcome.json")), Json)!;
            var members = job.Members();
            var trustedConsolePath = Path.Combine(Environment.SystemDirectory, "conhost.exe");
            var trustedConsoleDigest = HashFile(trustedConsolePath);
            var memberEvidence = members.Select(ReadIdentity).ToArray();
            var observed = new Dictionary<string, object?>
            {
                ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["expectedPid"] = child.ProcessId,
                ["expectedCreationFileTime"] = child.CreationTime.ToString(CultureInfo.InvariantCulture),
                ["outcomeAcquired"] = outcome.Acquired,
                ["outcomeProcess"] = outcome.Process,
                ["jobMembers"] = members,
                ["jobMemberEvidence"] = memberEvidence,
                ["childCurrentIdentity"] = ReadIdentity(child.ProcessId),
                ["trustedConsolePath"] = trustedConsolePath,
                ["trustedConsoleSha256"] = trustedConsoleDigest,
            };
            try
            {
                observed["heldProcessHasExited"] = process.HasExited;
                observed["heldProcessCreationFileTime"] = process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
                if (process.HasExited) observed["heldProcessExitCode"] = process.ExitCode;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                observed["heldProcessInspectionError"] = error.GetType().Name + ": " + error.Message;
            }
            WriteJson(Path.Combine(control, "outcome-job-diagnostics.json"), observed);
            Require(outcome.Process.Identity.Pid == child.ProcessId && outcome.Process.CreationFileTime == child.CreationTime.ToString(CultureInfo.InvariantCulture),
                "Child outcome does not match its actual process identity.");
            Require(!outcome.Acquired || (members.Contains(child.ProcessId) && memberEvidence.All(item => item["verified"] is true)),
                "Ownership child has a missing original process or an unverified workload descendant.");
            return outcome;

            Dictionary<string, object?> ReadIdentity(int pid)
            {
                var identity = new Dictionary<string, object?> { ["pid"] = pid, ["verified"] = false };
                try
                {
                    using var member = Process.GetProcessById(pid);
                    _ = member.Handle;
                    var createdAt = member.StartTime.ToUniversalTime().ToFileTimeUtc();
                    identity["hasExited"] = member.HasExited;
                    identity["creationFileTime"] = createdAt.ToString(CultureInfo.InvariantCulture);
                    identity["processName"] = member.ProcessName;
                    var imagePath = new StringBuilder(32768);
                    var size = (uint)imagePath.Capacity;
                    Native.Check(QueryFullProcessImageName(member.Handle, 0, imagePath, ref size));
                    var actualPath = imagePath.ToString();
                    identity["actualImagePath"] = actualPath;
                    Native.Check(Native.IsProcessInJob(member.Handle, job.Handle, out var inJob));
                    identity["actualJobMember"] = inJob;
                    Require(inJob && !member.HasExited, "Observed Job member exited or changed Job membership during verification.");
                    if (pid == child.ProcessId)
                    {
                        Require(createdAt == child.CreationTime, "The original child PID has another creation identity.");
                        identity["kind"] = "original-child";
                    }
                    else
                    {
                        Require(string.Equals(Path.GetFullPath(actualPath), trustedConsolePath, StringComparison.OrdinalIgnoreCase),
                            "Additional Job member is not the exact system conhost image.");
                        var actualDigest = HashFile(actualPath);
                        identity["actualExecutableSha256"] = actualDigest;
                        Require(actualDigest == trustedConsoleDigest && createdAt >= child.CreationTime,
                            "Console helper digest or creation time does not match the trusted system helper.");
                        identity["kind"] = "verified-system-console-helper";
                    }
                    Require(!member.HasExited && member.StartTime.ToUniversalTime().ToFileTimeUtc() == createdAt,
                        "Job member identity changed while its image was verified.");
                    identity["verified"] = true;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    identity["inspectionError"] = error.GetType().Name + ": " + error.Message;
                }
                return identity;
            }
        }

        public void RequireExit(int code)
        {
            Require(process.WaitForExit((int)Deadline.TotalMilliseconds), "Ownership child did not exit within its deadline.");
            Require(process.ExitCode == code, "Ownership child exited with an unexpected status.");
        }

        public void RequireDrained() => WaitUntil(() => job.Members().Length == 0, "Fixture Job did not drain.");

        public void Dispose()
        {
            try
            {
                if (job.Members().Length != 0) Native.Check(Native.TerminateJobObject(job.Handle, 1));
                RequireDrained();
            }
            finally
            {
                process.Dispose();
                child.Dispose();
                job.Dispose();
            }
        }
    }
}
