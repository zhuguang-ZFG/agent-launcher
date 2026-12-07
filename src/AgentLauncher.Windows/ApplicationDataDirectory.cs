using System.Security.Cryptography;
using System.Text;

namespace AgentLauncher.Windows;

public static class ApplicationDataDirectory
{
    public const string EnvironmentName = "AGENT_LAUNCHER_DATA_DIRECTORY";

    public static string IpcScope(string userSid, string scopeRoot) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userSid + scopeRoot)))[..20];

    public static string Resolve(string? selected)
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentLauncher");
        if (string.IsNullOrWhiteSpace(selected))
            return legacy;
        if (!Path.IsPathFullyQualified(selected) || selected.Length < 3 || selected[1] != ':' || !char.IsAsciiLetter(selected[0]))
            throw new InvalidDataException("数据目录必须是本机磁盘的绝对路径。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        if (full.Equals(Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择专用数据文件夹，不能使用磁盘根目录。");
        var canonical = Canonical(full);
        // Preserve the existing default IPC identity, including when selected through a junction.
        return canonical.Equals(Canonical(legacy), StringComparison.OrdinalIgnoreCase) ? legacy : canonical.ToUpperInvariant();
    }

    private static string Canonical(string path)
    {
        var missing = new Stack<string>();
        var ancestor = path;
        while (!Directory.Exists(ancestor))
        {
            if (File.Exists(ancestor)) throw new InvalidDataException("数据目录的某一级路径是文件。");
            var parent = Path.GetDirectoryName(ancestor);
            if (parent is null) throw new InvalidDataException("数据目录所在磁盘不可用。");
            missing.Push(Path.GetFileName(ancestor)); ancestor = parent;
        }
        var physical = PhysicalDirectory.Resolve(ancestor).Path;
        foreach (var name in missing) physical = Path.Combine(physical, name);
        return Path.TrimEndingDirectorySeparator(physical);
    }

    // Set before Store is initialized; Worker children inherit the same scope.
    public static string[] ConfigureFromArguments(string[] arguments)
    {
        var positions = arguments.Select((value, index) => (value, index)).Where(item => item.value == "--data-directory").ToArray();
        if (positions.Length == 0) return arguments;
        if (positions.Length != 1 || positions[0].index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[positions[0].index + 1]))
            throw new InvalidDataException("--data-directory 必须指定一个本机绝对路径。");
        var position = positions[0].index;
        Environment.SetEnvironmentVariable(EnvironmentName, Resolve(arguments[position + 1]));
        return arguments.Where((_, index) => index != position && index != position + 1).ToArray();
    }
}
