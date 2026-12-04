namespace AgentLauncher.Core;

public enum HubRoutingStrategy
{
    Sequential,
    LeastLatency,
    Weighted
}

public sealed record HubModelPricing(
    string ModelPattern,
    decimal InputPerMillionUsd,
    decimal OutputPerMillionUsd,
    decimal? PerImageUsd = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ModelPattern) || ModelPattern.Length > 160 || ModelPattern.Any(char.IsControl))
            throw new InvalidDataException("模型定价匹配模式无效。");
        if (InputPerMillionUsd < 0m || OutputPerMillionUsd < 0m || PerImageUsd is < 0 or > 1000000m)
            throw new InvalidDataException("模型单价不能为负数。");
    }
}

public sealed record HubModelUsageSummary(
    string ModelAlias,
    int RequestCount,
    int SuccessCount,
    int ErrorCount,
    long TotalInputTokens,
    long TotalOutputTokens,
    decimal EstimatedCostUsd,
    double AverageLatencyMs);

public sealed record HubUpstreamProbeResult(
    Guid UpstreamId,
    string Name,
    bool Success,
    long LatencyMs,
    int StatusCode,
    int DiscoveredModelCount,
    string? ErrorMessage);
