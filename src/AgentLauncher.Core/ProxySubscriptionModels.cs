using System.Net;

namespace AgentLauncher.Core;

public sealed class ProxyNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string Server { get; set; } = "";
    public int Port { get; set; }
    public bool Tls { get; set; }
    public bool SkipCertVerify { get; set; }
    public string RawType { get; set; } = "";

    public static bool IsSupportedProtocol(string? protocol) =>
        protocol is "ss" or "vmess" or "vless" or "trojan" or "hysteria2" or "tuic" or "socks" or "http";

    public ProxyNode Copy() => new()
    {
        Id = Id,
        Name = Name,
        Protocol = Protocol,
        Server = Server,
        Port = Port,
        Tls = Tls,
        SkipCertVerify = SkipCertVerify,
        RawType = RawType
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("代理节点标识无效。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 200 || Name.Any(char.IsControl))
            throw new InvalidDataException("代理节点名称无效。");
        if (!IsSupportedProtocol(Protocol))
            throw new InvalidDataException("不支持的代理协议类型。");
        if (!IsValidServer(Server))
            throw new InvalidDataException("代理服务器地址无效。");
        if (Port is < 1 or > 65535)
            throw new InvalidDataException("代理服务器端口必须在 1 到 65535 之间。");
        if (RawType is null || RawType.Length > 64 || RawType.Any(char.IsControl))
            throw new InvalidDataException("代理节点原始类型无效。");
    }

    private static bool IsValidServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server) || server.Length > 255)
            return false;
        if (server.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#' or '@'))
            return false;

        var trimmed = server.Trim('[', ']');
        if (IPAddress.TryParse(trimmed, out _))
            return true;

        return !server.StartsWith('.')
            && !server.EndsWith("..", StringComparison.Ordinal)
            && Uri.CheckHostName(server) is UriHostNameType.Dns;
    }
}

public sealed class ProxySubscriptionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public bool AutoUpdate { get; set; }
    public DateTimeOffset? LastUpdatedUtc { get; set; }
    public List<ProxyNode> Nodes { get; set; } = [];

    public ProxySubscriptionProfile Copy() => new()
    {
        Id = Id,
        Name = Name,
        SourceUrl = SourceUrl,
        AutoUpdate = AutoUpdate,
        LastUpdatedUtc = LastUpdatedUtc,
        Nodes = Nodes.Select(node => node.Copy()).ToList()
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("订阅配置标识无效。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100 || Name.Any(char.IsControl))
            throw new InvalidDataException("订阅名称无效。");
        if (SourceUrl is null)
            throw new InvalidDataException("订阅地址无效。");
        if (SourceUrl.Length > 0)
        {
            if (SourceUrl.Length > 2048
                || SourceUrl.Any(char.IsControl)
                || !Uri.TryCreate(SourceUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new InvalidDataException("订阅地址必须是有效的 HTTP 或 HTTPS 链接。");
            }
        }
        if (Nodes is null || Nodes.Count > 10000 || Nodes.Any(node => node is null)
            || Nodes.Select(node => node.Id).Distinct().Count() != Nodes.Count)
        {
            throw new InvalidDataException("订阅节点列表无效或存在重复节点标识。");
        }
        foreach (var node in Nodes)
            node.Validate();
    }
}

public sealed record LocalProxyCoreInfo(
    string CoreName,
    string ExecutablePath,
    bool Available);
