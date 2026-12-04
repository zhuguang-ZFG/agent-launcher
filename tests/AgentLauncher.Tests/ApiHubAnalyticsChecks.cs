using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubAnalyticsChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("A01 usage aggregation and cost calculation", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var logs = new[]
            {
                new HubUsageLogEntry(now, "openai", "GPT-4o", "primary", 200, 120, 1_000_000, 500_000, null),
                new HubUsageLogEntry(now, "openai", "gpt-4o", "backup", 502, 300, 200_000, 0, "upstream_error"),
                new HubUsageLogEntry(now, "anthropic", "claude-3-7-sonnet", "claude", 200, 200, 500_000, 250_000, null),
                new HubUsageLogEntry(now, "openai", "unpriced-model", "primary", 200, 50, 100_000, 50_000, null)
            };
            var pricing = new[]
            {
                new HubModelPricing("gpt-4o", 2.50m, 10.00m),
                new HubModelPricing("claude-3-7-*", 3.00m, 15.00m)
            };

            var summaries = ApiHubAnalyticsService.SummarizeUsage(logs, pricing);
            Require(summaries.Length == 3, $"expected 3 model summaries, got {summaries.Length}");

            var gpt = summaries.Single(s => s.ModelAlias.Equals("gpt-4o", StringComparison.OrdinalIgnoreCase));
            Require(gpt.RequestCount == 2 && gpt.SuccessCount == 1 && gpt.ErrorCount == 1, "gpt counts");
            Require(gpt.TotalInputTokens == 1_200_000 && gpt.TotalOutputTokens == 500_000, "gpt tokens");
            Require(gpt.AverageLatencyMs == 210d, $"expected avg latency 210, got {gpt.AverageLatencyMs}");
            // 1.2M * 2.50 + 0.5M * 10.00 = 3.00 + 5.00 = 8.00
            Require(gpt.EstimatedCostUsd == 8.00m, $"expected 8.00m, got {gpt.EstimatedCostUsd}");

            var claude = summaries.Single(s => s.ModelAlias == "claude-3-7-sonnet");
            // 0.5M * 3.00 + 0.25M * 15.00 = 1.50 + 3.75 = 5.25
            Require(claude.EstimatedCostUsd == 5.25m, $"expected 5.25m, got {claude.EstimatedCostUsd}");

            var unpriced = summaries.Single(s => s.ModelAlias == "unpriced-model");
            Require(unpriced.EstimatedCostUsd == 0m, "unpriced model cost should be 0");
        });

        test("A02 routing strategies Sequential, LeastLatency, and Weighted", () =>
        {
            var u1 = new HubUpstream { Id = Guid.NewGuid(), Name = "slow-healthy", BaseUrl = "https://a.example.invalid", EncryptedApiKey = "k", Enabled = true, Weight = 3, Models = new() { ["m"] = "m" } };
            var u2 = new HubUpstream { Id = Guid.NewGuid(), Name = "fast-healthy", BaseUrl = "https://b.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };
            var u3 = new HubUpstream { Id = Guid.NewGuid(), Name = "cooldown", BaseUrl = "https://c.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };
            var u4 = new HubUpstream { Id = Guid.NewGuid(), Name = "disabled", BaseUrl = "https://d.example.invalid", EncryptedApiKey = "k", Enabled = false, Models = new() { ["m"] = "m" } };

            var health = new Dictionary<Guid, HubUpstreamHealth>
            {
                [u1.Id] = new(u1.Id, u1.Name, "Healthy", 0, 450, null, ""),
                [u2.Id] = new(u2.Id, u2.Name, "Healthy", 0, 80, null, ""),
                [u3.Id] = new(u3.Id, u3.Name, "Cooldown", 3, 20, DateTimeOffset.UtcNow.AddMinutes(1), "502")
            };

            var seq = ApiHubAnalyticsService.SelectOrderedUpstreams([u1, u2, u3, u4], health, HubRoutingStrategy.Sequential);
            Require(seq.Select(u => u.Name).SequenceEqual(["slow-healthy", "fast-healthy", "cooldown"]), "sequential order");

            var least = ApiHubAnalyticsService.SelectOrderedUpstreams([u1, u2, u3, u4], health, HubRoutingStrategy.LeastLatency);
            Require(least.Select(u => u.Name).SequenceEqual(["fast-healthy", "slow-healthy", "cooldown"]), "least latency order");

            var weighted = ApiHubAnalyticsService.SelectOrderedUpstreams([u1, u2, u3, u4], health, HubRoutingStrategy.Weighted);
            Require(weighted.Select(u => u.Name).SequenceEqual(["fast-healthy", "slow-healthy", "cooldown"]), "weighted order");

            var wSlow = new HubUpstream { Id = Guid.NewGuid(), Name = "heavy-slower", BaseUrl = "https://e.example.invalid", EncryptedApiKey = "k", Enabled = true, Weight = 5, Models = new() { ["m"] = "m" } };
            var wFast = new HubUpstream { Id = Guid.NewGuid(), Name = "light-faster", BaseUrl = "https://f.example.invalid", EncryptedApiKey = "k", Enabled = true, Weight = 1, Models = new() { ["m"] = "m" } };
            var weightedHealth = new Dictionary<Guid, HubUpstreamHealth>
            {
                [wSlow.Id] = new(wSlow.Id, wSlow.Name, "Healthy", 0, 200, null, ""),
                [wFast.Id] = new(wFast.Id, wFast.Name, "Healthy", 0, 50, null, "")
            };
            var weightedByWeight = ApiHubAnalyticsService.SelectOrderedUpstreams([wFast, wSlow], weightedHealth, HubRoutingStrategy.Weighted);
            Require(weightedByWeight.Select(u => u.Name).SequenceEqual(["heavy-slower", "light-faster"]), "Weighted must prioritize higher weight even with higher latency");
            var leastByLatency = ApiHubAnalyticsService.SelectOrderedUpstreams([wFast, wSlow], weightedHealth, HubRoutingStrategy.LeastLatency);
            Require(leastByLatency.Select(u => u.Name).SequenceEqual(["light-faster", "heavy-slower"]), "LeastLatency must prioritize lower latency regardless of weight");

            foreach (var badWeight in new[] { 0, 1001 })
            {
                var invalid = new HubUpstream { Id = Guid.NewGuid(), Name = "bad", BaseUrl = "https://bad.example.invalid", EncryptedApiKey = "k", Weight = badWeight, Models = new() { ["m"] = "m" } };
                var rejected = false;
                try { invalid.Validate(); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected, $"Weight {badWeight} should be rejected");
            }
        });

        test("A03 ProbeUpstreamAsync loopback success, secret redaction, and no redirect", () =>
        {
            var port = GetFreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            const string secretKey = "sk-super-secret-probe-key-12345";

            using var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();

            var serverTask = Task.Run(async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    var ctx = await listener.GetContextAsync();
                    var path = ctx.Request.Url?.AbsolutePath ?? "";
                    if (path == "/ok/v1/models")
                    {
                        var payload = Encoding.UTF8.GetBytes("""{"data":[{"id":"gpt-4o"},{"id":"gpt-4o-mini"}]}""");
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(payload);
                    }
                    else if (path == "/err/v1/models")
                    {
                        var payload = Encoding.UTF8.GetBytes($"invalid key {secretKey} and Bearer {secretKey}");
                        ctx.Response.StatusCode = 401;
                        await ctx.Response.OutputStream.WriteAsync(payload);
                    }
                    else if (path == "/redir/v1/models")
                    {
                        ctx.Response.StatusCode = 302;
                        ctx.Response.Headers["Location"] = prefix + "ok/v1/models";
                    }
                    ctx.Response.Close();
                }
            });

            var okUpstream = new HubUpstream { Id = Guid.NewGuid(), Name = "ok", BaseUrl = prefix + "ok", EncryptedApiKey = "enc", Protocol = "openai", AuthMode = "bearer", Models = new() { ["m"] = "m" } };
            var okResult = ApiHubAnalyticsService.ProbeUpstreamAsync(okUpstream, secretKey).GetAwaiter().GetResult();
            Require(okResult.Success && okResult.StatusCode == 200 && okResult.DiscoveredModelCount == 2 && okResult.LatencyMs >= 0 && okResult.ErrorMessage is null, "probe ok");

            var errUpstream = new HubUpstream { Id = Guid.NewGuid(), Name = "err", BaseUrl = prefix + "err", EncryptedApiKey = "enc", Protocol = "openai", AuthMode = "bearer", Models = new() { ["m"] = "m" } };
            var errResult = ApiHubAnalyticsService.ProbeUpstreamAsync(errUpstream, secretKey).GetAwaiter().GetResult();
            Require(!errResult.Success && errResult.StatusCode == 401, "probe 401");
            Require(errResult.ErrorMessage is not null && !errResult.ErrorMessage.Contains(secretKey, StringComparison.Ordinal), "secret must be redacted");

            var redirUpstream = new HubUpstream { Id = Guid.NewGuid(), Name = "redir", BaseUrl = prefix + "redir", EncryptedApiKey = "enc", Protocol = "openai", AuthMode = "bearer", Models = new() { ["m"] = "m" } };
            var redirResult = ApiHubAnalyticsService.ProbeUpstreamAsync(redirUpstream, secretKey).GetAwaiter().GetResult();
            Require(!redirResult.Success && redirResult.StatusCode == 302, "redirect must not be followed");

            serverTask.GetAwaiter().GetResult();
        });
    }

    private static int GetFreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
