using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ApiLaunchEnvironment
{
    public static IDisposable? LockConfiguration(CommandSpec command, IReadOnlyDictionary<string, string>? environment)
    {
        LaunchEnvironment.ValidateCodexBinding(command.CodexBinding, command.Arguments);
        if (command.CodexBinding is not { } binding) return null;
        if (environment is null || !environment.TryGetValue("CODEX_HOME", out var home)
            || !string.Equals(Path.GetFullPath(home).TrimEnd('\\'), Path.GetDirectoryName(binding.ProfilePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Codex 配置目录与绑定记录不一致，请重新绑定。");
        FileStream? file = null;
        try
        {
            file = new FileStream(binding.ProfilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 65536 || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)) != binding.Sha256)
                throw new InvalidDataException();
            return file;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            file?.Dispose();
            throw new InvalidDataException("Codex profile 已改变、被移除或无法读取。启动已阻止，请核对后重新绑定。");
        }
    }
    public static Dictionary<string, string>? Decrypt(CommandSpec command)
    {
        LaunchEnvironment.Validate(command.EncryptedEnvironment);
        if (command.EncryptedEnvironment is null) return null;
        var store = new ApiHubStore(Path.Combine(Store.Root, "api-hub"));
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in command.EncryptedEnvironment)
        {
            string value;
            try { value = System.Text.Json.JsonSerializer.Deserialize<string>(store.Unprotect(pair.Value)) ?? throw new InvalidDataException(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { throw new InvalidDataException("API 启动配置无法解密，请重新绑定客户端配置。"); }
            if (value.Contains('\0') || value.Length > 32768) throw new InvalidDataException("API 启动配置值无效，请重新绑定。");
            result.Add(pair.Key, value);
        }
        return result;
    }
}
