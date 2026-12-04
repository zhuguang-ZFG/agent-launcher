using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class EnvCleanerService
{
    private static readonly HashSet<string> ProtectedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".claude",
        ".codex",
        "Cookies",
        "Local Storage",
        "IndexedDB",
        "Network"
    };

    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "api-hub.json",
        "api-hub.json.bak",
        "Cookies",
        "Cookies-journal"
    };

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".csproj",
        ".sln",
        ".md"
    };

    private static readonly HashSet<string> BuildCacheDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "target",
        ".pytest_cache"
    };

    private static readonly HashSet<string> WebView2CacheDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache",
        "Code Cache"
    };

    public static CleanerScanResult Scan(CleanerScanOptions? options = null)
    {
        options ??= new CleanerScanOptions();
        var now = options.UtcNow ?? DateTimeOffset.UtcNow;
        var minAgeDays = Math.Max(0, options.MinAgeDays);
        var cutoff = now - TimeSpan.FromDays(minAgeDays);

        var candidates = new List<CleanerCandidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.IncludeTempSafe)
        {
            var tempRoots = options.TempRoots ?? [Path.GetTempPath()];
            ScanTempRoots(tempRoots, cutoff, candidates, seenPaths);
        }

        if (options.IncludeBuildCache && options.WorkspaceRoots is { Count: > 0 } workspaceRoots)
        {
            ScanWorkspaceRoots(workspaceRoots, cutoff, candidates, seenPaths);
        }

        if (options.IncludeBrowserCache)
        {
            var webView2Roots = options.WebView2Roots ?? GetDefaultWebView2Roots();
            ScanWebView2Roots(webView2Roots, candidates, seenPaths);
        }

        var totalBytes = candidates.Sum(static item => item.EstimatedBytes);
        return new CleanerScanResult(now, totalBytes, candidates);
    }

    public static CleanerExecuteResult Execute(IReadOnlyList<CleanerCandidate>? selected, bool dryRun = false)
    {
        if (selected is null || selected.Count == 0)
            return new CleanerExecuteResult(0, 0, 0, [], dryRun);

        var deletedFiles = 0;
        var freedBytes = 0L;
        var skippedProtected = 0;
        var errors = new List<string>();

        foreach (var candidate in selected)
        {
            if (candidate is null || !candidate.Selected)
                continue;

            var fullPath = NormalizePath(candidate.Path);
            if (string.IsNullOrEmpty(fullPath))
            {
                skippedProtected++;
                continue;
            }

            if (IsProtectedOrUnsafePath(fullPath, candidate.Level))
            {
                skippedProtected++;
                continue;
            }

            if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
                continue;

            if (HasReparsePointInPath(fullPath))
            {
                skippedProtected++;
                continue;
            }

            if (dryRun)
            {
                var (bytes, files, blocked) = MeasureSafeDirectory(fullPath, candidate.Level);
                deletedFiles += files;
                freedBytes += bytes;
                skippedProtected += blocked;
                continue;
            }

            DeleteDirectorySafely(fullPath, candidate.Level, ref deletedFiles, ref freedBytes, ref skippedProtected, errors);
        }

        return new CleanerExecuteResult(deletedFiles, freedBytes, skippedProtected, errors, dryRun);
    }

    internal static bool IsProtectedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;

        if (ProtectedDirectoryNames.Contains(name) || ProtectedFileNames.Contains(name))
            return true;

        var ext = Path.GetExtension(name);
        return !string.IsNullOrEmpty(ext) && ProtectedExtensions.Contains(ext);
    }

    internal static bool IsReparsePoint(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static void ScanTempRoots(
        IEnumerable<string> tempRoots,
        DateTimeOffset cutoff,
        List<CleanerCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in tempRoots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            IEnumerable<DirectoryInfo> directories;
            try
            {
                directories = rootInfo.EnumerateDirectories();
            }
            catch (Exception ex) when (IsIoOrAccess(ex))
            {
                continue;
            }

            foreach (var dir in directories)
            {
                if (IsReparsePoint(dir) || IsProtectedName(dir.Name))
                    continue;

                var isTestTemp = dir.Name.StartsWith("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase);
                var isExpiredTemp = dir.Name.StartsWith("AgentLauncher-", StringComparison.OrdinalIgnoreCase)
                                    || dir.Name.StartsWith("tmp", StringComparison.OrdinalIgnoreCase);

                if (!isTestTemp && !isExpiredTemp)
                    continue;

                var lastModified = SafeLastWriteUtc(dir);
                if (lastModified > cutoff)
                    continue;

                if (!seenPaths.Add(dir.FullName))
                    continue;

                var (bytes, count, _) = MeasureSafeDirectory(dir.FullName, CleanerLevel.TempSafe);
                if (count == 0 && bytes == 0 && DirectoryIsEmpty(dir))
                {
                    candidates.Add(CreateCandidate(
                        CleanerLevel.TempSafe,
                        "临时测试与过期目录",
                        dir.FullName,
                        0,
                        0,
                        lastModified));
                    continue;
                }

                if (count > 0)
                {
                    candidates.Add(CreateCandidate(
                        CleanerLevel.TempSafe,
                        "临时测试与过期目录",
                        dir.FullName,
                        bytes,
                        count,
                        lastModified));
                }
            }
        }
    }

    private static void ScanWorkspaceRoots(
        IEnumerable<string> workspaceRoots,
        DateTimeOffset cutoff,
        List<CleanerCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in workspaceRoots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            ScanWorkspaceDirectoryRecursive(rootInfo, cutoff, candidates, seenPaths);
        }
    }

    private static void ScanWorkspaceDirectoryRecursive(
        DirectoryInfo current,
        DateTimeOffset cutoff,
        List<CleanerCandidate> candidates,
        HashSet<string> seenPaths)
    {
        if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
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

            if (BuildCacheDirectoryNames.Contains(dir.Name))
            {
                var lastModified = GetEffectiveLastModifiedUtc(dir);
                if (lastModified <= cutoff && !ContainsProtectedEntries(dir) && seenPaths.Add(dir.FullName))
                {
                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName, CleanerLevel.BuildCache);
                    if (count > 0 || DirectoryIsEmpty(dir))
                    {
                        candidates.Add(CreateCandidate(
                            CleanerLevel.BuildCache,
                            "构建缓存 (" + dir.Name + ")",
                            dir.FullName,
                            bytes,
                            count,
                            lastModified));
                    }
                }
                continue;
            }

            ScanWorkspaceDirectoryRecursive(dir, cutoff, candidates, seenPaths);
        }
    }

    private static void ScanWebView2Roots(
        IEnumerable<string> webView2Roots,
        List<CleanerCandidate> candidates,
        HashSet<string> seenPaths)
    {
        foreach (var rawRoot in webView2Roots)
        {
            var root = NormalizePath(rawRoot);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            var rootInfo = new DirectoryInfo(root);
            if (IsReparsePoint(rootInfo) || HasReparsePointInPath(root))
                continue;

            ScanWebView2DirectoryRecursive(rootInfo, candidates, seenPaths, depth: 0);
        }
    }

    private static void ScanWebView2DirectoryRecursive(
        DirectoryInfo current,
        List<CleanerCandidate> candidates,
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

            if (WebView2CacheDirectoryNames.Contains(dir.Name))
            {
                if (seenPaths.Add(dir.FullName))
                {
                    var (bytes, count, _) = MeasureSafeDirectory(dir.FullName, CleanerLevel.BrowserCache);
                    if (count > 0)
                    {
                        candidates.Add(CreateCandidate(
                            CleanerLevel.BrowserCache,
                            "浏览器缓存 (" + dir.Name + ")",
                            dir.FullName,
                            bytes,
                            count,
                            GetEffectiveLastModifiedUtc(dir)));
                    }
                }
                continue;
            }

            ScanWebView2DirectoryRecursive(dir, candidates, seenPaths, depth + 1);
        }
    }

    private static IReadOnlyList<string> GetDefaultWebView2Roots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return [];

        return
        [
            Path.Combine(localAppData, "AgentLauncher", "EBWebView"),
            Path.Combine(localAppData, "AgentLauncher", "WebView2")
        ];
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
                    if (IsReparsePoint(file) || IsProtectedName(file.Name))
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

    private static (long Bytes, int Files, int Blocked) MeasureSafeDirectory(string rootPath, CleanerLevel level)
    {
        var root = new DirectoryInfo(rootPath);
        if (!root.Exists || IsReparsePoint(root) || IsProtectedOrUnsafePath(root.FullName, level))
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
                    if (IsReparsePoint(file) || IsProtectedFileForLevel(file.Name, level))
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
        CleanerLevel level,
        ref int deletedFiles,
        ref long freedBytes,
        ref int skippedProtected,
        List<string> errors)
    {
        var root = new DirectoryInfo(rootPath);
        if (!root.Exists)
            return;

        if (IsReparsePoint(root) || IsProtectedOrUnsafePath(root.FullName, level))
        {
            skippedProtected++;
            return;
        }

        DeleteDirectoryContentsRecursive(root, level, isRoot: true, ref deletedFiles, ref freedBytes, ref skippedProtected, errors);
    }

    private static bool DeleteDirectoryContentsRecursive(
        DirectoryInfo current,
        CleanerLevel level,
        bool isRoot,
        ref int deletedFiles,
        ref long freedBytes,
        ref int skippedProtected,
        List<string> errors)
    {
        if (IsReparsePoint(current) || ProtectedDirectoryNames.Contains(current.Name))
        {
            skippedProtected++;
            return false;
        }

        var canRemoveDirectory = true;

        IEnumerable<FileInfo> files;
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
            if (IsReparsePoint(file) || IsProtectedFileForLevel(file.Name, level))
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
                errors.Add($"删除文件失败 {file.FullName}: {ex.Message}");
            }
        }

        IEnumerable<DirectoryInfo> subdirs;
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
            if (!DeleteDirectoryContentsRecursive(sub, level, isRoot: false, ref deletedFiles, ref freedBytes, ref skippedProtected, errors))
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
                if (isRoot)
                    errors.Add($"删除目录失败 {current.FullName}: {ex.Message}");
                return false;
            }
        }

        return canRemoveDirectory;
    }

    private static bool IsProtectedFileForLevel(string fileName, CleanerLevel level)
    {
        if (ProtectedFileNames.Contains(fileName))
            return true;

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext))
            return false;

        // In user repos / build caches / temp folders, never delete source/project/doc files
        if (level == CleanerLevel.BuildCache || level == CleanerLevel.TempSafe)
            return ProtectedExtensions.Contains(ext);

        return ProtectedExtensions.Contains(ext);
    }

    private static bool IsProtectedOrUnsafePath(string fullPath, CleanerLevel level)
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
        if (IsProtectedFileForLevel(leafName, level))
            return true;

        return false;
    }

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
                // Ignore unreadable entries during timestamp calculation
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

    private static CleanerCandidate CreateCandidate(
        CleanerLevel level,
        string category,
        string path,
        long estimatedBytes,
        int fileCount,
        DateTimeOffset lastModifiedUtc)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..12];
        return new CleanerCandidate(
            Id: $"{level}-{hash}",
            Level: level,
            Category: category,
            Path: path,
            EstimatedBytes: estimatedBytes,
            FileCount: fileCount,
            LastModifiedUtc: lastModifiedUtc,
            Selected: true);
    }

    private static bool IsIoOrAccess(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
