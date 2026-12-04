using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentLauncher.Core;

// Bounded YAML subset for Verge's mapping/sequence enhancement files. Unknown syntax
// fails explicitly; the original encrypted profile is retained until Mihomo validates output.
internal sealed class ClashYamlValue
{
    public Dictionary<string, ClashYamlValue>? Map { get; init; }
    public List<ClashYamlValue>? Sequence { get; init; }
    public string Scalar { get; init; } = "null";
    public string Text => ClashYamlDocument.Unquote(Scalar);
    public ClashYamlValue Copy() => new() { Map = Map?.ToDictionary(p => p.Key, p => p.Value.Copy(), StringComparer.Ordinal), Sequence = Sequence?.Select(v => v.Copy()).ToList(), Scalar = Scalar };
    public static ClashYamlValue String(string value) => new() { Scalar = JsonSerializer.Serialize(value) };
}

internal static class ClashYamlDocument
{
    private sealed record Line(int Indent, string Text);
    public static ClashYamlValue Parse(string source)
    {
        if (Encoding.UTF8.GetByteCount(source) > 2 * 1024 * 1024) throw new InvalidDataException("YAML 超过 2 MiB。");
        if (source.TrimStart().StartsWith('{'))
        {
            try { using var json = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 48 }); return FromJson(json.RootElement); }
            catch (JsonException) { /* Ordinary YAML flow maps are handled below. */ }
        }
        var lines = new List<Line>(); var document = false;
        foreach (var original in source.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (original.Contains('\t')) throw new InvalidDataException("YAML 增强不支持 Tab 缩进。");
            var raw = StripComment(original).TrimEnd(); if (raw.Trim().Length == 0) continue;
            if (raw.Trim() == "---") { if (document || lines.Count > 0) throw new InvalidDataException("YAML 增强只支持单文档。"); document = true; continue; }
            var indent = raw.Length - raw.TrimStart(' ').Length; lines.Add(new(indent, raw[indent..]));
        }
        if (lines.Count == 0) return new() { Map = new(StringComparer.Ordinal) };
        var at = 0;
        if (lines.Count == 1 && (lines[0].Text.StartsWith('{') || lines[0].Text.StartsWith('['))) return Inline(lines[0].Text, 0);
        var value = Read(ref at, lines[0].Indent, 0);
        if (at != lines.Count) throw new InvalidDataException("YAML 增强存在不支持的缩进或标量。");
        return value;

        ClashYamlValue Read(ref int index, int indent, int depth)
        {
            if (depth > 48) throw new InvalidDataException("YAML 增强嵌套过深。");
            if (IsItem(lines[index].Text))
            {
                var items = new List<ClashYamlValue>();
                while (index < lines.Count && lines[index].Indent == indent && IsItem(lines[index].Text))
                {
                    var rest = lines[index++].Text[1..].TrimStart();
                    if (FindColon(rest) >= 0 && !rest.StartsWith('{') && !rest.StartsWith('[')) items.Add(ReadMap(ref index, indent + 2, depth + 1, rest));
                    else items.Add(ReadValue(ref index, indent, rest, depth + 1));
                }
                return new() { Sequence = items };
            }
            return ReadMap(ref index, indent, depth + 1, null);
        }
        ClashYamlValue ReadMap(ref int index, int indent, int depth, string? first)
        {
            if (depth > 48) throw new InvalidDataException("YAML 增强嵌套过深。");
            var values = new Dictionary<string, ClashYamlValue>(StringComparer.Ordinal);
            while (first is not null || (index < lines.Count && lines[index].Indent == indent && !IsItem(lines[index].Text)))
            {
                var text = first ?? lines[index++].Text; first = null;
                var colon = FindColon(text); if (colon <= 0) throw new InvalidDataException("YAML 增强需要普通映射键。");
                var key = Unquote(text[..colon].Trim()); if (key is "<<" || key.Length == 0 || key.StartsWith('?')) throw new InvalidDataException("YAML 增强不支持别名合并或复杂键。");
                var value = ReadValue(ref index, indent, text[(colon + 1)..].TrimStart(), depth + 1);
                if (!values.TryAdd(key, value)) throw new InvalidDataException("YAML 包含重复键。");
            }
            return new() { Map = values };
        }
        ClashYamlValue ReadValue(ref int index, int indent, string rest, int depth)
        {
            if (rest.Length == 0)
                return index < lines.Count && (lines[index].Indent > indent || (lines[index].Indent == indent && IsItem(lines[index].Text)))
                    ? Read(ref index, lines[index].Indent, depth + 1) : new();
            if (rest[0] is '|' or '>') throw new InvalidDataException("YAML 增强暂不支持多行标量，请使用普通引号字符串或独立完整配置。");
            return Inline(rest, depth);
        }
    }
    private static ClashYamlValue FromJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => new() { Map = value.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value), StringComparer.Ordinal) },
        JsonValueKind.Array => new() { Sequence = value.EnumerateArray().Select(FromJson).ToList() },
        _ => new() { Scalar = value.GetRawText() }
    };
    private static bool IsItem(string text) => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);
    private static ClashYamlValue Inline(string text, int depth)
    {
        if (depth > 48) throw new InvalidDataException("YAML 增强嵌套过深。");
        text = text.Trim(); if (text.Length == 0) return new();
        if (text[0] is '&' or '*' or '!' || text == "...") throw new InvalidDataException("YAML 增强不支持标签或锚点。");
        if (text.StartsWith('['))
        {
            if (!text.EndsWith(']')) throw new InvalidDataException("YAML 数组未闭合。");
            return new() { Sequence = Split(text[1..^1]).Select(part => Inline(part, depth + 1)).ToList() };
        }
        if (text.StartsWith('{'))
        {
            if (!text.EndsWith('}')) throw new InvalidDataException("YAML 映射未闭合。");
            var map = new Dictionary<string, ClashYamlValue>(StringComparer.Ordinal);
            foreach (var pair in Split(text[1..^1]))
            {
                var colon = FindColon(pair, flow: true); if (colon <= 0 || !map.TryAdd(Unquote(pair[..colon].Trim()), Inline(pair[(colon + 1)..], depth + 1))) throw new InvalidDataException("YAML 行内映射无效或重复。");
            }
            return new() { Map = map };
        }
        if (text[0] is '"' or '\'') _ = Unquote(text);
        return new() { Scalar = text };
    }
    private static IEnumerable<string> Split(string text)
    {
        var start = 0; char quote = '\0'; var nesting = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i]; if (quote != '\0') { if (quote == '"' && c == '\\') i++; else if (c == quote) { if (quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'') i++; else quote = '\0'; } continue; }
            if (c is '\'' or '"') quote = c;
            else if (c is '[' or '{') nesting++;
            else if (c is ']' or '}') nesting--;
            else if (c == ',' && nesting == 0) { if (text[start..i].Trim().Length > 0) yield return text[start..i].Trim(); start = i + 1; }
            if (nesting < 0) throw new InvalidDataException("YAML 行内容器未闭合。");
        }
        if (quote != '\0' || nesting != 0) throw new InvalidDataException("YAML 行内字符串或容器未闭合。");
        if (text[start..].Trim().Length > 0) yield return text[start..].Trim();
    }
    private static int FindColon(string text, bool flow = false)
    {
        char quote = '\0'; var nesting = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (quote == '"' && c == '\\') i++; else if (c == quote) { if (quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'') i++; else quote = '\0'; } continue; }
            if (c is '\'' or '"') quote = c; else if (c is '[' or '{') nesting++; else if (c is ']' or '}') nesting--;
            else if (c == ':' && nesting == 0 && (flow || i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))) return i;
        }
        return -1;
    }
    private static string StripComment(string text)
    {
        char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (quote == '"' && c == '\\') i++; else if (c == quote) { if (quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'') i++; else quote = '\0'; } }
            else if (c is '\'' or '"') quote = c; else if (c == '#' && (i == 0 || char.IsWhiteSpace(text[i - 1]))) return text[..i];
        }
        return text;
    }
    internal static string Unquote(string text)
    {
        if (text.Length == 0) return "";
        if (text[0] == '"') { if (!text.EndsWith('"')) throw new InvalidDataException("YAML 字符串未闭合。"); try { return JsonSerializer.Deserialize<string>(text) ?? ""; } catch (JsonException) { throw new InvalidDataException("YAML 双引号字符串使用了不支持的转义。"); } }
        if (text[0] == '\'') { if (!text.EndsWith('\'')) throw new InvalidDataException("YAML 字符串未闭合。"); return text[1..^1].Replace("''", "'", StringComparison.Ordinal); }
        return text;
    }
    public static string Write(ClashYamlValue value)
    {
        var output = new StringBuilder(); Append(value, 0); return output.ToString();
        void Append(ClashYamlValue node, int indent)
        {
            if (node.Map is { } map) foreach (var pair in map) { output.Append(' ', indent).Append(Regex.IsMatch(pair.Key, "^[A-Za-z0-9_-]+$") ? pair.Key : JsonSerializer.Serialize(pair.Key)).Append(':'); Value(pair.Value, indent); }
            else if (node.Sequence is { } list) foreach (var item in list) { output.Append(' ', indent).Append('-'); Value(item, indent); }
            else output.Append(' ', indent).AppendLine(node.Scalar);
        }
        void Value(ClashYamlValue node, int indent)
        {
            if (node.Map is { Count: 0 }) output.AppendLine(" {}"); else if (node.Sequence is { Count: 0 }) output.AppendLine(" []");
            else if (node.Map is not null || node.Sequence is not null) { output.AppendLine(); Append(node, indent + 2); }
            else output.Append(' ').AppendLine(node.Scalar);
        }
    }
}
