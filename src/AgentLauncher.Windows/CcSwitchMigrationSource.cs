using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentLauncher.Windows;

internal static class CcSwitchMigrationSource
{
    private static readonly HashSet<string> RuntimeTables = new(StringComparer.Ordinal)
    { "sqlite_sequence", "proxy_request_logs", "session_log_sync", "session_usage_dedup", "stream_check_logs", "usage_daily_rollups" };

    internal static CcSwitchSourceSnapshot Read(string databasePath)
    {
        var requested = Path.GetFullPath(databasePath);
        var physicalDirectory = PhysicalDirectory.Resolve(Path.GetDirectoryName(requested)!).Path;
        var path = Path.Combine(physicalDirectory, Path.GetFileName(requested)); RejectReparse(path);
        var directory = Path.GetDirectoryName(path)!;
        var tables = WindowsSqlite.ReadConfigurationTables(path, RuntimeTables, includeSchema: true);
        if (!tables.ContainsKey("providers")) throw new InvalidDataException("源数据库没有 CC Switch providers 表。");
        var notices = new List<string> { "运行日志、历史用量、sqlite_sequence 和旧备份未迁移；完整配置表结构保存在加密归档。", "agy 运行包未复制；外部 config 链接保留路径映射，不自动跟随或改写外部目录。" };
        var files = new List<CcSwitchSourceFile>(); long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(file).Contains(".bak", StringComparison.OrdinalIgnoreCase)) continue;
            AddFile(file, directory, files, ref bytes);
        }
        var skills = Path.Combine(directory, "skills");
        if (Directory.Exists(skills)) Collect(skills, directory, files, ref bytes, 0);
        var agy = Path.Combine(directory, "agy");
        if (Directory.Exists(agy))
        {
            RejectReparse(agy);
            foreach (var provider in Directory.EnumerateDirectories(agy).Order(StringComparer.Ordinal))
            {
                RejectReparse(provider);
                var config = new DirectoryInfo(Path.Combine(provider, "config"));
                if (config.LinkTarget is not null) files.Add(new(Path.GetRelativePath(directory, config.FullName).Replace('\\', '/'), [], config.LinkTarget));
                else if (config.Exists) Collect(config.FullName, directory, files, ref bytes, 0);
            }
        }
        var after = WindowsSqlite.ReadConfigurationTables(path, RuntimeTables, includeSchema: true);
        if (TablesHash(tables) != TablesHash(after)) throw new IOException("读取期间 CC Switch 配置发生变化，请稍后重新预览。");
        return new(path, tables, files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray(), notices.ToArray());
    }

    internal static string Fingerprint(CcSwitchSourceSnapshot snapshot)
    {
        var material = TablesHash(snapshot.Tables) + "\n" + string.Join("\n", snapshot.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .Select(file => file.RelativePath + "\0" + file.LinkTarget + "\0" + Hash(file.Content)));
        return Hash(Encoding.UTF8.GetBytes(material));
    }

    private static string TablesHash(Dictionary<string, JsonElement[]> tables)
    {
        var canonical = new StringBuilder();
        foreach (var table in tables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            canonical.Append(table.Key).Append('\0');
            foreach (var row in table.Value.Select(row => row.GetRawText()).Order(StringComparer.Ordinal)) canonical.Append(row).Append('\0');
        }
        return Hash(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    private static void Collect(string folder, string root, List<CcSwitchSourceFile> files, ref long bytes, int depth)
    {
        if (depth > 32) throw new InvalidDataException("配置文件夹嵌套超过限制。");
        var directory = new DirectoryInfo(folder);
        if (directory.LinkTarget is not null) { files.Add(new(Path.GetRelativePath(root, folder).Replace('\\', '/'), [], directory.LinkTarget)); return; }
        RejectReparse(folder);
        foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (entry is DirectoryInfo child) Collect(child.FullName, root, files, ref bytes, depth + 1);
            else AddFile(entry.FullName, root, files, ref bytes);
        }
    }

    private static void AddFile(string path, string root, List<CcSwitchSourceFile> files, ref long bytes)
    {
        if (files.Count >= 20000) throw new InvalidDataException("配置文件数量超过 20000。");
        var info = new FileInfo(path); var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (info.LinkTarget is not null) { files.Add(new(relative, [], info.LinkTarget)); return; }
        RejectReparse(path);
        if (info.Length > 8 * 1024 * 1024 || bytes + info.Length > 64 * 1024 * 1024) throw new InvalidDataException("配置文件超过安全归档限制，请先检查源配置。");
        var beforeLength = info.Length; var beforeTime = info.LastWriteTimeUtc;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var content = new byte[checked((int)stream.Length)]; stream.ReadExactly(content);
        info.Refresh();
        if (beforeLength != content.Length || beforeTime != info.LastWriteTimeUtc) throw new IOException("读取期间配置文件发生变化，请重新预览。");
        bytes += content.Length; files.Add(new(relative, content));
    }

    internal static string Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
        ? property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : property.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? property.ToString() : "" : "";
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static void RejectReparse(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("迁移路径不能经过符号链接或目录联接。");
    }
    internal static string Child(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split(['/', '\\']).Any(part => part is "" or "." or ".." || part.Contains(':')))
            throw new InvalidDataException("迁移归档包含无效相对路径。");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("迁移路径越界。");
        RejectReparse(path); return path;
    }
}
