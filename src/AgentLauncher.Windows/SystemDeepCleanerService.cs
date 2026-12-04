using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;
using Microsoft.Win32;

namespace AgentLauncher.Windows;

public static class SystemDeepCleanerService
{
    private static readonly HashSet<string> ProtectedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".claude",
        ".codex",
        "Cookies",
        "Login Data",
        "Local Storage",
        "IndexedDB",
        "Network"
    };

    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "api-hub.json",
        "api-hub.json.bak",
        "Cookies",
        "Cookies-journal",
        "Login Data",
        "Login Data-journal"
    };

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".csproj",
        ".sln",
        ".md"
    };

    private static readonly HashSet<string> BrowserCacheDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "ShaderCache",
        "DawnCache"
    };

    private static readonly HashSet<string> LargeInstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe",
        ".msi",
        ".iso",
        ".zip",
        ".7z"
    };

    private static readonly HashSet<string> CrashDumpExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dmp",
        ".mdmp",
        ".hdmp",
        ".wer"
    };

    public static DeepCleanScanResult ScanDeep(DeepCleanScanOptions? options = null)
    {
        options ??= new DeepCleanScanOptions();
        var now = options.UtcNow ?? DateTimeOffset.UtcNow;
        var minAgeDays = Math.Max(0, options.MinAgeDays);
        var cutoff = now - TimeSpan.FromDays(minAgeDays);
        var largeThreshold = Math.Max(1L, options.LargeFileThresholdBytes);

        var candidates = new List<DeepCleanCandidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var tempRoots = options.TempRoots ?? GetDefaultTempRoots();
        ScanTempRoots(tempRoots, cutoff, candidates, seenPaths);

        var crashRoots = options.CrashDumpRoots ?? GetDefaultCrashDumpRoots();
        ScanCrashDumpRoots(crashRoots, cutoff, candidates, seenPaths);

        var wuRoots = options.WindowsUpdateRoots ?? GetDefaultWindowsUpdateRoots();
        ScanWindowsUpdateRoots(wuRoots, cutoff, candidates, seenPaths);

        var thumbRoots = options.ThumbnailCacheRoots ?? GetDefaultThumbnailCacheRoots();
        ScanThumbnailCacheRoots(thumbRoots, cutoff, candidates, seenPaths);

        var devRoots = options.DevCacheRoots ?? GetDefaultDevCacheRoots();
        ScanDevCacheRoots(devRoots, cutoff, candidates, seenPaths);

        var browserRoots = options.BrowserCacheRoots ?? GetDefaultBrowserCacheRoots();
        ScanBrowserCacheRoots(browserRoots, candidates, seenPaths);

        var largeRoots = options.LargeFileRoots ?? GetDefaultLargeFileRoots();
        ScanLargeInstallers(largeRoots, largeThreshold, candidates, seenPaths);

        if (options.EmptyDirRoots is { Count: > 0 } emptyRoots)
        {
            ScanEmptyDirectories(emptyRoots, cutoff, candidates, seenPaths);
        }

        var totalBytes = candidates.Sum(static c => c.EstimatedBytes);
        var selectedBytes = candidates.Where(static c => c.Selected).Sum(static c => c.EstimatedBytes);
        return new DeepCleanScanResult(now, totalBytes, selectedBytes, candidates);
    }

    public static CleanerExecuteResult ExecuteDeepClean(IReadOnlyList<DeepCleanCandidate>? selected, bool dryRun = false)
    {
        if (selected is null || selected.Count == 0)
            return new CleanerExecuteResult(0, 0, 0, [], dryRun);

        var deletedFiles = 0;
        var freedBytes = 0L;
        var skippedProtected = 0;
        var skippedInUse = 0;
        var errors = new List<string>();

        foreach (var candidate in selected)
        {
            if (candidate is null || !candidate.Selected)
                continue;

            var fullPath = NormalizePath(candidate.Path);
            if (string.IsNullOrEmpty(fullPath) || IsProtectedOrUnsafePath(fullPath))
            {
                skippedProtected++;
                continue;
            }

            if (HasReparsePointInPath(fullPath))
            {
                skippedProtected++;
                continue;
            }

            if (File.Exists(fullPath))
            {
                var fileInfo = new FileInfo(fullPath);
                if (IsReparsePoint(fileInfo) || IsProtectedFile(fileInfo.Name))
                {
                    skippedProtected++;
                    continue;
                }

                if (dryRun)
                {
                    deletedFiles++;
                    freedBytes += fileInfo.Length;
                    continue;
                }

                try
                {
                    var len = fileInfo.Length;
                    if ((fileInfo.Attributes & FileAttributes.ReadOnly) != 0)
                        fileInfo.Attributes &= ~FileAttributes.ReadOnly;
                    fileInfo.Delete();
                    deletedFiles++;
                    freedBytes += len;
                }
                catch (Exception ex) when (IsIoOrAccess(ex))
                {
                    if (IsSharingOrLockViolation(ex))
                        skippedInUse++;
                    else
                        errors.Add($"删除文件失败 {fullPath}: {ex.Message}");
                }

                continue;
            }

            if (!Directory.Exists(fullPath))
                continue;

            var dirInfo = new DirectoryInfo(fullPath);
            if (IsReparsePoint(dirInfo))
            {
                skippedProtected++;
                continue;
            }

            if (dryRun)
            {
                var (bytes, files, blocked) = MeasureSafeDirectory(fullPath);
                deletedFiles += files;
                freedBytes += bytes;
                skippedProtected += blocked;
                continue;
            }

            DeleteDirectorySafely(fullPath, ref deletedFiles, ref freedBytes, ref skippedProtected, ref skippedInUse, errors);
        }

        return new CleanerExecuteResult(deletedFiles, freedBytes, skippedProtected, errors, dryRun, skippedInUse);
    }

    public static IReadOnlyList<StartupEntryInfo> InspectStartupItems(IReadOnlyList<string>? extraStartupFolders = null)
    {
        var items = new List<StartupEntryInfo>();

        InspectRegistryRunKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", items);
        InspectRegistryRunKey(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", items);

        var folders = new List<string>();
        var userStartup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (!string.IsNullOrWhiteSpace(userStartup))
            folders.Add(userStartup);
        var commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        if (!string.IsNullOrWhiteSpace(commonStartup))
            folders.Add(commonStartup);
        if (extraStartupFolders is not null)
        {
            foreach (var extra in extraStartupFolders)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                    folders.Add(extra);
            }
        }

        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawFolder in folders)
        {
            var folder = NormalizePath(rawFolder);
            if (string.IsNullOrEmpty(folder) || !seenFolders.Add(folder) || !Directory.Exists(folder))
                continue;

            var dirInfo = new DirectoryInfo(folder);
            if (IsReparsePoint(dirInfo) || HasReparsePointInPath(folder))
                continue;

            IEnumerable<FileInfo> files;
            try
            {
                files = dirInfo.EnumerateFiles();
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                continue;
            }

            foreach (var file in files)
            {
                if (IsReparsePoint(file) || string.Equals(file.Name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                    continue;

                var command = file.FullName;
                var ext = file.Extension;
                if (ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".vbs", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (file.Length <= 64 * 1024)
                        {
                            var scriptText = File.ReadAllText(file.FullName);
                            if (!string.IsNullOrWhiteSpace(scriptText))
                                command = $"{file.FullName} | {scriptText.Trim()}";
                        }
                    }
                    catch (Exception ex) when (IsIoOrAccess(ex))
                    {
                        // Ignore unreadable startup script content
                    }
                }

                var (suspicious, reason) = EvaluateStartupSuspicion(command);
                items.Add(new StartupEntryInfo(file.Name, command, folder, suspicious, reason));
            }
        }

        return items;
    }

    public static (long TotalMb, long AvailableMb, double UsedPercent) GetMemoryStatusSummary()
    {
        var status = new Native.MemoryStatus { Length = (uint)Marshal.SizeOf<Native.MemoryStatus>() };
        Native.Check(Native.GlobalMemoryStatusEx(ref status));

        var totalMb = (long)(status.TotalPhysical / (1024UL * 1024UL));
        var availableMb = (long)(status.AvailablePhysical / (1024UL * 1024UL));
        var usedPercent = status.TotalPhysical > 0
            ? Math.Clamp(Math.Round(100.0 * (status.TotalPhysical - status.AvailablePhysical) / status.TotalPhysical, 1), 0.0, 100.0)
            : 0.0;

        return (totalMb, availableMb, usedPercent);
    }

    public static SecurityHygieneReport RunSecurityHygieneAudit(IReadOnlyList<string>? extraStartupFolders = null)
    {
        var (totalMb, availableMb, usedPercent) = GetMemoryStatusSummary();
        var startupItems = InspectStartupItems(extraStartupFolders);
        var warnings = new List<string>();

        if (usedPercent >= 85.0)
            warnings.Add($"物理内存占用较高 ({usedPercent:0.0}%，可用 {availableMb} MB / 总计 {totalMb} MB)。");

        foreach (var item in startupItems.Where(static s => s.IsSuspicious))
            warnings.Add($"可疑启动项 [{item.Name}] ({item.Location}): {item.Reason}");

        var tempRoot = NormalizePath(Path.GetTempPath());
        var suspiciousProcessCount = 0;

        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    var modulePath = proc.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(modulePath))
                        continue;

                    var normalized = NormalizePath(modulePath);
                    if (string.IsNullOrEmpty(normalized))
                        continue;

                    var inTemp = (!string.IsNullOrEmpty(tempRoot) && IsUnderDirectory(normalized, tempRoot))
                                 || normalized.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase);

                    if (inTemp)
                    {
                        suspiciousProcessCount++;
                        warnings.Add($"进程从临时目录运行: {proc.ProcessName} (PID {proc.Id}) -> {normalized}");
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
                {
                    // System/protected or already-exited processes cannot be inspected; skip safely
                }
            }
        }

        return new SecurityHygieneReport(
            usedPercent,
            availableMb,
            totalMb,
            startupItems,
            suspiciousProcessCount,
            warnings);
    }

    private static void ScanTempRoots(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            try
            {
                foreach (var dir in rootInfo.EnumerateDirectories())
                {
                    if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                        continue;

                    var lastModified = GetEffectiveLastModifiedUtc(dir);
                    if (lastModified > cutoff || ContainsProtectedEntries(dir))
                        continue;

                    if (!seenPaths.Add(dir.FullName))
                        continue;

                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName);
                    if (count > 0 || DirectoryIsEmpty(dir))
                    {
                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.SystemTemp,
                            "系统临时目录",
                            dir.FullName,
                            bytes,
                            count,
                            lastModified,
                            "可安全清理的过期临时目录",
                            selected: true));
                    }
                }

                foreach (var file in rootInfo.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                        continue;

                    var lastModified = SafeLastWriteUtc(file);
                    if (lastModified > cutoff)
                        continue;

                    if (!seenPaths.Add(file.FullName))
                        continue;

                    candidates.Add(CreateCandidate(
                        DeepCleanCategory.SystemTemp,
                        "系统临时文件",
                        file.FullName,
                        file.Length,
                        1,
                        lastModified,
                        "可安全清理的过期临时文件",
                        selected: true));
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Skip unreadable root
            }
        }
    }

    private static void ScanCrashDumpRoots(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            try
            {
                foreach (var dir in rootInfo.EnumerateDirectories())
                {
                    if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                        continue;

                    var lastModified = GetEffectiveLastModifiedUtc(dir);
                    if (lastModified > cutoff || ContainsProtectedEntries(dir))
                        continue;

                    if (!seenPaths.Add(dir.FullName))
                        continue;

                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName);
                    if (count > 0)
                    {
                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.CrashDumpsAndWer,
                            "崩溃转储与 WER 报告",
                            dir.FullName,
                            bytes,
                            count,
                            lastModified,
                            "历史崩溃报告目录，清理不影响系统运行",
                            selected: true));
                    }
                }

                foreach (var file in rootInfo.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                        continue;

                    if (!CrashDumpExtensions.Contains(file.Extension))
                        continue;

                    var lastModified = SafeLastWriteUtc(file);
                    if (lastModified > cutoff || !seenPaths.Add(file.FullName))
                        continue;

                    candidates.Add(CreateCandidate(
                        DeepCleanCategory.CrashDumpsAndWer,
                        "崩溃转储文件",
                        file.FullName,
                        file.Length,
                        1,
                        lastModified,
                        "历史崩溃转储文件 (.dmp/.wer)",
                        selected: true));
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Skip unreadable root
            }
        }
    }

    private static void ScanWindowsUpdateRoots(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            try
            {
                foreach (var dir in rootInfo.EnumerateDirectories())
                {
                    if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                        continue;

                    var lastModified = GetEffectiveLastModifiedUtc(dir);
                    if (lastModified > cutoff || ContainsProtectedEntries(dir) || !seenPaths.Add(dir.FullName))
                        continue;

                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName);
                    if (count > 0)
                    {
                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.WindowsUpdateCache,
                            "Windows Update 下载缓存",
                            dir.FullName,
                            bytes,
                            count,
                            lastModified,
                            "默认不勾选：清理后待安装更新需重新下载",
                            selected: false));
                    }
                }

                foreach (var file in rootInfo.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                        continue;

                    var lastModified = SafeLastWriteUtc(file);
                    if (lastModified > cutoff || !seenPaths.Add(file.FullName))
                        continue;

                    candidates.Add(CreateCandidate(
                        DeepCleanCategory.WindowsUpdateCache,
                        "Windows Update 缓存文件",
                        file.FullName,
                        file.Length,
                        1,
                        lastModified,
                        "默认不勾选：清理后待安装更新需重新下载",
                        selected: false));
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Skip unreadable root
            }
        }
    }

    private static void ScanThumbnailCacheRoots(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            try
            {
                foreach (var file in rootInfo.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                        continue;

                    var isThumb = file.Name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase)
                                  || file.Name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase);
                    if (!isThumb)
                        continue;

                    var lastModified = SafeLastWriteUtc(file);
                    if (lastModified > cutoff || !seenPaths.Add(file.FullName))
                        continue;

                    candidates.Add(CreateCandidate(
                        DeepCleanCategory.ThumbnailCache,
                        "缩略图与图标缓存",
                        file.FullName,
                        file.Length,
                        1,
                        lastModified,
                        "Windows 资源管理器会自动重建缩略图缓存",
                        selected: true));
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Skip unreadable root
            }
        }
    }

    private static void ScanDevCacheRoots(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            try
            {
                foreach (var dir in rootInfo.EnumerateDirectories())
                {
                    if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                        continue;

                    var lastModified = GetEffectiveLastModifiedUtc(dir);
                    if (lastModified > cutoff || ContainsProtectedEntries(dir) || !seenPaths.Add(dir.FullName))
                        continue;

                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName);
                    if (count > 0)
                    {
                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.DevPackageCache,
                            $"开发包缓存 ({dir.Name})",
                            dir.FullName,
                            bytes,
                            count,
                            lastModified,
                            "包管理器缓存，后续构建时可自动重新拉取",
                            selected: true));
                    }
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Skip unreadable root
            }
        }
    }

    private static void ScanBrowserCacheRoots(
        IEnumerable<string> roots,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            ScanBrowserCacheRecursive(rootInfo, candidates, seenPaths, depth: 0);
        }
    }

    private static void ScanBrowserCacheRecursive(
        DirectoryInfo current,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths,
        int depth)
    {
        if (depth > 4 || IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
            return;

        IEnumerable<DirectoryInfo> subdirs;
        try
        {
            subdirs = current.EnumerateDirectories();
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            return;
        }

        foreach (var dir in subdirs)
        {
            if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                continue;

            if (BrowserCacheDirectoryNames.Contains(dir.Name))
            {
                if (!ContainsProtectedEntries(dir) && seenPaths.Add(dir.FullName))
                {
                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName);
                    if (count > 0)
                    {
                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.BrowserCache,
                            $"浏览器缓存 ({dir.Name})",
                            dir.FullName,
                            bytes,
                            count,
                            GetEffectiveLastModifiedUtc(dir),
                            "仅清理媒体/脚本缓存，严格保留 Cookies、登录态与本地存储",
                            selected: true));
                    }
                }
                continue;
            }

            ScanBrowserCacheRecursive(dir, candidates, seenPaths, depth + 1);
        }
    }

    private static void ScanLargeInstallers(
        IEnumerable<string> roots,
        long thresholdBytes,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootInfo);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
                    continue;

                try
                {
                    foreach (var file in current.EnumerateFiles())
                    {
                        if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                            continue;

                        if (!LargeInstallerExtensions.Contains(file.Extension) || file.Length < thresholdBytes)
                            continue;

                        if (!seenPaths.Add(file.FullName))
                            continue;

                        candidates.Add(CreateCandidate(
                            DeepCleanCategory.LargeInstallers,
                            $"大体积安装包/归档 ({file.Name})",
                            file.FullName,
                            file.Length,
                            1,
                            SafeLastWriteUtc(file),
                            "默认不勾选：请确认不再需要此安装包或压缩包后再清理",
                            selected: false));
                    }

                    foreach (var sub in current.EnumerateDirectories())
                    {
                        if (!IsReparsePoint(sub) && !ProtectedDirectoryNames.Contains(sub.Name))
                            stack.Push(sub);
                    }
                }
                catch (Exception ex) when (IsIoOrAccess(ex))
                {
                    // Skip unreadable directory
                }
            }
        }
    }

    private static void ScanEmptyDirectories(
        IEnumerable<string> roots,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            ScanEmptyDirectoriesRecursive(rootInfo, isRoot: true, cutoff, candidates, seenPaths);
        }
    }

    private static void ScanEmptyDirectoriesRecursive(
        DirectoryInfo current,
        bool isRoot,
        DateTimeOffset cutoff,
        List<DeepCleanCandidate> candidates,
        HashSet<string> seenPaths)
    {
        if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
            return;

        if (!isRoot && DirectoryIsEmpty(current))
        {
            var lastModified = SafeLastWriteUtc(current);
            if (lastModified <= cutoff && seenPaths.Add(current.FullName))
            {
                candidates.Add(CreateCandidate(
                    DeepCleanCategory.EmptyDirectories,
                    $"空目录 ({current.Name})",
                    current.FullName,
                    0,
                    0,
                    lastModified,
                    "空目录，可安全移除",
                    selected: true));
            }
            return;
        }

        IEnumerable<DirectoryInfo> subdirs;
        try
        {
            subdirs = current.EnumerateDirectories();
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            return;
        }

        foreach (var sub in subdirs)
        {
            ScanEmptyDirectoriesRecursive(sub, isRoot: false, cutoff, candidates, seenPaths);
        }
    }

    private static void InspectRegistryRunKey(
        RegistryKey hive,
        string subKeyPath,
        string displayLocation,
        List<StartupEntryInfo> items)
    {
        try
        {
            using var key = hive.OpenSubKey(subKeyPath, writable: false);
            if (key is null)
                return;

            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var command = key.GetValue(name)?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(command))
                    continue;

                var (suspicious, reason) = EvaluateStartupSuspicion(command);
                items.Add(new StartupEntryInfo(name, command, displayLocation, suspicious, reason));
            }
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            // Ignore inaccessible registry hive/key
        }
    }

    private static (bool IsSuspicious, string Reason) EvaluateStartupSuspicion(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (false, "");

        var reasons = new List<string>();

        var looksExecutableOrScript = command.Contains(".exe", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".bat", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".cmd", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".ps1", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".vbs", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".js", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".wsh", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".wsf", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".lnk", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".scr", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".msi", StringComparison.OrdinalIgnoreCase)
            || command.Contains(".hta", StringComparison.OrdinalIgnoreCase)
            || command.Contains("powershell", StringComparison.OrdinalIgnoreCase)
            || command.Contains("pwsh", StringComparison.OrdinalIgnoreCase)
            || command.Contains("wscript", StringComparison.OrdinalIgnoreCase)
            || command.Contains("cscript", StringComparison.OrdinalIgnoreCase)
            || command.Contains("mshta", StringComparison.OrdinalIgnoreCase)
            || command.Contains("rundll32", StringComparison.OrdinalIgnoreCase);

        if (looksExecutableOrScript
            && (command.Contains(@"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase)
                || command.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)
                || command.Contains("%TEMP%", StringComparison.OrdinalIgnoreCase)
                || command.Contains("%TMP%", StringComparison.OrdinalIgnoreCase)))
        {
            reasons.Add("启动命令指向临时目录 (Temp)");
        }

        var hasPowerShell = command.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                            || command.Contains("pwsh", StringComparison.OrdinalIgnoreCase);
        if (hasPowerShell && (command.Contains("-enc", StringComparison.OrdinalIgnoreCase)
                              || command.Contains("-encodedcommand", StringComparison.OrdinalIgnoreCase)
                              || command.Contains("frombase64string", StringComparison.OrdinalIgnoreCase)))
        {
            reasons.Add("检测到编码后的 PowerShell 命令");
        }

        return reasons.Count > 0
            ? (true, string.Join("；", reasons))
            : (false, "正常");
    }

    private static IReadOnlyList<string> GetDefaultTempRoots()
    {
        var roots = new List<string>();
        var userTemp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(userTemp))
            roots.Add(userTemp);

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir))
            roots.Add(Path.Combine(winDir, "Temp"));

        return roots;
    }

    private static IReadOnlyList<string> GetDefaultCrashDumpRoots()
    {
        var roots = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(Path.Combine(localAppData, "CrashDumps"));
            roots.Add(Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"));
            roots.Add(Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"));
        }

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir))
            roots.Add(Path.Combine(winDir, "Minidump"));

        return roots;
    }

    private static IReadOnlyList<string> GetDefaultWindowsUpdateRoots()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return string.IsNullOrWhiteSpace(winDir)
            ? []
            : [Path.Combine(winDir, "SoftwareDistribution", "Download")];
    }

    private static IReadOnlyList<string> GetDefaultThumbnailCacheRoots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? []
            : [Path.Combine(localAppData, "Microsoft", "Windows", "Explorer")];
    }

    private static IReadOnlyList<string> GetDefaultDevCacheRoots()
    {
        var roots = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (!string.IsNullOrWhiteSpace(userProfile))
            roots.Add(Path.Combine(userProfile, ".nuget", "packages"));
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(Path.Combine(localAppData, "NuGet", "v3-cache"));
            roots.Add(Path.Combine(localAppData, "pip", "Cache"));
        }
        if (!string.IsNullOrWhiteSpace(appData))
            roots.Add(Path.Combine(appData, "npm-cache"));

        return roots;
    }

    private static IReadOnlyList<string> GetDefaultBrowserCacheRoots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return [];

        return
        [
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "AgentLauncher", "EBWebView"),
            Path.Combine(localAppData, "AgentLauncher", "WebView2")
        ];
    }

    private static IReadOnlyList<string> GetDefaultLargeFileRoots()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile)
            ? []
            : [Path.Combine(userProfile, "Downloads")];
    }

    private static bool IsProtectedFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || ProtectedFileNames.Contains(fileName))
            return true;

        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ProtectedExtensions.Contains(ext);
    }

    private static bool IsProtectedOrUnsafePath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return true;

        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(
                Path.TrimEndingDirectorySeparator(fullPath),
                Path.TrimEndingDirectorySeparator(root),
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = fullPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (ProtectedDirectoryNames.Contains(segment) || ProtectedFileNames.Contains(segment))
                return true;
        }

        var leafName = Path.GetFileName(fullPath);
        return IsProtectedFile(leafName);
    }

    private static bool ContainsProtectedEntries(DirectoryInfo root)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            if (IsReparsePoint(dir) || ProtectedDirectoryNames.Contains(dir.Name))
                return true;

            try
            {
                foreach (var file in dir.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                        return true;
                }

                foreach (var sub in dir.EnumerateDirectories())
                {
                    if (IsReparsePoint(sub) || ProtectedDirectoryNames.Contains(sub.Name))
                        return true;
                    stack.Push(sub);
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                return true;
            }
        }

        return false;
    }

    private static (long Bytes, int Files, int Blocked) MeasureSafeDirectory(string rootPath)
    {
        var root = new DirectoryInfo(rootPath);
        if (!root.Exists || IsReparsePoint(root) || IsProtectedOrUnsafePath(root.FullName))
            return (0, 0, 1);

        var totalBytes = 0L;
        var fileCount = 0;
        var blockedCount = 0;

        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
            {
                blockedCount++;
                continue;
            }

            try
            {
                foreach (var file in current.EnumerateFiles())
                {
                    if (IsReparsePoint(file) || IsProtectedFile(file.Name))
                    {
                        blockedCount++;
                        continue;
                    }

                    fileCount++;
                    totalBytes += file.Length;
                }

                foreach (var sub in current.EnumerateDirectories())
                {
                    if (IsReparsePoint(sub) || ProtectedDirectoryNames.Contains(sub.Name))
                    {
                        blockedCount++;
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                blockedCount++;
            }
        }

        return (totalBytes, fileCount, blockedCount);
    }

    private static void DeleteDirectorySafely(
        string rootPath,
        ref int deletedFiles,
        ref long freedBytes,
        ref int skippedProtected,
        ref int skippedInUse,
        List<string> errors)
    {
        var root = new DirectoryInfo(rootPath);
        if (!root.Exists)
            return;

        if (IsReparsePoint(root) || IsProtectedOrUnsafePath(root.FullName))
        {
            skippedProtected++;
            return;
        }

        DeleteDirectoryContentsRecursive(root, isRoot: true, ref deletedFiles, ref freedBytes, ref skippedProtected, ref skippedInUse, errors);
    }

    private static bool DeleteDirectoryContentsRecursive(
        DirectoryInfo current,
        bool isRoot,
        ref int deletedFiles,
        ref long freedBytes,
        ref int skippedProtected,
        ref int skippedInUse,
        List<string> errors)
    {
        if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
        {
            skippedProtected++;
            return false;
        }

        var canRemoveDirectory = true;

        FileInfo[] files;
        try
        {
            files = current.EnumerateFiles().ToArray();
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            errors.Add($"无法读取目录文件 {current.FullName}: {ex.Message}");
            return false;
        }

        foreach (var file in files)
        {
            if (IsReparsePoint(file) || IsProtectedFile(file.Name))
            {
                skippedProtected++;
                canRemoveDirectory = false;
                continue;
            }

            try
            {
                var length = file.Length;
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                    file.Attributes &= ~FileAttributes.ReadOnly;
                file.Delete();
                deletedFiles++;
                freedBytes += length;
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                canRemoveDirectory = false;
                if (IsSharingOrLockViolation(ex))
                    skippedInUse++;
                else
                    errors.Add($"删除文件失败 {file.FullName}: {ex.Message}");
            }
        }

        DirectoryInfo[] subdirs;
        try
        {
            subdirs = current.EnumerateDirectories().ToArray();
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            errors.Add($"无法读取子目录 {current.FullName}: {ex.Message}");
            return false;
        }

        foreach (var sub in subdirs)
        {
            if (!DeleteDirectoryContentsRecursive(sub, isRoot: false, ref deletedFiles, ref freedBytes, ref skippedProtected, ref skippedInUse, errors))
                canRemoveDirectory = false;
        }

        if (canRemoveDirectory)
        {
            try
            {
                if (!IsReparsePoint(current) && !ProtectedDirectoryNames.Contains(current.Name))
                {
                    if ((current.Attributes & FileAttributes.ReadOnly) != 0)
                        current.Attributes &= ~FileAttributes.ReadOnly;
                    current.Delete(recursive: false);
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                if (isRoot && !IsSharingOrLockViolation(ex))
                    errors.Add($"删除目录失败 {current.FullName}: {ex.Message}");
                return false;
            }
        }

        return canRemoveDirectory;
    }

    private static bool IsReparsePoint(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool HasReparsePointInPath(string fullPath)
    {
        try
        {
            for (var dir = new DirectoryInfo(fullPath); dir is not null; dir = dir.Parent)
            {
                if (dir.Exists && IsReparsePoint(dir))
                    return true;
            }
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            return true;
        }

        return false;
    }

    private static DateTimeOffset GetEffectiveLastModifiedUtc(DirectoryInfo dir)
    {
        var latest = SafeLastWriteUtc(dir);
        var stack = new Stack<DirectoryInfo>();
        stack.Push(dir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (IsReparsePoint(current))
                continue;

            try
            {
                foreach (var file in current.EnumerateFiles())
                {
                    if (IsReparsePoint(file))
                        continue;
                    var ts = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
                    if (ts > latest)
                        latest = ts;
                }

                foreach (var sub in current.EnumerateDirectories())
                {
                    if (IsReparsePoint(sub))
                        continue;
                    var ts = SafeLastWriteUtc(sub);
                    if (ts > latest)
                        latest = ts;
                    stack.Push(sub);
                }
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                // Ignore unreadable entries
            }
        }

        return latest;
    }

    private static DateTimeOffset SafeLastWriteUtc(FileSystemInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            return DateTimeOffset.UtcNow;
        }
    }

    private static bool DirectoryIsEmpty(DirectoryInfo dir)
    {
        try
        {
            return !dir.EnumerateFileSystemInfos().Any();
        }
        catch (Exception ex) when (IsIoOrAccess(ex))
        {
            return false;
        }
    }

    private static bool IsUnderDirectory(string candidatePath, string parentDir)
    {
        var prefix = parentDir.EndsWith(Path.DirectorySeparatorChar)
            ? parentDir
            : parentDir + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    private static DeepCleanCandidate CreateCandidate(
        DeepCleanCategory category,
        string title,
        string path,
        long estimatedBytes,
        int fileCount,
        DateTimeOffset lastModifiedUtc,
        string riskNote,
        bool selected)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..12];
        return new DeepCleanCandidate(
            Id: $"{category}-{hash}",
            Category: category,
            Title: title,
            Path: path,
            EstimatedBytes: estimatedBytes,
            FileCount: fileCount,
            LastModifiedUtc: lastModifiedUtc,
            RiskNote: riskNote,
            Selected: selected);
    }

    private static bool IsIoOrAccess(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static bool IsSharingOrLockViolation(Exception ex)
    {
        if (ex is IOException ioEx)
        {
            var code = ioEx.HResult & 0xFFFF;
            // ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33)
            if (code is 32 or 33)
                return true;
            if (ioEx.Message.Contains("used by another process", StringComparison.OrdinalIgnoreCase)
                || ioEx.Message.Contains("正由另一进程使用", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsaiso", "svchost", "winlogon", "dwm", "fontdrvhost", "explorer",
        "Memory Compression", "sihost", "ctfmon", "taskhostw"
    };

    public static IReadOnlyList<ProcessSummaryInfo> GetTopProcesses(int topCount = 40)
    {
        var tempRoot = NormalizePath(Path.GetTempPath());
        var currentPid = Environment.ProcessId;
        var list = new List<ProcessSummaryInfo>();

        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    var memMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
                    var path = "";
                    try { path = proc.MainModule?.FileName ?? ""; }
                    catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException or NotSupportedException) { }

                    var normalized = NormalizePath(path);
                    var inTemp = !string.IsNullOrEmpty(normalized)
                        && ((!string.IsNullOrEmpty(tempRoot) && IsUnderDirectory(normalized, tempRoot))
                            || normalized.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase));
                    var isProtected = proc.Id <= 4
                        || proc.Id == currentPid
                        || CriticalProcessNames.Contains(proc.ProcessName);

                    list.Add(new ProcessSummaryInfo(
                        proc.Id,
                        proc.ProcessName,
                        memMb,
                        string.IsNullOrEmpty(normalized) ? "（系统受保护/无路径）" : normalized,
                        inTemp,
                        isProtected));
                }
                catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Process exited during enumeration
                }
            }
        }

        return list
            .OrderByDescending(static p => p.IsSuspiciousTemp)
            .ThenByDescending(static p => p.MemoryMb)
            .Take(Math.Clamp(topCount, 1, 200))
            .ToArray();
    }

    public static bool TryTerminateProcessSafe(int pid, out string message)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            message = "受保护的系统或当前启动器进程，禁止结束。";
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (CriticalProcessNames.Contains(proc.ProcessName))
            {
                message = $"进程 {proc.ProcessName} (PID {pid}) 属于 Windows 核心系统进程，已拦截结束操作。";
                return false;
            }
            var name = proc.ProcessName;
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(3000);
            message = $"已安全结束进程 {name} (PID {pid})。";
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            message = $"进程 PID {pid} 已退出或不存在。";
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            message = $"结束进程 PID {pid} 失败（权限不足或系统保护）：{ex.Message}";
            return false;
        }
    }

    public static bool DisableStartupItem(StartupEntryInfo item, out string message)
    {
        if (item.Location.StartsWith(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                if (runKey is null || runKey.GetValue(item.Name) is null)
                {
                    message = $"未在 HKCU Run 中找到启动项「{item.Name}」。";
                    return false;
                }
                var val = runKey.GetValue(item.Name);
                using var backupKey = Registry.CurrentUser.CreateSubKey(@"Software\AgentLauncher\DisabledStartupRun");
                if (val is not null) backupKey?.SetValue(item.Name, val);
                runKey.DeleteValue(item.Name, throwOnMissingValue: false);
                message = $"已禁用当前用户启动项「{item.Name}」（原键值已备份至 HKCU\\Software\\AgentLauncher\\DisabledStartupRun）。";
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                message = $"禁用注册表启动项失败：{ex.Message}";
                return false;
            }
        }

        if (File.Exists(item.Location))
        {
            try
            {
                var disabledPath = item.Location + ".disabled";
                if (File.Exists(disabledPath)) File.Delete(disabledPath);
                File.Move(item.Location, disabledPath);
                message = $"已禁用启动目录项「{item.Name}」（已重命名为 .disabled）。";
                return true;
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                message = $"禁用启动文件失败：{ex.Message}";
                return false;
            }
        }

        message = $"位置「{item.Location}」为系统级（HKLM）或只读路径，需管理员权限手动调整。";
        return false;
    }

    public static SystemProtectionStatus InspectSystemProtection()
    {
        static bool ReadFirewallProfile(string subKey)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{subKey}", writable: false);
                return key?.GetValue("EnableFirewall") is int val && val != 0;
            }
            catch { return true; }
        }

        var domainFw = ReadFirewallProfile("DomainProfile");
        var privateFw = ReadFirewallProfile("StandardProfile");
        var publicFw = ReadFirewallProfile("PublicProfile");

        var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
        var customCount = 0;
        var nonLoopback = new List<HostsEntryInfo>();
        try
        {
            if (File.Exists(hostsPath))
            {
                foreach (var raw in File.ReadLines(hostsPath))
                {
                    var line = raw.Split('#', 2)[0].Trim();
                    if (line.Length == 0) continue;
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    customCount++;
                    var ip = parts[0];
                    var loopback = ip is "127.0.0.1" or "::1" or "0.0.0.0";
                    if (!loopback)
                    {
                        foreach (var host in parts.Skip(1))
                            nonLoopback.Add(new HostsEntryInfo(ip, host, false));
                    }
                }
            }
        }
        catch { }

        return new SystemProtectionStatus(domainFw, privateFw, publicFw, customCount, nonLoopback);
    }

    public static int RestoreAllDisabledStartupItems(out string message)
    {
        var restored = 0;
        try
        {
            using var backupKey = Registry.CurrentUser.OpenSubKey(@"Software\AgentLauncher\DisabledStartupRun", writable: true);
            using var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (backupKey is not null && runKey is not null)
            {
                foreach (var name in backupKey.GetValueNames())
                {
                    var val = backupKey.GetValue(name);
                    if (val is not null)
                    {
                        runKey.SetValue(name, val);
                        backupKey.DeleteValue(name, throwOnMissingValue: false);
                        restored++;
                    }
                }
            }
        }
        catch { }

        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)
        })
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.disabled"))
                {
                    var original = file[..^".disabled".Length];
                    if (!File.Exists(original))
                    {
                        File.Move(file, original);
                        restored++;
                    }
                }
            }
            catch { }
        }

        message = restored == 0
            ? "当前没有可恢复的已禁用启动项。"
            : $"已恢复 {restored} 个之前禁用的开机启动项。";
        return restored;
    }
}
