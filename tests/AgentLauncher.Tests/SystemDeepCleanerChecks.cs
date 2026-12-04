using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class SystemDeepCleanerChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("SDC01 scans all 8 categories and defaults LargeInstallers/WindowsUpdateCache to Selected=false", () =>
        {
            var root = CreateTempFixtureRoot("scan8");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-14).UtcDateTime;

                var tempRoot = Path.Combine(root, "temp");
                var crashRoot = Path.Combine(root, "crash");
                var wuRoot = Path.Combine(root, "wu");
                var thumbRoot = Path.Combine(root, "thumb");
                var devRoot = Path.Combine(root, "dev");
                var browserRoot = Path.Combine(root, "browser");
                var largeRoot = Path.Combine(root, "downloads");
                var emptyRoot = Path.Combine(root, "empty-scan");

                var staleTempFile = Path.Combine(tempRoot, "stale.tmp");
                var crashDumpFile = Path.Combine(crashRoot, "app.dmp");
                var wuFile = Path.Combine(wuRoot, "update.cab");
                var thumbFile = Path.Combine(thumbRoot, "thumbcache_256.db");
                var devPkgFile = Path.Combine(devRoot, "pkg-cache", "pkg.nupkg");
                var browserCacheFile = Path.Combine(browserRoot, "Default", "Cache", "data_0");
                var largeInstallerFile = Path.Combine(largeRoot, "setup.exe");
                var emptySubdir = Path.Combine(emptyRoot, "abandoned-folder");

                WriteSizedFile(staleTempFile, 128, staleTime);
                WriteSizedFile(crashDumpFile, 256, staleTime);
                WriteSizedFile(wuFile, 512, staleTime);
                WriteSizedFile(thumbFile, 384, staleTime);
                WriteSizedFile(devPkgFile, 640, staleTime);
                Directory.SetLastWriteTimeUtc(Path.Combine(devRoot, "pkg-cache"), staleTime);
                WriteSizedFile(browserCacheFile, 200, staleTime);
                WriteSizedFile(largeInstallerFile, 4096, staleTime);
                Directory.CreateDirectory(emptySubdir);
                Directory.SetLastWriteTimeUtc(emptySubdir, staleTime);

                var result = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                {
                    TempRoots = [tempRoot],
                    CrashDumpRoots = [crashRoot],
                    WindowsUpdateRoots = [wuRoot],
                    ThumbnailCacheRoots = [thumbRoot],
                    DevCacheRoots = [devRoot],
                    BrowserCacheRoots = [browserRoot],
                    LargeFileRoots = [largeRoot],
                    EmptyDirRoots = [emptyRoot],
                    LargeFileThresholdBytes = 2048,
                    MinAgeDays = 7,
                    UtcNow = now
                });

                var categories = result.Candidates.Select(c => c.Category).ToHashSet();
                foreach (DeepCleanCategory cat in Enum.GetValues<DeepCleanCategory>())
                    Assert(categories.Contains(cat), $"missing category in ScanDeep: {cat}");

                var largeCandidate = result.Candidates.Single(c => c.Category == DeepCleanCategory.LargeInstallers);
                var wuCandidate = result.Candidates.Single(c => c.Category == DeepCleanCategory.WindowsUpdateCache);
                Assert(!largeCandidate.Selected, "LargeInstallers must default to Selected=false");
                Assert(!wuCandidate.Selected, "WindowsUpdateCache must default to Selected=false");

                foreach (var safeCandidate in result.Candidates.Where(c => c.Category is not (DeepCleanCategory.LargeInstallers or DeepCleanCategory.WindowsUpdateCache)))
                    Assert(safeCandidate.Selected, $"safe category {safeCandidate.Category} should default to Selected=true");

                var expectedTotal = 128L + 256 + 512 + 384 + 640 + 200 + 4096;
                var expectedSelected = 128L + 256 + 384 + 640 + 200;
                Assert(result.TotalBytes == expectedTotal, $"unexpected TotalBytes: {result.TotalBytes}");
                Assert(result.SelectedBytes == expectedSelected, $"unexpected SelectedBytes: {result.SelectedBytes}");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC02 protects browser Cookies, Login Data, Local Storage, IndexedDB, .git, source files and api-hub.json", () =>
        {
            var root = CreateTempFixtureRoot("protect");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-20).UtcDateTime;

                var browserRoot = Path.Combine(root, "browser", "Default");
                var cacheDir = Path.Combine(browserRoot, "Cache");
                var cookiesDir = Path.Combine(browserRoot, "Cookies");
                var loginDir = Path.Combine(browserRoot, "Login Data");
                var lsDir = Path.Combine(browserRoot, "Local Storage");
                var idbDir = Path.Combine(browserRoot, "IndexedDB");
                var gitDir = Path.Combine(root, "temp", "repo", ".git");
                var apiHub = Path.Combine(root, "temp", "api-hub.json");
                var csFile = Path.Combine(root, "temp", "Program.cs");

                WriteSizedFile(Path.Combine(cacheDir, "f_0"), 128, staleTime);
                WriteSizedFile(Path.Combine(cookiesDir, "Cookies"), 128, staleTime);
                WriteSizedFile(Path.Combine(loginDir, "Login Data"), 128, staleTime);
                WriteSizedFile(Path.Combine(lsDir, "leveldb.log"), 128, staleTime);
                WriteSizedFile(Path.Combine(idbDir, "000001.ldb"), 128, staleTime);
                WriteSizedFile(Path.Combine(gitDir, "HEAD"), 64, staleTime);
                WriteSizedFile(apiHub, 64, staleTime);
                WriteSizedFile(csFile, 64, staleTime);

                var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                {
                    TempRoots = [Path.Combine(root, "temp")],
                    CrashDumpRoots = [],
                    WindowsUpdateRoots = [],
                    ThumbnailCacheRoots = [],
                    DevCacheRoots = [],
                    BrowserCacheRoots = [Path.Combine(root, "browser")],
                    LargeFileRoots = [],
                    EmptyDirRoots = [],
                    MinAgeDays = 7,
                    UtcNow = now
                });

                var scannedPaths = scan.Candidates.Select(c => Path.GetFullPath(c.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert(scannedPaths.Contains(Path.GetFullPath(cacheDir)), "browser Cache should be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(cookiesDir)), "Cookies must not be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(loginDir)), "Login Data must not be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(lsDir)), "Local Storage must not be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(idbDir)), "IndexedDB must not be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(apiHub)), "api-hub.json must not be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(csFile)), ".cs source file must not be scanned");

                var forged = new List<DeepCleanCandidate>(scan.Candidates)
                {
                    new("forged-cookies", DeepCleanCategory.BrowserCache, "forged", cookiesDir, 128, 1, now),
                    new("forged-login", DeepCleanCategory.BrowserCache, "forged", loginDir, 128, 1, now),
                    new("forged-ls", DeepCleanCategory.BrowserCache, "forged", lsDir, 128, 1, now),
                    new("forged-idb", DeepCleanCategory.BrowserCache, "forged", idbDir, 128, 1, now),
                    new("forged-git", DeepCleanCategory.SystemTemp, "forged", gitDir, 64, 1, now),
                    new("forged-apihub", DeepCleanCategory.SystemTemp, "forged", apiHub, 64, 1, now),
                    new("forged-cs", DeepCleanCategory.SystemTemp, "forged", csFile, 64, 1, now)
                };

                var exec = SystemDeepCleanerService.ExecuteDeepClean(forged, dryRun: false);
                Assert(exec.SkippedProtected >= 7, $"expected >= 7 protected skips, got {exec.SkippedProtected}");
                Assert(File.Exists(Path.Combine(cookiesDir, "Cookies")), "Cookies must survive");
                Assert(File.Exists(Path.Combine(loginDir, "Login Data")), "Login Data must survive");
                Assert(File.Exists(Path.Combine(lsDir, "leveldb.log")), "Local Storage must survive");
                Assert(File.Exists(Path.Combine(idbDir, "000001.ldb")), "IndexedDB must survive");
                Assert(File.Exists(Path.Combine(gitDir, "HEAD")), ".git must survive");
                Assert(File.Exists(apiHub), "api-hub.json must survive");
                Assert(File.Exists(csFile), "Program.cs must survive");
                Assert(!Directory.Exists(cacheDir), "browser Cache should be deleted");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC03 cleans empty directories, skips reparse points, and distinguishes dryRun vs real delete", () =>
        {
            var root = CreateTempFixtureRoot("exec");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-15).UtcDateTime;

                var tempRoot = Path.Combine(root, "temp");
                var emptyRoot = Path.Combine(root, "empty");
                var largeRoot = Path.Combine(root, "downloads");
                var junctionTarget = Path.Combine(root, "real-target");
                var junctionTargetFile = Path.Combine(junctionTarget, "keep.txt");

                var staleTempFile = Path.Combine(tempRoot, "old.log");
                var emptyDir = Path.Combine(emptyRoot, "unused-dir");
                var nonEmptyDir = Path.Combine(emptyRoot, "active-dir");
                var largeFile = Path.Combine(largeRoot, "big.iso");

                WriteSizedFile(staleTempFile, 512, staleTime);
                Directory.CreateDirectory(emptyDir);
                Directory.SetLastWriteTimeUtc(emptyDir, staleTime);
                WriteSizedFile(Path.Combine(nonEmptyDir, "note.txt"), 32, staleTime);
                WriteSizedFile(largeFile, 4096, staleTime);
                WriteSizedFile(junctionTargetFile, 256, staleTime);

                var junctionPath = Path.Combine(tempRoot, "junction-dir");
                CreateJunction(junctionPath, junctionTarget);

                var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                {
                    TempRoots = [tempRoot],
                    CrashDumpRoots = [],
                    WindowsUpdateRoots = [],
                    ThumbnailCacheRoots = [],
                    DevCacheRoots = [],
                    BrowserCacheRoots = [],
                    LargeFileRoots = [largeRoot],
                    EmptyDirRoots = [emptyRoot],
                    LargeFileThresholdBytes = 2048,
                    MinAgeDays = 7,
                    UtcNow = now
                });

                Assert(!scan.Candidates.Any(c => string.Equals(Path.GetFullPath(c.Path), Path.GetFullPath(junctionPath), StringComparison.OrdinalIgnoreCase)),
                    "junction must not be scanned");
                Assert(!scan.Candidates.Any(c => string.Equals(Path.GetFullPath(c.Path), Path.GetFullPath(nonEmptyDir), StringComparison.OrdinalIgnoreCase)),
                    "non-empty dir must not be flagged as empty");
                Assert(scan.Candidates.Any(c => c.Category == DeepCleanCategory.EmptyDirectories && string.Equals(Path.GetFullPath(c.Path), Path.GetFullPath(emptyDir), StringComparison.OrdinalIgnoreCase)),
                    "empty dir should be scanned");

                var dry = SystemDeepCleanerService.ExecuteDeepClean(scan.Candidates, dryRun: true);
                Assert(dry.DryRun && dry.DeletedFiles == 1 && dry.FreedBytes == 512, "dryRun should preview only selected items");
                Assert(File.Exists(staleTempFile) && Directory.Exists(emptyDir) && File.Exists(largeFile), "dryRun must not delete anything");

                var forgedAndSelected = new List<DeepCleanCandidate>(scan.Candidates)
                {
                    new("forged-junction", DeepCleanCategory.SystemTemp, "junction", junctionPath, 256, 1, now)
                };

                var real = SystemDeepCleanerService.ExecuteDeepClean(forgedAndSelected, dryRun: false);
                Assert(!real.DryRun && real.DeletedFiles == 1 && real.FreedBytes == 512, "real run should delete selected temp file");
                Assert(real.SkippedProtected >= 1, "forged junction must be skipped");
                Assert(!File.Exists(staleTempFile), "selected temp file should be deleted");
                Assert(!Directory.Exists(emptyDir), "selected empty directory should be removed");
                Assert(File.Exists(largeFile), "unselected LargeInstallers file must remain untouched");
                Assert(File.Exists(junctionTargetFile), "file behind junction must remain untouched");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC04 runs security hygiene audit, startup inspection, and real memory summary", () =>
        {
            var root = CreateTempFixtureRoot("hygiene");
            try
            {
                var mem = SystemDeepCleanerService.GetMemoryStatusSummary();
                Assert(mem.TotalMb > 0, "TotalMb must be positive");
                Assert(mem.AvailableMb > 0 && mem.AvailableMb <= mem.TotalMb, "AvailableMb out of range");
                Assert(mem.UsedPercent > 0 && mem.UsedPercent <= 100.0, "UsedPercent out of range");

                var startupDir = Path.Combine(root, "startup");
                Directory.CreateDirectory(startupDir);
                var safeScript = Path.Combine(startupDir, "readme.txt");
                var suspiciousScript = Path.Combine(startupDir, "update.cmd");
                File.WriteAllText(safeScript, "normal note");
                File.WriteAllText(suspiciousScript, @"powershell.exe -EncodedCommand SQBFAFgA -File %TEMP%\payload.ps1");

                var report = SystemDeepCleanerService.RunSecurityHygieneAudit([startupDir]);
                Assert(report.TotalMemoryMb == mem.TotalMb, "report TotalMemoryMb mismatch");

                var flagged = report.StartupItems.FirstOrDefault(s => string.Equals(s.Name, "update.cmd", StringComparison.OrdinalIgnoreCase));
                Assert(flagged is not null && flagged.IsSuspicious, "suspicious startup script was not flagged");
                var safe = report.StartupItems.FirstOrDefault(s => string.Equals(s.Name, "readme.txt", StringComparison.OrdinalIgnoreCase));
                Assert(safe is not null && !safe.IsSuspicious, "safe startup entry should not be flagged");
                Assert(report.Warnings.Any(w => w.Contains("update.cmd", StringComparison.OrdinalIgnoreCase)), "warnings should include suspicious startup item");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC05 skips locked in-use files cleanly without reporting them as errors", () =>
        {
            var root = CreateTempFixtureRoot("locked");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-10).UtcDateTime;
                var cacheDir = Path.Combine(root, "browser", "Default", "Cache");
                var freeFile = Path.Combine(cacheDir, "free.bin");
                var lockedFile = Path.Combine(cacheDir, "journal.baj");

                WriteSizedFile(freeFile, 256, staleTime);
                WriteSizedFile(lockedFile, 128, staleTime);

                using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                    {
                        TempRoots = [],
                        CrashDumpRoots = [],
                        WindowsUpdateRoots = [],
                        ThumbnailCacheRoots = [],
                        DevCacheRoots = [],
                        BrowserCacheRoots = [Path.Combine(root, "browser")],
                        LargeFileRoots = [],
                        EmptyDirRoots = [],
                        MinAgeDays = 7,
                        UtcNow = now
                    });

                    var exec = SystemDeepCleanerService.ExecuteDeepClean(scan.Candidates, dryRun: false);
                    Assert(exec.DeletedFiles == 1 && exec.FreedBytes == 256, $"expected 1 deleted file, got {exec.DeletedFiles}");
                    Assert(exec.SkippedInUse == 1, $"expected SkippedInUse=1, got {exec.SkippedInUse}");
                    Assert(exec.Errors.Count == 0, $"locked in-use file should not be reported as error, got: {string.Join("; ", exec.Errors)}");
                    Assert(!File.Exists(freeFile) && File.Exists(lockedFile), "free file should be removed and locked file should remain");
                }
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC06 inspects top processes, protects critical PIDs, disables startup file, and reads firewall/hosts status", () =>
        {
            var root = CreateTempFixtureRoot("huorong");
            try
            {
                var procs = SystemDeepCleanerService.GetTopProcesses(10);
                Assert(procs.Count > 0, "expected at least 1 process");

                var selfKill = SystemDeepCleanerService.TryTerminateProcessSafe(Environment.ProcessId, out var selfMsg);
                Assert(!selfKill && selfMsg.Contains("禁止结束", StringComparison.Ordinal), "must block terminating current process");

                var startupFile = Path.Combine(root, "demo.cmd");
                File.WriteAllText(startupFile, "echo hi");
                var entry = new StartupEntryInfo("demo.cmd", "echo hi", startupFile, false, "");
                var disabled = SystemDeepCleanerService.DisableStartupItem(entry, out var disableMsg);
                Assert(disabled && !File.Exists(startupFile) && File.Exists(startupFile + ".disabled"), $"expected startup file disabled, msg={disableMsg}");

                var prot = SystemDeepCleanerService.InspectSystemProtection();
                Assert(prot.CustomHostsCount >= 0 && prot.NonLoopbackHosts is not null, "expected valid system protection status");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });
    }

    private static string CreateTempFixtureRoot(string tag)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AgentLauncher-tests-deepclean-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempFixtureRoot(string path)
    {
        if (!Directory.Exists(path))
            return;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    info.Delete(recursive: false);
            }
        }
        catch
        {
            // Best-effort junction cleanup
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races
        }
    }

    private static void WriteSizedFile(string path, int bytes, DateTime lastWriteUtc)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ArgumentList = { "/c", "mklink", "/J", linkPath, targetPath },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法启动 cmd.exe 创建目录联接。");

        process.WaitForExit(10_000);
        if (process.ExitCode != 0)
            throw new IOException($"创建测试目录联接失败 (exit={process.ExitCode}): {process.StandardError.ReadToEnd()}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
