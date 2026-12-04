namespace AgentLauncher.Core;

public sealed record GatewayUsageDay
{
    public required DateOnly Date { get; init; }
    public required long InputTokens { get; set; }
    public required long OutputTokens { get; set; }
    public required decimal KnownUsd { get; set; }
    public required bool UsageUnknown { get; set; }
    public required bool CostUnknown { get; set; }
    public long Images { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
}

public sealed record GatewayPendingUsage
{
    public required Guid Id { get; init; }
    public required DateOnly Date { get; init; }
    public required HubModelPricing? Pricing { get; init; }
}

public sealed record GatewayUsageLedger
{
    public required int SchemaVersion { get; init; }
    public required DateOnly LatestDate { get; set; }
    public required List<GatewayUsageDay> Days { get; init; }
    public required List<GatewayPendingUsage> Pending { get; init; }

    public void Validate()
    {
        if (SchemaVersion != 1 || LatestDate == default || Days is null || Days.Count > 32 || Pending is null || Pending.Count > 16
            || Days.Any(day => day is null || day.Date == default || day.Date > LatestDate || day.InputTokens < 0 || day.OutputTokens < 0
                || day.InputTokens > long.MaxValue - day.OutputTokens || day.KnownUsd < 0 || day.Images < 0)
            || Days.Select(day => day.Date).Distinct().Count() != Days.Count
            || Pending.Any(item => item is null || item.Id == Guid.Empty || item.Date == default || item.Date > LatestDate || !Days.Any(day => day.Date == item.Date))
            || Pending.Select(item => item.Id).Distinct().Count() != Pending.Count)
            throw new InvalidDataException("网关日账本结构无效，保留文件并停止提交请求。");
        foreach (var pending in Pending) pending.Pricing?.Validate();
    }
}
