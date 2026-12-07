using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class ProvisioningPayloadStagerChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, "payload-staging-" + Guid.NewGuid().ToString("N"))).FullName;
        using var current = WindowsIdentity.GetCurrent();
        var owner = current.User ?? throw new InvalidOperationException("A fixture owner is required.");
        var service = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        var results = new List<OwnershipCheckResult>();

        Check("F06 payload staging policy grants the service no payload mutation rights", evidence =>
        {
            var descriptor = ProvisioningStoreCreator.BuildPayloadDirectoryDescriptor(service);
            ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptor(descriptor, service);
            var allowed = descriptor.DiscretionaryAcl!.Cast<GenericAce>().OfType<CommonAce>().ToArray();
            Require(allowed.Length == 3 && allowed.Count(ace => ace.SecurityIdentifier == service) == 1, "The payload policy has unexpected principals.");
            Require(allowed.Where(ace => ace.SecurityIdentifier == service).All(ace =>
                (unchecked((uint)ace.AccessMask) & 0x500D0156) == 0), "The service can mutate a payload object.");
            var changed = new RawSecurityDescriptor(descriptor.GetSddlForm(AccessControlSections.All));
            changed.DiscretionaryAcl!.InsertAce(changed.DiscretionaryAcl.Count,
                new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x2, service, false, null));
            Refuse(() => ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptor(changed, service));
            evidence["productionDescriptor"] = descriptor.GetSddlForm(AccessControlSections.All);
            evidence["actualAdministratorOwnerVerified"] = false;
        });

        Check("F06 payload staging copies exact synthetic closure and returns operation-bound physical receipt", evidence =>
        {
            var source = CreateSyntheticPayload(root, "normal-source");
            var target = NewDirectory(root, "normal-store");
            var provisioningId = Guid.NewGuid().ToString("D");
            var operationId = Guid.NewGuid().ToString("D");
            var planDigest = Hash("synthetic plan"u8.ToArray());
            var observed = CoordinatorPayloadInspection.InspectAt(source);
            var receipt = ProvisioningPayloadStager.StageForTest(source, target, provisioningId, operationId, planDigest, owner);
            var staged = CoordinatorPayloadInspection.InspectAt(Path.Combine(target, "bin", observed.PayloadDigest!));
            Require(receipt.ProvisioningId == provisioningId && receipt.OperationId == operationId && receipt.PlanDigest == planDigest &&
                receipt.PayloadDigest == observed.PayloadDigest && receipt.RawManifestDigest == observed.ManifestDigest &&
                receipt.CanonicalManifestDigest == observed.PayloadDigest && receipt.FileCount == observed.FileCount && receipt.TotalBytes == observed.TotalBytes,
                "The stage receipt does not bind the exact original operation and content.");
            Require(staged.State == "Observed" && staged.PayloadDigest == observed.PayloadDigest && staged.ManifestDigest == observed.ManifestDigest &&
                IsDigest(receipt.ClosureDigest) && receipt.TargetDirectoryIdentity != receipt.BinDirectoryIdentity && receipt.ManifestFileIdentity.Length > 0,
                "Staged bytes, receipt closure, or physical identities are invalid.");
            evidence["receipt"] = receipt;
            evidence["productionTrust"] = false;
        });

        Check("F06 payload staging collision preserves existing bin bytes and ACL", evidence =>
        {
            var source = CreateSyntheticPayload(root, "collision-source");
            var target = NewDirectory(root, "collision-store");
            var bin = Directory.CreateDirectory(Path.Combine(target, "bin")).FullName;
            File.WriteAllText(Path.Combine(bin, "sentinel.bin"), "keep-existing");
            var before = Snapshot(target);
            Refuse(() => Stage(source, target, owner));
            Require(Snapshot(target) == before, "An existing bin was replaced, overwritten, or re-ACLed.");
            evidence["existingTargetChanged"] = false;
        });

        Check("F06 retained payload stage proof pins bytes until disposal and cannot claim native fixture trust", evidence =>
        {
            var source = CreateSyntheticPayload(root, "proof-source");
            var target = NewDirectory(root, "proof-store");
            var proof = ProvisioningPayloadStageProof.CreateForTest(source, target, Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), Hash("proof-plan"u8.ToArray()), owner);
            var targetExe = Path.Combine(target, "bin", proof.Receipt.PayloadDigest, "AgentLauncher.Host.exe");
            Require(!proof.IsNative && typeof(ProvisioningPayloadStageProof).IsSealed &&
                typeof(ProvisioningPayloadStageProof).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    .All(constructor => constructor.IsPrivate), "The fixture proof can claim native trust or has an injectable constructor.");
            proof.VerifyStillValid();
            var writeBlocked = false;
            try { File.WriteAllText(targetExe, "must not write"); } catch (IOException) { writeBlocked = true; }
            Require(writeBlocked, "The retained proof did not pin staged image bytes.");
            var mutableDll = Path.Combine(target, "bin", proof.Receipt.PayloadDigest, "AgentLauncher.Host.dll");
            var drift = new FileInfo(mutableDll).GetAccessControl();
            drift.AddAccessRule(new FileSystemAccessRule(service, (FileSystemRights)0x2, AccessControlType.Allow));
            new FileInfo(mutableDll).SetAccessControl(drift);
            Refuse(proof.VerifyStillValid);
            proof.Dispose();
            evidence["fixtureProofNative"] = false;
            evidence["targetWriteBlocked"] = writeBlocked;
            evidence["nonManifestAclDriftRejected"] = true;
        });

        Check("F06 payload staging interrupted copy retains original target and never publishes manifest", evidence =>
        {
            var source = CreateSyntheticPayload(root, "interrupt-source");
            var target = NewDirectory(root, "interrupt-store");
            var observed = CoordinatorPayloadInspection.InspectAt(source);
            var callbackReached = false;
            Refuse(() => ProvisioningPayloadStager.StageForTest(source, target, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                Hash("interrupt-plan"u8.ToArray()), owner, afterFileCopied: _ =>
                {
                    callbackReached = true;
                    throw new IOException("synthetic interrupted copy");
                }));
            var payload = Path.Combine(target, "bin", observed.PayloadDigest!);
            Require(callbackReached && Directory.Exists(payload) && Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).Any() &&
                !File.Exists(Path.Combine(payload, "payload-manifest.json")), "The interrupted stage was deleted or published as complete.");
            evidence["partialTargetRetained"] = true;
        });

        Check("F06 payload staging pins source handles and refuses source closure mutation", evidence =>
        {
            var source = CreateSyntheticPayload(root, "source-mutation");
            var target = NewDirectory(root, "source-mutation-store");
            var sourceExe = Path.Combine(source, "AgentLauncher.Host.exe");
            var digest = Hash(File.ReadAllBytes(sourceExe));
            var mutationBlocked = false;
            var callbackReached = false;
            Refuse(() => ProvisioningPayloadStager.StageForTest(source, target, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                Hash("source-mutation-plan"u8.ToArray()), owner, afterSourcePinned: () =>
                {
                    callbackReached = true;
                    try { File.WriteAllText(sourceExe, "tamper"); } catch (IOException) { mutationBlocked = true; }
                    File.WriteAllText(Path.Combine(source, "unlisted.bin"), "new-file");
                }));
            Require(callbackReached && mutationBlocked && Hash(File.ReadAllBytes(sourceExe)) == digest, "The retained source handle did not prevent rewriting the original source image.");
            Require(!Directory.EnumerateFiles(target, "payload-manifest.json", SearchOption.AllDirectories).Any(), "A changed source closure published a complete payload.");
            evidence["sourceWriteBlockedByHandle"] = mutationBlocked;
        });

        Check("F06 payload staging rejects unsafe manifest paths altered hashes and unlisted source files", evidence =>
        {
            foreach (var kind in new[] { "hash", "unlisted", "traversal" })
            {
                var source = CreateSyntheticPayload(root, "invalid-" + kind);
                var target = NewDirectory(root, "invalid-store-" + kind);
                if (kind == "hash") File.AppendAllText(Path.Combine(source, "AgentLauncher.Host.dll"), "changed");
                else if (kind == "unlisted") File.WriteAllText(Path.Combine(source, "unexpected.bin"), "unexpected");
                else
                {
                    var manifest = File.ReadAllText(Path.Combine(source, "payload-manifest.json"));
                    File.WriteAllText(Path.Combine(source, "payload-manifest.json"), manifest.Replace("AgentLauncher.Host.exe", "../escape.exe", StringComparison.Ordinal));
                }
                Refuse(() => Stage(source, target, owner));
                Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Invalid source bytes created staging artifacts before validation.");
            }
            evidence["refused"] = new[] { "hash", "unlisted", "traversal" };
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> test)
        {
            var evidence = new Dictionary<string, object?> { ["syntheticSoftwareEvidence"] = true };
            try { test(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static ProvisioningPayloadStageReceipt Stage(string source, string target, SecurityIdentifier owner) =>
        ProvisioningPayloadStager.StageForTest(source, target, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Hash("plan"u8.ToArray()), owner);
    private static string NewDirectory(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static void Refuse(Action action) { try { action(); } catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return; } throw new InvalidOperationException("Unsafe stage did not refuse with recovery-required."); }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsDigest(string value) => value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static string Snapshot(string path) => string.Join("|", Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file =>
        Path.GetRelativePath(path, file) + ":" + Hash(File.ReadAllBytes(file)) + ":" + new FileInfo(file).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All)));

    internal static string CreateSyntheticPayload(string root, string name)
    {
        var directory = NewDirectory(root, name);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["AgentLauncher.Host.exe"] = PeImage(), ["AgentLauncher.Host.dll"] = PeImage(),
            ["hostfxr.dll"] = PeImage(), ["hostpolicy.dll"] = PeImage(), ["coreclr.dll"] = PeImage(),
            ["System.Private.CoreLib.dll"] = PeImage(), ["clrjit.dll"] = PeImage(),
            ["AgentLauncher.Host.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{\"runtimeOptions\":{\"tfm\":\"net10.0\",\"configProperties\":{}}}"),
            ["AgentLauncher.Host.deps.json"] = Encoding.UTF8.GetBytes("{\"runtimeTarget\":{\"name\":\".NETCoreApp,Version=v10.0/win-x64\"},\"targets\":{\".NETCoreApp,Version=v10.0/win-x64\":{\"Host/1.0\":{\"runtime\":{\"AgentLauncher.Host.dll\":{}}}}}}"),
        };
        foreach (var pair in files) File.WriteAllBytes(Path.Combine(directory, pair.Key), pair.Value);
        File.WriteAllText(Path.Combine(directory, "payload-manifest.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, runtimeIdentifier = "win-x64", selfContained = true, entryPoint = "AgentLauncher.Host.exe",
            trustKind = "admin-reviewed-digest", runtimeVersion = "10.0.15", protocolVersion = 1, resourceNamespaceVersion = 1,
            files = files.Select(pair => new { path = pair.Key, length = pair.Value.LongLength, sha256 = Hash(pair.Value) }).ToArray(),
        }), new UTF8Encoding(false));
        return directory;
    }

    private static byte[] PeImage()
    {
        var bytes = new byte[0x400];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z'; BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3c, 4), 0x80);
        bytes[0x80] = (byte)'P'; bytes[0x81] = (byte)'E'; var coff = 0x84;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff, 2), 0x8664); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 16, 2), 0xF0); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 18, 2), 0x22);
        var optional = coff + 20; BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(optional, 2), 0x20b);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 16, 4), 0x1000); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 36, 4), 0x200); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 56, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 60, 4), 0x200); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 108, 4), 16);
        var section = optional + 0xF0; Encoding.ASCII.GetBytes(".text").CopyTo(bytes, section);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 8, 4), 0x100); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 12, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 16, 4), 0x200); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 20, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 36, 4), 0x60000020);
        return bytes;
    }
}
