namespace AgentLauncher.Core;

public sealed class GatewayBudgetPolicy
{
    public long? DailyTokenLimit { get; set; }
    public decimal? DailyUsdLimit { get; set; }
    public int CooldownSecondsOn429 { get; set; } = 60;
    // Explicit estimates supplied by the operator; no inferred vendor prices.
    public List<HubModelPricing> Pricing { get; set; } = [];

    public GatewayBudgetPolicy Copy() => new()
    {
        DailyTokenLimit = DailyTokenLimit,
        DailyUsdLimit = DailyUsdLimit,
        CooldownSecondsOn429 = CooldownSecondsOn429,
        Pricing = Pricing.ToList()
    };

    public void Validate()
    {
        if (DailyTokenLimit is <= 0)
            throw new InvalidDataException("每日 Token 上限必须大于 0。");
        if (DailyUsdLimit is <= 0m)
            throw new InvalidDataException("每日费用上限必须大于 0。");
        if (CooldownSecondsOn429 is < 1 or > 86400)
            throw new InvalidDataException("429 冷却秒数必须在 1 到 86400 之间。");
        if (Pricing is null || Pricing.Count > 512 || Pricing.Any(price => price is null)
            || Pricing.Select(price => price.ModelPattern).Distinct(StringComparer.Ordinal).Count() != Pricing.Count)
            throw new InvalidDataException("预算价格表无效、重复或超过 512 项。");
        foreach (var price in Pricing)
        {
            price.Validate();
            if (price.ModelPattern != price.ModelPattern.Trim() || price.ModelPattern[..^1].Contains('*')
                || price.InputPerMillionUsd > 1_000_000m || price.OutputPerMillionUsd > 1_000_000m)
                throw new InvalidDataException("预算价格使用精确模型别名或末尾 *，每百万 Token 单价不得超过 1000000 USD。");
        }
    }
}

public sealed record GatewayBudgetStatus(
    bool Allowed,
    bool IsTripped,
    long UsedTokensToday,
    decimal EstimatedUsdToday,
    string Reason,
    bool IsUsageKnown = true,
    bool IsCostKnown = true,
    int PendingRequests = 0,
    string ErrorCode = "",
    long ImagesToday = 0);
