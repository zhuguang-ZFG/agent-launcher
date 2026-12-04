namespace AgentLauncher.Core;

public sealed record RedactionOptions(bool RedactApiKeys = true, bool RedactBearerTokens = true, bool RedactPrivatePaths = true, bool RedactEmailsAndPhones = true)
{
    public RedactionOptions() : this(true, true, true, true) { }
}

public sealed record RedactionResult(string RedactedText, int ReplacementCount, IReadOnlyList<string> MatchedCategories);

public sealed class StaticShareOptions
{
    public string RootDirectory { get; set; } = "";
    public int Port { get; set; } = 18080;
    public bool LoopbackOnly { get; set; } = true;
    public long MaxFileSizeBytes { get; set; } = 64L * 1024 * 1024;

    public StaticShareOptions Copy() => new() { RootDirectory = RootDirectory, Port = Port, LoopbackOnly = LoopbackOnly, MaxFileSizeBytes = MaxFileSizeBytes };

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(RootDirectory) || RootDirectory.Contains('\0'))
            throw new InvalidDataException("静态文件共享根目录不能为空或包含无效字符。");
        if (Port is < 1024 or > 65535)
            throw new InvalidDataException("静态文件共享端口必须在 1024 到 65535 之间。");
        if (MaxFileSizeBytes <= 0)
            throw new InvalidDataException("单文件大小上限必须大于 0 字节。");
    }
}
