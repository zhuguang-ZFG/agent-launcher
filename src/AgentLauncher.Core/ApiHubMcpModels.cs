namespace AgentLauncher.Core;

public sealed class HubMcpServer
{
    private const int MaximumNameLength = 64;
    private const int MaximumCommandLength = 512;
    private const int MaximumArguments = 64;
    private const int MaximumArgumentLength = 1024;
    private const int MaximumEnvironmentCount = 64;
    private const int MaximumEnvironmentKeyLength = 128;
    private const int MaximumEnvironmentValueLength = 4096;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Transport { get; set; } = "stdio";
    public string Command { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string Url { get; set; } = "";
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.Ordinal);
    public bool Enabled { get; set; } = true;
    public bool SyncClaude { get; set; } = true;
    public bool SyncCodex { get; set; } = true;
    public bool SyncPi { get; set; } = true;

    public HubMcpServer Copy() => new()
    {
        Id = Id,
        Name = Name,
        Transport = Transport,
        Command = Command,
        Arguments = Arguments is null ? [] : [.. Arguments],
        Url = Url,
        Environment = Environment is null ? new(StringComparer.Ordinal) : new(Environment, StringComparer.Ordinal),
        Enabled = Enabled,
        SyncClaude = SyncClaude,
        SyncCodex = SyncCodex,
        SyncPi = SyncPi
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("MCP 服务器标识无效。");
        if (!IsValidServerName(Name))
            throw new InvalidDataException("MCP 服务器名称无效。");
        if (Transport is not ("stdio" or "http" or "sse"))
            throw new InvalidDataException("MCP 传输方式无效。");
        if (Arguments is null || Arguments.Count > MaximumArguments || Arguments.Any(arg => arg is null || arg.Length > MaximumArgumentLength || arg.Any(char.IsControl)))
            throw new InvalidDataException("MCP 命令参数无效。");
        if (Environment is null || Environment.Count > MaximumEnvironmentCount)
            throw new InvalidDataException("MCP 环境变量数量无效。");
        foreach (var (key, value) in Environment)
        {
            if (!IsValidEnvironmentKey(key) || value is null || value.Length > MaximumEnvironmentValueLength || value.Any(char.IsControl))
                throw new InvalidDataException("MCP 环境变量键或值无效。");
        }

        if (Transport == "stdio")
        {
            if (string.IsNullOrWhiteSpace(Command) || Command.Length > MaximumCommandLength || Command.Any(char.IsControl))
                throw new InvalidDataException("stdio MCP 服务器必须提供有效命令。");
            if (!string.IsNullOrEmpty(Url))
                throw new InvalidDataException("stdio MCP 服务器不应设置 URL。");
        }
        else
        {
            if (Command is null || Command.Length > MaximumCommandLength || Command.Any(char.IsControl))
                throw new InvalidDataException("MCP 命令字段无效。");
            if (!string.IsNullOrEmpty(Command))
                throw new InvalidDataException("http/sse MCP 服务器不应设置命令。");
            if (!IsValidHttpUrl(Url))
                throw new InvalidDataException("http/sse MCP 服务器必须提供有效的 HTTP(S) URL。");
        }
    }

    private static bool IsValidServerName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumNameLength || value.Any(char.IsControl))
            return false;
        return IsAsciiLetterOrDigit(value[0])
            && value.All(c => IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    private static bool IsValidEnvironmentKey(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumEnvironmentKeyLength || value.Any(char.IsControl))
            return false;
        return (value[0] == '_' || IsAsciiLetter(value[0]))
            && value.Skip(1).All(c => c == '_' || IsAsciiLetterOrDigit(c));
    }

    private static bool IsValidHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(char.IsControl))
            return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme is "http" or "https"
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsAsciiLetterOrDigit(char value) => IsAsciiLetter(value) || value is >= '0' and <= '9';
}
