namespace AgentLauncher.Core;

public sealed class HubClientProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool UseLocalGateway { get; set; }
    public string BaseUrl { get; set; } = "";
    public string EncryptedApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string AuthMode { get; set; } = "bearer";
    public HubClientProfile Copy() => (HubClientProfile)MemberwiseClone();
    public void Validate()
    {
        if (Id == Guid.Empty || !HubClientValidation.IsText(Name, 80))
            throw new InvalidDataException("客户端配置名称或标识无效。");
        HubClientValidation.ValidateModelAndAuth(Model, AuthMode);
        if (UseLocalGateway)
        {
            if (BaseUrl != "" || EncryptedApiKey != "")
                throw new InvalidDataException("本地网关配置不能保留外部地址或密钥。");
            return;
        }
        HubClientValidation.ValidateUrl(BaseUrl);
        if (string.IsNullOrWhiteSpace(EncryptedApiKey) || EncryptedApiKey.Length > 32768)
            throw new InvalidDataException("客户端配置密钥无效。");
    }
}

public sealed class HubCodexProfile
{
    private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool UseLocalGateway { get; set; }
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKeyEnvironmentVariable { get; set; } = "";
    public HubCodexProfile Copy() => (HubCodexProfile)MemberwiseClone();

    public void Validate()
    {
        if (Id == Guid.Empty || !HubClientValidation.IsText(Name, 80))
            throw new InvalidDataException("Codex 配置名称或标识无效。");
        if (string.IsNullOrWhiteSpace(ProfileName) || ProfileName.Length > 64
            || !IsAsciiLetterOrDigit(ProfileName[0])
            || ProfileName.Any(character => !IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
            || ReservedFileNames.Contains(ProfileName))
            throw new InvalidDataException("Codex profile 名称无效。");
        if (!HubClientValidation.IsText(Model, 160))
            throw new InvalidDataException("Codex 模型名称无效。");
        if (ApiKeyEnvironmentVariable is null)
            throw new InvalidDataException("Codex 环境变量名无效。");
        if (ApiKeyEnvironmentVariable.Length > 0)
        {
            if (ApiKeyEnvironmentVariable.Length > 128
                || !(ApiKeyEnvironmentVariable[0] == '_' || IsAsciiLetter(ApiKeyEnvironmentVariable[0]))
                || ApiKeyEnvironmentVariable.Skip(1).Any(character => character != '_' && !IsAsciiLetterOrDigit(character)))
                throw new InvalidDataException("Codex 环境变量名无效。");
        }
        if (UseLocalGateway)
        {
            if (BaseUrl != "")
                throw new InvalidDataException("本地网关配置不能保留外部地址。");
            return;
        }
        if (string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidDataException("Codex 提供商地址无效。");
        _ = HubUrls.Normalize(BaseUrl);
    }

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsAsciiLetterOrDigit(char value) => IsAsciiLetter(value) || value is >= '0' and <= '9';
}

public sealed class HubClientConnection
{
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string AuthMode { get; set; } = "bearer";
    public void Validate()
    {
        HubClientValidation.ValidateUrl(BaseUrl);
        HubClientValidation.ValidateModelAndAuth(Model, AuthMode);
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Length > 8192 || ApiKey.Any(c => c < ' ' || c > '~'))
            throw new InvalidDataException("客户端连接密钥无效。");
    }
}

internal static class HubClientValidation
{
    internal static bool IsText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Any(char.IsControl);

    internal static void ValidateModelAndAuth(string? model, string? authMode)
    {
        if (!IsText(model, 160) || authMode is not ("bearer" or "api-key"))
            throw new InvalidDataException("客户端模型或认证方式无效。");
    }

    internal static void ValidateUrl(string value)
    {
        var normalized = HubUrls.Normalize(value);
        var path = Uri.UnescapeDataString(new Uri(normalized).AbsolutePath).TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Claude 网关地址应为服务根地址或前缀，不含 API 端点路径。");
    }
}
