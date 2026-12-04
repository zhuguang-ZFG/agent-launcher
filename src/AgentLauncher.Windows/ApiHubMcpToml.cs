using System.Globalization;
using System.Text;

namespace AgentLauncher.Windows;

// This scanner only identifies statement keys and management comments. Values and unknown
// tables are retained byte-for-byte; quoted and multiline values cannot masquerade as keys.
internal static class ApiHubMcpToml
{
    internal static string RemoveManagedBlock(string text, string beginMarker, string endMarker)
    {
        var begin = -1;
        var end = -1;
        foreach (var (start, length) in Statements(text))
        {
            var line = text.Substring(start, length).TrimEnd('\r', '\n');
            if (line == beginMarker)
            {
                if (begin >= 0) throw new InvalidDataException("Codex 配置包含重复的 MCP 管理标记。");
                begin = start;
            }
            if (line == endMarker)
            {
                if (begin < 0 || end >= 0) throw new InvalidDataException("Codex 配置的 MCP 管理标记不成对。");
                end = start + length;
            }
        }
        if (begin >= 0 && end < 0) throw new InvalidDataException("Codex 配置的 MCP 管理标记缺少结束行。");
        return begin < 0 ? text : text.Remove(begin, end - begin);
    }

    internal static void RejectCollisions(string text, IEnumerable<string> names)
    {
        var selected = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) return;
        List<string> table = [];
        foreach (var (start, length) in Statements(text))
        {
            var statement = text.Substring(start, length).Trim();
            if (statement.Length == 0 || statement[0] == '#') continue;
            var header = statement[0] == '[';
            var index = header ? (statement.StartsWith("[[", StringComparison.Ordinal) ? 2 : 1) : 0;
            var keys = ReadKeys(statement, ref index);
            if (keys.Count == 0) throw new InvalidDataException("Codex TOML 键无法安全识别，保留原配置。");
            if (header)
            {
                if (index >= statement.Length || statement[index] != ']') throw new InvalidDataException("Codex TOML 表头无效，保留原配置。");
                table = keys;
            }
            else
            {
                if (index >= statement.Length || statement[index] != '=') throw new InvalidDataException("Codex TOML 赋值无法安全识别，保留原配置。");
                keys = [.. table, .. keys];
            }
            if (keys[0] == "mcp_servers" && ((!header && keys.Count == 1) || keys.Count >= 2 && selected.Contains(keys[1])))
                throw new InvalidDataException("Codex config.toml 在托管区块外定义了同名 MCP 服务器或内联 MCP 表；请先移除或重命名冲突项。");
        }
    }

    private static List<string> ReadKeys(string text, ref int index)
    {
        var keys = new List<string>();
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length) break;
            var value = new StringBuilder();
            var quote = text[index] is '\'' or '"' ? text[index++] : '\0';
            if (quote != '\0')
            {
                var closed = false;
                while (index < text.Length)
                {
                    var ch = text[index++];
                    if (ch == quote) { closed = true; break; }
                    if (ch == '\\' && quote == '"')
                    {
                        if (index >= text.Length) break;
                        ch = text[index++];
                        if (ch is 'u' or 'U')
                        {
                            var size = ch == 'u' ? 4 : 8;
                            if (index + size > text.Length || !int.TryParse(text.AsSpan(index, size), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var scalar) || !Rune.IsValid(scalar))
                                throw new InvalidDataException("Codex TOML 引号键中的 Unicode 转义无效。");
                            value.Append(char.ConvertFromUtf32(scalar)); index += size; continue;
                        }
                        ch = ch switch { 'b' => '\b', 't' => '\t', 'n' => '\n', 'f' => '\f', 'r' => '\r', '"' => '"', '\\' => '\\', _ => throw new InvalidDataException("Codex TOML 引号键中的转义无效。") };
                    }
                    value.Append(ch);
                }
                if (!closed) throw new InvalidDataException("Codex TOML 引号键未闭合。");
            }
            else
            {
                while (index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] is '_' or '-')) value.Append(text[index++]);
                if (value.Length == 0) break;
            }
            keys.Add(value.ToString());
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length || text[index] != '.') break;
            index++;
        }
        return keys;
    }

    private static IEnumerable<(int Start, int Length)> Statements(string text)
    {
        var start = 0;
        var quote = '\0';
        var multiline = false;
        var comment = false;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (comment)
            {
                if (ch != '\n') continue;
                comment = false;
            }
            else if (quote != '\0')
            {
                if (quote == '"' && ch == '\\') { i++; continue; }
                if (ch == quote)
                {
                    if (!multiline) quote = '\0';
                    else if (i + 2 < text.Length && text[i + 1] == quote && text[i + 2] == quote)
                    {
                        i += 2;
                        while (i + 1 < text.Length && text[i + 1] == quote) i++;
                        quote = '\0'; multiline = false;
                    }
                }
                continue;
            }
            else if (ch == '#') { comment = true; continue; }
            else if (ch is '\'' or '"')
            {
                quote = ch;
                multiline = i + 2 < text.Length && text[i + 1] == ch && text[i + 2] == ch;
                if (multiline) i += 2;
                continue;
            }
            else if (ch is '[' or '{') depth++;
            else if (ch is ']' or '}') depth--;
            if (ch == '\n' && depth == 0)
            {
                yield return (start, i - start + 1); start = i + 1;
            }
        }
        if (quote != '\0' || depth != 0) throw new InvalidDataException("Codex TOML 包含未闭合的字符串或容器，保留原配置。");
        if (start < text.Length) yield return (start, text.Length - start);
    }
}
