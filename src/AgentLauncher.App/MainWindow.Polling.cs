using System.IO;
using System.Text.Json;
using System.Windows;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private readonly Sampler previewSampler = new();
    private bool previewOnly;
    private long snapshotGeneration = -1;
    private Task? resourceRefreshTask;
    private HashSet<Guid> retryableAttempts = [];
    private readonly Dictionary<(string Agent, string Path), (DateTimeOffset At, string Path)> commandLabelCache = [];

    private bool HasActiveEntries => status?.Entries?.Any(e => !Store.IsTerminal(e)) == true;
    private bool IsPreviewStale => previewOnly && status?.Memory is {} memory && DateTimeOffset.UtcNow - memory.At > TimeSpan.FromSeconds(ResourcePolicy.SampleTtlSeconds);

    private async void ReconcileClick(object sender, RoutedEventArgs e) => await GuardAsync(ReconcileAsync);
    private async Task ReconcileAsync()
    {
        if (string.IsNullOrWhiteSpace(status?.AdmissionBlockedReason) || status.ReconcileOffered != true) return;
        const string prompt = "将逐条核对陈旧占用：仅当资源组对象已不存在、创建者不在运行、且回执已证明全部受管进程退出（Finished）或进程从未运行（FailedBeforeStart）时，才将该记录标记为已结束并释放其预约预算；仅父进程退出但派生进程无法枚举核对的记录保持阻塞。不会结束任何进程，也不会删除记录。这是本机预约核对，不是远程名额释放。是否继续？";
#if INTEGRATION_TESTS
        var confirmed = TestConfirm != null ? TestConfirm(prompt, "核对并释放占用", MessageBoxButton.YesNo) : MessageBox.Show(this, prompt, "核对并释放占用", MessageBoxButton.YesNo, MessageBoxImage.Question);
#else
        var confirmed = MessageBox.Show(this, prompt, "核对并释放占用", MessageBoxButton.YesNo, MessageBoxImage.Question);
#endif
        if (confirmed != MessageBoxResult.Yes) return;
        ReconcileButton.IsEnabled = false;
        try
        {
            var response = await Ipc.EnsureAsync(new("reconcile", Guid.NewGuid()));
            await RefreshAsync();
            if (response.Ok) ProgressText.Text = response.Message;
            else if (response.Message.Contains("派生进程无法枚举核对", StringComparison.Ordinal))
            {
                var releasePrompt = "自动核对未放行：\n" + response.Message + "\n\n如果已确认相关项目没有残留后台子工具仍在运行，是否写入人工核对记录（operator-release.json）并释放这些已退出的陈旧占用？";
#if INTEGRATION_TESTS
                var releaseConfirmed = TestConfirm?.Invoke(releasePrompt, "确认释放陈旧占用", MessageBoxButton.YesNo)
                    ?? (backgroundFixtureForChecks || uiChecksStarted ? MessageBoxResult.No : MessageBox.Show(this, releasePrompt, "确认释放陈旧占用", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No));
#else
                var releaseConfirmed = MessageBox.Show(this, releasePrompt, "确认释放陈旧占用", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
#endif
                if (releaseConfirmed == MessageBoxResult.Yes)
                {
                    response = await Ipc.EnsureAsync(new("release-lost-jobs", Guid.NewGuid(), Release: new("Gone", "用户在界面确认原父进程已退出且无残留子工具", true)));
                    await RefreshAsync();
                    if (response.Ok) { ErrorText.Text = ""; ProgressText.Text = response.Message; }
                    else ErrorText.Text = response.Message;
                }
                else ErrorText.Text = response.Message;
            }
            else ErrorText.Text = response.Message;
        }
        finally { ReconcileButton.IsEnabled = true; }
    }

    internal static bool LedgerNeedsRecovery(Ledger? ledger)
    {
        if (ledger == null) return false;
        var accepted = LedgerMigration.Accept(ledger);
        // Retained pools must reach the monitor even when every entry is terminal: only it can prove the members are gone.
        return accepted.Entries.Any(e => !Store.IsTerminal(e)) || accepted.Pools.Count > 0;
    }

    private void UpdatePollingInterval()
    {
        var inProgress = busy || launchFinalizing || launchCancellation != null || !cancelTask.IsCompleted || submittedAttempts.Length > 0 || status?.Entries?.Any(e => e.State is "Pending" or "Creating") == true;
        timer.Interval = TimeSpan.FromSeconds(inProgress || commError != null ? 1 : HasActiveEntries ? 2 : 30);
    }

    private async Task LoadResourceViewAsync()
    {
        try
        {
            var recover = await Task.Run(() => LedgerNeedsRecovery(Store.Read<Ledger>(Store.FilePath("control.json"))));
            if (recover || Ipc.MonitorRunning()) await RefreshAsync();
            else await RefreshLocalPreviewAsync();
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            commError = "监控状态未确认 · " + e.Message;
            status = new(false, commError, status?.Entries);
            previewOnly = false;
            ErrorText.Text = commError;
            RenderRail();
            UpdateLaunch();
        }
    }

    private async Task PollResourcesAsync()
    {
        if (closeRequested || closing || refreshing) return;
        if (busy || launchFinalizing || launchCancellation != null || !cancelTask.IsCompleted || submittedAttempts.Length > 0 || HasActiveEntries || commError != null)
            await RefreshAsync();
        else
            await RefreshLocalPreviewAsync();
    }

    private async Task RefreshLocalPreviewAsync()
    {
        if (refreshing || closeRequested) return;
        refreshing = true;
        var previous=status;var generation=submissionGeneration;
        try
        {
            var memory = await Task.Run(previewSampler.Sample);
            if (!double.IsFinite(memory.CpuPercent))
            {
                await Task.Delay(250);
                memory = await Task.Run(previewSampler.Sample);
            }
            if(generation!=submissionGeneration||!ReferenceEquals(status,previous)||busy||launchCancellation!=null||HasActiveEntries)return;
            // This is display/preflight input only. LaunchAsync always obtains monitor authority before preparing/reserving.
            status = new(true, "本机资源预览；启动前重新核验", status?.Entries ?? [], memory);
            previewOnly = true;
            RenderRail();
            UpdateLaunch();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            status = new(config.Draft.Resource.Mode==ResourcePolicy.UnlimitedMode, "本机资源采样失败 · " + e.Message, status?.Entries);
            previewOnly = true;
            RenderRail();
            UpdateLaunch();
        }
        finally { refreshing = false; }
    }

    private async Task RefreshMonitorAsync()
    {
        refreshing = true;
        var generation = submissionGeneration;
        var previous = status;
        var signature = snapshotGeneration == generation && previous?.Ok == true && !previewOnly ? previous.StatusSignature : null;
        try
        {
            var response = await Ipc.EnsureMonitorAsync(signature == null ? null : previous?.Epoch, signature);
            if (generation != submissionGeneration) return;
            if (response.Unchanged)
            {
                if (signature == null || response.More || response.Epoch != previous?.Epoch || response.StatusSignature != signature || previous?.Entries == null)
                    throw new IOException("监控器返回的未变化快照无法核对，未释放启动门禁。");
                status = response with { Entries = previous.Entries };
            }
            else
            {
                response = PreserveUnconfirmedAttempts(response, previous);
                status = response;
                if (response.Ok && !response.More && response.Entries is {} entries)
                {
                    snapshotGeneration = generation;
                    if (submittedAttempts.Length > 0)
                    {
                        submittedAttempts = submittedAttempts.Where(id => entries.Any(e => e.Plan.Id == id && e.State == "Pending")).ToArray();
                        if (submittedAttempts.Length == 0) submittedRevision = -1;
                    }
                }
            }
            previewOnly = false;
            if (commError != null && ErrorText.Text == commError) ErrorText.Text = "";
            commError = response.Ok ? null : response.Message;
            if (commError != null) ErrorText.Text = commError;
            await RefreshRetryableAttemptsAsync();
            RenderMonitorStatus();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            if (generation != submissionGeneration) return;
            commError = "监控器不可用 · " + e.Message;
            // A failed poll is not evidence that reservations ended. Keep the last entries and their counts.
            status = new(false, commError, previous?.Entries, Epoch: previous?.Epoch);
            previewOnly = false;
            ErrorText.Text = commError;
            RenderRail();
            UpdateLaunch();
        }
        finally { refreshing = false; }
    }

    private async Task RefreshRetryableAttemptsAsync()
    {
        retryableAttempts = [];
        var snapshot = status; var book = taskBook;
        if (book is null || snapshot?.Entries is not { Length: > 0 } entries) return;
        var copiedBook = book.Copy();
        try
        {
            var allowed = await Task.Run(() =>
            {
                var ledger = TaskRecoveryReader.ReadLedger();
                if (ledger is null) return new HashSet<Guid>();
                var candidates = entries.Select(entry => entry.Plan.Id).Concat(entries.Where(entry => entry.Plan.RetryOf.HasValue).Select(entry => entry.Plan.RetryOf!.Value)).ToHashSet();
                var claimed = TaskRecoveryReader.FindClaimedAttempts(ledger, candidates);
                return entries.Where(entry => !IsRemotePlan(entry.Plan) && entry.State is "FailedBeforeStart" or "Revoked")
                    .Where(entry => AttemptIdentity.CanRetryOutsideQueue(entry.Plan, entries.Select(item => item.Plan), copiedBook, claimed.Contains))
                    .Select(entry => entry.Plan.Id).ToHashSet();
            });
            if (ReferenceEquals(status, snapshot) && ReferenceEquals(taskBook, book)) retryableAttempts = allowed;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            // Unreadable durable provenance cannot authorize a generic retry. The click path rechecks independently.
            retryableAttempts = [];
        }
    }

    private static Response PreserveUnconfirmedAttempts(Response response, Response? previous)
    {
        if (response.Ok && !response.More && response.Entries is not null) return response;
        var entries = (response.Entries ?? []).ToList();
        var reported = entries.Select(entry => entry.Plan.Id).ToHashSet();
        entries.AddRange((previous?.Entries ?? []).Where(entry => !Store.IsTerminal(entry) && !reported.Contains(entry.Plan.Id)));
        // An error or partial snapshot cannot prove an omitted attempt ended. Explicit terminal entries still take precedence.
        return response with { Ok = false, Entries = entries.ToArray(), Message = response.Ok ? "监控状态不完整，请重新检查。" : response.Message };
    }

    private async Task<string> ResolveCommandLabelAsync(Slot slot)
    {
        RequireLocalSlot(slot);
        var customs = config.CustomAgents.ToArray();
        var key = (slot.AgentId, slot.Current.Executable);
        if (commandLabelCache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(60)) return cached.Path;
        var command = await Task.Run(() => Commands.Resolve(slot.AgentId, slot.Current, customs));
        if (commandLabelCache.Count >= 128) commandLabelCache.Clear();
        commandLabelCache[key] = (DateTimeOffset.UtcNow, command.Executable);
        return command.Executable;
    }

    private Task CheckFreshCommandsAsync()
    {
        commandLabelCache.Clear();
        return CheckCommandsAsync();
    }

    private async Task CheckFreshCommandsAsync(Draft draft,CancellationToken ct=default)
    {
        draft.Validate();
        var customs=config.CustomAgents.ToArray();
        var selected=draft.Slots.Where(slot=>slot.Enabled).ToArray();
        if(selected.Length==0)throw new IOException("先选择本次启动的项目。");
        var errors=new List<string>();
        foreach(var slot in selected)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                RequireLocalSlot(slot);
                if(slot.RequiresDirectory&&string.IsNullOrWhiteSpace(slot.Directory))throw new IOException("请先为此项选择工作目录。");
                await Task.Run(()=>
                {
                    ct.ThrowIfCancellationRequested();
                    Commands.Resolve(slot.AgentId,slot.Current,customs);
                    PhysicalDirectory.Resolve(string.IsNullOrWhiteSpace(slot.Directory)?draft.Project:slot.Directory);
                },ct);
            }
            catch(Exception error)when(error is not OutOfMemoryException and not OperationCanceledException)
            {errors.Add($"第 {draft.Slots.IndexOf(slot)+1} 项：{error.Message}");}
        }
        ct.ThrowIfCancellationRequested();
        if(errors.Count>0)throw new IOException(string.Join(Environment.NewLine,errors));
    }
}
