#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;
namespace AgentLauncher.App;

public partial class MainWindow
{
    // The catalog now ships a single ChipDeck agent, so install discovery can no longer surface third-party CLIs.
    // Only the user-visible "补齐本机 Agent" entry points and the empty-result/refusal paths remain meaningful.
    private async Task RunInstalledAgentsChecksAsync(string folder, Action<string, bool> check)
    {
        var originalConfig = config; var originalInstalls = discoveredInstalls; var originalBook = taskBook;
        var originalDiscoveryStatus = DiscoveryStatus.Text; var originalProgress = ProgressText.Text;
        var originalDetailsVisibility = AgentDiscoveryDetails.Visibility;
        var originalDetailsText = AgentDiscoveryDetailsText.Text;
        var originalSummary = EnvironmentSummaryText.Text; var originalSummaryTip = EnvironmentSummaryText.ToolTip;
        var originalScanFailed = discoveryScanFailed; var originalManagement = showingManagement;
        var originalReadOnly = readOnly; var originalBusy = busy; var originalClose = closeRequested;
        var wasPolling = timer.IsEnabled; var wasPumping = taskTimer.IsEnabled;
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var diskBefore = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
        // Isolate PATH so no installed CLI (and no future chipdeck CLI on this runner) can change the empty result.
        var isolatedBin = Directory.CreateDirectory(Path.Combine(folder, "installed-agents-bin")).FullName;
        Environment.SetEnvironmentVariable("PATH", isolatedBin);
        try
        {
            timer.Stop(); taskTimer.Stop(); await saveTask;
            taskBook = new() { Revision = 1, Tasks = [] };
            config = new Configuration { Theme = "dark" }; config.Draft.Project = Store.Root;
            readOnly = false; busy = false; closeRequested = false; ApplyTheme(); Render();
            await DiscoverCatalogAsync();
            check("UX13 discovery only inspects the supported ChipDeck catalog",
                discoveredInstalls.Keys.SequenceEqual(["chipdeck"]));
            check("UX13 discovery without a supported third-party CLI reports no Agent command",
                DiscoveryStatus.Text.Contains("没有找到可用的本机 CLI 命令", StringComparison.Ordinal)
                && DiscoveryStatus.Text.Contains("可在详情中选择实际程序", StringComparison.Ordinal));
            var actions = BuildQuickActions();
            var fill = actions.Single(action => action.Id == "installed-agents");
            check("UX13 installed-agent action is available in quick actions",
                fill.Enabled && fill.Title.Contains("补齐", StringComparison.Ordinal) && fill.Detail.Contains("不覆盖已有配置", StringComparison.Ordinal));
            var surface = ReviewFind<Button>(Rail).Single(button => button.Name == "InstalledAgentsButton");
            check("UX13 one-click fill button is visible in the rail",
                surface.Visibility == Visibility.Visible && surface.IsEnabled && surface.Content as string == "补齐本机 Agent"
                && AutomationProperties.GetName(surface) == "补齐本机 Agent");
            if (AgentDiscoveryDetails.Visibility != Visibility.Visible)
                AgentDiscoveryDetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            check("UX13 discovery details stay reachable and explain the missing ChipDeck command",
                AgentDiscoveryDetailsButton.IsVisible && AgentDiscoveryDetails.IsVisible && AgentDiscoveryRefreshButton.IsVisible
                && AgentDiscoveryDetailsText.Text.Contains("未找到命令：ChipDeck", StringComparison.Ordinal)
                && AgentDiscoveryDetailsText.Text.Contains("程序与参数", StringComparison.Ordinal));
            var revision = config.Draft.Revision;
            var slotsBeforeFill = config.Draft.Slots.Select(slot => (slot.Id, slot.AgentId, slot.Enabled)).ToArray();
            if (ReturnToProjectsButton.IsVisible) ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var launchBeforeFill = launchTask;
            await fill.Run();
            check("UX13 completing Agent fill with an empty result keeps the homepage and draft intact",
                StartPagePanel.IsVisible && !ReturnToProjectsButton.IsVisible && ProgressText.IsVisible
                && ProgressText.Text == "没有找到可用的本机 Agent 命令。"
                && DiscoveryStatus.Text.Contains("没有找到可用的本机 CLI 命令", StringComparison.Ordinal)
                && config.Draft.Revision == revision
                && config.Draft.Slots.Select(slot => (slot.Id, slot.AgentId, slot.Enabled)).SequenceEqual(slotsBeforeFill)
                && ReferenceEquals(launchTask, launchBeforeFill));
            await fill.Run();
            check("UX13 repeating the action leaves the draft unchanged",
                config.Draft.Revision == revision
                && config.Draft.Slots.Select(slot => (slot.Id, slot.AgentId, slot.Enabled)).SequenceEqual(slotsBeforeFill));
            readOnly = true; Render();
            check("UX13 read-only configuration disables installed-agent fill",
                !InstalledAgentsButton.IsEnabled && !AgentDiscoveryFillButton.IsEnabled);
            await fill.Run();
            check("UX13 read-only configuration refuses installed-agent changes", config.Draft.Revision == revision);
            readOnly = false; Render();
            var revisionBeforeRescan = config.Draft.Revision;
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
            check("UX13 rescanning keeps the empty result without editing projects",
                DiscoveryStatus.Text.Contains("没有找到可用的本机 CLI 命令", StringComparison.Ordinal)
                && config.Draft.Revision == revisionBeforeRescan);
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
            AgentDiscoveryDetailsText.Text = originalDetailsText;
            EnvironmentSummaryText.Text = originalSummary; EnvironmentSummaryText.ToolTip = originalSummaryTip;
            Environment.SetEnvironmentVariable("PATH", originalPath);
            if (diskBefore is not null) File.WriteAllBytes(configPath, diskBefore);
            else if (File.Exists(configPath)) File.Delete(configPath);
            ApplyTheme(); Render();
            if (wasPolling) timer.Start(); if (wasPumping) taskTimer.Start();
        }
    }
}
#endif
