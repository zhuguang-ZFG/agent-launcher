using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentLauncher.Core;

// This is deliberately a restricted mapping editor, not a general YAML parser.
// Mihomo performs the authoritative syntax/semantic validation before any start or reload.
public static class ClashConfigComposer
{
    private static readonly HashSet<string> Removed = new(StringComparer.OrdinalIgnoreCase)
    {
        "port", "socks-port", "mixed-port", "redir-port", "tproxy-port", "allow-lan", "bind-address",
        "external-controller", "external-controller-tls", "external-controller-unix", "external-controller-pipe",
        "external-ui", "external-ui-url", "secret", "tun", "listeners", "tunnels", "authentication",
        "skip-auth-prefixes", "lan-allowed-ips", "lan-disallowed-ips", "interface-name", "routing-mark",
        "iptables", "experimental", "script", "mode", "dns", "external-controller-cors"
    };

    public static string Compose(string source, int mixedPort, int controllerPort, string secret, string mode = "rule")
    {
        if (mixedPort is < 1024 or > 65535 || controllerPort is < 1024 or > 65535 || mixedPort == controllerPort)
            throw new ArgumentException("代理和 Controller 需要两个不同的 1024–65535 端口。");
        if (secret.Length < 32 || secret.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("Controller 密钥格式无效。");
        if (mode is not ("rule" or "global" or "direct")) throw new ArgumentException("代理模式无效。");
        var controlled = new JsonObject
        {
            ["port"] = 0, ["socks-port"] = 0, ["redir-port"] = 0, ["tproxy-port"] = 0,
            ["mixed-port"] = mixedPort, ["allow-lan"] = false, ["bind-address"] = "127.0.0.1",
            ["external-controller"] = "127.0.0.1:" + controllerPort, ["secret"] = secret,
            ["tun"] = new JsonObject { ["enable"] = false }, ["mode"] = mode
        };
        if (source.TrimStart().StartsWith('{'))
        {
            var root = JsonNode.Parse(source) as JsonObject ?? throw new InvalidDataException("配置必须是对象。");
            var dns = root["dns"]?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var name in root.Select(p => p.Key).Where(Removed.Contains).ToArray()) root.Remove(name);
            foreach (var pair in controlled) root[pair.Key] = pair.Value?.DeepClone();
            dns["listen"] = ""; root["dns"] = dns;
            return root.ToJsonString();
        }
        var sections = Sections(source);
        var result = new StringBuilder();
        foreach (var pair in sections) if (!Removed.Contains(pair.Key)) result.Append(pair.Value);
        if (sections.TryGetValue("dns", out var dnsSection))
        {
            var firstNewline = dnsSection.IndexOf('\n');
            if (firstNewline < 0 || dnsSection[..firstNewline].Trim() != "dns:") throw new InvalidDataException("DNS 配置需要普通 YAML 缩进映射，或使用 JSON 配置。");
            var lines = dnsSection[(firstNewline + 1)..].Split('\n');
            var indent = lines.Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).Select(l => l.Length - l.TrimStart(' ').Length).DefaultIfEmpty(2).Min();
            if (indent < 1) throw new InvalidDataException("DNS 缩进无效。");
            var nested = Sections(string.Join('\n', lines.Select(l => l.Length >= indent ? l[indent..] : "")));
            result.AppendLine("dns:");
            foreach (var pair in nested.Where(p => !p.Key.Equals("listen", StringComparison.OrdinalIgnoreCase)))
                foreach (var line in pair.Value.TrimEnd('\n').Split('\n')) result.Append("  ").AppendLine(line);
            result.AppendLine("  listen: \"\"");
        }
        foreach (var pair in controlled) result.Append(pair.Key).Append(": ").AppendLine(pair.Value?.ToJsonString() ?? "null");
        return result.ToString();
    }

    private static Dictionary<string, string> Sections(string source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null; var body = new StringBuilder();
        foreach (var line in source.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF').Split('\n'))
        {
            if (line.Contains('\t') || Regex.IsMatch(line, @"(^|\s)[&*!][A-Za-z0-9_]"))
                throw new InvalidDataException("此配置包含 YAML 标签、锚点或 Tab；请导出为普通 YAML/JSON 后导入。");
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) { if (current is not null) body.AppendLine(line); continue; }
            if (!char.IsWhiteSpace(line[0]))
            {
                if (line.StartsWith("- ", StringComparison.Ordinal) && current is not null) { body.AppendLine(line); continue; }
                if (line.Trim() == "---" && current is null && result.Count == 0) continue;
                var match = Regex.Match(line, @"^([A-Za-z][A-Za-z0-9_-]*):(?:\s|$)");
                if (!match.Success) throw new InvalidDataException("配置必须使用单文档、普通键名的 YAML 映射，或 JSON 对象。");
                if (current is not null) result.Add(current, body.ToString());
                current = match.Groups[1].Value; body.Clear();
                if (result.ContainsKey(current)) throw new InvalidDataException("配置包含重复键：" + current);
            }
            else if (current is null) throw new InvalidDataException("配置根节点缩进无效。");
            body.AppendLine(line);
        }
        if (current is not null) result.Add(current, body.ToString());
        if (result.Count == 0) throw new InvalidDataException("配置为空。");
        return result;
    }
}
