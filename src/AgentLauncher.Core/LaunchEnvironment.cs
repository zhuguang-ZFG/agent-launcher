using System.Text.RegularExpressions;

namespace AgentLauncher.Core;

public static class LaunchEnvironment
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "COMSPEC", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "HOME", "USERPROFILE",
        "NODE_OPTIONS", "NODE_PATH", "ELECTRON_RUN_AS_NODE", "LD_PRELOAD", "DOTNET_STARTUP_HOOKS"
    };

    public static Dictionary<string, string>? Copy(IReadOnlyDictionary<string, string>? values) =>
        values is null ? null : new(values, StringComparer.OrdinalIgnoreCase);

    public static bool Equal(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
        left is null ? right is null : right is not null && left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && pair.Value == value);

    public static void Validate(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null) return;
        if (values.Count is < 1 or > 32) throw new InvalidDataException("API 启动环境条目数无效。");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in values)
        {
            if (!Regex.IsMatch(pair.Key, "^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant) || !keys.Add(pair.Key)
                || Reserved.Contains(pair.Key) || pair.Key.StartsWith("AGENT_LAUNCHER_", StringComparison.OrdinalIgnoreCase)
                || pair.Key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || pair.Key.StartsWith("OMP_", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 65536 || pair.Value.Contains('\0'))
                throw new InvalidDataException("API 启动环境包含无效或受保护的变量。");
        }
    }

    public static string[] WithoutProfile(string[] arguments)
    {
        var result = new List<string>();
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index] is "--profile" or "-p") { index++; continue; }
            if (arguments[index].StartsWith("--profile=", StringComparison.Ordinal)) continue;
            result.Add(arguments[index]);
        }
        return [.. result];
    }

    public static void ValidateCodexBinding(CodexProfileBinding? binding, string[] arguments)
    {
        if (binding is null) return;
        if (binding.ProfilePath is null || binding.ProfileName is null || binding.Sha256 is null
            || !Path.IsPathFullyQualified(binding.ProfilePath) || !Regex.IsMatch(binding.ProfileName, "^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$")
            || !string.Equals(Path.GetFileName(binding.ProfilePath), binding.ProfileName + ".config.toml", StringComparison.OrdinalIgnoreCase)
            || !Regex.IsMatch(binding.Sha256, "^[0-9A-F]{64}$")) throw new InvalidDataException("Codex API 绑定记录无效，请重新绑定。");
        var selectors = new List<string>();
        for (var index = 0; index < arguments.Length; index++)
        {
            var option = arguments[index];
            if (option is "--oss" or "--local-provider" || option.StartsWith("--local-provider=", StringComparison.Ordinal))
                throw new InvalidDataException("Codex API 绑定不能同时使用本地模型提供商选项，请先解除绑定。");
            var configValue = option is "-c" or "--config" ? arguments.ElementAtOrDefault(index + 1)
                : option.StartsWith("--config=", StringComparison.Ordinal) ? option[9..] : null;
            if (configValue is not null)
            {
                var key = configValue.Split('=', 2)[0].Trim().Replace("\"", "").Replace("'", "");
                if (key is "model_provider" or "profile" || key.StartsWith("model_providers", StringComparison.Ordinal) || key.StartsWith("profiles", StringComparison.Ordinal))
                    throw new InvalidDataException("Codex API 绑定不能被命令行提供商设置覆盖，请移除冲突参数或解除绑定。");
            }
            if (arguments[index] is "--profile" or "-p") selectors.Add(++index < arguments.Length ? arguments[index] : "");
            else if (arguments[index].StartsWith("--profile=", StringComparison.Ordinal)) selectors.Add(arguments[index][10..]);
        }
        if (selectors.Count != 1 || selectors[0] != binding.ProfileName)
            throw new InvalidDataException("启动参数中的 Codex profile 与 API 绑定不一致；请保留绑定参数或解除绑定。");
    }
}
