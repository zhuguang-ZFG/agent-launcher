using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Executors;

/// <summary>
/// Loads the operator-pinned executor installation from the Host data root:
/// fixed node/helper/manifest paths AND their SHA-256 digests. The config
/// shape alone is never trusted — for local kinds every pinned file's bytes
/// are hashed at load and must match, so replacing a helper/manifest (or
/// repointing a path) without updating the operator pin fails closed before
/// any exchange. Remote (ssh) pins are shape-checked here; remote integrity
/// is enforced by the helper's own manifest verification at runtime.
/// The config file itself must be a regular file written by the operator
/// into the Host-owned data root (same trust domain as the credential store).
/// </summary>
internal static class ExecutorInstallationStore
{
    private const string FileName = "executor-installation.json";
    private const long MaxConfigBytes = 64 * 1024;
    private static readonly string[] FieldNames =
        ["nodeCommand", "helperMainPath", "manifestPath", "nodeSha256", "helperSha256", "manifestSha256"];

    internal static ExecutorInstallation Load(string dataRoot, string kind)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new ContractError("InvalidContract", "executor data root must be absolute");
        if (kind is not ("linux-connector" or "wsl2" or "local" or "ssh"))
            throw new ContractError("InvalidContract", "unsupported executor kind");
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > MaxConfigBytes)
                throw new ContractError("InvalidContract", "executor installation is invalid or unavailable");
            byte[] bytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > MaxConfigBytes)
                    throw new ContractError("InvalidContract", "executor installation is invalid or unavailable");
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                bytes = memory.ToArray();
            }
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ContractError("InvalidContract", "executor installation must be an object");
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != FieldNames.Length ||
                properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != FieldNames.Length ||
                properties.Any(property => !FieldNames.Contains(property.Name, StringComparer.Ordinal)))
                throw new ContractError("InvalidContract", "executor installation has an invalid shape");

            var nodeCommand = RequiredString(root, "nodeCommand");
            var helperMainPath = RequiredString(root, "helperMainPath");
            var manifestPath = RequiredString(root, "manifestPath");
            var nodeSha256 = RequiredDigest(root, "nodeSha256");
            var helperSha256 = RequiredDigest(root, "helperSha256");
            var manifestSha256 = RequiredDigest(root, "manifestSha256");

            if (kind is "linux-connector" or "ssh")
            {
                if (!nodeCommand.StartsWith("/", StringComparison.Ordinal) ||
                    !helperMainPath.StartsWith("/", StringComparison.Ordinal) ||
                    !manifestPath.StartsWith("/", StringComparison.Ordinal))
                    throw new ContractError("InvalidContract", "remote executor installation paths must be absolute");
                return new ExecutorInstallation(nodeCommand, helperMainPath, manifestPath, nodeSha256, helperSha256, manifestSha256);
            }

            // Local kinds: every pinned executable/input must be a concrete
            // regular file whose bytes match the operator pin. A bare PATH
            // command cannot be pinned, so it is rejected for local kinds.
            VerifyPinnedFile(nodeCommand, nodeSha256);
            VerifyPinnedFile(helperMainPath, helperSha256);
            VerifyPinnedFile(manifestPath, manifestSha256);
            return new ExecutorInstallation(nodeCommand, helperMainPath, manifestPath);
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            throw new ContractError("InvalidContract", "executor installation is invalid or unavailable");
        }
    }

    private static string RequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new ContractError("InvalidContract", "executor installation has an invalid shape");
        var result = value.GetString();
        if (string.IsNullOrWhiteSpace(result) || result.Contains('\0'))
            throw new ContractError("InvalidContract", "executor installation paths must be non-empty strings without NUL");
        return result;
    }

    private static string RequiredDigest(JsonElement root, string name)
    {
        var digest = RequiredString(root, name);
        if (digest.Length != 64 || digest.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
            throw new ContractError("InvalidContract", "executor installation digests must be 64 lowercase hex characters");
        return digest;
    }

    private static void VerifyPinnedFile(string path, string expectedSha256)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ContractError("InvalidContract", "local executor installation paths must be absolute file paths");
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null)
            throw new ContractError("InvalidContract", "local executor installation files do not exist");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
            throw new ContractError("InvalidContract", "local executor installation digest mismatch");
    }
}
