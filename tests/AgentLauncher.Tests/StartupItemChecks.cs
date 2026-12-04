using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.Tests;

internal static class StartupItemChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("SDC10 startup scan returns the exact file selected for disabling", () =>
        {
            var root = CreateRoot();
            var path = Path.Combine(root, "owned-startup.cmd");
            File.WriteAllText(path, "echo fixture");
            var item = SystemDeepCleanerService.InspectStartupItems([root]).Single(item => item.Name == "owned-startup.cmd");
            Require(item.Location == path, "Startup selection identified its directory instead of its file");
        });
        test("SDC10 disabling startup preserves an existing foreign disabled file", () =>
        {
            var root = CreateRoot();
            var path = Path.Combine(root, "owned-startup.cmd");
            File.WriteAllText(path, "echo current");
            File.WriteAllText(path + ".disabled", "foreign backup");
            var manager = new StartupItemManager(Path.Combine(root, "records.json"), [root], new FakeRunStore());
            var disabled = manager.Disable(new("owned-startup.cmd", "echo current", path, false, ""), out _);
            Require(!disabled && File.ReadAllText(path + ".disabled") == "foreign backup" && File.ReadAllText(path) == "echo current",
                "Disabling startup overwrote a pre-existing disabled file");
        });
        test("SDC10 startup restore only moves recorded files and preserves current conflicts", () =>
        {
            var root = CreateRoot();
            var records = Path.Combine(root, "state", "records.json");
            var store = new FakeRunStore();
            var manager = new StartupItemManager(records, [root], store);
            var path = Path.Combine(root, "owned.cmd");
            File.WriteAllText(path, "original");
            Require(manager.Disable(new("owned.cmd", "original", path, false, ""), out _), "Disable failed");
            File.WriteAllText(Path.Combine(root, "foreign.cmd.disabled"), "unowned");
            File.WriteAllText(path, "new owner");
            Require(manager.Restore(out var conflict) == 0 && conflict.Contains("未覆盖"), "Existing startup file was overwritten or conflict hidden");
            Require(File.ReadAllText(path) == "new owner" && File.ReadAllText(path + ".disabled") == "original", "Conflict changed either file");
            File.Delete(path);
            Require(new StartupItemManager(records, [root], store).Restore(out _) == 1, "Persisted ownership was lost across manager reconstruction");
            Require(File.ReadAllText(path) == "original" && !File.Exists(path + ".disabled"), "Owned backup was not restored");
            Require(File.Exists(Path.Combine(root, "foreign.cmd.disabled")) && !File.Exists(Path.Combine(root, "foreign.cmd")), "Foreign disabled startup was restored");
            Require(manager.Restore(out _) == 0, "Restored record was replayed");
        });
        test("SDC10 changed disabled startup and corrupt ownership records remain untouched", () =>
        {
            var root = CreateRoot();
            var records = Path.Combine(root, "records.json");
            var manager = new StartupItemManager(records, [root], new FakeRunStore());
            var path = Path.Combine(root, "owned.cmd");
            File.WriteAllText(path, "original");
            Require(manager.Disable(new("owned.cmd", "original", path, false, ""), out _), "Disable failed");
            File.WriteAllText(path + ".disabled", "external edit");
            Require(manager.Restore(out var changed) == 0 && changed.Contains("外部修改"), "Changed backup was restored or hidden");
            File.WriteAllText(records, "{}");
            Require(manager.Restore(out var corrupt) == 0 && corrupt.Contains("失败"), "Corrupt records were silently accepted");
            Require(!File.Exists(path) && File.ReadAllText(path + ".disabled") == "external edit" && File.ReadAllText(records) == "{}", "Refusal mutated evidence");
        });
        test("SDC10 registry restore preserves active values and reports per-item failure", () =>
        {
            var root = CreateRoot();
            var store = new FakeRunStore();
            var original = new StartupRunValue("%TEMP%\\owned.exe", RegistryValueKind.ExpandString);
            store.Active["owned"] = original;
            var manager = new StartupItemManager(Path.Combine(root, "records.json"), [root], store);
            Require(manager.Disable(new("owned", original.Command, StartupItemManager.CurrentUserRunLocation, false, ""), out _), "Registry disable failed");
            Require(!store.Active.ContainsKey("owned") && store.Backups["owned"] == original, "Disable lost raw value or registry kind");
            store.Active["owned"] = new("new command", RegistryValueKind.String);
            Require(manager.Restore(out var conflict) == 0 && conflict.Contains("未覆盖"), "Current Run value was overwritten or conflict hidden");
            Require(store.Active["owned"].Command == "new command" && store.Backups.ContainsKey("owned"), "Registry conflict lost evidence");
            store.Active.Remove("owned");
            store.FailRestore = true;
            Require(manager.Restore(out var failure) == 0 && failure.Contains("fixture denied"), "Registry restore failure was swallowed");
            Require(store.Backups.ContainsKey("owned"), "Failed restore discarded backup");
            store.FailRestore = false;
            Require(manager.Restore(out _) == 1 && store.Active["owned"] == original && !store.Backups.ContainsKey("owned"), "Registry retry failed to restore original kind and command");
        });
        test("SDC10 stale registry selection and conflicting backup refuse disable", () =>
        {
            var root = CreateRoot();
            var store = new FakeRunStore();
            store.Active["owned"] = new("current", RegistryValueKind.String);
            var manager = new StartupItemManager(Path.Combine(root, "records.json"), [root], store);
            Require(!manager.Disable(new("owned", "stale", StartupItemManager.CurrentUserRunLocation, false, ""), out _), "Stale registry selection was disabled");
            store.Backups["owned"] = new("older backup", RegistryValueKind.String);
            Require(!manager.Disable(new("owned", "current", StartupItemManager.CurrentUserRunLocation, false, ""), out _), "Conflicting backup was replaced");
            Require(store.Active["owned"].Command == "current" && store.Backups["owned"].Command == "older backup", "Rejected disable changed values");
        });
        test("SDC10 startup scope and missing primary ownership evidence fail closed", () =>
        {
            var root = CreateRoot();
            var folder = Path.Combine(root, "startup");
            Directory.CreateDirectory(folder);
            var records = Path.Combine(root, "records.json");
            var manager = new StartupItemManager(records, [folder], new FakeRunStore());
            var outside = Path.Combine(root, "outside.cmd");
            File.WriteAllText(outside, "keep");
            Require(!manager.Disable(new("outside.cmd", "keep", outside, false, ""), out _), "Non-startup file was disabled");
            File.WriteAllText(records + ".bak", "evidence");
            Require(manager.Restore(out var message) == 0 && message.Contains("主记录缺失"), "Missing main record was silently reinitialized");
            Require(File.ReadAllText(outside) == "keep" && !File.Exists(records), "Refusal wrote files");
        });
        test("SDC10 same-content replacement of a disabled startup is not owned", () =>
        {
            var root = CreateRoot();
            var path = Path.Combine(root, "owned.cmd");
            var manager = new StartupItemManager(Path.Combine(root, "records.json"), [root], new FakeRunStore());
            File.WriteAllText(path, "original");
            Require(manager.Disable(new("owned.cmd", "original", path, false, ""), out _), "Disable failed");
            File.Move(path + ".disabled", path + ".parked");
            File.WriteAllText(path + ".disabled", "original");
            Require(manager.Restore(out _) == 0 && !File.Exists(path) && File.Exists(path + ".disabled"), "Same-content foreign replacement became an active startup file");
        });
        test("SDC10 registry backup cleanup failure reports the completed restoration and permits cleanup retry", () =>
        {
            var root = CreateRoot();
            var store = new FakeRunStore { FailRemoveBackup = true };
            store.Backups["owned"] = new("original", RegistryValueKind.String);
            var manager = new StartupItemManager(Path.Combine(root, "records.json"), [root], store);
            Require(manager.Restore(out var message) == 1 && message.Contains("fixture backup cleanup denied"), "Completed registry restore was hidden by backup cleanup failure");
            Require(store.Active["owned"].Command == "original" && store.Backups.ContainsKey("owned"), "Cleanup failure lost active value or evidence");
            store.FailRemoveBackup = false;
            manager.Restore(out _);
            Require(store.Active["owned"].Command == "original" && !store.Backups.ContainsKey("owned"), "Retry could not finish backup cleanup without rewriting the active value");
        });
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal sealed class FakeRunStore : IStartupRunStore
    {
        public Dictionary<string, StartupRunValue> Active { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, StartupRunValue> Backups { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailRestore { get; set; }
        public bool FailRemoveBackup { get; set; }
        public IReadOnlyDictionary<string, StartupRunValue> ReadActive() => new Dictionary<string, StartupRunValue>(Active, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, StartupRunValue> ReadBackups() => new Dictionary<string, StartupRunValue>(Backups, StringComparer.OrdinalIgnoreCase);
        public void SaveBackup(string name, StartupRunValue value) => Backups[name] = value;
        public void RemoveActive(string name) => Active.Remove(name);
        public void RestoreActive(string name, StartupRunValue value) { if (FailRestore) throw new UnauthorizedAccessException("fixture denied"); Active.Add(name, value); }
        public void RemoveBackup(string name) { if (FailRemoveBackup) throw new UnauthorizedAccessException("fixture backup cleanup denied"); Backups.Remove(name); }
    }
}
