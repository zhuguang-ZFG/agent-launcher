using System.Globalization;
using System.Text;

namespace AgentLauncher.Windows;

internal sealed record GdbMiValue(string? Text, List<(string? Name, GdbMiValue Value)>? Children)
{
    internal GdbMiValue? Get(string name)
    {
        if (Children is not null)
            foreach (var item in Children)
                if (item.Name == name) return item.Value;
        return null;
    }

    internal string? Read(string name) => Get(name)?.Text;
}

internal sealed record GdbMiRecord(int? Token, char Kind, string Class, GdbMiValue Fields)
{
    internal static GdbMiRecord? Parse(string line)
    {
        var at = 0;
        while (at < line.Length && char.IsAsciiDigit(line[at])) at++;
        if (at == line.Length || line[at] is not ('^' or '*' or '=')) return null;
        var token = at == 0 ? (int?)null : int.Parse(line.AsSpan(0, at), NumberStyles.None, CultureInfo.InvariantCulture);
        var kind = line[at++];
        var start = at;
        while (at < line.Length && line[at] != ',') at++;
        if (at == start) throw new FormatException("GDB 响应缺少记录类型。");
        var recordClass = line[start..at];
        var fields = new List<(string? Name, GdbMiValue Value)>();
        while (at < line.Length) { Require(','); fields.Add(ReadItem(0, true)); }
        return new(token, kind, recordClass, new(null, fields));

        (string? Name, GdbMiValue Value) ReadItem(int depth, bool named)
        {
            if (at == line.Length || depth > 24) throw new FormatException("GDB 响应截断或嵌套过深。");
            string? name = null;
            if (named || line[at] is not ('"' or '{' or '['))
            {
                var key = at;
                while (at < line.Length && (char.IsAsciiLetterOrDigit(line[at]) || line[at] is '-' or '_')) at++;
                if (key == at) throw new FormatException("GDB 响应字段无效。");
                name = line[key..at]; Require('=');
            }
            if (at == line.Length) throw new FormatException("GDB 响应字段缺少值。");
            if (line[at] == '"') return (name, new(ReadString(), null));
            var opener = line[at++];
            var close = opener switch { '{' => '}', '[' => ']', _ => throw new FormatException("GDB 响应值格式无效。") };
            var values = new List<(string?, GdbMiValue)>();
            if (at < line.Length && line[at] != close)
            {
                values.Add(ReadItem(depth + 1, opener == '{'));
                while (at < line.Length && line[at] == ',') { at++; values.Add(ReadItem(depth + 1, opener == '{')); }
            }
            Require(close);
            return (name, new(null, values));
        }

        string ReadString()
        {
            Require('"');
            var first = at;
            while (at < line.Length && line[at] is not ('"' or '\\')) at++;
            if (at < line.Length && line[at] == '"') return line[first..at++];
            var text = new StringBuilder(); text.Append(line, first, at - first);
            Span<byte> escaped = stackalloc byte[64];
            while (at < line.Length)
            {
                var current = line[at++];
                if (current == '"') return text.ToString();
                if (current != '\\') { text.Append(current); continue; }
                if (at == line.Length) break;
                if (line[at] is >= '0' and <= '7')
                {
                    var count = 0;
                    do
                    {
                        var value = 0;
                        for (var digits = 0; digits < 3 && at < line.Length && line[at] is >= '0' and <= '7'; digits++)
                            value = value * 8 + (line[at++] - '0');
                        escaped[count++] = (byte)value;
                        if (count == escaped.Length || at + 1 >= line.Length || line[at] != '\\' || line[at + 1] is < '0' or > '7') break;
                        at++;
                    } while (true);
                    text.Append(Encoding.UTF8.GetString(escaped[..count]));
                    continue;
                }
                text.Append(line[at++] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', var value => value });
            }
            throw new FormatException("GDB 响应字符串截断。");
        }

        void Require(char expected)
        {
            if (at == line.Length || line[at++] != expected) throw new FormatException("GDB 响应结构无效。");
        }
    }

    internal static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    internal static string Quote(string value) => '"' + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + '"';
}
