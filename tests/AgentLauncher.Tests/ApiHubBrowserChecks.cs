using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubBrowserChecks
{
    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-api-hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var failures = 0;
        async Task Check(string name, Func<Task> body)
        {
            try { await body(); Console.WriteLine("PASS H02 " + name); }
            catch (Exception error) when (error is not OutOfMemoryException) { failures++; Console.WriteLine("FAIL H02 " + name + ": " + error.GetType().Name + " " + error.Message); }
        }
        await Check("DPAPI roundtrip keeps plaintext out of persisted state", () =>
        {
            var store = new ApiHubStore(Path.Combine(root, "secure"));
            var cipher = store.Protect("fixture-secret-密钥");
            Assert(cipher != "fixture-secret-密钥" && store.Unprotect(cipher) == "fixture-secret-密钥", "DPAPI roundtrip failed");
            var bytes = Convert.FromBase64String(cipher[3..]); bytes[^1] ^= 0x40;
            Reject(() => store.Unprotect("v1:" + Convert.ToBase64String(bytes)));
            var state = new ApiHubState(); state.LocalGateway.EncryptedAccessKey = cipher;
            store.Save(state);
            Assert(store.Unprotect(store.Load().LocalGateway.EncryptedAccessKey) == "fixture-secret-密钥", "Saved secret did not recover");
            Assert(!File.ReadAllText(Path.Combine(root, "secure", "api-hub.json")).Contains("fixture-secret"), "Plaintext saved");
            state.LocalGateway.EncryptedAccessKey = "unprotected-fixture-secret";
            Reject(() => store.Save(state));
            return Task.CompletedTask;
        });
        await Check("corrupt future and missing-primary backup states refuse overwrite", () =>
        {
            foreach (var mode in new[] { "corrupt", "future", "missing", "backup", "empty-object", "missing-account-id", "missing-upstream-id" })
            {
                var folder = Path.Combine(root, mode); var store = new ApiHubStore(folder); store.Save(new()); store.Save(new());
                var path = Path.Combine(folder, "api-hub.json");
                if (mode == "corrupt") File.WriteAllText(path, "{");
                if (mode == "future") File.WriteAllText(path, "{\"SchemaVersion\":99}");
                if (mode == "missing") File.Delete(path);
                if (mode == "backup") File.WriteAllText(path + ".bak", "{");
                if (mode == "empty-object") File.WriteAllText(path, "{}");
                if (mode == "missing-account-id") File.WriteAllText(path, "{\"SchemaVersion\":1,\"Accounts\":[{\"Name\":\"missing id\",\"BaseUrl\":\"https://example.invalid\"}],\"LocalGateway\":{}}");
                if (mode == "missing-upstream-id")
                {
                    var cipher = store.Protect("fixture");
                    File.WriteAllText(path, "{\"SchemaVersion\":1,\"Accounts\":[],\"LocalGateway\":{\"Port\":18473,\"EncryptedAccessKey\":\"\",\"Upstreams\":[{\"Name\":\"missing id\",\"BaseUrl\":\"https://example.invalid\",\"EncryptedApiKey\":\"" + cipher + "\",\"Models\":{\"model\":\"model\"}}]}}");
                }
                var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
                Reject(() => store.Load()); Reject(() => store.Save(new()));
                Assert(before is null ? !File.Exists(path) : before.SequenceEqual(File.ReadAllBytes(path)), "Invalid state overwritten");
            }
            return Task.CompletedTask;
        });
        await Check("same-site browser accounts isolate cookie and localStorage and persist restart", async () =>
        {
            await using var site = new FixtureSite();
            await using var foreign = new FixtureSite();
            site.ForeignUrl = foreign.Url;
            var one = new HubAccount { Name = "one", BaseUrl = site.Url, Family = "new-api", UserId = "11" };
            var two = new HubAccount { Name = "two", BaseUrl = site.Url, Family = "sub2api", UserId = "22" };
            var profiles = Path.Combine(root, "profiles");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            await using (var browser = new ApiHubBrowser(profiles, headless: true))
            {
                await browser.OpenPageAsync(one, "/login/11", timeout.Token);
                await browser.OpenPageAsync(two, "/login/22", timeout.Token);
                var first = await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token);
                var second = await browser.SendAsync(two, "GET", "/api/v1/auth/me", null, timeout.Token);
                Assert(first.StatusCode == 200 && first.Body == "{\"id\":11}", "First account cookie/header identity failed");
                Assert(second.StatusCode == 200 && second.Body == "{\"id\":22}", "Second account cookie/bearer identity failed");
                var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => browser.SendAsync(index % 2 == 0 ? one : two, "POST", "/api/echo", "{\"order\":" + index + "}", timeout.Token)));
                Assert(concurrent.Select(result => result.Body).SequenceEqual(new[] { "{\"order\":0}", "{\"order\":1}", "{\"order\":2}", "{\"order\":3}" }), "Concurrent account requests mixed responses");
                await using (var competing = new ApiHubBrowser(profiles, headless: true))
                    await RejectAsync(() => competing.SendAsync(one, "GET", "/api/user/self", null, timeout.Token));
                Assert((await browser.SendAsync(one, "POST", "/api/echo", "{\"ok\":true}", timeout.Token)).Body == "{\"ok\":true}", "POST body changed");
                var beforeSwap = site.EchoRequests;
                await browser.OpenPageAsync(one, "/login/22", timeout.Token);
                await RejectAsync(() => browser.SendAsync(one, "POST", "/api/echo", "{}", timeout.Token));
                Assert(site.EchoRequests == beforeSwap, "Changed identity submitted a mutation");
                await browser.OpenPageAsync(one, "/login/11", timeout.Token);
                await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token);
                await browser.SendAsync(one, "GET", "/api/change-cookie", null, timeout.Token);
                await RejectAsync(() => browser.SendAsync(one, "POST", "/api/echo", "{}", timeout.Token));
                Assert(site.EchoRequests == beforeSwap, "Changed HTTP-only cookie submitted a mutation");
                await browser.OpenPageAsync(one, "/login/11", timeout.Token);
                await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token);
                await RejectAsync(() => browser.SendAsync(one, "GET", "https://other.invalid/api", null, timeout.Token));
                await RejectAsync(() => browser.SendAsync(one, "GET", "//other.invalid/api", null, timeout.Token));
                await RejectAsync(() => browser.SendAsync(one, "GET", "/api/redirect", null, timeout.Token));
                await RejectAsync(() => browser.SendAsync(one, "GET", "/api/large", null, timeout.Token));
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                await RejectAsync(() => browser.SendAsync(one, "POST", "/api/echo", "{}", cancelled.Token));
                var rebound = one.Copy(); rebound.BaseUrl = "http://localhost:" + site.Port;
                await RejectAsync(() => browser.SendAsync(rebound, "GET", "/api/user/self", null, timeout.Token));
                await browser.OpenPageAsync(one, "/oauth-away", timeout.Token);
                await RejectAsync(() => browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token));
                await browser.OpenPageAsync(one, "/", timeout.Token);
                var third = new HubAccount { Name = "third", BaseUrl = site.Url, Family = "new-api" };
                await browser.OpenPageAsync(third, "/login/11", timeout.Token);
                Assert((await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token)).Body == "{\"id\":11}", "Evicting idle headless browser lost login");
                Assert((await browser.SendAsync(two, "GET", "/api/v1/auth/me", null, timeout.Token)).Body == "{\"id\":22}", "Headless session eviction mixed identities");
            }
            await using (var reopened = new ApiHubBrowser(profiles, headless: true))
            {
                Assert((await reopened.SendAsync(one, "GET", "/api/user/self", null, timeout.Token)).Body == "{\"id\":11}", "First login did not survive restart");
                Assert((await reopened.SendAsync(two, "GET", "/api/v1/auth/me", null, timeout.Token)).Body == "{\"id\":22}", "Second login did not survive restart");
            }
            Assert(site.RedirectHits == 0, "API fetch followed redirect");
        });
        await Check("cancelling a submitted request closes only its browser without replay", async () =>
        {
            await using var site = new FixtureSite();
            var one = new HubAccount { Name = "cancel-one", BaseUrl = site.Url, Family = "new-api", UserId = "11" };
            var two = new HubAccount { Name = "unaffected-two", BaseUrl = site.Url, Family = "sub2api" };
            await using var browser = new ApiHubBrowser(Path.Combine(root, "cancel"), headless: true);
            await using var unaffected = new ApiHubBrowser(Path.Combine(root, "unaffected"), headless: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            await browser.OpenPageAsync(one, "/login/11", timeout.Token);
            await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token);
            await unaffected.OpenPageAsync(two, "/login/22", timeout.Token);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var submitted = browser.SendAsync(one, "POST", "/api/slow", "{}", cancelled.Token);
            await site.SlowRequestStarted.Task.WaitAsync(timeout.Token); cancelled.Cancel();
            await RejectAsync(() => submitted);
            Assert(site.SlowRequests == 1, "Cancellation replayed submitted operation");
            Assert((await browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token)).StatusCode == 200, "Cancellation lost persistent login");
            browser.RequestStop();
            await RejectAsync(() => browser.SendAsync(one, "GET", "/api/user/self", null, timeout.Token));
            Assert((await unaffected.SendAsync(two, "GET", "/api/v1/auth/me", null, timeout.Token)).Body == "{\"id\":22}", "Stopping one owner terminated another browser");
        });
        Console.WriteLine("H02 artifacts: " + root);
        return failures == 0 ? 0 : 1;
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or IOException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException) { return; }
        throw new InvalidOperationException("Unsafe operation was accepted");
    }
    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException or ArgumentException) { return; }
        throw new InvalidOperationException("Unsafe browser operation was accepted");
    }

    internal sealed class FixtureSite : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task serving;
        public int Port { get; }
        public string Url => "http://127.0.0.1:" + Port;
        public int RedirectHits { get; private set; }
        public string ForeignUrl { get; set; } = "";
        public TaskCompletionSource SlowRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SlowRequests { get; private set; }
        public int EchoRequests { get; private set; }
        public FixtureSite()
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); Port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            listener.Prefixes.Add(Url + "/"); listener.Start(); serving = ServeAsync();
        }
        private async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(stop.Token); }
                catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { return; }
                var request = context.Request; var response = context.Response; var path = request.Url!.AbsolutePath;
                try
                {
                    var text = "<!doctype html><title>Local fixture</title><script>console.error('api-hub-fixture-console-secret-marker');</script>"; response.ContentType = "text/html; charset=utf-8";
                    if (path.StartsWith("/login/", StringComparison.Ordinal))
                    {
                        var id = path.EndsWith("11", StringComparison.Ordinal) ? "11" : "22";
                        response.Headers.Add("Set-Cookie", "session=" + id + "; Path=/; Max-Age=3600; HttpOnly; SameSite=Lax");
                        text += "<script>localStorage.setItem('user', JSON.stringify({id:" + id + "}));localStorage.setItem('auth_user', JSON.stringify({id:" + id + "}));localStorage.setItem('auth_token','fixture-" + id + "');</script>";
                    }
                    else if (path == "/oauth-away") { response.StatusCode = 302; response.RedirectLocation = ForeignUrl + "/"; }
                    else if (path == "/api/redirect") { response.StatusCode = 302; response.RedirectLocation = Url + "/redirect-target"; }
                    else if (path == "/redirect-target") RedirectHits++;
                    else if (path == "/api/large") text = new string('x', 3 * 1024 * 1024);
                    else if (path == "/api/change-cookie") { response.Headers.Add("Set-Cookie", "session=22; Path=/; Max-Age=3600; HttpOnly; SameSite=Lax"); text = "{}"; }
                    else if (path == "/api/echo") { EchoRequests++; using var reader = new StreamReader(request.InputStream); text = await reader.ReadToEndAsync(); }
                    else if (path == "/api/slow") { SlowRequests++; SlowRequestStarted.TrySetResult(); await Task.Delay(5000, stop.Token); text = "{}"; }
                    else if (path.StartsWith("/api/", StringComparison.Ordinal))
                    {
                        response.ContentType = "application/json";
                        var expected = path == "/api/user/self" ? "11" : "22";
                        var authenticated = request.Cookies["session"]?.Value == expected && (expected == "11" ? request.Headers["New-Api-User"] == "11" : request.Headers["Authorization"] == "Bearer fixture-22");
                        response.StatusCode = authenticated ? 200 : 401; text = authenticated ? "{\"id\":" + expected + "}" : "{\"error\":\"login required\"}";
                    }
                    var bytes = Encoding.UTF8.GetBytes(text); response.ContentLength64 = bytes.Length;
                    await response.OutputStream.WriteAsync(bytes, stop.Token);
                }
                catch (Exception error) when (error is HttpListenerException or IOException or OperationCanceledException) { }
                finally { response.Close(); }
            }
        }
        public async ValueTask DisposeAsync() { stop.Cancel(); listener.Close(); await serving; stop.Dispose(); }
    }
}
