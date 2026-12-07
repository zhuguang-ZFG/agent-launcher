using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorPayloadInspectionChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, "coordinator-payload-" + Guid.NewGuid().ToString("N"))).FullName;
        var results = new List<OwnershipCheckResult>();
        Check("F06 payload observation reports missing payload as incomplete", evidence =>
        {
            var observed = CoordinatorPayloadInspection.InspectAt(Path.Combine(root, "missing"));
            Require(observed.State == "EvidenceIncomplete" && observed.PayloadDigest is null, "Missing payload became a successful empty plan.");
            evidence["observation"] = observed;
        });
        Check("F06 payload observation inspects an explicitly synthetic self-contained closure", evidence =>
        {
            var directory = CreateSyntheticPayload(root, "complete");
            var before = Snapshot(directory);
            var observed = CoordinatorPayloadInspection.InspectAt(directory);
            Require(observed.State == "Observed" && observed.TrustKind == "admin-reviewed-digest", "Synthetic closure was not statically observed.");
            Require(observed.PayloadDigest?.Length == 64 && observed.ManifestDigest?.Length == 64, "Manifest digests are missing.");
            Require(observed.Detail.Contains("does not prove", StringComparison.Ordinal), "Observation overclaimed runtime execution evidence.");
            Require(before == Snapshot(directory), "Inspection changed the synthetic fixture.");
            evidence["syntheticFixture"] = true;
            evidence["observation"] = observed;
        });
        Check("F06 payload observation rejects manifest traversal and Windows path collisions", evidence =>
        {
            var traversal = CreateSyntheticPayload(root, "traversal");
            RewriteManifest(traversal, mutate: files => files.Add(new("../escape.bin", 1, new string('0', 64))));
            var pathResult = CoordinatorPayloadInspection.InspectAt(traversal);
            Require(pathResult.State == "Rejected" && pathResult.Error == "UnsafePath", "Traversal path was accepted.");

            var collision = CreateSyntheticPayload(root, "collision");
            RewriteManifest(collision, mutate: files => files.Add(new("AGENTLAUNCHER.HOST.EXE", PeImage().LongLength, Hash(PeImage()))));
            var collisionResult = CoordinatorPayloadInspection.InspectAt(collision);
            Require(collisionResult.State == "Rejected" && collisionResult.Error == "PathCollision", "Case-insensitive path collision was accepted.");
            evidence["traversal"] = pathResult.Error;
            evidence["collision"] = collisionResult.Error;
        });
        Check("F06 payload observation rejects unlisted files and altered manifest hashes", evidence =>
        {
            var unlisted = CreateSyntheticPayload(root, "unlisted");
            File.WriteAllText(Path.Combine(unlisted, "extra.txt"), "synthetic extra");
            var unlistedResult = CoordinatorPayloadInspection.InspectAt(unlisted);
            Require(unlistedResult.State == "Rejected" && unlistedResult.Error == "UnlistedFile", "Unlisted file was accepted.");

            var altered = CreateSyntheticPayload(root, "altered");
            File.AppendAllText(Path.Combine(altered, "coreclr.dll"), "tamper");
            var alteredResult = CoordinatorPayloadInspection.InspectAt(altered);
            Require(alteredResult.State == "Rejected" && alteredResult.Error == "FileDigestMismatch", "Changed runtime file bytes were accepted.");
            evidence["unlisted"] = unlistedResult.Error;
            evidence["altered"] = alteredResult.Error;
        });
        Check("F06 payload observation rejects nested required runtime components", evidence =>
        {
            var directory = CreateSyntheticPayload(root, "nested-runtime");
            var nested = Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName;
            File.Move(Path.Combine(directory, "coreclr.dll"), Path.Combine(nested, "coreclr.dll"));
            RewriteManifest(directory);
            var observed = CoordinatorPayloadInspection.InspectAt(directory);
            Require(observed.State == "EvidenceIncomplete" && observed.Error == "RuntimeClosureIncomplete",
                "A nested file with a required basename satisfied the fixed root runtime closure.");
            evidence["observation"] = observed;
        });
        Check("F06 payload observation rejects truncated and malformed AMD64 PE images", evidence =>
        {
            var truncated = CreateSyntheticPayload(root, "truncated-pe");
            File.WriteAllBytes(Path.Combine(truncated, "hostfxr.dll"), PeImage()[..70]);
            RewriteManifest(truncated);
            var truncatedResult = CoordinatorPayloadInspection.InspectAt(truncated);
            Require(truncatedResult.State == "Rejected" && truncatedResult.Error == "InvalidPe", "Truncated PE headers were accepted.");

            var invalid = CreateSyntheticPayload(root, "invalid-pe");
            var image = PeImage();
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x98, 2), 0x10b);
            File.WriteAllBytes(Path.Combine(invalid, "hostfxr.dll"), image);
            RewriteManifest(invalid);
            var invalidResult = CoordinatorPayloadInspection.InspectAt(invalid);
            Require(invalidResult.State == "Rejected" && invalidResult.Error == "InvalidPe", "Invalid PE optional header was accepted.");
            evidence["truncated"] = truncatedResult.Error;
            evidence["invalidOptionalHeader"] = invalidResult.Error;
        });
        Check("F06 payload observation closes win-x64 runtimeTargets asset paths", evidence =>
        {
            var valid = CreateSyntheticPayload(root, "runtime-target-valid");
            var validResult = CoordinatorPayloadInspection.InspectAt(valid);
            Require(validResult.State == "Observed", "A listed win-x64 runtimeTargets asset did not close the static payload.");

            var missing = CreateSyntheticPayload(root, "runtime-target-missing");
            var depsPath = Path.Combine(missing, "AgentLauncher.Host.deps.json");
            var deps = File.ReadAllText(depsPath).Replace("runtime-target.dll", "missing-runtime-target.dll", StringComparison.Ordinal);
            File.WriteAllText(depsPath, deps, new UTF8Encoding(false));
            RewriteManifest(missing);
            var missingResult = CoordinatorPayloadInspection.InspectAt(missing);
            Require(missingResult.State == "EvidenceIncomplete" && missingResult.Error == "DepsClosureIncomplete",
                "An absent win-x64 runtimeTargets asset did not block the payload closure.");
            evidence["valid"] = validResult.State;
            evidence["missing"] = missingResult.Error;
        });
        Check("F06 payload observation keeps raw and canonical manifest digests distinct", evidence =>
        {
            var directory = CreateSyntheticPayload(root, "digest");
            var raw = File.ReadAllBytes(Path.Combine(directory, "payload-manifest.json"));
            var observed = CoordinatorPayloadInspection.InspectAt(directory);
            var rawDigest = Convert.ToHexStringLower(SHA256.HashData(raw));
            Require(observed.ManifestDigest == rawDigest && observed.PayloadDigest != observed.ManifestDigest,
                "Raw manifest preimage digest and canonical payload digest were conflated.");
            evidence["rawDigest"] = observed.ManifestDigest;
            evidence["payloadDigest"] = observed.PayloadDigest;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> check)
        {
            var evidence = new Dictionary<string, object?>();
            try { check(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static string CreateSyntheticPayload(string root, string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["AgentLauncher.Host.exe"] = PeImage(),
            ["AgentLauncher.Host.dll"] = PeImage(),
            ["hostfxr.dll"] = PeImage(),
            ["hostpolicy.dll"] = PeImage(),
            ["coreclr.dll"] = PeImage(),
            ["System.Private.CoreLib.dll"] = PeImage(),
            ["clrjit.dll"] = PeImage(),
            ["runtimes/win-x64/native/runtime-target.dll"] = PeImage(),
            ["AgentLauncher.Host.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{\"runtimeOptions\":{\"tfm\":\"net10.0\",\"configProperties\":{}}}"),
            ["AgentLauncher.Host.deps.json"] = Encoding.UTF8.GetBytes("{\"runtimeTarget\":{\"name\":\".NETCoreApp,Version=v10.0/win-x64\"},\"targets\":{\".NETCoreApp,Version=v10.0/win-x64\":{\"Host/1.0\":{\"runtime\":{\"AgentLauncher.Host.dll\":{}},\"runtimeTargets\":{\"runtimes/win-x64/native/runtime-target.dll\":{\"rid\":\"win-x64\",\"assetType\":\"native\"}}}}}}"),
        };
        foreach (var (path, bytes) in files)
        {
            var target = Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
        WriteManifest(directory, files);
        return directory;
    }

    private static void RewriteManifest(string directory, Action<List<ManifestEntry>>? mutate = null)
    {
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetFileName(path).Equals("payload-manifest.json", StringComparison.Ordinal))
            .ToDictionary(path => Path.GetRelativePath(directory, path).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);
        var entries = files.Select(pair => new ManifestEntry(pair.Key, pair.Value.LongLength, Hash(pair.Value))).ToList();
        mutate?.Invoke(entries);
        WriteManifest(directory, files, entries);
    }

    private static void WriteManifest(string directory, Dictionary<string, byte[]> files, List<ManifestEntry>? entries = null)
    {
        entries ??= files.Select(pair => new ManifestEntry(pair.Key, pair.Value.LongLength, Hash(pair.Value))).ToList();
        var manifest = new
        {
            schemaVersion = 1,
            runtimeIdentifier = "win-x64",
            selfContained = true,
            entryPoint = "AgentLauncher.Host.exe",
            trustKind = "admin-reviewed-digest",
            runtimeVersion = "10.0.15",
            protocolVersion = 1,
            resourceNamespaceVersion = 1,
            files = entries,
        };
        File.WriteAllText(Path.Combine(directory, "payload-manifest.json"), JsonSerializer.Serialize(manifest), new UTF8Encoding(false));
    }

    private static byte[] PeImage()
    {
        var bytes = new byte[0x400];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3c, 4), 0x80);
        bytes[0x80] = (byte)'P'; bytes[0x81] = (byte)'E';
        var coff = 0x84;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff, 2), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 16, 2), 0xF0);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(coff + 18, 2), 0x0022);
        var optional = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(optional, 2), 0x20b);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 16, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 36, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 56, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 60, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(optional + 108, 4), 16);
        var section = optional + 0xF0;
        Encoding.ASCII.GetBytes(".text").CopyTo(bytes, section);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 8, 4), 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 12, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 16, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 20, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(section + 36, 4), 0x60000020);
        return bytes;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Snapshot(string root) => string.Join("\n", Directory.EnumerateFiles(root).Order(StringComparer.Ordinal)
        .Select(path => Path.GetFileName(path) + "|" + Hash(File.ReadAllBytes(path))));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed record ManifestEntry(string path, long length, string sha256);
}
