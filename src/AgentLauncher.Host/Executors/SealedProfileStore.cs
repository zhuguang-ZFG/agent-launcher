using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Executors;

/// <summary>Loads a sealed executor profile from the Host-side content store.</summary>
internal static class SealedProfileStore
{
    private const int MaxStateBytes = 1024 * 1024;
    private const int MaxProfileBytes = 4 * 1024 * 1024;

    internal static LinuxBuildExecutorProfile LoadVerifiedProfile(
        string contentDirectory, ImmutableReference profileRef, ContractRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(profileRef);
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(contentDirectory) || !Path.IsPathFullyQualified(contentDirectory))
            throw new ContractError("InvalidContract", "content directory must be absolute");
        RequireDigest(profileRef.Digest);
        if (!int.TryParse(profileRef.Version, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new ContractError("InvalidContract", "profile version must be an integer");

        try
        {
            EnsureDirectory(contentDirectory);
            var stateBytes = ReadRegularFile(Path.Combine(contentDirectory, "state.json"), MaxStateBytes);
            var recordDigest = FindSealedDigest(stateBytes, profileRef.Id);
            if (!string.Equals(recordDigest, profileRef.Digest, StringComparison.Ordinal))
                throw new ContractError("AttachmentInvalid", "profile reference does not match its sealed store record");
            var blobPath = Path.Combine(contentDirectory, "blobs", profileRef.Digest);
            EnsureDirectory(Path.Combine(contentDirectory, "blobs"));
            var bytes = ReadRegularFile(blobPath, MaxProfileBytes);
            return LinuxExecutorBridge.VerifySealedProfileBytes(bytes, profileRef, registry);
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            throw new ContractError("InvalidContract", "profile content store is invalid or unavailable");
        }
    }

    private static string FindSealedDigest(byte[] bytes, string artifactId)
    {
        JsonElement root;
        try { root = WireJson.Parse(bytes); }
        catch (ContractError) { throw new ContractError("InvalidContract", "content store state is invalid"); }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var payload) ||
            payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("schemaVersion", out var schema) ||
            schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
            !payload.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("checksum", out var checksum) || checksum.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("payload", out payload) ||
            !string.Equals(checksum.GetString(), WireJson.Hash(WireJson.CanonicalizeValue(payload)), StringComparison.Ordinal))
            throw new ContractError("InvalidContract", "content store state is invalid");

        string? digest = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("artifactId", out var id) || id.ValueKind != JsonValueKind.String ||
                !entry.TryGetProperty("digest", out var itemDigest) || itemDigest.ValueKind != JsonValueKind.String ||
                !entry.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
                throw new ContractError("InvalidContract", "content store record is invalid");
            if (!string.Equals(id.GetString(), artifactId, StringComparison.Ordinal)) continue;
            if (digest is not null) throw new ContractError("InvalidContract", "duplicate content store record");
            if (!string.Equals(state.GetString(), "sealed", StringComparison.Ordinal))
                throw new ContractError("AttachmentInvalid", "profile content is not sealed");
            digest = itemDigest.GetString();
        }
        return digest ?? throw new ContractError("AttachmentInvalid", "profile content record is missing");
    }

    private static byte[] ReadRegularFile(string path, int maxBytes)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new ContractError("InvalidContract", "content store files must be regular files");
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        using var stream = new FileStream(handle, FileAccess.Read, 4096, false);
        if (stream.Length < 0 || stream.Length > maxBytes)
            throw new ContractError("InvalidContract", "content store file exceeds its read bound");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new ContractError("InvalidContract", "content store file changed while being read");
        return bytes;
    }

    private static void EnsureDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new ContractError("InvalidContract", "content store directories must not be reparse points");
    }

    private static void RequireDigest(string digest)
    {
        if (digest is null || digest.Length != 64 || digest.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
            throw new ContractError("InvalidContract", "profile digest must be 64 lowercase hex characters");
    }
}
