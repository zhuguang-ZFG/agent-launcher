using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ClashSubscriptionUpdateService
{
    public static IReadOnlyList<Guid> DueProfiles(ClashStoreState state, DateTimeOffset now) => state.Profiles
        .Where(p => p.AutoUpdate && p.EncryptedSubscriptionUrl.Length > 0
            && now - (p.LastRefreshAttemptUtc ?? p.UpdatedAtUtc) >= TimeSpan.FromMinutes(Math.Clamp(p.UpdateIntervalMinutes, 5, 10080)))
        .Select(p => p.Id).ToArray();

    public static async Task<ClashProfileEntry> RefreshAsync(Guid profileId, Func<ClashProfileEntry, CancellationToken, Task> validateAndApply,
        Func<ClashProfileEntry, CancellationToken, Task>? rollback = null, string? dataRoot = null, CancellationToken ct = default)
    {
        var original = ClashControllerService.LoadState(dataRoot).Profiles.Single(p => p.Id == profileId);
        var applied = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var candidate = await ClashControllerService.DownloadRefreshCandidateAsync(profileId, dataRoot, ct).ConfigureAwait(false);
            await validateAndApply(candidate, ct).ConfigureAwait(false); applied = true;
            ct.ThrowIfCancellationRequested();
            var state = ClashControllerService.LoadState(dataRoot); var position = state.Profiles.FindIndex(p => p.Id == profileId);
            if (position < 0 || state.Profiles[position].EncryptedConfig != original.EncryptedConfig
                || state.Profiles[position].EncryptedSubscriptionUrl != original.EncryptedSubscriptionUrl
                || state.Profiles[position].EncryptedEnhancements != original.EncryptedEnhancements)
                throw new IOException("更新期间订阅被其它窗口修改，未覆盖已有配置。");
            var latest = state.Profiles[position];
            candidate.AutoUpdate = latest.AutoUpdate; candidate.UpdateIntervalMinutes = latest.UpdateIntervalMinutes; candidate.Name = latest.Name;
            candidate.SelectedNodes = latest.SelectedNodes; candidate.IsActive = latest.IsActive;
            state.Profiles[position] = candidate; ClashControllerService.SaveState(state, dataRoot); return candidate;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Exception? rollbackError = null;
            if (applied && rollback is not null)
            { try { await rollback(original, CancellationToken.None).ConfigureAwait(false); } catch (Exception failure) when (failure is not OutOfMemoryException) { rollbackError = failure; } }
            var state = ClashControllerService.LoadState(dataRoot); var profile = state.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is not null) { profile.LastRefreshAttemptUtc = DateTimeOffset.UtcNow; profile.LastRefreshError = rollbackError is not null ? "更新失败且运行配置回滚未确认，请停止并重新启动。" : ex is OperationCanceledException ? "更新已取消，保留旧配置。" : ClashOwnedSession.SanitizeLog(ex.Message); ClashControllerService.SaveState(state, dataRoot); }
            if (rollbackError is not null) throw new IOException("订阅更新失败且运行配置回滚未确认。", new AggregateException(ex, rollbackError));
            throw;
        }
    }
}
