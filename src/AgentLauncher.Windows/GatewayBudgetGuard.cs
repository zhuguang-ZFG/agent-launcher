using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class GatewayBudgetGuard
{
    public static HubModelPricing? MatchPricing(string modelAlias, IEnumerable<HubModelPricing> pricing)
    {
        // Exact aliases take priority; a trailing wildcard is opt-in and longest wins.
        var prices = pricing.ToArray();
        return prices.FirstOrDefault(price => price.ModelPattern.Equals(modelAlias, StringComparison.Ordinal))
            ?? prices.Where(price => price.ModelPattern.EndsWith('*') && modelAlias.StartsWith(price.ModelPattern[..^1], StringComparison.Ordinal))
                .OrderByDescending(price => price.ModelPattern.Length).FirstOrDefault();
    }

    public static GatewayBudgetStatus EvaluateDailyBudget(
        IEnumerable<HubUsageLogEntry> logs,
        IEnumerable<HubModelPricing>? pricing,
        GatewayBudgetPolicy policy,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(logs); ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        var prices = (pricing ?? policy.Pricing).ToArray();
        foreach (var price in prices) price.Validate();
        var today = (now ?? DateTimeOffset.Now).ToLocalTime().Date;
        long input = 0, output = 0, images = 0;
        decimal cost = 0;
        var usageKnown = true; var costKnown = true;
        foreach (var entry in logs.Where(entry => entry.Timestamp.ToLocalTime().Date == today))
        {
            if (entry.UpstreamName == "budget-guard" || entry.ErrorCode == "upstream_unavailable" && entry.StatusCode == 503) continue;
            if (entry.InputTokens is >= 0) input = checked(input + entry.InputTokens.Value);
            if (entry.OutputTokens is >= 0) output = checked(output + entry.OutputTokens.Value);
            images = checked(images + (entry.ImageCount ?? 0));
            var known = ApiHubAdminUsageAccounting.Known(entry);
            usageKnown &= known;
            var price = MatchPricing(entry.ModelAlias, prices);
            var entryCost = ApiHubAdminUsageAccounting.Cost(entry, price);
            costKnown &= entryCost is not null;
            if (entryCost is { } knownCost) cost += knownCost;
        }
        return EvaluateTotals(checked(input + output), cost, usageKnown, costKnown, 0, policy) with { ImagesToday = images };
    }

    public static GatewayBudgetStatus EvaluateTotals(long tokens, decimal knownUsd, bool usageKnown, bool costKnown, int pending, GatewayBudgetPolicy policy)
    {
        policy.Validate();
        var enforced = policy.DailyTokenLimit is not null || policy.DailyUsdLimit is not null;
        var uncertain = enforced && (!usageKnown || pending > 0 || policy.DailyUsdLimit is not null && !costKnown);
        var tokenTripped = policy.DailyTokenLimit is { } tokenLimit && tokens >= tokenLimit;
        var usdTripped = policy.DailyUsdLimit is { } usdLimit && knownUsd >= usdLimit;
        var tripped = uncertain || tokenTripped || usdTripped;
        var reason = uncertain ? "今日用量、费用或在途请求尚未核实；停止网关后核对上游账单并登记总额。"
            : tokenTripped && usdTripped ? "已达到每日 Token 与费用预算上限。"
            : tokenTripped ? "已达到每日 Token 预算上限。"
            : usdTripped ? "已达到每日费用预算上限。"
            : !usageKnown || !costKnown || pending > 0 ? "已知累计仅为下限，仍有未核实用量或费用。"
            : "在每日预算范围内。";
        return new(!tripped, tripped, tokens, knownUsd, reason, usageKnown && pending == 0, costKnown && pending == 0, pending,
            uncertain ? "budget_accounting_unknown" : tripped ? "budget_exceeded" : "");
    }
    public static HubUpstream? SelectNextAvailableUpstream(
        IEnumerable<HubUpstream> candidates,
        IReadOnlyDictionary<Guid, HubUpstreamHealth>? healthMap,
        Guid? failed429UpstreamId = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var now = DateTimeOffset.UtcNow;
        foreach (var candidate in candidates)
        {
            if (candidate is null || !candidate.Enabled)
                continue;

            if (failed429UpstreamId is { } failedId && candidate.Id == failedId)
                continue;

            if (healthMap is not null && healthMap.TryGetValue(candidate.Id, out var health) && health is not null)
            {
                var inCooldown = string.Equals(health.State, "Cooldown", StringComparison.OrdinalIgnoreCase)
                    || (health.CooldownUntil is { } until && until > now);
                if (inCooldown)
                    continue;
            }

            return candidate;
        }

        return null;
    }
}
