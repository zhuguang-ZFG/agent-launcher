using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class PreparationLocks
{
    // Linked worktrees have different workspace IDs but mutate the same Git metadata.
    // Resolve the on-disk pointers without starting an unowned Git process.
    public static WorkspaceIdentity RepositoryIdentity(WorkspaceIdentity workspace)
    {
        var actual = PhysicalDirectory.Workspace(workspace.Path);
        if (actual.Key != workspace.Key) throw new IOException("源工作区物理身份已改变，已停止目录准备。");
        var gitPath = Path.Combine(actual.Path, ".git");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(gitPath); }
        catch (FileNotFoundException) { return actual; }
        catch (DirectoryNotFoundException) { return actual; }
        var gitDirectory = (attributes & FileAttributes.Directory) != 0
            ? PhysicalDirectory.Resolve(gitPath)
            : PhysicalDirectory.Resolve(ReadPointer(gitPath, actual.Path, "gitdir: "));
        var commonPath = Path.Combine(gitDirectory.Path, "commondir");
        try
        {
            return PhysicalDirectory.Resolve(ReadPointer(commonPath, gitDirectory.Path));
        }
        catch (FileNotFoundException) { return gitDirectory; }
    }

    internal static async Task<IDisposable> AcquireAsync(IEnumerable<WorkspaceIdentity> workspaces, string digest, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sources = workspaces.DistinctBy(workspace => workspace.Key).ToArray();
        var identities = sources.Select(RepositoryIdentity).Select(identity => identity.Key).ToArray();
        var keys = identities.Select(key => "repository:" + key).Append("record:" + digest)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var root = Store.FilePath("preparation-locks");
        Directory.CreateDirectory(root);
        var lease = new Lease();
        try
        {
            foreach (var key in keys)
            {
                var path = Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".lock");
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        lease.Files.Add(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                        break;
                    }
                    catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            // Waiting may outlive an external checkout or metadata replacement.
            for (var i = 0; i < sources.Length; i++)
                if (RepositoryIdentity(sources[i]).Key != identities[i])
                    throw new IOException("Git 仓库物理身份在等待期间改变，已停止目录准备。");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static string ReadPointer(string path, string relativeTo, string prefix = "")
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 64 * 1024) throw new IOException("Git 目录指针超出大小边界。");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var value = reader.ReadToEnd().TrimEnd('\r', '\n');
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) throw new IOException("Git 目录指针格式无效。");
        value = value[prefix.Length..];
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new IOException("Git 目录指针格式无效。");
        try { return Path.GetFullPath(value.Replace('/', Path.DirectorySeparatorChar), relativeTo); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException("Git 目录指针路径无效。", error);
        }
    }

    private sealed class Lease : IDisposable
    {
        internal List<FileStream> Files { get; } = [];
        public void Dispose()
        {
            for (var i = Files.Count - 1; i >= 0; i--) Files[i].Dispose();
            Files.Clear();
        }
    }
}
