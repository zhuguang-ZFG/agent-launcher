namespace AgentLauncher.Core;

public sealed class HubCheckInWindowPolicy
{
    public TimeSpan WindowStart { get; set; } = new(8, 0, 0);
    public TimeSpan WindowEnd { get; set; } = new(10, 0, 0);
    public int JitterMinutes { get; set; } = 15;

    public HubCheckInWindowPolicy Copy() => new()
    {
        WindowStart = WindowStart,
        WindowEnd = WindowEnd,
        JitterMinutes = JitterMinutes
    };

    public void Validate()
    {
        if (WindowStart < TimeSpan.Zero || WindowStart >= TimeSpan.FromDays(1))
            throw new InvalidDataException("每日签到窗口开始时间必须在 00:00:00 到 23:59:59 之间。");
        if (WindowEnd < TimeSpan.Zero || WindowEnd > TimeSpan.FromDays(1))
            throw new InvalidDataException("每日签到窗口结束时间必须在 00:00:00 到 24:00:00 之间。");
        if (WindowEnd == WindowStart)
            throw new InvalidDataException("每日签到窗口开始与结束不能相同；全天请使用 00:00 至 24:00。");
        if (JitterMinutes is < 0 or > 60)
            throw new InvalidDataException("签到抖动分钟数必须在 0 到 60 之间。");
    }

    public DateTimeOffset NextScheduledUtc(DateTimeOffset now, int seed)
    {
        Validate();
        var utcNow = now.ToUniversalTime();
        var baseDate = WindowDateUtc(now);
        var todayCandidate = ScheduledStart(baseDate, seed);
        if (todayCandidate > utcNow)
            return todayCandidate;
        return ScheduledStart(baseDate.AddDays(1), seed);
    }

    public DateTimeOffset WindowDateUtc(DateTimeOffset now)
    {
        Validate(); var utc = now.ToUniversalTime();
        var date = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        return WindowEnd < WindowStart && utc.TimeOfDay < WindowEnd ? date.AddDays(-1) : date;
    }

    public bool IsEligibleUtc(DateTimeOffset now, int seed)
    {
        var date = WindowDateUtc(now);
        var end = date + WindowEnd + (WindowEnd < WindowStart ? TimeSpan.FromDays(1) : TimeSpan.Zero);
        return now >= ScheduledStart(date, seed) && now < end;
    }

    private DateTimeOffset ScheduledStart(DateTimeOffset date, int seed)
    {
        var span = WindowEnd - WindowStart + (WindowEnd < WindowStart ? TimeSpan.FromDays(1) : TimeSpan.Zero);
        var maximum = Math.Min((long)JitterMinutes * 60L, Math.Max(0L, (long)span.TotalSeconds - 1L));
        return date + WindowStart + ComputeJitter(seed, date.Year * 1000 + date.DayOfYear, maximum);
    }

    private TimeSpan ComputeJitter(int seed, int dayKey, long maxJitterSeconds)
    {
        if (JitterMinutes == 0 || maxJitterSeconds <= 0)
            return TimeSpan.Zero;

        var exclusiveBound = (int)Math.Min(int.MaxValue, maxJitterSeconds + 1L);
        if (exclusiveBound <= 1)
            return TimeSpan.Zero;

        unchecked
        {
            uint hash = (uint)seed * 2654435761u ^ (uint)dayKey * 2246822519u;
            hash ^= hash >> 16;
            hash *= 0x85ebca6bu;
            hash ^= hash >> 13;
            hash *= 0xc2b2ae35u;
            hash ^= hash >> 16;
            var offsetSeconds = (int)(hash % (uint)exclusiveBound);
            return TimeSpan.FromSeconds(offsetSeconds);
        }
    }
}

public sealed record HubQuotaBalanceItem(
    Guid AccountId,
    string Name,
    decimal RemainingUsd,
    decimal? UsedUsd,
    bool Unlimited,
    bool IsReferenceEstimate = false,
    string Basis = "");

public sealed record HubQuotaBalanceSummary(
    int TotalAccounts,
    int AccountsWithQuota,
    decimal TotalRemainingQuotaUsd,
    decimal TotalUsedQuotaUsd,
    HubQuotaBalanceItem[] Items);

public sealed class HubEncryptedBundle
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string SaltBase64 { get; set; } = "";
    public string NonceBase64 { get; set; } = "";
    public string TagBase64 { get; set; } = "";
    public string CiphertextBase64 { get; set; } = "";

    public void Validate()
    {
        if (FormatVersion != CurrentFormatVersion)
            throw new InvalidDataException("不支持的加密配置包版本。");
        if (string.IsNullOrWhiteSpace(SaltBase64)
            || string.IsNullOrWhiteSpace(NonceBase64)
            || string.IsNullOrWhiteSpace(TagBase64)
            || string.IsNullOrWhiteSpace(CiphertextBase64))
            throw new InvalidDataException("加密配置包结构不完整。");
    }
}
