using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ProxySubscriptionParser
{
    private const int MaximumInputLength = 4 * 1024 * 1024;

    private static readonly (string FileName, string CoreName)[] KnownCoreExecutables =
    [
        ("mihomo.exe", "mihomo"),
        ("clash-meta.exe", "mihomo"),
        ("sing-box.exe", "sing-box")
    ];

    public static IReadOnlyList<ProxyNode> Parse(string rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            throw new InvalidDataException("订阅内容不能为空。");
        if (rawContent.Length > MaximumInputLength)
            throw new InvalidDataException("订阅内容过大，超过解析限制。");

        var trimmed = rawContent.Trim().TrimStart('\uFEFF');

        if (LooksLikeJsonObject(trimmed))
        {
            var jsonNodes = ParseSingBoxJson(trimmed);
            if (jsonNodes.Count > 0)
                return jsonNodes;
            throw new InvalidDataException("未在 Sing-box 配置中找到有效的代理节点。");
        }

        if (LooksLikeClashYaml(trimmed))
        {
            var yamlNodes = ParseClashYaml(trimmed);
            if (yamlNodes.Count > 0)
                return yamlNodes;
            throw new InvalidDataException("未在 Clash 配置中找到有效的代理节点。");
        }

        var contentToParse = trimmed;
        if (!ContainsUriLines(trimmed) && TryDecodeBase64Utf8(trimmed, out var decoded) && !string.IsNullOrWhiteSpace(decoded))
        {
            var decodedTrimmed = decoded.Trim().TrimStart('\uFEFF');
            if (LooksLikeJsonObject(decodedTrimmed))
            {
                var jsonNodes = ParseSingBoxJson(decodedTrimmed);
                if (jsonNodes.Count > 0)
                    return jsonNodes;
            }
            if (LooksLikeClashYaml(decodedTrimmed))
            {
                var yamlNodes = ParseClashYaml(decodedTrimmed);
                if (yamlNodes.Count > 0)
                    return yamlNodes;
            }
            contentToParse = decodedTrimmed;
        }

        var uriNodes = ParseUriList(contentToParse);
        if (uriNodes.Count > 0)
            return uriNodes;

        throw new InvalidDataException("未能识别订阅格式或未找到任何有效代理节点。");
    }

    public static IReadOnlyList<LocalProxyCoreInfo> DetectProxyCores(IEnumerable<string>? extraDirs = null)
    {
        var searchDirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var full = dir.Trim();
            if (seenDirs.Add(full) && Directory.Exists(full))
                searchDirs.Add(full);
        }

        if (extraDirs is not null)
        {
            foreach (var dir in extraDirs)
                AddDir(dir);
        }

        AddDir(AppContext.BaseDirectory);
        AddDir(Environment.CurrentDirectory);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            AddDir(Path.Combine(localAppData, "mihomo"));
            AddDir(Path.Combine(localAppData, "sing-box"));
            AddDir(Path.Combine(localAppData, "Programs", "mihomo"));
            AddDir(Path.Combine(localAppData, "Programs", "sing-box"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                AddDir(segment);
        }

        var results = new List<LocalProxyCoreInfo>();
        var foundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in searchDirs)
        {
            foreach (var (fileName, coreName) in KnownCoreExecutables)
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate) && foundPaths.Add(candidate))
                    results.Add(new LocalProxyCoreInfo(coreName, candidate, true));
            }
        }

        return results;
    }

    public static Dictionary<string, string> BuildLocalProxyEnvironment(int loopbackPort)
    {
        if (loopbackPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(loopbackPort), "本地代理端口必须在 1 到 65535 之间。");

        var proxyUrl = $"http://127.0.0.1:{loopbackPort}";
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HTTP_PROXY"] = proxyUrl,
            ["HTTPS_PROXY"] = proxyUrl,
            ["ALL_PROXY"] = proxyUrl,
            ["http_proxy"] = proxyUrl,
            ["https_proxy"] = proxyUrl,
            ["all_proxy"] = proxyUrl
        };
    }

    private static bool LooksLikeJsonObject(string text) => text.StartsWith('{') && text.EndsWith('}');

    private static bool LooksLikeClashYaml(string text)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (line.StartsWith("proxies:", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool ContainsUriLines(string text)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (StartsWithProxyScheme(line))
                return true;
        }
        return false;
    }

    private static bool StartsWithProxyScheme(string line) =>
        line.StartsWith("ss://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("socks://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static List<ProxyNode> ParseUriList(string text)
    {
        var nodes = new List<ProxyNode>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var node = TryParseUri(line);
            if (node is not null)
                nodes.Add(node);
        }
        return nodes;
    }

    private static ProxyNode? TryParseUri(string line)
    {
        var schemeEnd = line.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return null;

        var rawScheme = line[..schemeEnd].ToLowerInvariant();
        if (rawScheme == "vmess")
            return TryParseVmessUri(line["vmess://".Length..]);

        var protocol = NormalizeProtocol(rawScheme);
        if (protocol is null)
            return null;

        // ss://BASE64(method:password)@host:port#name or ss://BASE64(method:password@host:port)#name
        if (rawScheme == "ss")
            return TryParseShadowsocksUri(line);

        if (!Uri.TryCreate(line, UriKind.Absolute, out var uri))
            return null;

        var host = UnwrapHost(uri.Host);
        var port = uri.Port;
        if (port <= 0)
            return null;

        var fragment = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        var name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment.Trim();

        var query = ParseQuery(uri.Query);
        var security = query.TryGetValue("security", out var sec) ? sec.ToLowerInvariant() : "";
        var tlsFlag = query.TryGetValue("tls", out var tlsVal) ? tlsVal.ToLowerInvariant() : "";
        var tls = protocol is "trojan" or "hysteria2" or "tuic"
            || rawScheme == "https"
            || security is "tls" or "reality" or "xtls"
            || tlsFlag is "1" or "true" or "tls";

        var skipCertVerify = IsTruthy(query, "allowInsecure")
            || IsTruthy(query, "insecure")
            || IsTruthy(query, "skip-cert-verify");

        return CreateValidatedNode(name, protocol, host, port, tls, skipCertVerify, rawScheme);
    }

    private static ProxyNode? TryParseVmessUri(string payload)
    {
        var hashIdx = payload.IndexOf('#');
        var encoded = hashIdx >= 0 ? payload[..hashIdx] : payload;
        if (!TryDecodeBase64Utf8(encoded.Trim(), out var json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var root = doc.RootElement;
            var host = GetJsonString(root, "add");
            var port = GetJsonInt(root, "port");
            if (string.IsNullOrWhiteSpace(host) || port is null or < 1 or > 65535)
                return null;

            var ps = GetJsonString(root, "ps");
            var name = string.IsNullOrWhiteSpace(ps) ? $"{host}:{port.Value}" : ps.Trim();
            var tlsValue = GetJsonString(root, "tls");
            var tls = string.Equals(tlsValue, "tls", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tlsValue, "true", StringComparison.OrdinalIgnoreCase)
                || tlsValue == "1";

            return CreateValidatedNode(name, "vmess", UnwrapHost(host), port.Value, tls, false, "vmess");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ProxyNode? TryParseShadowsocksUri(string line)
    {
        var body = line["ss://".Length..];
        var hashIdx = body.IndexOf('#');
        var fragment = hashIdx >= 0 ? Uri.UnescapeDataString(body[(hashIdx + 1)..]) : "";
        var mainPart = hashIdx >= 0 ? body[..hashIdx] : body;

        var queryIdx = mainPart.IndexOf('?');
        if (queryIdx >= 0)
            mainPart = mainPart[..queryIdx];

        if (!mainPart.Contains('@', StringComparison.Ordinal))
        {
            if (TryDecodeBase64Utf8(mainPart, out var decoded) && decoded.Contains('@', StringComparison.Ordinal))
                mainPart = decoded;
        }

        var atIdx = mainPart.LastIndexOf('@');
        if (atIdx < 0 || atIdx == mainPart.Length - 1)
            return null;

        var hostPort = mainPart[(atIdx + 1)..];
        if (!TrySplitHostPort(hostPort, out var host, out var port))
            return null;

        var name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment.Trim();
        return CreateValidatedNode(name, "ss", host, port, false, false, "ss");
    }

    private static List<ProxyNode> ParseClashYaml(string text)
    {
        var nodes = new List<ProxyNode>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inProxies = false;
        var proxiesIndent = -1;
        Dictionary<string, string>? currentBlock = null;
        var currentItemIndent = -1;

        void FlushCurrent()
        {
            if (currentBlock is null)
                return;
            var node = BuildNodeFromMap(currentBlock);
            if (node is not null)
                nodes.Add(node);
            currentBlock = null;
        }

        foreach (var rawLine in lines)
        {
            var cleaned = StripYamlComment(rawLine);
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;

            var indent = CountLeadingSpaces(cleaned);
            var trimmed = cleaned.Trim();

            if (!inProxies)
            {
                if (trimmed.StartsWith("proxies:", StringComparison.Ordinal))
                {
                    inProxies = true;
                    proxiesIndent = indent;
                }
                continue;
            }

            if (indent <= proxiesIndent && !trimmed.StartsWith('-'))
            {
                FlushCurrent();
                break;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                FlushCurrent();
                var itemContent = trimmed.Length > 1 ? trimmed[1..].TrimStart() : "";
                if (itemContent.StartsWith('{') && itemContent.EndsWith('}'))
                {
                    var inlineMap = ParseInlineYamlObject(itemContent);
                    var inlineNode = BuildNodeFromMap(inlineMap);
                    if (inlineNode is not null)
                        nodes.Add(inlineNode);
                    currentItemIndent = -1;
                }
                else
                {
                    currentBlock = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    currentItemIndent = indent;
                    if (TrySplitYamlKeyValue(itemContent, out var key, out var value))
                        currentBlock[key] = value;
                }
                continue;
            }

            if (currentBlock is not null && indent > currentItemIndent)
            {
                if (TrySplitYamlKeyValue(trimmed, out var key, out var value))
                    currentBlock[key] = value;
            }
        }

        FlushCurrent();
        return nodes;
    }

    private static List<ProxyNode> ParseSingBoxJson(string json)
    {
        var nodes = new List<ProxyNode>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return nodes;
            if (!doc.RootElement.TryGetProperty("outbounds", out var outbounds) || outbounds.ValueKind != JsonValueKind.Array)
                return nodes;

            foreach (var item in outbounds.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var rawType = GetJsonString(item, "type");
                var protocol = NormalizeProtocol(rawType);
                if (protocol is null)
                    continue;

                var server = GetJsonString(item, "server");
                var port = GetJsonInt(item, "server_port");
                if (string.IsNullOrWhiteSpace(server) || port is null or < 1 or > 65535)
                    continue;

                var tag = GetJsonString(item, "tag");
                var name = string.IsNullOrWhiteSpace(tag) ? $"{server}:{port.Value}" : tag.Trim();

                var tls = false;
                var skipCertVerify = false;
                if (item.TryGetProperty("tls", out var tlsObj) && tlsObj.ValueKind == JsonValueKind.Object)
                {
                    tls = GetJsonBool(tlsObj, "enabled") ?? true;
                    skipCertVerify = GetJsonBool(tlsObj, "insecure") ?? false;
                }
                else if (protocol is "trojan" or "hysteria2" or "tuic")
                {
                    tls = true;
                }

                var node = CreateValidatedNode(name, protocol, UnwrapHost(server), port.Value, tls, skipCertVerify, rawType ?? protocol);
                if (node is not null)
                    nodes.Add(node);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return nodes;
    }

    private static ProxyNode? BuildNodeFromMap(Dictionary<string, string> map)
    {
        if (!map.TryGetValue("type", out var rawType))
            return null;

        var protocol = NormalizeProtocol(rawType);
        if (protocol is null)
            return null;

        if (!map.TryGetValue("server", out var server) || string.IsNullOrWhiteSpace(server))
            return null;
        if (!map.TryGetValue("port", out var portText) || !int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            return null;

        var name = map.TryGetValue("name", out var rawName) && !string.IsNullOrWhiteSpace(rawName)
            ? rawName
            : $"{server}:{port}";

        var tls = protocol is "trojan" or "hysteria2" or "tuic";
        if (map.TryGetValue("tls", out var tlsText) && bool.TryParse(tlsText, out var parsedTls))
            tls = parsedTls;

        var skipCertVerify = false;
        if (map.TryGetValue("skip-cert-verify", out var skipText) && bool.TryParse(skipText, out var parsedSkip))
            skipCertVerify = parsedSkip;

        return CreateValidatedNode(name, protocol, UnwrapHost(server), port, tls, skipCertVerify, rawType);
    }

    private static ProxyNode? CreateValidatedNode(
        string name,
        string protocol,
        string server,
        int port,
        bool tls,
        bool skipCertVerify,
        string rawType)
    {
        var node = new ProxyNode
        {
            Name = SanitizeText(name, 200),
            Protocol = protocol,
            Server = server.Trim(),
            Port = port,
            Tls = tls,
            SkipCertVerify = skipCertVerify,
            RawType = SanitizeText(rawType, 64)
        };

        try
        {
            node.Validate();
            return node;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string? NormalizeProtocol(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
            return null;

        return rawType.Trim().ToLowerInvariant() switch
        {
            "ss" or "shadowsocks" => "ss",
            "vmess" => "vmess",
            "vless" => "vless",
            "trojan" => "trojan",
            "hy2" or "hysteria2" => "hysteria2",
            "tuic" => "tuic",
            "socks" or "socks5" => "socks",
            "http" or "https" => "http",
            _ => null
        };
    }

    private static bool TryDecodeBase64Utf8(string input, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var normalized = input.Trim()
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace('-', '+')
            .Replace('_', '/');

        var mod = normalized.Length % 4;
        if (mod == 1)
            return false;
        if (mod > 0)
            normalized = normalized.PadRight(normalized.Length + (4 - mod), '=');

        try
        {
            var bytes = Convert.FromBase64String(normalized);
            decoded = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
            return result;

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
            result[key] = value;
        }
        return result;
    }

    private static bool IsTruthy(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var val)
        && (val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase));

    private static bool TrySplitHostPort(string hostPort, out string host, out int port)
    {
        host = "";
        port = 0;
        var trimmed = hostPort.Trim();
        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1 || closeBracket + 2 >= trimmed.Length || trimmed[closeBracket + 1] != ':')
                return false;
            host = trimmed[1..closeBracket];
            return int.TryParse(trimmed[(closeBracket + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
        }

        var colon = trimmed.LastIndexOf(':');
        if (colon <= 0 || colon == trimmed.Length - 1)
            return false;

        host = trimmed[..colon];
        return int.TryParse(trimmed[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
    }

    private static Dictionary<string, string> ParseInlineYamlObject(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inner = text.Trim();
        if (inner.StartsWith('{'))
            inner = inner[1..];
        if (inner.EndsWith('}'))
            inner = inner[..^1];

        foreach (var part in SplitTopLevelComma(inner))
        {
            if (TrySplitYamlKeyValue(part, out var key, out var value))
                map[key] = value;
        }
        return map;
    }

    private static IEnumerable<string> SplitTopLevelComma(string input)
    {
        var depth = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var start = 0;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '\'' && !inDoubleQuote)
                inSingleQuote = !inSingleQuote;
            else if (c == '"' && !inSingleQuote)
                inDoubleQuote = !inDoubleQuote;
            else if (!inSingleQuote && !inDoubleQuote)
            {
                if (c is '{' or '[')
                    depth++;
                else if (c is '}' or ']' && depth > 0)
                    depth--;
                else if (c == ',' && depth == 0)
                {
                    yield return input[start..i];
                    start = i + 1;
                }
            }
        }

        if (start < input.Length)
            yield return input[start..];
    }

    private static bool TrySplitYamlKeyValue(string text, out string key, out string value)
    {
        key = "";
        value = "";
        var colon = text.IndexOf(':');
        if (colon <= 0)
            return false;

        key = UnquoteYaml(text[..colon].Trim());
        value = UnquoteYaml(text[(colon + 1)..].Trim());
        return key.Length > 0;
    }

    private static string UnquoteYaml(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    private static string StripYamlComment(string line)
    {
        var inSingleQuote = false;
        var inDoubleQuote = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'' && !inDoubleQuote)
                inSingleQuote = !inSingleQuote;
            else if (c == '"' && !inSingleQuote)
                inDoubleQuote = !inDoubleQuote;
            else if (c == '#' && !inSingleQuote && !inDoubleQuote && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }
        return line;
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }

    private static string UnwrapHost(string host) => host.Trim().Trim('[', ']');

    private static string SanitizeText(string value, int maxLength)
    {
        var cleaned = new string(value.Trim().Where(c => !char.IsControl(c)).ToArray());
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    private static string? GetJsonString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static int? GetJsonInt(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static bool? GetJsonBool(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }
}
