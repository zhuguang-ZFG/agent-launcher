using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class TaskStoreBoundsChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        TaskCard Add(TaskBook book) => TaskBookOps.Create(book, "多语言任务 multilingual", temp, "chipdeck", new AgentProfile(), new string('中', 20000), [], "isolated", null, 0);
        test("UX12 task writes reject multilingual serialized overflow without changing primary backup or snapshots", () =>
        {
            var path = Path.Combine(temp, "task-byte-overflow", "tasks.json"); var store = new TaskStore(path);
            var book = store.Update(0, value => { for (var i = 0; i < 68; i++) Add(value); });
            book = store.Update(book.Revision, value => Add(value));
            var primary = File.ReadAllBytes(path); var backup = File.ReadAllBytes(path + ".bak");
            var snapshots = Directory.GetFiles(store.SnapshotDirectory).Order().ToArray();
            var oversized = book.Copy(); Add(oversized);
            Assert(primary.Length <= 8 * 1024 * 1024 && JsonSerializer.SerializeToUtf8Bytes(oversized, Store.Json).Length > 8 * 1024 * 1024, "multilingual fixture does not straddle the byte boundary");
            Reject(() => store.Update(book.Revision, value => Add(value)));
            Assert(primary.SequenceEqual(File.ReadAllBytes(path)) && backup.SequenceEqual(File.ReadAllBytes(path + ".bak")), "rejected save changed primary or backup bytes");
            Assert(snapshots.SequenceEqual(Directory.GetFiles(store.SnapshotDirectory).Order()) && store.Load().Revision == book.Revision, "rejected save changed snapshots or revision");
        });
        foreach (var restoreSnapshot in new[] { false, true })
        {
            test("UX12 " + (restoreSnapshot ? "snapshot" : "backup") + " restore preserves oversized primary evidence and verified backup", () =>
            {
                var path = Path.Combine(temp, "task-oversized-recovery-" + restoreSnapshot, "tasks.json"); var store = new TaskStore(path);
                var book = store.Update(0, value => Add(value));
                var original = File.ReadAllBytes(path); var fingerprint = Convert.ToHexString(SHA256.HashData(original));
                _ = store.Update(book.Revision, value => value.Tasks[0].Description = "newer");
                var backup = File.ReadAllBytes(path + ".bak");
                // A legacy writer or damaged disk can leave any length; recovery must not buffer it all.
                using (var output = File.Create(path))
                {
                    var block = Enumerable.Range(0, 65536).Select(i => (byte)(i % 251)).ToArray();
                    for (var i = 0; i < 145; i++) output.Write(block);
                }
                byte[] digest; using (var input = File.OpenRead(path)) digest = SHA256.HashData(input);
                Reject(() => store.Load());
                var restored = restoreSnapshot ? store.RestoreSnapshot(fingerprint) : store.RestoreBackup(store.BackupFingerprint());
                Assert(restored.Tasks.Single().Description == new string('中', 20000) && store.Load().Revision == restored.Revision, "verified recovery did not produce a readable task book");
                Assert(backup.SequenceEqual(File.ReadAllBytes(path + ".bak")), "recovery replaced the verified backup");
                var preserved = Path.Combine(store.SnapshotDirectory, Convert.ToHexString(digest) + ".json");
                using var evidence = File.OpenRead(preserved);
                Assert(evidence.Length == 145L * 65536 && SHA256.HashData(evidence).SequenceEqual(digest), "recovery lost or changed oversized primary evidence");
            });
            test("UX12 " + (restoreSnapshot ? "snapshot" : "backup") + " restore rejects revision growth beyond serialized byte boundary", () =>
            {
                var path = Path.Combine(temp, "task-recovery-byte-limit-" + restoreSnapshot, "tasks.json"); var store = new TaskStore(path);
                var book = new TaskBook(); for (var i = 0; i < 69; i++) Add(book);
                var tail = Add(book); tail.Description = "";
                var padding = 8 * 1024 * 1024 - JsonSerializer.SerializeToUtf8Bytes(book, Store.Json).Length;
                tail.Description = new string('中', padding / 6) + new string('a', padding % 6);
                book.Validate(); var bytes = JsonSerializer.SerializeToUtf8Bytes(book, Store.Json);
                Assert(bytes.Length == 8 * 1024 * 1024, "fixture must fill the readable byte boundary exactly");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path + ".bak", bytes);
                Directory.CreateDirectory(store.SnapshotDirectory); var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
                File.WriteAllBytes(Path.Combine(store.SnapshotDirectory, fingerprint + ".json"), bytes);
                File.WriteAllText(path, "{damaged primary"); var damaged = File.ReadAllBytes(path);
                Reject(() => { if (restoreSnapshot) store.RestoreSnapshot(fingerprint); else store.RestoreBackup(fingerprint); });
                Assert(damaged.SequenceEqual(File.ReadAllBytes(path)) && bytes.SequenceEqual(File.ReadAllBytes(path + ".bak")), "oversized restored revision replaced primary or backup");
            });
        }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception("oversized task operation was accepted");
    }
}
