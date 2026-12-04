#if INTEGRATION_TESTS
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private async Task CheckGatewayTestWorkflowAsync(Action<string, bool> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start(); var gatewayPort = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        await using var testSession = new ApiHubSession(Path.Combine(Store.Root, "gateway-route-ui"), new ApiHubUiTransport());
        await testSession.SaveAsync(state =>
        {
            state.LocalGateway.Port = gatewayPort;
            state.LocalGateway.EncryptedAccessKey = testSession.Store.Protect(new string('k', 40));
            state.LocalGateway.Upstreams = [.. new[] { "openai", "anthropic", "gemini" }.Select(protocol => new HubUpstream
            {
                Name = protocol, Protocol = protocol, BaseUrl = $"http://127.0.0.1:{upstreamPort}", AuthMode = "bearer",
                EncryptedApiKey = testSession.Store.Protect("fixture-upstream-key"),
                Models = new(StringComparer.Ordinal) { [protocol + "-alias"] = protocol + "-actual" }
            })];
        });
        await testSession.StartAsync(CancellationToken.None);
        var window = new ApiHubWindow(this, testSession);
        try
        {
            window.Show();
            var cancelled = window.CreateGatewayTestForm(out var sendCancelled); cancelled.Close();
            check("H08 gateway test preview and cancellation send no request", !listener.Pending() && testSession.Gateway!.GetUsageLogs().Length == 0);
            try { await sendCancelled(); check("H08 cancelled preview cannot send later", false); }
            catch (InvalidOperationException) { check("H08 cancelled preview cannot send later", !listener.Pending()); }
            foreach (var protocol in new[] { "openai", "anthropic", "gemini" })
            {
                var configured = testSession.State.LocalGateway.Upstreams.Single(upstream => upstream.Protocol == protocol);
                window.upstreams.SelectedItem = window.upstreams.Items.Cast<UpstreamRow>().Single(row => row.Id == configured.Id);
                var form = window.CreateGatewayTestForm(out var sendConfirmed);
                check($"H08 selected {protocol} upstream preselects its route", form.ReadValue("route") == Array.IndexOf(new[] { "openai", "anthropic", "gemini" }, protocol).ToString());
                var responseBody = protocol switch
                {
                    "openai" => "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"}}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}",
                    "anthropic" => "{\"type\":\"message\",\"content\":[{\"type\":\"text\",\"text\":\"OK\"}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
                    _ => "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"OK\"}]}}],\"usageMetadata\":{\"promptTokenCount\":1,\"candidatesTokenCount\":1}}"
                };
                var received = ReceiveGatewayFixtureAsync(listener, responseBody);
                await form.ApplyAsync!(form);
                form.Close();
                await window.RunAsync(sendConfirmed);
                var (requestLine, body) = await received;
                using var json = JsonDocument.Parse(body);
                var expectedPath = protocol switch { "openai" => "/v1/chat/completions", "anthropic" => "/v1/messages", _ => "/v1beta/models/gemini-actual:generateContent" };
                check($"H08 {protocol} confirmation reaches correct gateway route and upstream mapping", requestLine.StartsWith("POST " + expectedPath + " HTTP/", StringComparison.Ordinal)
                    && (protocol == "gemini" ? json.RootElement.TryGetProperty("contents", out _) : json.RootElement.GetProperty("model").GetString() == protocol + "-actual"));
                check($"H08 {protocol} result retains HTTP timing and protocol", window.gatewayTestDrawer.IsExpanded && window.gatewayTestResult.Text.Contains("HTTP 200", StringComparison.Ordinal)
                    && window.gatewayTestResult.Text.Contains(ProtocolLabel(protocol), StringComparison.Ordinal) && window.gatewayTestResult.Text.Contains(" ms", StringComparison.Ordinal));
                try { await form.ApplyAsync!(form); check($"H08 {protocol} submitted confirmation cannot replay", false); }
                catch (InvalidOperationException) { check($"H08 {protocol} submitted confirmation cannot replay", !listener.Pending()); }
                try { await sendConfirmed(); check($"H08 {protocol} submitted send cannot replay", false); }
                catch (InvalidOperationException) { check($"H08 {protocol} submitted send cannot replay", !listener.Pending()); }
            }
            check("H08 three protocol tests recorded once each", testSession.Gateway!.GetUsageLogs().Length == 3);

            foreach (var invalidBody in new[] { "[]", "null", "\"not-an-object\"" })
            {
                var form = window.CreateGatewayTestForm(out var sendInvalid); await form.ApplyAsync!(form); form.Close();
                var received = ReceiveGatewayFixtureAsync(listener, invalidBody);
                await window.RunAsync(sendInvalid); await received;
                check($"H08 non-object {invalidBody} response reports malformed completion", window.gatewayTestResult.Text.Contains("HTTP 200", StringComparison.Ordinal)
                    && window.gatewayTestResult.Text.Contains("响应格式异常", StringComparison.Ordinal) && !window.gatewayTestResult.Text.Contains("正在测试", StringComparison.Ordinal));
            }
            var anthropic = testSession.State.LocalGateway.Upstreams.Single(upstream => upstream.Protocol == "anthropic");
            window.upstreams.SelectedItem = window.upstreams.Items.Cast<UpstreamRow>().Single(row => row.Id == anthropic.Id);
            foreach (var code in new[] { "budget_exceeded", "budget_accounting_unknown" })
            {
                var form = window.CreateGatewayTestForm(out var sendError); await form.ApplyAsync!(form); form.Close();
                var received = ReceiveGatewayFixtureAsync(listener, JsonSerializer.Serialize(new { type = "error", error = new { type = "rate_limit_error", message = code } }));
                await window.RunAsync(sendError); await received;
                check($"H08 Anthropic gateway error preserves {code}", window.gatewayTestResult.Text.Contains(code, StringComparison.Ordinal)
                    && window.gatewayTestResult.Text.Contains("未成功", StringComparison.Ordinal));
            }
            var hiddenError = SafeGatewayErrorCode("{\"error\":{\"message\":\"fixture-secret-do-not-show\"}}", "anthropic", out _);
            check("H08 Anthropic arbitrary messages stay hidden", hiddenError == "gateway_error");
            foreach (var protocol in new[] { "openai", "gemini" })
            {
                var hiddenCode = SafeGatewayErrorCode("{\"error\":{\"code\":\"sk-fixture-secret\"}}", protocol, out _);
                check($"H08 {protocol} arbitrary error codes stay hidden", hiddenCode == "gateway_error");
            }
            await CheckPowerShellTestCommandAsync(check);

            var stalledConfirmation = window.CreateGatewayTestForm(out var sendStalled);
            _ = Dispatcher.BeginInvoke(() =>
                Descendants(stalledConfirmation).OfType<Button>().Single(button => Equals(button.Content, "发送一次测试"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            check("H08 gateway confirmation closes before the network operation", stalledConfirmation.ShowDialog() == true && !stalledConfirmation.IsVisible);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stalledSend = window.RunAsync(sendStalled);
            using var stalledClient = await listener.AcceptTcpClientAsync(deadline.Token);
            check("H08 page cancel remains reachable while upstream stalls", window.IsEnabled && window.cancel.IsEnabled && !window.tabs.IsEnabled);
            window.cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await stalledSend.WaitAsync(TimeSpan.FromSeconds(3));
            check("H08 cancelling stalled gateway request ends waiting and preserves uncertain billing", window.gatewayTestResult.Text.Contains("已取消等待", StringComparison.Ordinal)
                && window.gatewayTestResult.Text.Contains("仍可能执行并计费", StringComparison.Ordinal) && window.tabs.IsEnabled && !window.cancel.IsEnabled);
            try { await sendStalled(); check("H08 cancelled network test cannot replay", false); }
            catch (InvalidOperationException) { check("H08 cancelled network test cannot replay", !listener.Pending()); }
        }
        finally { window.Close(); await testSession.StopAsync(); }
    }

    private static async Task CheckPowerShellTestCommandAsync(Action<string, bool> check)
    {
        const string key = "fixture-'quoted-key";
        using var request = BuildGatewayTestRequest(17800, key, "anthropic", "fixture-'quoted-model");
        var body = await request.Content!.ReadAsStringAsync();
        var command = BuildPowerShellTestCommand(request.RequestUri!.AbsoluteUri, key, "anthropic", body);
        var script = "function Invoke-RestMethod { param($Method,$Uri,$Headers,$ContentType,$Body) [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($Body + [char]0 + $Headers.Authorization))) }\n" + command;
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new IOException("PowerShell fixture did not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var actual = Encoding.UTF8.GetString(Convert.FromBase64String((await output).Trim()));
            check("H08 PowerShell 5 managed request preserves JSON quotes and literal credentials", process.ExitCode == 0 && (await errors).Length == 0
                && actual == body + '\0' + "Bearer " + key);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private static async Task<(string RequestLine, string Body)> ReceiveGatewayFixtureAsync(TcpListener listener, string responseBody)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = await listener.AcceptTcpClientAsync(deadline.Token); await using var stream = client.GetStream();
        var headerBytes = new List<byte>(); var one = new byte[1];
        while (headerBytes.Count < 16384)
        {
            if (await stream.ReadAsync(one, deadline.Token) == 0) throw new EndOfStreamException("Incomplete fixture request header.");
            headerBytes.Add(one[0]);
            if (headerBytes.Count >= 4 && headerBytes[^4] == '\r' && headerBytes[^3] == '\n' && headerBytes[^2] == '\r' && headerBytes[^1] == '\n') break;
        }
        if (headerBytes.Count == 16384) throw new IOException("Fixture request header too large.");
        var lines = Encoding.ASCII.GetString([.. headerBytes]).Split("\r\n", StringSplitOptions.None);
        var first = lines[0]; var length = 0;
        foreach (var line in lines.Skip(1))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line["Content-Length:".Length..].Trim());
        if (length is < 0 or > 8192) throw new IOException("Invalid fixture body length.");
        var body = new byte[length]; await stream.ReadExactlyAsync(body, deadline.Token);
        var bytes = Encoding.UTF8.GetBytes(responseBody);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, deadline.Token); await stream.WriteAsync(bytes, deadline.Token); await stream.FlushAsync(deadline.Token);
        return (first, Encoding.UTF8.GetString(body));
    }
}
#endif
