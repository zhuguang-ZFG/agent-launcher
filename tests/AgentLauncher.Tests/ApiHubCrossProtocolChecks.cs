using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubCrossProtocolChecks
{
    private const string AccessKey = "cross-protocol-fixture-access-key-0123456789";
    private const string UpstreamKey = "cross-protocol-upstream-secret-key";

    public static void Run(Action<string, Action> test)
    {
        test("H07 Anthropic /v1/messages non-streaming translates to OpenAI upstream and back", () =>
            NonStreamingCrossProtocolAsync().GetAwaiter().GetResult());
        test("H07 Anthropic /v1/messages streaming translates OpenAI SSE chunks into Anthropic SSE sequence", () =>
            StreamingCrossProtocolAsync().GetAwaiter().GetResult());
        test("H2.4 translated streams request usage and preserve the budget for subsequent requests", () =>
            StreamingCrossProtocolAsync(budgeted: true).GetAwaiter().GetResult());
        test("H07 native Anthropic upstream takes priority over OpenAI cross-protocol fallback", () =>
            NativeAnthropicPriorityAsync().GetAwaiter().GetResult());
        test("H07 ApiHubAccountAggregator summarizes multi-site state without secrets", () =>
            AggregatorSummaryCheck());
        test("H07 ApiHubAutoCheckInScheduler enforces minimum interval, updates summary, and cancels cleanly", () =>
            AutoCheckInSchedulerAsync().GetAwaiter().GetResult());
    }

    private static async Task NonStreamingCrossProtocolAsync()
    {
        await using var openai = new UpstreamFixture(async (request, stream, token) =>
        {
            Assert(request.Path == "/v1/chat/completions", "Cross-protocol did not target /v1/chat/completions.");
            Assert(request.Headers["Authorization"] == "Bearer " + UpstreamKey, "OpenAI upstream auth header missing.");
            Assert(!request.Headers.ContainsKey("anthropic-version"), "anthropic-version leaked to OpenAI upstream.");
            using var body = JsonDocument.Parse(request.Body);
            var root = body.RootElement;
            Assert(root.GetProperty("model").GetString() == "gpt-4o-actual", "Model alias was not mapped.");
            Assert(root.GetProperty("max_tokens").GetInt32() == 256, "max_tokens not preserved.");
            Assert(root.GetProperty("temperature").GetDecimal() == 0.4m, "temperature not preserved.");
            var msgs = root.GetProperty("messages");
            Assert(msgs.GetArrayLength() == 2, "Expected system + user message.");
            Assert(msgs[0].GetProperty("role").GetString() == "system" && msgs[0].GetProperty("content").GetString() == "Be concise.", "System prompt translation mismatch.");
            Assert(msgs[1].GetProperty("role").GetString() == "user" && msgs[1].GetProperty("content").GetString() == "secret-prompt-hello", "User prompt translation mismatch.");
            var tools = root.GetProperty("tools");
            Assert(tools[0].GetProperty("type").GetString() == "function" && tools[0].GetProperty("function").GetProperty("name").GetString() == "get_weather", "Tool translation mismatch.");
            Assert(root.GetProperty("tool_choice").GetString() == "required", "tool_choice=any did not map to required.");

            const string reply = "{\"id\":\"chatcmpl_123\",\"object\":\"chat.completion\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Sunny in Tokyo.\",\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_weather\",\"arguments\":\"{\\\"city\\\":\\\"Tokyo\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":14,\"completion_tokens\":9}}";
            await ReplyAsync(stream, 200, reply, token);
        });

        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            Upstreams =
            [
                new HubUpstream
                {
                    Name = "openai-cross",
                    BaseUrl = openai.BaseUrl,
                    Protocol = "openai",
                    AuthMode = "bearer",
                    EncryptedApiKey = UpstreamKey,
                    Models = new() { ["claude-alias"] = "gpt-4o-actual" }
                }
            ]
        };

        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();

        using var client = Client(gateway);
        const string payload = "{\"model\":\"claude-alias\",\"system\":\"Be concise.\",\"max_tokens\":256,\"temperature\":0.4,\"messages\":[{\"role\":\"user\",\"content\":\"secret-prompt-hello\"}],\"tools\":[{\"name\":\"get_weather\",\"description\":\"Get weather\",\"input_schema\":{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}}}}],\"tool_choice\":{\"type\":\"any\"}}";
        using var req = AnthropicRequest("v1/messages", payload);
        using var res = await client.SendAsync(req);
        var resText = await res.Content.ReadAsStringAsync();

        Assert(res.IsSuccessStatusCode, "Cross-protocol non-streaming request failed: " + res.StatusCode);
        using var json = JsonDocument.Parse(resText);
        var root = json.RootElement;
        Assert(root.GetProperty("type").GetString() == "message", "Response type is not message.");
        Assert(root.GetProperty("role").GetString() == "assistant", "Response role is not assistant.");
        Assert(root.GetProperty("model").GetString() == "claude-alias", "Response model alias mismatch.");
        Assert(root.GetProperty("stop_reason").GetString() == "tool_use", "stop_reason mismatch.");
        var content = root.GetProperty("content");
        Assert(content[0].GetProperty("type").GetString() == "text" && content[0].GetProperty("text").GetString() == "Sunny in Tokyo.", "Text block mismatch.");
        Assert(content[1].GetProperty("type").GetString() == "tool_use" && content[1].GetProperty("id").GetString() == "call_1" && content[1].GetProperty("name").GetString() == "get_weather", "Tool use block mismatch.");
        Assert(content[1].GetProperty("input").GetProperty("city").GetString() == "Tokyo", "Tool input JSON mismatch.");
        Assert(root.GetProperty("usage").GetProperty("input_tokens").GetInt64() == 14 && root.GetProperty("usage").GetProperty("output_tokens").GetInt64() == 9, "Usage token counts mismatch.");

        var logs = gateway.GetUsageLogs();
        Assert(logs.Length == 1 && logs[0].InputTokens == 14 && logs[0].OutputTokens == 9 && logs[0].StatusCode == 200, "Usage log did not capture translated tokens.");
        var serializedLogs = JsonSerializer.Serialize(logs);
        Assert(!serializedLogs.Contains(AccessKey, StringComparison.Ordinal) && !serializedLogs.Contains(UpstreamKey, StringComparison.Ordinal) && !serializedLogs.Contains("secret-prompt-hello", StringComparison.Ordinal), "Usage logs leaked secrets or prompt.");
    }

    private static async Task StreamingCrossProtocolAsync(bool budgeted = false)
    {
        await using var openai = new UpstreamFixture(async (request, stream, token) =>
        {
            using var body = JsonDocument.Parse(request.Body);
            Assert(body.RootElement.GetProperty("stream").GetBoolean(), "stream:true was not forwarded.");
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, "data: {\"id\":\"chatcmpl_s1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"Hello \"}}]}\n\n", token);
            await ChunkAsync(stream, "data: {\"id\":\"chatcmpl_s1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"world!\"}}]}\n\n", token);
            await ChunkAsync(stream, "data: {\"id\":\"chatcmpl_s1\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n", token);
            if (body.RootElement.TryGetProperty("stream_options", out var options) && options.TryGetProperty("include_usage", out var includeUsage) && includeUsage.ValueKind == JsonValueKind.True)
                await ChunkAsync(stream, "data: {\"id\":\"chatcmpl_s1\",\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":4}}\n\n", token);
            await ChunkAsync(stream, "data: [DONE]\n\n", token);
            await WriteAsync(stream, "0\r\n\r\n", token);
        });

        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            Upstreams =
            [
                new HubUpstream
                {
                    Name = "openai-stream",
                    BaseUrl = openai.BaseUrl,
                    Protocol = "openai",
                    AuthMode = "bearer",
                    EncryptedApiKey = UpstreamKey,
                    Models = new() { ["claude-stream"] = "gpt-stream-actual" }
                }
            ]
        };

        if (budgeted) settings.BudgetPolicy = new() { DailyTokenLimit = 100 };
        var ledgerRoot = budgeted ? Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-cross-stream-budget-" + Guid.NewGuid().ToString("N")) : null;
        await using var gateway = new ApiHubLocalGateway(settings, value => value, ledgerRoot);
        await gateway.StartAsync();

        using var client = Client(gateway);
        using var req = AnthropicRequest("v1/messages", "{\"model\":\"claude-stream\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert(res.IsSuccessStatusCode && res.Content.Headers.ContentType?.MediaType == "text/event-stream", "Streaming response headers invalid.");

        var sseBody = await res.Content.ReadAsStringAsync();
        using var sent = JsonDocument.Parse(openai.Requests.Single().Body);
        Assert(sent.RootElement.TryGetProperty("stream_options", out var sentOptions) && sentOptions.TryGetProperty("include_usage", out var sentUsage) && sentUsage.ValueKind == JsonValueKind.True,
            "Translated streaming request did not request OpenAI usage.");
        var events = ParseSseEvents(sseBody);
        var eventNames = events.Select(e => e.Event).ToArray();
        Assert(eventNames.SequenceEqual([
            "message_start",
            "content_block_start",
            "content_block_delta",
            "content_block_delta",
            "content_block_stop",
            "message_delta",
            "message_stop"
        ]), "Unexpected Anthropic SSE event sequence: " + string.Join(",", eventNames));

        using var delta1 = JsonDocument.Parse(events[2].Data);
        using var delta2 = JsonDocument.Parse(events[3].Data);
        Assert(delta1.RootElement.GetProperty("delta").GetProperty("text").GetString() == "Hello ", "First text delta mismatch.");
        Assert(delta2.RootElement.GetProperty("delta").GetProperty("text").GetString() == "world!", "Second text delta mismatch.");

        using var msgDelta = JsonDocument.Parse(events[5].Data);
        Assert(msgDelta.RootElement.GetProperty("delta").GetProperty("stop_reason").GetString() == "end_turn", "Streaming stop_reason mismatch.");
        Assert(msgDelta.RootElement.GetProperty("usage").GetProperty("output_tokens").GetInt64() == 4, "Streaming output_tokens mismatch.");
        if (budgeted)
        {
            using var next = AnthropicRequest("v1/messages", "{\"model\":\"claude-stream\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"again\"}]}");
            using var nextResponse = await client.SendAsync(next);
            Assert(nextResponse.IsSuccessStatusCode && (await nextResponse.Content.ReadAsStringAsync()).Contains("message_stop", StringComparison.Ordinal), "Known stream usage did not permit the next budgeted request.");
            await gateway.StopAsync();
            var status = gateway.GetBudgetStatus();
            Assert(status.Allowed && status.IsUsageKnown && status.UsedTokensToday == 24 && openai.Requests.Count == 2, "Translated stream budget did not settle both token totals.");
        }
    }

    private static async Task NativeAnthropicPriorityAsync()
    {
        const string nativePayload = "{\"id\":\"msg_native\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"native\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}";
        await using var openai = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"unexpected\":true}", token));
        await using var anthropic = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, nativePayload, token));

        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            Upstreams =
            [
                // OpenAI listed first, native Anthropic listed second
                new HubUpstream { Name = "openai-fallback", BaseUrl = openai.BaseUrl, Protocol = "openai", AuthMode = "bearer", EncryptedApiKey = UpstreamKey, Models = new() { ["shared-model"] = "gpt-shared" } },
                new HubUpstream { Name = "anthropic-native", BaseUrl = anthropic.BaseUrl, Protocol = "anthropic", AuthMode = "api-key", EncryptedApiKey = UpstreamKey, Models = new() { ["shared-model"] = "claude-shared" } }
            ]
        };

        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();

        using var client = Client(gateway);
        using var req = AnthropicRequest("v1/messages", "{\"model\":\"shared-model\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        using var res = await client.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();

        Assert(res.IsSuccessStatusCode && body == nativePayload, "Native Anthropic upstream response was not preserved.");
        Assert(anthropic.Requests.Count == 1 && openai.Requests.IsEmpty, "OpenAI fallback was called despite native Anthropic route.");
    }

    private static void AggregatorSummaryCheck()
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);
        var accounts = new[]
        {
            new HubAccount { Name = "Site A", BaseUrl = "https://site-a.example.com/api", Family = "new-api", Enabled = true, LastStatus = "签到成功，已回读确认。", LastCheckedAt = now.AddHours(-1) },
            new HubAccount { Name = "Site B", BaseUrl = "https://site-b.example.com", Family = "veloera", Enabled = true, LastStatus = "连接失败，请检查登录或站点连接", LastCheckedAt = now.AddHours(-2) },
            new HubAccount { Name = "Site C", BaseUrl = "https://site-c.example.com", Family = "sub2api", Enabled = false, LastStatus = "今日已签到。", LastCheckedAt = now.AddDays(-2) }
        };

        var summary = ApiHubAccountAggregator.Summarize(accounts, now);
        Assert(summary.TotalAccounts == 3, "TotalAccounts mismatch.");
        Assert(summary.EnabledAccounts == 2, "EnabledAccounts mismatch.");
        Assert(summary.SucceededToday == 1, "SucceededToday mismatch.");
        Assert(summary.FailedCount == 1, "FailedCount mismatch.");
        Assert(summary.Sites.Length == 3 && summary.Sites[0].SiteOrigin == "https://site-a.example.com", "SiteOrigin sanitization mismatch.");
        Assert(summary.Sites[0].SucceededToday && !summary.Sites[1].SucceededToday && summary.Sites[1].Failed && !summary.Sites[2].CheckedToday, "Per-site flags mismatch.");
    }

    private static async Task AutoCheckInSchedulerAsync()
    {
        var account1 = new HubAccount { Name = "Alpha", BaseUrl = "https://alpha.example.com", Enabled = true };
        var account2 = new HubAccount { Name = "Disabled", BaseUrl = "https://disabled.example.com", Enabled = false };
        var calls = 0;

        await using var scheduler = new ApiHubAutoCheckInScheduler(
            () => [account1, account2],
            async (account, ct) =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(10, ct);
                return new HubCheckInResult(HubCheckInState.Succeeded, "签到成功，已回读确认。");
            });

        var rejected = false;
        try { await scheduler.StartAsync(TimeSpan.FromMinutes(4)); }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Assert(rejected, "Scheduler accepted interval below 5 minutes.");

        HubAutoCheckInBatchResult? updated = null;
        scheduler.SummaryUpdated += batch => updated = batch;

        await scheduler.StartAsync(TimeSpan.FromMinutes(5), runImmediately: true);
        Assert(scheduler.IsRunning, "Scheduler should report running.");

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (updated is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert(updated is not null && updated.Attempted == 1 && updated.Succeeded == 1 && updated.Failed == 0, "Immediate check-in batch did not complete as expected.");
        Assert(calls == 1, "Disabled account should not be checked in.");
        Assert(scheduler.LatestSummary is { TotalAccounts: 2, EnabledAccounts: 1, SucceededToday: 1 }, "LatestSummary mismatch.");

        await scheduler.StopAsync();
        Assert(!scheduler.IsRunning, "Scheduler did not stop cleanly.");
    }

    private static List<(string Event, string Data)> ParseSseEvents(string body)
    {
        var list = new List<(string, string)>();
        var blocks = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var block in blocks)
        {
            string? ev = null;
            string? data = null;
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) ev = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
            }
            if (ev is not null && data is not null) list.Add((ev, data));
        }
        return list;
    }

    private static HttpClient Client(ApiHubLocalGateway gateway)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, MaxResponseDrainSize = 0 })
        {
            BaseAddress = new Uri(gateway.AnthropicBaseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.Add("x-api-key", AccessKey);
        return client;
    }

    private static HttpRequestMessage AnthropicRequest(string path, string body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("anthropic-version", "2026-10-21");
        return req;
    }

    private static void Assert(bool value, string message) { if (!value) throw new IOException(message); }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Task WriteAsync(NetworkStream stream, string value, CancellationToken token) => stream.WriteAsync(Encoding.UTF8.GetBytes(value), token).AsTask();

    private static async Task ChunkAsync(NetworkStream stream, string value, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        await WriteAsync(stream, bytes.Length.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + "\r\n", token);
        await stream.WriteAsync(bytes, token);
        await WriteAsync(stream, "\r\n", token);
    }

    private static Task ReplyAsync(NetworkStream stream, int status, string body, CancellationToken token) =>
        WriteAsync(stream, "HTTP/1.1 " + status + " Fixture\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body, token);

    private sealed record RecordedRequest(string Path, Dictionary<string, string> Headers, string Body);

    private sealed class UpstreamFixture : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly Func<RecordedRequest, NetworkStream, CancellationToken, Task> responder;
        private readonly Task accepting;
        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();
        public string BaseUrl { get; }

        public UpstreamFixture(Func<RecordedRequest, NetworkStream, CancellationToken, Task> responder)
        {
            this.responder = responder;
            listener.Start();
            BaseUrl = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            accepting = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            var requests = new List<Task>();
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stopping.Token);
                    requests.Add(ServeAsync(client));
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (SocketException) when (stopping.IsCancellationRequested) { }
            finally { await Task.WhenAll(requests); }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (stopping.Token.Register(client.Dispose))
            {
                try
                {
                    var stream = client.GetStream();
                    var header = new List<byte>();
                    var buffer = new byte[1];
                    while (header.Count < 32768)
                    {
                        if (await stream.ReadAsync(buffer, stopping.Token) == 0) return;
                        header.Add(buffer[0]);
                        if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                    }
                    var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
                    {
                        var colon = line.IndexOf(':');
                        headers.Add(line[..colon], line[(colon + 1)..].Trim());
                    }
                    var body = new byte[headers.TryGetValue("Content-Length", out var value) ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : 0];
                    await stream.ReadExactlyAsync(body, stopping.Token);
                    var request = new RecordedRequest(lines[0].Split(' ')[1], headers, Encoding.UTF8.GetString(body));
                    Requests.Enqueue(request);
                    await responder(request, stream, stopping.Token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            stopping.Cancel();
            listener.Stop();
            await accepting;
            stopping.Dispose();
        }
    }
}
