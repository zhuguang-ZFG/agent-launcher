using AgentLauncher.App;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubSessionChecks
{
    public static async Task<int> RunPersistenceAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-api-hub-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var session = new ApiHubSession(root);
            await using (session)
            {
                var writes = Enumerable.Range(0, 32).Select(index => session.SaveAsync(state => state.Accounts.Add(new()
                {
                    Name = "fixture " + index, BaseUrl = "http://127.0.0.1:1", Family = "new-api"
                }))).ToArray();
                await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(20));
                var saved = new ApiHubStore(root).Load();
                if (saved.Accounts.Count != 32 || session.State.Accounts.Count != 32) throw new IOException("Concurrent saves lost accepted edits.");
                try { await session.SaveAsync(state => { state.Accounts.Clear(); throw new InvalidDataException("fixture rejected"); }); }
                catch (InvalidDataException) { }
                if (session.State.Accounts.Count != 32 || new ApiHubStore(root).Load().Accounts.Count != 32) throw new IOException("Rejected save mutated state.");
                using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
                var accepted = Task.Run(() => session.SaveAsync(state =>
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("save fixture was not released");
                    state.Accounts[0].Name = "saved before exit";
                }));
                if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("save fixture did not enter");
                var shutdown = session.DisposeAsync().AsTask();
                if (shutdown.IsCompleted) throw new IOException("Shutdown did not drain accepted save.");
                var shutdownAgain = session.DisposeAsync().AsTask();
                release.Set();
                await Task.WhenAll(accepted, shutdown, shutdownAgain).WaitAsync(TimeSpan.FromSeconds(20));
                if (new ApiHubStore(root).Load().Accounts[0].Name != "saved before exit") throw new IOException("Shutdown lost accepted save.");
                try { await session.SaveAsync(state => state.Accounts.Clear()); throw new IOException("Save after exit accepted."); }
                catch (InvalidOperationException) { }
            }
            var failedRoot = Path.Combine(root, "save-failure");
            await using var failedSession = new ApiHubSession(failedRoot);
            Directory.CreateDirectory(Path.Combine(failedRoot, "api-hub.json"));
            try { await failedSession.SaveAsync(state => state.Accounts.Add(new() { Name = "unsaved", BaseUrl = "http://127.0.0.1:1" })); throw new InvalidOperationException("Expected save failure."); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (failedSession.State.Accounts.Count != 0) throw new IOException("Save failure published in-memory state.");
            await using var lifecycle = new ApiHubSession(Path.Combine(root, "gateway-lifecycle"));
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start(); var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            await lifecycle.SaveAsync(state => state.LocalGateway = new()
            {
                Port = port, EncryptedAccessKey = lifecycle.Store.Protect("fixture-local-access-key-0123456789abcdef"),
                Upstreams = [new() { Name = "fixture", BaseUrl = "http://127.0.0.1:1", EncryptedApiKey = lifecycle.Store.Protect("fixture-upstream-key"), Models = new() { ["m"] = "m" } }]
            });
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => lifecycle.StartAsync(CancellationToken.None)));
            if (!lifecycle.IsRunning) throw new IOException("Concurrent session start lost gateway ownership.");
            var connection = lifecycle.ResolveClientConnection(new() { Name = "cross protocol", UseLocalGateway = true, Model = "m" });
            if (connection.Model != "m") throw new IOException("OpenAI-compatible Anthropic route was not available to clients.");
            await Task.WhenAll(lifecycle.StopAsync(), lifecycle.DisposeAsync().AsTask(), lifecycle.DisposeAsync().AsTask());
            if (lifecycle.IsRunning) throw new IOException("Concurrent session stop/exit leaked gateway.");
            listener.Start(); listener.Stop();
            Console.WriteLine("PASS H02 concurrent session saves, rejection, disk failure and concurrent shutdown drain");
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine("FAIL H02 session save lifecycle: " + error);
            Console.WriteLine("H02 session save artifacts: " + root);
            return 1;
        }
    }

    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-api-hub-session-" + Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var site = new ApiHubBrowserChecks.FixtureSite();
        var account = new HubAccount { Name = "visible login fixture", BaseUrl = site.Url, Family = "new-api", UserId = "11" };
        try
        {
            // Exercise the real application owner: force-killing browsers here loses newly issued cookies.
            await using (var session = new ApiHubSession(root))
            {
                await session.SaveAsync(state => state.Accounts.Add(account));
                await session.Browser.OpenPageAsync(account, "/login/11", timeout.Token);
                var response = await session.Browser.SendAsync(account, "GET", "/api/user/self", null, timeout.Token);
                if (response.StatusCode != 200 || response.Body != "{\"id\":11}") throw new IOException("Visible session login failed");
            }

            var store = new ApiHubStore(root);
            await using var headless = new ApiHubBrowser(store.ProfilesDirectory, headless: true);
            await using (var reopened = new ApiHubSession(root, browser: headless))
            {
                var restored = reopened.State.Accounts.Single();
                if (restored.Id != account.Id) throw new IOException("Application session lost account identity");
                var response = await reopened.Browser.SendAsync(restored, "GET", "/api/user/self", null, timeout.Token);
                if (response.StatusCode != 200 || response.Body != "{\"id\":11}") throw new IOException("Application DisposeAsync lost persistent cookie/localStorage login");
                var mutation = await reopened.Browser.SendAsync(restored, "POST", "/api/echo", "{\"restored\":true}", timeout.Token);
                if (mutation.Body != "{\"restored\":true}") throw new IOException("Restored application session could not submit after fresh identity confirmation");

                // AgentRouter flow: ClearSessionAndOpenLoginAsync clears cookies/storage and reopens login page, then re-login succeeds.
                await reopened.Browser.ClearSessionAndOpenLoginAsync(restored, timeout.Token);
                var afterClear = await reopened.Browser.SendAsync(restored, "GET", "/api/user/self", null, timeout.Token);
                if (afterClear.StatusCode != 401) throw new IOException("ClearSessionAndOpenLoginAsync did not clear browser session (expected 401, got " + afterClear.StatusCode + ")");
                await reopened.Browser.OpenPageAsync(restored, "/login/11", timeout.Token);
                var afterRelogin = await reopened.Browser.SendAsync(restored, "GET", "/api/user/self", null, timeout.Token);
                if (afterRelogin.StatusCode != 200 || afterRelogin.Body != "{\"id\":11}") throw new IOException("Re-login after ClearSessionAndOpenLoginAsync failed");
            }

            Console.WriteLine("PASS H02 application session visible login + graceful DisposeAsync + headless reopen persistence");
            Console.WriteLine("H02 session artifacts: " + root);
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine("FAIL H02 application session persistence: " + error.GetType().Name + " " + error.Message);
            Console.WriteLine("H02 session artifacts: " + root);
            return 1;
        }
    }
}
