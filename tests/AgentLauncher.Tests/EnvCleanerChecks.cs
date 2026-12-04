using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class EnvCleanerChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("D01 scans stale bin/obj and expired temp dirs while ignoring fresh dirs", () =>
        {
            var root = CreateTempFixtureRoot("scan");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-14).UtcDateTime;
                var freshTime = now.AddDays(-1).UtcDateTime;

                var tempRoot = Path.Combine(root, "temp");
                var workspaceRoot = Path.Combine(root, "workspaces");
                Directory.CreateDirectory(tempRoot);
                Directory.CreateDirectory(workspaceRoot);

                var staleTempDir = Path.Combine(tempRoot, "AgentLauncher-tests-old");
                var freshTempDir = Path.Combine(tempRoot, "AgentLauncher-tests-fresh");
                Directory.CreateDirectory(staleTempDir);
                Directory.CreateDirectory(freshTempDir);
                WriteSizedFile(Path.Combine(staleTempDir, "trace.log"), 128, staleTime);
                WriteSizedFile(Path.Combine(freshTempDir, "trace.log"), 128, freshTime);
                Directory.SetLastWriteTimeUtc(staleTempDir, staleTime);
                Directory.SetLastWriteTimeUtc(freshTempDir, freshTime);

                var staleBin = Path.Combine(workspaceRoot, "proj-a", "bin");
                var staleObj = Path.Combine(workspaceRoot, "proj-a", "obj");
                var freshBin = Path.Combine(workspaceRoot, "proj-b", "bin");
                Directory.CreateDirectory(staleBin);
                Directory.CreateDirectory(staleObj);
                Directory.CreateDirectory(freshBin);
                WriteSizedFile(Path.Combine(staleBin, "app.dll"), 256, staleTime);
                WriteSizedFile(Path.Combine(staleObj, "app.cache"), 64, staleTime);
                WriteSizedFile(Path.Combine(freshBin, "fresh.dll"), 256, freshTime);
                Directory.SetLastWriteTimeUtc(staleBin, staleTime);
                Directory.SetLastWriteTimeUtc(staleObj, staleTime);
                Directory.SetLastWriteTimeUtc(freshBin, freshTime);

                var result = EnvCleanerService.Scan(new CleanerScanOptions
                {
                    TempRoots = [tempRoot],
                    WorkspaceRoots = [workspaceRoot],
                    WebView2Roots = [],
                    MinAgeDays = 7,
                    UtcNow = now
                });

                var paths = result.Candidates.Select(c => Path.GetFullPath(c.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert(paths.Contains(Path.GetFullPath(staleTempDir)), "stale temp dir not scanned");
                Assert(paths.Contains(Path.GetFullPath(staleBin)), "stale bin dir not scanned");
                Assert(paths.Contains(Path.GetFullPath(staleObj)), "stale obj dir not scanned");
                Assert(!paths.Contains(Path.GetFullPath(freshTempDir)), "fresh temp dir should be ignored");
                Assert(!paths.Contains(Path.GetFullPath(freshBin)), "fresh bin dir should be ignored");
                Assert(result.TotalBytes == 128 + 256 + 64, $"unexpected total bytes: {result.TotalBytes}");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("D02 dry-run deletes nothing and reports preview counts", () =>
        {
            var root = CreateTempFixtureRoot("dryrun");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-10).UtcDateTime;

                var tempRoot = Path.Combine(root, "temp");
                var staleTempDir = Path.Combine(tempRoot, "AgentLauncher-tests-preview");
                var sampleFile = Path.Combine(staleTempDir, "dump.tmp");
                Directory.CreateDirectory(staleTempDir);
                WriteSizedFile(sampleFile, 512, staleTime);
                Directory.SetLastWriteTimeUtc(staleTempDir, staleTime);

                var scan = EnvCleanerService.Scan(new CleanerScanOptions
                {
                    TempRoots = [tempRoot],
                    WorkspaceRoots = [],
                    WebView2Roots = [],
                    MinAgeDays = 7,
                    UtcNow = now
                });

                Assert(scan.Candidates.Count == 1, "expected 1 dry-run candidate");
                var dryResult = EnvCleanerService.Execute(scan.Candidates, dryRun: true);
                Assert(dryResult.DryRun, "dry-run flag should be true");
                Assert(dryResult.DeletedFiles == 1, $"expected 1 preview file, got {dryResult.DeletedFiles}");
                Assert(dryResult.FreedBytes == 512, $"expected 512 preview bytes, got {dryResult.FreedBytes}");
                Assert(File.Exists(sampleFile), "dry-run must not delete files");

                var realResult = EnvCleanerService.Execute(scan.Candidates, dryRun: false);
                Assert(!realResult.DryRun, "real run flag should be false");
                Assert(realResult.DeletedFiles == 1, "real run should delete 1 file");
                Assert(!Directory.Exists(staleTempDir), "real run should remove empty stale temp dir");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("D03 strictly preserves .git, .claude, .codex, api-hub.json, WebView2 Cookies and Local Storage", () =>
        {
            var root = CreateTempFixtureRoot("protected");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-30).UtcDateTime;

                var workspaceRoot = Path.Combine(root, "repo");
                var gitDir = Path.Combine(workspaceRoot, ".git");
                var claudeDir = Path.Combine(workspaceRoot, ".claude");
                var codexDir = Path.Combine(workspaceRoot, ".codex");
                var apiHubFile = Path.Combine(workspaceRoot, "api-hub.json");
                var sourceFile = Path.Combine(workspaceRoot, "Program.cs");
                var nestedGitInBin = Path.Combine(workspaceRoot, "bin", ".git");

                Directory.CreateDirectory(gitDir);
                Directory.CreateDirectory(claudeDir);
                Directory.CreateDirectory(codexDir);
                Directory.CreateDirectory(nestedGitInBin);
                WriteSizedFile(Path.Combine(gitDir, "HEAD"), 32, staleTime);
                WriteSizedFile(Path.Combine(claudeDir, "settings.json"), 32, staleTime);
                WriteSizedFile(Path.Combine(codexDir, "config.toml"), 32, staleTime);
                WriteSizedFile(apiHubFile, 64, staleTime);
                WriteSizedFile(sourceFile, 64, staleTime);
                WriteSizedFile(Path.Combine(nestedGitInBin, "HEAD"), 32, staleTime);
                Directory.SetLastWriteTimeUtc(Path.Combine(workspaceRoot, "bin"), staleTime);

                var webViewRoot = Path.Combine(root, "EBWebView", "Default");
                var cacheDir = Path.Combine(webViewRoot, "Cache");
                var codeCacheDir = Path.Combine(webViewRoot, "Code Cache");
                var cookiesDir = Path.Combine(webViewRoot, "Cookies");
                var localStorageDir = Path.Combine(webViewRoot, "Local Storage");
                Directory.CreateDirectory(cacheDir);
                Directory.CreateDirectory(codeCacheDir);
                Directory.CreateDirectory(cookiesDir);
                Directory.CreateDirectory(localStorageDir);
                WriteSizedFile(Path.Combine(cacheDir, "data_0"), 200, staleTime);
                WriteSizedFile(Path.Combine(codeCacheDir, "js_0"), 100, staleTime);
                WriteSizedFile(Path.Combine(cookiesDir, "Cookies"), 128, staleTime);
                WriteSizedFile(Path.Combine(localStorageDir, "leveldb.log"), 128, staleTime);

                var scan = EnvCleanerService.Scan(new CleanerScanOptions
                {
                    TempRoots = [],
                    WorkspaceRoots = [workspaceRoot],
                    WebView2Roots = [Path.Combine(root, "EBWebView")],
                    MinAgeDays = 7,
                    UtcNow = now
                });

                var scannedPaths = scan.Candidates.Select(c => Path.GetFullPath(c.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert(scannedPaths.Contains(Path.GetFullPath(cacheDir)), "WebView2 Cache should be scanned");
                Assert(scannedPaths.Contains(Path.GetFullPath(codeCacheDir)), "WebView2 Code Cache should be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(cookiesDir)), "WebView2 Cookies must never be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(localStorageDir)), "WebView2 Local Storage must never be scanned");
                Assert(!scannedPaths.Contains(Path.GetFullPath(Path.Combine(workspaceRoot, "bin"))), "bin containing .git must not be scanned");

                // Also attempt direct Execute against explicitly forged protected candidates
                var forged = new List<CleanerCandidate>(scan.Candidates)
                {
                    new("forged-git", CleanerLevel.BuildCache, "forged", gitDir, 32, 1, now),
                    new("forged-claude", CleanerLevel.BuildCache, "forged", claudeDir, 32, 1, now),
                    new("forged-codex", CleanerLevel.BuildCache, "forged", codexDir, 32, 1, now),
                    new("forged-apihub", CleanerLevel.TempSafe, "forged", apiHubFile, 64, 1, now),
                    new("forged-cookies", CleanerLevel.BrowserCache, "forged", cookiesDir, 128, 1, now),
                    new("forged-ls", CleanerLevel.BrowserCache, "forged", localStorageDir, 128, 1, now)
                };

                var exec = EnvCleanerService.Execute(forged, dryRun: false);
                Assert(exec.SkippedProtected >= 6, $"expected >= 6 protected skips, got {exec.SkippedProtected}");
                Assert(File.Exists(Path.Combine(gitDir, "HEAD")), ".git must survive");
                Assert(File.Exists(Path.Combine(claudeDir, "settings.json")), ".claude must survive");
                Assert(File.Exists(Path.Combine(codexDir, "config.toml")), ".codex must survive");
                Assert(File.Exists(apiHubFile), "api-hub.json must survive");
                Assert(File.Exists(sourceFile), "Program.cs must survive");
                Assert(File.Exists(Path.Combine(cookiesDir, "Cookies")), "Cookies must survive");
                Assert(File.Exists(Path.Combine(localStorageDir, "leveldb.log")), "Local Storage must survive");
                Assert(!Directory.Exists(cacheDir), "WebView2 Cache should be cleaned");
                Assert(!Directory.Exists(codeCacheDir), "WebView2 Code Cache should be cleaned");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });

        test("D04 rejects and skips directory junctions (reparse points)", () =>
        {
            var root = CreateTempFixtureRoot("junction");
            try
            {
                var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var staleTime = now.AddDays(-20).UtcDateTime;

                var targetDir = Path.Combine(root, "real-target");
                var targetFile = Path.Combine(targetDir, "important.txt");
                Directory.CreateDirectory(targetDir);
                WriteSizedFile(targetFile, 256, staleTime);

                var tempRoot = Path.Combine(root, "temp");
                Directory.CreateDirectory(tempRoot);
                var junctionPath = Path.Combine(tempRoot, "AgentLauncher-tests-junction");
                CreateJunction(junctionPath, targetDir);
                Assert((new DirectoryInfo(junctionPath).Attributes & FileAttributes.ReparsePoint) != 0, "junction should have ReparsePoint attribute");

                var scan = EnvCleanerService.Scan(new CleanerScanOptions
                {
                    TempRoots = [tempRoot],
                    WorkspaceRoots = [],
                    WebView2Roots = [],
                    MinAgeDays = 7,
                    UtcNow = now
                });

                Assert(!scan.Candidates.Any(c => string.Equals(Path.GetFullPath(c.Path), Path.GetFullPath(junctionPath), StringComparison.OrdinalIgnoreCase)),
                    "junction must not be scanned as a candidate");

                var forgedJunction = new CleanerCandidate("forged-junction", CleanerLevel.TempSafe, "junction", junctionPath, 256, 1, now);
                var exec = EnvCleanerService.Execute([forgedJunction], dryRun: false);
                Assert(exec.SkippedProtected == 1, $"expected junction to be skipped, got {exec.SkippedProtected}");
                Assert(exec.DeletedFiles == 0, "junction execution must delete 0 files");
                Assert(File.Exists(targetFile), "target file behind junction must remain untouched");
            }
            finally
            {
                CleanupTempFixtureRoot(root);
            }
        });
    }

    private static string CreateTempFixtureRoot(string tag)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AgentLauncher-envcleaner-test-{tag}-{Guid.NewGuid():N}");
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
            // Best-effort junction cleanup before recursive delete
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
