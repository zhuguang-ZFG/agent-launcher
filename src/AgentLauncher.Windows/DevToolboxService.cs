using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class DevToolboxService
{
    private static readonly string[] CheckedTools = ["git", "dotnet", "node", "python", "claude", "codex"];
    private static readonly string[] ToolExtensions = [".exe", ".cmd", ".bat"];

    private static readonly HashSet<string> DangerousEnvVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "DYLD_INSERT_LIBRARIES",
        "DYLD_LIBRARY_PATH",
        "NODE_OPTIONS",
        "DOTNET_STARTUP_HOOKS"
    };

    public static IReadOnlyList<ListeningPortInfo> ParseNetstatOutput(string netstatText)
    {
        if (string.IsNullOrWhiteSpace(netstatText))
        {
            return [];
        }

        var results = new List<ListeningPortInfo>();
        using var reader = new StringReader(netstatText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 4)
            {
                continue;
            }

            var protocol = tokens[0].ToUpperInvariant();
            int pid;
            string localEndpoint;

            if (protocol is "TCP" or "TCPV6")
            {
                if (tokens.Length < 5)
                {
                    continue;
                }

                var state = tokens[3];
                if (!string.Equals(state, "LISTENING", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(state, "侦听", StringComparison.Ordinal))
                {
                    continue;
                }

                localEndpoint = tokens[1];
                if (!int.TryParse(tokens[4], out pid) || pid < 0)
                {
                    continue;
                }
            }
            else if (protocol is "UDP" or "UDPV6")
            {
                localEndpoint = tokens[1];
                if (!int.TryParse(tokens[3], out pid) || pid < 0)
                {
                    continue;
                }
            }
            else
            {
                continue;
            }

            if (!TryParseEndpoint(localEndpoint, out var address, out var port))
            {
                continue;
            }

            results.Add(new ListeningPortInfo(protocol, address, port, pid));
        }

        return results
            .OrderBy(item => item.Port)
            .ThenBy(item => item.Protocol, StringComparer.Ordinal)
            .ThenBy(item => item.LocalAddress, StringComparer.Ordinal)
            .ToArray();
    }

    public static IReadOnlyList<ListeningPortInfo> GetListeningPorts()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "netstat.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-ano");

            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                }

                var parsed = ParseNetstatOutput(output);
                if (parsed.Count > 0)
                {
                    return parsed.Select(EnrichProcessName).ToArray();
                }
            }
        }
        catch
        {
            // Fall back to IPGlobalProperties below when netstat.exe is unavailable.
        }

        return GetListeningPortsFallback();
    }

    public static bool TryPlanListeningPortRelease(int port, IReadOnlyList<ListeningPortInfo> listeners, out ProcessSummaryInfo? snapshot, out string message)
    {
        snapshot = null;
        if (port is < 1 or > 65535)
        {
            message = "端口号必须在 1 到 65535 之间。";
            return false;
        }

        var owners = listeners.Where(item => item.Port == port).Select(item => item.ProcessId).Distinct().ToArray();
        if (owners.Length == 0)
        {
            message = $"端口 {port} 当前未被占用。";
            return false;
        }

        if (owners.Length != 1)
        {
            message = $"端口 {port} 由 {owners.Length} 个进程占用，请先在列表中核对后再结束。";
            return false;
        }

        var pid = owners[0];
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            message = "受保护的系统或当前启动器进程，禁止结束。";
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            _ = proc.SafeHandle;
            var name = proc.ProcessName;
            if (SystemDeepCleanerService.IsCriticalProcessName(name))
            {
                message = $"进程 {name} (PID {pid}) 属于 Windows 核心系统进程，已拦截结束操作。";
                return false;
            }

            DateTimeOffset? started = null;
            try { started = new DateTimeOffset(proc.StartTime.ToUniversalTime()); }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException or NotSupportedException) { }

            var path = "";
            try { path = proc.MainModule?.FileName ?? ""; }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException or NotSupportedException) { }

            if (started is null || string.IsNullOrWhiteSpace(name) || !Path.IsPathFullyQualified(path))
            {
                message = "进程身份无法核对，请刷新列表；未结束任何进程。";
                return false;
            }

            snapshot = new ProcessSummaryInfo(pid, name, 0, path, false, false, started);
            message = $"确认结束占用端口 {port} 的进程 {name} (PID {pid})？只结束该进程，不结束其子进程。";
            return true;
        }
        catch (ArgumentException)
        {
            message = $"进程 PID {pid} 已退出或不存在。";
            return false;
        }
    }

    public static IReadOnlyList<DoctorCheckItem> RunEnvironmentDoctor(
        IEnumerable<string>? extraSearchDirs = null,
        bool includeSystemPath = true)
    {
        var searchDirs = BuildSearchDirs(extraSearchDirs, includeSystemPath);
        var items = new List<DoctorCheckItem>(CheckedTools.Length + 1);

        foreach (var tool in CheckedTools)
        {
            var foundPath = FindToolExecutable(tool, searchDirs);
            if (foundPath is not null)
            {
                items.Add(new DoctorCheckItem(
                    Name: tool,
                    Category: "命令行工具",
                    Status: DoctorCheckStatus.Ok,
                    Detail: $"已检测到可执行文件：{foundPath}"));
            }
            else
            {
                items.Add(new DoctorCheckItem(
                    Name: tool,
                    Category: "命令行工具",
                    Status: DoctorCheckStatus.Missing,
                    Detail: $"未在搜索路径中找到 {tool}。",
                    Suggestion: $"请安装 {tool} 并将其所在目录加入 PATH 环境变量。"));
            }
        }

        items.Add(CheckSshPublicKeysMetadata());
        return items;
    }

    public static Dictionary<string, string> BuildSandboxEnvironment(
        ProjectEnvProfile profile,
        Func<string, string> unprotect,
        bool allowDangerousOverrides = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(unprotect);

        profile.Validate();

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in profile.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Key != entry.Key.Trim()
                || entry.Key.Contains('=') || entry.Key.Any(char.IsControl))
            {
                throw new InvalidDataException("环境变量名称无效，不能包含等号或控制字符。");
            }

            if (!allowDangerousOverrides && DangerousEnvVars.Contains(entry.Key))
            {
                throw new InvalidDataException($"安全策略禁止覆盖受保护的环境变量：{entry.Key}。");
            }

            string plainValue;
            try
            {
                plainValue = entry.IsSecret ? unprotect(entry.EncryptedValue) : entry.EncryptedValue;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidDataException($"环境变量 {entry.Key} 解密失败，请重新填写或检查本机密钥。", ex);
            }

            if (plainValue is null || plainValue.Contains('\0'))
            {
                throw new InvalidDataException($"环境变量 {entry.Key} 的值包含非法空字符或为空。");
            }

            result[entry.Key] = plainValue;
        }

        return result;
    }

    private static bool TryParseEndpoint(string endpoint, out string address, out int port)
    {
        address = "";
        port = 0;

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        var lastColon = endpoint.LastIndexOf(':');
        if (lastColon <= 0 || lastColon >= endpoint.Length - 1)
        {
            return false;
        }

        var portPart = endpoint[(lastColon + 1)..];
        if (!int.TryParse(portPart, out port) || port is < 0 or > 65535)
        {
            return false;
        }

        var addrPart = endpoint[..lastColon];
        if (addrPart.StartsWith('[') && addrPart.EndsWith(']') && addrPart.Length >= 2)
        {
            addrPart = addrPart[1..^1];
        }

        address = addrPart;
        return address.Length > 0;
    }

    private static ListeningPortInfo EnrichProcessName(ListeningPortInfo item)
    {
        if (item.ProcessId <= 0)
        {
            return item;
        }

        try
        {
            using var proc = Process.GetProcessById(item.ProcessId);
            return item with { ProcessName = proc.ProcessName };
        }
        catch
        {
            return item;
        }
    }

    private static IReadOnlyList<ListeningPortInfo> GetListeningPortsFallback()
    {
        var props = IPGlobalProperties.GetIPGlobalProperties();
        var list = new List<ListeningPortInfo>();

        foreach (IPEndPoint ep in props.GetActiveTcpListeners())
        {
            list.Add(new ListeningPortInfo("TCP", ep.Address.ToString(), ep.Port, 0));
        }

        foreach (IPEndPoint ep in props.GetActiveUdpListeners())
        {
            list.Add(new ListeningPortInfo("UDP", ep.Address.ToString(), ep.Port, 0));
        }

        return list
            .OrderBy(item => item.Port)
            .ThenBy(item => item.Protocol, StringComparer.Ordinal)
            .ThenBy(item => item.LocalAddress, StringComparer.Ordinal)
            .ToArray();
    }

    private static List<string> BuildSearchDirs(IEnumerable<string>? extraSearchDirs, bool includeSystemPath)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(raw.Trim().Trim('"'));
                if (Directory.Exists(full) && seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
            catch
            {
                // Ignore malformed path entries.
            }
        }

        if (extraSearchDirs is not null)
        {
            foreach (var dir in extraSearchDirs)
            {
                AddDir(dir);
            }
        }

        if (includeSystemPath)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    AddDir(dir);
                }
            }
        }

        return dirs;
    }

    private static string? FindToolExecutable(string toolName, List<string> searchDirs)
    {
        foreach (var dir in searchDirs)
        {
            foreach (var ext in ToolExtensions)
            {
                var candidate = Path.Combine(dir, toolName + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            var bare = Path.Combine(dir, toolName);
            if (File.Exists(bare))
            {
                return bare;
            }
        }

        return null;
    }

    private static DoctorCheckItem CheckSshPublicKeysMetadata()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                return new DoctorCheckItem(
                    Name: "ssh-keys",
                    Category: "SSH 凭据",
                    Status: DoctorCheckStatus.Missing,
                    Detail: "无法定位当前用户主目录。",
                    Suggestion: "请检查用户环境变量与 .ssh 目录配置。");
            }

            var sshDir = Path.Combine(home, ".ssh");
            if (!Directory.Exists(sshDir))
            {
                return new DoctorCheckItem(
                    Name: "ssh-keys",
                    Category: "SSH 凭据",
                    Status: DoctorCheckStatus.Missing,
                    Detail: "未找到 ~/.ssh 目录。",
                    Suggestion: "如需连接远程主机，可使用 ssh-keygen 生成密钥对。");
            }

            var pubNames = Directory.EnumerateFiles(sshDir, "*.pub", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (pubNames.Length == 0)
            {
                return new DoctorCheckItem(
                    Name: "ssh-keys",
                    Category: "SSH 凭据",
                    Status: DoctorCheckStatus.Warning,
                    Detail: "~/.ssh 目录存在，但未发现 *.pub 公钥文件。",
                    Suggestion: "请确认已生成或导出对应公钥文件（*.pub）。");
            }

            return new DoctorCheckItem(
                Name: "ssh-keys",
                Category: "SSH 凭据",
                Status: DoctorCheckStatus.Ok,
                Detail: $"已检测到 {pubNames.Length} 个公钥文件：{string.Join("、", pubNames)}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new DoctorCheckItem(
                Name: "ssh-keys",
                Category: "SSH 凭据",
                Status: DoctorCheckStatus.Warning,
                Detail: $"检查 ~/.ssh 目录元数据失败：{ex.Message}",
                Suggestion: "请确认当前用户对 ~/.ssh 目录具有读取权限。");
        }
    }
}
