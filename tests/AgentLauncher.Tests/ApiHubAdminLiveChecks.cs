using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

// Explicit opt-in CLI only. Never called by normal test suites or CI.
internal static class ApiHubAdminLiveChecks
{
    public static async Task<int> RunDataEndpointsAsync(string sourceDatabase, string migratedRoot, string probeRoot)
    {
        probeRoot = Path.GetFullPath(probeRoot);
        if (Directory.Exists(probeRoot) || File.Exists(probeRoot)) throw new InvalidOperationException("A live endpoint validation directory must be new; completed requests are never replayed.");
        var original = new ApiHubStore(migratedRoot).Load();
        var options = WindowsSqlite.ReadTables(sourceDatabase, ["options"])["options"].ToDictionary(row => row.GetProperty("key").GetString()!, row => row.GetProperty("value").GetString()!, StringComparer.Ordinal);
        using var ratios = JsonDocument.Parse(options.GetValueOrDefault("ModelRatio", "{}"));
        using var fixedPrices = JsonDocument.Parse(options.GetValueOrDefault("ModelPrice", "{}"));
        using var sourceClient = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var status = JsonDocument.Parse(await sourceClient.GetByteArrayAsync("http://127.0.0.1:3002/api/status"));
        var quotaPerUnit = status.RootElement.GetProperty("data").GetProperty("quota_per_unit").GetDecimal();
        if (quotaPerUnit <= 0) throw new InvalidDataException("Verified source quota conversion is required.");
        Directory.CreateDirectory(probeRoot); Store.Save(Path.Combine(probeRoot, "started.json"), new { At = DateTimeOffset.UtcNow, EmbeddingRequests = 1, ImageRequests = 1, Images = 1, ImageBudgetUsd = 1m, NoAutomaticReplay = true });
        var reports = new List<object>(); var successes = 0;
        foreach (var selection in new[] { (Endpoint: "embeddings", Model: "jina-embeddings-v3"), (Endpoint: "images/generations", Model: "gpt-image-2.5-flare") })
        {
            var isImage = selection.Endpoint.StartsWith("images/", StringComparison.Ordinal);
            var upstream = original.LocalGateway.Upstreams.FirstOrDefault(item => item.Enabled && item.Protocol == "openai" && item.Name.StartsWith("New API ", StringComparison.Ordinal) && item.Models.ContainsKey(selection.Model));
            var priceDocument = isImage ? fixedPrices : ratios;
            if (upstream is null || !priceDocument.RootElement.TryGetProperty(selection.Model, out var value))
            { reports.Add(new { selection.Endpoint, selection.Model, State = "blocked_model_or_explicit_price_missing", Requests = 0 }); continue; }
            var configured = value.GetDecimal();
            if (configured < 0 || isImage && configured != 1m)
            { reports.Add(new { selection.Endpoint, selection.Model, State = "blocked_price_changed_from_authorized_budget", Requests = 0 }); continue; }
            var price = isImage ? new HubModelPricing(selection.Model, 0, 0, configured) : new HubModelPricing(selection.Model, configured * 1_000_000m / quotaPerUnit, 0);
            var usdLimit = isImage ? 1m : 0.01m; var root = Path.Combine(probeRoot, isImage ? "images" : "embeddings"); var store = new ApiHubStore(root);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var route = upstream.Copy(); route.Models = new() { [selection.Model] = upstream.Models[selection.Model] };
            var state = new ApiHubState { LocalGateway = new() { Port = port, EncryptedAccessKey = store.Protect(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))),
                Upstreams = [route], BudgetPolicy = new() { DailyTokenLimit = isImage ? null : 1024, DailyUsdLimit = usdLimit, Pricing = [price] } } };
            store.Save(state); var admin = new ApiHubAdminStore(root); admin.Initialize(); admin.SetLegacyAccess(false);
            var user = admin.CreateUser(new("isolated data endpoint validation"));
            var issued = admin.CreateToken(new(user.Id, selection.Endpoint, [selection.Model], new() { TotalTokens = isImage ? null : 1024, DailyUsd = usdLimit, TotalUsd = usdLimit }, DateTimeOffset.UtcNow.AddMinutes(10)));
            int? responseStatus = null; string? failure = null; var records = 0; var dimensions = 0;
            await using (var gateway = new ApiHubLocalGateway(state.LocalGateway, store.Unprotect, root, admin))
            {
                await gateway.StartAsync();
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(80), MaxResponseContentBufferSize = 20 * 1024 * 1024 };
                client.DefaultRequestHeaders.Authorization = new("Bearer", issued.Key);
                object request = isImage
                    ? new { model = selection.Model, prompt = "solid blue square", n = 1, size = "1024x1024", quality = "low", output_format = "png" }
                    : new { model = selection.Model, input = "test", encoding_format = "float" };
                try
                {
                    using var response = await client.PostAsync("http://127.0.0.1:" + port + "/v1/" + selection.Endpoint, new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));
                    responseStatus = (int)response.StatusCode;
                    using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                    if (response.IsSuccessStatusCode && document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
                        records = data.GetArrayLength();
                        if (!isImage && records > 0 && data[0].TryGetProperty("embedding", out var embedding) && embedding.ValueKind == JsonValueKind.Array) dimensions = embedding.GetArrayLength();
                    }
                    else failure = "http_" + responseStatus;
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or IOException) { failure = error.GetType().Name; }
                await gateway.StopAsync();
            }
            var token = new ApiHubAdminStore(root).Snapshot().Tokens.Single(); var budget = new GatewayUsageLedgerStore(root).GetStatus(state.LocalGateway.BudgetPolicy);
            var success = responseStatus is >= 200 and < 300 && records == 1 && (isImage ? token.Lifetime.Images == 1 && token.Lifetime.KnownUsd == configured : dimensions > 0 && token.Lifetime.InputTokens > 0)
                && !token.Lifetime.UsageUnknown && !token.Lifetime.CostUnknown && token.PendingRequests == 0 && budget.IsUsageKnown && budget.IsCostKnown;
            if (success) successes++;
            var receipt = new { selection.Endpoint, selection.Model, Requests = 1, ResponseStatus = responseStatus, ReturnedRecords = records, EmbeddingDimensions = dimensions,
                State = success ? "succeeded_and_durably_accounted" : "failed_or_usage_unknown", Failure = failure, Price = price,
                PriceMeaning = isImage ? "Explicit source base price accepted for one low-quality standard-size image; estimate, not vendor invoice" : "Explicit source input-token estimate",
                token.Lifetime, token.PendingRequests, Budget = budget };
            Store.Save(Path.Combine(root, "receipt.json"), receipt); reports.Add(receipt);
        }
        var result = new { NoAutomaticReplay = true, MaximumImages = 1, ImageBudgetUsd = 1m, SuccessfulEndpoints = successes, Endpoints = reports };
        Store.Save(Path.Combine(probeRoot, "report.json"), result); Console.WriteLine(JsonSerializer.Serialize(result, Store.Json)); return successes == 2 ? 0 : 1;
    }

    public static async Task<int> RunAsync(string sourceDatabase, string migratedRoot, string probeRoot, bool openAiFinalTextOnly = false)
    {
        probeRoot = Path.GetFullPath(probeRoot);
        if (Directory.Exists(probeRoot) || File.Exists(probeRoot) || probeRoot.Equals(Path.GetFullPath(migratedRoot), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Live validation requires a new isolated directory; an existing run is never replayed.");
        var original = new ApiHubStore(migratedRoot).Load();
        var options = WindowsSqlite.ReadTables(sourceDatabase, ["options"])["options"].ToDictionary(row => row.GetProperty("key").GetString()!, row => row.GetProperty("value").GetString()!, StringComparer.Ordinal);
        using var ratios = JsonDocument.Parse(options.GetValueOrDefault("ModelRatio", "{}"));
        using var completions = JsonDocument.Parse(options.GetValueOrDefault("CompletionRatio", "{}"));
        using var groups = JsonDocument.Parse(options.GetValueOrDefault("GroupRatio", "{}"));
        using var sourceClient = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var status = JsonDocument.Parse(await sourceClient.GetByteArrayAsync("http://127.0.0.1:3002/api/status"));
        var quotaPerUnit = status.RootElement.GetProperty("data").GetProperty("quota_per_unit").GetDecimal();
        if (quotaPerUnit <= 0 || !groups.RootElement.TryGetProperty("default", out var groupValue)) throw new InvalidDataException("Source quota conversion or default group price unavailable.");
        var groupRatio = groupValue.GetDecimal();
        Directory.CreateDirectory(probeRoot);
        var maximumOutputTokens = openAiFinalTextOnly ? 256 : 16;
        Store.Save(Path.Combine(probeRoot, "started.json"), new { Started = DateTimeOffset.UtcNow, MaximumRequests = openAiFinalTextOnly ? 1 : 3, OutputTokensPerRequest = maximumOutputTokens, EstimatedUsdPerProtocol = 0.10m, AutomaticReplay = false });
        var reports = new List<object>(); var successes = 0;
        foreach (var selection in new[] { (Protocol: "openai", Model: "glm-5.3-flash"), (Protocol: "anthropic", Model: "claude-opus-5"), (Protocol: "gemini", Model: "gemini-4-neon") })
        {
            if (openAiFinalTextOnly && selection.Protocol != "openai") continue;
            var upstream = original.LocalGateway.Upstreams.FirstOrDefault(item => item.Enabled && item.Protocol == selection.Protocol && item.Models.ContainsKey(selection.Model));
            if (upstream is null || !ratios.RootElement.TryGetProperty(selection.Model, out var inputRatio) || !completions.RootElement.TryGetProperty(selection.Model, out var outputRatio))
            { reports.Add(new { selection.Protocol, selection.Model, State = "blocked_model_or_explicit_price_missing", Requests = 0 }); continue; }
            var inputPrice = inputRatio.GetDecimal() * groupRatio * 1_000_000m / quotaPerUnit;
            var outputPrice = inputPrice * outputRatio.GetDecimal();
            var price = new HubModelPricing(selection.Model, inputPrice, outputPrice); price.Validate();
            var root = Path.Combine(probeRoot, selection.Protocol); var store = new ApiHubStore(root);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var copy = upstream.Copy(); copy.Models = new() { [selection.Model] = upstream.Models[selection.Model] };
            var state = new ApiHubState { LocalGateway = new() { Port = port, EncryptedAccessKey = store.Protect(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))),
                Upstreams = [copy], BudgetPolicy = new() { DailyTokenLimit = 2048, DailyUsdLimit = 0.10m, Pricing = [price] } } };
            store.Save(state);
            var admin = new ApiHubAdminStore(root); admin.Initialize(); admin.SetLegacyAccess(false);
            var user = admin.CreateUser(new("isolated live validation"));
            var issued = admin.CreateToken(new(user.Id, "one request " + selection.Protocol, [selection.Model], new() { DailyTokens = 2048, TotalTokens = 2048, DailyUsd = 0.10m, TotalUsd = 0.10m }, DateTimeOffset.UtcNow.AddMinutes(10)));
            int? responseStatus = null; string? failure = null; var returnedText = false;
            await using (var gateway = new ApiHubLocalGateway(state.LocalGateway, store.Unprotect, root, admin))
            {
                await gateway.StartAsync();
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(80), MaxResponseContentBufferSize = 1024 * 1024 };
                client.DefaultRequestHeaders.Authorization = new("Bearer", issued.Key);
                if (selection.Protocol == "anthropic") client.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
                var path = selection.Protocol switch { "anthropic" => "/v1/messages", "gemini" => "/v1beta/models/" + Uri.EscapeDataString(selection.Model) + ":generateContent", _ => "/v1/chat/completions" };
                object request = selection.Protocol switch
                {
                    "gemini" => new { contents = new[] { new { role = "user", parts = new[] { new { text = "Reply OK" } } } }, generationConfig = new { maxOutputTokens = maximumOutputTokens } },
                    _ => new { model = selection.Model, messages = new[] { new { role = "user", content = "Reply OK" } }, max_tokens = maximumOutputTokens, stream = false }
                };
                try
                {
                    using var response = await client.PostAsync("http://127.0.0.1:" + port + path, new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));
                    responseStatus = (int)response.StatusCode;
                    using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                    returnedText = response.IsSuccessStatusCode && HasText(document.RootElement, selection.Protocol);
                    if (!response.IsSuccessStatusCode) failure = "http_" + responseStatus;
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or IOException)
                { failure = error.GetType().Name; }
                await gateway.StopAsync();
            }
            // Reopen both persistent ledgers after shutdown; live success requires recorded usage and text.
            var token = new ApiHubAdminStore(root).Snapshot().Tokens.Single();
            var budget = new GatewayUsageLedgerStore(root).GetStatus(state.LocalGateway.BudgetPolicy);
            var success = responseStatus is >= 200 and < 300 && returnedText && !token.Lifetime.UsageUnknown && !token.Lifetime.CostUnknown
                && token.PendingRequests == 0 && token.Lifetime.InputTokens + token.Lifetime.OutputTokens > 0 && budget.IsUsageKnown && budget.IsCostKnown;
            if (success) successes++;
            var receipt = new { selection.Protocol, selection.Model, State = success ? "succeeded_and_durably_accounted" : responseStatus is >= 200 and < 300 && !token.Lifetime.UsageUnknown ? "accounted_response_without_final_text" : "failed_or_usage_unknown", Requests = 1,
                ResponseStatus = responseStatus, ReturnedText = returnedText, Failure = failure, PriceSource = "source explicit ModelRatio and CompletionRatio; text-only local estimate",
                InputPerMillionUsd = inputPrice, OutputPerMillionUsd = outputPrice, token.Lifetime, token.PendingRequests, Budget = budget };
            Store.Save(Path.Combine(root, "receipt.json"), receipt); reports.Add(receipt);
        }
        var result = new { Prompt = "Reply OK", MaximumOutputTokens = maximumOutputTokens, NoAutomaticReplay = true, SuccessfulProtocols = successes,
            UsageMeaning = "Upstream reported token counts; USD is the source-configured text estimate, not a vendor invoice or full cache/tool billing reproduction.", Protocols = reports };
        Store.Save(Path.Combine(probeRoot, "report.json"), result); Console.WriteLine(JsonSerializer.Serialize(result, Store.Json));
        return successes > 0 ? 0 : 1;
    }
    private static bool HasText(JsonElement root, string protocol)
    {
        if (protocol == "anthropic" && root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            return content.EnumerateArray().Any(item => item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0);
        if (protocol == "gemini" && root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
            return candidates.EnumerateArray().Any(item => item.TryGetProperty("content", out var c) && c.TryGetProperty("parts", out var parts)
                && parts.EnumerateArray().Any(part => part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0));
        return root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
            && choices.EnumerateArray().Any(item => item.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var text)
                && text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0);
    }
}
