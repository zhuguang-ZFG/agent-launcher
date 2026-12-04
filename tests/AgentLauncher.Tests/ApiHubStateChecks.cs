using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubStateChecks
{
    public static void Run(Action<string, Action> test)
    {
        TestIsolation.Require();
        test("H05 new hub uses schema 2 with explicit client profiles", () =>
        {
            var (_, store) = Fixture();
            var state = store.Load();
            Require(state.SchemaVersion == 2, "new schema");
            store.Save(state);
            var json = JsonSerializer.SerializeToNode(state, Store.Json)!;
            Require(json["ClientProfiles"] is JsonArray { Count: 0 }, "explicit empty profiles");
        });
        test("H05 legacy schema 1 migrates in memory and preserves source until save", () =>
        {
            var (root, store) = Fixture();
            var node = Legacy(store); var raw = node.ToJsonString(); var path = Path.Combine(root, "api-hub.json");
            File.WriteAllText(path, raw);
            var migrated = store.Load();
            Require(migrated.SchemaVersion == 2 && File.ReadAllText(path) == raw, "read-only migration");
            var json = JsonSerializer.SerializeToNode(migrated, Store.Json)!;
            Require(json["ClientProfiles"] is JsonArray { Count: 0 }, "legacy profiles");
            Require(json["LocalGateway"]!["Upstreams"]![0]!["Protocol"]!.GetValue<string>() == "openai", "legacy protocol");
            Require(json["LocalGateway"]!["Upstreams"]![0]!["AuthMode"]!.GetValue<string>() == "bearer", "legacy auth");
            store.Save(migrated); Require(store.Load().SchemaVersion == 2, "saved migration");
        });
        test("H05 schema 2 rejects missing profile collection and upstream protocol fields", () =>
        {
            foreach (var missing in new[] { "ClientProfiles", "Protocol", "AuthMode", "Enabled" })
            {
                var (root, store) = Fixture(); var node = Legacy(store); node["SchemaVersion"] = 2;
                node["ClientProfiles"] = new JsonArray();
                var upstream = node["LocalGateway"]!["Upstreams"]![0]!.AsObject(); upstream["Protocol"] = "openai"; upstream["AuthMode"] = "bearer";
                if (missing == "ClientProfiles") node.Remove(missing); else upstream.Remove(missing);
                var raw = node.ToJsonString(); File.WriteAllText(Path.Combine(root, "api-hub.json"), raw);
                Reject(() => store.Load()); Reject(() => store.Save(new()));
                Require(File.ReadAllText(Path.Combine(root, "api-hub.json")) == raw, "invalid data preserved");
            }
        });
        test("H05 future schema and duplicate JSON fields refuse overwrite", () =>
        {
            foreach (var duplicate in new[] { false, true })
            {
                var (root, store) = Fixture(); var node = Legacy(store); node["SchemaVersion"] = duplicate ? 1 : 99;
                var raw = node.ToJsonString(); if (duplicate) raw = raw.Insert(1, "\"SchemaVersion\":1,");
                File.WriteAllText(Path.Combine(root, "api-hub.json"), raw);
                Reject(() => store.Load()); Reject(() => store.Save(new()));
                Require(File.ReadAllText(Path.Combine(root, "api-hub.json")) == raw, "evidence preserved");
            }
        });
        test("H06 profiles and protocols persist encrypted values and copy independently", () =>
        {
            var (root, store) = Fixture(); var state = new ApiHubState();
            state.ClientProfiles.Add(new() { Name = "external", BaseUrl = "http://127.0.0.1:12345", Model = "model", EncryptedApiKey = store.Protect("profile-fixture-secret") });
            state.ClientProfiles.Add(new() { Name = "local", UseLocalGateway = true, Model = "model", AuthMode = "api-key" });
            state.LocalGateway.Upstreams.Add(new() { Name = "anthropic", Protocol = "anthropic", AuthMode = "api-key", BaseUrl = "https://example.invalid", EncryptedApiKey = store.Protect("upstream-fixture-secret"), Models = new() { ["model"] = "actual" } });
            store.Save(state); var loaded = store.Load(); var copy = loaded.Copy(); copy.ClientProfiles[0].Name = "changed"; copy.LocalGateway.Upstreams[0].Protocol = "openai";
            Require(loaded.ClientProfiles[0].Name == "external" && loaded.LocalGateway.Upstreams[0].Protocol == "anthropic", "deep copy");
            Require(store.Unprotect(loaded.ClientProfiles[0].EncryptedApiKey) == "profile-fixture-secret" && loaded.ClientProfiles[1].EncryptedApiKey == "", "protected values");
            Require(!File.ReadAllText(Path.Combine(root, "api-hub.json")).Contains("fixture-secret", StringComparison.Ordinal), "no plaintext secret");
        });
        test("H06 client records reject missing source identity and corrupt encryption", () =>
        {
            foreach (var mode in new[] { "Id", "UseLocalGateway", "AuthMode", "cipher" })
            {
                var (root, store) = Fixture(); var state = new ApiHubState { ClientProfiles = [new() { Name = "profile", BaseUrl = "https://example.invalid", EncryptedApiKey = store.Protect("fixture-secret"), Model = "model" }] };
                var json = JsonSerializer.SerializeToNode(state, Store.Json)!.AsObject(); var profile = json["ClientProfiles"]![0]!.AsObject();
                if (mode == "cipher") profile["EncryptedApiKey"] = "not-ciphertext"; else profile.Remove(mode);
                File.WriteAllText(Path.Combine(root, "api-hub.json"), json.ToJsonString()); Reject(() => store.Load()); Reject(() => store.Save(state));
            }
        });
        test("H05 legacy mixed protocol fields and missing account enable state reject", () =>
        {
            foreach (var mode in new[] { "Protocol", "AuthMode", "account-enabled" })
            {
                var (root, store) = Fixture(); var node = Legacy(store);
                if (mode == "account-enabled") node["Accounts"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = "account", ["BaseUrl"] = "https://example.invalid" });
                else node["LocalGateway"]!["Upstreams"]![0]![mode] = mode == "Protocol" ? "anthropic" : "api-key";
                var raw = node.ToJsonString(); File.WriteAllText(Path.Combine(root, "api-hub.json"), raw);
                Reject(() => store.Load()); Reject(() => store.Save(new())); Require(File.ReadAllText(Path.Combine(root, "api-hub.json")) == raw, "legacy evidence preserved");
            }
        });
        test("H06 oversized valid state cannot make persistence unreadable", () =>
        {
            var (root, store) = Fixture(); store.Save(new()); var path = Path.Combine(root, "api-hub.json"); var before = File.ReadAllBytes(path);
            var state = new ApiHubState(); var cipher = store.Protect("fixture-secret");
            for (var i = 0; i < 20; i++)
            {
                var upstream = new HubUpstream { Name = "large", BaseUrl = "https://example.invalid", EncryptedApiKey = cipher };
                for (var model = 0; model < 256; model++) upstream.Models.Add(model.ToString("D3") + new string('模', 157), new string('型', 160));
                state.LocalGateway.Upstreams.Add(upstream);
            }
            state.Validate(); Reject(() => store.Save(state));
            Require(File.ReadAllBytes(path).SequenceEqual(before) && store.Load().LocalGateway.Upstreams.Count == 0, "oversized state refused before write");
        });
        test("H05 schema 2 upstream Weight defaults to 1 when absent, persists round-trip, and rejects out-of-range", () =>
        {
            var (root, store) = Fixture();
            var legacyNode = Legacy(store);
            legacyNode["SchemaVersion"] = 2;
            legacyNode["ClientProfiles"] = new JsonArray();
            var upstreamNode = legacyNode["LocalGateway"]!["Upstreams"]![0]!.AsObject();
            upstreamNode["Protocol"] = "openai";
            upstreamNode["AuthMode"] = "bearer";
            upstreamNode.Remove("Weight");
            File.WriteAllText(Path.Combine(root, "api-hub.json"), legacyNode.ToJsonString());

            var loadedWithoutWeight = store.Load();
            Require(loadedWithoutWeight.LocalGateway.Upstreams.Single().Weight == 1, "missing Weight should default to 1");

            loadedWithoutWeight.LocalGateway.Upstreams[0].Weight = 42;
            store.Save(loadedWithoutWeight);
            var roundTripped = store.Load();
            Require(roundTripped.LocalGateway.Upstreams[0].Weight == 42, "Weight should persist round-trip");
            Require(roundTripped.Copy().LocalGateway.Upstreams[0].Weight == 42, "Weight should copy");

            foreach (var invalidWeight in new[] { 0, -1, 1001 })
            {
                var badState = roundTripped.Copy();
                badState.LocalGateway.Upstreams[0].Weight = invalidWeight;
                Reject(() => badState.Validate());
            }
        });
    }

    private static (string Root, ApiHubStore Store) Fixture()
    {
        var root = Path.Combine(Store.Root, "hub-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); return (root, new(root));
    }
    private static JsonObject Legacy(ApiHubStore store)
    {
        var node = JsonSerializer.SerializeToNode(new ApiHubState
        {
            LocalGateway = new() { Upstreams = [new() { Name = "fixture", BaseUrl = "http://127.0.0.1:12345", EncryptedApiKey = store.Protect("fixture-secret"), Models = new() { ["test"] = "actual" } }] }
        }, Store.Json)!.AsObject();
        node["SchemaVersion"] = 1; node.Remove("ClientProfiles");
        node.Remove("CodexProfiles"); node.Remove("McpServers"); node.Remove("Prompts"); node.Remove("AutoCheckIn"); node.Remove("MultiClientProfiles");
        var upstream = node["LocalGateway"]!["Upstreams"]![0]!.AsObject(); upstream.Remove("Protocol"); upstream.Remove("AuthMode");
        return node;
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected invalid data refusal");
    }
}
