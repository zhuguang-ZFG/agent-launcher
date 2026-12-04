using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class ApiHubAdminMigration
{
    private sealed record FileImage(string Name, byte[]? Before, string BeforeHash, byte[]? After, string AfterHash);
    private sealed record FrozenPlan(int SchemaVersion, string Target, ApiHubAdminMigrationReport Report, FileImage[] Files);
    private sealed record PendingPlan(int SchemaVersion, string Plan, bool Restoring);
    private static readonly string[] TargetNames = ["api-hub-admin.json", "api-hub-admin.json.bak", "api-hub.json", "api-hub.json.bak"];

    public static void Restore(string targetRoot, string migrationArchivePath) => WithTargetLocks(targetRoot, () =>
    {
        targetRoot = Path.GetFullPath(targetRoot); var pendingPath = Path.Combine(targetRoot, "new-api-migration.pending.json");
        var planPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(migrationArchivePath))!, "frozen-plan.aes.json");
        var plan = ReadPlan(targetRoot, planPath);
        if (File.Exists(pendingPath))
        {
            var pending = ReadPending(pendingPath);
            if (pending.Plan != planPath || !pending.Restoring) throw new InvalidDataException("请先恢复现有迁移事务。");
        }
        else
        {
            foreach (var file in plan.Files) RequireCurrent(targetRoot, file, false, false);
            Store.Save(pendingPath, new PendingPlan(2, planPath, true));
        }
        ApplyPlan(targetRoot, plan, true);
        Store.Save(Path.Combine(Path.GetDirectoryName(planPath)!, "restored.json"), new { RestoredAt = DateTimeOffset.UtcNow });
        File.Delete(pendingPath); return true;
    });

    private static ApiHubAdminMigrationReport CommitFrozen(string targetRoot, ApiHubState hubState, ApiHubAdminState adminState, ApiHubAdminMigrationReport report)
    {
        var hubBytes = JsonSerializer.SerializeToUtf8Bytes(hubState, Store.Json); var adminBytes = JsonSerializer.SerializeToUtf8Bytes(adminState, Store.Json);
        if (hubBytes.Length > 8 * 1024 * 1024 || adminBytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("迁移投影超过大小限制。");
        var before = TargetNames.ToDictionary(name => name, name => ReadTarget(targetRoot, name), StringComparer.Ordinal);
        var after = new Dictionary<string, byte[]?>(StringComparer.Ordinal)
        {
            ["api-hub.json"] = hubBytes, ["api-hub-admin.json"] = adminBytes,
            ["api-hub.json.bak"] = before["api-hub.json"] ?? before["api-hub.json.bak"],
            ["api-hub-admin.json.bak"] = before["api-hub-admin.json"] ?? before["api-hub-admin.json.bak"]
        };
        var plan = new FrozenPlan(2, targetRoot, report, TargetNames.Select(name => new FileImage(name, before[name], Digest(before[name]), after[name], Digest(after[name]))).ToArray());
        var planPath = Path.Combine(Path.GetDirectoryName(report.ArchivePath)!, "frozen-plan.aes.json");
        WriteEncrypted(new(targetRoot), planPath, JsonSerializer.SerializeToUtf8Bytes(plan, Store.Json));
        // Decrypt and validate the exact frozen bytes before allowing any target mutation.
        plan = ReadPlan(targetRoot, planPath);
        foreach (var file in plan.Files) RequireCurrent(targetRoot, file, true, false);
        Store.Save(Path.Combine(targetRoot, "new-api-migration.pending.json"), new PendingPlan(2, planPath, false));
        ApplyPlan(targetRoot, plan, false);
        Store.Save(Path.Combine(Path.GetDirectoryName(planPath)!, "report.json"), report);
        File.Delete(Path.Combine(targetRoot, "new-api-migration.pending.json")); return report;
    }

    private static ApiHubAdminMigrationReport ResumeFrozen(string targetRoot, string source, bool importOnly = false)
    {
        var pendingPath = Path.Combine(targetRoot, "new-api-migration.pending.json"); var pending = ReadPending(pendingPath);
        if (importOnly && pending.Restoring) throw new InvalidDataException("待继续的是恢复事务，请再次选择原归档执行恢复。");
        var plan = ReadPlan(targetRoot, pending.Plan);
        if (!string.Equals(plan.Report.Source, source, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("另一来源的冻结迁移未完成，请恢复该来源。");
        ApplyPlan(targetRoot, plan, pending.Restoring);
        Store.Save(Path.Combine(Path.GetDirectoryName(pending.Plan)!, pending.Restoring ? "restored.json" : "report.json"), plan.Report);
        File.Delete(pendingPath); return plan.Report;
    }
    private static PendingPlan ReadPending(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!document.RootElement.TryGetProperty("SchemaVersion", out var schema) || schema.GetInt32() != 2)
            throw new InvalidDataException("旧版未完成迁移缺少冻结计划，不能用变化后的来源自动恢复；请核对归档和目标备份。");
        return document.RootElement.Deserialize<PendingPlan>(Store.Json) ?? throw new InvalidDataException("冻结迁移标记无效。");
    }
    private static FrozenPlan ReadPlan(string targetRoot, string path)
    {
        var archiveRoot = Path.Combine(targetRoot, "new-api-migrations") + Path.DirectorySeparatorChar;
        path = Path.GetFullPath(path);
        if (!path.StartsWith(archiveRoot, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path) != "frozen-plan.aes.json") throw new InvalidDataException("冻结迁移计划不在当前工作区归档中。");
        var plain = ReadEncrypted(new(targetRoot), path);
        try
        {
            var plan = JsonSerializer.Deserialize<FrozenPlan>(plain, Store.Json) ?? throw new InvalidDataException("冻结迁移计划为空。");
            if (plan.SchemaVersion != 2 || !string.Equals(plan.Target, targetRoot, StringComparison.OrdinalIgnoreCase) || plan.Files.Length != TargetNames.Length
                || !plan.Files.Select(item => item.Name).Order(StringComparer.Ordinal).SequenceEqual(TargetNames.Order(StringComparer.Ordinal)))
                throw new InvalidDataException("冻结迁移目标或文件集合不匹配。");
            foreach (var file in plan.Files)
                if (Digest(file.Before) != file.BeforeHash || Digest(file.After) != file.AfterHash || file.Before?.Length > 8 * 1024 * 1024 || file.After?.Length > 8 * 1024 * 1024)
                    throw new InvalidDataException("冻结迁移内容摘要不匹配。");
            var hub = JsonSerializer.Deserialize<ApiHubState>(plan.Files.Single(item => item.Name == "api-hub.json").After!, Store.Json) ?? throw new InvalidDataException("冻结网关为空。"); hub.Validate();
            var admin = JsonSerializer.Deserialize<ApiHubAdminState>(plan.Files.Single(item => item.Name == "api-hub-admin.json").After!, Store.Json) ?? throw new InvalidDataException("冻结授权为空。"); admin.Validate();
            return plan;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    private static void ApplyPlan(string root, FrozenPlan plan, bool restoring)
    {
        foreach (var file in plan.Files) RequireCurrent(root, file, restoring, true);
        foreach (var file in plan.Files)
        {
            var value = restoring ? file.Before : file.After;
            if (Digest(ReadTarget(root, file.Name)) != Digest(value)) AtomicBytes(Path.Combine(root, file.Name), value);
        }
        foreach (var file in plan.Files)
            if (Digest(ReadTarget(root, file.Name)) != (restoring ? file.BeforeHash : file.AfterHash)) throw new IOException("迁移发布后的摘要不匹配。");
    }
    private static void RequireCurrent(string root, FileImage file, bool before, bool either)
    {
        var current = Digest(ReadTarget(root, file.Name));
        if (current != (before ? file.BeforeHash : file.AfterHash) && (!either || current != (before ? file.AfterHash : file.BeforeHash)))
            throw new InvalidDataException("目标已在迁移后变化，不能覆盖：" + file.Name);
    }
    private static byte[]? ReadTarget(string root, string name)
    {
        var path = Path.Combine(root, name);
        if (Directory.Exists(path)) throw new IOException("迁移目标是目录：" + name);
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("迁移目标超过大小限制。");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); return buffer.ToArray();
    }
    private static string Digest(byte[]? value) => value is null ? "absent" : Convert.ToHexString(SHA256.HashData(value));
    private static void AtomicBytes(string path, byte[]? value)
    {
        if (value is null) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { stream.Write(value); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void RejectPendingDirectory(string path) { if (Directory.Exists(path)) throw new InvalidDataException("迁移标记路径是目录。"); }
    private static T WithTargetLocks<T>(string root, Func<T> action)
    {
        root = Path.GetFullPath(root);
        var names = new[] { @"Local\AgentLauncher-api-hub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(root, "api-hub.json").ToUpperInvariant()))),
            @"Local\AgentLauncher-api-hub-admin-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(root, "api-hub-admin.json").ToUpperInvariant()))) };
        using var hub = new Mutex(false, names[0]); using var admin = new Mutex(false, names[1]);
        bool first = false, second = false;
        try
        {
            try { first = hub.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { first = true; }
            if (!first) throw new IOException("网关配置正在更新。");
            try { second = admin.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { second = true; }
            if (!second) throw new IOException("网关授权正在更新。");
            return action();
        }
        finally { if (second) admin.ReleaseMutex(); if (first) hub.ReleaseMutex(); }
    }
    private static void WriteEncrypted(ApiHubStore store, string path, byte[] plain)
    {
        var key = RandomNumberGenerator.GetBytes(32); var nonce = RandomNumberGenerator.GetBytes(12); var ciphertext = new byte[plain.Length]; var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16); aes.Encrypt(nonce, plain, ciphertext, tag);
            Store.Save(path, new { SchemaVersion = 1, ProtectedKey = store.Protect(Convert.ToBase64String(key)), Nonce = Convert.ToBase64String(nonce), Tag = Convert.ToBase64String(tag), Ciphertext = Convert.ToBase64String(ciphertext) });
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
    private static byte[] ReadEncrypted(ApiHubStore store, string path)
    {
        if (new FileInfo(path).Length > 128L * 1024 * 1024) throw new InvalidDataException("冻结计划超过大小上限。");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path)); var root = document.RootElement;
        var key = Convert.FromBase64String(store.Unprotect(root.GetProperty("ProtectedKey").GetString()!));
        var ciphertext = Convert.FromBase64String(root.GetProperty("Ciphertext").GetString()!); var plain = new byte[ciphertext.Length];
        try { using var aes = new AesGcm(key, 16); aes.Decrypt(Convert.FromBase64String(root.GetProperty("Nonce").GetString()!), ciphertext, Convert.FromBase64String(root.GetProperty("Tag").GetString()!), plain); return plain; }
        catch { CryptographicOperations.ZeroMemory(plain); throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
