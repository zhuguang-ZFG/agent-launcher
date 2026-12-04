using AgentLauncher.Core;

namespace AgentLauncher.Windows;

internal static class ApiHubAdminUsageAccounting
{
    internal static bool Known(HubUsageLogEntry? entry) => entry is { StatusCode: >= 200 and < 300, ErrorCode: null }
        && (entry.ImageCount is > 0 || entry.InputTokens is >= 0 && entry.OutputTokens is >= 0);
    internal static decimal? Cost(HubUsageLogEntry? entry, HubModelPricing? price)
    {
        if (!Known(entry) || price is null) return null;
        if (entry!.ImageCount is { } images) return price.PerImageUsd is { } rate ? images * rate : null;
        if (price.PerImageUsd is not null) return null;
        return entry.InputTokens!.Value / 1_000_000m * price.InputPerMillionUsd + entry.OutputTokens!.Value / 1_000_000m * price.OutputPerMillionUsd;
    }
    internal static decimal ImageReservation(HubModelPricing? price, long images)
    {
        if (images is < 1 or > 10 || price?.PerImageUsd is not { } rate) throw new InvalidDataException("budget_image_price_missing");
        return images * rate;
    }
}
