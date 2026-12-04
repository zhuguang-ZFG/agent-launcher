using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubClientConfigurationChecks
{
    public static void Run(Action<string, Action> test)
    {
        var suite = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-client-config-" + Guid.NewGuid().ToString("N"));
        void Case(string name, Action<string, string, ApiHubClientConfiguration> action) => test("H06 " + name, () =>
        {
            var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
            var root = Path.Combine(folder, "journal"); var target = Path.Combine(folder, "client", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            action(root, target, new ApiHubClientConfiguration(root, target));
        });
        Case("preview is read only; repeated switches restore original UTF8 bytes", (root, target, manager) =>
        {
            var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\r\n  \"permissions\": {\"allow\": []}, \"env\": {\"OLD\":\"old-secret-marker\"}\r\n}\r\n")).ToArray();
            File.WriteAllBytes(target, original);
            var preview = manager.Preview(Connection());
            Assert(!Directory.Exists(root) && File.ReadAllBytes(target).SequenceEqual(original), "Preview wrote state");
            Assert(!preview.Summary.Contains("new-secret-marker") && !preview.ToString()!.Contains("new-secret-marker"), "Preview exposed key");
            manager.Apply(preview);
            Assert(manager.Inspect().State == "Applied" && manager.Inspect().CanRestore, "Applied not recoverable");
            var applied = JsonNode.Parse(File.ReadAllBytes(target))!;
            Assert(applied["env"]!["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>() == "new-secret-marker", "Expected credential not applied");
            var next = Connection(); next.ApiKey = "second-secret-marker"; manager.Apply(manager.Preview(next));
            Assert(File.ReadAllText(target).Contains("second-secret-marker"), "Second switch failed");
            foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                var contents = File.ReadAllText(path);
                Assert(!contents.Contains("secret-marker"), "Journal contains plaintext credential");
            }
            manager.Restore(); Assert(File.ReadAllBytes(target).SequenceEqual(original), "Original bytes changed");
            Assert(manager.Inspect().State == "Restored" && !manager.Inspect().CanRestore, "Restore state wrong");
        });
        Case("missing original is removed only after unchanged application", (_, target, manager) =>
        {
            manager.Apply(manager.Preview(Connection())); manager.Restore(); Assert(!File.Exists(target), "Created target survived restore");
        });
        Case("restored configuration starts a new baseline after user edits", (_, target, manager) =>
        {
            manager.Apply(manager.Preview(Connection())); manager.Restore();
            File.WriteAllText(target, "{\"userChanged\":true}"); var baseline = File.ReadAllBytes(target);
            manager.Apply(manager.Preview(Connection())); manager.Restore();
            Assert(File.ReadAllBytes(target).SequenceEqual(baseline), "New transaction restored an obsolete baseline");
        });
        Case("stale preview and foreign manager previews refuse writes", (root, target, manager) =>
        {
            File.WriteAllText(target, "{}"); var preview = manager.Preview(Connection());
            File.WriteAllText(target, "{\"edited\":true}"); var edited = File.ReadAllBytes(target);
            Reject(() => manager.Apply(preview)); Assert(File.ReadAllBytes(target).SequenceEqual(edited), "Stale preview overwrote edit");
            var second = new ApiHubClientConfiguration(root, target); Reject(() => second.Apply(manager.Preview(Connection())));
        });
        Case("external edit after apply blocks another switch but restore returns the original", (_, target, manager) =>
        {
            File.WriteAllText(target, "{\"original\":true}"); var original = File.ReadAllBytes(target);
            manager.Apply(manager.Preview(Connection())); File.WriteAllText(target, "{\"external\":true}");
            Assert(manager.Inspect().CanRestore, "External edit removed the restore path");
            Reject(() => manager.Preview(Connection()));
            manager.Restore();
            Assert(File.ReadAllBytes(target).SequenceEqual(original), "Restore did not return the pre-takeover file");
        });
        Case("follow-up write keeps the applied journal and still restores the first baseline", (_, target, manager) =>
        {
            File.WriteAllText(target, "{\"original\":true}"); var original = File.ReadAllBytes(target);
            manager.Apply(manager.Preview(Connection()));
            var applied = File.ReadAllBytes(target);
            File.WriteAllText(target, "{\"permissions\":{\"allow\":[\"Read\"]}}");
            var followed = File.ReadAllBytes(target);
            Assert(manager.AcknowledgeOwnWrite(applied.ToArray(), followed.ToArray()), "Owned follow-up write was not recorded");
            manager.Preview(Connection());
            File.WriteAllText(target, "{\"external\":true}");
            Assert(manager.Inspect().CanRestore, "Later external edit removed restore");
            Reject(() => manager.Preview(Connection()));
            manager.Restore();
            Assert(File.ReadAllBytes(target).SequenceEqual(original), "Follow-up write replaced the original baseline");
        });
        Case("journal-only changes invalidate otherwise matching preview", (root, target, manager) =>
        {
            manager.Apply(manager.Preview(Connection())); var preview = manager.Preview(Connection());
            var bytes = File.ReadAllBytes(target);
            var other = new ApiHubClientConfiguration(root, target); other.Apply(other.Preview(Connection()));
            Assert(File.ReadAllBytes(target).SequenceEqual(bytes), "Fixture must preserve target bytes");
            Reject(() => manager.Apply(preview)); Assert(File.ReadAllBytes(target).SequenceEqual(bytes), "Stale journal preview changed target");
        });
        Case("locked target leaves Prepared or Restoring recovery evidence", (_, target, manager) =>
        {
            File.WriteAllText(target, "{\"baseline\":true}"); var baseline = File.ReadAllBytes(target);
            var preview = manager.Preview(Connection());
            using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Reject(() => manager.Apply(preview));
                Assert(manager.Inspect().State == "Prepared" && manager.Inspect().CanRestore, "Failed replacement lost Prepared evidence");
                Assert(File.ReadAllBytes(target).SequenceEqual(baseline), "Failed replacement changed baseline");
            }
            manager.Restore(); manager.Apply(manager.Preview(Connection())); var applied = File.ReadAllBytes(target);
            using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Reject(manager.Restore);
                Assert(manager.Inspect().State == "Restoring" && manager.Inspect().CanRestore, "Failed restore lost Restoring evidence");
                Assert(File.ReadAllBytes(target).SequenceEqual(applied), "Failed restore changed target");
            }
            manager.Restore(); Assert(File.ReadAllBytes(target).SequenceEqual(baseline), "Retry did not restore baseline");
            Assert(!Directory.GetFiles(Path.GetDirectoryName(target)!, "*.tmp").Any(), "Atomic replacement left plaintext temporary files");
        });
        Case("target and journal junction ancestors are refused", (root, target, manager) =>
        {
            var destination = Path.GetDirectoryName(target)!; File.WriteAllText(target, "{}");
            var link = Path.Combine(Path.GetDirectoryName(root)!, "junction");
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, destination }) start.ArgumentList.Add(argument);
            using (var process = Process.Start(start) ?? throw new InvalidOperationException("Could not create junction fixture"))
            {
                _ = process.StandardOutput.ReadToEnd(); _ = process.StandardError.ReadToEnd();
                process.WaitForExit(); Assert(process.ExitCode == 0, "Could not create junction fixture");
            }
            try
            {
                var throughTarget = new ApiHubClientConfiguration(root, Path.Combine(link, "settings.json"));
                Reject(() => throughTarget.Preview(Connection())); Assert(throughTarget.Inspect().State == "Blocked", "Target junction accepted");
                var throughJournal = new ApiHubClientConfiguration(Path.Combine(link, "journal"), target);
                Reject(() => throughJournal.Preview(Connection())); Assert(throughJournal.Inspect().State == "Blocked", "Journal junction accepted");
                Assert(File.ReadAllText(target) == "{}" && !Directory.Exists(root), "Junction check changed target or journal");
                File.Delete(target); Directory.Delete(destination);
                Reject(() => throughTarget.Preview(Connection()));
                Assert(throughTarget.Inspect().State == "Blocked", "Dangling target junction accepted");
            }
            finally { Directory.Delete(link); }
        });
        Case("prepared interruption before and after target replacement restores first baseline", (root, target, manager) =>
        {
            File.WriteAllText(target, "{\"original\":1}"); var baseline = File.ReadAllBytes(target);
            manager.Apply(manager.Preview(Connection())); var first = File.ReadAllBytes(target);
            var next = Connection(); next.ApiKey = "second-secret-marker"; manager.Apply(manager.Preview(next));
            var journal = Journal(root); var prepared = File.ReadAllBytes(journal + ".bak");
            Assert(JsonNode.Parse(prepared)!["State"]!.GetValue<string>() == "Prepared", "Expected genuine Prepared snapshot");
            File.WriteAllBytes(journal, prepared);
            Assert(manager.Inspect().CanRestore, "Prepared after not restorable");
            Reject(() => manager.Preview(Connection())); manager.Restore();
            Assert(File.ReadAllBytes(target).SequenceEqual(baseline), "Prepared after restored wrong baseline");
            File.WriteAllBytes(journal, prepared); File.WriteAllBytes(target, first);
            Assert(manager.Inspect().CanRestore, "Prepared before not restorable"); manager.Restore();
            Assert(File.ReadAllBytes(target).SequenceEqual(baseline), "Prepared before failed to restore first baseline");
        });
        Case("restoring interruption can complete before or after baseline replacement", (root, target, manager) =>
        {
            File.WriteAllText(target, "{\"baseline\":true}"); var baseline = File.ReadAllBytes(target);
            manager.Apply(manager.Preview(Connection()));
            using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read)) Reject(manager.Restore);
            var journal = Journal(root); var restoring = File.ReadAllBytes(journal);
            Assert(JsonNode.Parse(restoring)!["State"]!.GetValue<string>() == "Restoring", "Expected genuine interrupted Restoring record");
            Assert(manager.Inspect().CanRestore, "Restoring before not recoverable"); manager.Restore();
            File.WriteAllBytes(journal, restoring);
            Assert(manager.Inspect().CanRestore, "Restoring after not recoverable"); manager.Restore();
            Assert(manager.Inspect().State == "Restored" && File.ReadAllBytes(target).SequenceEqual(baseline), "Restoring did not complete");
        });
        Case("plaintext transaction state tampering cannot change recovery or baseline rules", (root, target, manager) =>
        {
            foreach (var state in new[] { "Prepared", "Restoring", "Restored" })
            {
                var folder = Path.Combine(root, state); var path = Path.Combine(Path.GetDirectoryName(target)!, state, "settings.json");
                var store = new ApiHubClientConfiguration(folder, path); store.Apply(store.Preview(Connection()));
                var preview = store.Preview(Connection()); var journal = Journal(folder);
                var document = JsonNode.Parse(File.ReadAllText(journal))!; document["State"] = state;
                File.WriteAllText(journal, document.ToJsonString()); var bytes = File.ReadAllBytes(path);
                Assert(store.Inspect().State == "Blocked" && !store.Inspect().CanRestore, "Tampered state accepted");
                Reject(() => store.Preview(Connection())); Reject(() => store.Apply(preview)); Reject(store.Restore);
                Assert(File.ReadAllBytes(path).SequenceEqual(bytes), "Tampered state modified target");
            }
        });
        Case("corrupt future ciphertext and missing-primary backup preserve evidence", (root, target, manager) =>
        {
            foreach (var mode in new[] { "future", "cipher", "tamper", "missing", "corrupt", "backup", "target", "required", "duplicate", "nested" })
            {
                var folder = Path.Combine(root, mode); var path = Path.Combine(Path.GetDirectoryName(target)!, mode, "settings.json");
                var store = new ApiHubClientConfiguration(folder, path); store.Apply(store.Preview(Connection()));
                var journal = Journal(folder); var document = JsonNode.Parse(File.ReadAllText(journal))!;
                if (mode == "future") { document["SchemaVersion"] = 200; File.WriteAllText(journal, document.ToJsonString()); }
                if (mode == "cipher") { document["EncryptedPayload"] = "not-a-cipher"; File.WriteAllText(journal, document.ToJsonString()); }
                if (mode == "tamper") { document["EncryptedPayload"] = Convert.ToBase64String(new byte[200]); File.WriteAllText(journal, document.ToJsonString()); }
                if (mode == "missing") File.Delete(journal);
                if (mode == "corrupt") File.WriteAllText(journal, "{");
                if (mode == "backup") File.WriteAllText(journal + ".bak", "{");
                if (mode == "target") { document["SettingsPath"] = target; File.WriteAllText(journal, document.ToJsonString()); }
                if (mode == "required") { document.AsObject().Remove("State"); File.WriteAllText(journal, document.ToJsonString()); }
                if (mode == "duplicate") File.WriteAllText(journal, "{\"State\":\"Prepared\"," + document.ToJsonString()[1..]);
                if (mode == "nested") File.WriteAllText(journal, "{\"extra\":[{\"State\":1,\"State\":2}]," + document.ToJsonString()[1..]);
                var bytes = File.ReadAllBytes(path); Assert(!store.Inspect().CanRestore, "Invalid evidence offered recovery");
                Reject(() => store.Preview(Connection())); Reject(store.Restore);
                Assert(File.ReadAllBytes(path).SequenceEqual(bytes), "Invalid evidence changed target");
            }
        });
        Case("oversized malformed input and non-settings targets refuse without writing", (root, target, manager) =>
        {
            File.WriteAllText(target, new string('x', 1024 * 1024 + 1)); Reject(() => manager.Preview(Connection()));
            File.WriteAllText(target, "{\"env\":\"new-secret-marker\"}");
            try { manager.Preview(Connection()); throw new InvalidOperationException("Malformed accepted"); }
            catch (InvalidDataException error) { Assert(!error.ToString().Contains("new-secret-marker"), "Error exposed contents"); }
            Reject(() => new ApiHubClientConfiguration(root, Path.Combine(Path.GetDirectoryName(target)!, "auth.json")));
            Assert(!Directory.Exists(root), "Invalid preview created journal");
        });
    }

    private static HubClientConnection Connection() => new() { BaseUrl = "https://fixture.invalid", ApiKey = "new-secret-marker", Model = "fixture-model", AuthMode = "bearer" };
    private static string Journal(string root) => Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Single();
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or System.Security.Cryptography.CryptographicException) { return; }
        throw new InvalidOperationException("Unsafe operation accepted");
    }
}
