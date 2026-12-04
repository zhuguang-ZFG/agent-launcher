using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ApiHubAnalyticsService
{
    private const int ProbeTimeoutSeconds = 5;
    private const int MaxProbeResponseBytes = 2 * 1024 * 1024;
    private static readonly Regex BearerTokenRegex = new(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SkTokenRegex = new(@"sk-[A-Za-z0-9\-_]{6,}", RegexOptions.Compiled);

    public static HubModelUsageSummary[] SummarizeUsage(
        IEnumerable<HubUsageLogEntry> logs,
        IEnumerable<HubModelPricing>? pricing = null)
    {
        ArgumentNullException.ThrowIfNull(logs);

        var pricingList = pricing?.ToArray() ?? [];
        foreach (var item in pricingList)
        {
            if (item is null) throw new InvalidDataException("模型定价配置不能为空。");
            item.Validate();
        }

        var groups = new Dictionary<string, UsageAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in logs)
        {
            if (entry is null) continue;
            var alias = string.IsNullOrWhiteSpace(entry.ModelAlias) ? "(unknown)" : entry.ModelAlias.Trim();
            if (!groups.TryGetValue(alias, out var acc))
            {
                acc = new UsageAccumulator(alias);
                groups[alias] = acc;
            }

            acc.RequestCount++;
            var isSuccess = entry.StatusCode is >= 200 and < 300 && string.IsNullOrEmpty(entry.ErrorCode);
            if (isSuccess) acc.SuccessCount++;
            else acc.ErrorCount++;

            if (entry.InputTokens is > 0) acc.TotalInputTokens += entry.InputTokens.Value;
            if (entry.OutputTokens is > 0) acc.TotalOutputTokens += entry.OutputTokens.Value;
            if (entry.ImageCount is > 0) acc.TotalImages += entry.ImageCount.Value;
            if (entry.LatencyMs > 0) acc.TotalLatencyMs += entry.LatencyMs;
        }

        var results = new List<HubModelUsageSummary>(groups.Count);
        foreach (var acc in groups.Values)
        {
            var matched = MatchPricing(acc.ModelAlias, pricingList);
            var cost = 0m;
            if (matched is not null)
            {
                var inputCost = (decimal)acc.TotalInputTokens / 1_000_000m * matched.InputPerMillionUsd;
                var outputCost = (decimal)acc.TotalOutputTokens / 1_000_000m * matched.OutputPerMillionUsd;
                cost = Math.Round(matched.PerImageUsd is { } perImage ? acc.TotalImages * perImage : inputCost + outputCost, 6, MidpointRounding.AwayFromZero);
            }

            var avgLatency = acc.RequestCount > 0 ? Math.Round((double)acc.TotalLatencyMs / acc.RequestCount, 2) : 0d;
            results.Add(new HubModelUsageSummary(
                acc.ModelAlias,
                acc.RequestCount,
                acc.SuccessCount,
                acc.ErrorCount,
                acc.TotalInputTokens,
                acc.TotalOutputTokens,
                cost,
                avgLatency));
        }

        return results
            .OrderByDescending(item => item.RequestCount)
            .ThenBy(item => item.ModelAlias, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static HubUpstream[] SelectOrderedUpstreams(
        IEnumerable<HubUpstream> upstreams,
        IReadOnlyDictionary<Guid, HubUpstreamHealth>? healthMap,
        HubRoutingStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(upstreams);

        var enabled = upstreams.Where(u => u is not null && u.Enabled).ToArray();
        if (enabled.Length <= 1 || strategy == HubRoutingStrategy.Sequential)
            return enabled;

        var now = DateTimeOffset.UtcNow;
        var indexed = enabled.Select((upstream, index) =>
        {
            HubUpstreamHealth? health = null;
            healthMap?.TryGetValue(upstream.Id, out health);
            var inCooldown = health is not null &&
                (string.Equals(health.State, "Cooldown", StringComparison.OrdinalIgnoreCase)
                 || (health.CooldownUntil is { } until && until > now));
            var failures = health?.ConsecutiveFailures ?? 0;
            var latency = health?.LastLatencyMs ?? 0L;
            return (Upstream: upstream, Index: index, InCooldown: inCooldown, Failures: failures, Latency: latency);
        });

        return strategy switch
        {
            HubRoutingStrategy.LeastLatency => indexed
                .OrderBy(x => x.InCooldown ? 2 : x.Failures > 0 ? 1 : 0)
                .ThenBy(x => x.Failures)
                .ThenBy(x => x.Latency > 0 ? 0 : 1)
                .ThenBy(x => x.Latency > 0 ? x.Latency : long.MaxValue)
                .ThenBy(x => x.Index)
                .Select(x => x.Upstream)
                .ToArray(),

            HubRoutingStrategy.Weighted => indexed
                .OrderBy(x => x.InCooldown ? 2 : x.Failures > 0 ? 1 : 0)
                .ThenByDescending(x => x.Upstream.Weight)
                .ThenBy(x => x.Failures)
                .ThenBy(x => x.Latency > 0 ? 0 : 1)
                .ThenBy(x => x.Latency > 0 ? x.Latency : long.MaxValue)
                .ThenBy(x => x.Index)
                .Select(x => x.Upstream)
                .ToArray(),

            _ => enabled
        };
    }

    public static async Task<HubUpstreamProbeResult> ProbeUpstreamAsync(
        HubUpstream upstream,
        string apiKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new HubUpstreamProbeResult(upstream.Id, upstream.Name, false, 0, 0, 0, "上游 API 密钥不能为空。");

        string probeUrl;
        try
        {
            var baseUrl = HubUrls.NormalizeUpstream(upstream.BaseUrl, upstream.AllowInsecureHttp);
            if (upstream.Protocol == "gemini")
            {
                if (baseUrl.EndsWith("/v1beta", StringComparison.Ordinal))
                    baseUrl = baseUrl[..^"/v1beta".Length];
                probeUrl = baseUrl + "/v1beta/models";
            }
            else
            {
                if (!baseUrl.EndsWith("/v1", StringComparison.Ordinal))
                    baseUrl += "/v1";
                probeUrl = baseUrl + "/models";
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new HubUpstreamProbeResult(upstream.Id, upstream.Name, false, 0, 0, 0, RedactSecrets(ex.Message, apiKey));
        }

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, probeUrl);

        if (upstream.Protocol == "gemini")
        {
            if (upstream.AuthMode == "api-key")
                request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        else if (upstream.AuthMode == "api-key")
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (upstream.Protocol == "anthropic")
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds));

        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            var body = await ReadBoundedBodyAsync(response.Content, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            if (statusCode is >= 200 and < 300)
            {
                var modelCount = CountDiscoveredModels(body);
                return new HubUpstreamProbeResult(upstream.Id, upstream.Name, true, sw.ElapsedMilliseconds, statusCode, modelCount, null);
            }

            var detail = string.IsNullOrWhiteSpace(body)
                ? $"上游返回 HTTP {statusCode}。"
                : $"上游返回 HTTP {statusCode}：{RedactSecrets(body, apiKey)}";
            return new HubUpstreamProbeResult(upstream.Id, upstream.Name, false, sw.ElapsedMilliseconds, statusCode, 0, detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new HubUpstreamProbeResult(upstream.Id, upstream.Name, false, sw.ElapsedMilliseconds, 0, 0, "上游探测超时（5 秒）。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            sw.Stop();
            return new HubUpstreamProbeResult(upstream.Id, upstream.Name, false, sw.ElapsedMilliseconds, 0, 0, RedactSecrets(ex.Message, apiKey));
        }
    }

    private static HubModelPricing? MatchPricing(string modelAlias, HubModelPricing[] pricingList)
    {
        if (pricingList.Length == 0) return null;

        foreach (var item in pricingList)
        {
            if (string.Equals(item.ModelPattern.Trim(), modelAlias, StringComparison.OrdinalIgnoreCase))
                return item;
        }

        HubModelPricing? best = null;
        var bestScore = -1;
        foreach (var item in pricingList)
        {
            var pattern = item.ModelPattern.Trim();
            if (!WildcardMatch(modelAlias, pattern)) continue;
            var score = pattern.Replace("*", "", StringComparison.Ordinal).Length;
            if (score > bestScore)
            {
                bestScore = score;
                best = item;
            }
        }
        return best;
    }

    private static bool WildcardMatch(string input, string pattern)
    {
        if (pattern == "*") return true;
        if (!pattern.Contains('*', StringComparison.Ordinal))
            return string.Equals(input, pattern, StringComparison.OrdinalIgnoreCase);

        var parts = pattern.Split('*');
        var pos = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) continue;
            if (i == 0)
            {
                if (!input.StartsWith(part, StringComparison.OrdinalIgnoreCase)) return false;
                pos = part.Length;
            }
            else if (i == parts.Length - 1)
            {
                return input.Length - pos >= part.Length && input.EndsWith(part, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var idx = input.IndexOf(part, pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return false;
                pos = idx + part.Length;
            }
        }
        return true;
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (ms.Length < MaxProbeResponseBytes)
        {
            var toRead = (int)Math.Min(buffer.Length, MaxProbeResponseBytes - ms.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int CountDiscoveredModels(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return root.GetArrayLength();
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    return data.GetArrayLength();
                if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                    return models.GetArrayLength();
            }
        }
        catch (JsonException) { }
        return 0;
    }

    private static string RedactSecrets(string? text, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未知错误。";
        var sanitized = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (!string.IsNullOrEmpty(apiKey))
            sanitized = sanitized.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal);
        sanitized = BearerTokenRegex.Replace(sanitized, "Bearer [REDACTED]");
        sanitized = SkTokenRegex.Replace(sanitized, "[REDACTED]");
        return sanitized.Length > 240 ? sanitized[..240] + "..." : sanitized;
    }

    private sealed class UsageAccumulator(string modelAlias)
    {
        public string ModelAlias { get; } = modelAlias;
        public int RequestCount { get; set; }
        public int SuccessCount { get; set; }
        public int ErrorCount { get; set; }
        public long TotalInputTokens { get; set; }
        public long TotalImages { get; set; }
        public long TotalOutputTokens { get; set; }
        public long TotalLatencyMs { get; set; }
    }
}
