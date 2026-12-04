using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static partial class ApiHubProtocolChecks
{
    private const string NewIdentity = """{"success":true,"data":{"id":7,"username":"alice","role":1,"quota":5000,"used_quota":120,"request_count":4}}""";
    private const string AdminIdentity = """{"success":true,"data":{"id":7,"username":"admin","role":10,"quota":5000,"used_quota":120}}""";
    private const string SubIdentity = """{"code":0,"message":"","data":{"id":7,"username":"alice","email":"a@example.invalid","role":"user","balance":12.5}}""";
    private const string SubAdminIdentity = """{"code":0,"message":"","data":{"id":7,"username":"admin","role":"admin","balance":12.5}}""";
    private const string NewReady = """{"success":true,"data":{"enabled":true,"min_quota":1,"max_quota":10,"stats":{"checked_in_today":false,"checkin_count":0,"records":[],"total_checkins":0,"total_quota":0}}}""";
    private static string NewDone => NewReady.Replace("today\":false", "today\":true", StringComparison.Ordinal);
    private const string ProReady = """{"code":0,"message":"","data":{"enabled":true,"checked_in_today":false,"reward_min":0.1,"reward_max":1}}""";
    private static string ProDone => ProReady.Replace("today\":false", "today\":true", StringComparison.Ordinal);
    private const string ProAward = """{"code":0,"message":"","data":{"message":"ok","reward_amount":0.2,"new_balance":12.7,"checked_in_at":"2026-12-03T02:00:00Z"}}""";

    public static async Task<int> RunAsync()
    {
        var passed = 0;
        var failed = 0;
        async Task Test(string name, Func<Task> run)
        {
            try { await run(); passed++; Console.WriteLine("PASS ACC-H03 " + name); }
            catch (Exception error) when (error is not OutOfMemoryException) { failed++; Console.WriteLine("FAIL ACC-H03 " + name + ": " + error.Message); }
        }
        await Test("balance read uses verified account and New API reference conversion", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/self", NewIdentity), Get("/api/user/self", NewIdentity));
            var account = Account(); var item = await new ApiHubClient(fake).ReadBalanceAsync(account);
            Equal(account.Id, item.AccountId); Equal(0.01m, item.RemainingUsd); Equal<decimal?>(0.00024m, item.UsedUsd);
            Assert(item.IsReferenceEstimate && item.Basis.Contains("500000", StringComparison.Ordinal), "New API conversion was presented as an authoritative USD balance.");
            fake.Complete();
        });
        await Test("Sub2API balance read preserves unknown used amount", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/auth/me", SubIdentity));
            var item = await new ApiHubClient(fake).ReadBalanceAsync(Account("sub2api"));
            Equal(12.5m, item.RemainingUsd); Equal<decimal?>(null, item.UsedUsd);
            Assert(!item.IsReferenceEstimate, "Sub2API dollar balance was converted as quota units."); fake.Complete();
        });
        await Test("balance read rejects changed response identity and final identity readback", async () =>
        {
            var changed = NewIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal);
            var changedBalance = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/self", changed));
            await RejectAsync(async () => _ = await new ApiHubClient(changedBalance).ReadBalanceAsync(Account())); changedBalance.Complete();
            var changedReadback = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/self", NewIdentity), Get("/api/user/self", changed));
            await RejectAsync(async () => _ = await new ApiHubClient(changedReadback).ReadBalanceAsync(Account())); changedReadback.Complete();
        });
        await Test("balance read rejects missing balance and unbound accounts without zero fallback", async () =>
        {
            var missing = NewIdentity.Replace("\"quota\":5000,", "", StringComparison.Ordinal);
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/self", missing));
            try { _ = await new ApiHubClient(fake).ReadBalanceAsync(Account()); throw new IOException("Missing quota was accepted."); }
            catch (InvalidDataException) { }
            fake.Complete();
            var unbound = Account(); unbound.UserId = ""; var noRequests = new FakeTransport();
            await RejectAsync(async () => _ = await new ApiHubClient(noRequests).ReadBalanceAsync(unbound)); noRequests.Complete();
        });
        await Test("balance transport failure is redacted and never retried", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), new("GET", "/api/user/self", null, null, new IOException("secret-cookie-token")));
            try { _ = await new ApiHubClient(fake).ReadBalanceAsync(Account()); throw new InvalidOperationException("Failure was accepted."); }
            catch (IOException error) { Assert(!error.Message.Contains("secret", StringComparison.Ordinal), "Transport secret exposed in balance error."); }
            fake.Complete();
        });
        await Test("unbound account sends no requests", async () =>
        {
            var fake = new FakeTransport(); var account = Account(); account.UserId = "";
            Equal(HubCheckInState.LoginRequired, (await new ApiHubClient(fake).CheckInAsync(account)).State); fake.Complete();
        });
        await Test("disabled account sends no requests", async () =>
        {
            var fake = new FakeTransport(); var account = Account(); account.Enabled = false;
            Equal(HubCheckInState.Disabled, (await new ApiHubClient(fake).CheckInAsync(account)).State); fake.Complete();
        });
        await Test("New API already checked sends no POST", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewDone));
            Equal(HubCheckInState.AlreadyChecked, (await new ApiHubClient(fake).CheckInAsync(Account())).State); fake.Complete();
        });
        await Test("New API one POST requires identity and status readback", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewReady), Get("/api/user/self", NewIdentity),
                Post("/api/user/checkin", null, """{"success":true,"data":{"quota_awarded":3,"checkin_date":"2026-12-03"}}"""), Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewDone));
            var result = await new ApiHubClient(fake).CheckInAsync(Account()); Equal(HubCheckInState.Succeeded, result.State); Equal("3", result.Reward); fake.Complete();
        });
        await Test("identity change blocks write", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal)));
            Equal(HubCheckInState.LoginRequired, (await new ApiHubClient(fake).CheckInAsync(Account())).State); fake.Complete();
        });
        await Test("identity change during status blocks write", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewReady), Get("/api/user/self", NewIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal)));
            Equal(HubCheckInState.LoginRequired, (await new ApiHubClient(fake).CheckInAsync(Account())).State); fake.Complete();
        });
        foreach (var body in new[] { "<html>secret</html>", "{}", "{\"success\":true,\"data\":{\"enabled\":true}}", NewReady.Replace("today\":false", "today\":\"false\"", StringComparison.Ordinal), NewReady.Replace("\"enabled\":true", "\"enabled\":true,\"enabled\":false", StringComparison.Ordinal) })
        {
            await Test("malformed New API status blocks write", async () =>
            {
                var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", body));
                var result = await new ApiHubClient(fake).CheckInAsync(Account()); Assert(result.State is HubCheckInState.Unsupported or HubCheckInState.Failed, "unknown status accepted"); fake.Complete();
            });
        }
        foreach (var status in new[] { 401, 403 })
        {
            await Test("authentication failure blocks write " + status, async () =>
            {
                var fake = new FakeTransport(new Step("GET", "/api/user/self", null, new(status, "secret-cookie")));
                var result = await new ApiHubClient(fake).CheckInAsync(Account()); Equal(status == 401 ? HubCheckInState.LoginRequired : HubCheckInState.VerificationRequired, result.State); Assert(!result.Message.Contains("secret"), "raw error exposed"); fake.Complete();
            });
        }
        await Test("disabled site blocks write", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewReady.Replace("\"enabled\":true", "\"enabled\":false", StringComparison.Ordinal)));
            Equal(HubCheckInState.Disabled, (await new ApiHubClient(fake).CheckInAsync(Account())).State); fake.Complete();
        });
        await Test("timeout after dispatch is uncertain without replay", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewReady), Get("/api/user/self", NewIdentity),
                new("POST", "/api/user/checkin", null, null, new TimeoutException("secret-key")), Get("/api/user/self", NewIdentity), Get("/api/user/checkin", NewDone));
            var result = await new ApiHubClient(fake).CheckInAsync(Account()); Equal(HubCheckInState.Uncertain, result.State); Assert(!result.Message.Contains("secret"), "exception leaked"); fake.Complete();
        });
        await Test("cancellation before dispatch sends nothing", async () =>
        {
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); var fake = new FakeTransport();
            Equal(HubCheckInState.Cancelled, (await new ApiHubClient(fake).CheckInAsync(Account(), cancel.Token)).State); fake.Complete();
        });
        await Test("Pro exact routes and success DTO", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/redeem/checkin", null, ProAward), Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProDone));
            Equal(HubCheckInState.Succeeded, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-pro"))).State); fake.Complete();
        });
        await Test("Pro invalid bounds do not authorize POST", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady.Replace("\"reward_max\":1", "\"reward_max\":-1", StringComparison.Ordinal)));
            Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-pro"))).State); fake.Complete();
        });
        await Test("Veloera requires independent enable switch", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/status", """{"success":true,"data":{"check_in_enabled":false}}"""));
            Equal(HubCheckInState.Disabled, (await new ApiHubClient(fake).CheckInAsync(Account("veloera"))).State); fake.Complete();
        });
        await Test("Veloera exact status and mutation routes", async () =>
        {
            const string enabled = """{"success":true,"data":{"check_in_enabled":true}}""";
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/status", enabled), Get("/api/user/check_in_status", """{"success":true,"data":{"can_check_in":true}}"""), Get("/api/user/self", NewIdentity),
                Post("/api/user/check_in", null, """{"success":true,"data":{"quota":4}}"""), Get("/api/user/self", NewIdentity), Get("/api/status", enabled), Get("/api/user/check_in_status", """{"success":true,"data":{"can_check_in":false}}"""));
            Equal(HubCheckInState.Succeeded, (await new ApiHubClient(fake).CheckInAsync(Account("veloera"))).State); fake.Complete();
        });
        await Test("user checkin rejects ambiguous completion fields", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, """{"code":0,"message":"","data":{"enabled":true,"today_checked_in":false,"checked_in_today":false,"recent_records":[]}}"""));
            Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-user"))).State); fake.Complete();
        });
        await Test("user checkin requires recognized fingerprint", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, """{"code":0,"message":"","data":{"enabled":true,"checked_in_today":false}}"""));
            Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-user"))).State); fake.Complete();
        });
        await Test("Genius user checkin readback", async () =>
        {
            const string status = """{"code":0,"message":"","data":{"enabled":true,"today_checked_in":false,"recent_records":[]}}""";
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, status), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/user/checkin", null, """{"code":0,"message":"","data":{"new_reward":true,"reward_amount":0.5}}"""), Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, status.Replace("in\":false", "in\":true", StringComparison.Ordinal)));
            Equal(HubCheckInState.Succeeded, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-user"))).State); fake.Complete();
        });
        await Test("Xiaobai sidecar exact envelope and body", async () =>
        {
            const string status = """{"ok":true,"data":{"config":{"enabled":true},"signedToday":false}}""";
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/checkin/api/status", status), Get("/api/v1/auth/me", SubIdentity),
                Post("/checkin/api/checkin", "{}", """{"ok":true,"data":{"alreadyChecked":false,"record":{"id":2,"reward_amount":"0.2"}}}"""), Get("/api/v1/auth/me", SubIdentity), Get("/checkin/api/status", status.Replace("Today\":false", "Today\":true", StringComparison.Ordinal)));
            Equal(HubCheckInState.Succeeded, (await new ApiHubClient(fake).CheckInAsync(Account("xiaobai"))).State); fake.Complete();
        });
        await Test("gateway New API displays whitelisted fields only", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", AdminIdentity), Get("/api/user/models", """{"success":true,"data":["test-model"]}"""),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[{"id":3,"name":"token","status":1,"used_quota":12,"key":"secret-token"}],"total":1}}"""),
                Get("/api/channel/?p=1&page_size=100", """{"success":true,"data":{"items":[{"id":4,"name":"channel","status":1,"type":1,"key":"secret-channel"}],"total":1}}"""), Get("/api/user/self", AdminIdentity));
            var snapshot = await new ApiHubClient(fake).ReadGatewayAsync(Account()); Equal(1, snapshot.Models.Length); Equal(1, snapshot.Tokens.Length); Equal(1, snapshot.Channels.Length); Assert(!JsonSerializer.Serialize(snapshot).Contains("secret"), "secret leaked to gateway snapshot"); fake.Complete();
        });
        await Test("New API owned token status changes only status", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/token/3", """{"success":true,"data":{"id":3,"user_id":7,"name":"token","status":1}}"""), Get("/api/user/self", NewIdentity),
                new("PUT", "/api/token/?status_only=true", "{\"id\":3,\"status\":2}", new(200, "{\"success\":true}")), Get("/api/user/self", NewIdentity), Get("/api/token/3", """{"success":true,"data":{"id":3,"user_id":7,"name":"token","status":2}}"""));
            await new ApiHubClient(fake).SetTokenEnabledAsync(Account(), "3", false); fake.Complete();
        });
        await Test("foreign token ownership blocks mutation", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", SubIdentity, true), Get("/api/v1/keys/3", """{"code":0,"message":"","data":{"id":3,"user_id":9,"name":"token","status":"active"}}"""));
            await RejectAsync(() => new ApiHubClient(fake).SetTokenEnabledAsync(Account("sub2api"), "3", false)); fake.Complete();
        });
        await Test("ordinary account cannot mutate channels", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity));
            await RejectAsync(() => new ApiHubClient(fake).SetChannelEnabledAsync(Account(), "4", false)); fake.Complete();
        });
        await Test("New API channel uses dedicated status endpoint", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", AdminIdentity), Get("/api/channel/4", """{"success":true,"data":{"id":4,"name":"channel","status":1}}"""), Get("/api/user/self", AdminIdentity),
                Post("/api/channel/4/status", "{\"status\":2}", "{\"success\":true,\"data\":true}"), Get("/api/user/self", AdminIdentity), Get("/api/channel/4", """{"success":true,"data":{"id":4,"name":"channel","status":2}}"""));
            await new ApiHubClient(fake).SetChannelEnabledAsync(Account(), "4", false); fake.Complete();
        });
        await Test("Sub2API channel disabled uses exact native state", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubAdminIdentity), Get("/api/v1/admin/channels/4", """{"code":0,"message":"","data":{"id":4,"name":"channel","status":"active"}}"""), Get("/api/v1/auth/me", SubAdminIdentity),
                new("PUT", "/api/v1/admin/channels/4", "{\"status\":\"disabled\"}", new(200, "{\"code\":0,\"message\":\"\",\"data\":{}}")), Get("/api/v1/auth/me", SubAdminIdentity), Get("/api/v1/admin/channels/4", """{"code":0,"message":"","data":{"id":4,"name":"channel","status":"disabled"}}"""));
            await new ApiHubClient(fake).SetChannelEnabledAsync(Account("sub2api"), "4", false); fake.Complete();
        });
        await Test("New API create token verifies new identity without exposing key", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":0}}"""), Get("/api/user/self", NewIdentity),
                Post("/api/token/", "{\"name\":\"fixture\",\"expired_time\":-1,\"remain_quota\":0,\"unlimited_quota\":true}", "{\"success\":true}"), Get("/api/user/self", NewIdentity),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[{"id":9,"name":"fixture","status":1,"key":"secret-token"}],"total":1}}"""));
            await new ApiHubClient(fake).CreateTokenAsync(Account(), "fixture"); fake.Complete();
        });
        await Test("create token existing name blocks duplicate", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[{"id":9,"name":"fixture","status":1}],"total":1}}"""));
            await RejectAsync(() => new ApiHubClient(fake).CreateTokenAsync(Account(), "fixture")); fake.Complete();
        });
        await Test("incomplete token list cannot authorize duplicate-sensitive create", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":101}}"""));
            await RejectAsync(() => new ApiHubClient(fake).CreateTokenAsync(Account(), "fixture")); fake.Complete();
        });
        await Test("create token uncertain failure never retries", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":0}}"""), Get("/api/user/self", NewIdentity),
                new("POST", "/api/token/", "{\"name\":\"fixture\",\"expired_time\":-1,\"remain_quota\":0,\"unlimited_quota\":true}", null, new TimeoutException("secret-token")));
            await RejectAsync(() => new ApiHubClient(fake).CreateTokenAsync(Account(), "fixture")); fake.Complete();
        });
        await Test("Sub2API create token uses returned ID for readback", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/keys?page=1&page_size=100", """{"code":0,"message":"","data":{"items":[],"total":0}}"""), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/keys", "{\"name\":\"fixture\"}", """{"code":0,"message":"","data":{"id":3,"name":"fixture","key":"secret-key"}}"""), Get("/api/v1/auth/me", SubIdentity),
                Get("/api/v1/keys/3", """{"code":0,"message":"","data":{"id":3,"name":"fixture","user_id":7,"status":"active","key":"secret-key"}}"""));
            await new ApiHubClient(fake).CreateTokenAsync(Account("sub2api"), "fixture"); fake.Complete();
        });
        await Test("Sub2API token toggle uses inactive state", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/keys/3", """{"code":0,"message":"","data":{"id":3,"user_id":7,"name":"token","status":"active"}}"""), Get("/api/v1/auth/me", SubIdentity),
                new("PUT", "/api/v1/keys/3", "{\"status\":\"inactive\"}", new(200, "{\"code\":0,\"message\":\"\",\"data\":{}}")), Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/keys/3", """{"code":0,"message":"","data":{"id":3,"user_id":7,"name":"token","status":"inactive"}}"""));
            await new ApiHubClient(fake).SetTokenEnabledAsync(Account("sub2api"), "3", false); fake.Complete();
        });
        await Test("Sub2API discovery only advances on absent route", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", "{}"));
            Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api"))).State); fake.Complete();
        });
        await Test("Sub2API discovery uses GET before choosing supported route", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), new("GET", "/api/v1/redeem/checkin/status", null, new(404, "")),
                Get(UserStatusPath, """{"code":0,"message":"","data":{"enabled":true,"today_checked_in":true,"recent_records":[]}}"""));
            Equal(HubCheckInState.AlreadyChecked, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api"))).State); fake.Complete();
        });
        await Test("auto identity recognizes Veloera public switch", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/status", """{"success":true,"data":{"check_in_enabled":true}}"""));
            var identity = await new ApiHubClient(fake).ReadIdentityAsync(Account("auto")); Equal("veloera", identity.Family); fake.Complete();
        });
        foreach (var response in new[] { new ApiHubResponse(500, "secret-server-error"), new ApiHubResponse(403, "secret-forbidden"), new ApiHubResponse(200, "{broken"), new ApiHubResponse(200, "<html>frontend</html>"), new ApiHubResponse(200, "{\"success\":true,\"data\":{\"check_in_enabled\":\"true\"}}") })
        {
            await Test("optional public status cannot discard confirmed New API identity " + response.StatusCode, async () =>
            {
                var fake = new FakeTransport(Get("/api/user/self", NewIdentity), new("GET", "/api/status", null, response));
                var identity = await new ApiHubClient(fake).ReadIdentityAsync(Account("auto")); Equal("new-api", identity.Family); Equal("7", identity.UserId); fake.Complete();
            });
        }
        await Test("optional public status network failure retains New API identity", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), new("GET", "/api/status", null, null, new IOException("secret-network-error")));
            var identity = await new ApiHubClient(fake).ReadIdentityAsync(Account("auto")); Equal("new-api", identity.Family); Equal("7", identity.UserId); fake.Complete();
        });
        await Test("optional public status cancellation remains cancellation", async () =>
        {
            using var cancel = new CancellationTokenSource();
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), new("GET", "/api/status", null, null, new OperationCanceledException(cancel.Token), () => cancel.Cancel()));
            var cancelled = false;
            try { await new ApiHubClient(fake).ReadIdentityAsync(Account("auto"), cancel.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Assert(cancelled, "optional enrichment swallowed cancellation"); fake.Complete();
        });
        await Test("auto identity authentication failure stops discovery", async () =>
        {
            var fake = new FakeTransport(new Step("GET", "/api/user/self", null, new(401, "secret-token")));
            await RejectAsync(() => new ApiHubClient(fake).ReadIdentityAsync(Account("auto"))); fake.Complete();
        });
        await Test("success response with unchanged status remains uncertain", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/redeem/checkin", null, ProAward), Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady));
            Equal(HubCheckInState.Uncertain, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-pro"))).State); fake.Complete();
        });
        await Test("changed identity after write cannot confirm success", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/redeem/checkin", null, ProAward), Get("/api/v1/auth/me", SubIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal)));
            Equal(HubCheckInState.Uncertain, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-pro"))).State); fake.Complete();
        });
        await Test("unauthorized write response reads back without replay", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady), Get("/api/v1/auth/me", SubIdentity),
                new("POST", "/api/v1/redeem/checkin", null, new(401, "secret-token")), Get("/api/v1/auth/me", SubIdentity), Get("/api/v1/redeem/checkin/status", ProReady));
            Equal(HubCheckInState.LoginRequired, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-pro"))).State); fake.Complete();
        });
        await Test("Clawhud calendar and totals authorize one checkin", async () =>
        {
            const string status = """{"code":0,"message":"","data":{"enabled":true,"checked_in_today":false,"today":"2026-12-03","timezone":"Asia/Shanghai","total_count":0,"total_amount":0}}""";
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, status), Get("/api/v1/auth/me", SubIdentity),
                Post("/api/v1/user/checkin", null, """{"code":0,"message":"","data":{"checked_in_today":true,"today_amount":0.5}}"""), Get("/api/v1/auth/me", SubIdentity), Get(UserStatusPath, status.Replace("today\":false", "today\":true", StringComparison.Ordinal)));
            Equal(HubCheckInState.Succeeded, (await new ApiHubClient(fake).CheckInAsync(Account("sub2api-user"))).State); fake.Complete();
        });
        await Test("Sub2API gateway keeps admin credentials out of summaries", async () =>
        {
            var fake = new FakeTransport(Get("/api/v1/auth/me", SubAdminIdentity), Get("/api/v1/usage/dashboard/models", """{"code":0,"message":"","data":{"models":[{"model":"fixture-model","requests":3,"actual_cost":0.2}]}}"""),
                Get("/api/v1/keys?page=1&page_size=100", """{"code":0,"message":"","data":{"items":[{"id":3,"name":"token","status":"active","quota_used":1,"quota":10,"key":"secret-key"}],"total":1}}"""),
                Get("/api/v1/admin/channels?page=1&page_size=100", """{"code":0,"message":"","data":{"items":[{"id":4,"name":"channel","status":"active","billing_model_source":"requested"}],"total":1}}"""),
                Get("/api/v1/usage/dashboard/stats", """{"code":0,"message":"","data":{"total_requests":3,"total_actual_cost":0.2}}"""),
                Get("/api/v1/admin/accounts?page=1&page_size=100", """{"code":0,"message":"","data":{"items":[{"id":5,"name":"upstream","status":"active","platform":"openai","credentials":{"access_token":"secret-credential"}}],"total":1}}"""), Get("/api/v1/auth/me", SubAdminIdentity));
            var snapshot = await new ApiHubClient(fake).ReadGatewayAsync(Account("sub2api")); Equal(2, snapshot.Channels.Length); Equal("account:5", snapshot.Channels[1].Id); Equal<bool?>(null, snapshot.Channels[1].Enabled);
            Assert(!JsonSerializer.Serialize(snapshot).Contains("secret"), "credential leaked"); fake.Complete();
        });
        await Test("gateway partial permissions retain accessible sections", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", AdminIdentity), Get("/api/user/models", """{"success":true,"data":["test-model"]}"""),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":0}}"""),
                new("GET", "/api/channel/?p=1&page_size=100", null, new(403, "secret-admin")), Get("/api/user/self", AdminIdentity));
            var snapshot = await new ApiHubClient(fake).ReadGatewayAsync(Account()); Equal(1, snapshot.Models.Length); Equal(0, snapshot.Channels.Length); Equal(1, snapshot.Notices.Length);
            Assert(!JsonSerializer.Serialize(snapshot).Contains("secret"), "error response leaked"); fake.Complete();
        });
        await Test("gateway cannot return mixed account snapshot after login switch", async () =>
        {
            var fake = new FakeTransport(Get("/api/user/self", NewIdentity), Get("/api/user/models", """{"success":true,"data":["test-model"]}"""),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":0}}"""), Get("/api/user/self", NewIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal)));
            await RejectAsync(() => new ApiHubClient(fake).ReadGatewayAsync(Account())); fake.Complete();
        });
        await Test("gateway pagination across multiple pages deduplicates and reports truncation", async () =>
        {
            string PageJson(int startId, int count, int total)
            {
                var items = string.Join(",", Enumerable.Range(startId, count).Select(id => $"{{\"id\":{id},\"name\":\"t{id}\",\"status\":1,\"used_quota\":0}}"));
                return $"{{\"success\":true,\"data\":{{\"items\":[{items}],\"total\":{total}}}}}";
            }
            var fakeMulti = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/models", """{"success":true,"data":[]}"""),
                Get("/api/token/?p=1&page_size=100", PageJson(1, 100, 150)),
                Get("/api/token/?p=2&page_size=100", PageJson(100, 51, 150)), // id=100 duplicated
                Get("/api/user/self", NewIdentity));
            var snapMulti = await new ApiHubClient(fakeMulti).ReadGatewayAsync(Account());
            Equal(150, snapMulti.Tokens.Length);
            Equal(0, snapMulti.Notices.Length);
            fakeMulti.Complete();

            var steps = new List<Step>
            {
                Get("/api/user/self", NewIdentity),
                Get("/api/user/models", """{"success":true,"data":[]}""")
            };
            for (var p = 1; p <= 10; p++)
                steps.Add(Get($"/api/token/?p={p}&page_size=100", PageJson((p - 1) * 100 + 1, 100, 1050)));
            steps.Add(Get("/api/user/self", NewIdentity));
            var fakeTruncated = new FakeTransport(steps.ToArray());
            var snapTruncated = await new ApiHubClient(fakeTruncated).ReadGatewayAsync(Account());
            Equal(1000, snapTruncated.Tokens.Length);
            Assert(snapTruncated.Notices.Any(n => n.Contains("10 页", StringComparison.Ordinal)), "missing truncation notice");
            fakeTruncated.Complete();
        });
        await Test("New API create token with custom quota and expiration", async () =>
        {
            var fake = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[],"total":0}}"""),
                Get("/api/user/self", NewIdentity),
                Post("/api/token/", "{\"name\":\"custom\",\"expired_time\":1800000000,\"remain_quota\":5000,\"unlimited_quota\":false}", "{\"success\":true}"),
                Get("/api/user/self", NewIdentity),
                Get("/api/token/?p=1&page_size=100", """{"success":true,"data":{"items":[{"id":12,"name":"custom","status":1}],"total":1}}"""));
            await new ApiHubClient(fake).CreateTokenAsync(Account(), new HubTokenCreateRequest("custom", false, 5000, 1800000000));
            fake.Complete();

            var emptyFake = new FakeTransport();
            await RejectAsync(() => new ApiHubClient(emptyFake).CreateTokenAsync(Account(), new HubTokenCreateRequest("bad", false, -1, -1)));
            emptyFake.Complete();
        });
        await Test("New API and Sub2API delete token verifies ownership and readback", async () =>
        {
            var fakeNew = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/token/3", """{"success":true,"data":{"id":3,"user_id":7,"name":"t3","status":1}}"""),
                Get("/api/user/self", NewIdentity),
                new("DELETE", "/api/token/3", null, new(200, "{\"success\":true}")),
                Get("/api/user/self", NewIdentity),
                new("GET", "/api/token/3", null, new(404, "")));
            await new ApiHubClient(fakeNew).DeleteTokenAsync(Account(), "3");
            fakeNew.Complete();

            var fakeForeign = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/token/3", """{"success":true,"data":{"id":3,"user_id":99,"name":"t3","status":1}}"""));
            await RejectAsync(() => new ApiHubClient(fakeForeign).DeleteTokenAsync(Account(), "3"));
            fakeForeign.Complete();

            var fakeSub = new FakeTransport(
                Get("/api/v1/auth/me", SubIdentity),
                Get("/api/v1/keys/3", """{"code":0,"message":"","data":{"id":3,"user_id":7,"name":"t3","status":"active"}}"""),
                Get("/api/v1/auth/me", SubIdentity),
                new("DELETE", "/api/v1/keys/3", null, new(200, "{\"code\":0,\"message\":\"\",\"data\":{}}")),
                Get("/api/v1/auth/me", SubIdentity),
                new("GET", "/api/v1/keys/3", null, new(404, "")));
            await new ApiHubClient(fakeSub).DeleteTokenAsync(Account("sub2api"), "3");
            fakeSub.Complete();
        });
        await Test("New API channel test requires admin and returns latency", async () =>
        {
            var fakeUser = new FakeTransport(Get("/api/user/self", NewIdentity));
            await RejectAsync(() => new ApiHubClient(fakeUser).TestChannelAsync(Account(), "4"));
            fakeUser.Complete();

            var fakeAdmin = new FakeTransport(
                Get("/api/user/self", AdminIdentity),
                Get("/api/channel/test/4", """{"success":true,"message":"","time":0.123}"""));
            var result = await new ApiHubClient(fakeAdmin).TestChannelAsync(Account(), "4");
            Assert(result.Contains("123 ms", StringComparison.Ordinal), "unexpected channel test result: " + result);
            fakeAdmin.Complete();
        });
        await Test("New API redeem code succeeds and never replays or leaks key on uncertain error", async () =>
        {
            var fakeOk = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/self", NewIdentity),
                Post("/api/user/topup", "{\"key\":\"redeem-secret-code\"}", """{"success":true,"message":"","data":500}"""));
            var msg = await new ApiHubClient(fakeOk).RedeemCodeAsync(Account(), "redeem-secret-code");
            Assert(msg.Contains("500", StringComparison.Ordinal) && !msg.Contains("redeem-secret-code", StringComparison.Ordinal), "unexpected redeem message");
            fakeOk.Complete();

            var fakeErr = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/self", NewIdentity),
                new("POST", "/api/user/topup", "{\"key\":\"redeem-secret-code\"}", null, new TimeoutException("redeem-secret-code")));
            IOException? caught = null;
            try { await new ApiHubClient(fakeErr).RedeemCodeAsync(Account(), "redeem-secret-code"); }
            catch (IOException ex) { caught = ex; }
            Assert(caught is not null && !caught.Message.Contains("redeem-secret-code", StringComparison.Ordinal), "redeem error leaked key or did not throw");
            fakeErr.Complete();
        });
        await Test("Sub2API site without checkin routes (sub.omniai.cc shape) returns Unsupported without POST", async () =>
        {
            var account = Account("auto");
            var fake = new FakeTransport(
                new("GET", "/api/user/self", null, new(404, "")),
                Get("/api/v1/auth/me", SubIdentity),
                new("GET", "/api/v1/redeem/checkin/status", null, new(404, "")),
                new("GET", UserStatusPath, null, new(404, "")),
                new("GET", "/checkin/api/status", null, new(404, "")),
                new("GET", "/api/checkin/status", null, new(404, "")));
            var result = await new ApiHubClient(fake).CheckInAsync(account);
            Equal(HubCheckInState.Unsupported, result.State);
            fake.Complete();
        });
        await Test("AutoCheckIn enforces EarliestCheckInHour (AnyRouter >= 08:00) and RequireReloginBeforeCheckIn (AgentRouter)", async () =>
        {
            new HubAccount { Name = "ok0", BaseUrl = "https://example.invalid", EarliestCheckInHour = 0 }.Validate();
            new HubAccount { Name = "ok23", BaseUrl = "https://example.invalid", EarliestCheckInHour = 23 }.Validate();
            var rejectedLow = false;
            try { new HubAccount { Name = "bad", BaseUrl = "https://example.invalid", EarliestCheckInHour = -1 }.Validate(); } catch (InvalidDataException) { rejectedLow = true; }
            var rejectedHigh = false;
            try { new HubAccount { Name = "bad", BaseUrl = "https://example.invalid", EarliestCheckInHour = 24 }.Validate(); } catch (InvalidDataException) { rejectedHigh = true; }
            Assert(rejectedLow && rejectedHigh, "EarliestCheckInHour bounds not enforced");

            var anyRouter = new HubAccount { Name = "AnyRouter", BaseUrl = "https://anyrouter.invalid", Family = "new-api", UserId = "7", EarliestCheckInHour = 8 };
            var agentRouter = new HubAccount { Name = "AgentRouter", BaseUrl = "https://agentrouter.invalid", Family = "new-api", UserId = "7", RequireReloginBeforeCheckIn = true };

            var localZone = TimeZoneInfo.Local;
            var morningBefore8 = new DateTimeOffset(2026, 12, 4, 7, 59, 0, localZone.GetUtcOffset(new DateTime(2026, 12, 4, 7, 59, 0)));
            var morningAt8 = new DateTimeOffset(2026, 12, 4, 8, 0, 0, localZone.GetUtcOffset(new DateTime(2026, 12, 4, 8, 0, 0)));

            var calls = new List<Guid>();
            using var scheduler = new ApiHubAutoCheckInScheduler(
                () => [anyRouter, agentRouter],
                (acc, _) =>
                {
                    calls.Add(acc.Id);
                    if (acc.Id == agentRouter.Id)
                        return Task.FromResult(new HubCheckInResult(HubCheckInState.LoginRequired, "登录已失效"));
                    return Task.FromResult(new HubCheckInResult(HubCheckInState.Succeeded, "签到成功，已回读确认。", "2"));
                });

            var batchBefore8 = await scheduler.RunOnceAsync(morningBefore8);
            Equal(1, batchBefore8.Attempted);
            Equal(0, batchBefore8.Succeeded);
            Equal(1, batchBefore8.Failed);
            Assert(!calls.Contains(anyRouter.Id), "AnyRouter checked in before 08:00");
            Assert(anyRouter.LastStatus.Contains("08:00", StringComparison.Ordinal), "AnyRouter pre-08:00 status missing: " + anyRouter.LastStatus);
            Assert(agentRouter.LastStatus.Contains("登出重登", StringComparison.Ordinal), "AgentRouter relogin prompt missing: " + agentRouter.LastStatus);

            calls.Clear();
            var batchAt8 = await scheduler.RunOnceAsync(morningAt8);
            Equal(2, batchAt8.Attempted);
            Equal(1, batchAt8.Succeeded);
            Assert(calls.Contains(anyRouter.Id), "AnyRouter did not check in at 08:00");
            Assert(anyRouter.LastStatus.Contains("签到成功", StringComparison.Ordinal), "AnyRouter post-08:00 status unexpected: " + anyRouter.LastStatus);
        });
        await Test("SiteDiscovery probes local New API, Veloera and Sub2API endpoints cleanly", async () =>
        {
            using var listener = new System.Net.HttpListener();
            using var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            var prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(prefix);
            listener.Start();
            var serveTask = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    var ctx = await listener.GetContextAsync();
                    var path = ctx.Request.Url!.AbsolutePath;
                    var body = path == "/api/status"
                        ? """{"success":true,"data":{"system_name":"FixtureVeloera","version":"1.0","check_in_enabled":true}}"""
                        : "{}";
                    var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = path == "/api/status" ? 200 : 404;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
            var acc = new HubAccount { Name = "probe-local", BaseUrl = prefix.TrimEnd('/'), Family = "auto" };
            var probe = await ApiHubSiteDiscovery.ProbeSiteAsync(acc);
            Equal("veloera", probe.DetectedFamily);
            Assert(probe.Reachable && probe.Summary.Contains("FixtureVeloera", StringComparison.Ordinal), "unexpected probe summary: " + probe.Summary);
            listener.Stop();
        });
        await Test("New API challenge headers and verify text map to VerificationRequired", async () =>
        {
            var fakeCf = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                new("GET", "/api/user/checkin", null, new(200, "<html>challenge</html>", VerificationChallenge: true)));
            Equal(HubCheckInState.VerificationRequired, (await new ApiHubClient(fakeCf).CheckInAsync(Account())).State);
            fakeCf.Complete();

            var fakeTurnstile = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/checkin", """{"success":false,"message":"Please verify you are human"}"""));
            Equal(HubCheckInState.VerificationRequired, (await new ApiHubClient(fakeTurnstile).CheckInAsync(Account())).State);
            fakeTurnstile.Complete();
        });
        await Test("New API already-checked message on POST and zero quota_awarded observed delta", async () =>
        {
            var fakeAlready = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/checkin", NewReady),
                Get("/api/user/self", NewIdentity),
                Post("/api/user/checkin", null, """{"success":false,"message":"今日已签到"}"""),
                Get("/api/user/self", NewIdentity),
                Get("/api/user/checkin", NewDone));
            var alreadyRes = await new ApiHubClient(fakeAlready).CheckInAsync(Account());
            Equal(HubCheckInState.AlreadyChecked, alreadyRes.State);
            fakeAlready.Complete();

            var afterIdentity = """{"success":true,"data":{"id":7,"username":"alice","role":1,"quota":5250,"used_quota":170,"request_count":5}}""";
            var fakeDelta = new FakeTransport(
                Get("/api/user/self", NewIdentity),
                Get("/api/user/checkin", NewReady),
                Get("/api/user/self", NewIdentity),
                Post("/api/user/checkin", null, """{"success":true,"data":{"quota_awarded":0,"checkin_date":"2026-12-04"}}"""),
                Get("/api/user/self", afterIdentity),
                Get("/api/user/checkin", NewDone));
            var deltaRes = await new ApiHubClient(fakeDelta).CheckInAsync(Account());
            Equal(HubCheckInState.Succeeded, deltaRes.State);
            // (5250 - 5000) + (170 - 120) = 300
            Equal("300", deltaRes.Reward);
            Assert(deltaRes.Message.Contains("5250", StringComparison.Ordinal), "after-balance summary missing from check-in message: " + deltaRes.Message);
            fakeDelta.Complete();
        });
        await RunChatflowsAsync(Test);
        Console.WriteLine($"API hub protocol checks: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static string UserStatusPath => "/api/v1/user/checkin/status?timezone=" + Uri.EscapeDataString(TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : TimeZoneInfo.Local.Id);
    private static HubAccount Account(string family = "new-api") => new() { Name = "fixture", BaseUrl = "https://fixture.invalid", Family = family, UserId = "7" };
    private static Step Get(string path, string body, bool sub = false) => new("GET", sub ? "/api/v1/auth/me" : path, null, new(200, body));
    private static Step Post(string path, string? body, string response) => new("POST", path, body, new(200, response));
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Equal<T>(T expected, T actual) { Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"expected {expected}; got {actual}"); }
    private static async Task RejectAsync(Func<Task> action) { try { await action(); } catch (IOException) { return; } throw new InvalidOperationException("mutation accepted"); }
    private sealed record Step(string Method, string Path, string? Body, ApiHubResponse? Response, Exception? Error = null, Action? OnRequest = null);
    private sealed class FakeTransport(params Step[] steps) : IApiHubTransport
    {
        private int position;
        private int unexpected;
        public Task<ApiHubResponse> SendAsync(HubAccount account, string method, string path, string? body, CancellationToken ct = default)
        {
            if (position >= steps.Length) { unexpected++; throw new InvalidOperationException("unexpected request: " + method + " " + path); }
            var step = steps[position++];
            if (step.Method != method || step.Path != path || step.Body != body) unexpected++;
            Equal(step.Method, method); Equal(step.Path, path); Equal(step.Body, body);
            step.OnRequest?.Invoke();
            return step.Error is { } error ? Task.FromException<ApiHubResponse>(error) : Task.FromResult(step.Response!);
        }
        public void Complete() { Equal(0, unexpected); Equal(steps.Length, position); }
    }
}
