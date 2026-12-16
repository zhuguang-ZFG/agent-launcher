using System.Security.Cryptography;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Processes;

/// <summary>Read leases for the workspace runtime files named by an independently pinned manifest.</summary>
internal sealed class WorkspaceRuntimeLease : IDisposable
{
    internal const string Entry = "packages/workspace-service/src/bootstrap.ts";
    private readonly Dictionary<string, DirectoryLease> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> files = [];
    private sealed record RuntimeFile(string Path, string Sha256);
    private sealed record RuntimeManifest(int SchemaVersion, RuntimeFile[] Files);

    private WorkspaceRuntimeLease(string entryPath) => EntryPath = entryPath;

    internal string EntryPath { get; }

    internal static WorkspaceRuntimeLease Open(string root, string expectedManifestDigest)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) throw new ContractError("InvalidInput");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var lease = new WorkspaceRuntimeLease(Path.Combine(root, Entry));
        try
        {
            lease.RetainDirectory(root);
            var manifest = lease.RetainFile(Path.Combine(root, "workspace-runtime.json"));
            if (manifest.Length > AuthorityJson.MaxBytes) throw new ContractError("FrameTooLarge");
            var bytes = new byte[checked((int)manifest.Length)];
            manifest.ReadExactly(bytes);
            if (WireJson.Hash(bytes) != expectedManifestDigest) throw new ContractError("OwnerIdentityMismatch");
            var frozen = AuthorityJson.Read<RuntimeManifest>(bytes);
            if (frozen.SchemaVersion != 1 || frozen.Files.Length is < 1 or > 512) throw new ContractError("InvalidContract");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in frozen.Files)
            {
                if (file is null || !IsRuntimePath(file.Path) || !paths.Add(file.Path)) throw new ContractError("InvalidContract");
                var path = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
                lease.RetainDirectory(Path.GetDirectoryName(path)!);
                var retained = lease.RetainFile(path);
                if (!Convert.ToHexStringLower(SHA256.HashData(retained)).Equals(file.Sha256, StringComparison.Ordinal))
                    throw new ContractError("OwnerIdentityMismatch");
            }
            if (!paths.Contains(Entry) || !paths.Contains("packages/contracts/package.json") ||
                !paths.Contains("packages/workspace-service/package.json")) throw new ContractError("InvalidContract");
            var schemas = Path.Combine(root, "packages/contracts/schemas");
            var expectedSchemas = paths.Where(path => path.StartsWith("packages/contracts/schemas/", StringComparison.Ordinal));
            if (!expectedSchemas.Any() || !expectedSchemas.ToHashSet(StringComparer.Ordinal).SetEquals(
                Directory.EnumerateFiles(schemas, "*.json").Select(path => "packages/contracts/schemas/" + Path.GetFileName(path))))
                throw new ContractError("OwnerIdentityMismatch", "The runtime schema inventory does not match the pinned manifest.");
            foreach (var directory in lease.directories.Values) directory.Verify();
            return lease;
        }
        catch (Exception error)
        {
            lease.Dispose();
            if (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ContractError { Code: "OwnerRecoveryRequired" })
                throw new ContractError("OwnerIdentityMismatch", "The workspace runtime cannot be verified or retained.");
            throw;
        }
    }

    private static bool IsRuntimePath(string path)
    {
        if (path.Contains('\\') || path.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".." ||
            segment.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))) return false;
        return path is "packages/contracts/package.json" or "packages/workspace-service/package.json" or
            "packages/agent-runtime/package.json" or "packages/embedded-tools/package.json" or
            "packages/prompt-system/package.json" or "packages/linux-executor/package.json" ||
            path.EndsWith(".ts", StringComparison.Ordinal) && (path.StartsWith("packages/contracts/src/", StringComparison.Ordinal) ||
                path.StartsWith("packages/workspace-service/src/", StringComparison.Ordinal) ||
                path.StartsWith("packages/embedded-tools/src/", StringComparison.Ordinal) ||
                path.StartsWith("packages/prompt-system/src/", StringComparison.Ordinal) ||
                path.StartsWith("packages/linux-executor/src/", StringComparison.Ordinal) ||
                path.StartsWith("packages/agent-runtime/src/", StringComparison.Ordinal)) ||
            path.EndsWith(".json", StringComparison.Ordinal) && path.StartsWith("packages/contracts/schemas/", StringComparison.Ordinal);
    }

    private void RetainDirectory(string path)
    {
        if (directories.ContainsKey(path)) return;
        if (Path.GetDirectoryName(path) is { } parent) RetainDirectory(parent);
        var directory = DirectoryLease.Open(path);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(directory.Path), path))
        {
            directory.Dispose();
            throw new ContractError("OwnerIdentityMismatch", "A workspace runtime directory is an alias.");
        }
        directories.Add(path, directory);
    }

    private FileStream RetainFile(string path)
    {
        var file = directories[Path.GetDirectoryName(path)!].RetainReadOnlyFile(Path.GetFileName(path));
        files.Add(file);
        return file;
    }

    public void Dispose()
    {
        foreach (var file in files) file.Dispose();
        foreach (var directory in directories.Values.Reverse()) directory.Dispose();
        files.Clear();
        directories.Clear();
    }
}
