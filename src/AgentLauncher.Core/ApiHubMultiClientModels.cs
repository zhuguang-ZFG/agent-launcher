namespace AgentLauncher.Core;

public enum HubMultiClientKind
{
    GeminiCli = 0,
    OpenCode = 1,
    CustomCli = 2
}

public sealed class HubMultiClientProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public HubMultiClientKind ClientKind { get; set; } = HubMultiClientKind.GeminiCli;
    public bool UseLocalGateway { get; set; }
    public string BaseUrl { get; set; } = "";
    public string EncryptedApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string AuthMode { get; set; } = "bearer";
    public string? CustomConfigPath { get; set; }
    public string EnvironmentPreset { get; set; } = "openai";

    public HubMultiClientProfile Copy() => (HubMultiClientProfile)MemberwiseClone();

    public void Validate()
    {
        if (Id == Guid.Empty || !IsValidText(Name, 80))
            throw new InvalidDataException("多客户端配置名称或标识无效。");
        if (!Enum.IsDefined(ClientKind))
            throw new InvalidDataException("不支持的多客户端类型。");
        if (!IsValidText(Model, 160) || AuthMode is not ("bearer" or "api-key"))
            throw new InvalidDataException("客户端模型或认证方式无效。");
        if (EnvironmentPreset is not ("openai" or "kimi"))
            throw new InvalidDataException("客户端环境变量预设无效。");
        if (CustomConfigPath is not null && (CustomConfigPath.Length > 1024 || CustomConfigPath.Any(char.IsControl)))
            throw new InvalidDataException("自定义配置文件路径无效。");

        if (UseLocalGateway)
        {
            if (BaseUrl != "" || EncryptedApiKey != "")
                throw new InvalidDataException("本地网关配置不能保留外部地址或密钥。");
            return;
        }

        _ = HubUrls.Normalize(BaseUrl);
        if (string.IsNullOrWhiteSpace(EncryptedApiKey) || EncryptedApiKey.Length > 32768)
            throw new InvalidDataException("客户端配置密钥无效。");
    }

    public override string ToString() => $"{Name} ({ClientKind})";

    private static bool IsValidText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Any(char.IsControl);
}

public sealed class HubMultiClientPreview
{
    public HubMultiClientKind ClientKind { get; }
    public string TargetPath { get; }
    public string Summary { get; }
    public string MaskedContent { get; }
    public string PreservedNotes { get; }

    public HubMultiClientPreview(
        HubMultiClientKind clientKind,
        string targetPath,
        string summary,
        string maskedContent,
        string preservedNotes)
    {
        ClientKind = clientKind;
        TargetPath = targetPath ?? "";
        Summary = summary ?? "";
        MaskedContent = maskedContent ?? "";
        PreservedNotes = preservedNotes ?? "";
    }

    public override string ToString() => Summary;
}

public sealed record HubMultiClientStatus(string State, string Message, bool CanRestore);
