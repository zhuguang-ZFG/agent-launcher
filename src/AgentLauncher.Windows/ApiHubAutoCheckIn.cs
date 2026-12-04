using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record HubSiteSummary(
    Guid AccountId,
    string Name,
    string SiteOrigin,
    string Family,
    bool Enabled,
    bool CheckedToday,
    bool SucceededToday,
    bool Failed,
    string LastStatus,
    DateTimeOffset? LastCheckedAt, DateTimeOffset? CheckInPeriodEndsAt = null);

public sealed record HubMultiSiteSummary(
    int TotalAccounts,
    int EnabledAccounts,
    int SucceededToday,
    int FailedCount,
    HubSiteSummary[] Sites);

public sealed record HubAutoCheckInBatchResult(
    DateTimeOffset CompletedAt,
    int Attempted,
    int Succeeded,
    int Failed,
    HubMultiSiteSummary Summary);

public static class ApiHubAccountAggregator
{
    public static HubMultiSiteSummary Summarize(IEnumerable<HubAccount> accounts, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var current = now ?? DateTimeOffset.UtcNow;

        var list = accounts.Where(static a => a is not null).ToList();
        var sites = new List<HubSiteSummary>(list.Count);
        var enabledCount = 0;
        var succeededTodayCount = 0;
        var failedCount = 0;

        foreach (var account in list)
        {
            if (account.Enabled) enabledCount++;

            var status = account.LastStatus ?? "";
            var checkedToday = IsCurrentPeriod(account, current);
            var isSuccessStatus = IsSuccessStatus(status);
            var isFailedStatus = IsFailedStatus(status);

            var succeededToday = checkedToday && isSuccessStatus;
            var failed = !isSuccessStatus && isFailedStatus;

            if (succeededToday) succeededTodayCount++;
            if (failed) failedCount++;

            sites.Add(new HubSiteSummary(
                account.Id,
                account.Name,
                SanitizeOrigin(account.BaseUrl),
                account.Family,
                account.Enabled,
                checkedToday,
                succeededToday,
                failed,
                status,
                account.LastCheckedAt, account.CheckInPeriodEndsAt));
        }

        return new HubMultiSiteSummary(
            list.Count,
            enabledCount,
            succeededTodayCount,
            failedCount,
            sites.ToArray());
    }

    internal static bool IsCurrentPeriod(HubAccount account, DateTimeOffset now, HubCheckInWindowPolicy? window = null)
    {
        if (account.LastCheckedAt is not { } last || last > now) return false;
        if (account.CheckInPeriodEndsAt is { } end) return end > now && end - last <= TimeSpan.FromDays(1);
        if (account.Family == "sub2api-chatflows")
            return last.ToOffset(TimeSpan.FromHours(8)).AddHours(-12).Date == now.ToOffset(TimeSpan.FromHours(8)).AddHours(-12).Date;
        return window is null ? last.ToLocalTime().Date == now.ToLocalTime().Date : window.WindowDateUtc(last) == window.WindowDateUtc(now);
    }

    private static bool IsSuccessStatus(string status) =>
        status.Contains("签到成功", StringComparison.Ordinal) ||
        status.Contains("今日已签到", StringComparison.Ordinal) || status.Contains("周期已签到", StringComparison.Ordinal) ||
        status.Contains("Succeeded", StringComparison.OrdinalIgnoreCase) ||
        status.Contains("AlreadyChecked", StringComparison.OrdinalIgnoreCase);

    private static bool IsFailedStatus(string status) =>
        status.Contains("失败", StringComparison.Ordinal) ||
        status.Contains("失效", StringComparison.Ordinal) ||
        status.Contains("待确认", StringComparison.Ordinal) ||
        status.Contains("验证", StringComparison.Ordinal) ||
        status.Contains("错误", StringComparison.Ordinal) ||
        status.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
        status.Contains("Uncertain", StringComparison.OrdinalIgnoreCase) ||
        status.Contains("LoginRequired", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeOrigin(string rawUrl)
    {
        if (Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            return uri.GetLeftPart(UriPartial.Authority);
        }
        return "";
    }
}

public sealed class ApiHubAutoCheckInScheduler : IDisposable, IAsyncDisposable
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(5);

    private readonly Func<IReadOnlyList<HubAccount>> accountsProvider;
    private readonly Func<HubAccount, CancellationToken, Task<HubCheckInResult>> checkInAsync;
    private readonly Action<HubAccount, HubCheckInResult, DateTimeOffset>? onAccountResult;
    private readonly Func<HubCheckInWindowPolicy?>? windowPolicyProvider;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly SemaphoreSlim runLock = new(1, 1);

    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private HubMultiSiteSummary? latestSummary;
    private bool disposed;

    public ApiHubAutoCheckInScheduler(
        Func<IReadOnlyList<HubAccount>> accountsProvider,
        Func<HubAccount, CancellationToken, Task<HubCheckInResult>> checkInAsync,
        Action<HubAccount, HubCheckInResult, DateTimeOffset>? onAccountResult = null,
        Func<HubCheckInWindowPolicy?>? windowPolicyProvider = null)
    {
        this.accountsProvider = accountsProvider ?? throw new ArgumentNullException(nameof(accountsProvider));
        this.checkInAsync = checkInAsync ?? throw new ArgumentNullException(nameof(checkInAsync));
        this.onAccountResult = onAccountResult;
        this.windowPolicyProvider = windowPolicyProvider;
    }

    public ApiHubAutoCheckInScheduler(
        Func<IReadOnlyList<HubAccount>> accountsProvider,
        ApiHubClient client,
        Action<HubAccount, HubCheckInResult, DateTimeOffset>? onAccountResult = null,
        Func<HubCheckInWindowPolicy?>? windowPolicyProvider = null)
        : this(
            accountsProvider,
            (client ?? throw new ArgumentNullException(nameof(client))).CheckInAsync,
            onAccountResult, windowPolicyProvider)
    {
    }

    public event Action<HubAutoCheckInBatchResult>? SummaryUpdated;

    public bool IsRunning => loopTask is { IsCompleted: false } && loopCts is { IsCancellationRequested: false };

    public HubMultiSiteSummary? LatestSummary => Volatile.Read(ref latestSummary);

    public async Task StartAsync(TimeSpan interval, bool runImmediately = true, CancellationToken cancellationToken = default)
    {
        if (interval < MinimumInterval)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, $"Check-in interval must be at least {MinimumInterval.TotalMinutes} minutes.");

        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsRunning) return;

            await StopCoreAsync().ConfigureAwait(false);

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            loopCts = cts;
            loopTask = RunLoopAsync(interval, runImmediately, cts.Token);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public Task<HubAutoCheckInBatchResult> RunOnceAsync(CancellationToken cancellationToken = default) =>
        RunOnceAsync(DateTimeOffset.UtcNow, cancellationToken);

    public async Task<HubAutoCheckInBatchResult> RunOnceAsync(DateTimeOffset currentTime, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accounts = accountsProvider() ?? [];
            var attempted = 0;
            var succeeded = 0;
            var failed = 0;
            var localNow = currentTime.ToLocalTime();
            var window = windowPolicyProvider?.Invoke();
            window?.Validate();

            foreach (var account in accounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (account is null || !account.Enabled) continue;

                // Same-day local deduplication: skip accounts that already succeeded today.
                if (ApiHubAccountAggregator.IsCurrentPeriod(account, currentTime, window) &&
                    IsAccountSucceededStatus(account.LastStatus))
                {
                    continue;
                }

                if (window is not null && !window.IsEligibleUtc(currentTime, AccountSeed(account.Id)))
                {
                    account.LastStatus = "未到 UTC 签到窗口或今日分散执行时间";
                    continue;
                }

                // Respect per-account earliest check-in hour (e.g., AnyRouter after 08:00 local time).
                if (account.EarliestCheckInHour is int earliestHour && localNow.Hour < earliestHour)
                {
                    account.LastStatus = $"未到签到时间（需 {earliestHour:D2}:00 后）";
                    continue;
                }

                attempted++;
                HubCheckInResult result;
                try
                {
                    result = await checkInAsync(account, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result = new HubCheckInResult(HubCheckInState.Failed, "自动签到失败。");
                }

                var timestamp = currentTime;
                var message = account.RequireReloginBeforeCheckIn && result.State == HubCheckInState.LoginRequired
                    ? "会话需登出后重新登录，请点击「登出重登」后再签到。"
                    : result.Message;
                account.LastStatus = message.Length <= 500 ? message : message[..500];
                account.LastCheckedAt = timestamp;
                account.CheckInPeriodEndsAt = result.PeriodEndsAt;
                onAccountResult?.Invoke(account, result, timestamp);

                if (result.State is HubCheckInState.Succeeded or HubCheckInState.AlreadyChecked)
                    succeeded++;
                else if (result.State is not (HubCheckInState.Disabled or HubCheckInState.Cancelled))
                    failed++;
            }

            var completedAt = currentTime;
            var summary = ApiHubAccountAggregator.Summarize(accounts, completedAt);
            Volatile.Write(ref latestSummary, summary);
            var batch = new HubAutoCheckInBatchResult(completedAt, attempted, succeeded, failed, summary);
            SummaryUpdated?.Invoke(batch);
            return batch;
        }
        finally
        {
            runLock.Release();
        }
    }

    private static bool IsAccountSucceededStatus(string? status) =>
        status is not null &&
        (status.Contains("签到成功", StringComparison.Ordinal) ||
         status.Contains("今日已签到", StringComparison.Ordinal) || status.Contains("周期已签到", StringComparison.Ordinal) ||
         status.Contains("Succeeded", StringComparison.OrdinalIgnoreCase) ||
         status.Contains("AlreadyChecked", StringComparison.OrdinalIgnoreCase));

    public void RequestStop()
    {
        var cts = loopCts;
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task RunLoopAsync(TimeSpan interval, bool runImmediately, CancellationToken token)
    {
        try
        {
            if (runImmediately)
            {
                await RunOnceAsync(token).ConfigureAwait(false);
            }

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(NextDelay(interval, DateTimeOffset.UtcNow), token).ConfigureAwait(false);
                await RunOnceAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private TimeSpan NextDelay(TimeSpan interval, DateTimeOffset now)
    {
        var window = windowPolicyProvider?.Invoke();
        if (window is null) return interval;
        var next = now + interval;
        foreach (var account in accountsProvider().Where(account => account.Enabled))
        {
            var scheduled = window.NextScheduledUtc(now, AccountSeed(account.Id));
            if (scheduled < next) next = scheduled;
            if (!window.IsEligibleUtc(now, AccountSeed(account.Id))) continue;
            var completed = ApiHubAccountAggregator.IsCurrentPeriod(account, now, window) && IsAccountSucceededStatus(account.LastStatus);
            if (completed) continue;
            var retry = account.LastCheckedAt is { } attempted ? attempted + interval : now.AddMinutes(1);
            if (retry < now.AddSeconds(1)) retry = now.AddSeconds(1);
            if (retry < next) next = retry;
        }
        return next - now;
    }
    private static int AccountSeed(Guid id) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(id.ToByteArray());

    private async Task StopCoreAsync()
    {
        var cts = loopCts;
        var task = loopTask;
        loopCts = null;
        loopTask = null;

        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        cts?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var cts = loopCts;
        loopCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        lifecycle.Dispose();
        runLock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
            lifecycle.Dispose();
            runLock.Dispose();
        }
    }
}
