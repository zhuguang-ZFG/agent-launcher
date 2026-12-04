using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class HubClientConfigPreview
{
    public string SettingsPath { get; }
    public string Summary { get; }
    internal Guid Owner { get; }
    internal string BeforeHash { get; }
    internal string JournalHash { get; }
    internal byte[] Candidate { get; }
    internal HubClientConfigPreview(Guid owner, string path, string beforeHash, string journalHash, byte[] candidate)
    {
        Owner = owner; SettingsPath = path; BeforeHash = beforeHash; JournalHash = journalHash; Candidate = candidate;
        Summary = "将设置 ANTHROPIC_BASE_URL、所选认证字段及模型，清空另一认证字段、OAuth 与自定义请求头，关闭其他提供商开关。密钥已隐藏；目标 settings.json 将含客户端所需明文密钥，原始文件以 Windows 当前用户 DPAPI 加密备份。恢复返回第一次接管前的原文件；请重启 Claude Code 并用 /status 核对。项目、环境或管理员策略仍可能影响客户端。";
    }
    public override string ToString() => Summary;
}

public sealed record HubClientConfigStatus(string State, string Message, bool CanRestore);

public sealed class ApiHubClientConfiguration
{
    private const int MaximumBytes = 1024 * 1024;
    private readonly string root;
    private readonly string settingsPath;
    private readonly string journalPath;
    private readonly string mutexName;
    private readonly Guid owner = Guid.NewGuid();
    private readonly HashSet<HubClientConfigPreview> previews = [];

    public ApiHubClientConfiguration(string root, string settingsPath)
    {
        this.root = Path.GetFullPath(root); this.settingsPath = Path.GetFullPath(settingsPath);
        if (!Path.IsPathFullyQualified(settingsPath) || !Path.GetFileName(this.settingsPath).Equals("settings.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("客户端目标必须是明确的 settings.json 绝对路径。");
        var key = Hash(Encoding.UTF8.GetBytes(this.settingsPath.ToUpperInvariant()));
        journalPath = Path.Combine(this.root, key + ".json");
        mutexName = @"Local\AgentLauncher-client-config-" + key;
    }

    public HubClientConfigPreview Preview(HubClientConnection connection) => Guard(() => WithLock(() =>
    {
        ValidatePaths();
        var loaded = ReadJournal(); var current = ReadTarget();
        try
        {
            RequireApplicable(loaded, Hash(current));
            var candidate = ApiHubClaudeSettings.Apply(current, connection);
            if (candidate.Length > MaximumBytes) { CryptographicOperations.ZeroMemory(candidate); throw new InvalidDataException(); }
            var preview = new HubClientConfigPreview(owner, settingsPath, Hash(current), JournalFingerprint(), candidate);
            previews.Add(preview); return preview;
        }
        finally { Clear(current); loaded?.Dispose(); }
    }));

    public void Apply(HubClientConfigPreview preview) => Guard(() => WithLock(() =>
    {
        ValidatePaths();
        if (preview is null || preview.Owner != owner || preview.SettingsPath != settingsPath || !previews.Remove(preview))
            throw new InvalidDataException();
        Loaded? loaded = null; byte[]? current = null;
        try
        {
            loaded = ReadJournal(); current = ReadTarget();
            if (preview.BeforeHash != Hash(current) || preview.JournalHash != JournalFingerprint()) throw new InvalidDataException();
            RequireApplicable(loaded, Hash(current));
            var baseline = loaded is not null && loaded.Record.State == "Applied" ? loaded.Payload.Baseline : current;
            var payload = new Payload
            {
                SettingsPath = settingsPath, Baseline = baseline?.ToArray(), BaselineHash = Hash(baseline),
                BeforeHash = Hash(current), AfterHash = Hash(preview.Candidate), RestoreFrom = Hash(preview.Candidate)
            };
            try
            {
                WriteJournal("Prepared", payload);
                ReplaceTarget(preview.Candidate, preview.BeforeHash);
                WriteJournal("Applied", payload);
            }
            finally { Clear(payload.Baseline); }
            return true;
        }
        finally { Clear(current); loaded?.Dispose(); Clear(preview.Candidate); }
    }));

    public HubClientConfigStatus Inspect()
    {
        try
        {
            return WithLock(() =>
            {
                ValidatePaths(); using var loaded = ReadJournal(); var current = ReadTarget();
                try
                {
                    if (loaded is null) return new HubClientConfigStatus("None", "尚未应用客户端配置。", false);
                    var currentHash = Hash(current);
                    var canRestore = CanRestore(loaded, currentHash);
                    var drifted = loaded.Record.State == "Applied" && currentHash != loaded.Payload.AfterHash;
                    return new HubClientConfigStatus(loaded.Record.State,
                        loaded.Record.State == "Restored" ? "已恢复第一次接管前的配置。"
                        : drifted ? "目标 settings.json 已在应用后被修改。预览和应用已停止，仍可恢复到第一次接管前的原文件。"
                        : canRestore ? "已保存加密原始备份，可恢复。" : "客户端文件已被其他操作修改，或恢复证据不匹配；保留原文件并停止修改。", canRestore);
                }
                finally { Clear(current); }
            });
        }
        catch (Exception error) when (IsExpected(error)) { return new("Blocked", "客户端配置或加密恢复记录无法安全核对；原文件保留，请先修复。", false); }
    }

    public bool AcknowledgeOwnWrite(byte[]? previous, byte[] current)
    {
        ArgumentNullException.ThrowIfNull(current);
        try
        {
            return WithLock(() =>
            {
                ValidatePaths();
                using var loaded = ReadJournal();
                if (loaded is null || loaded.Record.State != "Applied" || Hash(previous) != loaded.Payload.AfterHash) return false;
                loaded.Payload.AfterHash = Hash(current);
                loaded.Payload.RestoreFrom = loaded.Payload.AfterHash;
                WriteJournal("Applied", loaded.Payload);
                return true;
            });
        }
        finally
        {
            if (previous is not null) CryptographicOperations.ZeroMemory(previous);
            CryptographicOperations.ZeroMemory(current);
        }
    }

    public void Restore() => Guard(() => WithLock(() =>
    {
        ValidatePaths(); using var loaded = ReadJournal() ?? throw new InvalidDataException();
        var current = ReadTarget();
        try
        {
            var currentHash = Hash(current);
            if (!CanRestore(loaded, currentHash)) throw new InvalidDataException();
            loaded.Payload.RestoreFrom = currentHash;
            WriteJournal("Restoring", loaded.Payload);
            if (currentHash != loaded.Payload.BaselineHash) ReplaceTarget(loaded.Payload.Baseline, currentHash);
            WriteJournal("Restored", loaded.Payload);
            return true;
        }
        finally { Clear(current); }
    }));

    private static bool CanRestore(Loaded loaded, string currentHash) => loaded.Record.State switch
    {
        "Prepared" => currentHash == loaded.Payload.BeforeHash || currentHash == loaded.Payload.AfterHash,
        "Applied" => true,
        "Restoring" => currentHash == loaded.Payload.RestoreFrom || currentHash == loaded.Payload.BaselineHash,
        _ => false
    };

    private static void RequireApplicable(Loaded? loaded, string currentHash)
    {
        if (loaded is null) return;
        if (loaded.Record.State == "Restored") return;
        if (loaded.Record.State == "Applied" && currentHash == loaded.Payload.AfterHash) return;
        throw new InvalidDataException();
    }

    private Loaded? ReadJournal()
    {
        var primaryExists = File.Exists(journalPath); var backupExists = File.Exists(journalPath + ".bak");
        if (backupExists) { using var backup = ReadJournalFile(journalPath + ".bak"); }
        if (!primaryExists)
        {
            if (backupExists) throw new InvalidDataException();
            return null;
        }
        return ReadJournalFile(journalPath);
    }

    private Loaded ReadJournalFile(string path)
    {
        var bytes = ReadBounded(path, 4 * MaximumBytes)!;
        var record = DeserializeRecord<Journal>(bytes);
        if (record.SchemaVersion != 1 || record.SettingsPath != settingsPath || record.State is not ("Prepared" or "Applied" or "Restoring" or "Restored")
            || record.EncryptedPayload is null || record.EncryptedPayload.Length > 3 * MaximumBytes) throw new InvalidDataException();
        var encrypted = Convert.FromBase64String(record.EncryptedPayload);
        byte[]? plain = null;
        try
        {
            plain = Transform(encrypted, decrypt: true);
            var payload = DeserializeRecord<Payload>(plain);
            if (payload.State != record.State || payload.SettingsPath != settingsPath || payload.Baseline?.Length > MaximumBytes || payload.BaselineHash != Hash(payload.Baseline)
                || !ValidHash(payload.BeforeHash) || !ValidHash(payload.AfterHash) || payload.AfterHash == "missing"
                || payload.RestoreFrom is null || record.State is "Restoring" or "Restored" && !ValidHash(payload.RestoreFrom))
            { Clear(payload.Baseline); throw new InvalidDataException(); }
            return new(record, payload);
        }
        finally { Clear(encrypted); Clear(plain); }
    }

    private void WriteJournal(string state, Payload payload)
    {
        ValidatePaths(); Directory.CreateDirectory(root); ValidatePaths();
        payload.State = state;
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, Store.Json); byte[]? encrypted = null;
        try
        {
            encrypted = Transform(plain, decrypt: false);
            Store.Save(journalPath, new Journal { SchemaVersion = 1, SettingsPath = settingsPath, State = state, EncryptedPayload = Convert.ToBase64String(encrypted) });
        }
        finally { Clear(plain); Clear(encrypted); }
    }

    private static T DeserializeRecord<T>(byte[] bytes) where T : class
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        RejectDuplicateProperties(document.RootElement);
        return document.RootElement.Deserialize<T>(Store.Json) ?? throw new InvalidDataException();
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }

    private void ReplaceTarget(byte[]? bytes, string expectedHash)
    {
        ValidatePaths(); var current = ReadTarget();
        try { if (Hash(current) != expectedHash) throw new InvalidDataException(); }
        finally { Clear(current); }
        if (bytes is null) { if (File.Exists(settingsPath)) File.Delete(settingsPath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!); ValidatePaths();
        var temp = settingsPath + ".agent-launcher-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { stream.Write(bytes); stream.Flush(true); }
            ValidatePaths(); current = ReadTarget();
            try { if (Hash(current) != expectedHash) throw new InvalidDataException(); }
            finally { Clear(current); }
            if (File.Exists(settingsPath)) File.Replace(temp, settingsPath, null); else File.Move(temp, settingsPath);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private byte[]? ReadTarget() => ReadBounded(settingsPath, MaximumBytes);
    private static byte[]? ReadBounded(string path, int maximum)
    {
        if (!File.Exists(path)) { if (Directory.Exists(path)) throw new InvalidDataException(); return null; }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximum) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
    }
    private string JournalFingerprint()
    {
        var primary = ReadBounded(journalPath, 4 * MaximumBytes); var backup = ReadBounded(journalPath + ".bak", 4 * MaximumBytes);
        return Hash(primary) + ":" + Hash(backup);
    }
    private void ValidatePaths()
    {
        foreach (var path in new[] { settingsPath, root, journalPath, journalPath + ".bak" })
        {
            var item = path;
            while (item is not null)
            {
                try { if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                item = Path.GetDirectoryName(item);
            }
        }
    }
    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, mutexName); bool owned;
        try { owned = mutex.WaitOne(5000); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException();
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }
    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (IsExpected(error)) { throw new InvalidDataException("客户端配置操作无法安全完成：文件或预览已变化、配置无效，或加密恢复记录不可用。原有证据已保留，请重新检查；错误内容已隐藏。"); }
    }
    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException or ArgumentException or FormatException or InvalidOperationException or System.ComponentModel.Win32Exception;
    private static string Hash(byte[]? bytes) => bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidHash(string? hash) => hash == "missing" || hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static void Clear(byte[]? bytes) { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }

    private sealed class Journal
    {
        [JsonRequired] public int SchemaVersion { get; set; }
        [JsonRequired] public string SettingsPath { get; set; } = "";
        [JsonRequired] public string State { get; set; } = "";
        [JsonRequired] public string EncryptedPayload { get; set; } = "";
    }
    private sealed class Payload
    {
        [JsonRequired] public string State { get; set; } = "";
        [JsonRequired] public string SettingsPath { get; set; } = "";
        [JsonRequired] public byte[]? Baseline { get; set; }
        [JsonRequired] public string BaselineHash { get; set; } = "";
        [JsonRequired] public string BeforeHash { get; set; } = "";
        [JsonRequired] public string AfterHash { get; set; } = "";
        [JsonRequired] public string RestoreFrom { get; set; } = "";
    }
    private sealed record Loaded(Journal Record, Payload Payload) : IDisposable
    {
        public void Dispose() => Clear(Payload.Baseline);
    }

    private static byte[] Transform(byte[] input, bool decrypt)
    {
        // The sensitive document is at most 1 MiB; base64 inside its encrypted envelope adds 1/3.
        const int envelopeLimit = 2 * MaximumBytes;
        if (input.Length is 0 or > envelopeLimit) throw new InvalidDataException();
        var source = new Blob { Size = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.ClaudeSettingsBackup.v1");
        var entropy = new Blob { Size = entropyBytes.Length, Data = Marshal.AllocHGlobal(entropyBytes.Length) };
        var output = new Blob();
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length); Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);
            var valid = decrypt ? CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptProtectData(ref source, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!valid || output.Size is <= 0 or > envelopeLimit) throw new CryptographicException();
            var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result;
        }
        finally
        {
            Marshal.Copy(new byte[source.Size], 0, source.Data, source.Size); Marshal.FreeHGlobal(source.Data); Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero) { if (output.Size is > 0 and <= envelopeLimit) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size); _ = LocalFree(output.Data); }
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
}
