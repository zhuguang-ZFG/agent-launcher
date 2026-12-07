#if INTEGRATION_TESTS
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunProjectLaunchUiChecksAsync(Action<string, bool> check, string folder)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousReadOnly = readOnly;
        var previousManagement = showingManagement;
        var previousWidth = Width;var previousHeight = Height;
        var previousTimer = timer.IsEnabled;var previousTaskTimer = taskTimer.IsEnabled;
        var previousRemovals = undoRemovals.ToArray();var previousSelection = selectedSlotId;
        var previousSample = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE");
        var queueBefore = JsonSerializer.Serialize(taskBook, Store.Json);
        var fixtureRoot = Directory.CreateDirectory(Path.Combine(Store.Root, "parallel-projects-" + Guid.NewGuid().ToString("N"))).FullName;
        var directories = new[] { "前端项目", "接口项目" }.Select(name => PhysicalDirectory.Resolve(Directory.CreateDirectory(Path.Combine(fixtureRoot, name)).FullName).Path).ToArray();
        var outputs = Enumerable.Range(0, 2).Select(index => Path.Combine(fixtureRoot, "ready-" + index + ".json")).ToArray();
        var release = Path.Combine(fixtureRoot, "release");
        var fixture = Path.Combine(AppContext.BaseDirectory, "AgentLauncher.Tests.exe");
        var launched = false;Guid[] sourceIds = [];LaunchItem[] fixturePlans = [];
        timer.Stop();taskTimer.Stop();showingManagement = false;ResetWorkbenchForChecks();
        ReviewKillMonitor();Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE", "1");
        try
        {
            config = new() { Draft = new() { Project = directories[0] } };readOnly = false;Render();
            var legacyBefore = config.Draft.Slots.Single(slot => slot.Enabled).Copy();
            legacyBefore.Directory = directories[0];
            var removalCountBefore = undoRemovals.Count;
            var legacyId = config.Draft.Slots.Single(slot => slot.Enabled).Id;
            RemoveProjectRow(legacyId);await saveTask;await commandCheckTask;
            check("F04 removing the last inherited project clears its fallback without deleting its folder", config.Draft.Project.Length == 0
                && !config.Draft.Slots.Any(slot => slot.Enabled) && !config.Draft.Slots.Any(slot => slot.Id == legacyId)
                && !ReviewFind<TextBlock>(AgentChipPanel).Any(text => text.Text.Contains(directories[0]) || PathLabelFor(text, directories[0]) || text.Text == Path.GetFileName(directories[0]))
                && Directory.Exists(directories[0]));
            check("F04 removing the last project exposes an enabled undo action", UndoProjectRemovalButton.IsVisible && UndoProjectRemovalButton.IsEnabled
                && undoRemovals.Count == removalCountBefore + 1);
            check("F04 the removal notice beside the list names the removed project", ProjectRemovalNotice.IsVisible
                && ProjectRemovalText.Text == LocalSurface.RemovalLine(ProjectName(directories[0]), undoRemovals.Count));
            UndoProjectRemovalButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await saveTask;await commandCheckTask;
            check("F04 visible undo restores the removed project identity configuration and inherited folder", config.Draft.Slots.SingleOrDefault(slot => slot.Id == legacyId) is { } restored
                && JsonSerializer.Serialize(restored, Store.Json) == JsonSerializer.Serialize(legacyBefore, Store.Json)
                && config.Draft.Project.Length == 0 && undoRemovals.Count == removalCountBefore && Directory.Exists(directories[0]));
            RunProjectAdditionChecks(check);
            config = new() { EmbeddedTerminal = false };readOnly = false;status = new(true, "project-list-fixture", [], ReviewSample());Render();
            await AddProjectFoldersAsync(directories);await saveTask;await commandCheckTask;
            var rows = config.Draft.Slots.Where(slot => slot.Enabled).ToArray();
            check("F04 adding two projects creates independently selected directory rows", rows.Length == 2 && rows.Select(slot => slot.Directory).SequenceEqual(directories)
                && ReviewFind<ToggleButton>(AgentChipPanel).Count(toggle => toggle.Tag is Guid id && rows.Any(slot => slot.Id == id)) == 2);

            var invalidFile = Path.Combine(fixtureRoot, "not-a-folder.txt");File.WriteAllText(invalidFile, "fixture");
            var beforeInvalid = JsonSerializer.Serialize(config, Store.Json);var diskBefore = File.ReadAllBytes(configPath);
            var rejected = false;
            try { await AddProjectFoldersAsync([directories[0], invalidFile]); }
            catch (IOException) { rejected = true; }
            check("F04 invalid mixed project selection preserves every row and saved configuration", rejected && JsonSerializer.Serialize(config, Store.Json) == beforeInvalid
                && File.ReadAllBytes(configPath).SequenceEqual(diskBefore));

            var firstId = rows[0].Id;var secondId = rows[1].Id;
            Edit(draft =>
            {
                foreach (var slot in draft.Slots.Where(slot => slot.Enabled))
                    slot.Profiles["chipdeck"] = new() { Executable = fixture, Arguments = ["--preserved", "中文 argument"] };
                draft.Slots.Single(slot => slot.Id == firstId).Profiles["claude"] = new() { Executable = fixture, Arguments = ["--claude-preserved"] };
                var legacy = draft.Slots.Single(slot => slot.Id == firstId);
                // Stored books may keep a retired Agent only while the row is disabled.
                legacy.Enabled = false; legacy.AgentId = "codex";
            });
            await saveTask;await commandCheckTask;
            var firstBefore = config.Draft.Slots.Single(slot => slot.Id == firstId).Copy();
            var secondBefore = JsonSerializer.Serialize(config.Draft.Slots.Single(slot => slot.Id == secondId), Store.Json);
            SetProjectAgent(firstId, "chipdeck");
            Edit(draft => draft.Slots.Single(slot => slot.Id == firstId).Enabled = true);
            await saveTask;await commandCheckTask;
            var changed = config.Draft.Slots.Single(slot => slot.Id == firstId);
            check("F15 reseating a retired project onto ChipDeck preserves both profiles and the other project", changed.AgentId == "chipdeck" && changed.Enabled && changed.Directory == firstBefore.Directory
                && JsonSerializer.Serialize(changed.Profiles, Store.Json) == JsonSerializer.Serialize(firstBefore.Profiles, Store.Json)
                && JsonSerializer.Serialize(config.Draft.Slots.Single(slot => slot.Id == secondId), Store.Json) == secondBefore);
            var keptBefore = JsonSerializer.Serialize(config.Draft.Slots.Single(slot => slot.Id == firstId), Store.Json);
            RemoveProjectRow(secondId);
            check("F04 removing one project preserves the other configuration and both folders", !config.Draft.Slots.Any(slot => slot.Id == secondId)
                && JsonSerializer.Serialize(config.Draft.Slots.Single(slot => slot.Id == firstId), Store.Json) == keptBefore && directories.All(Directory.Exists));
            await AddProjectFoldersAsync([directories[1]]);
            rows = config.Draft.Slots.Where(slot => slot.Enabled).ToArray();sourceIds = rows.Select(slot => slot.Id).ToArray();
            Edit(draft =>
            {
                // The visible rows carry all working directories; no hidden default project is needed to launch them.
                draft.Project = "";
                foreach (var slot in draft.Slots.Where(slot => slot.Enabled))
                {
                    var index = Array.IndexOf(directories, slot.Directory);
                    slot.AgentId = "chipdeck";
                    slot.Profiles["chipdeck"] = new() { Executable = fixture, Arguments = ["--pane-ready", outputs[index], release, "项目参数 " + index] };
                }
            });
            await saveTask;await commandCheckTask;await RefreshAsync();UpdateLaunch();
            check("ACC-U07 two project rows can launch without a default directory", rows.Length == 2 && LaunchButton.IsEnabled && !LaunchHint.Text.Contains("还没有选项目"));
            StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            CaptureQuickActions(this, Path.Combine(folder, "parallel-projects-start.png"));
            var fixtureScale = config.TextScalePercent;
            config.TextScalePercent = 150;ApplyTheme();Width = 650;Height = 700;
            var resizeDeadline = Stopwatch.StartNew();var settled = 0;
            while (resizeDeadline.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                settled = Math.Abs(ActualWidth - Width) < 1 && Math.Abs(ActualHeight - Height) < 1 && StartPageScroll.IsMeasureValid && StartPageScroll.IsArrangeValid ? settled + 1 : 0;
                if (settled >= 2) break;
                await Task.Delay(25);
            }
            StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            var topLaunch = LaunchButton.TranslatePoint(new Point(), this);
            bool FooterVisible()
            {
                var at = LaunchButton.TranslatePoint(new Point(), this);
                var footer = StartPageActionRow.TranslatePoint(new Point(), this);
                var scrollBottom = StartPageScroll.TranslatePoint(new Point(0, StartPageScroll.ActualHeight), this).Y;
                return LaunchButton.IsVisible && LaunchButton.ActualWidth > 0 && LaunchButton.ActualHeight > 0
                    && at.X >= -0.5 && at.Y >= -0.5 && at.X + LaunchButton.ActualWidth <= ActualWidth + 0.5
                    && at.Y + LaunchButton.ActualHeight <= ActualHeight + 0.5 && footer.Y >= scrollBottom - 0.5;
            }
            check("ACC-U07 two projects keep the complete launch button visible at 650px and 150 percent text", settled >= 2 && FooterVisible());
            CaptureQuickActions(this, Path.Combine(folder, "parallel-projects-start-650-150.png"));
            StartPageScroll.ScrollToBottom();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("ACC-U07 scrolling the project list never moves or clips the launch footer", FooterVisible()
                && Math.Abs(LaunchButton.TranslatePoint(new Point(), this).Y - topLaunch.Y) < 1);
            config.TextScalePercent = fixtureScale;ApplyTheme();Width = previousWidth;Height = previousHeight;
            StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);

            launched = true;LaunchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var deadline = Stopwatch.StartNew();
            while (!outputs.All(File.Exists) && deadline.Elapsed < TimeSpan.FromSeconds(12))
            {
                if (launchTask.IsFaulted) await launchTask;
                await Task.Delay(50);
            }
            check("ACC-U07 one launch click starts both project children before either is released", outputs.All(File.Exists));
            using var firstOutput = JsonDocument.Parse(File.ReadAllText(outputs[0]));
            using var secondOutput = JsonDocument.Parse(File.ReadAllText(outputs[1]));
            var results = new[] { firstOutput.RootElement, secondOutput.RootElement };
            var pids = results.Select(result => result.GetProperty("Pid").GetInt32()).ToArray();
            bool Alive(int pid) { try { using var process = Process.GetProcessById(pid);return !process.HasExited; } catch (ArgumentException) { return false; } }
            bool SameChild(int index) { using var output = JsonDocument.Parse(File.ReadAllText(outputs[index]));return output.RootElement.GetProperty("Pid").GetInt32() == pids[index]; }
            check("ACC-U07 project children are alive concurrently in their own folders with exact arguments", pids.Distinct().Count() == 2 && pids.All(Alive)
                && results.Select((result, index) => PhysicalDirectory.Resolve(result.GetProperty("Cwd").GetString()!).Key == PhysicalDirectory.Resolve(directories[index]).Key
                    && result.GetProperty("Args").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["项目参数 " + index])).All(value => value));
            await launchTask;await RefreshAsync();
            var entries = status?.Entries?.Where(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty)).ToArray() ?? [];
            fixturePlans = entries.Select(entry => entry.Plan).ToArray();
            check("ACC-U07 external project terminals preserve slot identities without embedded hosts or cards", entries.Length == 2 && entries.All(entry => !Store.IsTerminal(entry))
                && entries.Select(entry => entry.Plan.SourceSlotId!.Value).ToHashSet().SetEquals(sourceIds)
                && fixturePlans.All(plan => !File.Exists(Store.FilePath($"attempts/{plan.Id:N}/embedded.json"))
                    && ReadStoreSettled<TerminalPaneReference>(Store.FilePath($"attempts/{plan.Id:N}/terminal.json")) is { } reference
                    && reference.AttemptId == plan.Id && reference.BatchId == plan.BatchId)
                && windowMode == MainWindowMode.StartPage && workbenchPanes.Count == 0 && embeddedViews.Count == 0
                && !ReviewFind<TerminalCard>(WorkbenchHost).Any());
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("ACC-U07 external running projects remain visible beside the editable project list", RunningProjectsSection.IsVisible
                && RunningProjectsList.Children.Count == 2 && ChooseProjectButton.IsEnabled
                && RunningProjectsList.Children.OfType<FrameworkElement>().Select(row => row.Tag).OfType<Guid>().ToHashSet().SetEquals(fixturePlans.Select(plan => plan.Id))
                && directories.All(directory => ReviewFind<TextBlock>(RunningProjectsList).Any(text => ShowsPath(text, directory))));

            var attemptIds = fixturePlans.Select(plan => plan.Id).ToHashSet();
            windowMode = MainWindowMode.StartPage;runningProjectsSignature = "";RunningProjectsList.Children.Clear();ApplyWindowMode();RenderRunningProjects();UpdateLaunch();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("ACC-U07 reopening the start surface restores running projects without another launch", RunningProjectsSection.IsVisible
                && RunningProjectsList.Children.Count == 2 && !SelectedLaunchDraft().Slots.Any(slot => slot.Enabled)
                && !LaunchButton.IsEnabled && pids.All(Alive));
            var focusPlan = fixturePlans[0];
            await FocusTerminalAsync(fixturePlans[1].BatchId, fixturePlans[1].Id);
            var terminalWindow = TerminalWindowFinder.Find(fixturePlans.Select(TerminalAppearance.PaneTitle).ToArray());
            var openButton = RunningProjectsList.Children.OfType<FrameworkElement>().Where(row => Equals(row.Tag, focusPlan.Id))
                .SelectMany(row => ReviewFind<Button>(row)).Single(button => Equals(button.Content, "打开终端"));
            openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            deadline.Restart();
            while (deadline.Elapsed < TimeSpan.FromSeconds(4) && TerminalWindowFinder.Find([TerminalAppearance.PaneTitle(focusPlan)]) != terminalWindow) await Task.Delay(50);
            await RefreshAsync();
            check("ACC-U07 opening a running project focuses its existing Terminal attempt without new children", terminalWindow != IntPtr.Zero
                && TerminalWindowFinder.Find([TerminalAppearance.PaneTitle(focusPlan)]) == terminalWindow
                && (status?.Entries ?? []).Where(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty)).Select(entry => entry.Plan.Id).ToHashSet().SetEquals(attemptIds)
                && pids.All(Alive) && Enumerable.Range(0, outputs.Length).All(SameChild)
                && embeddedViews.Count == 0 && workbenchPanes.Count == 0);
            Activate();StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            CaptureQuickActions(this, Path.Combine(folder, "parallel-projects-external-running.png"));
            Store.Save(Path.Combine(folder, "parallel-projects.json"), new { TerminalMode = "external", Pids = pids, Directories = directories, SourceSlotIds = sourceIds, Attempts = attemptIds.ToArray(), Batches = fixturePlans.Select(plan => plan.BatchId).Distinct().ToArray() });
            File.WriteAllText(release, "release");
            deadline.Restart();
            while (deadline.Elapsed < TimeSpan.FromSeconds(8))
            {
                await RefreshAsync();entries = status?.Entries?.Where(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty)).ToArray() ?? [];
                if (entries.Length == 2 && entries.All(Store.IsTerminal)) break;
                await Task.Delay(50);
            }
            check("ACC-U07 both project children finish normally and preserve the task queue", entries.Length == 2 && entries.All(entry => Store.IsTerminal(entry)
                && ReadStoreSettled<Receipt>(Store.ReceiptPath(entry.Plan.Id)) is { Phase: "Finished", ExitCode: 0 }) && pids.All(pid => !Alive(pid))
                && JsonSerializer.Serialize(taskBook, Store.Json) == queueBefore);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            check("ACC-U07 confirmed external exits remove both running project rows", RunningProjectsSection.Visibility == Visibility.Collapsed
                && RunningProjectsList.Children.Count == 0 && windowMode == MainWindowMode.StartPage);
            CaptureQuickActions(this, Path.Combine(folder, "parallel-projects-external-finished.png"));
        }
        finally
        {
            File.WriteAllText(release, "release");
            try
            {
                if (launched)
                {
                    try { await launchTask.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) when (error is not OutOfMemoryException) { Store.Save(Path.Combine(folder, "parallel-projects-cleanup.json"), new { Error = error.Message }); }
                    var deadline = Stopwatch.StartNew();
                    while (deadline.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        await RefreshAsync();
                        if (status?.Ok == true && !(status.Entries ?? []).Any(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty) && !Store.IsTerminal(entry))) break;
                        await Task.Delay(50);
                    }
                    fixturePlans = fixturePlans.Concat((status?.Entries ?? []).Where(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty)).Select(entry => entry.Plan)).DistinctBy(plan => plan.Id).ToArray();
                }
            }
            finally
            {
                try
                {
                    var ledger = ReadStoreSettled<Ledger>(Store.FilePath("control.json"));
                    fixturePlans = fixturePlans.Concat((ledger?.Entries ?? []).Where(entry => sourceIds.Contains(entry.Plan.SourceSlotId ?? Guid.Empty)).Select(entry => entry.Plan)).DistinctBy(plan => plan.Id).ToArray();
                }
                catch (Exception error) when (error is not OutOfMemoryException) { Store.Save(Path.Combine(folder, "parallel-projects-cleanup-ledger.json"), new { Error = error.Message }); }
                var terminalsClosed = await CloseProjectFixtureTerminalsAsync(fixturePlans);
                check("ACC-U07 cleanup closes only this fixture's external Terminal batches", terminalsClosed);
                await saveTask;await commandCheckTask;
                ResetWorkbenchForChecks();Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE", previousSample);ReviewKillMonitor();
                undoRemovals.Clear();undoRemovals.AddRange(previousRemovals);selectedSlotId = previousSelection;
                config = previous;status = previousStatus;readOnly = previousReadOnly;showingManagement = previousManagement;ErrorText.Text = "";ApplyTheme();Width = previousWidth;Height = previousHeight;Render();QueueSave();await saveTask;await commandCheckTask;
                if (previousTimer) timer.Start();if (previousTaskTimer) taskTimer.Start();
            }
        }
    }
}
#endif
