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
    public static IReadOnlyList<ClashVergeImportCandidate> ReadVergeCandidates(string directory)
    {
        var indexPath = Path.Combine(Path.GetFullPath(directory), "profiles.yaml");
        if (new FileInfo(indexPath).Length > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("Verge 索引超过读取上限。");
        var lines = File.ReadAllLines(indexPath, Encoding.UTF8);
        var current = lines.FirstOrDefault(l => l.StartsWith("current:", StringComparison.Ordinal));
        var currentId = current is null ? "" : Scalar(current[8..]);
        var result = new List<ClashVergeImportCandidate>(); Dictionary<string, string>? entry = null;
        var entries = new List<(Dictionary<string, string> Fields, Dictionary<string, string> Selections)>();
        Dictionary<string, string>? selections = null; string? selectedGroup = null;
        foreach (var line in lines)
        {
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
                var source = ProfilePath(found); if (new FileInfo(source).Length > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("Verge 附件超过 2 MiB。");
                return File.ReadAllText(source, Encoding.UTF8);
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
            var path = Path.Combine(directory, "profiles", file); if (!File.Exists(path)) throw new FileNotFoundException("Verge 索引中的配置文件缺失。", path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Verge 配置不能是符号链接。");
            return path;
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
        var candidates = ReadVergeCandidates(directory); if (candidates.Count == 0) throw new InvalidDataException("未发现可导入的 remote/local 配置。");
        var root = dataRoot ?? Store.Root; var checkpoint = Path.Combine(root, CheckpointName); var archive = Path.Combine(root, ArchiveName);
        if (File.Exists(checkpoint) || File.Exists(archive)) throw new IOException("已有导入还原点或 Verge 迁移归档；请先核对现有迁移结果。");
        var state = ClashControllerService.LoadState(root);
        if (state.Profiles.Any(p => p.SubscriptionUrl.Length != 0 || p.LocalConfigPath.Length != 0)) throw new InvalidDataException("请先迁移应用已有的明文配置。");
        var archiveFiles = new List<ClashVergeArchiveFile>();
        var sourceFiles = new[] { Path.Combine(directory, "profiles.yaml"), Path.Combine(directory, "config.yaml"), Path.Combine(directory, "clash-verge.yaml"), Path.Combine(directory, "verge.yaml") }
            .Where(File.Exists).Concat(Directory.EnumerateFiles(Path.Combine(directory, "profiles"))).ToArray();
        if (sourceFiles.Length > 200 || sourceFiles.Sum(p => new FileInfo(p).Length) > 4 * 1024 * 1024) throw new InvalidDataException("Verge 迁移归档超过安全读取上限。");
        foreach (var path in sourceFiles)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("不支持链接文件或超过 2 MiB 的配置。");
            archiveFiles.Add(new(Path.GetRelativePath(directory, path), ClashProfileSecrets.Protect(File.ReadAllText(path, Encoding.UTF8))));
        }
        Directory.CreateDirectory(root); Store.Save(checkpoint, state);
        try
        {
            Store.Save(archive, archiveFiles);
            Store.Save(Path.Combine(root, ArchiveMarker), new { OwnsArchive = true });
            ClashGeoDataAssets.CopyAvailable(directory, Path.Combine(root, "clash-assets"));
            Guid? active = null;
            foreach (var candidate in candidates)
            {
                var imported = ClashControllerService.ImportLocalProfile(candidate.Name, candidate.ConfigPath, root);
                var importedState = ClashControllerService.LoadState(root);
                var saved = importedState.Profiles.Single(p => p.Id == imported.Id);
                saved.EncryptedSubscriptionUrl = candidate.EncryptedSubscriptionUrl; saved.EncryptedEnhancements = candidate.EncryptedEnhancements;
                saved.AutoUpdate = candidate.AutoUpdate; saved.UpdateIntervalMinutes = candidate.UpdateIntervalMinutes; saved.SelectedNodes = candidate.SelectedNodes;
                saved.LastRefreshAttemptUtc = DateTimeOffset.UtcNow;
                ClashControllerService.SaveState(importedState, root); if (candidate.IsCurrent) active = imported.Id;
            }
            if (active is not null) ClashControllerService.SetActiveProfile(active.Value, root);
            return new(candidates.Count, archiveFiles.Count, active);
        }
        catch { ClashControllerService.SaveState(state, root); File.Delete(archive); File.Delete(archive + ".bak"); DiscardCheckpoint(root); throw; }
    }
    public static ClashProfileEntry ImportWithCheckpoint(string name, string path, string? dataRoot = null)
    {
        var state = ClashControllerService.LoadState(dataRoot);
        if (state.Profiles.Any(p => p.SubscriptionUrl.Length != 0 || p.LocalConfigPath.Length != 0)) throw new InvalidDataException("请先迁移应用已有的明文配置。");
        var checkpoint = Path.Combine(dataRoot ?? Store.Root, CheckpointName);
        if (File.Exists(checkpoint)) throw new IOException("已有导入还原点，请先保留当前导入或还原，然后创建下一次还原点。");
        Directory.CreateDirectory(dataRoot ?? Store.Root);
        Store.Save(checkpoint, state);
        return ClashControllerService.ImportLocalProfile(name, path, dataRoot);
    }
    public static void RestoreCheckpoint(string? dataRoot = null)
    {
        var path = Path.Combine(dataRoot ?? Store.Root, CheckpointName);
        var state = Store.Read<ClashStoreState>(path) ?? throw new FileNotFoundException("没有可用的导入还原点。");
        ClashControllerService.SaveState(state, dataRoot);
        if (File.Exists(Path.Combine(dataRoot ?? Store.Root, ArchiveMarker)))
        { File.Delete(Path.Combine(dataRoot ?? Store.Root, ArchiveName)); File.Delete(Path.Combine(dataRoot ?? Store.Root, ArchiveName) + ".bak"); }
        DiscardCheckpoint(dataRoot);
    }
    public static void DiscardCheckpoint(string? dataRoot = null)
    {
        var path = Path.Combine(dataRoot ?? Store.Root, CheckpointName); File.Delete(path); File.Delete(path + ".bak");
        var marker = Path.Combine(dataRoot ?? Store.Root, ArchiveMarker); File.Delete(marker); File.Delete(marker + ".bak");
    }
}
