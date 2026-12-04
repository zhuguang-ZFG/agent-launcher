using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ApiHubStore
{
    private readonly string path;
    private readonly string mutexName;
    public string ProfilesDirectory { get; }

    public ApiHubStore(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        path = Path.Combine(fullRoot, "api-hub.json");
        ProfilesDirectory = Path.Combine(fullRoot, "api-hub-profiles");
        mutexName = @"Local\AgentLauncher-api-hub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }

    public ApiHubState Load() => WithLock(ReadValidated);

    public void Save(ApiHubState state) => WithLock(() =>
    {
        state.Validate(); ValidateSecrets(state);
        if (JsonSerializer.SerializeToUtf8Bytes(state, Store.Json).Length > 8 * 1024 * 1024)
            throw new InvalidDataException("账户与网关配置超过大小限制，请减少账号或模型映射后重试。");
        _ = ReadValidated();
        Store.Save(path, state);
        return true;
    });

    private ApiHubState ReadValidated()
    {
        // A backup is evidence, never implicit permission to reset an unreadable primary.
        var backupExists = File.Exists(path + ".bak");
        if (backupExists)
        {
            var backup = ReadFile(path + ".bak"); backup.Validate(); ValidateSecrets(backup);
        }
        if (!File.Exists(path))
        {
            if (backupExists) throw new InvalidDataException("账户与网关主文件缺失但备份仍存在；请先修复文件，不能覆盖。");
            return new();
        }
        var state = ReadFile(path); state.Validate(); ValidateSecrets(state); return state;
    }

    private void ValidateSecrets(ApiHubState state)
    {
        if (state.LocalGateway.EncryptedAccessKey.Length > 0) _ = Unprotect(state.LocalGateway.EncryptedAccessKey);
        foreach (var upstream in state.LocalGateway.Upstreams)
        {
            _ = Unprotect(upstream.EncryptedApiKey);
            if (upstream.EncryptedRequestOverrides.Length > 0)
                (JsonSerializer.Deserialize<ApiHubAdminRequestOverrides>(Unprotect(upstream.EncryptedRequestOverrides), Store.Json)
                    ?? throw new InvalidDataException("请求覆盖规则为空。")).Validate();
        }
        foreach (var profile in state.ClientProfiles.Where(item => !item.UseLocalGateway)) _ = Unprotect(profile.EncryptedApiKey);
        foreach (var multiClient in state.MultiClientProfiles.Where(item => !item.UseLocalGateway)) _ = Unprotect(multiClient.EncryptedApiKey);
    }

    private static ApiHubState ReadFile(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("账户与网关记录超过大小限制。");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            ValidateUniqueProperties(root);
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("SchemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version is not (1 or 2)
                || !root.TryGetProperty("Accounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("LocalGateway", out var gateway) || gateway.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("账户与网关记录缺少必需结构或版本不受支持，原文件已保留。");
            foreach (var account in accounts.EnumerateArray())
                if (!HasIdentity(account) || !HasBoolean(account, "Enabled")) throw new InvalidDataException("账户记录缺少固定身份或启用状态，原文件已保留。");
            if (!gateway.TryGetProperty("Port", out _) || !gateway.TryGetProperty("EncryptedAccessKey", out _) || !gateway.TryGetProperty("Upstreams", out var upstreams) || upstreams.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("网关记录缺少必需结构，原文件已保留。");
            foreach (var upstream in upstreams.EnumerateArray())
                if (!HasIdentity(upstream) || !HasBoolean(upstream, "Enabled") || version == 2 && (!upstream.TryGetProperty("Protocol", out _) || !upstream.TryGetProperty("AuthMode", out _)))
                    throw new InvalidDataException("上游记录缺少固定身份或协议，原文件已保留。");
            if (version == 2)
            {
                if (!root.TryGetProperty("ClientProfiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("客户端配置列表缺失，原文件已保留。");
                foreach (var profile in profiles.EnumerateArray())
                    if (!HasIdentity(profile) || !profile.TryGetProperty("UseLocalGateway", out var local) || local.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                        || !profile.TryGetProperty("AuthMode", out _) || !profile.TryGetProperty("BaseUrl", out _) || !profile.TryGetProperty("EncryptedApiKey", out _) || !profile.TryGetProperty("Model", out _))
                        throw new InvalidDataException("客户端配置结构缺失，原文件已保留。");
                if (root.TryGetProperty("CodexProfiles", out var codexProfiles))
                {
                    if (codexProfiles.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Codex 配置列表无效，原文件已保留。");
                    foreach (var codex in codexProfiles.EnumerateArray())
                        if (!HasIdentity(codex) || !HasBoolean(codex, "UseLocalGateway") || !codex.TryGetProperty("ProfileName", out _) || !codex.TryGetProperty("Model", out _))
                            throw new InvalidDataException("Codex 配置结构缺失，原文件已保留。");
                }
                if (root.TryGetProperty("McpServers", out var mcpServers))
                {
                    if (mcpServers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("MCP 服务器列表无效，原文件已保留。");
                    foreach (var mcp in mcpServers.EnumerateArray())
                        if (!HasIdentity(mcp) || !HasBoolean(mcp, "Enabled") || !mcp.TryGetProperty("Transport", out _) || !mcp.TryGetProperty("Name", out _))
                            throw new InvalidDataException("MCP 服务器结构缺失，原文件已保留。");
                }
                if (root.TryGetProperty("Prompts", out var prompts))
                {
                    if (prompts.ValueKind != JsonValueKind.Array) throw new InvalidDataException("提示词模板列表无效，原文件已保留。");
                    foreach (var prompt in prompts.EnumerateArray())
                        if (!HasIdentity(prompt) || !HasBoolean(prompt, "Enabled") || !prompt.TryGetProperty("Name", out _) || !prompt.TryGetProperty("Content", out _))
                            throw new InvalidDataException("提示词模板结构缺失，原文件已保留。");
                }
                if (root.TryGetProperty("AutoCheckIn", out var autoCheckIn))
                {
                    if (autoCheckIn.ValueKind != JsonValueKind.Object || !HasBoolean(autoCheckIn, "Enabled") || !autoCheckIn.TryGetProperty("IntervalMinutes", out _))
                        throw new InvalidDataException("自动签到设置结构缺失，原文件已保留。");
                }
                if (root.TryGetProperty("MultiClientProfiles", out var multiClients))
                {
                    if (multiClients.ValueKind != JsonValueKind.Array) throw new InvalidDataException("多客户端配置列表无效，原文件已保留。");
                    foreach (var mc in multiClients.EnumerateArray())
                        if (!HasIdentity(mc) || !HasBoolean(mc, "UseLocalGateway") || !mc.TryGetProperty("ClientKind", out _) || !mc.TryGetProperty("Model", out _))
                            throw new InvalidDataException("多客户端配置结构缺失，原文件已保留。");
                }
            }
            else if (root.TryGetProperty("ClientProfiles", out _) || root.TryGetProperty("CodexProfiles", out _) || root.TryGetProperty("McpServers", out _)
                || root.TryGetProperty("Prompts", out _) || root.TryGetProperty("AutoCheckIn", out _) || root.TryGetProperty("MultiClientProfiles", out _)
                || upstreams.EnumerateArray().Any(upstream => upstream.TryGetProperty("Protocol", out _) || upstream.TryGetProperty("AuthMode", out _)))
                throw new InvalidDataException("旧版配置含新版客户端或协议字段，原文件已保留。");
            var result = root.Deserialize<ApiHubState>(Store.Json) ?? throw new InvalidDataException("账户与网关记录缺失。");
            result.CodexProfiles ??= []; result.McpServers ??= []; result.Prompts ??= []; result.AutoCheckIn ??= new(); result.MultiClientProfiles ??= [];
            if (version == 1)
            {
                result.SchemaVersion = 2; result.ClientProfiles = []; result.CodexProfiles = []; result.McpServers = []; result.Prompts = []; result.AutoCheckIn = new(); result.MultiClientProfiles = [];
                foreach (var upstream in result.LocalGateway.Upstreams) { upstream.Protocol = "openai"; upstream.AuthMode = "bearer"; }
            }
            return result;
        }
        catch (JsonException) { throw new InvalidDataException("账户与网关记录损坏，原文件已保留。"); }
    }

    private static void ValidateUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("账户与网关记录包含重复字段，原文件已保留。");
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) ValidateUniqueProperties(item);
    }

    private static bool HasIdentity(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Id", out var id)
        && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var identity) && identity != Guid.Empty;
    private static bool HasBoolean(JsonElement value, string name) => value.TryGetProperty(name, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private T WithLock<T>(Func<T> operation)
    {
        using var mutex = new Mutex(false, mutexName);
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("账户与网关记录正在写入，请稍后重试。");
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    public string Protect(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            if (bytes.Length is 0 or > 16384) throw new InvalidDataException("密钥为空或超过大小限制。");
            var encrypted = Transform(bytes, false);
            try { return "v1:" + Convert.ToBase64String(encrypted); }
            finally { CryptographicOperations.ZeroMemory(encrypted); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string Unprotect(string value)
    {
        if (value is null || !value.StartsWith("v1:", StringComparison.Ordinal) || value.Length > 32768)
            throw new InvalidDataException("密钥存储格式无效。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value[3..]); }
        catch (FormatException) { throw new InvalidDataException("密钥存储格式无效。"); }
        try
        {
            var plain = Transform(bytes, true);
            try
            {
                if (plain.Length is 0 or > 16384) throw new InvalidDataException("密钥大小无效。");
                return new UTF8Encoding(false, true).GetString(plain);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Transform(byte[] input, bool decrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("账户密钥需要 Windows 当前用户 DPAPI。");
        var inputBlob = new DataBlob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var outputBlob = new DataBlob();
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.ApiHub.v1");
        var entropy = new DataBlob { Length = entropyBytes.Length, Data = Marshal.AllocHGlobal(entropyBytes.Length) };
        try
        {
            Marshal.Copy(input, 0, inputBlob.Data, input.Length);
            Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);
            var ok = decrypt
                ? CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob)
                : CryptProtectData(ref inputBlob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
            if (!ok) throw new CryptographicException("无法使用 Windows 当前用户解密或保护密钥。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (outputBlob.Length is < 1 or > 32768) throw new CryptographicException("DPAPI 返回的密钥大小无效。");
            var result = new byte[outputBlob.Length]; Marshal.Copy(outputBlob.Data, result, 0, result.Length); return result;
        }
        finally
        {
            Marshal.Copy(new byte[inputBlob.Length], 0, inputBlob.Data, inputBlob.Length); Marshal.FreeHGlobal(inputBlob.Data);
            Marshal.FreeHGlobal(entropy.Data);
            if (outputBlob.Data != IntPtr.Zero)
            {
                if (outputBlob.Length is > 0 and <= 32768) Marshal.Copy(new byte[outputBlob.Length], 0, outputBlob.Data, outputBlob.Length);
                _ = LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
