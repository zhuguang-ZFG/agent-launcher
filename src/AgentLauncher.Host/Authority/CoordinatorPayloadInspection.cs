using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record PayloadObservation(string State, string? PayloadDigest, string? ManifestDigest,
    string PayloadDirectory, string ManifestPath, string TrustKind, int FileCount, long TotalBytes,
    string? Error, string Detail, int ProtocolVersion = 0, int ResourceNamespaceVersion = 0);

internal static class CoordinatorPayloadInspection
{
    private const string ManifestName = "payload-manifest.json";
    private const string Trust = "admin-reviewed-digest";
    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxFiles = 5000;
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const long MaxTotalBytes = 1024L * 1024 * 1024;

    internal static PayloadObservation Observe() => InspectAt(Path.Combine(AppContext.BaseDirectory, "coordinator-payload"));

    internal static PayloadObservation InspectAt(string payloadDirectory)
    {
        var full = Path.GetFullPath(payloadDirectory);
        var manifestPath = Path.Combine(full, ManifestName);
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                return Result("EvidenceIncomplete", full, manifestPath, error: "UnsupportedPlatform", detail: "Payload file identity inspection requires Windows x64.");
            if (!Directory.Exists(full))
                return Result("EvidenceIncomplete", full, manifestPath, error: "PayloadMissing", detail: "The fixed coordinator payload directory is absent.");
            RejectReparseAncestors(full);
            RejectReparse(full, true);
            var manifest = ReadBounded(manifestPath, MaxManifestBytes);
            var manifestDigest = Convert.ToHexStringLower(SHA256.HashData(manifest));
            var payloadDigest = WireJson.Digest(manifest);
            var root = WireJson.Parse(manifest);
            RequireObject(root, ["schemaVersion", "runtimeIdentifier", "selfContained", "entryPoint", "trustKind", "runtimeVersion", "protocolVersion", "resourceNamespaceVersion", "files"]);
            if (Int(root, "schemaVersion") != 1 || String(root, "runtimeIdentifier") != "win-x64" ||
                !Bool(root, "selfContained") || String(root, "entryPoint") != "AgentLauncher.Host.exe" ||
                String(root, "trustKind") != Trust || String(root, "runtimeVersion") != "10.0.15" ||
                Int(root, "protocolVersion") != 1 || Int(root, "resourceNamespaceVersion") != 1)
                throw Invalid("ManifestContract", "Manifest versions, RID, entry point, or trust kind do not match the frozen contract.");

            var entries = ReadEntries(root.GetProperty("files"));
            if (entries.Count == 0 || entries.Count > MaxFiles) throw Invalid("FileCount", "Manifest file count is outside its bound.");
            var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (!byPath.TryAdd(entry.Path, entry)) throw Invalid("PathCollision", "Manifest paths collide under Windows case-insensitive comparison.");
            }

            var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var path in EnumeratePayloadFiles(full))
            {
                RejectReparse(path, false);
                var relative = Path.GetRelativePath(full, path).Replace('\\', '/');
                if (relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!actual.Add(relative)) throw Invalid("PathCollision", "Payload contains colliding Windows paths.");
                if (actual.Count > MaxFiles) throw Invalid("FileCount", "Payload file count exceeds its bound.");
                if (!byPath.TryGetValue(relative, out var entry)) throw Invalid("UnlistedFile", "Payload contains a file absent from the manifest.");
                if (new FileInfo(path).Length > MaxTotalBytes - total)
                    throw Invalid("TotalSize", "The payload exceeds its aggregate read bound.");
                var bytes = ReadBounded(path, checked((int)MaxFileBytes));
                total = checked(total + bytes.Length);
                if (total > MaxTotalBytes || bytes.LongLength != entry.Length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Sha256)
                    throw Invalid("FileDigestMismatch", "A payload file length or SHA256 differs from its manifest entry.");
                if (relative.Equals("AgentLauncher.Host.exe", StringComparison.OrdinalIgnoreCase) || IsRuntimeBinary(Path.GetFileName(relative)))
                    ValidatePe(bytes, relative);
            }
            if (actual.Count != byPath.Count) throw Incomplete("MissingFiles", "One or more manifest files are absent from the payload directory.");
            RequireClosure(byPath, full);
            if (!actual.Contains("AgentLauncher.Host.exe")) throw Incomplete("EntryPointMissing", "The coordinator entry point is absent.");
            return Result("Observed", full, manifestPath, payloadDigest, manifestDigest, Trust, actual.Count, total,
                detail: "Static manifest, file hashes, path closure, and PE headers were inspected. This does not prove signer identity or successful execution.");
        }
        catch (InspectionException error)
        {
            return Result(error.Incomplete ? "EvidenceIncomplete" : "Rejected", full, manifestPath,
                error: error.Code, detail: error.Message);
        }
        catch (FileNotFoundException)
        {
            return Result("EvidenceIncomplete", full, manifestPath, error: "ManifestMissing", detail: "The payload manifest is absent.");
        }
        catch (DirectoryNotFoundException)
        {
            return Result("EvidenceIncomplete", full, manifestPath, error: "PayloadMissing", detail: "The payload directory or a required file is absent.");
        }
        catch (ContractError error)
        {
            return Result("Rejected", full, manifestPath, error: error.Code, detail: "The manifest is not valid strict wire JSON.");
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Result("Rejected", full, manifestPath, error: "ManifestContract", detail: "The manifest structure or a required runtime file is invalid.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or OverflowException or ArgumentException)
        {
            return Result("EvidenceIncomplete", full, manifestPath, error: "InspectionUnavailable", detail: "Payload evidence could not be read safely.");
        }
    }

    private static List<Entry> ReadEntries(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Array) throw Invalid("ManifestContract", "files must be an array.");
        var entries = new List<Entry>();
        foreach (var item in files.EnumerateArray())
        {
            RequireObject(item, ["path", "length", "sha256"]);
            var path = String(item, "path");
            if (path.Length == 0 || path.StartsWith('/') || path.Contains(':') || path.Contains('\\') || path.Contains('\0') ||
                path.Split('/').Any(segment => segment is "" or "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')))
                throw Invalid("UnsafePath", "Manifest paths must be normalized relative slash paths without traversal.");
            var lengthValue = item.GetProperty("length");
            if (!lengthValue.TryGetInt64(out var length) || length < 0 || length > MaxFileBytes)
                throw Invalid("FileSize", "Manifest file length is outside its bound.");
            var hash = String(item, "sha256");
            if (hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)) || hash != hash.ToLowerInvariant())
                throw Invalid("ManifestContract", "Each file SHA256 must be 64 lowercase hexadecimal characters.");
            entries.Add(new(path, length, hash));
        }
        return entries;
    }

    private static void RequireClosure(Dictionary<string, Entry> entries, string directory)
    {
        string[] required = ["AgentLauncher.Host.exe", "AgentLauncher.Host.dll", "AgentLauncher.Host.deps.json",
            "AgentLauncher.Host.runtimeconfig.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll", "clrjit.dll"];
        foreach (var name in required)
            if (!entries.ContainsKey(name))
                throw Incomplete("RuntimeClosureIncomplete", $"Required self-contained runtime component {name} is absent from the application root.");

        var runtimeConfigPath = Path.Combine(directory, "AgentLauncher.Host.runtimeconfig.json");
        using (var config = JsonDocument.Parse(ReadBounded(runtimeConfigPath, 64 * 1024)))
        {
            var options = config.RootElement.GetProperty("runtimeOptions");
            if (options.TryGetProperty("framework", out _) || options.TryGetProperty("frameworks", out _))
                throw Invalid("FrameworkDependent", "runtimeconfig requests an external shared framework.");
            if (!options.TryGetProperty("tfm", out var tfm) || tfm.GetString() != "net10.0")
                throw Invalid("RuntimeConfig", "runtimeconfig does not target net10.0.");
        }

        using var deps = JsonDocument.Parse(ReadBounded(Path.Combine(directory, "AgentLauncher.Host.deps.json"), 4 * 1024 * 1024));
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString() ?? "";
        var targetRid = target[(target.LastIndexOf('/') + 1)..];
        if (!targetRid.Equals("win-x64", StringComparison.OrdinalIgnoreCase)) throw Invalid("RuntimeTarget", "deps.json is not for win-x64.");
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!deps.RootElement.GetProperty("targets").TryGetProperty(target, out var selectedTarget))
            throw Invalid("RuntimeTarget", "deps.json does not contain the selected win-x64 target.");
        foreach (var library in selectedTarget.EnumerateObject())
        foreach (var sectionName in new[] { "runtime", "native", "resources" })
            if (library.Value.TryGetProperty(sectionName, out var assets))
                foreach (var asset in assets.EnumerateObject())
                {
                    var assetPath = asset.Name.Replace('\\', '/');
                    if (assetPath == "_._") continue;
                    referenced.Add(ValidateDepsAssetPath(assetPath));
                }

        var runtimeTargetAssets = new List<RuntimeTargetAsset>();
        foreach (var library in selectedTarget.EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtimeTargets", out var assets)) continue;
            if (assets.ValueKind != JsonValueKind.Object) throw Invalid("InvalidRuntimeTargets", "runtimeTargets must be an object.");
            foreach (var asset in assets.EnumerateObject())
            {
                var assetPath = ValidateDepsAssetPath(asset.Name.Replace('\\', '/'));
                if (asset.Value.ValueKind != JsonValueKind.Object) throw Invalid("InvalidRuntimeTargets", "runtimeTargets metadata must be an object.");
                var fields = asset.Value.EnumerateObject().ToArray();
                if (fields.Length != 2 || !asset.Value.TryGetProperty("rid", out var ridValue) ||
                    !asset.Value.TryGetProperty("assetType", out var typeValue) ||
                    ridValue.ValueKind != JsonValueKind.String || typeValue.ValueKind != JsonValueKind.String)
                    throw Invalid("InvalidRuntimeTargets", "runtimeTargets metadata must bind exactly one rid and assetType.");
                var rid = ridValue.GetString()!;
                var assetType = typeValue.GetString()!;
                if (!IsValidRid(rid) || assetType is not ("runtime" or "native" or "resources"))
                    throw Invalid("InvalidRuntimeTargets", "runtimeTargets contains an invalid RID or asset type.");
                runtimeTargetAssets.Add(new(library.Name, assetPath, rid, assetType));
            }
        }
        if (runtimeTargetAssets.Count > 0)
        {
            var fallbackRids = RuntimeFallbacks(deps.RootElement, targetRid, runtimeTargetAssets);
            var rank = fallbackRids.Select((rid, index) => (rid, index)).ToDictionary(item => item.rid, item => item.index, StringComparer.OrdinalIgnoreCase);
            foreach (var group in runtimeTargetAssets.GroupBy(asset => (asset.Library, asset.AssetType)))
            {
                var candidates = group.Where(asset => rank.ContainsKey(asset.Rid)).ToArray();
                if (candidates.Length == 0) continue;
                var bestRank = candidates.Min(asset => rank[asset.Rid]);
                foreach (var selected in candidates.Where(asset => rank[asset.Rid] == bestRank)) referenced.Add(selected.Path);
            }
        }
        foreach (var name in referenced)
            if (!entries.ContainsKey(name))
                throw Incomplete("DepsClosureIncomplete", $"deps.json references an unlisted runtime asset: {name}.");
    }

    private static List<string> RuntimeFallbacks(JsonElement deps, string targetRid, List<RuntimeTargetAsset> assets)
    {
        if (!deps.TryGetProperty("runtimeGraph", out var graph))
        {
            if (assets.Any(asset => !asset.Rid.Equals(targetRid, StringComparison.OrdinalIgnoreCase)))
                throw Incomplete("RuntimeGraphIncomplete", "RID fallback assets are present but deps.json has no runtimeGraph to select them safely.");
            return [targetRid];
        }
        if (graph.ValueKind != JsonValueKind.Object) throw Invalid("InvalidRuntimeGraph", "runtimeGraph must be an object.");
        var nodes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in graph.EnumerateObject())
        {
            if (!IsValidRid(node.Name) || node.Value.ValueKind != JsonValueKind.Object ||
                !node.Value.TryGetProperty("#import", out var imports) || imports.ValueKind != JsonValueKind.Array)
                throw Invalid("InvalidRuntimeGraph", "runtimeGraph entries must have canonical RIDs and #import arrays.");
            if (nodes.ContainsKey(node.Name)) throw Invalid("InvalidRuntimeGraph", "runtimeGraph contains case-colliding RID entries.");
            var values = imports.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! :
                throw Invalid("InvalidRuntimeGraph", "runtimeGraph imports must be strings.")).ToArray();
            if (values.Any(value => !IsValidRid(value)) || values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
                throw Invalid("InvalidRuntimeGraph", "runtimeGraph imports contain invalid or duplicate RIDs.");
            nodes.Add(node.Name, values);
        }
        if (!nodes.ContainsKey(targetRid))
        {
            if (assets.Any(asset => asset.Rid.Equals(targetRid, StringComparison.OrdinalIgnoreCase))) return [targetRid];
            throw Incomplete("RuntimeGraphIncomplete", "runtimeGraph does not bind the selected target RID.");
        }
        var ordered = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(targetRid);
        if (assets.Any(asset => !nodes.ContainsKey(asset.Rid) && !asset.Rid.Equals(targetRid, StringComparison.OrdinalIgnoreCase)))
            throw Invalid("InvalidRuntimeTargets", "runtimeTargets contains an RID unbound by runtimeGraph.");
        return ordered;

        void Visit(string rid)
        {
            if (active.Contains(rid)) throw Invalid("InvalidRuntimeGraph", "runtimeGraph contains an import cycle.");
            if (!visited.Add(rid)) return;
            ordered.Add(rid);
            active.Add(rid);
            if (nodes.TryGetValue(rid, out var imports)) foreach (var import in imports) Visit(import);
            active.Remove(rid);
        }
    }

    private static string ValidateDepsAssetPath(string path)
    {
        if (path.Length == 0 || path.StartsWith('/') || path.Contains(':') || path.Contains('\\') ||
            path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw Invalid("InvalidDepsAssetPath", "deps.json contains a noncanonical runtime asset path.");
        return path;
    }

    private static bool IsValidRid(string rid) => rid.Length > 0 && rid.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '.');

    private static bool IsRuntimeBinary(string name) => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
        new[] { "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll", "clrjit.dll", "AgentLauncher.Host.dll" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    private static void ValidatePe(byte[] bytes, string path)
    {
        if (bytes.Length < 64 || bytes[0] != 'M' || bytes[1] != 'Z') throw Invalid("InvalidPe", $"{path} is not a PE image.");
        var offset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3c, 4));
        if (offset < 64 || offset > bytes.Length - 24 || !bytes.AsSpan(offset, 4).SequenceEqual("PE\0\0"u8))
            throw Invalid("InvalidPe", $"{path} has a truncated or invalid PE signature.");
        var coff = offset + 4;
        var machine = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff, 2));
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 2, 2));
        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 16, 2));
        var coffCharacteristics = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 18, 2));
        if (machine != 0x8664 || sectionCount is 0 or > 96 || optionalSize < 112 || (coffCharacteristics & 0x0002) == 0)
            throw Invalid("InvalidPe", $"{path} has an unsupported machine, section count, or truncated optional header.");
        var optional = coff + 20;
        if (optional > bytes.Length - optionalSize || BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(optional, 2)) != 0x20b)
            throw Invalid("InvalidPe", $"{path} does not contain a complete AMD64 PE32+ optional header.");
        var entryPoint = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 16, 4));
        var sectionAlignment = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 32, 4));
        var fileAlignment = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 36, 4));
        var imageSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 56, 4));
        var headersSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 60, 4));
        var directoryCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 108, 4));
        if (!IsPowerOfTwo(sectionAlignment) || !IsPowerOfTwo(fileAlignment) || fileAlignment > sectionAlignment ||
            imageSize == 0 || imageSize % sectionAlignment != 0 || headersSize == 0 || headersSize > bytes.Length ||
            headersSize % fileAlignment != 0 ||
            directoryCount > (optionalSize - 112) / 8)
            throw Invalid("InvalidPe", $"{path} has invalid PE32+ dimensions or data directory bounds.");
        var sectionTable = optional + optionalSize;
        var sectionTableBytes = checked(sectionCount * 40);
        if (sectionTable > bytes.Length - sectionTableBytes || sectionTable + sectionTableBytes > headersSize)
            throw Invalid("InvalidPe", $"{path} has a truncated or out-of-header section table.");
        var hasRawSection = false;
        var entryPointMapped = false;
        var rawRanges = new List<(ulong Start, ulong End)>();
        var imageRanges = new List<(ulong Start, ulong End)>();
        for (var index = 0; index < sectionCount; index++)
        {
            var section = sectionTable + index * 40;
            var virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(section + 8, 4));
            var virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(section + 12, 4));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(section + 16, 4));
            var rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(section + 20, 4));
            var characteristics = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(section + 36, 4));
            if (rawSize > 0)
            {
                if (rawOffset < headersSize || rawOffset > bytes.Length || rawSize > bytes.Length - rawOffset ||
                    rawOffset % fileAlignment != 0 || rawSize % fileAlignment != 0)
                    throw Invalid("InvalidPe", $"{path} has a section extending outside the file.");
                if (rawRanges.Any(range => rawOffset < range.End && (ulong)rawOffset + rawSize > range.Start))
                    throw Invalid("InvalidPe", $"{path} contains overlapping raw sections.");
                rawRanges.Add((rawOffset, (ulong)rawOffset + rawSize));
                hasRawSection = true;
            }
            var extent = Math.Max(virtualSize, rawSize);
            if (virtualAddress % sectionAlignment != 0 || (ulong)virtualAddress + extent > imageSize)
                throw Invalid("InvalidPe", $"{path} has a section extending outside its declared image.");
            if (imageRanges.Any(range => virtualAddress < range.End && (ulong)virtualAddress + extent > range.Start))
                throw Invalid("InvalidPe", $"{path} contains overlapping virtual sections.");
            imageRanges.Add((virtualAddress, (ulong)virtualAddress + extent));
            if (entryPoint >= virtualAddress && (ulong)entryPoint < (ulong)virtualAddress + rawSize &&
                (characteristics & 0x20000000) != 0) entryPointMapped = true;
        }
        if (!hasRawSection || (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && (entryPoint == 0 || !entryPointMapped)))
            throw Invalid("InvalidPe", $"{path} has no usable in-file section or executable entry point.");
    }

    private static bool IsPowerOfTwo(uint value) => value > 0 && (value & (value - 1)) == 0;

    private static byte[] ReadBounded(string path, int maxBytes)
    {
        RejectReparse(path, false);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (stream.Length < 0 || stream.Length > maxBytes) throw Invalid("FileSize", "A payload file exceeds its read bound.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid("FileChanged", "A payload file changed during inspection.");
        VerifySingleLink(stream.SafeFileHandle);
        return bytes;
    }

    private static void RejectReparse(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0 || directory != ((attributes & FileAttributes.Directory) != 0))
            throw Invalid("ReparseOrTypeMismatch", "Reparse points and unexpected filesystem entry types are rejected.");
    }

    private static void RejectReparseAncestors(string path)
    {
        var current = Directory.GetParent(path);
        while (current is not null)
        {
            RejectReparse(current.FullName, true);
            current = current.Parent;
        }
    }

    private static IEnumerable<string> EnumeratePayloadFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw Invalid("ReparsePoint", "Payload directories and files cannot be reparse points.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else yield return entry;
            }
        }
    }

    private static void VerifySingleLink(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 || (info.Attributes & (0x10u | 0x400u)) != 0)
            throw Invalid("FileIdentity", "Payload files must be regular non-reparse single-link files.");
    }

    private static void RequireObject(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(expected.Order(StringComparer.Ordinal))) throw Invalid("ManifestContract", "An object has missing or unknown fields.");
    }

    private static string String(JsonElement value, string key) => value.GetProperty(key).GetString() ?? throw Invalid("ManifestContract", $"{key} must be a string.");
    private static int Int(JsonElement value, string key) => value.GetProperty(key).TryGetInt32(out var result) ? result : throw Invalid("ManifestContract", $"{key} must be an integer.");
    private static bool Bool(JsonElement value, string key) => value.GetProperty(key).ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetProperty(key).GetBoolean() : throw Invalid("ManifestContract", $"{key} must be a boolean.");
    private static InspectionException Invalid(string code, string detail) => new(code, detail, false);
    private static InspectionException Incomplete(string code, string detail) => new(code, detail, true);
    private static PayloadObservation Result(string state, string directory, string manifest, string? payloadDigest = null,
        string? manifestDigest = null, string trustKind = Trust, int fileCount = 0, long totalBytes = 0, string? error = null, string detail = "") =>
        new(state, payloadDigest, manifestDigest, directory, manifest, trustKind, fileCount, totalBytes, error, detail,
            state == "Observed" ? 1 : 0, state == "Observed" ? 1 : 0);

    private sealed record Entry(string Path, long Length, string Sha256);
    private sealed record RuntimeTargetAsset(string Library, string Path, string Rid, string AssetType);
    private sealed class InspectionException(string code, string message, bool incomplete) : Exception(message)
    {
        public string Code { get; } = code;
        public bool Incomplete { get; } = incomplete;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, VolumeSerial;
        public uint SizeHigh, SizeLow, Links;
        public uint IndexHigh, IndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ByHandleInformation information);
}
