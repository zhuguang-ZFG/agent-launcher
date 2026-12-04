using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubAdminChecks
{
    private const string LegacyKey = "fixture-shared-gateway-key-0123456789abcdef";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        async Task Check(string name, Func<Task> run)
        {
            try { await run(); Console.WriteLine("PASS H08 " + name); }
            catch (Exception error) when (error is not OutOfMemoryException) { failures++; Console.WriteLine("FAIL H08 " + name + ": " + error); }
        }
        await Check("independent token authorization, live revocation and legacy disable reach real HTTP gateway", AuthorizationAsync);
        await Check("admin HTTP role checks, create and revoke persist without plaintext keys", ManagementAsync);
        await Check("per-token quota is independent, persistent and enforced before upstream", QuotasAsync);
        await Check("pending concurrent request blocks duplicate spend and unknown completion survives restart", ConcurrentUnknownAsync);
        await Check("ledger persistence failure blocks before upstream and after settlement", PersistenceFailureAsync);
        await Check("Anthropic and Gemini keys enforce the same model authorization", NativeProtocolsAsync);
        await Check("token metadata and lifetime accounting survive a separate process", ProcessRestartAsync);
        await Check("last admin, future schema and lower reconciliation are rejected", StoreFailuresAsync);
        await Check("SQLite migration preserves group boundaries, encrypted archive and shared budget acceptance", MigrationAsync);
        await Check("1024 upstreams round-trip while 1025 is rejected", UpstreamBoundAsync);
        await Check("embedding JSON forwarding counts input-only usage and enforces token quota", EmbeddingsAsync);
        await Check("image JSON forwarding preserves large payloads and enforces explicit per-image budgets", ImagesAsync);
        await Check("weighted routing uses deterministic proportions, exclusions and concurrent-safe state", WeightedAsync);
        await Check("managed CCS client credentials work with legacy disabled and retain exact scope", ManagedClientsAsync);
        return failures == 0 ? 0 : 1;
    }

    // Parent registers --api-hub-admin-process-check <root>; no secret is passed in arguments or environment.
    public static int RunProcessCheck(string root)
    {
        try
        {
            if (!Path.GetFullPath(root).Contains("AgentLauncher-tests-", StringComparison.Ordinal)) throw new IOException("Test root is not isolated.");
            var state = new ApiHubAdminStore(root).Snapshot();
            var token = state.Tokens.Single();
            if (token.Lifetime.InputTokens != 7 || token.Lifetime.OutputTokens != 3 || token.Lifetime.KnownUsd != 0.000013m || token.Revoked)
                throw new IOException("Fresh process observed different token ledger.");
            Console.WriteLine("PASS H08 isolated child loaded durable token ledger"); return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Console.WriteLine("FAIL H08 child: " + error); return 1; }
    }

    public static async Task<int> RunGatewayProcessAsync(string root)
    {
        try
        {
            if (!Path.GetFullPath(root).Contains("AgentLauncher-tests-", StringComparison.Ordinal)) throw new IOException("Test root is not isolated.");
            var settings = JsonSerializer.Deserialize<HubLocalGatewaySettings>(await File.ReadAllTextAsync(Path.Combine(root, "fixture-gateway.json")), Store.Json) ?? throw new IOException("Fixture settings missing.");
            await using var gateway = new ApiHubLocalGateway(settings, value => value, root, new(root));
            await gateway.StartAsync(); Console.WriteLine("READY " + gateway.BaseUrl); await Task.Delay(Timeout.InfiniteTimeSpan); return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Console.WriteLine("FAIL H08 gateway child " + error); return 1; }
    }

    public static async Task<int> RunMigratedModelProbeAsync(string database, string targetRoot)
    {
        var store = new ApiHubStore(targetRoot); var admin = new ApiHubAdminStore(targetRoot); var settings = store.Load().LocalGateway.Copy();
        settings.Port = FreePort();
        await using var gateway = new ApiHubLocalGateway(settings, store.Unprotect, targetRoot, admin); await gateway.StartAsync();
        var tokens = WindowsSqlite.ReadTables(database, ["tokens"])["tokens"]; var reports = new List<object>(); var failures = 0;
        foreach (var row in tokens)
        {
            var id = row.GetProperty("id").GetInt64(); var raw = row.GetProperty("key").GetString()!;
            var key = raw.StartsWith("sk-", StringComparison.Ordinal) ? raw : "sk-" + raw;
            using var source = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            source.DefaultRequestHeaders.Authorization = new("Bearer", key);
            using var target = Client(gateway, key);
            using var original = await source.GetAsync("http://127.0.0.1:3002/v1/models"); using var migrated = await target.GetAsync("models");
            static async Task<string[]> ReadModels(HttpResponseMessage response)
            {
                if (!response.IsSuccessStatusCode) return [];
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                return doc.RootElement.GetProperty("data").EnumerateArray().Select(item => item.GetProperty("id").GetString()!).Order(StringComparer.Ordinal).ToArray();
            }
            var before = await ReadModels(original); var after = await ReadModels(migrated);
            var extra = after.Except(before, StringComparer.Ordinal).ToArray(); var missing = before.Except(after, StringComparer.Ordinal).ToArray();
            if (extra.Length > 0 || !original.IsSuccessStatusCode && migrated.IsSuccessStatusCode) failures++;
            reports.Add(new { TokenId = id, SourceStatus = (int)original.StatusCode, TargetStatus = (int)migrated.StatusCode,
                SourceModels = before.Length, TargetModels = after.Length, AddedModels = extra, MissingModels = missing });
        }
        Console.WriteLine(JsonSerializer.Serialize(new { Protocol = "read-only-model-list", NoInference = true, AuthorizationExpansionFailures = failures, Tokens = reports }, Store.Json));
        return failures == 0 ? 0 : 1;
    }

    private static string Root() => Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-newapi-" + Guid.NewGuid().ToString("N"));
    private static async Task WeightedAsync()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var selector = new HubWeightedRouteSelector(); var selected = new ConcurrentBag<Guid>();
        Parallel.For(0, 400, _ => selected.Add(selector.Select("concurrent", [(a, 3), (b, 1)])));
        Require(selected.Count(id => id == a) == 300 && selected.Count(id => id == b) == 100, "Concurrent smooth weighted 3:1 schedule lost selections.");
        await using var first = new Fixture(); await using var second = new Fixture(); await using var disabled = new Fixture();
        var root = Root(); var admin = StoreAt(root); var issued = Issue(admin, "weighted", ["m"]); var settings = Settings(first.Url);
        settings.RoutingStrategy = HubRoutingStrategy.Weighted; settings.Upstreams[0].Weight = 3;
        settings.Upstreams.Add(new() { Name = "weight-one", BaseUrl = second.Url, EncryptedApiKey = "fixture", Weight = 1, Models = new() { ["m"] = "m" } });
        settings.Upstreams.Add(new() { Name = "disabled-heavy", BaseUrl = disabled.Url, EncryptedApiKey = "fixture", Weight = 1000, Enabled = false, Models = new() { ["m"] = "m" } });
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root, admin); await gateway.StartAsync();
        using var client = Client(gateway, issued.Key);
        for (var i = 0; i < 8; i++) { using var response = await Infer(client); Require(response.IsSuccessStatusCode, "Weighted request failed."); }
        Require(first.Calls == 6 && second.Calls == 2 && disabled.Calls == 0, "Runtime did not dispatch exactly 3:1 across eligible upstreams.");
        var user = admin.CreateUser(new("scoped weighted")); var scoped = admin.CreateScopedClientToken(user.Id, "single weighted route", ["m"], [settings.Upstreams[1].Id]);
        using var scopedClient = Client(gateway, scoped.Key);
        for (var i = 0; i < 3; i++) { using var response = await Infer(scopedClient); Require(response.IsSuccessStatusCode, "Scoped weighted request failed."); }
        Require(first.Calls == 6 && second.Calls == 5, "Weight bypassed upstream ACL.");
        await using var broken = new Fixture((_, stream, ct) => stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 429 Limited\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"), ct).AsTask());
        var failSettings = Settings(broken.Url); failSettings.RoutingStrategy = HubRoutingStrategy.Weighted; failSettings.Upstreams[0].Weight = 3;
        failSettings.Upstreams.Add(new() { Name = "healthy", BaseUrl = second.Url, EncryptedApiKey = "fixture", Models = new() { ["m"] = "m" } });
        await using var failGateway = new ApiHubLocalGateway(failSettings, value => value); await failGateway.StartAsync(); using var failClient = Client(failGateway, LegacyKey);
        using (var failed = await Infer(failClient)) Require(failed.StatusCode == HttpStatusCode.TooManyRequests && broken.Calls == 1 && second.Calls == 5, "Weighted replayed submitted failure.");
        for (var i = 0; i < 3; i++) { using var response = await Infer(failClient); Require(response.IsSuccessStatusCode, "Healthy weighted fallback unavailable."); }
        Require(broken.Calls == 1 && second.Calls == 8, "Cooldown route remained eligible.");
    }

    private static async Task ManagedClientsAsync()
    {
        var root = Root(); var store = new ApiHubStore(root); var admin = StoreAt(root); admin.SetLegacyAccess(false);
        await using var upstream = new Fixture(); var id = Guid.NewGuid(); var alias = "ccs-" + id.ToString("N")[..12] + "-m";
        var state = new ApiHubState { LocalGateway = new() { Port = FreePort(), EncryptedAccessKey = store.Protect(LegacyKey),
            Upstreams = [new() { Id = id, Name = "CCS fixture", BaseUrl = upstream.Url, EncryptedApiKey = store.Protect("fixture"), Models = new() { [alias] = "upstream-m", ["other"] = "other" } }] } };
        store.Save(state); var credentials = new ApiHubManagedClientCredentials(root);
        var key = credentials.Resolve(id, "fixture", alias, state.LocalGateway);
        Require(credentials.Resolve(id, "fixture", alias, state.LocalGateway) == key && admin.Snapshot().Tokens.Length == 1, "Client resolution duplicated token or lost key.");
        Require(!File.ReadAllText(Path.Combine(root, "managed-client-credentials", id.ToString("N") + ".json")).Contains(key, StringComparison.Ordinal), "Managed client key persisted in plaintext.");
        try { credentials.Resolve(Guid.NewGuid(), "manual", alias, state.LocalGateway); throw new IOException("Unknown route received a broad token."); } catch (InvalidOperationException) { }
        await using var gateway = new ApiHubLocalGateway(state.LocalGateway, store.Unprotect, root, admin); await gateway.StartAsync(); using var client = Client(gateway, key);
        using (var response = await Infer(client, alias)) Require(response.IsSuccessStatusCode, "Scoped client token failed with legacy disabled.");
        using (var denied = await Infer(client, "other")) Require(denied.StatusCode == HttpStatusCode.Forbidden && upstream.Calls == 1, "Scoped client token authorized another alias.");
        admin.RevokeToken(admin.Authenticate(key).TokenId);
        try { credentials.Resolve(id, "fixture", alias, state.LocalGateway); throw new IOException("Client resolver silently revived a revoked token."); } catch (ApiHubAdminException) { }
    }
    private static async Task EmbeddingsAsync()
    {
        var root = Root(); var admin = StoreAt(root); var token = Issue(admin, "embedding", ["m"], new() { TotalTokens = 4 });
        await using var upstream = new Fixture((_, stream, ct) => Reply(stream, "{\"object\":\"list\",\"data\":[{\"object\":\"embedding\",\"index\":0,\"embedding\":[0.1,0.2]}],\"usage\":{\"prompt_tokens\":4,\"total_tokens\":4}}", ct));
        var settings = Settings(upstream.Url);
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root, admin); await gateway.StartAsync();
        using var client = Client(gateway, token.Key);
        using (var response = await client.PostAsync("embeddings", Json(new { model = "m", input = new[] { "test" }, encoding_format = "float" })))
        { Require(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync()).Contains("embedding", StringComparison.Ordinal), "Embedding vector response was not forwarded."); }
        using (var denied = await client.PostAsync("embeddings", Json(new { model = "m", input = "test" })))
            Require(denied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 1, "Embedding quota allowed extra upstream request.");
        var stored = new ApiHubAdminStore(root).Snapshot().Tokens.Single();
        Require(stored.Lifetime.InputTokens == 4 && stored.Lifetime.OutputTokens == 0 && !stored.Lifetime.UsageUnknown && stored.Lifetime.KnownUsd == 0.000004m,
            "Embedding input-only usage was lost or treated as unknown completion.");
        Require(upstream.Headers.Single().StartsWith("POST /v1/embeddings ", StringComparison.Ordinal) && upstream.Requests.Single().Contains("upstream-m", StringComparison.Ordinal), "Embedding route or model mapping changed.");
    }

    private static async Task ImagesAsync()
    {
        var root = Root(); var admin = StoreAt(root); var token = Issue(admin, "images", ["m"], new() { DailyUsd = 0.04m, TotalUsd = 0.05m });
        var encoded = new string('A', 1_100_000);
        await using var upstream = new Fixture((_, stream, ct) => Reply(stream, JsonSerializer.Serialize(new { created = 1, data = new[] { new { b64_json = encoded } } }), ct));
        var settings = Settings(upstream.Url); settings.BudgetPolicy!.DailyUsdLimit = 0.1m;
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root, admin); await gateway.StartAsync();
        using (var client = Client(gateway, token.Key))
        using (var missing = await client.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1 })))
            Require(missing.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 0, "Images submitted without explicit per-image price.");
        await gateway.StopAsync(); settings.BudgetPolicy.Pricing = [new("m", 0, 0, 0.02m)]; await gateway.StartAsync();
        using var priced = Client(gateway, token.Key);
        using (var overBudget = await priced.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 3 })))
            Require(overBudget.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 0, "Known image request cost exceeded remaining token budget before submission.");
        for (var index = 0; index < 2; index++)
        {
            using var response = await priced.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1, response_format = "b64_json" }));
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Require(response.IsSuccessStatusCode && document.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString()!.Length == encoded.Length, "Large image JSON was truncated or not forwarded.");
        }
        using (var denied = await priced.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1 })))
            Require(denied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 2, "Image quota allowed overspend or replay.");
        var stored = new ApiHubAdminStore(root).Snapshot().Tokens.Single(); var day = new GatewayUsageLedgerStore(root).GetStatus(settings.BudgetPolicy);
        Require(stored.Lifetime.Images == 2 && stored.Lifetime.KnownUsd == 0.04m && !stored.Lifetime.UsageUnknown && !stored.Lifetime.CostUnknown
            && day.ImagesToday == 2 && day.EstimatedUsdToday == 0.04m && day.IsCostKnown, "Image units/cost did not persist without fabricated token usage.");
        var restricted = Issue(admin, "token-only", ["m"], new() { TotalTokens = 10 }); using var tokenClient = Client(gateway, restricted.Key);
        using (var denied = await tokenClient.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1 })))
            Require(denied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 2, "Images bypassed token-only budget units.");
        using (var malformed = await tokenClient.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 0 })))
            Require(malformed.StatusCode == HttpStatusCode.BadRequest && upstream.Calls == 2, "Invalid image count was submitted.");
        var unknownRoot = Root(); var unknownAdmin = StoreAt(unknownRoot); var unknownToken = Issue(unknownAdmin, "image-unknown", ["m"], new() { TotalUsd = 1m });
        await using var unknownUpstream = new Fixture((_, stream, ct) => Reply(stream, "{}", ct));
        var unknownSettings = Settings(unknownUpstream.Url); unknownSettings.BudgetPolicy!.Pricing = [new("m", 0, 0, 0.02m)];
        await using var unknownGateway = new ApiHubLocalGateway(unknownSettings, value => value, unknownRoot, unknownAdmin); await unknownGateway.StartAsync();
        using var unknownClient = Client(unknownGateway, unknownToken.Key);
        using var incomplete = await unknownClient.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1 }));
        using var blocked = await unknownClient.PostAsync("images/generations", Json(new { model = "m", prompt = "fixture", n = 1 }));
        var uncertain = new ApiHubAdminStore(unknownRoot).Snapshot().Tokens.Single().Lifetime;
        Require(incomplete.IsSuccessStatusCode && blocked.StatusCode == HttpStatusCode.TooManyRequests && unknownUpstream.Calls == 1 && uncertain.UsageUnknown && uncertain.CostUnknown,
            "Missing image result was treated as free successful usage or replayed.");
    }
    private static async Task UpstreamBoundAsync()
    {
        var root = Root(); var store = new ApiHubStore(root); var state = new ApiHubState(); var key = store.Protect("fixture-upstream-key");
        state.LocalGateway.Upstreams = Enumerable.Range(0, 1024).Select(index => new HubUpstream { Name = "route " + index, BaseUrl = "https://fixture.invalid", EncryptedApiKey = key, Models = new() { ["m"] = "m" } }).ToList();
        store.Save(state); if (store.Load().LocalGateway.Upstreams.Count != 1024) throw new IOException("1024 routes did not round-trip.");
        state.LocalGateway.Upstreams.Add(new() { Name = "overflow", BaseUrl = "https://fixture.invalid", EncryptedApiKey = key, Models = new() { ["m"] = "m" } });
        try { store.Save(state); throw new IOException("1025 routes accepted."); } catch (InvalidDataException) { }
        if (store.Load().LocalGateway.Upstreams.Count != 1024) throw new IOException("Rejected overflow damaged durable state.");
        var insecure = state.LocalGateway.Upstreams[0].Copy(); insecure.BaseUrl = "http://fixture.invalid";
        try { insecure.Validate(); throw new IOException("Remote HTTP accepted without explicit upstream opt-in."); } catch (InvalidDataException) { }
        insecure.AllowInsecureHttp = true; insecure.Validate();
        if (!insecure.Copy().AllowInsecureHttp) throw new IOException("Explicit upstream HTTP policy was lost during copy.");
        try { HubUrls.Normalize(insecure.BaseUrl); throw new IOException("Upstream exception weakened account HTTPS policy."); } catch (InvalidDataException) { }
        await Task.CompletedTask;
    }

    private static async Task MigrationAsync()
    {
        var root = Root(); Directory.CreateDirectory(root); var database = Path.Combine(root, "source.db"); var target = Path.Combine(root, "target");
        await using var first = new Fixture(); await using var second = new Fixture();
        const string rawKey1 = "fixture-migration-key-default-0123456789abcdef";
        const string rawKey2 = "fixture-migration-key-agent-0123456789abcdef";
        CreateDatabase(database, $$$"""
            CREATE TABLE channels(id INTEGER,type INTEGER,status INTEGER,name TEXT,base_url TEXT,key TEXT,models TEXT,model_mapping TEXT,"group" TEXT,priority INTEGER,header_override TEXT,param_override TEXT,status_code_mapping TEXT,channel_info TEXT);
            CREATE TABLE users(id INTEGER,username TEXT,status INTEGER,role INTEGER,quota INTEGER,used_quota INTEGER,"group" TEXT);
            CREATE TABLE tokens(id INTEGER,user_id INTEGER,status INTEGER,name TEXT,key TEXT,created_time INTEGER,expired_time INTEGER,unlimited_quota INTEGER,remain_quota INTEGER,used_quota INTEGER,"group" TEXT);
            CREATE TABLE options(key TEXT,value TEXT);
            CREATE TABLE abilities(channel_id INTEGER,"group" TEXT,model TEXT,enabled INTEGER);
            INSERT INTO channels VALUES(1,1,1,'first','{{{first.Url}}}','fixture-first-key
            fixture-disabled-key','m,secret-model','{"m":"upstream-m"}','default',2,'{"User-Agent":"fixture-migration"}','{"reasoning_effort":"high"}','{"500":"502"}',CAST('{"is_multi_key":true,"multi_key_status_list":{"1":2}}' AS BLOB));
            INSERT INTO channels VALUES(2,1,1,'second','{{{second.Url}}}','fixture-second-key','m','{}','agent',1,'{}','{}','{}','{}');
            INSERT INTO channels VALUES(3,1,1,'dynamic','{{{first.Url}}}','fixture-third-key','m','{}','default',0,'{}','{"operations":[{"mode":"delete","path":"model"}]}','{}','{}');
            INSERT INTO users VALUES(1,'source-admin',1,100,500000,250000,'default');
            INSERT INTO tokens VALUES(1,1,1,'default','{{{rawKey1}}}',1700000000,-1,1,0,250000,'default');
            INSERT INTO tokens VALUES(2,1,1,'agent','{{{rawKey2}}}',1700000000,-1,1,0,0,'agent');
            INSERT INTO options VALUES('GroupRatio','{"default":1,"agent":1}');
            INSERT INTO options VALUES('UserUsableGroups','{"default":"","agent":""}');
            """);
        var before = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(database));
        var report = ApiHubAdminMigration.Import(database, target, 500000m);
        if (report.ImportedUpstreams != 4 || report.EnabledUpstreams != 2 || report.ImportedTokens != 2 || !report.Issues.Any(item => item.Code == "unsupported_override_archived")) throw new IOException("Migration counts or unsupported rule accounting differ.");
        if (!before.SequenceEqual(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(database)))) throw new IOException("Read-only migration changed source DB.");
        var archive = await File.ReadAllTextAsync(report.ArchivePath);
        if (archive.Contains(rawKey1, StringComparison.Ordinal) || archive.Contains("fixture-first-key", StringComparison.Ordinal)) throw new IOException("Plaintext credentials in archive.");
        var store = new ApiHubStore(target); var settings = store.Load().LocalGateway; settings.Port = FreePort(); settings.BudgetPolicy = new() { Pricing = [new("*", 1m, 2m)] };
        var admin = new ApiHubAdminStore(target); var user = admin.Snapshot().Users.Single(item => item.MigrationMaximumUsd is not null);
        if (user.Role != ApiHubAdminRole.User || user.MigrationMaximumUsd != 1m || user.ImportedUsedUsd != 0.5m || admin.LegacyAccessKeyEnabled) throw new IOException("Source privileges or balance were widened.");
        await using var gateway = new ApiHubLocalGateway(settings, store.Unprotect, target, admin); await gateway.StartAsync();
        using var client1 = Client(gateway, "sk-" + rawKey1); using var client2 = Client(gateway, "sk-" + rawKey2);
        using (var models = await client1.GetAsync("models")) if (models.StatusCode != HttpStatusCode.OK) throw new IOException("Migrated key cannot list models.");
        using (var blocked = await Infer(client1)) if ((int)blocked.StatusCode != 429 || first.Calls != 0) throw new IOException("Inference was not blocked before explicit billing acceptance.");
        try { admin.AcceptMigration(new(user.Id, new() { TotalUsd = 2m })); throw new IOException("Source balance ceiling bypassed."); } catch (ApiHubAdminException error) when (error.StatusCode == 400) { }
        admin.AcceptMigration(new(user.Id, new() { DailyUsd = 0.00002m, TotalUsd = 0.00002m }));
        using (var response = await Infer(client1)) if (!response.IsSuccessStatusCode) throw new IOException("Accepted first request failed: " + await response.Content.ReadAsStringAsync());
        if (first.Calls != 1 || second.Calls != 0 || !first.Requests.Single().Contains("\"reasoning_effort\":\"high\"", StringComparison.Ordinal) || !first.Headers.Single().Contains("User-Agent: fixture-migration", StringComparison.OrdinalIgnoreCase)) throw new IOException("Group route or static override not enforced.");
        using (var response = await Infer(client2)) if (!response.IsSuccessStatusCode) throw new IOException("Second group request failed.");
        if (first.Calls != 1 || second.Calls != 1) throw new IOException("Same alias crossed group upstream boundary.");
        using (var response = await Infer(client1)) if ((int)response.StatusCode != 429) throw new IOException("Shared user budget failed across two tokens.");
        var reloaded = new ApiHubAdminStore(target).Snapshot().Users.Single(item => item.Id == user.Id);
        if (reloaded.SharedLifetime.KnownUsd != 0.000026m) throw new IOException("Shared budget did not persist.");
        admin.AcceptMigration(new(user.Id, new() { DailyUsd = 0.1m, TotalUsd = 0.1m }));
        var firstToken = admin.Snapshot().Tokens.Single(item => item.Id == admin.Authenticate("sk-" + rawKey1).TokenId);
        admin.Reconcile(firstToken.Id, firstToken.Lifetime, firstToken.Today);
        using (var sharedUnknown = await Infer(client1))
            Require(sharedUnknown.StatusCode == HttpStatusCode.TooManyRequests && first.Calls == 1, "Token-only reconciliation cleared an unresolved shared ledger.");
        admin.ReconcileUser(user.Id, reloaded.SharedLifetime, reloaded.SharedDays.Single().Usage);
        using (var reconciled = await Infer(client1)) Require(reconciled.IsSuccessStatusCode && first.Calls == 2, "Explicit shared reconciliation did not restore bounded use.");
        await gateway.StopAsync();
        admin.RevokeToken(admin.Authenticate("sk-" + rawKey1).TokenId);
        ApiHubAdminMigration.Import(database, target, 500000m);
        if (store.Load().LocalGateway.Upstreams.Count != 4 || !admin.Snapshot().Tokens.Single(item => item.Name.Contains("default", StringComparison.Ordinal)).Revoked) throw new IOException("Idempotent import duplicated or revived credentials.");
        var incomplete = Path.Combine(root, "incomplete"); var incompleteHub = new ApiHubStore(incomplete); incompleteHub.Save(new());
        var beforeHub = File.ReadAllBytes(Path.Combine(incomplete, "api-hub.json"));
        using (var held = new FileStream(Path.Combine(incomplete, "api-hub.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { ApiHubAdminMigration.Import(database, incomplete, 500000m); throw new InvalidOperationException("Injected route-store failure accepted."); } catch (IOException) { }
        }
        var incompleteAdmin = new ApiHubAdminStore(incomplete);
        if (!incompleteAdmin.IsMigrationPending) throw new IOException("Interrupted import did not retain fail-closed marker.");
        await using (var blockedGateway = new ApiHubLocalGateway(settings, store.Unprotect, incomplete, incompleteAdmin))
        {
            try { await blockedGateway.StartAsync(); throw new IOException("Gateway started with incomplete ACL/route transaction."); } catch (InvalidDataException) { }
        }
        // Mutate the live source after ACL publication. Recovery must replay the old frozen projection, never this new group/model mapping.
        CreateDatabase(database, "UPDATE channels SET \"group\"='agent', models='changed-model' WHERE id=1;");
        var recovered = ApiHubAdminMigration.Import(database, incomplete, 500000m);
        if (incompleteAdmin.IsMigrationPending || new ApiHubStore(incomplete).Load().LocalGateway.Upstreams.Count != 4) throw new IOException("Re-import did not recover interrupted migration.");
        Require(incompleteHub.Load().LocalGateway.Upstreams.Where(item => item.Name.StartsWith("New API 1 ", StringComparison.Ordinal)).All(item => item.Models.ContainsKey("m") && !item.Models.ContainsKey("changed-model")),
            "Recovery reread changed source and spliced new routes with old ACL.");
        ApiHubAdminMigration.Restore(incomplete, recovered.ArchivePath);
        Require(beforeHub.SequenceEqual(File.ReadAllBytes(Path.Combine(incomplete, "api-hub.json"))) && !File.Exists(Path.Combine(incomplete, "api-hub-admin.json")) && !incompleteAdmin.IsMigrationPending,
            "Migration restore did not recover original targets and absent ACL file.");
        var fresh = ApiHubAdminMigration.Import(database, incomplete, 500000m);
        var later = incompleteHub.Load(); later.LocalGateway.Port++; incompleteHub.Save(later);
        try { ApiHubAdminMigration.Restore(incomplete, fresh.ArchivePath); throw new IOException("CAS restore overwrote a later target edit."); } catch (InvalidDataException) { }
    }

    private static void CreateDatabase(string path, string sql)
    {
        IntPtr db = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(path, out db, 2 | 4, IntPtr.Zero) != 0) throw new IOException("Fixture SQLite create failed.");
            if (sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error) != 0)
            { if (error != IntPtr.Zero) sqlite3_free(error); throw new IOException("Fixture SQLite schema failed."); }
        }
        finally { if (db != IntPtr.Zero) sqlite3_close_v2(db); }
    }
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, out IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr pointer);
    private static ApiHubAdminStore StoreAt(string root) { var store = new ApiHubAdminStore(root); store.Initialize(); return store; }
    private static ApiHubAdminIssuedToken Issue(ApiHubAdminStore store, string name, string[] models, ApiHubAdminLimits? limits = null, bool admin = false)
    {
        var user = admin ? store.Snapshot().Users.Single(user => user.Role == ApiHubAdminRole.Admin)
            : store.CreateUser(new(name + " user"));
        return store.CreateToken(new(user.Id, name, models, limits ?? new()));
    }
    private static HubLocalGatewaySettings Settings(string upstream) => new()
    {
        Port = FreePort(), EncryptedAccessKey = LegacyKey,
        BudgetPolicy = new() { Pricing = [new("*", 1m, 2m)] },
        Upstreams = [new() { Name = "fixture", BaseUrl = upstream, EncryptedApiKey = "fixture-upstream-key", Models = new() { ["m"] = "upstream-m", ["secret-model"] = "upstream-secret" } }]
    };
    private static HttpClient Client(ApiHubLocalGateway gateway, string key)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(gateway.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", key); return client;
    }
    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value, Store.Json), Encoding.UTF8, "application/json");
    private static Task<HttpResponseMessage> Infer(HttpClient client, string model = "m") => client.PostAsync("responses", Json(new { model, input = "fixture" }));

    private static async Task AuthorizationAsync()
    {
        var root = Root(); var store = StoreAt(root); var issued = Issue(store, "client", ["m"]);
        await using var upstream = new Fixture(); var settings = Settings(upstream.Url);
        await using var gateway = new ApiHubLocalGateway(settings, value => value, root, store); await gateway.StartAsync();
        using var client = Client(gateway, issued.Key);
        using var models = await client.GetAsync("models");
        var modelText = await models.Content.ReadAsStringAsync();
        Require(models.IsSuccessStatusCode && modelText.Contains("\"m\"", StringComparison.Ordinal) && !modelText.Contains("secret-model", StringComparison.Ordinal), "models exposed unauthorized alias");
        using var forbidden = await Infer(client, "secret-model"); Require(forbidden.StatusCode == HttpStatusCode.Forbidden && upstream.Calls == 0, "model restriction reached upstream");
        using var ok = await Infer(client); Require(ok.IsSuccessStatusCode && upstream.Calls == 1, "authorized token did not reach upstream");
        store.RevokeToken(issued.Id);
        using var revoked = await Infer(client); Require(revoked.StatusCode == HttpStatusCode.Unauthorized && upstream.Calls == 1, "revocation required restart");
        using var legacy = Client(gateway, LegacyKey); store.SetLegacyAccess(false);
        using var old = await Infer(legacy); Require(old.StatusCode == HttpStatusCode.Unauthorized, "disabled shared key accepted");
        var live = Issue(store, "live", ["m"]); using var liveClient = Client(gateway, live.Key);
        var user = store.Snapshot().Users.Single(item => item.Id == live.UserId);
        store.UpdateUser(new(user.Id, user.Name, user.Role, false));
        using var disabled = await Infer(liveClient); Require(disabled.StatusCode == HttpStatusCode.Unauthorized && upstream.Calls == 1, "disabled owner accepted");
        Require(!File.ReadAllText(Path.Combine(root, "api-hub-admin.json")).Contains(issued.Key, StringComparison.Ordinal), "plaintext key persisted");
    }

    private static async Task ManagementAsync()
    {
        var root = Root(); var store = StoreAt(root); var admin = Issue(store, "admin", [], admin: true); var member = Issue(store, "member", ["m"]);
        await using var upstream = new Fixture(); await using var gateway = new ApiHubLocalGateway(Settings(upstream.Url), value => value, root, store); await gateway.StartAsync();
        using var adminClient = Client(gateway, admin.Key); using var memberClient = Client(gateway, member.Key); using var legacy = Client(gateway, LegacyKey);
        using var forbidden = await memberClient.GetAsync("/admin/v1/state"); using var legacyForbidden = await legacy.GetAsync("/admin/v1/state");
        Require(forbidden.StatusCode == HttpStatusCode.Forbidden && legacyForbidden.StatusCode == HttpStatusCode.Forbidden, "non-admin accessed control plane");
        using var state = await adminClient.GetAsync("/admin/v1/state"); var text = await state.Content.ReadAsStringAsync();
        Require(state.IsSuccessStatusCode && !text.Contains("KeyHash", StringComparison.Ordinal) && !text.Contains(member.Key, StringComparison.Ordinal), "management snapshot exposed credentials");
        using var created = await adminClient.PostAsync("/admin/v1/tokens/create", Json(new ApiHubAdminCreateToken(member.UserId, "from-http", ["m"], new())));
        var token = JsonSerializer.Deserialize<ApiHubAdminIssuedToken>(await created.Content.ReadAsStringAsync(), Store.Json) ?? throw new IOException("missing HTTP issued token");
        using var newClient = Client(gateway, token.Key); using var ok = await Infer(newClient); Require(ok.IsSuccessStatusCode, "HTTP-created token not active");
        using var revoked = await adminClient.PostAsync("/admin/v1/tokens/revoke", Json(new ApiHubAdminId(token.Id)));
        using var rejected = await Infer(newClient); Require(revoked.IsSuccessStatusCode && rejected.StatusCode == HttpStatusCode.Unauthorized, "HTTP revocation failed");
        var adminUser = store.Snapshot().Users.Single(user => user.Id == admin.UserId);
        var secondAdmin = store.CreateUser(new("other admin", ApiHubAdminRole.Admin));
        store.UpdateUser(new(adminUser.Id, adminUser.Name, ApiHubAdminRole.User, true));
        using var demoted = await adminClient.GetAsync("/admin/v1/state"); Require(demoted.StatusCode == HttpStatusCode.Forbidden && secondAdmin.Enabled, "role downgrade required restart");
    }

    private static async Task QuotasAsync()
    {
        var root = Root(); var store = StoreAt(root); var limited = Issue(store, "limited", ["m"], new() { DailyTokens = 10, TotalUsd = 0.000013m }); var independent = Issue(store, "independent", ["m"]);
        await using var upstream = new Fixture(); var settings = Settings(upstream.Url);
        await using (var gateway = new ApiHubLocalGateway(settings, value => value, root, store))
        {
            await gateway.StartAsync(); using var client = Client(gateway, limited.Key); using var other = Client(gateway, independent.Key);
            using var first = await Infer(client); using var denied = await Infer(client); using var allowed = await Infer(other);
            Require(first.IsSuccessStatusCode && denied.StatusCode == HttpStatusCode.TooManyRequests && allowed.IsSuccessStatusCode && upstream.Calls == 2, "per-token quota or independence failed");
            var usage = store.Snapshot().Tokens.Single(item => item.Id == limited.Id);
            Require(usage.Lifetime.InputTokens == 7 && usage.Lifetime.OutputTokens == 3 && usage.Lifetime.KnownUsd == 0.000013m, "token settlement incorrect");
        }
        await using var reopened = new ApiHubLocalGateway(settings, value => value, root, new(root)); await reopened.StartAsync();
        using var restoredClient = Client(reopened, limited.Key); using var restored = await Infer(restoredClient);
        Require(restored.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 2, "restart reset token quota");
        var noPriceRoot = Root(); var noPriceStore = StoreAt(noPriceRoot); var noPrice = Issue(noPriceStore, "missing price", ["m"], new() { DailyUsd = 1 });
        var noPriceSettings = Settings(upstream.Url); noPriceSettings.BudgetPolicy = null;
        await using var noPriceGateway = new ApiHubLocalGateway(noPriceSettings, value => value, noPriceRoot, noPriceStore); await noPriceGateway.StartAsync();
        using var noPriceClient = Client(noPriceGateway, noPrice.Key); using var priceDenied = await Infer(noPriceClient);
        Require(priceDenied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 2, "missing token price allowed spend");
    }

    private static async Task ConcurrentUnknownAsync()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = new Fixture(async (_, stream, token) => { arrived.TrySetResult(); await release.Task.WaitAsync(token); await Reply(stream, "{}", token); });
        var root = Root(); var store = StoreAt(root); var issued = Issue(store, "pending", ["m"]); var settings = Settings(upstream.Url);
        await using (var gateway = new ApiHubLocalGateway(settings, value => value, root, store))
        {
            await gateway.StartAsync(); using var client = Client(gateway, issued.Key); var first = Infer(client);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var second = await Infer(client); Require(second.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 1, "concurrent token spend bypassed pending");
            release.TrySetResult(); using var completed = await first; Require(completed.IsSuccessStatusCode, "unknown response not forwarded");
        }
        await using var reopened = new ApiHubLocalGateway(settings, value => value, root, new(root)); await reopened.StartAsync();
        using var newClient = Client(reopened, issued.Key); using var denied = await Infer(newClient);
        Require(denied.StatusCode == HttpStatusCode.TooManyRequests && upstream.Calls == 1 && store.Snapshot().Tokens.Single().Lifetime.UsageUnknown, "unknown request lost after restart");
    }

    private static async Task PersistenceFailureAsync()
    {
        var root = Root(); var store = StoreAt(root); var issued = Issue(store, "failure", ["m"]);
        await using var upstream = new Fixture(); await using var gateway = new ApiHubLocalGateway(Settings(upstream.Url), value => value, root, store); await gateway.StartAsync();
        using var client = Client(gateway, issued.Key);
        using (var file = new FileStream(Path.Combine(root, "api-hub-admin.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var denied = await Infer(client); Require(!denied.IsSuccessStatusCode && upstream.Calls == 0, "failed pending persistence sent upstream");
        }
        using var success = await Infer(client); Require(success.IsSuccessStatusCode && upstream.Calls == 1, "pre-submit failure poisoned unrelated known global totals");

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var slow = new Fixture(async (_, stream, token) => { arrived.TrySetResult(); await release.Task.WaitAsync(token); await Reply(stream, "{\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}", token); });
        var failureRoot = Root(); var failureStore = StoreAt(failureRoot); var failureToken = Issue(failureStore, "settlement", ["m"]); var failureSettings = Settings(slow.Url);
        await using (var failingGateway = new ApiHubLocalGateway(failureSettings, value => value, failureRoot, failureStore))
        {
            await failingGateway.StartAsync(); using var failingClient = Client(failingGateway, failureToken.Key); var request = Infer(failingClient);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var held = new FileStream(Path.Combine(failureRoot, "api-hub-admin.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            release.TrySetResult(); using var response = await request; using var blocked = await Infer(failingClient);
            Require(blocked.StatusCode == HttpStatusCode.ServiceUnavailable && slow.Calls == 1, "settlement failure allowed more requests");
        }
        await using var restored = new ApiHubLocalGateway(failureSettings, value => value, failureRoot, new(failureRoot)); await restored.StartAsync();
        using var restoredClient = Client(restored, failureToken.Key); using var afterRestart = await Infer(restoredClient);
        var interrupted = failureStore.Snapshot().Tokens.Single();
        Require(afterRestart.StatusCode == HttpStatusCode.TooManyRequests && (interrupted.PendingRequests == 1 || interrupted.Lifetime.UsageUnknown)
            && slow.Calls == 1, "restart discarded uncertain token settlement or replayed it");
    }

    private static async Task NativeProtocolsAsync()
    {
        foreach (var protocol in new[] { "anthropic", "gemini" })
        {
            var root = Root(); var store = StoreAt(root); var token = Issue(store, protocol, ["m"]);
            await using var upstream = new Fixture((_, stream, ct) => Reply(stream, protocol == "anthropic"
                ? "{\"usage\":{\"input_tokens\":7,\"output_tokens\":3}}" : "{\"usageMetadata\":{\"promptTokenCount\":7,\"candidatesTokenCount\":3}}", ct));
            var settings = Settings(upstream.Url); settings.Upstreams[0].Protocol = protocol; settings.Upstreams[0].AuthMode = "api-key";
            await using var gateway = new ApiHubLocalGateway(settings, value => value, root, store); await gateway.StartAsync();
            using (var discoveryClient = Client(gateway, token.Key))
            using (var discovery = await discoveryClient.GetAsync("models"))
            {
                using var document = JsonDocument.Parse(await discovery.Content.ReadAsByteArrayAsync());
                var model = document.RootElement.GetProperty("data").EnumerateArray().Single();
                Require(model.GetProperty("id").GetString() == "m" && model.GetProperty("supported_protocols").EnumerateArray().Single().GetString() == protocol,
                    "Native model list lost protocol or widened model ACL.");
            }
            using var client = Client(gateway, token.Key); client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Add(protocol == "anthropic" ? "x-api-key" : "x-goog-api-key", token.Key);
            if (protocol == "anthropic") client.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
            var path = protocol == "anthropic" ? "messages" : "/v1beta/models/m:generateContent";
            using var response = await client.PostAsync(path, Json(new { model = "m", max_tokens = 10 }));
            Require(response.IsSuccessStatusCode, protocol + " downstream key rejected");
            var deniedPath = protocol == "anthropic" ? "messages/count_tokens" : "/v1beta/models/secret-model:generateContent";
            using var denied = await client.PostAsync(deniedPath, Json(new { model = "secret-model" }));
            Require(denied.StatusCode == HttpStatusCode.Forbidden && upstream.Calls == 1, protocol + " native endpoint bypassed model ACL");
            client.DefaultRequestHeaders.Authorization = new("Bearer", LegacyKey);
            using var ambiguous = await client.PostAsync(path, Json(new { model = "m" }));
            Require(ambiguous.StatusCode == HttpStatusCode.Unauthorized, "ambiguous distinct auth identities accepted");
        }
    }

    private static async Task ProcessRestartAsync()
    {
        var root = Root(); var store = StoreAt(root); var issued = Issue(store, "child reload", ["m"]);
        var pending = store.BeginRequest(issued.Id, "m", new("m", 1, 2));
        store.CompleteRequest(pending, new(DateTimeOffset.Now, "openai", "m", "fixture", 200, 1, 7, 3, null));
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(ApiHubAdminChecks).Assembly.Location);
        info.ArgumentList.Add("--api-hub-admin-process-check"); info.ArgumentList.Add(root);
        using var process = Process.Start(info) ?? throw new IOException("Could not start isolated ledger reader.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        Require(process.ExitCode == 0 && (await output).Contains("PASS H08 isolated child", StringComparison.Ordinal), "Child persistence check failed: " + await error);

        var gatewayRoot = Root(); var gatewayStore = StoreAt(gatewayRoot); var gatewayToken = Issue(gatewayStore, "crash", ["m"]);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hangingUpstream = new Fixture(async (_, _, ct) => { arrived.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); });
        var settings = Settings(hangingUpstream.Url);
        await File.WriteAllTextAsync(Path.Combine(gatewayRoot, "fixture-gateway.json"), JsonSerializer.Serialize(settings, Store.Json));
        async Task<Process> StartGateway()
        {
            var childInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)) childInfo.ArgumentList.Add(typeof(ApiHubAdminChecks).Assembly.Location);
            childInfo.ArgumentList.Add("--api-hub-admin-gateway-process"); childInfo.ArgumentList.Add(gatewayRoot);
            var child = Process.Start(childInfo) ?? throw new IOException("Could not start isolated gateway child.");
            var ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (ready?.StartsWith("READY ", StringComparison.Ordinal) != true)
            { if (!child.HasExited) child.Kill(true); child.Dispose(); throw new IOException("Gateway child failed to become ready: " + ready); }
            return child;
        }
        using var crashed = await StartGateway();
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}/v1/"), Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.Authorization = new("Bearer", gatewayToken.Key);
            var request = Infer(client); await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            crashed.Kill(true); await crashed.WaitForExitAsync();
            try { using var unexpected = await request; } catch (Exception caught) when (caught is HttpRequestException or TaskCanceledException) { }
            using var restarted = await StartGateway();
            try
            {
                using var blocked = await Infer(client);
                Require(blocked.StatusCode == HttpStatusCode.TooManyRequests && hangingUpstream.Calls == 1, "Killed gateway replayed or discarded durable token reservation after new process start");
            }
            finally { if (!restarted.HasExited) { restarted.Kill(true); await restarted.WaitForExitAsync(); } }
        }
        finally { if (!crashed.HasExited) { crashed.Kill(true); await crashed.WaitForExitAsync(); } }
    }

    private static Task StoreFailuresAsync()
    {
        var root = Root(); var store = StoreAt(root); var admin = store.Snapshot().Users.Single();
        Reject(() => store.UpdateUser(new(admin.Id, admin.Name, ApiHubAdminRole.User, true)));
        Require(store.Snapshot().Users.Single().Role == ApiHubAdminRole.Admin, "last admin mutation published");
        var issued = Issue(store, "known", ["m"]); var pending = store.BeginRequest(issued.Id, "m", new("m", 1, 2));
        store.CompleteRequest(pending, new(DateTimeOffset.Now, "openai", "m", "fixture", 200, 1, 7, 3, null));
        Reject(() => store.Reconcile(issued.Id, ApiHubAdminUsage.Empty(), ApiHubAdminUsage.Empty()));
        File.WriteAllText(Path.Combine(root, "api-hub-admin.json"), "{\"SchemaVersion\":999}");
        Reject(() => store.Authenticate(issued.Key)); return Task.CompletedTask;
    }
    private static void Reject(Action action) { try { action(); } catch (Exception error) when (error is InvalidDataException or ApiHubAdminException) { return; } throw new IOException("Expected safe rejection."); }
    private static void Require(bool value, string message) { if (!value) throw new IOException(message); }
    private static int FreePort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
    private static Task Reply(NetworkStream stream, string body, CancellationToken token) => stream.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body), token).AsTask();

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task accepting;
        private readonly Func<string, NetworkStream, CancellationToken, Task> responder;
        private readonly ConcurrentQueue<string> requests = new();
        private readonly ConcurrentQueue<string> headers = new();
        public int Calls => requests.Count;
        public string[] Requests => requests.ToArray();
        public string[] Headers => headers.ToArray();
        public string Url { get; }
        public Fixture(Func<string, NetworkStream, CancellationToken, Task>? responder = null)
        {
            this.responder = responder ?? ((_, stream, token) => Reply(stream, "{\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}", token));
            listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port; accepting = Accept();
        }
        private async Task Accept()
        {
            var active = new List<Task>();
            try { while (!stop.IsCancellationRequested) active.Add(Serve(await listener.AcceptTcpClientAsync(stop.Token))); }
            catch (Exception error) when (error is OperationCanceledException or SocketException) { }
            finally { await Task.WhenAll(active); }
        }
        private async Task Serve(TcpClient client)
        {
            using (client)
            using (stop.Token.Register(client.Dispose))
            {
                try
                {
                    var stream = client.GetStream(); var header = new List<byte>(); var one = new byte[1];
                    while (header.Count < 32768)
                    {
                        if (await stream.ReadAsync(one, stop.Token) == 0) return; header.Add(one[0]);
                        if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                    }
                    var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
                    headers.Enqueue(string.Join("\r\n", lines));
                    var length = int.Parse(lines.Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    var body = new byte[length]; await stream.ReadExactlyAsync(body, stop.Token); var text = Encoding.UTF8.GetString(body); requests.Enqueue(text);
                    await responder(text, stream, stop.Token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); await accepting; stop.Dispose(); }
    }
}
