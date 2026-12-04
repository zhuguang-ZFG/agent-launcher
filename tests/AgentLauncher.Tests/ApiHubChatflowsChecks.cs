using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static partial class ApiHubProtocolChecks
{
    private static async Task RunChatflowsAsync(Func<string, Func<Task>, Task> test)
    {
        var now = new DateTimeOffset(2026, 12, 4, 6, 0, 0, TimeSpan.Zero);
        var china = now.ToOffset(TimeSpan.FromHours(8));
        var day = DateOnly.FromDateTime(china.DateTime).AddDays(china.Hour < 12 ? -1 : 0);
        string Status(bool done, int offset = 0, bool invalidReset = false) => JsonSerializer.Serialize(new
        {
            code = 0, message = "", data = new
            {
                can_checkin = !done, period_key = day.AddDays(offset).ToString("yyyy-MM-dd"), balance = 572.25m,
                next_reset_at = new DateTimeOffset(day.AddDays(offset + 1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(8)).AddMinutes(invalidReset ? 1 : 0),
                checked_in_at = done ? now.ToString("O") : null
            }
        });
        Step IdentityStep() => Get("/api/v1/auth/me", SubIdentity);
        Step StatusStep(bool done, int offset = 0) => Get("/api/checkin/status", Status(done, offset));
        const string award = """{"code":0,"message":"","data":{"amount":50}}""";
        await test("Chatflows noon period: one empty POST and authenticated readback", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), StatusStep(false), IdentityStep(), Post("/api/checkin", null, award), IdentityStep(), StatusStep(true));
            var result = await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"));
            Equal(HubCheckInState.Succeeded, result.State); Equal("50 credit", result.Reward); fake.Complete();
        });
        await test("Chatflows already checked sends no mutation", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), StatusStep(true));
            Equal(HubCheckInState.AlreadyChecked, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        foreach (var statusCode in new[] { 200, 409 })
            await test("Chatflows duplicate response requires readback " + statusCode, async () =>
            {
                var fake = new FakeTransport(IdentityStep(), StatusStep(false), IdentityStep(),
                    new("POST", "/api/checkin", null, new(statusCode, """{"code":409,"message":"already checked"}""")), IdentityStep(), StatusStep(true));
                Equal(HubCheckInState.AlreadyChecked, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
            });
        foreach (var offset in new[] { -1, 1 })
            await test("Chatflows stale or future period blocks POST " + offset, async () =>
            {
                var fake = new FakeTransport(IdentityStep(), StatusStep(false, offset));
                Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
            });
        await test("Chatflows incorrect noon boundary blocks POST", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), Get("/api/checkin/status", Status(false, invalidReset: true)));
            Equal(HubCheckInState.Unsupported, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        await test("Chatflows changed login blocks POST", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), StatusStep(false), Get("/api/v1/auth/me", SubIdentity.Replace("\"id\":7", "\"id\":8", StringComparison.Ordinal)));
            Equal(HubCheckInState.LoginRequired, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        await test("Chatflows response loss remains uncertain and never repeats POST", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), StatusStep(false), IdentityStep(),
                new("POST", "/api/checkin", null, null, new TimeoutException("secret-must-not-leak")), IdentityStep(), StatusStep(true));
            var result = await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"));
            Equal(HubCheckInState.Uncertain, result.State); Assert(!result.Message.Contains("secret", StringComparison.Ordinal), "Secret exposed."); fake.Complete();
        });
        await test("Chatflows changed period after submit cannot report success", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), StatusStep(false), IdentityStep(), Post("/api/checkin", null, award), IdentityStep(), StatusStep(true, 1));
            Equal(HubCheckInState.Uncertain, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        await test("Chatflows envelope does not require an undocumented message field", async () =>
        {
            var fake = new FakeTransport(IdentityStep(), Get("/api/checkin/status", Status(true).Replace("\"message\":\"\",", "", StringComparison.Ordinal)));
            Equal(HubCheckInState.AlreadyChecked, (await new ApiHubClient(fake, () => now).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        await test("Chatflows noon crossing during identity check stops before POST", async () =>
        {
            var clock = now;
            var fake = new FakeTransport(IdentityStep(), StatusStep(false), IdentityStep() with { OnRequest = () => clock = new DateTimeOffset(2026, 12, 5, 4, 0, 0, TimeSpan.Zero) });
            Equal(HubCheckInState.Failed, (await new ApiHubClient(fake, () => clock).CheckInAsync(Account("sub2api-chatflows"))).State); fake.Complete();
        });
        await test("Chatflows automatic schedule deduplicates noon periods across midnight", async () =>
        {
            var account = Account("auto"); var calls = 0;
            var firstEnd = new DateTimeOffset(2026, 12, 5, 4, 0, 0, TimeSpan.Zero);
            await using var scheduler = new ApiHubAutoCheckInScheduler(() => new[] { account }, (_, _) =>
            {
                calls++; return Task.FromResult(new HubCheckInResult(HubCheckInState.AlreadyChecked, "当前站点周期已签到。", PeriodEndsAt: firstEnd.AddDays(calls - 1)));
            });
            await scheduler.RunOnceAsync(now);
            await scheduler.RunOnceAsync(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero)); Equal(1, calls);
            await scheduler.RunOnceAsync(firstEnd); Equal(2, calls);
            var saved = JsonSerializer.Deserialize<HubAccount>(JsonSerializer.Serialize(account))!;
            Equal(firstEnd.AddDays(1), saved.CheckInPeriodEndsAt);
            Equal(1, ApiHubAccountAggregator.Summarize([saved], firstEnd.AddHours(1)).SucceededToday);
        });
    }
}
