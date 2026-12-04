using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ClashMigrationService
{
    private const string CheckpointName = "clash-import-checkpoint.json";
    private const string ArchiveName = "clash-verge-migration-archive.json";
    private const string ArchiveMarker = "clash-import-checkpoint-owns-archive.json";
    private const string TransactionName = "clash-import-transaction.json";
    private sealed record ImportTransaction(int SchemaVersion, string Phase, string OriginalHash, string BeforeHash, string AfterHash);

    public static string? FindVergeDirectory()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "io.github.clash-verge-rev.clash-verge-rev");
        return Directory.Exists(path) ? path : null;
    }
    public static IReadOnlyList<string> FindVergeConfigs(string directory)
    {
        var root = Path.GetFullPath(directory); var paths = new List<string>();
        var effective = Path.Combine(root, "clash-verge.yaml"); if (File.Exists(effective)) paths.Add(effective);
        var profiles = Path.Combine(root, "profiles");
        if (Directory.Exists(profiles) && File.Exists(Path.Combine(root, "profiles.yaml"))) paths.AddRange(ReadVergeCandidates(root).Select(p => p.ConfigPath));
        return paths;
    }
    public static string EffectiveConfigPath(string directory)
    {
        var effective = Path.Combine(directory, "clash-verge.yaml");
        if (!File.Exists(effective)) throw new FileNotFoundException("未找到 Verge 生成的 clash-verge.yaml；config.yaml 仅含 GUI 基础设置，不是完整运行配置。", effective);
        return effective;
    }
    public static IReadOnlyList<ClashVergeImportCandidate> ReadVergeCandidates(string directory) => ReadVergeCandidates(Path.GetFullPath(directory), null);

    private static IReadOnlyList<ClashVergeImportCandidate> ReadVergeCandidates(string directory, IReadOnlyDictionary<string, string>? snapshot)
    {
        using var reader = new StringReader(ReadSource(Path.Combine(directory, "profiles.yaml")));
        var currentId = "";
        var hasCurrent = false;
        var result = new List<ClashVergeImportCandidate>(); Dictionary<string, string>? entry = null;
        var entries = new List<(Dictionary<string, string> Fields, Dictionary<string, string> Selections)>();
        Dictionary<string, string>? selections = null; string? selectedGroup = null;
        while (reader.ReadLine() is { } line)
        {
            if (!hasCurrent && line.StartsWith("current:", StringComparison.Ordinal))
            {
                currentId = Scalar(line[8..]);
                hasCurrent = true;
            }
            if (line.StartsWith("- uid:", StringComparison.Ordinal))
            {
                entry = new(StringComparer.Ordinal) { ["uid"] = Scalar(line[6..]) }; selections = new(StringComparer.Ordinal); selectedGroup = null;
                entries.Add((entry, selections));
            }
            else if (entry is not null)
            {
                var field = Regex.Match(line, @"^  ([a-z_-]+):\s*(.*)$");
                if (field.Success && field.Groups[1].Value is "name" or "type" or "file" or "url") entry[field.Groups[1].Value] = Scalar(field.Groups[2].Value);
                var option = Regex.Match(line, @"^    (merge|script|rules|proxies|groups|update_interval|allow_auto_update):\s*(.*)$");
                if (option.Success) entry["option-" + option.Groups[1].Value] = Scalar(option.Groups[2].Value);
                if (line.StartsWith("  - name:", StringComparison.Ordinal)) selectedGroup = Scalar(line[9..]);
                if (line.StartsWith("    now:", StringComparison.Ordinal) && selectedGroup is not null) selections![selectedGroup] = Scalar(line[8..]);
            }
        }
        foreach (var item in entries)
        {
            entry = item.Fields;
            if (!entry.TryGetValue("type", out var type) || type is not ("remote" or "local")) continue;
            var path = ProfilePath(entry);
            var id = entry["uid"]; var name = entry.GetValueOrDefault("name", id);
            var url = entry.GetValueOrDefault("url", "");
            if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))) throw new InvalidDataException("Verge 订阅地址不是 HTTP/HTTPS。");
            string Attachment(string uid)
            {
                var found = entries.FirstOrDefault(e => e.Fields.GetValueOrDefault("uid") == uid).Fields;
                if (found is null) return "";
                return ReadSource(ProfilePath(found));
            }
            var bundle = new ClashEnhancementBundle
            {
                GlobalMerge = Attachment("Merge"), GlobalScript = Attachment("Script"),
                ProfileMerge = Attachment(entry.GetValueOrDefault("option-merge", "")), ProfileScript = Attachment(entry.GetValueOrDefault("option-script", "")),
                Rules = Attachment(entry.GetValueOrDefault("option-rules", "Rules")), Proxies = Attachment(entry.GetValueOrDefault("option-proxies", "Proxies")), Groups = Attachment(entry.GetValueOrDefault("option-groups", "Groups"))
            };
            result.Add(new(id, name, path, id == currentId, url.Length == 0 ? "" : ClashProfileSecrets.Protect(url))
            {
                EncryptedEnhancements = ClashProfileSecrets.Protect(JsonSerializer.Serialize(bundle, Store.Json)),
                AutoUpdate = entry.GetValueOrDefault("option-allow_auto_update") == "true",
                UpdateIntervalMinutes = int.TryParse(entry.GetValueOrDefault("option-update_interval"), out var minutes) ? Math.Clamp(minutes, 5, 10080) : 1440,
                SelectedNodes = item.Selections
            });
        }
        return result;
        string ProfilePath(Dictionary<string, string> fields)
        {
            if (!fields.TryGetValue("file", out var file) || file != Path.GetFileName(file) || Path.IsPathRooted(file)) throw new InvalidDataException("Verge 配置文件名越界。");
            var path = Path.Combine(directory, "profiles", file);
            if (snapshot is null)
            {
                if (!File.Exists(path)) throw new FileNotFoundException("Verge 索引中的配置文件缺失。", path);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Verge 配置不能是符号链接。");
            }
            else if (!snapshot.ContainsKey(path)) throw new FileNotFoundException("Verge 索引中的配置文件缺失。", path);
            return path;
        }

        string ReadSource(string path)
        {
            if (snapshot is not null && snapshot.TryGetValue(path, out var content)) return content;
            if (snapshot is not null) throw new FileNotFoundException("Verge 索引或附件缺失。", path);
            long remaining = ClashProfileSecrets.MaxConfigBytes;
            return ReadSourceFile(path, ref remaining);
        }
    }
    private static string Scalar(string value)
    {
        value = value.Trim();
        if (value.StartsWith('"')) return JsonSerializer.Deserialize<string>(value) ?? "";
        if (value.StartsWith('\'') && value.EndsWith('\'')) return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        var comment = value.IndexOf(" #", StringComparison.Ordinal); if (comment >= 0) value = value[..comment];
        return value is "null" or "~" ? "" : value;
    }
    public static ClashVergeImportSummary ImportVergeProfiles(string directory, string? dataRoot = null)
    {
        directory = Path.GetFullPath(directory);
        var profiles = Path.Combine(directory, "profiles");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(profiles) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Verge 配置目录不能是符号链接。");
        var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long remaining = 4 * 1024 * 1024;
        var files = new[] { "profiles.yaml", "config.yaml", "clash-verge.yaml", "verge.yaml" }
            .Select(name => Path.Combine(directory, name)).Where(File.Exists).Concat(Directory.EnumerateFiles(profiles));
        foreach (var path in files)
        {
            if (snapshot.Count == 200) throw new InvalidDataException("Verge 迁移归档超过安全读取上限。");
            snapshot.Add(path, ReadSourceFile(path, ref remaining));
        }
        var candidates = ReadVergeCandidates(directory, snapshot);
        if (candidates.Count == 0) throw new InvalidDataException("未发现可导入的 remote/local 配置。");
        var entries = new List<ClashProfileEntry>(candidates.Count);
        Guid? active = null;
        foreach (var candidate in candidates)
        {
            var entry = ClashControllerService.CreateLocalProfile(candidate.Name, snapshot[candidate.ConfigPath]);
            entry.EncryptedSubscriptionUrl = candidate.EncryptedSubscriptionUrl;
            entry.EncryptedEnhancements = candidate.EncryptedEnhancements;
            entry.AutoUpdate = candidate.AutoUpdate;
            entry.UpdateIntervalMinutes = candidate.UpdateIntervalMinutes;
            entry.SelectedNodes = candidate.SelectedNodes;
            entry.LastRefreshAttemptUtc = DateTimeOffset.UtcNow;
            entries.Add(entry);
            if (candidate.IsCurrent) active = entry.Id;
        }
        var archive = snapshot.Select(file => new ClashVergeArchiveFile(Path.GetRelativePath(directory, file.Key), ClashProfileSecrets.Protect(file.Value))).ToArray();
        return WithStateLock(dataRoot, root =>
        {
            var state = LoadImportState(root);
            ClashGeoDataAssets.CopyAvailable(directory, Path.Combine(root, "clash-assets"));
            var archivePath = Path.Combine(root, ArchiveName);
            PreservePreviousArchive(root, archivePath);
            Store.Save(archivePath, archive);
            PublishImport(root, state, () =>
            {
                foreach (var entry in entries) ClashControllerService.AddProfile(state, entry);
                if (active is Guid id) ClashControllerService.SelectActiveProfile(state, id);
            });
            return new ClashVergeImportSummary(entries.Count, archive.Length, active);
        });
    }

    public static ClashProfileEntry ImportWithCheckpoint(string name, string path, string? dataRoot = null)
    {
        long remaining = ClashProfileSecrets.MaxConfigBytes;
        var entry = ClashControllerService.CreateLocalProfile(name, ReadSourceFile(path, ref remaining));
        return WithStateLock(dataRoot, root =>
        {
            var state = LoadImportState(root);
            PublishImport(root, state, () => ClashControllerService.AddProfile(state, entry));
            return entry;
        });
    }

    public static void CheckRestoreCheckpoint(string? dataRoot = null) => WithStateLock(dataRoot, root =>
    {
        _ = ReadRestorePlan(root, out _);
        return true;
    });

    public static void RestoreCheckpoint(string? dataRoot = null) => WithStateLock(dataRoot, root =>
    {
        var transaction = ReadRestorePlan(root, out var restorePending);
        var path = Path.Combine(root, TransactionName);
        if (transaction.Phase != "Restored")
        {
            if (restorePending)
            {
                var checkpoint = Path.Combine(root, CheckpointName);
                using var stream = OpenRecord(checkpoint);
                if (Fingerprint(stream) != transaction.BeforeHash) throw new InvalidDataException("导入还原点已变化；当前配置保留。");
                stream.Position = 0;
                var before = JsonSerializer.Deserialize<ClashStoreState>(stream, Store.Json) ?? throw new InvalidDataException("导入还原点无效；当前配置保留。");
                if (transaction.Phase != "Restoring") Store.Save(path, transaction with { Phase = "Restoring" });
                ClashControllerService.SaveState(before, root);
            }
            Store.Save(path, transaction with { Phase = "Restored" });
        }
        ClearCheckpoint(root);
        return true;
    });

    public static void DiscardCheckpoint(string? dataRoot = null) => WithStateLock(dataRoot, root =>
    {
        ClearCheckpoint(root);
        return true;
    });

    private static ClashStoreState LoadImportState(string root)
    {
        if (File.Exists(Path.Combine(root, CheckpointName)) || File.Exists(Path.Combine(root, TransactionName)))
            throw new IOException("已有导入还原点，请先保留当前导入或还原，然后创建下一次还原点。");
        var state = ClashControllerService.LoadState(root);
        if (state.Profiles.Any(p => p.SubscriptionUrl.Length != 0 || p.LocalConfigPath.Length != 0))
            throw new InvalidDataException("请先迁移应用已有的明文配置。");
        return state;
    }

    private static void PublishImport(string root, ClashStoreState state, Action apply)
    {
        var checkpoint = Path.Combine(root, CheckpointName);
        var path = Path.Combine(root, TransactionName);
        var original = Fingerprint(ClashControllerService.GetStorePath(root));
        Store.Save(checkpoint, state);
        apply();
        var transaction = new ImportTransaction(1, "Prepared", original, Fingerprint(checkpoint),
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state, Store.Json))));
        Store.Save(path, transaction);
        ClashControllerService.SaveState(state, root);
        Store.Save(path, transaction with { Phase = "Applied" });
    }

    private static ImportTransaction ReadRestorePlan(string root, out bool restorePending)
    {
        var checkpoint = Path.Combine(root, CheckpointName);
        var transaction = Store.Read<ImportTransaction>(Path.Combine(root, TransactionName));
        if (transaction is null)
        {
            if (File.Exists(checkpoint)) throw new InvalidDataException("还原点缺少可核对的导入结果；当前配置保留，可选择清除旧还原点。");
            throw new FileNotFoundException("没有可用的导入还原点。");
        }
        if (transaction.SchemaVersion != 1) throw new InvalidDataException("无法识别导入还原记录；当前配置保留。");
        restorePending = false;
        if (transaction.Phase == "Restored") return transaction;
        if (transaction.Phase is not ("Prepared" or "Applied" or "Restoring") || transaction.BeforeHash == "missing" || transaction.BeforeHash != Fingerprint(checkpoint))
            throw new InvalidDataException("导入还原点无法核对；当前配置保留。");
        var current = Fingerprint(ClashControllerService.GetStorePath(root));
        if ((transaction.Phase == "Prepared" && current == transaction.OriginalHash) || (transaction.Phase == "Restoring" && current == transaction.BeforeHash))
            return transaction;
        if (current == "missing" || current != transaction.AfterHash)
            throw new IOException("代理配置在导入后已变化，未覆盖后来更改；可选择保留当前配置并清除还原点。");
        restorePending = true;
        return transaction;
    }

    private static T WithStateLock<T>(string? dataRoot, Func<string, T> action)
    {
        var path = ClashControllerService.GetStorePath(dataRoot);
        return Store.WithFileLock(path, () => action(Path.GetDirectoryName(path)!));
    }

    private static string Fingerprint(string path)
    {
        try
        {
            using var stream = OpenRecord(path);
            return Fingerprint(stream);
        }
        catch (FileNotFoundException) { return "missing"; }
        catch (DirectoryNotFoundException) { return "missing"; }
    }

    private static FileStream OpenRecord(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static string Fingerprint(FileStream stream)
    {
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("代理记录超出读取上限。");
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string ReadSourceFile(string path, ref long remaining)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Verge 配置不能是符号链接。");
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > ClashProfileSecrets.MaxConfigBytes || stream.Length > remaining) throw new InvalidDataException("Verge 配置超过安全读取上限。");
        remaining -= stream.Length;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void PreservePreviousArchive(string root, string archive)
    {
        var backup = archive + ".bak";
        if (!File.Exists(archive) && !File.Exists(backup)) return;
        var history = Path.Combine(root, "clash-verge-archives", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(history);
        var retained = Path.Combine(history, ArchiveName);
        if (File.Exists(archive)) File.Move(archive, retained);
        if (File.Exists(backup)) File.Move(backup, retained + ".bak");
    }

    private static void ClearCheckpoint(string root)
    {
        Delete(CheckpointName);
        Delete(ArchiveMarker);
        Delete(TransactionName);
        void Delete(string name)
        {
            var path = Path.Combine(root, name);
            File.Delete(path + ".bak");
            File.Delete(path);
        }
    }
}
