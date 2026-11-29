#if INTEGRATION_TESTS
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task CheckMixedTerminalNavigationAsync(LaunchItem plan)
    {
        var view = embeddedViews[plan.Id];
        var client = view.Client;
        var count = embeddedViews.Count;
        var embeddedPreference = config.EmbeddedTerminal;
        try
        {
            config.EmbeddedTerminal = false;
            JumpTo(SessionExpander);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            if (!LegacyWorkspace.IsVisible || WorkbenchPanel.IsVisible) throw new IOException("运行详情夹具没有显示管理页。");
            await FocusTerminalAsync(plan.BatchId, plan.Id);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            if (!WorkbenchPanel.IsVisible || LegacyWorkspace.IsVisible || showingManagement
                || embeddedViews.Count != count || !ReferenceEquals(embeddedViews[plan.Id], view) || !ReferenceEquals(view.Client, client))
                throw new IOException("从运行详情打开旧嵌入终端没有恢复原视图和连接。");
        }
        finally { config.EmbeddedTerminal = embeddedPreference;showingManagement = false;ApplyWindowMode(); }
    }

    private async Task RunMixedTerminalUiChecksAsync(Action<string, bool> check)
    {
        var previousStatus = status;var previousMode = windowMode;var previousManagement = showingManagement;
        var previousProgress = ProgressText.Text;var previousTimer = timer.IsEnabled;timer.Stop();
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "重新挂接焦点夹具", Store.Root,
            new(Store.Root, "mixed-terminal-fixture"), false, new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget,
            AgentId: "codex", RemoteExecution: new("fixture.invalid", 22, "test", "test", "codex", "/project", [], null, null));
        var referencePath = Store.FilePath(Path.Combine("attempts", plan.Id.ToString("N"), "terminal.json"));
        var markerPath = Store.FilePath(Path.Combine("attempts", plan.Id.ToString("N"), "embedded.json"));
        try
        {
            var legacyJson = JsonSerializer.Serialize(new { AttemptId = plan.Id, BatchId = plan.BatchId, PaneId = 1 }, Store.Json);
            var original = JsonSerializer.Deserialize<TerminalPaneReference>(legacyJson, Store.Json)!;
            check("ACC-U07 old terminal references keep exact pane focus", !original.FocusWindowOnly && original.PlanDigest is null
                && Commands.TerminalFocusStartInfo("fixture.exe", original).ArgumentList.Contains("focus-pane"));
            var current = new TerminalPaneReference(plan.Id, plan.BatchId, -1, FocusWindowOnly: true, PlanDigest: Store.Digest(plan));
            check("ACC-U07 reattached window focus requires attempt batch and plan identity", UsesExternalWindowOnlyReference(current, plan)
                && !UsesExternalWindowOnlyReference(current, plan with { Id = Guid.NewGuid() })
                && !UsesExternalWindowOnlyReference(current, plan with { BatchId = Guid.NewGuid() })
                && !UsesExternalWindowOnlyReference(current, plan with { Cwd = Store.Root + "-changed" })
                && !UsesExternalWindowOnlyReference(current with { PlanDigest = null }, plan));
            var rejectedExactFocus = false;
            try { Commands.TerminalFocusStartInfo("fixture.exe", current); }
            catch (IOException) { rejectedExactFocus = true; }
            check("ACC-U07 reattached window references never reuse the original tab and pane", rejectedExactFocus);

            windowMode = MainWindowMode.StartPage;showingManagement = false;
            status = new(true, "mixed-terminal-fixture", [new() { Plan = plan, State = "Disconnected" }], ReviewSample());
            ApplyWindowMode();OpenEmbedded(plan, connect: false, attachPane: false);
            var oldView = embeddedViews[plan.Id];
            Store.Save(referencePath, original);
            var failed = false;
            try { await SubmitPanesAsync(Path.Combine(Store.Root, "missing-terminal-" + Guid.NewGuid().ToString("N") + ".exe"), [plan], "vertical", reattach: true); }
            catch (Exception error) when (error is IOException or InvalidDataException) { failed = error.Message.Contains("本机"); }
            check("R42 retired remote reattach preserves the old embedded view and focus reference", failed
                && ReferenceEquals(embeddedViews.GetValueOrDefault(plan.Id), oldView) && Store.Read<TerminalPaneReference>(referencePath) == original);

            var previousCapture = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE");
            var previousExit = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT");
            try
            {
                Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE", Path.Combine(Store.Root, "rejected-reattach-" + plan.Id.ToString("N")));
                Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT", "23");
                failed = false;
                try { await SubmitPanesAsync(Path.Combine(AppContext.BaseDirectory, "AgentLauncher.Tests.exe"), [plan], "vertical", reattach: true); }
                catch (Exception error) when (error is IOException or InvalidDataException) { failed = error.Message.Contains("本机"); }
                check("R42 remote reattach is refused before Terminal submission", failed
                    && ReferenceEquals(embeddedViews.GetValueOrDefault(plan.Id), oldView) && Store.Read<TerminalPaneReference>(referencePath) == original);
            }
            finally
            {
                Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE", previousCapture);
                Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT", previousExit);
            }

            Store.Save(referencePath, current);
            await FocusTerminalAsync(plan.BatchId, plan.Id);
            check("ACC-U07 current external attachment bypasses an old embedded cache", windowMode == MainWindowMode.StartPage
                && ReferenceEquals(embeddedViews.GetValueOrDefault(plan.Id), oldView) && !WorkbenchPanel.IsVisible);
            RemoveEmbedded(plan.Id);
            using var process = Process.GetCurrentProcess();
            Store.Save(markerPath, new EmbeddedMarker(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc()));
            await FocusTerminalAsync(plan.BatchId, plan.Id);
            check("ACC-U07 persisted external attachment bypasses an old embedded host marker after reopen", windowMode == MainWindowMode.StartPage
                && !embeddedViews.ContainsKey(plan.Id) && !WorkbenchPanel.IsVisible);
            Store.Save(markerPath, new EmbeddedMarker(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc() + 1));
            using var markerTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var unconfirmed = false;
            try { await ConfirmEmbeddedHostAndClearExternalReferenceAsync(plan, process, markerTimeout.Token); }
            catch (OperationCanceledException) { unconfirmed = true; }
            check("ACC-U07 an unconfirmed replacement embedded host preserves the external attachment", unconfirmed
                && Store.Read<TerminalPaneReference>(referencePath) == current);
            Store.Save(markerPath, new EmbeddedMarker(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc()));
            await ConfirmEmbeddedHostAndClearExternalReferenceAsync(plan, process, CancellationToken.None);
            check("ACC-U07 only the matching replacement embedded host clears the external attachment", !File.Exists(referencePath));
        }
        finally
        {
            RemoveEmbedded(plan.Id);File.Delete(referencePath);File.Delete(markerPath);
            status = previousStatus;windowMode = previousMode;showingManagement = previousManagement;ApplyWindowMode();
            ProgressText.Text = previousProgress;
            if (previousTimer) timer.Start();
        }
    }
}
#endif
