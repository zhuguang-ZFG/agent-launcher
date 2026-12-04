using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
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
                Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(browserCacheFile)!, staleTime);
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

                Assert(!result.Candidates.Single(c => c.Category == DeepCleanCategory.DevPackageCache).Selected, "DevPackageCache must require explicit selection to preserve offline builds");
                foreach (var safeCandidate in result.Candidates.Where(c => c.Category is not (DeepCleanCategory.LargeInstallers or DeepCleanCategory.WindowsUpdateCache or DeepCleanCategory.DevPackageCache)))
                    Assert(safeCandidate.Selected, $"safe category {safeCandidate.Category} should default to Selected=true");

                var expectedTotal = 128L + 256 + 512 + 384 + 640 + 200 + 4096;
                var expectedSelected = 128L + 256 + 384 + 200;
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
                Directory.SetLastWriteTimeUtc(cacheDir, staleTime);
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
                var disabledScript = Path.Combine(startupDir, "previous.cmd.DISABLED");
                File.WriteAllText(disabledScript, "disabled by another application");

                var report = SystemDeepCleanerService.RunSecurityHygieneAudit([startupDir]);
                Assert(report.TotalMemoryMb == mem.TotalMb, "report TotalMemoryMb mismatch");

                var flagged = report.StartupItems.FirstOrDefault(s => string.Equals(s.Name, "update.cmd", StringComparison.OrdinalIgnoreCase));
                Assert(flagged is not null && flagged.IsSuspicious, "suspicious startup script was not flagged");
                var safe = report.StartupItems.FirstOrDefault(s => string.Equals(s.Name, "readme.txt", StringComparison.OrdinalIgnoreCase));
                Assert(safe is not null && !safe.IsSuspicious, "safe startup entry should not be flagged");
                Assert(report.Warnings.Any(w => w.Contains("update.cmd", StringComparison.OrdinalIgnoreCase)), "warnings should include suspicious startup item");
                Assert(report.StartupItems.All(item => !item.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) && File.Exists(disabledScript),
                    "Disabled startup files must not be shown as enabled or modified by scanning");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC05b browser cache younger than the age floor is not default-selected or deleted", () =>
        {
            var root = CreateTempFixtureRoot("fresh-cache");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var cacheDir = Path.Combine(root, "browser", "Default", "Cache");
                var freshFile = Path.Combine(cacheDir, "today.bin");
                WriteSizedFile(freshFile, 128, now.UtcDateTime);
                Directory.SetLastWriteTimeUtc(cacheDir, now.UtcDateTime);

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
                Assert(scan.Candidates.All(item => item.Category != DeepCleanCategory.BrowserCache), "fresh browser cache must not be a cleanup candidate");
                var report = SystemDeepCleanerService.ExecuteDefaultDeepClean(scan, dryRun: false);
                Assert(report.DeletedFiles == 0 && File.Exists(freshFile), "agent default clean must not delete fresh browser cache");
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
                Directory.SetLastWriteTimeUtc(cacheDir, staleTime);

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
                    var item = exec.Items.Single();
                    Assert(item.Path == cacheDir && item.Status == DeepCleanItemStatus.Partial && item.DeletedFiles == 1 && item.FreedBytes == 256
                        && item.SkippedInUse == 1 && item.Errors.Count == 0, "Per-candidate report must retain partial completion and occupied file counts");
                }
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC07 deep cleaning rejects fabricated and copied candidates outside the scan root", () =>
        {
            var root = CreateTempFixtureRoot("provenance");
            try
            {
                var tempRoot = Path.Combine(root, "scan-root");
                var scannedFile = Path.Combine(tempRoot, "old.log");
                var outside = Path.Combine(root, "outside", "keep.bin");
                var stale = DateTime.UtcNow.AddDays(-20);
                WriteSizedFile(scannedFile, 16, stale);
                WriteSizedFile(outside, 32, stale);
                var scan = SystemDeepCleanerService.ScanDeep(IsolatedOptions(tempRoot));
                var owned = scan.Candidates.Single();
                var forged = new DeepCleanCandidate("forged", DeepCleanCategory.SystemTemp, "outside", outside, 32, 1, stale);
                var copied = owned with { Path = outside };
                var result = SystemDeepCleanerService.ExecuteDeepClean([forged, copied]);
                Assert(File.Exists(outside) && File.Exists(scannedFile), "Unscanned plain file was deleted");
                Assert(result.SkippedProtected == 2 && result.DeletedFiles == 0, "Fabricated and copied candidates were not both refused");
                Assert(result.Items.Count == 2 && result.Items.All(item => item.Status == DeepCleanItemStatus.Protected && item.Path == outside && item.SkippedProtected == 1),
                    "Every refused candidate must remain identifiable in the execution report");
                var valid = SystemDeepCleanerService.ExecuteDeepClean([owned]);
                Assert(valid.DeletedFiles == 1 && !File.Exists(scannedFile), "Original scanner-owned candidate did not execute");
                Assert(valid.Items.Single() is { Status: DeepCleanItemStatus.Completed, DeletedFiles: 1, FreedBytes: 16 } completed && completed.Path == scannedFile,
                    "Completed candidate report lost the exact path or actual released bytes");
            }
            finally { CleanupTempFixtureRoot(root); }
        });

        test("SDC07 deep cleaning rejects replacement of the original scan root", () =>
        {
            var root = CreateTempFixtureRoot("replaced-root");
            try
            {
                var scanRoot = Path.Combine(root, "scan-root");
                var file = Path.Combine(scanRoot, "old.log");
                var stale = DateTime.UtcNow.AddDays(-20);
                WriteSizedFile(file, 16, stale);
                var scan = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot));
                Directory.Move(scanRoot, scanRoot + "-original");
                WriteSizedFile(file, 16, stale);
                var result = SystemDeepCleanerService.ExecuteDeepClean(scan.Candidates);
                Assert(File.Exists(file) && File.Exists(Path.Combine(scanRoot + "-original", "old.log")), "Replacement scan root was modified");
                Assert(result.DeletedFiles == 0 && result.SkippedProtected == 1, "Replaced scan root was not refused");
            }
            finally { CleanupTempFixtureRoot(root); }
        });

        foreach (var addNewFile in new[] { true, false })
        {
            test($"SDC07 directory cleaning rejects {(addNewFile ? "new" : "modified")} deep descendant files after scanning", () =>
            {
                var root = CreateTempFixtureRoot(addNewFile ? "descendant-added" : "descendant-modified");
                try
                {
                    var scanRoot = Path.Combine(root, "scan-root");
                    var candidateRoot = Path.Combine(scanRoot, "old-cache");
                    var nested = Path.Combine(candidateRoot, "nested", "deeper");
                    var original = Path.Combine(nested, "old.bin");
                    var changed = addNewFile ? Path.Combine(nested, "new.bin") : original;
                    var stale = DateTime.UtcNow.AddDays(-20);
                    WriteSizedFile(original, 16, stale);
                    Directory.SetLastWriteTimeUtc(nested, stale);
                    Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(nested)!, stale);
                    Directory.SetLastWriteTimeUtc(candidateRoot, stale);
                    var scan = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot));
                    Assert(scan.Candidates.Count == 1 && scan.Candidates[0].Path == candidateRoot, "Fixture did not scan the intended directory candidate");
                    var rootTimestamp = Directory.GetLastWriteTimeUtc(candidateRoot);
                    File.WriteAllText(changed, "new content after confirmation preview");
                    Assert(Directory.GetLastWriteTimeUtc(candidateRoot) == rootTimestamp, "Fixture changed the directory's own timestamp instead of a descendant only");
                    var result = SystemDeepCleanerService.ExecuteDeepClean(scan.Candidates);
                    Assert(File.Exists(original) && File.ReadAllText(changed) == "new content after confirmation preview", "A directory changed after scanning was deleted");
                    Assert(result.DeletedFiles == 0 && result.SkippedProtected == 1, "Changed directory was not rejected as a whole");
                }
                finally { CleanupTempFixtureRoot(root); }
            });
        }

        test("SDC11 preview and mixed execution preserve separate candidate outcomes", () =>
        {
            var root = CreateTempFixtureRoot("item-reports");
            try
            {
                var scanRoot = Path.Combine(root, "temp"); var stale = DateTime.UtcNow.AddDays(-20);
                var goodPath = Path.Combine(scanRoot, "good.bin"); var heldPath = Path.Combine(scanRoot, "held.bin");
                var ignoredPath = Path.Combine(scanRoot, "ignored.bin"); var foreignPath = Path.Combine(root, "foreign.bin");
                WriteSizedFile(goodPath, 40, stale); WriteSizedFile(heldPath, 60, stale); WriteSizedFile(ignoredPath, 80, stale); WriteSizedFile(foreignPath, 100, stale);
                var scan = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot));
                scan.Candidates.Single(item => item.Path == ignoredPath).Selected = false;
                var forged = new DeepCleanCandidate("foreign", DeepCleanCategory.SystemTemp, "foreign", foreignPath, 100, 1, stale);
                var candidates = scan.Candidates.Append(forged).ToArray();
                var preview = SystemDeepCleanerService.ExecuteDeepClean(candidates, dryRun: true);
                Assert(preview.Items.Count == 3 && preview.Items.Count(item => item.Status == DeepCleanItemStatus.Previewed) == 2
                    && preview.Items.Single(item => item.Path == foreignPath).Status == DeepCleanItemStatus.Protected,
                    "Preview must retain each selected safe/refused path and omit unselected candidates");
                Assert(File.Exists(goodPath) && File.Exists(heldPath) && preview.FreedBytes == 100, "Preview must report estimated bytes without deleting files");
                using var held = new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var result = SystemDeepCleanerService.ExecuteDeepClean(candidates);
                Assert(result.Items.Single(item => item.Path == goodPath).Status == DeepCleanItemStatus.Completed
                    && result.Items.Single(item => item.Path == heldPath).Status == DeepCleanItemStatus.InUse
                    && result.Items.Single(item => item.Path == foreignPath).Status == DeepCleanItemStatus.Protected,
                    "Mixed execution must distinguish completed, occupied, and refused paths");
                Assert(result.Items.Sum(item => item.DeletedFiles) == result.DeletedFiles && result.Items.Sum(item => item.FreedBytes) == result.FreedBytes
                    && result.Items.Sum(item => item.SkippedInUse) == result.SkippedInUse && result.Items.Sum(item => item.SkippedProtected) == result.SkippedProtected,
                    "Per-candidate counters do not reconcile to the operation totals");
                Assert(!File.Exists(goodPath) && File.Exists(heldPath) && File.Exists(ignoredPath) && File.Exists(foreignPath), "Execution changed an unselected or refused path");
            }
            finally { CleanupTempFixtureRoot(root); }
        });

        test("SDC11 disappeared candidates require original object and surviving scan-root authority", () =>
        {
            var root = CreateTempFixtureRoot("missing-report");
            try
            {
                var scanRoot = Path.Combine(root, "temp"); var stale = DateTime.UtcNow.AddDays(-20);
                var path = Path.Combine(scanRoot, "removed.bin"); WriteSizedFile(path, 40, stale);
                var owned = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot)).Candidates.Single();
                File.Delete(path);
                var copied = owned with { };
                var report = SystemDeepCleanerService.ExecuteDeepClean([owned, copied]);
                Assert(report.Items.Count == 2 && report.Items[0].Status == DeepCleanItemStatus.Missing
                    && report.Items[1].Status == DeepCleanItemStatus.Protected && report.SkippedProtected == 1
                    && report.DeletedFiles == 0 && report.FreedBytes == 0,
                    "A removed original candidate must report Missing; copied candidates must still fail authorization");
                Directory.Move(scanRoot, scanRoot + "-original"); Directory.CreateDirectory(scanRoot);
                var replacedRoot = SystemDeepCleanerService.ExecuteDeepClean([owned]);
                Assert(replacedRoot.Items.Single().Status == DeepCleanItemStatus.Protected,
                    "A missing file under a replaced scan root must not be reported as an authorized disappearance");
            }
            finally { CleanupTempFixtureRoot(root); }
        });

        test("SDC11 unreadable candidate metadata remains protected instead of missing", () =>
        {
            var root = CreateTempFixtureRoot("unreadable-report");
            DirectoryInfo? restricted = null; DirectorySecurity? originalSecurity = null;
            try
            {
                var scanRoot = Path.Combine(root, "temp"); var candidateRoot = Path.Combine(scanRoot, "old-cache");
                var path = Path.Combine(candidateRoot, "safe.bin"); var stale = DateTime.UtcNow.AddDays(-20);
                WriteSizedFile(path, 40, stale); Directory.SetLastWriteTimeUtc(candidateRoot, stale);
                var owned = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot)).Candidates.Single();
                restricted = new DirectoryInfo(candidateRoot); originalSecurity = restricted.GetAccessControl();
                var denied = restricted.GetAccessControl();
                denied.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
                restricted.SetAccessControl(denied);
                var unreadable = false;
                try { Directory.GetFileSystemEntries(candidateRoot); }
                catch (UnauthorizedAccessException) { unreadable = true; }
                Assert(unreadable, "Fixture must prevent directory metadata enumeration");
                var report = SystemDeepCleanerService.ExecuteDeepClean([owned]);
                Assert(report.Items.Single().Status == DeepCleanItemStatus.Protected && report.DeletedFiles == 0 && report.SkippedProtected == 1,
                    "A metadata read failure must fail closed and must not claim the candidate is missing");
            }
            finally
            {
                if (restricted is not null && originalSecurity is not null) restricted.SetAccessControl(originalSecurity);
                CleanupTempFixtureRoot(root);
            }
        });

#if INTEGRATION_TESTS
        test("SDC11 partial preview explicitly reports no deletion when a protected entry appears after validation", () =>
        {
            var root = CreateTempFixtureRoot("partial-preview");
            try
            {
                var scanRoot = Path.Combine(root, "temp"); var candidateRoot = Path.Combine(scanRoot, "old-cache");
                var safePath = Path.Combine(candidateRoot, "safe.bin"); var protectedPath = Path.Combine(candidateRoot, "keep.cs");
                var stale = DateTime.UtcNow.AddDays(-20); WriteSizedFile(safePath, 40, stale); Directory.SetLastWriteTimeUtc(candidateRoot, stale);
                var scan = SystemDeepCleanerService.ScanDeep(IsolatedOptions(scanRoot));
                Assert(scan.Candidates.Count == 1 && scan.Candidates[0].Path == candidateRoot, "Fixture must scan one directory");
                SystemDeepCleanerService.AfterDeepCleanVerificationForChecks = path =>
                {
                    Assert(path == candidateRoot, "Unexpected verified candidate path");
                    File.WriteAllText(protectedPath, "protected source appeared after validation");
                };
                var preview = SystemDeepCleanerService.ExecuteDeepClean(scan.Candidates, dryRun: true);
                var item = preview.Items.Single();
                Assert(item.Status == DeepCleanItemStatus.PreviewPartial && item.Message.Contains("未删除任何文件", StringComparison.Ordinal)
                    && item.DeletedFiles == 1 && item.FreedBytes == 40 && item.SkippedProtected == 1 && preview.DryRun,
                    "Partial preview must describe estimated work and explicitly state no files were deleted");
                Assert(File.Exists(safePath) && File.Exists(protectedPath), "Partial preview deleted a file");
            }
            finally
            {
                SystemDeepCleanerService.AfterDeepCleanVerificationForChecks = null;
                CleanupTempFixtureRoot(root);
            }
        });
#endif

        test("SDC08 PID-only termination refuses an unconfirmed owned fixture", () =>
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--hold", "30000" }
            }) ?? throw new IOException("Could not start isolated process fixture");
            try
            {
                var terminated = SystemDeepCleanerService.TryTerminateProcessSafe(child.Id, out _);
                Assert(!terminated && !child.HasExited, "PID-only call terminated a process without confirmed name and start time");
            }
            finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); } }
        });

        test("SDC08 termination binds the confirmed name and start time and leaves descendants running", () =>
        {
            var root = CreateTempFixtureRoot("process-identity");
            var childPidPath = Path.Combine(root, "child.pid");
            using var parent = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "--spawn-child", "30000", "30000", childPidPath }
            }) ?? throw new IOException("Could not start isolated parent fixture");
            Process? child = null;
            try
            {
                _ = parent.SafeHandle;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!File.Exists(childPidPath) && DateTime.UtcNow < deadline) Thread.Sleep(10);
                Assert(File.Exists(childPidPath), "Parent fixture did not report its child");
                child = Process.GetProcessById(int.Parse(File.ReadAllText(childPidPath), System.Globalization.CultureInfo.InvariantCulture));
                _ = child.SafeHandle;
                var snapshot = new ProcessSummaryInfo(parent.Id, parent.ProcessName, 0, parent.MainModule!.FileName!, false, false, parent.StartTime.ToUniversalTime());
                Assert(!SystemDeepCleanerService.TryTerminateProcessSafe(snapshot with { ProcessName = "different-confirmed-name" }, out _)
                    && !parent.HasExited, "Mismatched name was accepted");
                Assert(!SystemDeepCleanerService.TryTerminateProcessSafe(snapshot with { StartTimeUtc = snapshot.StartTimeUtc!.Value.AddSeconds(-1) }, out _)
                    && !parent.HasExited, "Mismatched start time was accepted");
                Assert(SystemDeepCleanerService.TryTerminateProcessSafe(snapshot, out _) && parent.HasExited, "Matching confirmed process did not exit");
                Assert(!child.HasExited, "Single-process termination also killed an unconfirmed descendant");
            }
            finally
            {
                if (child is not null) { if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); } child.Dispose(); }
                if (!parent.HasExited) { parent.Kill(); parent.WaitForExit(5000); }
                CleanupTempFixtureRoot(root);
            }
        });

        test("SDC09 firewall failures and missing values stay unknown while valid states remain distinct", () =>
        {
            var root = CreateTempFixtureRoot("firewall");
            try
            {
                var hosts = Path.Combine(root, "hosts");
                File.WriteAllText(hosts, "127.0.0.1 localhost\n");
                var failed = SystemDeepCleanerService.InspectSystemProtection(_ => throw new UnauthorizedAccessException("fixture denied"), hosts);
                Assert(failed.DomainFirewallEnabled is null && failed.PrivateFirewallEnabled is null && failed.PublicFirewallEnabled is null, "Unreadable firewall configuration was reported as enabled or disabled");
                var mixed = SystemDeepCleanerService.InspectSystemProtection(profile => profile switch { "DomainProfile" => 1, "StandardProfile" => 0, _ => null }, hosts);
                Assert(mixed.DomainFirewallEnabled == true && mixed.PrivateFirewallEnabled == false && mixed.PublicFirewallEnabled is null, "Enabled, disabled and missing states were conflated");
                var invalid = SystemDeepCleanerService.InspectSystemProtection(_ => "1", hosts);
                Assert(invalid.DomainFirewallEnabled is null, "Invalid registry type was treated as a known state");
            }
            finally { CleanupTempFixtureRoot(root); }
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
                var startupManager = new StartupItemManager(Path.Combine(root, "backups.json"), [root], new StartupItemChecks.FakeRunStore());
                var disabled = startupManager.Disable(entry, out var disableMsg);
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

    private static DeepCleanScanOptions IsolatedOptions(string tempRoot) => new()
    {
        TempRoots = [tempRoot], CrashDumpRoots = [], WindowsUpdateRoots = [], ThumbnailCacheRoots = [],
        DevCacheRoots = [], BrowserCacheRoots = [], LargeFileRoots = [], EmptyDirRoots = [], MinAgeDays = 7
    };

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
