using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class SystemOpsChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("H2.5 proxy kernel discovery finds mihomo and sing-box in temp dirs and skips non-matching files", () =>
        {
            var root = CreateTempTestRoot();
            try
            {
                var dirA = Path.Combine(root, "dirA");
                var dirB = Path.Combine(root, "dirB");
                Directory.CreateDirectory(dirA);
                Directory.CreateDirectory(dirB);

                var mihomoPath = Path.Combine(dirA, "mihomo.exe");
                var singBoxPath = Path.Combine(dirB, "sing-box.exe");
                var otherPath = Path.Combine(dirA, "other.exe");
                File.WriteAllBytes(mihomoPath, []);
                File.WriteAllBytes(singBoxPath, []);
                File.WriteAllBytes(otherPath, []);

                var missingDir = Path.Combine(root, "missing");
                var kernels = SystemOpsService.DiscoverProxyKernels([dirA, dirA, dirB, missingDir]);

                Require(kernels.Count == 2, $"expected 2 kernels, got {kernels.Count}");
                Require(kernels.Any(k => k.Name == "mihomo" && k.Kind == "mihomo" && string.Equals(k.ExecutablePath, mihomoPath, StringComparison.OrdinalIgnoreCase)), "mihomo kernel discovered");
                Require(kernels.Any(k => k.Name == "sing-box" && k.Kind == "sing-box" && string.Equals(k.ExecutablePath, singBoxPath, StringComparison.OrdinalIgnoreCase)), "sing-box kernel discovered");
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        });

        test("H2.6 hosts group preview/apply preserves user lines, updates group, and creates .bak backup", () =>
        {
            var root = CreateTempTestRoot();
            try
            {
                var hostsPath = Path.Combine(root, "hosts");
                File.WriteAllText(hostsPath, "127.0.0.1 localhost\n# user custom comment\n10.0.0.1 custom.internal\n");

                var entries = new HostMappingEntry[]
                {
                    new("127.0.0.1", "api.local.test", "dev gateway"),
                    new("::1", "v6.local.test")
                };

                var preview = SystemOpsService.PreviewHostsGroup(hostsPath, "dev-group", entries);
                Require(preview.Contains("127.0.0.1 localhost", StringComparison.Ordinal), "preview preserves localhost");
                Require(preview.Contains("# user custom comment", StringComparison.Ordinal), "preview preserves user comment");
                Require(preview.Contains("# BEGIN AGENT-LAUNCHER HOSTS:dev-group", StringComparison.Ordinal), "preview has begin marker");
                Require(preview.Contains("127.0.0.1 api.local.test # dev gateway", StringComparison.Ordinal), "preview has formatted entry");
                Require(preview.Contains("::1 v6.local.test", StringComparison.Ordinal), "preview has ipv6 entry");
                Require(preview.Contains("# END AGENT-LAUNCHER HOSTS:dev-group", StringComparison.Ordinal), "preview has end marker");
                Require(!File.Exists(hostsPath + ".bak"), "preview does not modify disk");

                SystemOpsService.ApplyHostsGroup(hostsPath, "dev-group", entries);
                Require(File.Exists(hostsPath + ".bak"), "apply creates .bak backup");
                var applied = File.ReadAllText(hostsPath);
                Require(applied.Contains("10.0.0.1 custom.internal", StringComparison.Ordinal), "apply preserves user line");
                Require(applied.Contains("127.0.0.1 api.local.test # dev gateway", StringComparison.Ordinal), "apply writes group entry");

                // Update existing group and add second group without clobbering first or user lines.
                SystemOpsService.ApplyHostsGroup(hostsPath, "dev-group", [new HostMappingEntry("127.0.0.2", "api2.local.test")]);
                SystemOpsService.ApplyHostsGroup(hostsPath, "extra-group", [new HostMappingEntry("192.168.1.50", "nas.local.test")]);

                var updated = File.ReadAllText(hostsPath);
                Require(!updated.Contains("api.local.test", StringComparison.Ordinal), "old group entry replaced");
                Require(updated.Contains("127.0.0.2 api2.local.test", StringComparison.Ordinal), "new group entry present");
                Require(updated.Contains("192.168.1.50 nas.local.test", StringComparison.Ordinal), "second group entry present");
                Require(updated.Contains("10.0.0.1 custom.internal", StringComparison.Ordinal), "user line still preserved");
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        });

        test("H2.6 hosts group rejects invalid IP, invalid hostname, and invalid group name", () =>
        {
            var root = CreateTempTestRoot();
            try
            {
                var hostsPath = Path.Combine(root, "hosts");
                File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");

                Reject(() => SystemOpsService.PreviewHostsGroup(hostsPath, "dev", [new HostMappingEntry("999.999.1.1", "valid.example")]));
                Reject(() => SystemOpsService.PreviewHostsGroup(hostsPath, "dev", [new HostMappingEntry("not-an-ip", "valid.example")]));
                Reject(() => SystemOpsService.ApplyHostsGroup(hostsPath, "dev", [new HostMappingEntry("127.0.0.1", "bad host/name")]));
                Reject(() => SystemOpsService.ApplyHostsGroup(hostsPath, "bad group", [new HostMappingEntry("127.0.0.1", "valid.example")]));
                Reject(() => SystemOpsService.ApplyHostsGroup("relative\\hosts", "dev", [new HostMappingEntry("127.0.0.1", "valid.example")]));

                var unchanged = File.ReadAllText(hostsPath);
                Require(unchanged == "127.0.0.1 localhost\n", "invalid requests leave hosts file untouched");
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        });

        test("H2.6 unified schedule summary counts pending check-ins and formats Chinese summary", () =>
        {
            var settings = new HubAutoCheckInSettings
            {
                Enabled = true,
                IntervalMinutes = 180,
                CheckInOnStartup = true
            };

            var now = DateTimeOffset.UtcNow;
            var accounts = new[]
            {
                new HubAccount { Name = "done-today", Enabled = true, LastStatus = "签到成功", LastCheckedAt = now },
                new HubAccount { Name = "pending-1", Enabled = true, LastStatus = "未检查", LastCheckedAt = null },
                new HubAccount { Name = "pending-yesterday", Enabled = true, LastStatus = "签到成功", LastCheckedAt = now.AddDays(-1) },
                new HubAccount { Name = "disabled", Enabled = false, LastStatus = "未检查", LastCheckedAt = null }
            };

            var summary = SystemOpsService.SummarizeSchedule(settings, accounts, dueFlashcards: 7, cleanerCandidates: 4);
            Require(summary.AutoCheckInEnabled, "auto check-in enabled");
            Require(summary.PendingCheckInCount == 2, $"expected 2 pending check-ins, got {summary.PendingCheckInCount}");
            Require(summary.DueFlashcardCount == 7, "due flashcard count");
            Require(summary.CleanerCandidateCount == 4, "cleaner candidate count");
            Require(summary.SummaryText.Contains("自动签到已开启", StringComparison.Ordinal), "summary mentions enabled check-in");
            Require(summary.SummaryText.Contains("待签到账号 2 个", StringComparison.Ordinal), "summary mentions pending count");
            Require(summary.SummaryText.Contains("待复习闪卡 7 张", StringComparison.Ordinal), "summary mentions flashcards");
            Require(summary.SummaryText.Contains("可清理项 4 项", StringComparison.Ordinal), "summary mentions cleaner");

            var disabledSummary = SystemOpsService.SummarizeSchedule(
                new HubAutoCheckInSettings { Enabled = false },
                accounts,
                dueFlashcards: 0,
                cleanerCandidates: 0);
            Require(!disabledSummary.AutoCheckInEnabled, "auto check-in disabled");
            Require(disabledSummary.SummaryText.Contains("自动签到未开启", StringComparison.Ordinal), "summary mentions disabled check-in");
        });
    }

    private static string CreateTempTestRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-sysops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }

        throw new InvalidOperationException("Expected action to throw.");
    }
}
