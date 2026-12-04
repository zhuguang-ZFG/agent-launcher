using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubAdvancedChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("PA HubCheckInWindowPolicy schedules deterministically within window and validates bounds", CheckInWindowPolicyChecks);
        test("PA auto check-in UTC window gates real scheduler, deduplicates across midnight and cancels waiting", () => CheckInWindowSchedulerAsync().GetAwaiter().GetResult());
        test("PA ApiHubBundleTransfer roundtrips encrypted bundle and strips all secrets", BundleTransferRoundtripAndSecretStripping);
        test("PA ApiHubBundleTransfer rejects wrong passphrase, tampered ciphertext, and short passphrases", BundleTransferRejectionChecks);
        test("PA ApiHubBundleTransfer strips multi-client and MCP secrets and merges only valid metadata", BundleMetadataMerge);
        test("PA ApiHubBundleTransfer.ParseQuotaBalance extracts New API and Sub2API quotas without tokens", ParseQuotaBalanceChecks);
        test("PA ApiHubBundleTransfer translates OpenAI request to Anthropic and Anthropic response to OpenAI", CrossProtocolReverseTranslationChecks);
    }

    private static void CheckInWindowPolicyChecks()
    {
        var policy = new HubCheckInWindowPolicy
        {
            WindowStart = new TimeSpan(8, 0, 0),
            WindowEnd = new TimeSpan(10, 0, 0),
            JitterMinutes = 20
        };
        policy.Validate();

        var morning = new DateTimeOffset(2026, 12, 3, 6, 0, 0, TimeSpan.Zero);
        var first = policy.NextScheduledUtc(morning, seed: 42);
        var second = policy.NextScheduledUtc(morning, seed: 42);
        Assert(first == second, "Same seed and timestamp did not produce deterministic schedule.");
        Assert(first > morning && first.Offset == TimeSpan.Zero, "Scheduled time must be in UTC and after now.");
        Assert(first.TimeOfDay >= policy.WindowStart && first.TimeOfDay < policy.WindowEnd, "Scheduled time fell outside daily window.");
        Assert(first.TimeOfDay <= policy.WindowStart + TimeSpan.FromMinutes(policy.JitterMinutes), "Jitter exceeded configured maximum.");

        var otherSeed = policy.NextScheduledUtc(morning, seed: 999);
        Assert(otherSeed != first, "Different seeds produced identical jitter.");

        var afterWindow = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var tomorrow = policy.NextScheduledUtc(afterWindow, seed: 42);
        Assert(tomorrow.Date == new DateTime(2026, 12, 4), "Expected schedule to advance to next day after window passed.");

        var zeroJitter = new HubCheckInWindowPolicy { WindowStart = new TimeSpan(9, 30, 0), WindowEnd = new TimeSpan(10, 0, 0), JitterMinutes = 0 };
        var exact = zeroJitter.NextScheduledUtc(morning, seed: 123);
        Assert(exact.TimeOfDay == new TimeSpan(9, 30, 0), "Zero jitter should schedule at exact WindowStart.");

        var overnight = new HubCheckInWindowPolicy { WindowStart = TimeSpan.FromHours(22), WindowEnd = TimeSpan.FromHours(2), JitterMinutes = 0 };
        Assert(overnight.IsEligibleUtc(new(2026, 12, 4, 1, 0, 0, TimeSpan.Zero), 1), "Cross-midnight window rejected after midnight.");
        Assert(!overnight.IsEligibleUtc(new(2026, 12, 4, 2, 0, 0, TimeSpan.Zero), 1), "Exclusive window end was accepted.");
        Assert(overnight.NextScheduledUtc(new(2026, 12, 4, 1, 0, 0, TimeSpan.Zero), 1) == new DateTimeOffset(2026, 12, 4, 22, 0, 0, TimeSpan.Zero), "Overnight next schedule skipped a day.");
        AssertThrows<InvalidDataException>(() => new HubCheckInWindowPolicy { WindowStart = TimeSpan.FromHours(10), WindowEnd = TimeSpan.FromHours(10) }.Validate(), "Empty window should fail validation.");
        AssertThrows<InvalidDataException>(() => new HubCheckInWindowPolicy { JitterMinutes = 61 }.Validate(), "Jitter > 60 should fail validation.");
        AssertThrows<InvalidDataException>(() => new HubCheckInWindowPolicy { JitterMinutes = -1 }.Validate(), "Negative jitter should fail validation.");
    }

    private static async Task CheckInWindowSchedulerAsync()
    {
        var account = new HubAccount { Name = "fixture", BaseUrl = "https://fixture.invalid" };
        var window = new HubCheckInWindowPolicy { WindowStart = TimeSpan.FromHours(22), WindowEnd = TimeSpan.FromHours(2), JitterMinutes = 0 };
        var calls = 0;
        await using var scheduler = new ApiHubAutoCheckInScheduler(() => [account], (_, _) =>
        {
            calls++; return Task.FromResult(new HubCheckInResult(HubCheckInState.Succeeded, "Succeeded"));
        }, windowPolicyProvider: () => window);
        await scheduler.RunOnceAsync(new DateTimeOffset(2026, 12, 4, 21, 59, 0, TimeSpan.Zero));
        Assert(calls == 0, "Scheduler submitted outside UTC window.");
        await scheduler.RunOnceAsync(new DateTimeOffset(2026, 12, 4, 22, 1, 0, TimeSpan.Zero));
        await scheduler.RunOnceAsync(new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.Zero));
        Assert(calls == 1, "Scheduler repeated successful check-in after midnight in same window.");
        await scheduler.RunOnceAsync(new DateTimeOffset(2026, 12, 5, 22, 1, 0, TimeSpan.Zero));
        Assert(calls == 2, "New UTC window did not permit next check-in.");
        await scheduler.StartAsync(TimeSpan.FromDays(1), runImmediately: false);
        Assert(scheduler.IsRunning, "Window scheduler did not enter waiting state.");
        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert(!scheduler.IsRunning && calls == 2, "Disabling window scheduler left a waiting or submitted task.");
    }

    private static void BundleTransferRoundtripAndSecretStripping()
    {
        const string accessSecret = "dpapi-access-key-secret-001";
        const string upstreamSecret = "dpapi-upstream-key-secret-002";
        const string profileSecret = "dpapi-profile-key-secret-003";
        const string passphrase = "strong-passphrase-2026";

        var state = new ApiHubState
        {
            Accounts =
            [
                new HubAccount
                {
                    Name = "Main Site",
                    BaseUrl = "https://hub.example.com",
                    Family = "new-api",
                    UserId = "101",
                    UserName = "alice"
                }
            ],
            LocalGateway = new HubLocalGatewaySettings
            {
                Port = 18473,
                EncryptedAccessKey = accessSecret,
                Upstreams =
                [
                    new HubUpstream
                    {
                        Name = "primary-openai",
                        BaseUrl = "https://api.openai.com",
                        EncryptedApiKey = upstreamSecret,
                        Protocol = "openai",
                        AuthMode = "bearer",
                        Models = new() { ["claude-sonnet"] = "gpt-4o" }
                    }
                ]
            },
            ClientProfiles =
            [
                new HubClientProfile
                {
                    Name = "Direct Claude",
                    UseLocalGateway = false,
                    BaseUrl = "https://claude.example.com",
                    EncryptedApiKey = profileSecret,
                    Model = "claude-3-7-sonnet",
                    AuthMode = "api-key"
                }
            ]
        };

        var bundleJson = ApiHubBundleTransfer.ExportEncryptedBundle(state, passphrase);
        Assert(!bundleJson.Contains(accessSecret, StringComparison.Ordinal), "Bundle JSON leaked access secret.");
        Assert(!bundleJson.Contains(upstreamSecret, StringComparison.Ordinal), "Bundle JSON leaked upstream secret.");
        Assert(!bundleJson.Contains(profileSecret, StringComparison.Ordinal), "Bundle JSON leaked profile secret.");
        Assert(state.LocalGateway.EncryptedAccessKey == accessSecret, "Export mutated caller state.");

        var imported = ApiHubBundleTransfer.ImportEncryptedBundle(bundleJson, passphrase);
        Assert(imported.Accounts.Count == 1 && imported.Accounts[0].Name == "Main Site", "Account did not roundtrip.");
        Assert(imported.LocalGateway.Port == 18473 && imported.LocalGateway.EncryptedAccessKey == "", "Access key was not stripped on import.");
        Assert(imported.LocalGateway.Upstreams.Count == 1 && imported.LocalGateway.Upstreams[0].EncryptedApiKey == "", "Upstream secret was not stripped on import.");
        Assert(imported.ClientProfiles.Count == 1 && imported.ClientProfiles[0].EncryptedApiKey == "", "Client profile secret was not stripped on import.");

        var reserialized = JsonSerializer.Serialize(imported);
        Assert(!reserialized.Contains(accessSecret, StringComparison.Ordinal)
            && !reserialized.Contains(upstreamSecret, StringComparison.Ordinal)
            && !reserialized.Contains(profileSecret, StringComparison.Ordinal),
            "Imported state retained secret material.");
    }

    private static void BundleTransferRejectionChecks()
    {
        var state = new ApiHubState
        {
            Accounts = [new HubAccount { Name = "Site A", BaseUrl = "https://a.example.com", Family = "sub2api" }]
        };

        AssertThrows<ArgumentException>(() => ApiHubBundleTransfer.ExportEncryptedBundle(state, "short"), "Passphrase < 8 chars should be rejected on export.");
        var json = ApiHubBundleTransfer.ExportEncryptedBundle(state, "correct-passphrase-123");

        AssertThrows<ArgumentException>(() => ApiHubBundleTransfer.ImportEncryptedBundle(json, "1234567"), "Passphrase < 8 chars should be rejected on import.");
        AssertThrows<CryptographicException>(() => ApiHubBundleTransfer.ImportEncryptedBundle(json, "wrong-passphrase-123"), "Wrong passphrase should fail AES-GCM decryption.");

        var bundle = JsonSerializer.Deserialize<HubEncryptedBundle>(json)!;
        var cipherBytes = Convert.FromBase64String(bundle.CiphertextBase64);
        cipherBytes[0] ^= 0xFF;
        bundle.CiphertextBase64 = Convert.ToBase64String(cipherBytes);
        var tamperedJson = JsonSerializer.Serialize(bundle);
        AssertThrows<CryptographicException>(() => ApiHubBundleTransfer.ImportEncryptedBundle(tamperedJson, "correct-passphrase-123"), "Tampered ciphertext should fail AES-GCM authentication.");
    }

    private static void BundleMetadataMerge()
    {
        var account = new HubAccount { Name = "imported", BaseUrl = "https://fixture.invalid", Enabled = true, LastStatus = "signed in" };
        var source = new ApiHubState
        {
            Accounts = [account],
            MultiClientProfiles = [new() { Name = "external", BaseUrl = "https://fixture.invalid", Model = "m", EncryptedApiKey = "secret-multi-client-value" }],
            McpServers = [new() { Name = "fixture", Command = "fixture", Arguments = ["--token=secret-arg-value"], Environment = new() { ["TOKEN"] = "secret-env-value" } }],
            ClientProfiles = [new() { Name = "local", UseLocalGateway = true, Model = "m" }],
            LocalGateway = new() { Upstreams = [new() { Name = "missing key", BaseUrl = "https://fixture.invalid", EncryptedApiKey = "secret-upstream", Models = new() { ["m"] = "m" } }] }
        };
        var imported = ApiHubBundleTransfer.ImportEncryptedBundle(ApiHubBundleTransfer.ExportEncryptedBundle(source, "fixture-passphrase"), "fixture-passphrase");
        var text = JsonSerializer.Serialize(imported);
        Assert(!text.Contains("secret-", StringComparison.Ordinal), "Bundle retained multi-client or MCP credential material.");
        var destination = new ApiHubState();
        var preview = ApiHubBundleTransfer.MergeSafeMetadata(destination, imported);
        destination.Validate();
        Assert(destination.Accounts.Single() is { Enabled: false, RequireReloginBeforeCheckIn: true, LastCheckedAt: null }, "Imported browser identity was treated as logged in.");
        Assert(destination.LocalGateway.Upstreams.Count == 0 && destination.MultiClientProfiles.Count == 0 && destination.ClientProfiles.Count == 1, "Missing-key entries became active configuration.");
        Assert(preview.Contains("跳过", StringComparison.Ordinal), "Skipped incomplete configuration not disclosed.");
        destination.Accounts[0].Name = "local edit";
        ApiHubBundleTransfer.MergeSafeMetadata(destination, imported);
        Assert(destination.Accounts.Count == 1 && destination.Accounts[0].Name == "local edit", "Bundle merge overwrote existing identity.");
        AssertThrows<InvalidDataException>(() => ApiHubBundleTransfer.ImportEncryptedBundle(new string('x', ApiHubBundleTransfer.MaximumBundleBytes + 1), "fixture-passphrase"), "Oversized bundle accepted.");
    }

    private static void ParseQuotaBalanceChecks()
    {
        const string newApiJson = """
            {
              "success": true,
              "data": {
                "id": 7,
                "username": "alice",
                "access_token": "secret-session-token-do-not-expose",
                "quota": 1250000,
                "used_quota": 250000,
                "unlimited_quota": false
              }
            }
            """;

        var newApiQuota = ApiHubBundleTransfer.ParseQuotaBalance("new-api", newApiJson);
        Assert(newApiQuota.Name == "alice", "Expected username alice.");
        Assert(newApiQuota.RemainingUsd == 2.5m, $"Expected 2.5m USD remaining, got {newApiQuota.RemainingUsd}.");
        Assert(newApiQuota.UsedUsd == 0.5m, $"Expected 0.5m USD used, got {newApiQuota.UsedUsd}.");
        Assert(!newApiQuota.Unlimited, "Expected Unlimited=false.");
        Assert(!JsonSerializer.Serialize(newApiQuota).Contains("secret-session-token", StringComparison.Ordinal), "Token leaked into quota item.");

        const string sub2ApiJson = """
            {
              "code": 0,
              "data": {
                "id": 9,
                "email": "bob@example.com",
                "balance": 18.75,
                "used_balance": 3.25
              }
            }
            """;

        var sub2Quota = ApiHubBundleTransfer.ParseQuotaBalance("sub2api-pro", sub2ApiJson);
        Assert(sub2Quota.Name == "bob@example.com", "Expected email fallback for Sub2API name.");
        Assert(sub2Quota.RemainingUsd == 18.75m, "Sub2API remaining USD mismatch.");
        Assert(sub2Quota.UsedUsd == 3.25m, "Sub2API used USD mismatch.");

        AssertThrows<InvalidDataException>(() => ApiHubBundleTransfer.ParseQuotaBalance("new-api", "{\"data\":{\"username\":\"x\"}}"), "Missing quota field should throw.");
        Assert(ApiHubBundleTransfer.ParseQuotaBalance("new-api", "{\"quota\":0}").UsedUsd is null, "Missing used quota became zero.");
        Assert(ApiHubBundleTransfer.ParseQuotaBalance("sub2api", "{\"balance\":0,\"used_quota\":1000000}").UsedUsd is null, "Sub2API raw quota was mistaken for USD used balance.");
        AssertThrows<InvalidDataException>(() => ApiHubBundleTransfer.ParseQuotaBalance("sub2api", "{\"used_balance\":1}"), "Missing Sub2API balance became zero.");
    }

    private static void CrossProtocolReverseTranslationChecks()
    {
        const string openAiReqJson = """
            {
              "model": "gpt-alias",
              "max_tokens": 512,
              "temperature": 0.3,
              "messages": [
                { "role": "system", "content": "Be brief." },
                { "role": "user", "content": "Check Tokyo weather" }
              ],
              "tools": [
                {
                  "type": "function",
                  "function": {
                    "name": "get_weather",
                    "description": "Weather lookup",
                    "parameters": { "type": "object", "properties": { "city": { "type": "string" } } }
                  }
                }
              ],
              "tool_choice": "required"
            }
            """;

        using var openAiDoc = JsonDocument.Parse(openAiReqJson);
        var translatedReq = ApiHubBundleTransfer.TranslateOpenAiToAnthropicRequest(openAiDoc, "claude-3-7-sonnet");
        using var reqDoc = JsonDocument.Parse(translatedReq);
        var reqRoot = reqDoc.RootElement;
        Assert(reqRoot.GetProperty("model").GetString() == "claude-3-7-sonnet", "Target model mismatch.");
        Assert(reqRoot.GetProperty("system").GetString() == "Be brief.", "System prompt mismatch.");
        Assert(reqRoot.GetProperty("max_tokens").GetInt32() == 512, "max_tokens mismatch.");
        Assert(reqRoot.GetProperty("messages")[0].GetProperty("role").GetString() == "user", "User message role mismatch.");
        Assert(reqRoot.GetProperty("tools")[0].GetProperty("name").GetString() == "get_weather", "Tool name mismatch.");
        Assert(reqRoot.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString() == "object", "Tool input_schema mismatch.");
        Assert(reqRoot.GetProperty("tool_choice").GetProperty("type").GetString() == "any", "tool_choice=required should map to any.");

        const string anthropicRespJson = """
            {
              "id": "msg_abc123",
              "type": "message",
              "role": "assistant",
              "model": "claude-3-7-sonnet",
              "content": [
                { "type": "text", "text": "Checking now." },
                { "type": "tool_use", "id": "toolu_1", "name": "get_weather", "input": { "city": "Tokyo" } }
              ],
              "stop_reason": "tool_use",
              "usage": { "input_tokens": 21, "output_tokens": 13 }
            }
            """;

        var translatedResp = ApiHubBundleTransfer.TranslateAnthropicResponseToOpenAi(
            System.Text.Encoding.UTF8.GetBytes(anthropicRespJson),
            "gpt-alias",
            out var inputTokens,
            out var outputTokens);

        Assert(inputTokens == 21 && outputTokens == 13, "Token counts mismatch.");
        using var respDoc = JsonDocument.Parse(translatedResp);
        var respRoot = respDoc.RootElement;
        Assert(respRoot.GetProperty("object").GetString() == "chat.completion", "OpenAI response object mismatch.");
        Assert(respRoot.GetProperty("model").GetString() == "gpt-alias", "OpenAI response model alias mismatch.");
        var choice = respRoot.GetProperty("choices")[0];
        Assert(choice.GetProperty("finish_reason").GetString() == "tool_calls", "finish_reason mismatch.");
        var msg = choice.GetProperty("message");
        Assert(msg.GetProperty("content").GetString() == "Checking now.", "Assistant text mismatch.");
        Assert(msg.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString() == "get_weather", "Tool call name mismatch.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }
}
