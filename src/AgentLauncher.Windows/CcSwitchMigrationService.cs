using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class CcSwitchMigrationPlan : IDisposable
{
    internal Guid Owner { get; }
    internal CcSwitchSourceSnapshot Source { get; }
    internal ApiHubState Candidate { get; }
    internal string BeforeHash { get; }
    internal bool Consumed { get; private set; }
    public CcSwitchMigrationSummary Summary { get; }
    internal CcSwitchMigrationPlan(Guid owner, CcSwitchSourceSnapshot source, ApiHubState candidate, string beforeHash, CcSwitchMigrationSummary summary)
    { Owner = owner; Source = source; Candidate = candidate; BeforeHash = beforeHash; Summary = summary; }
    public void Dispose() { Consumed = true; foreach (var file in Source.Files) CryptographicOperations.ZeroMemory(file.Content); }
}

public sealed class CcSwitchMcpApplyPlan : IDisposable
{
    private readonly HubMcpPreview preview;
    private readonly Action apply;
    public string Summary => preview.Summary;
    public string TargetPath => preview.ConfigPath;
    internal CcSwitchMcpApplyPlan(HubMcpPreview preview, Action apply) { this.preview = preview; this.apply = apply; }
    public void Apply() => apply();
    public void Dispose() => preview.Dispose();
}

public sealed class CcSwitchMigrationService
{
    private readonly string root;
    private readonly string migrationRoot;
    private readonly ApiHubStore store;
    private readonly Func<string, CcSwitchSourceSnapshot> readSource;
    private readonly Guid owner = Guid.NewGuid();
    public string TargetRoot => root;
    internal Action<string>? FaultInjector { get; set; }

    public CcSwitchMigrationService(string targetRoot) : this(targetRoot, CcSwitchMigrationSource.Read) { }
    internal CcSwitchMigrationService(string targetRoot, Func<string, CcSwitchSourceSnapshot> readSource)
    {
        if (!Path.IsPathFullyQualified(targetRoot)) throw new ArgumentException("迁移目标必须是绝对路径。");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot)); CcSwitchMigrationSource.RejectReparse(root);
        migrationRoot = Path.Combine(root, "cc-switch-migrations"); store = new(root); this.readSource = readSource;
    }

    public Task<CcSwitchMigrationPlan> PreviewAsync(string sourceDatabase, CancellationToken cancellationToken = default) => Task.Run(() => Preview(sourceDatabase), cancellationToken);
    public CcSwitchMigrationPlan Preview(string sourceDatabase)
    {
        var source = readSource(sourceDatabase);
        if (IsChild(source.SourcePath, root) || IsChild(root, Path.GetDirectoryName(source.SourcePath)!)) throw new InvalidDataException("源 CC Switch 与迁移目标目录不能包含彼此。");
        var current = store.Load(); var (candidate, mappings, prompts) = CcSwitchMigrationMapper.Project(source, current, store);
        var fingerprint = CcSwitchMigrationSource.Fingerprint(source);
        var skillRows = source.Tables.GetValueOrDefault("skills") ?? [];
        var skills = skillRows.Select(row =>
        {
            var relative = CcSwitchMigrationMapper.Text(row, "directory").Replace('\\', '/').Trim('/');
            var prefix = "skills/" + relative + "/";
            var files = source.Files.Count(file => file.LinkTarget is null && file.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return new CcSwitchSkillMapping(CcSwitchMigrationMapper.Text(row, "id"), CcSwitchMigrationMapper.SafeName(CcSwitchMigrationMapper.Text(row, "name")),
                relative, relative, files, files > 0 ? "可导入托管目录" : "记录已归档；源文件缺失或为链接");
        }).ToArray();
        var summary = new CcSwitchMigrationSummary(source.SourcePath, fingerprint, DateTimeOffset.UtcNow,
            source.Tables.Where(pair => pair.Key != "sqlite_master").ToDictionary(pair => pair.Key, pair => pair.Value.Length, StringComparer.Ordinal),
            mappings, skills, source.Files.Length, source.Files.Sum(file => (long)file.Content.Length),
            (source.Tables.GetValueOrDefault("mcp_servers") ?? []).Length, prompts,
            [.. source.Notices, "MCP 命令与 env 仅保存在加密归档，需另行预览应用到明确的客户端目录。", "旧代理端口/故障转移策略、全局 settings、定价及第三方动态脚本仅归档，不自动套用到 Hub。", "映射成功不表示网络已验证；不会自动启动网关或改写原客户端配置。", "含凭据样式或不能验证的提示词仅加密归档，未写入明文提示词库。"]);
        return new(owner, source, candidate, StateHash(current), summary);
    }

    public Task<CcSwitchMigrationReceipt> ApplyAsync(CcSwitchMigrationPlan plan) => Task.Run(() => Apply(plan));
    public CcSwitchMigrationReceipt Apply(CcSwitchMigrationPlan plan)
    {
        if (plan.Owner != owner || plan.Consumed) throw new InvalidOperationException("迁移预览已失效，请重新读取。");
        return WithTargetLock(() =>
        {
            var current = store.Load();
            if (StateHash(current) != plan.BeforeHash) throw new InvalidOperationException("目标 Hub 配置在预览后发生变化，未执行迁移。");
            VerifySource(plan);
            var prior = ReadHistory().FirstOrDefault(receipt => receipt.Phase == "Applied" && receipt.SourceFingerprint == plan.Summary.SourceFingerprint && receipt.AfterStateHash == plan.BeforeHash);
            if (prior is not null && StateHash(plan.Candidate) == plan.BeforeHash) return prior;
            var id = Guid.NewGuid();
            var archiveRelative = id.ToString("N") + "/source.protected.json";
            var skillRelative = "managed-skills/cc-switch/" + CcSwitchMigrationSource.Hash(Encoding.UTF8.GetBytes(plan.Source.SourcePath.ToUpperInvariant()))[..16] + "/" + plan.Summary.SourceFingerprint;
            var archivePath = CcSwitchMigrationSource.Child(migrationRoot, archiveRelative);
            CcSwitchMigrationArchive.Write(archivePath, new(1, plan.Source, current), store);
            var verified = CcSwitchMigrationArchive.Read(archivePath, store);
            if (CcSwitchMigrationSource.Fingerprint(verified.Source) != plan.Summary.SourceFingerprint || StateHash(verified.BeforeState) != plan.BeforeHash)
                throw new InvalidDataException("恢复点回读验证失败，目标配置尚未修改。");
            var receipt = new CcSwitchMigrationReceipt(id, DateTimeOffset.UtcNow, plan.Summary.SourceFingerprint, plan.BeforeHash,
                StateHash(plan.Candidate), archiveRelative, skillRelative, "Prepared", plan.Summary);
            SaveReceipt(receipt);
            MaterializeSkills(plan.Source, skillRelative);
            VerifySource(plan);
            // Holding the same named mutex as ApiHubStore closes the load/check/save race with other Hub writers.
            if (StateHash(store.Load()) != plan.BeforeHash) throw new InvalidOperationException("目标配置被修改，保留恢复点并停止迁移。");
            store.Save(plan.Candidate);
            FaultInjector?.Invoke("after-hub-save");
            if (StateHash(store.Load()) != receipt.AfterStateHash) throw new IOException("迁移写入后核对失败，请使用恢复点核对。");
            receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "Applied" }; SaveReceipt(receipt);
            return receipt;
        });
    }

    public IReadOnlyList<CcSwitchMigrationReceipt> ReadHistory()
    {
        if (!Directory.Exists(migrationRoot)) return [];
        CcSwitchMigrationSource.RejectReparse(migrationRoot);
        return Directory.EnumerateFiles(migrationRoot, "receipt-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(100)
            .Select(path => { CcSwitchMigrationSource.RejectReparse(path); return Store.Read<CcSwitchMigrationReceipt>(path) ?? throw new InvalidDataException("迁移回执为空。"); }).ToArray();
    }

    public Task<CcSwitchMigrationReceipt> RestoreAsync(Guid receiptId) => Task.Run(() => Restore(receiptId));
    public CcSwitchMigrationReceipt Restore(Guid receiptId) => WithTargetLock(() =>
    {
        var receipt = ReadReceipt(receiptId);
        if (receipt.Phase is not ("Applied" or "Prepared" or "Restoring")) throw new InvalidOperationException("该记录不可恢复。");
        var currentHash = StateHash(store.Load());
        if (currentHash != receipt.AfterStateHash && !((receipt.Phase is "Prepared" or "Restoring") && currentHash == receipt.BeforeStateHash))
            throw new InvalidOperationException("迁移之后 Hub 配置已变化，拒绝用旧恢复点覆盖。");
        var payload = ReadArchive(receipt);
        if (StateHash(payload.BeforeState) != receipt.BeforeStateHash) throw new InvalidDataException("恢复点与回执不匹配。");
        var skillPath = CcSwitchMigrationSource.Child(root, receipt.ManagedSkillsRelativePath);
        if (Directory.Exists(skillPath)) VerifySkillTree(payload.Source, skillPath);
        // Persist intent before touching the Hub so a crash after its restore can finish the receipt.
        if (receipt.Phase != "Restoring")
        {
            receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "Restoring" }; SaveReceipt(receipt);
        }
        FaultInjector?.Invoke("after-restore-intent");
        if (currentHash != receipt.BeforeStateHash)
        {
            store.Save(payload.BeforeState);
            FaultInjector?.Invoke("after-restore-hub-save");
        }
        if (StateHash(store.Load()) != receipt.BeforeStateHash) throw new IOException("恢复配置后核对失败。");
        // Keep managed skill files as evidence. The receipt marks this snapshot inactive instead of deleting user files.
        receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "Restored" }; SaveReceipt(receipt); return receipt;
    });

    public CcSwitchMcpApplyPlan PreviewMcp(Guid receiptId, string client, string clientDirectory)
    {
        var receipt = ReadReceipt(receiptId);
        if (receipt.Phase != "Applied") throw new InvalidOperationException("请先完成加密归档与迁移，再应用 MCP。");
        var source = ReadArchive(receipt).Source;
        var servers = CcSwitchMigrationMapper.McpServers(source, client);
        if (servers.Length == 0) throw new InvalidOperationException("源配置未为此客户端启用任何可应用 MCP。");
        var manager = CreateMcpManager(receipt.Id, client, clientDirectory);
        var preview = client == "claude" ? manager.PreviewClaude(servers) : manager.PreviewCodex(servers);
        return new(preview, () => WithTargetLock(() =>
        {
            var current = ReadReceipt(receipt.Id);
            if (current.Phase != "Applied" || current.At != receipt.At || current.SourceFingerprint != receipt.SourceFingerprint
                || current.ArchiveRelativePath != receipt.ArchiveRelativePath || current.AfterStateHash != receipt.AfterStateHash)
                throw new InvalidOperationException("迁移记录在预览后已变化，未写入客户端。请重新预览。");
            manager.Apply(preview);
            return true;
        }));
    }

    public void RestoreMcp(Guid receiptId, string client, string clientDirectory)
    {
        var manager = CreateMcpManager(ReadReceipt(receiptId).Id, client, clientDirectory);
        if (client == "claude") manager.RestoreClaude(); else manager.RestoreCodex();
    }

    public HubMcpStatus InspectMcp(Guid receiptId, string client, string clientDirectory)
    {
        var manager = CreateMcpManager(ReadReceipt(receiptId).Id, client, clientDirectory);
        return client == "claude" ? manager.InspectClaude() : manager.InspectCodex();
    }

    public static string ResolveMcpTargetPath(string client, string clientDirectory) => client switch
    {
        "claude" => ApiHubMcpSettings.ResolveClaudeMcpPath(clientDirectory),
        "codex" when Path.IsPathFullyQualified(clientDirectory) => Path.Combine(Path.GetFullPath(clientDirectory), "config.toml"),
        "codex" => throw new InvalidDataException("请选择 CODEX_HOME 的绝对路径。"),
        _ => throw new ArgumentException("客户端无效。", nameof(client))
    };

    private ApiHubMcpSettings CreateMcpManager(Guid receiptId, string client, string clientDirectory)
    {
        var evidence = Path.Combine(migrationRoot, receiptId.ToString("N"), "mcp-apply");
        return client switch
        {
            "claude" => new(evidence, claudeConfigPathOrDir: clientDirectory),
            "codex" => new(evidence, codexHome: clientDirectory),
            _ => throw new ArgumentException("客户端无效。", nameof(client))
        };
    }

    private CcSwitchArchivePayload ReadArchive(CcSwitchMigrationReceipt receipt)
    {
        var payload = CcSwitchMigrationArchive.Read(CcSwitchMigrationSource.Child(migrationRoot, receipt.ArchiveRelativePath), store);
        if (CcSwitchMigrationSource.Fingerprint(payload.Source) != receipt.SourceFingerprint) throw new InvalidDataException("迁移源归档与回执不匹配。");
        return payload;
    }
    private CcSwitchMigrationReceipt ReadReceipt(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("迁移记录标识无效。");
        var path = ReceiptPath(id); CcSwitchMigrationSource.RejectReparse(path);
        var receipt = Store.Read<CcSwitchMigrationReceipt>(path) ?? throw new InvalidDataException("迁移记录不存在。");
        if (receipt.Id != id) throw new InvalidDataException("迁移记录身份不一致。");
        return receipt;
    }
    private void VerifySource(CcSwitchMigrationPlan plan)
    {
        var current = readSource(plan.Source.SourcePath);
        if (CcSwitchMigrationSource.Fingerprint(current) != plan.Summary.SourceFingerprint) throw new InvalidOperationException("CC Switch 的数据库或文件在预览后变化，未继续写入目标。请重新预览。");
    }
    private string ReceiptPath(Guid id) => Path.Combine(migrationRoot, "receipt-" + id.ToString("N") + ".json");
    private void SaveReceipt(CcSwitchMigrationReceipt receipt)
    {
        var path = ReceiptPath(receipt.Id); CcSwitchMigrationSource.RejectReparse(path); CcSwitchMigrationSource.RejectReparse(path + ".bak"); Store.Save(path, receipt);
    }
    private void MaterializeSkills(CcSwitchSourceSnapshot source, string relative)
    {
        var final = CcSwitchMigrationSource.Child(root, relative);
        if (Directory.Exists(final)) { VerifySkillTree(source, final); return; }
        var parent = Path.GetDirectoryName(final)!; CcSwitchMigrationSource.RejectReparse(parent); Directory.CreateDirectory(parent);
        var stage = Path.Combine(parent, ".staging-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stage);
        foreach (var file in SkillFiles(source))
        {
            var target = CcSwitchMigrationSource.Child(stage, file.RelativePath["skills/".Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, file.Content);
        }
        VerifySkillTree(source, stage); Directory.Move(stage, final);
    }
    private static IEnumerable<CcSwitchSourceFile> SkillFiles(CcSwitchSourceSnapshot source) => source.Files.Where(file => file.LinkTarget is null && file.RelativePath.StartsWith("skills/", StringComparison.Ordinal));
    private static void VerifySkillTree(CcSwitchSourceSnapshot source, string directory)
    {
        CcSwitchMigrationSource.RejectReparse(directory);
        var expected = SkillFiles(source).ToArray();
        var actual = new List<string>(); var pending = new Stack<string>(); pending.Push(directory);
        while (pending.Count > 0)
            foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos())
            {
                CcSwitchMigrationSource.RejectReparse(entry.FullName);
                if (entry is DirectoryInfo nested) pending.Push(nested.FullName); else actual.Add(entry.FullName);
            }
        if (actual.Count != expected.Length) throw new InvalidDataException("托管技能文件数已变化，保留用户改动并停止。");
        foreach (var file in expected)
        {
            var path = CcSwitchMigrationSource.Child(directory, file.RelativePath["skills/".Length..]);
            if (!File.Exists(path) || new FileInfo(path).Length != file.Content.Length || CcSwitchMigrationSource.Hash(File.ReadAllBytes(path)) != CcSwitchMigrationSource.Hash(file.Content))
                throw new InvalidDataException("托管技能内容已变化，保留用户改动并停止。");
        }
    }
    internal static string StateHash(ApiHubState state) => CcSwitchMigrationSource.Hash(JsonSerializer.SerializeToUtf8Bytes(state, Store.Json));
    private T WithTargetLock<T>(Func<T> operation)
    {
        var path = Path.Combine(root, "api-hub.json");
        var name = @"Local\AgentLauncher-api-hub-" + CcSwitchMigrationSource.Hash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        using var mutex = new Mutex(false, name); bool held;
        try { held = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException("Hub 配置正在更新，请稍后重试。");
        try { CcSwitchMigrationSource.RejectReparse(root); return operation(); }
        finally { mutex.ReleaseMutex(); }
    }
    private static bool IsChild(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
