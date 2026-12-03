#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentLauncher.Core;
using AgentLauncher.Windows;
namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunInstalledAgentsChecksAsync(string folder, Action<string, bool> check, bool capture = false)
    {
        var originalConfig = config; var originalInstalls = discoveredInstalls; var originalBook = taskBook;
        var originalDiscoveryStatus = DiscoveryStatus.Text; var originalProgress = ProgressText.Text;
        var originalDetailsVisibility = AgentDiscoveryDetails.Visibility;
        var originalScanFailed = discoveryScanFailed;
        var originalManagement = showingManagement;
        var originalReadOnly = readOnly; var originalBusy = busy; var originalClose = closeRequested;
        var wasPolling = timer.IsEnabled; var wasPumping = taskTimer.IsEnabled;
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var diskBefore = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
        var binDir = Path.GetFullPath(Path.Combine(folder, "installed-agents-bin"));
        Directory.CreateDirectory(binDir);
        foreach (var name in new[] { "omp.exe", "codex.exe", "claude.exe" }) File.WriteAllText(Path.Combine(binDir, name), "");
        var broken = Path.Combine(binDir, "qoder.cmd");
        File.WriteAllText(broken, "@echo off\necho not a launcher\n");
        var usableDir = Directory.CreateDirectory(Path.Combine(binDir, "usable")).FullName;
        var usable = Path.Combine(usableDir, "qoder.exe");
        File.Copy(Environment.ProcessPath!, usable, overwrite: true);
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, binDir, usableDir, originalPath));
        try
        {
            timer.Stop(); taskTimer.Stop(); await saveTask;
            taskBook = new()
            {
                Revision = 1,
                Tasks =
                [
                    new() { Id = Guid.NewGuid(), Revision = 1, Name = "claude 任务一", Project = Store.Root, AgentId = "claude" },
                    new() { Id = Guid.NewGuid(), Revision = 1, Name = "claude 任务二", Project = Store.Root, AgentId = "claude" },
                    new() { Id = Guid.NewGuid(), Revision = 1, Name = "codex 任务", Project = Store.Root, AgentId = "codex" }
                ]
            };
            config = new Configuration { Theme = "dark" };
            config.Draft.Project = Store.Root;
            config.Draft.Slots =
            [
                new() { AgentId = "omp", Enabled = true, Note = "保留项" },
                new() { AgentId = "omp" },
                new() { AgentId = "codex" },
                new() { AgentId = "omp", Directory = Path.Combine(folder, "keep"), Note = "已有目录" }
            ];
            readOnly = false; busy = false; closeRequested = false; ApplyTheme(); Render();
            await DiscoverCatalogAsync();
            check("UX13 discovery ignores a broken earlier wrapper and reports the working Agent command",
                discoveredInstalls.TryGetValue("qoder", out var qoderInstall) && qoderInstall.UsablePaths.FirstOrDefault() == usable
                && !qoderInstall.UsablePaths.Contains(broken, StringComparer.OrdinalIgnoreCase)
                && EnvironmentSummaryText.ToolTip is string detected && detected.Contains("Qoder", StringComparison.Ordinal)
                && detected.Contains("版本与登录状态未验证", StringComparison.Ordinal));
            var actions = BuildQuickActions();
            check("UX13 installed-agent action is available in quick actions", actions.Any(action => action.Id == "installed-agents" && action.Enabled && action.Title.Contains("补齐")));
            var surface = ReviewFind<Button>(Rail).Single(button => button.Name == "InstalledAgentsButton");
            check("UX13 one-click fill button is visible in the rail",
                surface.Visibility == Visibility.Visible && surface.IsEnabled && surface.Content as string == "补齐本机 Agent"
                && AutomationProperties.GetName(surface) == "补齐本机 Agent");
            var fill = actions.Single(action => action.Id == "installed-agents");
            var blankIds = config.Draft.Slots.Where(IsBlankSlot).Select(slot => slot.Id).ToArray();
            if (ReturnToProjectsButton.IsVisible) ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var launchBeforeFill = launchTask;
            await fill.Run();
            check("UX13 completing Agent fill on the homepage keeps the project list and result visible",
                StartPagePanel.IsVisible && !ReturnToProjectsButton.IsVisible && ProgressText.IsVisible
                && ProgressText.Text.Contains("已补齐", StringComparison.Ordinal)
                && ProgressText.Text.Contains("Qoder", StringComparison.Ordinal)
                && ReferenceEquals(launchTask, launchBeforeFill));
            check("UX13 injected CLI directory is scanned by the quick action",
                discoveredInstalls.TryGetValue("claude", out var claudeInstall)
                && claudeInstall.UsablePaths.Any(path => Path.GetFullPath(path).StartsWith(binDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            await commandCheckTask;
            var qoder = config.Draft.Slots.Single(slot => slot.AgentId == "qoder");
            check("UX13 filling the detected Agent makes its project row launchable",
                qoder.Enabled && qoder.Current.Executable.Length == 0 && IsSlotReady(qoder)
                && ReviewFind<TextBlock>(AgentChipPanel.Children.OfType<Border>().Single(row => Equals(row.Tag, qoder.Id)))
                    .Any(text => text.Text == "可以启动"));
            var filledByFrequency = blankIds.Select(id => config.Draft.Slots.Single(slot => slot.Id == id).AgentId).ToArray();
            check("UX13 task usage frequency ranks the installed-agent fill order",
                filledByFrequency.SequenceEqual(["claude", "codex"]));
            var ids = config.Draft.Slots.Select(slot => slot.AgentId).ToArray();
            check("UX13 detected agents fill blank slots without touching configured slots",
                ids.Contains("claude") && ids.Contains("codex")
                && config.Draft.Slots.Single(slot => slot.Note == "保留项").AgentId == "omp"
                && config.Draft.Slots.Single(slot => slot.Note == "已有目录").AgentId == "omp"
                && config.Draft.Slots.Single(slot => slot.Note == "已有目录").Directory == Path.Combine(folder, "keep"));
            check("UX13 discovery status names the agents that were added",
                DiscoveryStatus.Text.Contains("Claude", System.StringComparison.OrdinalIgnoreCase)
                && DiscoveryStatus.Text.Contains("Codex", System.StringComparison.OrdinalIgnoreCase)
                && DiscoveryStatus.Text.Contains("Omp", System.StringComparison.OrdinalIgnoreCase));
            var revision = config.Draft.Revision;
            var slotsAfterFill = config.Draft.Slots.Select(slot => (slot.Id, slot.AgentId, slot.Enabled)).ToArray();
            await fill.Run();
            check("UX13 repeating the action leaves the draft unchanged",
                config.Draft.Revision == revision
                && config.Draft.Slots.Select(slot => (slot.Id, slot.AgentId, slot.Enabled)).SequenceEqual(slotsAfterFill));
            readOnly = true;
            await fill.Run();
            check("UX13 read-only configuration refuses installed-agent changes", config.Draft.Revision == revision);
            readOnly = false;

            // 默认配置自带未勾选且完全空白的 codex/claude 槽位；补齐必须复用它们，
            // 不能因为旧逻辑只认 omp 槽位而新建同 Agent 的第二份配置。
            config = new Configuration { Theme = "dark" };
            config.Draft.Project = Store.Root;
            ApplyTheme(); Render();
            var codexSlotId = config.Draft.Slots.Single(slot => slot.AgentId == "codex").Id;
            var claudeSlotId = config.Draft.Slots.Single(slot => slot.AgentId == "claude").Id;
            if (AgentDiscoveryDetails.Visibility != Visibility.Visible)
                AgentDiscoveryDetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            var fillCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DependencyPropertyChangedEventHandler fillFinished = (_, _) =>
            {
                if (AgentDiscoveryFillButton.IsEnabled) fillCompleted.TrySetResult();
            };
            AgentDiscoveryFillButton.IsEnabledChanged += fillFinished;
            try
            {
                AgentDiscoveryFillButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (addingInstalledAgents) await fillCompleted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally { AgentDiscoveryFillButton.IsEnabledChanged -= fillFinished; }
            check("UX13 the discovery panel fills Agents without leaving the homepage",
                AgentDiscoveryFillButton.IsVisible && AgentDiscoveryFillButton.IsEnabled
                && StartPagePanel.IsVisible && !ReturnToProjectsButton.IsVisible
                && ProgressText.Text.Contains("已补齐", StringComparison.Ordinal));
            check("UX13 default codex and claude slots are reused instead of duplicated",
                config.Draft.Slots.Count(slot => slot.AgentId == "codex") == 1
                && config.Draft.Slots.Count(slot => slot.AgentId == "claude") == 1
                && config.Draft.Slots.Single(slot => slot.Id == codexSlotId).Enabled
                && config.Draft.Slots.Single(slot => slot.Id == claudeSlotId).Enabled);
            // The detail panel must stay reachable after applying its own fill action.
            StartPageScroll.ScrollToTop();

            var absent = CustomAgentTemplate.Create("未安装夹具", Path.Combine(binDir, "absent.exe"));
            var rejected = CustomAgentTemplate.Create("不受支持夹具", broken);
            const string privateTargetName = "private-discovery-target.exe";
            var privateTarget = Path.Combine(binDir, privateTargetName);
            if (File.Exists(privateTarget)) File.Delete(privateTarget);
            var incompleteShim = Path.Combine(binDir, "incomplete.cmd");
            File.WriteAllText(incompleteShim, $"@echo off\n\"%~dp0{privateTargetName}\" %*\n");
            var incomplete = CustomAgentTemplate.Create("安装不完整夹具", incompleteShim, ["PRIVATE_DISCOVERY_ARGUMENT"]);
            config.CustomAgents.AddRange([absent, rejected, incomplete]);
            await DiscoverCatalogAsync();
            var picker = ReviewFind<ComboBox>(AgentChipPanel).First(box => AutomationProperties.GetName(box).StartsWith("项目 Agent ", StringComparison.Ordinal));
            var choices = picker.Items.OfType<AgentChoice>().ToArray();
            check("UX13 project picker distinguishes a missing command from an unsupported launcher",
                choices.Single(choice => choice.Id == absent.Id).Label.Contains("未找到命令", StringComparison.Ordinal)
                && choices.Single(choice => choice.Id == rejected.Id).Label.Contains("命令不可用", StringComparison.Ordinal));
            if (AgentDiscoveryDetails.Visibility != Visibility.Visible)
                AgentDiscoveryDetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            check("UX13 discovery details and rescan are visible on the start page",
                AgentDiscoveryDetailsButton.IsVisible && AgentDiscoveryDetails.IsVisible && AgentDiscoveryRefreshButton.IsVisible);
            check("UX13 details show the rejection reason and a repair path without flagging a usable alternative",
                AgentDiscoveryDetailsText.Text.Contains("不受支持夹具：脚本适配未识别", StringComparison.Ordinal)
                && AgentDiscoveryDetailsText.Text.Contains("安装不完整夹具：包装脚本指向的原生程序不存在", StringComparison.Ordinal)
                && AgentDiscoveryDetailsText.Text.Contains("未找到命令：", StringComparison.Ordinal)
                && AgentDiscoveryDetailsText.Text.Contains(absent.Name, StringComparison.Ordinal)
                && AgentDiscoveryDetailsText.Text.Contains("程序与参数", StringComparison.Ordinal)
                && !AgentDiscoveryDetailsText.Text.Contains("Qoder：", StringComparison.Ordinal));
            using (var diagnostic = JsonDocument.Parse(DiagnosticText(false)))
            {
                string? CommandStatus(string id) => diagnostic.RootElement.GetProperty("Commands").EnumerateArray()
                    .Single(entry => entry.GetProperty("Agent").GetString() == id).GetProperty("Status").GetString();
                var diagnosticWithPaths = DiagnosticText(true);
                check("UX13 discovery diagnostics keep status without leaking failed paths or arguments",
                    CommandStatus(absent.Id) == "missing" && CommandStatus(incomplete.Id) == "unusable"
                    && !diagnosticWithPaths.Contains(privateTargetName, StringComparison.Ordinal)
                    && !diagnosticWithPaths.Contains("PRIVATE_DISCOVERY_ARGUMENT", StringComparison.Ordinal));
            }

            if (capture)
            {
                await commandCheckTask;
                UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(this);
                var bitmap = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(this);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(folder, "installed-agents.png"));
                encoder.Save(stream);
            }

            var revisionBeforeRescan = config.Draft.Revision;
            File.Copy(Environment.ProcessPath!, privateTarget);
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DependencyPropertyChangedEventHandler refreshFinished = (_, _) =>
            {
                if (AgentDiscoveryRefreshButton.IsEnabled) refreshed.TrySetResult();
            };
            AgentDiscoveryRefreshButton.IsEnabledChanged += refreshFinished;
            try
            {
                AgentDiscoveryRefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (discovering) await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally { AgentDiscoveryRefreshButton.IsEnabledChanged -= refreshFinished; }
            check("UX13 rescanning after an installation repair clears the reason without editing projects",
                HasDiscoveredCommand(incomplete.Id) && config.Draft.Revision == revisionBeforeRescan
                && AgentDiscoveryDetailsText.Text.Contains(incomplete.Name, StringComparison.Ordinal)
                && !AgentDiscoveryDetailsText.Text.Contains("安装不完整夹具：", StringComparison.Ordinal));

            // The configuration view retains its existing selection behavior.
            var existing = new Slot { AgentId = "omp", Enabled = true, Note = "保持原配置" };
            var requiresDirectory = new Slot { AgentId = "codex", RequiresDirectory = true };
            var directoryMode = new Slot { AgentId = "claude", DirectoryModeOverride = "shared" };
            config = new Configuration { Theme = "dark", Draft = new() { Project = Store.Root, Slots = [existing, requiresDirectory, directoryMode] } };
            Render();
            NavigateToSlot(existing.Id);
            await fill.Run();
            check("UX13 filling from configuration still selects a newly added slot",
                LegacyWorkspace.IsVisible && ConfigurationPanel.IsVisible && ReturnToProjectsButton.IsVisible
                && selectedSlotId is { } selected && selected != existing.Id
                && config.Draft.Slots.Any(slot => slot.Id == selected && slot.Enabled));
            await saveTask;
            var savedSlots = Store.Read<Configuration>(configPath)!.Draft.Slots;
            check("UX13 fill preserves unselected slots with explicit directory preferences on disk",
                JsonSerializer.Serialize(savedSlots.Single(slot => slot.Id == requiresDirectory.Id), Store.Json) == JsonSerializer.Serialize(requiresDirectory, Store.Json)
                && JsonSerializer.Serialize(savedSlots.Single(slot => slot.Id == directoryMode.Id), Store.Json) == JsonSerializer.Serialize(directoryMode, Store.Json));
        }
        finally
        {
            readOnly = originalReadOnly; busy = originalBusy; closeRequested = originalClose;
            await saveTask;
            config = originalConfig; discoveredInstalls = originalInstalls; taskBook = originalBook;
            discoveryScanFailed = originalScanFailed;
            showingManagement = originalManagement;
            if (AgentDiscoveryDetails.Visibility != originalDetailsVisibility)
                AgentDiscoveryDetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DiscoveryStatus.Text = originalDiscoveryStatus; ProgressText.Text = originalProgress;
            Environment.SetEnvironmentVariable("PATH", originalPath);
            if (diskBefore is not null) File.WriteAllBytes(configPath, diskBefore);
            else if (File.Exists(configPath)) File.Delete(configPath);
            ApplyTheme(); Render();
            if (wasPolling) timer.Start(); if (wasPumping) taskTimer.Start();
        }
    }

    private async Task RunInstalledAgentsOnlyAsync(string folder)
    {
        if (!Path.GetFileName(Store.Root).StartsWith("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Discovery checks require an isolated test root.");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Store.Root);
        Activate();
        var passed = new List<string>();
        void Check(string name, bool value)
        {
            if (!value)
            {
                Store.Save(Path.Combine(folder, "discovery-checks.json"), new { passed, failed = name });
                throw new InvalidOperationException(name);
            }
            passed.Add(name);
        }
        await RunInstalledAgentsChecksAsync(folder, Check, capture: true);
        Store.Save(Path.Combine(folder, "discovery-checks.json"), new { passed });
        closing = true;
        Close();
    }
}
#endif
