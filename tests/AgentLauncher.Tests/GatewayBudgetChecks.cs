using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class GatewayBudgetChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("H2.4 missing price and missing usage never become a free request", () =>
        {
            var now = DateTimeOffset.Now;
            var policy = new GatewayBudgetPolicy { DailyUsdLimit = 10m };
            var unknownPrice = GatewayBudgetGuard.EvaluateDailyBudget([new(now, "openai", "custom-model", "fixture", 200, 1, 10, 5, null)], null, policy, now);
            Require(!unknownPrice.Allowed && !unknownPrice.IsCostKnown, "Missing model price must block a USD budget.");
            var unknownUsage = GatewayBudgetGuard.EvaluateDailyBudget([new(now, "openai", "custom-model", "fixture", 200, 1, null, null, null)], [new("custom-model", 1, 2)], policy, now);
            Require(!unknownUsage.Allowed && !unknownUsage.IsUsageKnown, "Missing usage must block a budget.");
            var denied = GatewayBudgetGuard.EvaluateDailyBudget([new(now, "openai", "custom-model", "budget-guard", 429, 1, null, null, "budget_exceeded")], null, policy, now);
            Require(denied.Allowed && denied.UsedTokensToday == 0, "Local refusals must not count as submitted requests.");
        });

        test("H2.4 persisted accounting survives restart, pending work and bounded daily rollover", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-gateway-ledger-" + Guid.NewGuid().ToString("N"));
            var today = DateTimeOffset.Now;
            var policy = new GatewayBudgetPolicy { DailyTokenLimit = 20, Pricing = [new("model", 1m, 2m)] };
            var ledger = new GatewayUsageLedgerStore(root);
            var pending = ledger.BeginRequest("model", policy, today);
            Require(!new GatewayUsageLedgerStore(root).GetStatus(policy, today).Allowed, "Unsettled request must survive restart.");
            ledger.CompleteRequest(pending, new(today, "openai", "model", "fixture", 200, 1, 10, 10, null));
            var restored = new GatewayUsageLedgerStore(root).GetStatus(policy, today);
            Require(!restored.Allowed && restored.UsedTokensToday == 20 && restored.EstimatedUsdToday == 0.00003m, "Restart lost cumulative accounting.");
            for (var day = 1; day < 70; day++)
            {
                var at = today.AddDays(day);
                var id = ledger.BeginRequest("model", policy, at);
                ledger.CompleteRequest(id, new(at, "openai", "model", "fixture", 200, 1, 1, 1, null));
            }
            Require(new FileInfo(Path.Combine(root, "gateway-usage-ledger.json")).Length < 40000, "Daily accounting must remain bounded.");
            Require(!ledger.GetStatus(policy, today).Allowed, "Clock rollback must not reuse an archived budget day.");
        });

        test("H2.4 ledger failure blocks submission and reconciliation preserves known totals", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-gateway-ledger-failure-" + Guid.NewGuid().ToString("N"));
            var ledger = new GatewayUsageLedgerStore(root);
            var policy = new GatewayBudgetPolicy { DailyTokenLimit = 100 };
            var id = ledger.BeginRequest("model", policy);
            ledger.CompleteRequest(id, new(DateTimeOffset.Now, "openai", "model", "fixture", 200, 1, 10, null, null));
            Require(!ledger.GetStatus(policy).Allowed, "Partial usage was treated as complete.");
            ExpectInvalid(() => ledger.ReconcileToday(0, 0, 0));
            ledger.ReconcileToday(10, 20, 0.01m);
            Require(ledger.GetStatus(policy).Allowed && ledger.GetStatus(policy).UsedTokensToday == 30, "Verified totals did not unblock accounting.");
            File.WriteAllText(Path.Combine(root, "gateway-usage-ledger.json"), "{}");
            Require(!ledger.GetStatus(policy).Allowed, "Corrupt ledger must fail closed.");
            ExpectInvalid(() => ledger.BeginRequest("model", policy));
        });

        test("H2.4 daily token budget trips at limit and allows below limit", () =>
        {
            var now = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.FromHours(8));
            var logs = new[]
            {
                new HubUsageLogEntry(now.AddHours(-2), "openai", "gpt-4o", "primary", 200, 100, 600, 400, null),
                new HubUsageLogEntry(now.AddHours(-1), "openai", "gpt-4o", "primary", 200, 120, 300, 200, null)
            };

            var underPolicy = new GatewayBudgetPolicy { DailyTokenLimit = 2000 };
            var underStatus = GatewayBudgetGuard.EvaluateDailyBudget(logs, null, underPolicy, now);
            Require(underStatus.Allowed && !underStatus.IsTripped, "should allow when under token limit");
            Require(underStatus.UsedTokensToday == 1500, $"expected 1500 tokens, got {underStatus.UsedTokensToday}");

            var exactPolicy = new GatewayBudgetPolicy { DailyTokenLimit = 1500 };
            var exactStatus = GatewayBudgetGuard.EvaluateDailyBudget(logs, null, exactPolicy, now);
            Require(!exactStatus.Allowed && exactStatus.IsTripped, "should trip when token limit is reached");
            Require(exactStatus.UsedTokensToday == 1500, "expected 1500 tokens");
        });

        test("H2.4 daily USD budget trips at limit and ignores yesterday logs", () =>
        {
            var localOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 3, 12, 0, 0));
            var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, localOffset);
            var yesterday = now.AddDays(-1);

            var logs = new[]
            {
                new HubUsageLogEntry(yesterday, "openai", "gpt-4o", "primary", 200, 100, 10_000_000, 5_000_000, null),
                new HubUsageLogEntry(now.AddMinutes(-30), "openai", "gpt-4o", "primary", 200, 100, 1_000_000, 500_000, null)
            };
            var pricing = new[]
            {
                new HubModelPricing("gpt-4o", 2.00m, 10.00m)
            };

            // Today's cost: 1M * 2.00 + 0.5M * 10.00 = 7.00 USD (yesterday's 70.00 USD must be ignored)
            var allowPolicy = new GatewayBudgetPolicy { DailyUsdLimit = 10.00m };
            var allowStatus = GatewayBudgetGuard.EvaluateDailyBudget(logs, pricing, allowPolicy, now);
            Require(allowStatus.Allowed && !allowStatus.IsTripped, "yesterday logs must not trip today's budget");
            Require(allowStatus.UsedTokensToday == 1_500_000, $"expected 1500000 tokens today, got {allowStatus.UsedTokensToday}");
            Require(allowStatus.EstimatedUsdToday == 7.00m, $"expected 7.00m today, got {allowStatus.EstimatedUsdToday}");

            var tripPolicy = new GatewayBudgetPolicy { DailyUsdLimit = 7.00m };
            var tripStatus = GatewayBudgetGuard.EvaluateDailyBudget(logs, pricing, tripPolicy, now);
            Require(!tripStatus.Allowed && tripStatus.IsTripped, "should trip when USD limit is reached");

            // Missing configured prices must stop spending without inventing a vendor price.
            var fallbackStatus = GatewayBudgetGuard.EvaluateDailyBudget(logs, null, tripPolicy, now);
            Require(!fallbackStatus.IsCostKnown && fallbackStatus.EstimatedUsdToday == 0m, "missing prices must remain explicitly unknown");
            Require(!fallbackStatus.Allowed && fallbackStatus.IsTripped && fallbackStatus.ErrorCode == "budget_accounting_unknown", "unknown USD cost must stop budgeted inference");
        });

        test("H2.4 rejected upstream calls do not freeze the day and missing records still do", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-gateway-ledger-reject-" + Guid.NewGuid().ToString("N"));
            var policy = new GatewayBudgetPolicy { DailyTokenLimit = 100, Pricing = [new("model", 1m, 1m)] };
            var ledger = new GatewayUsageLedgerStore(root);
            var rejected = ledger.BeginRequest("model", policy);
            ExpectInvalid(() => ledger.BeginRequest("model", policy));
            ledger.CompleteRequest(rejected, new(DateTimeOffset.Now, "openai", "model", "fixture", 429, 1, null, null, "http_429"));
            var status = ledger.GetStatus(policy);
            Require(status.Allowed && status.UsedTokensToday == 0, "Rejected upstream call froze or billed the day.");
            var missing = ledger.BeginRequest("model", policy);
            ledger.CompleteRequest(missing, null);
            Require(!ledger.GetStatus(policy).Allowed, "A completion without a usage record was treated as known.");
        });

        test("H2.4 policy validation bounds", () =>
        {
            ExpectInvalid(() => new GatewayBudgetPolicy { DailyTokenLimit = 0 }.Validate());
            ExpectInvalid(() => new GatewayBudgetPolicy { DailyTokenLimit = -10 }.Validate());
            ExpectInvalid(() => new GatewayBudgetPolicy { DailyUsdLimit = 0m }.Validate());
            ExpectInvalid(() => new GatewayBudgetPolicy { DailyUsdLimit = -1.5m }.Validate());
            ExpectInvalid(() => new GatewayBudgetPolicy { CooldownSecondsOn429 = 0 }.Validate());
            ExpectInvalid(() => new GatewayBudgetPolicy { CooldownSecondsOn429 = 86401 }.Validate());

            new GatewayBudgetPolicy { DailyTokenLimit = 1, DailyUsdLimit = 0.01m, CooldownSecondsOn429 = 60 }.Validate();
        });

        test("H2.4 429 failover upstream selection skips disabled, failed429, and cooled-down upstreams", () =>
        {
            var disabled = new HubUpstream { Id = Guid.NewGuid(), Name = "disabled", BaseUrl = "https://a.example.invalid", EncryptedApiKey = "k", Enabled = false, Models = new() { ["m"] = "m" } };
            var failed429 = new HubUpstream { Id = Guid.NewGuid(), Name = "failed429", BaseUrl = "https://b.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };
            var cooledByState = new HubUpstream { Id = Guid.NewGuid(), Name = "cooled-state", BaseUrl = "https://c.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };
            var cooledByTime = new HubUpstream { Id = Guid.NewGuid(), Name = "cooled-time", BaseUrl = "https://d.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };
            var healthy = new HubUpstream { Id = Guid.NewGuid(), Name = "healthy", BaseUrl = "https://e.example.invalid", EncryptedApiKey = "k", Enabled = true, Models = new() { ["m"] = "m" } };

            var healthMap = new Dictionary<Guid, HubUpstreamHealth>
            {
                [failed429.Id] = new(failed429.Id, failed429.Name, "Healthy", 0, 50, null, ""),
                [cooledByState.Id] = new(cooledByState.Id, cooledByState.Name, "Cooldown", 1, 50, null, "429"),
                [cooledByTime.Id] = new(cooledByTime.Id, cooledByTime.Name, "Healthy", 1, 50, DateTimeOffset.UtcNow.AddMinutes(2), "429"),
                [healthy.Id] = new(healthy.Id, healthy.Name, "Healthy", 0, 80, null, "")
            };

            var selected = GatewayBudgetGuard.SelectNextAvailableUpstream(
                [disabled, failed429, cooledByState, cooledByTime, healthy],
                healthMap,
                failed429.Id);
            Require(selected is not null && selected.Id == healthy.Id, "expected healthy fallback upstream");

            var none = GatewayBudgetGuard.SelectNextAvailableUpstream(
                [disabled, failed429, cooledByState, cooledByTime],
                healthMap,
                failed429.Id);
            Require(none is null, "expected null when no healthy upstream remains");
        });
    }

    private static void ExpectInvalid(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("expected InvalidDataException");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
