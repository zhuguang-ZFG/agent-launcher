using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record ApiHubAdminMigrationIssue(string Entity, long SourceId, string Code);
public sealed record ApiHubAdminMigrationReport(string Source, string ArchivePath, Dictionary<string, int> ArchivedTables,
    int SourceChannels, int ImportedUpstreams, int EnabledUpstreams, int ImportedUsers, int ImportedTokens,
    ApiHubAdminMigrationIssue[] Issues);

public static partial class ApiHubAdminMigration
{
    private static readonly string[] ExcludedHistoryTables = ["logs", "quota_data", "perf_metrics", "system_tasks", "sqlite_sequence"];

    public sealed class ImportPreview
    {
        internal string Source { get; }
        internal decimal QuotaPerUnit { get; }
        internal string Digest { get; }
        public int Channels { get; }
        public int EnabledChannels { get; }
        public IReadOnlyDictionary<long, int> ChannelTypes { get; }
        public int Users { get; }
        public int Tokens { get; }
        public int Options { get; }
        public int Abilities { get; }

        internal ImportPreview(string source, decimal quotaPerUnit, Dictionary<string, JsonElement[]> tables)
        {
            Source = source; QuotaPerUnit = quotaPerUnit; Digest = SourceDigest(tables);
            var channels = tables["channels"];
            Channels = channels.Length;
            EnabledChannels = channels.Count(row => Number(row, "status") == 1);
            ChannelTypes = channels.GroupBy(row => Number(row, "type")).ToDictionary(group => group.Key, group => group.Count());
            Users = tables["users"].Length;
            Tokens = tables["tokens"].Length;
            Options = tables["options"].Length;
            Abilities = tables["abilities"].Length;
        }
    }

    public static ImportPreview Preview(string sourceDatabase, decimal quotaPerUnit)
    {
        RequireQuota(quotaPerUnit);
        var source = Path.GetFullPath(sourceDatabase);
        return new(source, quotaPerUnit, ReadSource(source));
    }

    public static ApiHubAdminMigrationReport Apply(ImportPreview preview, string targetRoot) =>
        WithTargetLocks(targetRoot, () => ImportCore(preview.Source, targetRoot, preview.QuotaPerUnit, preview.Digest));

    public static ApiHubAdminMigrationReport ResumeImport(string sourceDatabase, string targetRoot) => WithTargetLocks(targetRoot, () =>
    {
        targetRoot = Path.GetFullPath(targetRoot);
        var pendingPath = Path.Combine(targetRoot, "new-api-migration.pending.json");
        RejectPendingDirectory(pendingPath);
        if (!File.Exists(pendingPath)) throw new InvalidOperationException("当前工作区没有待继续的 New API 导入。");
        return ResumeFrozen(targetRoot, Path.GetFullPath(sourceDatabase), importOnly: true);
    });

    private static Dictionary<string, JsonElement[]> ReadSource(string sourceDatabase)
    {
        var tables = WindowsSqlite.ReadConfigurationTables(sourceDatabase, ExcludedHistoryTables);
        foreach (var required in new[] { "channels", "tokens", "users", "options", "abilities" })
            if (!tables.ContainsKey(required)) throw new InvalidDataException("原配置缺少必需数据表：" + required);
        return tables;
    }

    private static string SourceDigest(Dictionary<string, JsonElement[]> tables)
    {
        using var hash = SHA256.Create();
        using var writer = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(writer, tables, Store.Json);
        writer.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    private static void RequireQuota(decimal quotaPerUnit)
    {
        if (quotaPerUnit <= 0) throw new InvalidDataException("必须提供从原服务只读状态接口核实的额度换算单位。");
    }

    // The caller stops the gateway and serializes this operation with session saves.
    public static ApiHubAdminMigrationReport Import(string sourceDatabase, string targetRoot, decimal quotaPerUnit) =>
        WithTargetLocks(targetRoot, () => ImportCore(sourceDatabase, targetRoot, quotaPerUnit));
    private static ApiHubAdminMigrationReport ImportCore(string sourceDatabase, string targetRoot, decimal quotaPerUnit, string? previewDigest = null)
    {
        RequireQuota(quotaPerUnit);
        sourceDatabase = Path.GetFullPath(sourceDatabase); targetRoot = Path.GetFullPath(targetRoot);
        if (targetRoot.Equals(Path.GetDirectoryName(sourceDatabase), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("迁移目录不能覆盖原数据库目录。");
        var pendingPath = Path.Combine(targetRoot, "new-api-migration.pending.json");
        if (File.Exists(pendingPath))
        {
            if (previewDigest is not null) throw new InvalidDataException("已有中断的迁移，请先继续该导入或恢复事务。");
            return ResumeFrozen(targetRoot, sourceDatabase);
        }
        RejectPendingDirectory(pendingPath);
        var tables = ReadSource(sourceDatabase);
        if (previewDigest is not null && SourceDigest(tables) != previewDigest)
            throw new InvalidDataException("原数据库配置在预览后已变化，未导入；请重新预览。");
        var store = new ApiHubStore(targetRoot); var state = store.Load();
        var archive = SaveArchive(store, targetRoot, new { SchemaVersion = 1, Source = sourceDatabase, At = DateTimeOffset.UtcNow,
            QuotaPerUnit = quotaPerUnit, ExcludedHistoryTables, Tables = tables });
        var issues = new List<ApiHubAdminMigrationIssue>();
        var channelGroups = new Dictionary<Guid, string[]>();
        var imported = new List<HubUpstream>();
        foreach (var row in tables["channels"].OrderByDescending(row => Number(row, "priority")).ThenBy(row => Number(row, "id")))
        {
            var sourceId = Number(row, "id");
            var stage = "protocol";
            try
            {
                var protocol = Number(row, "type") switch { 1 => "openai", 14 => "anthropic", 24 => "gemini", _ => throw new InvalidDataException("unsupported_channel_type") };
                stage = "models";
                var models = Csv(Text(row, "models"));
                var mapping = Object(Text(row, "model_mapping"));
                var modelMap = models.ToDictionary(model => model, model => ResolveModel(mapping, model), StringComparer.Ordinal);
                var overrides = ReadOverrides(row, issues, sourceId, out var supported);
                stage = "settings";
                var settings = Object(Text(row, "setting"));
                if (settings.EnumerateObject().Any(item => item.Name != "pass_through_body_enabled" && HasValue(item.Value)))
                { supported = false; issues.Add(new("channel", sourceId, "unsupported_request_setting")); }
                var extra = Object(Text(row, "settings"));
                if (extra.EnumerateObject().Any(item => !item.Name.StartsWith("upstream_model_update_", StringComparison.Ordinal) && HasValue(item.Value)))
                { supported = false; issues.Add(new("channel", sourceId, "unsupported_channel_setting")); }
                if (Text(row, "open_ai_organization").Length > 0 || Text(row, "other").Length > 0)
                { supported = false; issues.Add(new("channel", sourceId, "unsupported_provider_options")); }
                var channelInfo = ChannelInfo(Text(row, "channel_info"));
                stage = "keys";
                var multi = channelInfo.TryGetProperty("is_multi_key", out var multiValue) && multiValue.ValueKind == JsonValueKind.True;
                var originalKey = Text(row, "key");
                if (multi && originalKey.TrimStart().StartsWith('[')) throw new InvalidDataException("unsupported_structured_multi_key");
                var keys = multi ? originalKey.Trim('\n').Split('\n') : [originalKey];
                var baseUrl = Text(row, "base_url");
                stage = "url";
                if (baseUrl.Length == 0) baseUrl = protocol switch { "anthropic" => "https://api.anthropic.com", "gemini" => "https://generativelanguage.googleapis.com", _ => "https://api.openai.com" };
                var allowHttp = Uri.TryCreate(baseUrl, UriKind.Absolute, out var sourceUri) && sourceUri.Scheme == "http" && !sourceUri.IsLoopback;
                baseUrl = HubUrls.NormalizeUpstream(baseUrl, allowHttp);
                if (allowHttp) issues.Add(new("channel", sourceId, "source_http_explicitly_preserved"));
                if (keys.Length > 1) issues.Add(new("channel", sourceId, "multi_key_order_preserved_without_polling"));
                var sourceWeight = Number(row, "weight");
                if (sourceWeight is < 1 or > 1000) issues.Add(new("channel", sourceId, "weight_clamped_to_supported_range"));
                for (var keyIndex = 0; keyIndex < keys.Length; keyIndex++)
                {
                    stage = "key_protection";
                    var key = keys[keyIndex].TrimEnd('\r');
                    if (key.Length == 0 || key.Any(char.IsControl)) throw new InvalidDataException("invalid_channel_key");
                    var enabled = Number(row, "status") == 1 && supported;
                    if (multi && channelInfo.TryGetProperty("multi_key_status_list", out var statuses) && statuses.ValueKind == JsonValueKind.Object
                        && statuses.TryGetProperty(keyIndex.ToString(CultureInfo.InvariantCulture), out var keyStatus) && keyStatus.GetInt32() != 1) enabled = false;
                    var upstream = new HubUpstream
                    {
                        Id = StableId(sourceDatabase, "channel", sourceId, keyIndex), Name = Name("New API " + sourceId + " " + Text(row, "name") + (keys.Length > 1 ? " #" + (keyIndex + 1) : "")),
                        BaseUrl = baseUrl, Protocol = protocol, AuthMode = protocol == "openai" ? "bearer" : "api-key", AllowInsecureHttp = allowHttp,
                        Weight = (int)Math.Clamp(sourceWeight, 1, 1000),
                        Enabled = enabled, Models = new(modelMap, StringComparer.Ordinal), EncryptedApiKey = store.Protect(key),
                        EncryptedRequestOverrides = store.Protect(JsonSerializer.Serialize(overrides, Store.Json))
                    };
                    stage = "upstream_validation";
                    upstream.Validate(); imported.Add(upstream); channelGroups.Add(upstream.Id, Csv(Text(row, "group")));
                }
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            { issues.Add(new("channel", sourceId, "archived_channel_" + stage + "_requires_review")); }
        }
        var sourceUsers = tables["users"].ToDictionary(row => Number(row, "id"));
        var users = sourceUsers.Select(pair => new ApiHubAdminUser
        {
            Id = StableId(sourceDatabase, "user", pair.Key), Name = Name("New API " + pair.Key + " " + Text(pair.Value, "username")),
            Role = ApiHubAdminRole.User, Enabled = Number(pair.Value, "status") == 1 && !HasDeletedAt(pair.Value),
            MigrationMaximumUsd = Math.Max(0, Number(pair.Value, "quota")) / quotaPerUnit,
            ImportedUsedUsd = Math.Max(0, Number(pair.Value, "used_quota")) / quotaPerUnit
        }).ToArray();
        var options = tables["options"].ToDictionary(row => Text(row, "key"), row => Text(row, "value"), StringComparer.Ordinal);
        var usableGroups = Object(options.GetValueOrDefault("UserUsableGroups", "{}"));
        var ratioGroups = Object(options.GetValueOrDefault("GroupRatio", "{}"));
        var tokens = new List<ApiHubAdminToken>();
        foreach (var row in tables["tokens"])
        {
            var sourceId = Number(row, "id");
            try
            {
                if (!sourceUsers.TryGetValue(Number(row, "user_id"), out var sourceUser)) throw new InvalidDataException("missing_user");
                var userGroup = Text(sourceUser, "group"); var group = Text(row, "group");
                if (group.Length == 0) group = userGroup;
                var allowedGroup = group.Length > 0 && group != "auto" && ratioGroups.TryGetProperty(group, out _)
                    && (group == userGroup || usableGroups.TryGetProperty(group, out _));
                var allowed = allowedGroup ? imported.Where(item => channelGroups[item.Id].Contains(group, StringComparer.Ordinal)).ToArray() : [];
                if (!allowedGroup) issues.Add(new("token", sourceId, "group_requires_review"));
                var models = allowed.SelectMany(item => item.Models.Keys).Distinct(StringComparer.Ordinal).ToList();
                if (Number(row, "model_limits_enabled") != 0)
                {
                    var limitedModels = Csv(Text(row, "model_limits"));
                    models = models.Where(model => limitedModels.Contains(model, StringComparer.Ordinal)).ToList();
                }
                var rawKey = Text(row, "key");
                if (rawKey.Length < 20 || rawKey.Any(char.IsControl)) throw new InvalidDataException("invalid_source_token");
                var key = rawKey.StartsWith("sk-", StringComparison.Ordinal) ? rawKey : "sk-" + rawKey;
                var expired = Number(row, "expired_time"); var created = Number(row, "created_time");
                var remaining = Number(row, "remain_quota");
                var token = new ApiHubAdminToken
                {
                    Id = StableId(sourceDatabase, "token", sourceId), UserId = StableId(sourceDatabase, "user", Number(row, "user_id")),
                    Name = Name("New API " + sourceId + " " + Text(row, "name")), KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))),
                    CreatedAt = created > 0 ? DateTimeOffset.FromUnixTimeSeconds(created) : DateTimeOffset.UnixEpoch,
                    ExpiresAt = expired >= 0 ? DateTimeOffset.FromUnixTimeSeconds(expired) : null,
                    Revoked = Number(row, "status") != 1 || HasDeletedAt(row) || Number(row, "unlimited_quota") == 0 && remaining <= 0,
                    Models = models, AllowedUpstreamIds = allowed.Select(item => item.Id).ToList(),
                    InferenceBlockedReason = Text(row, "allow_ips").Length > 0 || Text(row, "auto_groups").Length > 0 || group == "auto"
                        ? "migration_authorization_review_required" : "migration_billing_acceptance_required",
                    Limits = new() { TotalUsd = Number(row, "unlimited_quota") == 0 && remaining > 0 ? remaining / quotaPerUnit : null },
                    Lifetime = ApiHubAdminUsage.Empty(), Days = [], ImportedUsedUsd = Math.Max(0, Number(row, "used_quota")) / quotaPerUnit
                };
                tokens.Add(token); issues.Add(new("token", sourceId, token.InferenceBlockedReason));
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            { issues.Add(new("token", sourceId, "archived_token_requires_review")); }
        }
        var existingIds = state.LocalGateway.Upstreams.Select(item => item.Id).ToHashSet();
        state.LocalGateway.Upstreams.AddRange(imported.Where(item => !existingIds.Contains(item.Id)));
        if (state.LocalGateway.EncryptedAccessKey.Length == 0) state.LocalGateway.EncryptedAccessKey = store.Protect(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        state.Validate();
        var report = new ApiHubAdminMigrationReport(sourceDatabase, archive, tables.ToDictionary(pair => pair.Key, pair => pair.Value.Length),
            tables["channels"].Length, imported.Count, imported.Count(item => item.Enabled), users.Length, tokens.Count, issues.ToArray());
        var adminState = new ApiHubAdminStore(targetRoot).PrepareMigration(users, tokens);
        return CommitFrozen(targetRoot, state, adminState, report);
    }

    private static ApiHubAdminRequestOverrides ReadOverrides(JsonElement row, List<ApiHubAdminMigrationIssue> issues, long id, out bool supported)
    {
        var result = new ApiHubAdminRequestOverrides(); supported = true;
        try
        {
            foreach (var field in Object(Text(row, "header_override")).EnumerateObject())
                result.Headers.Add(field.Name, field.Value.GetString() ?? "");
            foreach (var field in Object(Text(row, "param_override")).EnumerateObject()) result.Parameters.Add(field.Name, field.Value.Clone());
            foreach (var field in Object(Text(row, "status_code_mapping")).EnumerateObject())
                result.ErrorStatusCodes.Add(int.Parse(field.Name, CultureInfo.InvariantCulture), field.Value.ValueKind == JsonValueKind.String
                    ? int.Parse(field.Value.GetString()!, CultureInfo.InvariantCulture) : field.Value.GetInt32());
            result.Validate(); return result;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { supported = false; issues.Add(new("channel", id, "unsupported_override_archived")); return new(); }
    }

    private static string SaveArchive(ApiHubStore store, string root, object snapshot)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(snapshot, Store.Json); var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12); var cipher = new byte[plain.Length]; var tag = new byte[16];
        try
        {
            using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
            var directory = Path.Combine(root, "new-api-migrations", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); var path = Path.Combine(directory, "configuration.aes.json");
            Store.Save(path, new { SchemaVersion = 1, ProtectedKey = store.Protect(Convert.ToBase64String(key)), Nonce = Convert.ToBase64String(nonce), Tag = Convert.ToBase64String(tag), Ciphertext = Convert.ToBase64String(cipher) });
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            var decodedKey = Convert.FromBase64String(store.Unprotect(saved.RootElement.GetProperty("ProtectedKey").GetString()!));
            var verified = new byte[plain.Length];
            try
            {
                using var aes = new AesGcm(decodedKey, 16);
                aes.Decrypt(Convert.FromBase64String(saved.RootElement.GetProperty("Nonce").GetString()!), Convert.FromBase64String(saved.RootElement.GetProperty("Ciphertext").GetString()!),
                    Convert.FromBase64String(saved.RootElement.GetProperty("Tag").GetString()!), verified);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(plain), SHA256.HashData(verified))) throw new IOException("迁移归档核对失败。");
            }
            finally { CryptographicOperations.ZeroMemory(decodedKey); CryptographicOperations.ZeroMemory(verified); }
            return path;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    private static string ResolveModel(JsonElement mapping, string model)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (mapping.TryGetProperty(model, out var target))
        {
            if (!seen.Add(model)) throw new InvalidDataException("cyclic_model_mapping");
            var next = target.GetString() ?? throw new InvalidDataException("invalid_model_mapping");
            if (next == model) break; model = next;
        }
        return model;
    }
    private static Guid StableId(string source, string type, long id, int keyIndex = 0) => new(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToUpperInvariant() + "|" + type + "|" + id.ToString(CultureInfo.InvariantCulture) + "|" + keyIndex.ToString(CultureInfo.InvariantCulture))).AsSpan(0, 16));
    private static string Name(string name) { name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim(); return name.Length > 80 ? name[..80] : name; }
    private static string Text(JsonElement row, string field) => row.TryGetProperty(field, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value.ToString() : "";
    private static long Number(JsonElement row, string field) => row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;
    private static string[] Csv(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
    private static bool HasDeletedAt(JsonElement row) => Text(row, "deleted_at") is not ("" or "0");
    private static bool HasValue(JsonElement value) => value.ValueKind switch { JsonValueKind.Null or JsonValueKind.False => false, JsonValueKind.String => value.GetString()!.Length > 0, JsonValueKind.Number => value.GetDecimal() != 0, JsonValueKind.Array => value.GetArrayLength() > 0, JsonValueKind.Object => value.EnumerateObject().Any(), _ => true };
    private static JsonElement Object(string value)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(value) ? "{}" : value);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("配置字段不是 JSON 对象。");
        return document.RootElement.Clone();
    }
    private static JsonElement ChannelInfo(string value)
    {
        // GORM stores ChannelInfo as a SQLite BLOB in existing installations. WindowsSqlite represents BLOBs as base64 JSON strings.
        if (value.Length == 0 || value.TrimStart().StartsWith('{')) return Object(value);
        var decoded = Convert.FromBase64String(value);
        if (decoded.Length > 65536) throw new InvalidDataException("渠道密钥状态超过大小限制。");
        return Object(new UTF8Encoding(false, true).GetString(decoded));
    }
}
