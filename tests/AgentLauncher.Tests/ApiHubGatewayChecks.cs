using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubGatewayChecks
{
    private const string AccessKey = "local-fixture-access-key-0123456789abcdef";
    private const string UpstreamKey = "upstream-fixture-private-key";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        async Task Check(string name, Func<Task> action)
        {
            var label = name.StartsWith("H05 ", StringComparison.Ordinal) ? name : "H04 " + name;
            try { await action(); Console.WriteLine("PASS " + label); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { failures++; Console.WriteLine("FAIL " + label + ": " + error); }
        }
        await Check("gateway authenticates models and freezes startup configuration", AuthenticationAsync);
        await Check("gateway maps exact aliases with ordered independent upstream credentials", RoutingAsync);
        await Check("gateway streams first event before upstream completion", StreamingAsync);
        await Check("gateway redacts upstream failures and refuses redirects without replay", UpstreamErrorsAsync);
        await Check("gateway rejects browser origins and untrusted Host headers", BrowserBoundaryAsync);
        await Check("gateway rejects ambiguous framing and bounds requests", RequestBoundsAsync);
        await Check("gateway cancels disconnected clients and stop releases active sockets without penalizing upstream health", () => CancellationAsync(false));
        await Check("H07 translated stream disconnect and stop preserve upstream health", () => CancellationAsync(true));
        await Check("gateway bounds concurrent incomplete requests", ConcurrencyAsync);
        await Check("gateway startup cancellation and failed credentials leave port reusable", StartupAsync);
        await Check("gateway exit stop releases listener synchronously", ExitStopAsync);
        await Check("gateway disconnect before upstream headers cancels inference", EarlyDisconnectAsync);
        await Check("gateway cancelled lifetime can restart and stop concurrently", RestartAsync);
        await Check("gateway rejects oversized upstream response before exposing content", UpstreamBoundsAsync);
        await Check("H05 Anthropic protocol isolates aliases and preserves native request fields", AnthropicRoutingAsync);
        await Check("H05 Anthropic authentication and header validation reject ambiguity", AnthropicHeadersAsync);
        await Check("H05 Anthropic SSE is forwarded without OpenAI conversion", AnthropicStreamingAsync);
        await Check("H05 Anthropic errors remain native and redacted without replay", AnthropicErrorsAsync);
        await Check("H05 Anthropic disconnect and truncated stream never replay or fabricate completion", AnthropicInterruptionsAsync);
        await Check("H06 gateway never replays a received body after upstream HTTP errors", NoReplayAfterErrorStatusAsync);
        await Check("H06 gateway never replays a received body after upstream disconnect", NoReplayAfterDisconnectAsync);
        await Check("H06 gateway never retries another upstream after connection refusal", NoReplayAfterConnectionRefusalAsync);
        await Check("H06 gateway never replays a received body after upstream timeout", NoReplayAfterTimeoutAsync);
        await Check("H06 gateway never replays cross-protocol requests after invalid responses", NoReplayAfterCrossProtocolResponseFailureAsync);
        await Check("H06 gateway never fails over after stream started", NoFailoverAfterStreamStartAsync);
        await Check("H06 native truncated streams cool the upstream for later requests without replay", () => StreamFailureCooldownAsync(false));
        await Check("H06 translated truncated streams cool the upstream for later requests without replay", () => StreamFailureCooldownAsync(true));
        await Check("H07 translated DONE requires complete HTTP framing before completion and known usage", () => StreamFailureCooldownAsync(true, protocolCompleted: true));
        await Check("H06 gateway upstream cooldown after consecutive failures and manual reset", CooldownAndResetAsync);
        await Check("H06 Gemini native route forwarding with api-key and bearer auth", GeminiRoutingAsync);
        await Check("H06 gateway usage logs record token counts and strictly redact secrets and prompts", UsageLogsRedactedAsync);
        await Check("H06 gateway enforces daily budget policy and returns 429 budget_exceeded", BudgetPolicyAndLeastLatencyAsync);
        await Check("H2.4 concurrent budgets survive denial-ring overflow and gateway reconstruction", BudgetConcurrencyAndRestartAsync);
        await Check("H2.4 USD budget uses explicit prices and refuses unknown prices before submission", BudgetPricingAsync);
        await Check("H2.4 missing usage blocks future requests and survives reconstruction", BudgetUnknownUsageAsync);
        await Check("H2.4 native SSE usage is captured across chunk boundaries for all protocols", BudgetStreamingUsageAsync);
        await Check("H2.4 incomplete SSE remains unknown even when an early usage object exists", BudgetIncompleteStreamAsync);
        await Check("H2.4 ledger write failure prevents upstream submission", BudgetLedgerFailureAsync);
        await Check("H2.4 successful accounting exceeds diagnostic ring capacity", BudgetSuccessRingOverflowAsync);
        await Check("H2.4 settlement write failure preserves pending work across restart", BudgetSettlementFailureAsync);
        await Check("H2.4 configured upstream 429 cooldown applies without replay", BudgetCooldownAsync);
        await Check("H04 Weighted routing distributes smoothly by Weight and skips cooled upstreams without replay", WeightedRoutingDistributionAsync);
        return failures == 0 ? 0 : 1;
    }

    private static async Task AuthenticationAsync()
    {
        var settings = Settings();
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(endpoint => endpoint.Port == settings.Port).ToArray();
        Assert(listeners.Length == 1 && listeners[0].Address.Equals(IPAddress.Loopback), "Gateway exposed a non-loopback listener.");
        using var client = Client(gateway);
        using var missing = await client.GetAsync("models");
        Assert(missing.StatusCode == HttpStatusCode.Unauthorized, "Missing authorization was accepted.");
        client.DefaultRequestHeaders.Authorization = new("Bearer", AccessKey + "x");
        using var incorrect = await client.GetAsync("models");
        Assert(incorrect.StatusCode == HttpStatusCode.Unauthorized, "Wrong authorization was accepted.");
        client.DefaultRequestHeaders.Authorization = new("Bearer", AccessKey);
        settings.EncryptedAccessKey = "changed-key";
        settings.Upstreams[0].Models.Clear();
        settings.Upstreams.Clear();
        using var response = await client.GetAsync("models");
        var body = await response.Content.ReadAsStringAsync();
        Assert(response.IsSuccessStatusCode, "Startup access key changed during service lifetime.");
        using var json = JsonDocument.Parse(body);
        Assert(json.RootElement.GetProperty("data")[0].GetProperty("id").GetString() == "public-model", "Model aliases were not snapshotted.");
        Assert(!body.Contains(UpstreamKey, StringComparison.Ordinal) && !body.Contains("private-model", StringComparison.Ordinal), "Models response exposed upstream configuration.");
    }

    private static async Task RoutingAsync()
    {
        await using var first = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"source\":\"first\"}", token));
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"source\":\"second\"}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams.Insert(0, new HubUpstream { Name = "disabled", BaseUrl = second.BaseUrl, EncryptedApiKey = "disabled-key", Enabled = false, Models = new() { ["public-model"] = "wrong-model" } });
        settings.Upstreams.Add(new HubUpstream { Name = "second", BaseUrl = second.BaseUrl + "/v1", EncryptedApiKey = "second-private-key", Models = new() { ["public-model"] = "duplicate-model", ["second-model"] = "actual-second" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        settings.Upstreams[1].BaseUrl = "http://127.0.0.1:9";
        settings.Upstreams[1].EncryptedApiKey = "changed-private-key";
        settings.Upstreams[1].Models["public-model"] = "changed-model";
        using var client = Client(gateway, authorized: true);
        client.DefaultRequestHeaders.Add("Cookie", "session=client-secret");
        client.DefaultRequestHeaders.Add("X-Client-Secret", "client-private-header");
        using var firstResponse = await client.PostAsync("chat/completions", Json("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"temperature\":0.2}"));
        Assert(firstResponse.IsSuccessStatusCode, "First upstream request failed.");
        var request = first.Requests.Single();
        Assert(request.Path == "/v1/chat/completions" && request.Headers["Authorization"] == "Bearer " + UpstreamKey, "Upstream path or credential was not selected from the first enabled match.");
        Assert(!request.Headers.ContainsKey("Cookie") && !request.Headers.ContainsKey("X-Client-Secret"), "Client credentials or arbitrary headers were forwarded.");
        using (var json = JsonDocument.Parse(request.Body))
        {
            Assert(json.RootElement.GetProperty("model").GetString() == "private-model", "Alias was not rewritten.");
            Assert(json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == "hello" && json.RootElement.GetProperty("temperature").GetDecimal() == 0.2m, "Request payload fields were changed.");
        }
        using var secondResponse = await client.PostAsync("responses", Json("{\"model\":\"second-model\",\"input\":\"hello\"}"));
        Assert(secondResponse.IsSuccessStatusCode, "Second upstream request failed.");
        var secondRequest = second.Requests.Single();
        Assert(secondRequest.Path == "/v1/responses" && secondRequest.Headers["Authorization"] == "Bearer second-private-key", "Second upstream duplicated /v1 or used another upstream's key.");
        using (var json = JsonDocument.Parse(secondRequest.Body)) Assert(json.RootElement.GetProperty("model").GetString() == "actual-second", "Second alias was not rewritten.");
        using var unknown = await client.PostAsync("responses", Json("{\"model\":\"PUBLIC-MODEL\",\"input\":\"hello\"}"));
        Assert(unknown.StatusCode == HttpStatusCode.NotFound && first.Requests.Count == 1 && second.Requests.Count == 1, "Unknown model was routed or retried.");
    }

    private static async Task StreamingAsync()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string firstEvent = "data: {\"delta\":\"one\"}\n\n";
        const string lastEvent = "data: [DONE]\n\n";
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nSet-Cookie: secret=never-forward\r\nX-Upstream-Key: " + UpstreamKey + "\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, firstEvent, token);
            await finish.Task.WaitAsync(token);
            await ChunkAsync(stream, lastEvent, token);
            await WriteAsync(stream, "0\r\n\r\n", token);
        });
        await using var gateway = new ApiHubLocalGateway(Settings(upstream.BaseUrl), value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        using var client = Client(gateway, authorized: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = Json("{\"model\":\"public-model\",\"stream\":true}") };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream", "Streaming response metadata was lost.");
            Assert(!response.Headers.Contains("Set-Cookie") && !response.Headers.Contains("X-Upstream-Key"), "Private upstream headers were exposed.");
            await using var stream = await response.Content.ReadAsStreamAsync();
            var first = new byte[Encoding.UTF8.GetByteCount(firstEvent)];
            await stream.ReadExactlyAsync(first).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert(Encoding.UTF8.GetString(first) == firstEvent && !finish.Task.IsCompleted, "First event was buffered until upstream completion.");
            finish.TrySetResult();
            using var rest = new StreamReader(stream, Encoding.UTF8);
            Assert(await rest.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(3)) == lastEvent, "Streaming bytes or chunk framing were changed.");
        }
        finally { finish.TrySetResult(); }
    }

    private static async Task UpstreamErrorsAsync()
    {
        await using var redirectTarget = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{}", token));
        await using var upstream = new UpstreamFixture(async (request, stream, token) =>
        {
            using var json = JsonDocument.Parse(request.Body);
            if (json.RootElement.GetProperty("model").GetString() == "drop") return;
            if (json.RootElement.GetProperty("model").GetString() == "redirect")
                await WriteAsync(stream, "HTTP/1.1 302 Found\r\nContent-Length: 0\r\nLocation: " + redirectTarget.BaseUrl + "/secret\r\nConnection: close\r\n\r\n", token);
            else await ReplyAsync(stream, 429, "{\"error\":\"leaked " + UpstreamKey + " " + AccessKey + "\"}", token);
        });
        var settings = Settings(upstream.BaseUrl);
        settings.Upstreams[0].Models["redirect-model"] = "redirect";
        settings.Upstreams[0].Models["dropped-model"] = "drop";
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        using var client = Client(gateway, authorized: true);
        using var failure = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        var body = await failure.Content.ReadAsStringAsync();
        Assert((int)failure.StatusCode == 429 && body.Contains("error", StringComparison.Ordinal) && !body.Contains(UpstreamKey, StringComparison.Ordinal) && !body.Contains(AccessKey, StringComparison.Ordinal), "Upstream failure was not safely redacted.");
        Assert(upstream.Requests.Count == 1, "Failed inference was replayed.");
        using var redirect = await client.PostAsync("responses", Json("{\"model\":\"redirect-model\"}"));
        Assert(redirect.StatusCode == HttpStatusCode.BadGateway && redirectTarget.Requests.IsEmpty && upstream.Requests.Count == 2, "Redirect was followed or replayed.");
        using var dropped = await client.PostAsync("responses", Json("{\"model\":\"dropped-model\"}"));
        Assert(dropped.StatusCode == HttpStatusCode.BadGateway && upstream.Requests.Count == 3, "Inference with a lost response was retried.");
    }

    private static async Task BrowserBoundaryAsync()
    {
        await using var gateway = new ApiHubLocalGateway(Settings(), value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        using var client = Client(gateway, authorized: true);
        foreach (var origin in new[] { "https://untrusted.invalid", "null", gateway.BaseUrl })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "models");
            request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request);
            Assert(response.StatusCode == HttpStatusCode.Forbidden && !response.Headers.Contains("Access-Control-Allow-Origin"), "Browser-origin request was accepted.");
        }
        using var foreignHost = new HttpRequestMessage(HttpMethod.Get, "models");
        foreignHost.Headers.Host = "untrusted.invalid";
        using var hostResponse = await client.SendAsync(foreignHost);
        Assert(hostResponse.StatusCode == HttpStatusCode.BadRequest, "Non-loopback Host was accepted.");
        using var browser = new HttpRequestMessage(HttpMethod.Get, "models");
        browser.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var browserResponse = await client.SendAsync(browser);
        Assert(browserResponse.StatusCode == HttpStatusCode.Forbidden, "Fetch metadata browser request was accepted.");
        using var options = new HttpRequestMessage(HttpMethod.Options, "models");
        using var optionsResponse = await client.SendAsync(options);
        Assert(optionsResponse.StatusCode == HttpStatusCode.MethodNotAllowed, "CORS preflight was allowed.");
    }

    private static async Task RequestBoundsAsync()
    {
        await using var gateway = new ApiHubLocalGateway(Settings(), value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        var port = new Uri(gateway.BaseUrl).Port;
        var common = "Host: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + AccessKey + "\r\n";
        foreach (var item in new[]
        {
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Content-Length: 8388609\r\n\r\n", 413),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}", 400),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "\r\n", 411),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Content-Length: -1\r\n\r\n", 400),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Content-Length: 2\r\nContent-Encoding: gzip\r\n\r\n{}", 415),
            ("POST /v1/responses HTTP/1.1\r\n" + common + "Content-Length: 2\r\nExpect: 100-continue\r\n\r\n", 417),
            ("GET /v1/models HTTP/1.1\r\n" + common + "Content-Length: 2\r\n\r\n{}", 400),
            ("GET /v1/models HTTP/1.0\r\n" + common + "\r\n", 400),
            ("GET http://untrusted.invalid/v1/models HTTP/1.1\r\n" + common + "\r\n", 404),
            ("GET /v1/models HTTP/1.1\r\n" + common + "X-Large: " + new string('a', 17000) + "\r\n\r\n", 431)
        })
        {
            var status = await RawStatusAsync(port, item.Item1);
            Assert(status == item.Item2, "Malformed or excessive request returned " + status + " instead of " + item.Item2 + ".");
        }
        using var client = Client(gateway, authorized: true);
        foreach (var payload in new[] { "[]", "{}", "{\"model\":2}", "{\"model\":\"public-model\",\"model\":\"other\"}", "not json" })
        {
            using var response = await client.PostAsync("responses", Json(payload));
            Assert(response.StatusCode == HttpStatusCode.BadRequest, "Malformed model JSON was accepted.");
        }
    }

    private static async Task CancellationAsync(bool translated)
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, "data: {\"id\":\"cancel\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"started\"}}]}\n\n", token);
            try { await stream.ReadAsync(new byte[1], token); }
            catch (IOException) { }
            disconnected.TrySetResult();
        });
        var settings = Settings(upstream.BaseUrl);
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        using var lifetime = new CancellationTokenSource();
        await gateway.StartAsync(lifetime.Token);
        Assert(gateway.IsRunning, "Gateway did not start.");
        using var client = Client(gateway, authorized: true);
        const string body = "{\"model\":\"public-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
        using (var request = translated ? AnthropicRequest("messages", body) : new HttpRequestMessage(HttpMethod.Post, "responses") { Content = Json(body) })
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            await using var stream = await response.Content.ReadAsStreamAsync();
            await stream.ReadExactlyAsync(new byte[15]);
        }
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertHealthAfterCancellationAsync(1);
        using var secondRequest = translated ? AnthropicRequest("messages", body) : new HttpRequestMessage(HttpMethod.Post, "responses") { Content = Json(body) };
        using var secondResponse = await client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead);
        await using var secondStream = await secondResponse.Content.ReadAsStreamAsync();
        await secondStream.ReadExactlyAsync(new byte[15]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        lifetime.Cancel();
        await AssertHealthAfterCancellationAsync(2);
        await gateway.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!gateway.IsRunning, "Stop left gateway running.");
        await using var replacement = new ApiHubLocalGateway(settings, value => value);
        await replacement.StartAsync();
        using var replacementClient = Client(replacement, authorized: true);
        using var models = await replacementClient.GetAsync("models");
        Assert(models.IsSuccessStatusCode, "Stop failed to release listening port.");

        async Task AssertHealthAfterCancellationAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (gateway.GetUsageLogs().Length < count && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert(gateway.GetUsageLogs().Length == count, "Canceled stream accounting did not settle.");
            Assert(gateway.GetUpstreamHealth().Single().ConsecutiveFailures == 0, "Client disconnect or gateway stop penalized the upstream.");
        }
    }

    private static async Task ConcurrencyAsync()
    {
        await using var gateway = new ApiHubLocalGateway(Settings(), value => value);
        await gateway.StartAsync();
        Assert(gateway.IsRunning, "Gateway did not start.");
        var port = new Uri(gateway.BaseUrl).Port;
        var clients = new List<TcpClient>();
        try
        {
            for (var index = 0; index < 16; index++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port);
                await WriteAsync(client.GetStream(), "GET /v1/models HTTP/1.1\r\n", CancellationToken.None);
            }
            // Admission is rejected before reading a request. Sending bytes while that
            // socket closes can produce a Windows TCP reset and discard the response.
            var status = await RawStatusAsync(port, "");
            Assert(status == 503, "Concurrent incomplete connections were not bounded.");
            await gateway.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { foreach (var client in clients) client.Dispose(); }
    }

    private static async Task StartupAsync()
    {
        var settings = Settings();
        await using (var gateway = new ApiHubLocalGateway(settings, _ => ""))
        {
            try { await gateway.StartAsync(); throw new IOException("Empty decrypted credential was accepted."); }
            catch (InvalidDataException) { }
            Assert(!gateway.IsRunning, "Failed credentials left the listener active.");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using (var gateway = new ApiHubLocalGateway(settings, value => value))
        {
            try { await gateway.StartAsync(cancelled.Token); throw new IOException("Cancelled startup succeeded."); }
            catch (OperationCanceledException) { }
        }
        await using var replacement = new ApiHubLocalGateway(settings, value => value);
        await replacement.StartAsync();
        Assert(replacement.IsRunning, "Failed startup left port unavailable.");
    }

    private static async Task ExitStopAsync()
    {
        var settings = Settings();
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, settings.Port);
        gateway.RequestStop();
        Assert(!gateway.IsRunning, "Exit stop left gateway running.");
        var replacement = new TcpListener(IPAddress.Loopback, settings.Port);
        try { replacement.Start(); }
        finally { replacement.Stop(); }
        await gateway.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task EarlyDisconnectAsync()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            received.TrySetResult();
            try { await stream.ReadAsync(new byte[1], token); }
            catch (IOException) { }
            disconnected.TrySetResult();
        });
        var settings = Settings(upstream.BaseUrl);
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, settings.Port);
            const string body = "{\"model\":\"public-model\"}";
            await WriteAsync(client.GetStream(), "POST /v1/responses HTTP/1.1\r\nHost: 127.0.0.1:" + settings.Port + "\r\nAuthorization: Bearer " + AccessKey + "\r\nContent-Length: " + body.Length + "\r\n\r\n" + body, CancellationToken.None);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(upstream.Requests.Count == 1, "Disconnected inference was replayed.");
    }

    private static async Task RestartAsync()
    {
        var settings = Settings();
        using var lifetime = new CancellationTokenSource();
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync(lifetime.Token);
        lifetime.Cancel();
        Assert(!gateway.IsRunning, "Cancelled lifetime left gateway running.");
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var models = await client.GetAsync("models");
        Assert(models.IsSuccessStatusCode, "Gateway failed to restart after lifetime cancellation.");
        await Task.WhenAll(gateway.StopAsync(), gateway.StopAsync()).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task UpstreamBoundsAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 67108865\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n", token));
        await using var gateway = new ApiHubLocalGateway(Settings(upstream.BaseUrl), value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var response = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(response.StatusCode == HttpStatusCode.BadGateway, "Oversized upstream content was accepted.");
        Assert(upstream.Requests.Count == 1, "Oversized upstream response was retried.");
    }

    private static async Task AnthropicRoutingAsync()
    {
        const string nativeResponse = "{ \"id\":\"msg_1\", \"type\":\"message\", \"content\":[{\"type\":\"text\",\"text\":\"原生\"}], \"usage\":{\"input_tokens\":12} }";
        await using var openai = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"openai\":true}", token));
        await using var anthropic = new UpstreamFixture(async (request, stream, token) => await ReplyAsync(stream, 200, request.Path.Contains("count_tokens", StringComparison.Ordinal) ? "{ \"input_tokens\": 17 }" : nativeResponse, token));
        var settings = Settings(openai.BaseUrl);
        settings.Upstreams[0].Models["openai-only"] = "gpt-only";
        settings.Upstreams.Add(AnthropicUpstream(anthropic.BaseUrl + "/v1", "api-key"));
        settings.Upstreams[1].Models["anthropic-only"] = "claude-only";
        settings.Upstreams.Add(AnthropicUpstream(openai.BaseUrl, "bearer"));
        settings.Upstreams.Insert(0, AnthropicUpstream(openai.BaseUrl, "bearer"));
        settings.Upstreams[0].Enabled = false;
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        settings.Upstreams[2].Protocol = "openai"; settings.Upstreams[2].AuthMode = "bearer";
        settings.Upstreams[2].Models["public-model"] = "changed-model";
        using var client = Client(gateway, authorized: true);
        using (var models = await client.GetAsync("models"))
        {
            using var discovery = JsonDocument.Parse(await models.Content.ReadAsByteArrayAsync());
            var native = discovery.RootElement.GetProperty("data").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "anthropic-only");
            Assert(native.GetProperty("supported_protocols").EnumerateArray().Single().GetString() == "anthropic", "Native model discovery omitted its required protocol.");
        }
        const string payload = "{\"model\":\"public-model\",\"system\":[{\"type\":\"text\",\"text\":\"system\"}],\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"data\":\"AA==\"}}]}],\"tools\":[{\"name\":\"tool\",\"input_schema\":{\"type\":\"object\"}}],\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":1024},\"future\":{\"nested\":[true,null,3]}}";
        using var request = AnthropicRequest("messages?beta=true", payload);
        request.Headers.Add("Cookie", "private-cookie");
        request.Headers.Add("X-Private", "private-value");
        request.Headers.Add("anthropic-beta", "feature-2026-10-21,token-counting-2024-11-01");
        using var response = await client.SendAsync(request);
        Assert(response.IsSuccessStatusCode && await response.Content.ReadAsStringAsync() == nativeResponse, "Native message response was rejected or changed.");
        var forwarded = anthropic.Requests.Single();
        Assert(forwarded.Path == "/v1/messages?beta=true" && forwarded.Headers["x-api-key"] == UpstreamKey && !forwarded.Headers.ContainsKey("Authorization"), "Anthropic target or explicit upstream authentication changed.");
        Assert(forwarded.Headers["anthropic-version"] == "2026-10-21" && forwarded.Headers["anthropic-beta"] == "feature-2026-10-21,token-counting-2024-11-01", "Anthropic protocol headers were lost.");
        Assert(!forwarded.Headers.ContainsKey("Cookie") && !forwarded.Headers.ContainsKey("X-Private"), "Client private headers reached upstream.");
        using (var original = JsonDocument.Parse(payload))
        using (var actual = JsonDocument.Parse(forwarded.Body))
        {
            Assert(actual.RootElement.GetProperty("model").GetString() == "claude-private", "Protocol alias selected the wrong model.");
            foreach (var property in original.RootElement.EnumerateObject().Where(property => property.Name != "model"))
                Assert(property.Value.GetRawText() == actual.RootElement.GetProperty(property.Name).GetRawText(), "Native request field was converted: " + property.Name);
        }
        using (var count = AnthropicRequest("messages/count_tokens?beta=true"))
        using (var counted = await client.SendAsync(count))
            Assert(counted.IsSuccessStatusCode && await counted.Content.ReadAsStringAsync() == "{ \"input_tokens\": 17 }", "count_tokens required max_tokens or changed response.");
        using (var wrong = AnthropicRequest("messages", "{\"model\":\"openai-only\"}"))
        using (var denied = await client.SendAsync(wrong)) Assert(denied.StatusCode == HttpStatusCode.OK && openai.Requests.Count == 1, "Anthropic cross-protocol fallback to OpenAI-only alias failed.");
        using (var missing = AnthropicRequest("messages", "{\"model\":\"unknown-model\"}"))
        using (var notFound = await client.SendAsync(missing)) Assert(notFound.StatusCode == HttpStatusCode.NotFound, "Anthropic accepted unknown model alias.");
        using (var denied = await client.PostAsync("responses", Json("{\"model\":\"anthropic-only\"}"))) Assert(denied.StatusCode == HttpStatusCode.NotFound, "OpenAI fell back to Anthropic-only alias.");
        client.DefaultRequestHeaders.Add("anthropic-version", "2026-10-21");
        client.DefaultRequestHeaders.Add("anthropic-beta", "private-beta");
        using (var allowed = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"))) Assert(allowed.IsSuccessStatusCode, "OpenAI route stopped working.");
        Assert(openai.Requests.Count == 2 && openai.Requests.All(r => !r.Headers.ContainsKey("anthropic-version") && !r.Headers.ContainsKey("anthropic-beta")), "Protocols shared routes or headers.");
        Assert(anthropic.Requests.Count == 2, "Rejected native requests reached an upstream.");
    }

    private static async Task AnthropicHeadersAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{}", token));
        var settings = Settings(); settings.Upstreams = [AnthropicUpstream(upstream.BaseUrl, "bearer")];
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway);
        foreach (var credentials in new[] { "api-key", "bearer", "both" })
        {
            using var request = AnthropicRequest("messages");
            if (credentials != "bearer") request.Headers.Add("x-api-key", AccessKey);
            if (credentials != "api-key") request.Headers.Authorization = new("Bearer", AccessKey);
            using var response = await client.SendAsync(request);
            Assert(response.IsSuccessStatusCode, "Supported native local authentication was rejected: " + credentials);
        }
        Assert(upstream.Requests.All(request => request.Headers["Authorization"] == "Bearer " + UpstreamKey && !request.Headers.ContainsKey("x-api-key")), "Bearer upstream used wrong or multiple credentials.");
        foreach (var mode in new[] { "missing-auth", "wrong-api-key", "wrong-bearer", "malformed-bearer", "missing-version", "invalid-date", "loose-date", "bad-beta", "long-beta", "empty-beta", "bad-query" })
        {
            using var request = AnthropicRequest(mode == "bad-query" ? "messages?beta=false" : "messages");
            if (mode != "missing-auth") request.Headers.Add("x-api-key", mode == "wrong-api-key" ? "wrong" : AccessKey);
            if (mode == "wrong-api-key") request.Headers.Authorization = new("Bearer", AccessKey);
            if (mode == "wrong-bearer") request.Headers.Authorization = new("Bearer", "wrong");
            if (mode == "malformed-bearer") request.Headers.Authorization = new("Basic", AccessKey);
            if (mode is "missing-version" or "invalid-date" or "loose-date") request.Headers.Remove("anthropic-version");
            if (mode == "invalid-date") request.Headers.Add("anthropic-version", "2026-02-30");
            if (mode == "loose-date") request.Headers.Add("anthropic-version", "2026-2-03");
            if (mode == "bad-beta") request.Headers.Add("anthropic-beta", "feature;secret=value");
            if (mode == "long-beta") request.Headers.Add("anthropic-beta", new string('a', 1025));
            if (mode == "empty-beta") request.Headers.TryAddWithoutValidation("anthropic-beta", "");
            using var response = await client.SendAsync(request);
            var expected = mode is "missing-auth" or "wrong-api-key" or "wrong-bearer" or "malformed-bearer" ? 401 : mode == "bad-query" ? 404 : 400;
            Assert((int)response.StatusCode == expected, "Invalid native header accepted: " + mode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert(error.RootElement.GetProperty("type").GetString() == "error", "Native validation failure had an OpenAI envelope.");
        }
        Assert(upstream.Requests.Count == 3, "Invalid native headers reached upstream.");
    }

    private static async Task AnthropicStreamingAsync()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string first = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\"}}\n\n";
        const string rest = "event: ping\ndata: {\"type\":\"ping\"}\n\nevent: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}\n\nevent: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"fixture\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, first, token); await finish.Task.WaitAsync(token);
            await ChunkAsync(stream, rest, token); await WriteAsync(stream, "0\r\n\r\n", token);
        });
        var settings = Settings(); settings.Upstreams = [AnthropicUpstream(upstream.BaseUrl, "api-key")];
        await using var gateway = new ApiHubLocalGateway(settings, value => value); await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var request = AnthropicRequest("messages", "{\"model\":\"public-model\",\"stream\":true}");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream", "Native stream rejected.");
            await using var stream = await response.Content.ReadAsStreamAsync();
            var bytes = new byte[Encoding.UTF8.GetByteCount(first)];
            await stream.ReadExactlyAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert(Encoding.UTF8.GetString(bytes) == first && !finish.Task.IsCompleted, "Native first event buffered or converted.");
            finish.TrySetResult(); using var reader = new StreamReader(stream, Encoding.UTF8);
            Assert(await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(3)) == rest, "Native stream events changed.");
        }
        finally { finish.TrySetResult(); }
    }

    private static async Task AnthropicErrorsAsync()
    {
        await using var upstream = new UpstreamFixture(async (request, stream, token) =>
        {
            using var body = JsonDocument.Parse(request.Body);
            await ReplyAsync(stream, body.RootElement.GetProperty("status").GetInt32(), "secret " + UpstreamKey + " " + AccessKey, token);
        });
        var settings = Settings(); settings.Upstreams = [AnthropicUpstream(upstream.BaseUrl, "api-key")];
        await using var gateway = new ApiHubLocalGateway(settings, value => value); await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        foreach (var entry in new[] { (400, "invalid_request_error"), (401, "authentication_error"), (403, "permission_error"), (404, "not_found_error"), (429, "rate_limit_error"), (500, "api_error"), (529, "overloaded_error"), (302, "api_error") })
        {
            using var request = AnthropicRequest("messages", "{\"model\":\"public-model\",\"status\":" + entry.Item1 + "}");
            using var response = await client.SendAsync(request); var body = await response.Content.ReadAsStringAsync();
            Assert((int)response.StatusCode == (entry.Item1 == 302 ? 502 : entry.Item1), "Native upstream status was lost.");
            using var json = JsonDocument.Parse(body);
            Assert(json.RootElement.GetProperty("type").GetString() == "error" && json.RootElement.GetProperty("error").GetProperty("type").GetString() == entry.Item2, "Native error type was converted incorrectly.");
            Assert(!body.Contains(UpstreamKey, StringComparison.Ordinal) && !body.Contains(AccessKey, StringComparison.Ordinal), "Native error exposed secrets.");
        }
        Assert(upstream.Requests.Count == 8, "Native failure was retried.");
    }

    private static async Task AnthropicInterruptionsAsync()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string first = "event: message_start\ndata: {\"type\":\"message_start\"}\n\n";
        await using var upstream = new UpstreamFixture(async (request, stream, token) =>
        {
            if (request.Body.Contains("disconnect", StringComparison.Ordinal))
            {
                received.TrySetResult();
                try { await stream.ReadAsync(new byte[1], token); } catch (IOException) { }
                disconnected.TrySetResult();
            }
            else
            {
                await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
                await ChunkAsync(stream, first, token);
                // Close without the final chunk to simulate a lost native stream.
            }
        });
        var settings = Settings(); settings.Upstreams = [AnthropicUpstream(upstream.BaseUrl, "bearer")];
        await using var gateway = new ApiHubLocalGateway(settings, value => value); await gateway.StartAsync();
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, settings.Port);
            const string body = "{\"model\":\"public-model\",\"mode\":\"disconnect\"}";
            await WriteAsync(tcp.GetStream(), "POST /v1/messages HTTP/1.1\r\nHost: 127.0.0.1:" + settings.Port + "\r\nx-api-key: " + AccessKey + "\r\nanthropic-version: 2026-10-21\r\nContent-Length: " + body.Length + "\r\n\r\n" + body, CancellationToken.None);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var client = Client(gateway, authorized: true);
        client.BaseAddress = new Uri(gateway.AnthropicBaseUrl + "/");
        using var request = AnthropicRequest("v1/messages", "{\"model\":\"public-model\",\"stream\":true}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert(response.IsSuccessStatusCode, "Anthropic root address produced the wrong endpoint.");
        await using var source = await response.Content.ReadAsStreamAsync();
        var bytes = new byte[Encoding.UTF8.GetByteCount(first)];
        await source.ReadExactlyAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert(Encoding.UTF8.GetString(bytes) == first, "Truncated stream changed the delivered event.");
        var failed = false;
        try
        {
            var extra = await source.ReadAsync(new byte[256]).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert(extra == 0, "Gateway synthesized a stream completion event.");
        }
        catch (IOException) { failed = true; }
        Assert(failed && upstream.Requests.Count == 2, "Truncated stream appeared complete or inference replayed.");
    }

    private static async Task NoReplayAfterErrorStatusAsync()
    {
        foreach (var status in new[] { 429, 502, 503, 504 })
        {
            await using var first = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, status, "{\"error\":\"busy\"}", token));
            await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"ok\":true}", token));
            var settings = Settings(first.BaseUrl);
            settings.Upstreams[0].Name = "primary";
            settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
            await using var gateway = new ApiHubLocalGateway(settings, value => value);
            await gateway.StartAsync();
            using var client = Client(gateway, authorized: true);
            using var response = await client.PostAsync("chat/completions", Json("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"do-not-replay\"}]}"));
            Assert((int)response.StatusCode == status, "Upstream HTTP failure was replaced by a backup response: " + status);
            Assert(first.Requests.Count == 1 && second.Requests.IsEmpty, "Received request body was replayed after HTTP " + status);
            using (var received = JsonDocument.Parse(first.Requests.Single().Body))
                Assert(received.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == "do-not-replay", "Primary had not received the complete request body.");
            var health = gateway.GetUpstreamHealth();
            Assert(health.Single(h => h.Name == "primary").ConsecutiveFailures == 1, "HTTP failure was not recorded: " + status);
            Assert(health.Single(h => h.Name == "backup").ConsecutiveFailures == 0, "Unused backup health changed.");
            var usage = gateway.GetUsageLogs();
            Assert(usage.Length == 1 && usage[0].UpstreamName == "primary" && usage[0].StatusCode == status, "A single request recorded more than one upstream attempt.");
        }
    }

    private static async Task NoReplayAfterDisconnectAsync()
    {
        await using var first = new UpstreamFixture((_, _, _) => Task.CompletedTask);
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"backup\":true}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var response = await client.PostAsync("responses", Json("{\"model\":\"public-model\",\"input\":\"do-not-replay\"}"));
        Assert(response.StatusCode == HttpStatusCode.BadGateway, "Lost upstream response did not end the request.");
        Assert(first.Requests.Count == 1 && second.Requests.IsEmpty, "Received request body was replayed after upstream disconnect.");
        using var received = JsonDocument.Parse(first.Requests.Single().Body);
        Assert(received.RootElement.GetProperty("input").GetString() == "do-not-replay", "Primary had not received the complete request body before disconnecting.");
        Assert(gateway.GetUpstreamHealth()[0].ConsecutiveFailures == 1, "Upstream disconnect was not recorded.");
    }

    private static async Task NoReplayAfterConnectionRefusalAsync()
    {
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"backup\":true}", token));
        var settings = Settings("http://127.0.0.1:" + FreePort());
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var response = await client.PostAsync("responses", Json("{\"model\":\"public-model\",\"input\":\"do-not-replay\"}"));
        Assert(response.StatusCode == HttpStatusCode.BadGateway && second.Requests.IsEmpty, "SendAsync failure retried a different upstream without proof the body was unsent.");
        Assert(gateway.GetUpstreamHealth()[0].ConsecutiveFailures == 1, "Connection refusal was not recorded.");
    }

    private static async Task NoReplayAfterTimeoutAsync()
    {
        await using var first = new UpstreamFixture(async (_, stream, token) => { await stream.ReadAsync(new byte[1], token); });
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"backup\":true}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        client.Timeout = TimeSpan.FromSeconds(75);
        using var response = await client.PostAsync("responses", Json("{\"model\":\"public-model\",\"input\":\"do-not-replay\"}"));
        Assert(response.StatusCode == HttpStatusCode.GatewayTimeout, "Upstream timeout did not end the request.");
        Assert(first.Requests.Count == 1 && second.Requests.IsEmpty, "Received request body was replayed after upstream timeout.");
        using var received = JsonDocument.Parse(first.Requests.Single().Body);
        Assert(received.RootElement.GetProperty("input").GetString() == "do-not-replay", "Primary had not received the complete body before timing out.");
        Assert(gateway.GetUpstreamHealth()[0].ConsecutiveFailures == 1, "Upstream timeout was not recorded.");
    }

    private static async Task NoReplayAfterCrossProtocolResponseFailureAsync()
    {
        foreach (var (status, body) in new[] { (204, ""), (200, "{malformed-json") })
        {
            await using var first = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, status, body, token));
            await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"id\":\"backup\",\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}", token));
            var settings = Settings(first.BaseUrl);
            settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
            await using var gateway = new ApiHubLocalGateway(settings, value => value);
            await gateway.StartAsync();
            using var client = Client(gateway, authorized: true);
            using var request = AnthropicRequest("messages", "{\"model\":\"public-model\",\"max_tokens\":32,\"messages\":[{\"role\":\"user\",\"content\":\"do-not-replay\"}]}");
            using var response = await client.SendAsync(request);
            Assert(response.StatusCode == HttpStatusCode.BadGateway, "Invalid cross-protocol response was replaced by a backup response.");
            Assert(first.Requests.Count == 1 && second.Requests.IsEmpty, "Cross-protocol request body was replayed after response failure.");
            var received = first.Requests.Single();
            Assert(received.Path == "/v1/chat/completions" && received.Body.Contains("do-not-replay", StringComparison.Ordinal), "Primary had not received the translated request body.");
        }
    }

    private static async Task NoFailoverAfterStreamStartAsync()
    {
        const string firstEvent = "data: {\"delta\":\"partial\"}\n\n";
        await using var first = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, firstEvent, token);
        });
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"backup\":true}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = Json("{\"model\":\"public-model\",\"stream\":true}") };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert(response.IsSuccessStatusCode, "Streaming response did not start.");
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buf = new byte[Encoding.UTF8.GetByteCount(firstEvent)];
        await stream.ReadExactlyAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert(Encoding.UTF8.GetString(buf) == firstEvent, "Partial stream bytes were altered.");
        var failed = false;
        try { await stream.ReadAsync(new byte[64]).AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (IOException) { failed = true; }
        Assert(failed && first.Requests.Count == 1 && second.Requests.Count == 0, "Gateway failed over after stream started.");
    }

    private static async Task StreamFailureCooldownAsync(bool translated, bool protocolCompleted = false)
    {
        await using var first = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, "data: {\"id\":\"partial\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"}}]}\n\n", token);
            if (protocolCompleted)
            {
                await ChunkAsync(stream, "data: {\"id\":\"partial\",\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":4}}\n\n", token);
                await ChunkAsync(stream, "data: [DONE]\n\n", token);
            }
            // Closing without the final HTTP chunk is an upstream transport failure.
        });
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200,
            "{\"id\":\"backup\",\"choices\":[{\"message\":{\"content\":\"backup\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams[0].Name = "primary";
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        const string body = "{\"model\":\"public-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"do-not-replay\"}]}";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var request = translated ? AnthropicRequest("messages", body) : new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = Json(body) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert(response.IsSuccessStatusCode, "Truncated response did not expose its original headers.");
            var failed = false;
            await using var responseStream = await response.Content.ReadAsStreamAsync();
            using var received = new MemoryStream();
            try { await responseStream.CopyToAsync(received).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception error) when (error is HttpRequestException or IOException) { failed = true; }
            Assert(failed && first.Requests.Count == attempt && second.Requests.IsEmpty, "Truncated response was replayed or reported complete.");
            if (protocolCompleted) Assert(!Encoding.UTF8.GetString(received.ToArray()).Contains("message_stop", StringComparison.Ordinal), "Translated completion was emitted before upstream HTTP framing finished.");
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (gateway.GetUsageLogs().Length < attempt && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert(gateway.GetUsageLogs().Length == attempt, "Failed stream accounting did not settle.");
        }
        var health = gateway.GetUpstreamHealth().Single(item => item.Name == "primary");
        Assert(health.State == "Cooldown" && health.ConsecutiveFailures == 2, "Two truncated responses did not enter cooldown: " + health.State + "/" + health.ConsecutiveFailures);
        Assert(gateway.GetUsageLogs().All(item => item.ErrorCode is not null && item.InputTokens is null && item.OutputTokens is null), "Interrupted usage was reported as known.");
        using var next = translated ? AnthropicRequest("messages", body) : new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = Json(body) };
        using var result = await client.SendAsync(next);
        Assert(result.IsSuccessStatusCode && (await result.Content.ReadAsStringAsync()).Contains("backup", StringComparison.Ordinal), "New request did not select the healthy backup.");
        Assert(first.Requests.Count == 2 && second.Requests.Count == 1, "Cooldown retried the failed primary or duplicated a request.");
    }

    private static async Task CooldownAndResetAsync()
    {
        var firstShouldFail = true;
        await using var first = new UpstreamFixture(async (_, stream, token) =>
        {
            if (firstShouldFail) await ReplyAsync(stream, 503, "{\"error\":\"down\"}", token);
            else await ReplyAsync(stream, 200, "{\"source\":\"primary\"}", token);
        });
        await using var second = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"source\":\"backup\"}", token));
        var settings = Settings(first.BaseUrl);
        settings.Upstreams[0].Name = "primary";
        settings.Upstreams.Add(new HubUpstream { Name = "backup", BaseUrl = second.BaseUrl, EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "backup-model" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);

        using (var r1 = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"))) Assert(r1.StatusCode == HttpStatusCode.ServiceUnavailable, "First failure replayed on another upstream.");
        Assert(first.Requests.Count == 1 && second.Requests.IsEmpty, "First failed request reached the backup.");
        using (var r2 = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"))) Assert(r2.StatusCode == HttpStatusCode.ServiceUnavailable, "Second failure replayed on another upstream.");
        Assert(first.Requests.Count == 2 && second.Requests.IsEmpty, "Second failed request reached the backup.");
        var primaryHealth = gateway.GetUpstreamHealth().Single(h => h.Name == "primary");
        Assert(primaryHealth.State == "Cooldown" && primaryHealth.ConsecutiveFailures == 2 && primaryHealth.CooldownUntil is not null, "Primary did not enter cooldown after 2 failures.");

        using (var r3 = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"))) Assert(r3.IsSuccessStatusCode, "Third request failed.");
        Assert(first.Requests.Count == 2 && second.Requests.Count == 1, "New request did not select the healthy backup before sending.");

        firstShouldFail = false;
        gateway.ResetUpstreamHealth();
        var resetHealth = gateway.GetUpstreamHealth().Single(h => h.Name == "primary");
        Assert(resetHealth.State == "Healthy" && resetHealth.ConsecutiveFailures == 0 && resetHealth.CooldownUntil is null, "Reset did not restore Healthy state.");

        using var r4 = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(r4.IsSuccessStatusCode && (await r4.Content.ReadAsStringAsync()).Contains("primary", StringComparison.Ordinal), "Reset upstream was not used.");
        Assert(first.Requests.Count == 3, "Primary was not called after reset.");
    }

    private static async Task GeminiRoutingAsync()
    {
        const string geminiResponse = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]}}],\"usageMetadata\":{\"promptTokenCount\":15,\"candidatesTokenCount\":9}}";
        await using var geminiKeyUpstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, geminiResponse, token));
        await using var geminiBearerUpstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, geminiResponse, token));
        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            Upstreams =
            [
                new HubUpstream { Name = "gem-key", BaseUrl = geminiKeyUpstream.BaseUrl, Protocol = "gemini", AuthMode = "api-key", EncryptedApiKey = UpstreamKey, Models = new() { ["gemini-alias"] = "gemini-2.5-pro" } },
                new HubUpstream { Name = "gem-bearer", BaseUrl = geminiBearerUpstream.BaseUrl + "/v1beta", Protocol = "gemini", AuthMode = "bearer", EncryptedApiKey = UpstreamKey, Models = new() { ["gemini-bearer"] = "gemini-2.5-flash" } }
            ]
        };
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway);
        client.BaseAddress = new Uri(gateway.AnthropicBaseUrl + "/");

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "v1beta/models/gemini-alias:generateContent") { Content = Json("{\"contents\":[{\"parts\":[{\"text\":\"secret-prompt-text\"}]}]}") };
        req1.Headers.Add("x-goog-api-key", AccessKey);
        using var res1 = await client.SendAsync(req1);
        Assert(res1.IsSuccessStatusCode && await res1.Content.ReadAsStringAsync() == geminiResponse, "Gemini api-key route failed.");
        var rec1 = geminiKeyUpstream.Requests.Single();
        Assert(rec1.Path == "/v1beta/models/gemini-2.5-pro:generateContent" && rec1.Headers["x-goog-api-key"] == UpstreamKey && !rec1.Headers.ContainsKey("Authorization"), "Gemini api-key forwarding was wrong.");

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "v1beta/models/gemini-bearer:streamGenerateContent?alt=sse") { Content = Json("{\"contents\":[{\"parts\":[{\"text\":\"hello\"}]}]}") };
        req2.Headers.Authorization = new("Bearer", AccessKey);
        using var res2 = await client.SendAsync(req2);
        Assert(res2.IsSuccessStatusCode, "Gemini bearer stream route failed.");
        var rec2 = geminiBearerUpstream.Requests.Single();
        Assert(rec2.Path == "/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse" && rec2.Headers["Authorization"] == "Bearer " + UpstreamKey && !rec2.Headers.ContainsKey("x-goog-api-key"), "Gemini bearer forwarding was wrong.");
    }

    private static async Task UsageLogsRedactedAsync()
    {
        await using var openai = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"id\":\"1\",\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}", token));
        await using var gemini = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"candidates\":[],\"usageMetadata\":{\"promptTokenCount\":21,\"candidatesTokenCount\":13}}", token));
        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            Upstreams =
            [
                new HubUpstream { Name = "oai", BaseUrl = openai.BaseUrl, Protocol = "openai", AuthMode = "bearer", EncryptedApiKey = UpstreamKey, Models = new() { ["gpt-alias"] = "gpt-actual" } },
                new HubUpstream { Name = "gem", BaseUrl = gemini.BaseUrl, Protocol = "gemini", AuthMode = "api-key", EncryptedApiKey = UpstreamKey, Models = new() { ["gem-alias"] = "gem-actual" } }
            ]
        };
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);
        using (var r1 = await client.PostAsync("chat/completions", Json("{\"model\":\"gpt-alias\",\"messages\":[{\"role\":\"user\",\"content\":\"secret-prompt-text\"}]}"))) Assert(r1.IsSuccessStatusCode, "OpenAI request failed.");
        using var gemClient = Client(gateway, authorized: true);
        gemClient.BaseAddress = new Uri(gateway.AnthropicBaseUrl + "/");
        using (var r2 = await gemClient.PostAsync("v1beta/models/gem-alias:generateContent", Json("{\"contents\":[{\"parts\":[{\"text\":\"secret-prompt-text\"}]}]}"))) Assert(r2.IsSuccessStatusCode, "Gemini request failed.");

        var logs = gateway.GetUsageLogs();
        Assert(logs.Length == 2, "Expected 2 usage log entries.");
        Assert(logs[0].Protocol == "openai" && logs[0].ModelAlias == "gpt-alias" && logs[0].InputTokens == 10 && logs[0].OutputTokens == 5 && logs[0].StatusCode == 200, "OpenAI usage log mismatch.");
        Assert(logs[1].Protocol == "gemini" && logs[1].ModelAlias == "gem-alias" && logs[1].InputTokens == 21 && logs[1].OutputTokens == 13 && logs[1].StatusCode == 200, "Gemini usage log mismatch.");
        var serialized = JsonSerializer.Serialize(logs);
        Assert(!serialized.Contains(AccessKey, StringComparison.Ordinal) && !serialized.Contains(UpstreamKey, StringComparison.Ordinal) && !serialized.Contains("secret-prompt-text", StringComparison.Ordinal), "Usage logs leaked secrets or prompts.");
    }

    private static HubUpstream AnthropicUpstream(string url, string auth) => new()
    {
        Name = "native", BaseUrl = url, Protocol = "anthropic", AuthMode = auth, EncryptedApiKey = UpstreamKey,
        Models = new() { ["public-model"] = "claude-private" }
    };

    private static HttpRequestMessage AnthropicRequest(string path, string body = "{\"model\":\"public-model\"}")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(body) };
        request.Headers.Add("anthropic-version", "2026-10-21");
        return request;
    }

    private static HubLocalGatewaySettings Settings(string? upstream = null) => new()
    {
        Port = FreePort(), EncryptedAccessKey = AccessKey,
        Upstreams = [new HubUpstream { Name = "fixture", BaseUrl = upstream ?? "http://127.0.0.1:9", EncryptedApiKey = UpstreamKey, Models = new() { ["public-model"] = "private-model" } }]
    };

    private static HttpClient Client(ApiHubLocalGateway gateway, bool authorized = false)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, MaxResponseDrainSize = 0 }) { BaseAddress = new Uri(gateway.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
        if (authorized) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AccessKey);
        return client;
    }

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");
    private static void Assert(bool value, string message) { if (!value) throw new IOException(message); }
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<int> RawStatusAsync(int port, string request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        await WriteAsync(client.GetStream(), request, timeout.Token);
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        var line = await reader.ReadLineAsync(timeout.Token);
        return line is not null && int.TryParse(line.Split(' ')[1], out var status) ? status : 0;
    }

    private static Task WriteAsync(NetworkStream stream, string value, CancellationToken token) => stream.WriteAsync(Encoding.UTF8.GetBytes(value), token).AsTask();
    private static async Task ChunkAsync(NetworkStream stream, string value, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        await WriteAsync(stream, bytes.Length.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + "\r\n", token);
        await stream.WriteAsync(bytes, token);
        await WriteAsync(stream, "\r\n", token);
    }
    private static Task ReplyAsync(NetworkStream stream, int status, string body, CancellationToken token) => WriteAsync(stream, "HTTP/1.1 " + status + " Fixture\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body, token);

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

    private static async Task BudgetPolicyAndLeastLatencyAsync()
    {
        var upstreamCalls = 0;
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            await ReplyAsync(stream, 200, "{\"id\":\"chatcmpl-budget\",\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":10}}", token);
        });
        var settings = Settings(upstream.BaseUrl);
        settings.RoutingStrategy = HubRoutingStrategy.LeastLatency;
        settings.BudgetPolicy = new GatewayBudgetPolicy { DailyTokenLimit = 15 };
        await using var gateway = new ApiHubLocalGateway(settings, value => value, BudgetRoot());
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);

        using var first = await client.PostAsync("chat/completions", Json("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}"));
        Assert(first.IsSuccessStatusCode, $"Expected first request 200, got {(int)first.StatusCode}");
        Assert(upstreamCalls == 1, $"Expected 1 upstream call, got {upstreamCalls}");

        using var second = await client.PostAsync("chat/completions", Json("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"hi again\"}]}"));
        Assert((int)second.StatusCode == 429, $"Expected 429 budget_exceeded, got {(int)second.StatusCode}");
        var errBody = await second.Content.ReadAsStringAsync();
        Assert(errBody.Contains("budget_exceeded", StringComparison.Ordinal), $"Expected budget_exceeded in body: {errBody}");
        Assert(upstreamCalls == 1, $"Blocked request must not reach upstream, calls={upstreamCalls}");
    }

    private static string BudgetRoot() => Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-gateway-budget-" + Guid.NewGuid().ToString("N"));

    private static async Task BudgetConcurrencyAndRestartAsync()
    {
        var root = BudgetRoot();
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":10}}", token));
        var settings = Settings(upstream.BaseUrl);
        settings.BudgetPolicy = new() { DailyTokenLimit = 20 };
        await using (var gateway = new ApiHubLocalGateway(settings, value => value, root))
        {
            await gateway.StartAsync();
            using var client = Client(gateway, authorized: true);
            var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsync("responses", Json("{\"model\":\"public-model\"}"))));
            try
            {
                Assert(replies.Count(reply => reply.IsSuccessStatusCode) == 1 && upstream.Requests.Count == 1, "Concurrent requests crossed the same exhausted budget.");
                Assert(replies.Count(reply => reply.StatusCode == HttpStatusCode.TooManyRequests) == 7, "Concurrent denial status mismatch.");
            }
            finally { foreach (var reply in replies) reply.Dispose(); }
            for (var i = 0; i < 505; i++)
            {
                using var reply = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
                Assert(reply.StatusCode == HttpStatusCode.TooManyRequests, "Refusal history reopened exhausted budget.");
            }
            Assert(gateway.GetUsageLogs().Length == 500 && gateway.GetBudgetStatus().UsedTokensToday == 20, "Diagnostic ring altered independent totals.");
        }
        await using var reopened = new ApiHubLocalGateway(settings, value => value, root);
        await reopened.StartAsync();
        using var afterRestart = Client(reopened, authorized: true);
        using var denied = await afterRestart.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Requests.Count == 1, "New gateway lost persisted budget.");
    }

    private static async Task BudgetPricingAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"usage\":{\"prompt_tokens\":1000000,\"completion_tokens\":500000}}", token));
        var root = BudgetRoot(); var settings = Settings(upstream.BaseUrl);
        settings.BudgetPolicy = new() { DailyUsdLimit = 7m };
        await using (var unknown = new ApiHubLocalGateway(settings, value => value, root))
        {
            await unknown.StartAsync(); using var client = Client(unknown, authorized: true);
            using var denied = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && (await denied.Content.ReadAsStringAsync()).Contains("budget_price_missing", StringComparison.Ordinal) && upstream.Requests.Count == 0, "Missing price reached upstream.");
        }
        settings.BudgetPolicy.Pricing = [new("public-model", 2m, 10m)];
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root);
        await gateway.StartAsync();
        settings.BudgetPolicy.Pricing.Clear(); settings.BudgetPolicy.DailyUsdLimit = 100m;
        using var pricedClient = Client(gateway, authorized: true);
        using var first = await pricedClient.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        using var second = await pricedClient.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(first.IsSuccessStatusCode && second.StatusCode == HttpStatusCode.TooManyRequests && upstream.Requests.Count == 1, "Frozen explicit prices did not enforce USD budget.");
        Assert(gateway.GetBudgetStatus() is { EstimatedUsdToday: 7m, IsCostKnown: true }, "USD cost calculation mismatch.");
    }

    private static async Task BudgetUnknownUsageAsync()
    {
        var root = BudgetRoot();
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"choices\":[]}", token));
        var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { DailyTokenLimit = 1000 };
        await using (var gateway = new ApiHubLocalGateway(settings, value => value, root))
        {
            await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
            using var first = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            Assert(first.IsSuccessStatusCode, "First usage-unknown response was lost.");
        }
        await using var reopened = new ApiHubLocalGateway(settings, value => value, root);
        await reopened.StartAsync(); using var reopenedClient = Client(reopened, authorized: true);
        using var denied = await reopenedClient.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && !reopened.GetBudgetStatus().IsUsageKnown && upstream.Requests.Count == 1, "Unknown usage was reset to zero after restart.");
    }

    private static async Task BudgetStreamingUsageAsync()
    {
        var streams = new[]
        {
            (Protocol: "openai", Path: "chat/completions", Body: "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":8}}\n\ndata: [DONE]\n\n"),
            (Protocol: "anthropic", Path: "messages", Body: "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":10,\"cache_read_input_tokens\":2,\"output_tokens\":0}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":8}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"),
            (Protocol: "gemini", Path: "/v1beta/models/public-model:streamGenerateContent?alt=sse", Body: "data: {\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":12,\"candidatesTokenCount\":6,\"thoughtsTokenCount\":2}}\n\n")
        };
        foreach (var item in streams)
        {
            await using var upstream = new UpstreamFixture(async (_, stream, token) =>
            {
                await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
                foreach (var part in item.Body.Chunk(7)) await ChunkAsync(stream, new string(part), token);
                await WriteAsync(stream, "0\r\n\r\n", token);
            });
            var settings = Settings(upstream.BaseUrl); settings.Upstreams[0].Protocol = item.Protocol;
            settings.Upstreams[0].AuthMode = item.Protocol == "openai" ? "bearer" : "api-key";
            settings.BudgetPolicy = new() { DailyTokenLimit = 20, Pricing = [new("public-model", 1m, 2m)] };
            await using var gateway = new ApiHubLocalGateway(settings, value => value, BudgetRoot());
            await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
            if (item.Protocol == "anthropic") client.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
            using var first = await client.PostAsync(item.Path, Json("{\"model\":\"public-model\",\"stream\":true,\"max_tokens\":8}"));
            Assert(first.IsSuccessStatusCode && await first.Content.ReadAsStringAsync() == item.Body, item.Protocol + " SSE bytes changed.");
            using var denied = await client.PostAsync(item.Path, Json("{\"model\":\"public-model\",\"stream\":true,\"max_tokens\":8}"));
            var status = gateway.GetBudgetStatus();
            Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && status.UsedTokensToday == 20 && status.IsUsageKnown && status.IsCostKnown, item.Protocol + " SSE usage was not settled.");
        }
    }

    private static async Task BudgetIncompleteStreamAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            await ChunkAsync(stream, "data: {\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":5}}\n\n", token);
            await WriteAsync(stream, "0\r\n\r\n", token);
        });
        var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { DailyTokenLimit = 100 };
        await using var gateway = new ApiHubLocalGateway(settings, value => value, BudgetRoot());
        await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
        using var first = await client.PostAsync("responses", Json("{\"model\":\"public-model\",\"stream\":true}"));
        using var second = await client.PostAsync("responses", Json("{\"model\":\"public-model\",\"stream\":true}"));
        Assert(first.IsSuccessStatusCode && second.StatusCode == HttpStatusCode.TooManyRequests && !gateway.GetBudgetStatus().IsUsageKnown, "Truncated protocol stream was treated as complete usage.");
    }

    private static async Task BudgetLedgerFailureAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{}", token));
        var root = BudgetRoot(); Directory.CreateDirectory(Path.Combine(root, "gateway-usage-ledger.json"));
        var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { DailyTokenLimit = 100 };
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root);
        await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
        using var denied = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(denied.StatusCode == HttpStatusCode.ServiceUnavailable && upstream.Requests.Count == 0, "Ledger failure permitted paid submission.");
    }

    private static async Task BudgetSuccessRingOverflowAsync()
    {
        var root = BudgetRoot();
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 200, "{\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}", token));
        var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { DailyTokenLimit = 1010 };
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root);
        await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
        for (var i = 0; i < 505; i++)
        {
            using var reply = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            Assert(reply.IsSuccessStatusCode, "Budget rejected an unexhausted cumulative total at " + i);
        }
        using var denied = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && gateway.GetUsageLogs().Length == 500 && gateway.GetBudgetStatus().UsedTokensToday == 1010, "Successful history eviction reduced the daily total.");
        Assert(new FileInfo(Path.Combine(root, "gateway-usage-ledger.json")).Length < 4000, "Ledger grew with per-request history.");
    }

    private static async Task BudgetSettlementFailureAsync()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = new UpstreamFixture(async (_, stream, token) =>
        {
            received.TrySetResult(); await finish.Task.WaitAsync(token);
            await ReplyAsync(stream, 200, "{\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":5}}", token);
        });
        var root = BudgetRoot(); var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { DailyTokenLimit = 100 };
        await using (var gateway = new ApiHubLocalGateway(settings, value => value, root))
        {
            await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
            var submitted = client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Deny atomic replacement while allowing validation reads, after pending was durably saved.
            using (var held = new FileStream(Path.Combine(root, "gateway-usage-ledger.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                finish.TrySetResult();
                using var first = await submitted;
                using var second = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
                Assert(second.StatusCode == HttpStatusCode.ServiceUnavailable && !gateway.GetBudgetStatus().Allowed && upstream.Requests.Count == 1, "Settlement failure allowed another submission.");
            }
        }
        await using var reopened = new ApiHubLocalGateway(settings, value => value, root);
        await reopened.StartAsync(); using var reopenedClient = Client(reopened, authorized: true);
        using var denied = await reopenedClient.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        Assert(denied.StatusCode == HttpStatusCode.TooManyRequests && !reopened.GetBudgetStatus().IsUsageKnown && upstream.Requests.Count == 1, "Restart discarded failed settlement evidence.");
    }

    private static async Task BudgetCooldownAsync()
    {
        await using var upstream = new UpstreamFixture(async (_, stream, token) => await ReplyAsync(stream, 429, "{}", token));
        var settings = Settings(upstream.BaseUrl); settings.BudgetPolicy = new() { CooldownSecondsOn429 = 123 };
        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync(); using var client = Client(gateway, authorized: true);
        using var first = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        using var second = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
        var health = gateway.GetUpstreamHealth().Single();
        Assert(first.StatusCode == HttpStatusCode.TooManyRequests && second.StatusCode == HttpStatusCode.ServiceUnavailable && upstream.Requests.Count == 1, "429 was replayed or cooled upstream reused.");
        Assert(health.CooldownUntil > DateTimeOffset.UtcNow.AddSeconds(110), "Configured 429 cooldown was ignored.");
    }

    private static async Task WeightedRoutingDistributionAsync()
    {
        var heavyFail = false;
        var lightFail = false;
        await using var heavy = new UpstreamFixture(async (_, stream, token) =>
        {
            if (heavyFail) await ReplyAsync(stream, 503, "{\"error\":\"heavy-down\"}", token);
            else await ReplyAsync(stream, 200, "{\"source\":\"heavy\"}", token);
        });
        await using var light = new UpstreamFixture(async (_, stream, token) =>
        {
            if (lightFail) await ReplyAsync(stream, 503, "{\"error\":\"light-down\"}", token);
            else await ReplyAsync(stream, 200, "{\"source\":\"light\"}", token);
        });

        var settings = new HubLocalGatewaySettings
        {
            Port = FreePort(),
            EncryptedAccessKey = AccessKey,
            RoutingStrategy = HubRoutingStrategy.Weighted,
            Upstreams =
            [
                new HubUpstream { Name = "heavy", BaseUrl = heavy.BaseUrl, EncryptedApiKey = UpstreamKey, Weight = 3, Models = new() { ["public-model"] = "m-heavy" } },
                new HubUpstream { Name = "light", BaseUrl = light.BaseUrl, EncryptedApiKey = UpstreamKey, Weight = 1, Models = new() { ["public-model"] = "m-light" } }
            ]
        };

        await using var gateway = new ApiHubLocalGateway(settings, value => value);
        await gateway.StartAsync();
        using var client = Client(gateway, authorized: true);

        for (var i = 0; i < 8; i++)
        {
            using var resp = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            Assert(resp.IsSuccessStatusCode, $"Weighted request {i} failed: {(int)resp.StatusCode}");
        }
        Assert(heavy.Requests.Count == 6 && light.Requests.Count == 2, $"Expected 6 heavy and 2 light requests, got heavy={heavy.Requests.Count}, light={light.Requests.Count}");

        heavyFail = true;
        var heavyBefore = heavy.Requests.Count;
        var lightBefore = light.Requests.Count;
        using (var firstFail = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}")))
        {
            Assert(firstFail.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected 503 from failing heavy upstream, got {(int)firstFail.StatusCode}");
            Assert(heavy.Requests.Count == heavyBefore + 1 && light.Requests.Count == lightBefore, "Failed weighted request must not replay to light upstream.");
        }

        // With light still at ConsecutiveFailures=0 (< heavy's 1), Weighted immediately shifts subsequent requests to healthy light.
        using (var shifted = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}")))
        {
            Assert(shifted.IsSuccessStatusCode, "Weighted routing did not shift immediately to healthy 0-failure upstream.");
            Assert(heavy.Requests.Count == heavyBefore + 1 && light.Requests.Count == lightBefore + 1, "Weighted routing retried previously failed upstream while healthy 0-failure peer existed.");
        }

        // Trigger one transient failure on light so both share ConsecutiveFailures=1; Weighted picks heavy (Weight 3 > 1) and puts it into Cooldown without replay.
        lightFail = true;
        using (var lightFailure = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}")))
        {
            Assert(lightFailure.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected 503 from failing light upstream, got {(int)lightFailure.StatusCode}");
            Assert(light.Requests.Count == lightBefore + 2 && heavy.Requests.Count == heavyBefore + 1, "Failed light request must not replay to heavy upstream.");
        }

        lightFail = false;
        using (var secondHeavyFail = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}")))
        {
            Assert(secondHeavyFail.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected second 503 from heavy upstream, got {(int)secondHeavyFail.StatusCode}");
            Assert(heavy.Requests.Count == heavyBefore + 2 && light.Requests.Count == lightBefore + 2, "Second weighted failure replayed unexpectedly.");
        }
        Assert(gateway.GetUpstreamHealth().Single(h => h.Name == "heavy").State == "Cooldown", "Expected 2 failures to trigger Cooldown on heavy upstream.");

        var lightBaseline = light.Requests.Count;
        var heavyAtCooldown = heavy.Requests.Count;
        for (var i = 0; i < 3; i++)
        {
            using var resp = await client.PostAsync("responses", Json("{\"model\":\"public-model\"}"));
            Assert(resp.IsSuccessStatusCode, "Cooled weighted upstream prevented healthy light upstream from serving.");
        }
        Assert(heavy.Requests.Count == heavyAtCooldown && light.Requests.Count == lightBaseline + 3, "Cooled weighted upstream was still selected.");
    }
}
