using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class SystemOpsService
{
    public const int MaxHostsFileBytes = 1024 * 1024;
    private const string HostsBeginPrefix = "# BEGIN AGENT-LAUNCHER HOSTS:";
    private const string HostsEndPrefix = "# END AGENT-LAUNCHER HOSTS:";

    public static string SystemHostsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    private static readonly (string FileName, string Name, string Kind)[] KnownProxyKernels =
    [
        ("mihomo.exe", "mihomo", "mihomo"),
        ("sing-box.exe", "sing-box", "sing-box")
    ];

    public static IReadOnlyList<ProxyKernelInfo> DiscoverProxyKernels(IEnumerable<string>? searchDirs = null)
    {
        var dirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddDir(string? rawDir)
        {
            if (string.IsNullOrWhiteSpace(rawDir))
                return;

            var trimmed = rawDir.Trim().Trim('"');
            if (trimmed.Length == 0)
                return;

            string fullDir;
            try
            {
                if (!Path.IsPathFullyQualified(trimmed))
                    return;
                fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return;
            }

            if (!seenDirs.Add(fullDir))
                return;

            if (IsDirectorySafeToScan(fullDir))
                dirs.Add(fullDir);
        }

        if (searchDirs is not null)
        {
            foreach (var dir in searchDirs)
                TryAddDir(dir);
        }
        else
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    TryAddDir(segment);
            }
        }

        var results = new List<ProxyKernelInfo>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in dirs)
        {
            foreach (var (fileName, name, kind) in KnownProxyKernels)
            {
                var candidate = Path.Combine(dir, fileName);
                try
                {
                    var info = new FileInfo(candidate);
                    if (!info.Exists)
                        continue;
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    var fullCandidate = Path.GetFullPath(candidate);
                    if (seenFiles.Add(fullCandidate))
                        results.Add(new ProxyKernelInfo(name, fullCandidate, kind));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip inaccessible entries during read-only discovery.
                }
            }
        }

        return results;
    }

    public static string PreviewHostsGroup(
        string hostsPath,
        string groupName,
        IReadOnlyList<HostMappingEntry> entries,
        string? approvedCopyPath = null)
    {
        var fullPath = ValidateHostsPath(hostsPath, approvedCopyPath);
        var normalizedGroup = ValidateGroupName(groupName);
        var normalizedEntries = ValidateAndNormalizeEntries(entries);

        EnsureNoReparsePoints(fullPath);

        var existingContent = File.Exists(fullPath)
            ? ReadAllTextShared(fullPath)
            : string.Empty;

        return MergeHostsContent(existingContent, normalizedGroup, normalizedEntries);
    }

    public static void ApplyHostsGroup(
        string hostsPath,
        string groupName,
        IReadOnlyList<HostMappingEntry> entries,
        string? approvedCopyPath = null)
    {
        var fullPath = ValidateHostsPath(hostsPath, approvedCopyPath);
        var normalizedGroup = ValidateGroupName(groupName);
        var normalizedEntries = ValidateAndNormalizeEntries(entries);

        WithFileLock(fullPath, () =>
        {
            EnsureNoReparsePoints(fullPath);

            var existingContent = File.Exists(fullPath)
                ? ReadAllTextShared(fullPath)
                : string.Empty;

            var mergedContent = MergeHostsContent(existingContent, normalizedGroup, normalizedEntries);

            var directory = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidDataException("Hosts 文件路径缺少父目录。");
            Directory.CreateDirectory(directory);
            EnsureNoReparsePoints(fullPath);

            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(mergedContent);
            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                RetrySharing(() =>
                {
                    if (File.Exists(fullPath))
                        File.Replace(tempPath, fullPath, fullPath + ".bak");
                    else
                        File.Move(tempPath, fullPath);
                    return true;
                });
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            return true;
        });
    }

    public static UnifiedScheduleSummary SummarizeSchedule(
        HubAutoCheckInSettings autoCheckIn,
        IEnumerable<HubAccount> accounts,
        int dueFlashcards,
        int cleanerCandidates)
    {
        ArgumentNullException.ThrowIfNull(autoCheckIn);
        ArgumentNullException.ThrowIfNull(accounts);

        var today = DateTimeOffset.UtcNow.ToLocalTime().Date;
        var pendingCheckInCount = 0;

        foreach (var account in accounts)
        {
            if (account is null || !account.Enabled)
                continue;

            var checkedToday = account.LastCheckedAt is { } lastChecked
                && lastChecked.ToLocalTime().Date == today
                && IsSucceededStatus(account.LastStatus ?? string.Empty);

            if (!checkedToday)
                pendingCheckInCount++;
        }

        var normalizedDueFlashcards = Math.Max(0, dueFlashcards);
        var normalizedCleanerCandidates = Math.Max(0, cleanerCandidates);

        var checkInPart = autoCheckIn.Enabled
            ? $"自动签到已开启（每 {autoCheckIn.IntervalMinutes} 分钟），待签到账号 {pendingCheckInCount} 个"
            : $"自动签到未开启，待签到账号 {pendingCheckInCount} 个";

        var summaryText = $"{checkInPart}；待复习闪卡 {normalizedDueFlashcards} 张；可清理项 {normalizedCleanerCandidates} 项。";

        return new UnifiedScheduleSummary(
            autoCheckIn.Enabled,
            pendingCheckInCount,
            normalizedDueFlashcards,
            normalizedCleanerCandidates,
            summaryText);
    }

    private static bool IsDirectorySafeToScan(string fullDir)
    {
        try
        {
            var dir = new DirectoryInfo(fullDir);
            if (!dir.Exists)
                return false;

            for (var current = dir; current is not null; current = current.Parent)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ValidateHostsPath(string hostsPath, string? approvedCopyPath)
    {
        if (string.IsNullOrWhiteSpace(hostsPath))
            throw new InvalidDataException("Hosts 文件路径不能为空。");
        if (hostsPath.StartsWith(@"\\?\", StringComparison.Ordinal) || hostsPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("不支持设备路径作为 Hosts 文件目标。");
        if (!Path.IsPathFullyQualified(hostsPath))
            throw new InvalidDataException("Hosts 文件路径必须为绝对路径。");

        var fullPath = Path.GetFullPath(hostsPath);
        if (!string.Equals(Path.GetFileName(fullPath), "hosts", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("只能操作名为 hosts 的文件。");

        var systemPath = Path.GetFullPath(SystemHostsFilePath);
        var approvedPath = string.IsNullOrWhiteSpace(approvedCopyPath) ? null : Path.GetFullPath(approvedCopyPath);
        if (!string.Equals(fullPath, systemPath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fullPath, approvedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("只能预览或修改系统 Hosts 文件，或调用方已选定的 hosts 副本。");

        if (File.Exists(fullPath) && new FileInfo(fullPath).Length > MaxHostsFileBytes)
            throw new InvalidDataException($"Hosts 文件超过 {MaxHostsFileBytes} 字节，已拒绝读取。");
        return fullPath;
    }

    private static string ValidateGroupName(string groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName))
            throw new InvalidDataException("Hosts 分组名称不能为空。");

        var trimmed = groupName.Trim();
        if (trimmed.Length > 64 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new InvalidDataException("Hosts 分组名称格式无效。");

        return trimmed;
    }

    private static List<HostMappingEntry> ValidateAndNormalizeEntries(IReadOnlyList<HostMappingEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var normalized = new List<HostMappingEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null)
                throw new InvalidDataException("Hosts 映射条目不能为空。");

            var rawIp = entry.IpAddress?.Trim() ?? string.Empty;
            if (rawIp.Length == 0 || rawIp.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !IPAddress.TryParse(rawIp, out var parsedIp))
                throw new InvalidDataException($"无效的 IP 地址：{entry.IpAddress}");

            var hostname = entry.Hostname?.Trim() ?? string.Empty;
            if (!IsValidHostname(hostname))
                throw new InvalidDataException($"无效的主机名：{entry.Hostname}");

            var comment = entry.Comment?.Trim() ?? string.Empty;
            if (comment.Any(c => char.IsControl(c) && c != '\t'))
                throw new InvalidDataException("Hosts 映射注释包含非法控制字符。");

            normalized.Add(new HostMappingEntry(parsedIp.ToString(), hostname, comment));
        }

        return normalized;
    }

    private static bool IsValidHostname(string hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname) || hostname.Length > 255)
            return false;
        if (hostname.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '#' or '/' or '\\' or '?' or '@'))
            return false;
        if (hostname.StartsWith('.') || hostname.EndsWith("..", StringComparison.Ordinal))
            return false;

        return Uri.CheckHostName(hostname) is UriHostNameType.Dns;
    }

    private static string MergeHostsContent(
        string existingContent,
        string groupName,
        IReadOnlyList<HostMappingEntry> entries)
    {
        var lineEnding = existingContent.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";

        var beginMarker = HostsBeginPrefix + groupName;
        var endMarker = HostsEndPrefix + groupName;

        var existingLines = SplitLines(existingContent);
        var preservedBefore = new List<string>();
        var preservedAfter = new List<string>();

        var insideTargetGroup = false;
        var foundTargetGroup = false;

        foreach (var line in existingLines)
        {
            var trimmed = line.Trim();
            if (!insideTargetGroup)
            {
                if (string.Equals(trimmed, beginMarker, StringComparison.Ordinal))
                {
                    if (foundTargetGroup)
                        throw new InvalidDataException($"Hosts 文件中存在重复的分组标记：{groupName}");
                    insideTargetGroup = true;
                    foundTargetGroup = true;
                    continue;
                }

                if (foundTargetGroup)
                    preservedAfter.Add(line);
                else
                    preservedBefore.Add(line);
            }
            else
            {
                if (string.Equals(trimmed, endMarker, StringComparison.Ordinal))
                {
                    insideTargetGroup = false;
                }
            }
        }

        if (insideTargetGroup)
            throw new InvalidDataException($"Hosts 文件中的分组标记未闭合：{groupName}");

        var outputLines = new List<string>(preservedBefore.Count + preservedAfter.Count + entries.Count + 2);
        outputLines.AddRange(preservedBefore);

        if (entries.Count > 0)
        {
            outputLines.Add(beginMarker);
            foreach (var entry in entries)
            {
                var line = string.IsNullOrEmpty(entry.Comment)
                    ? $"{entry.IpAddress} {entry.Hostname}"
                    : $"{entry.IpAddress} {entry.Hostname} # {entry.Comment}";
                outputLines.Add(line);
            }
            outputLines.Add(endMarker);
        }

        outputLines.AddRange(preservedAfter);

        if (outputLines.Count == 0)
            return string.Empty;

        return string.Join(lineEnding, outputLines) + lineEnding;
    }

    private static List<string> SplitLines(string content)
    {
        if (string.IsNullOrEmpty(content))
            return [];

        var lines = new List<string>();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            lines.Add(line);
        return lines;
    }

    private static void EnsureNoReparsePoints(string fullPath)
    {
        if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("目标 Hosts 文件为重解析点或符号链接，已拒绝操作。");

        for (var dir = new DirectoryInfo(Path.GetDirectoryName(fullPath)!); dir is not null; dir = dir.Parent)
        {
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("目标路径包含重解析点目录，已拒绝操作。");
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool IsSucceededStatus(string status) =>
        status.Contains("签到成功", StringComparison.Ordinal) ||
        status.Contains("今日已签到", StringComparison.Ordinal) ||
        status.Contains("Succeeded", StringComparison.OrdinalIgnoreCase) ||
        status.Contains("AlreadyChecked", StringComparison.OrdinalIgnoreCase);

    private static T WithFileLock<T>(string path, Func<T> operation)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\AgentLauncher-hosts-" + key);
        bool owned;
        try { owned = mutex.WaitOne(2000); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("Hosts 文件正在写入，请稍后重试。");
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static T RetrySharing<T>(Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(40); }
        }
    }
}
