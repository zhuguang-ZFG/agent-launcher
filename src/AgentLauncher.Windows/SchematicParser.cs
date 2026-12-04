using System.Text;
using System.Text.Json;
using System.Xml;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class SchematicParser
{
    public const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxSExprDepth = 128;
    private const int MaxJsonDepth = 64;

    private static readonly string[] PowerKeywords =
    [
        "VCC", "VDD", "3V3", "3.3V", "5V", "1V8", "12V", "24V",
        "GND", "VSS", "AGND", "DGND", "PGND", "VBAT", "VBUS", "VIN", "AVCC", "DVCC"
    ];

    public static SchematicSummary ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("文件路径不能为空。", nameof(filePath));

        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new FileNotFoundException("找不到指定的原理图文件。", fullPath);

        if (info.Length > MaxFileBytes)
            throw new InvalidDataException($"文件大小超过限制（最大 {MaxFileBytes / (1024 * 1024)} MB）。");

        var content = File.ReadAllText(fullPath, Encoding.UTF8);
        return ParseContent(content, Path.GetExtension(fullPath));
    }

    public static SchematicSummary ParseContent(string content, string? fileNameOrExtension = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidDataException("原理图内容为空。");

        if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
            throw new InvalidDataException($"内容大小超过限制（最大 {MaxFileBytes / (1024 * 1024)} MB）。");

        var format = DetectFormat(content, fileNameOrExtension);
        var summary = format switch
        {
            "kicad-net" => ParseKiCadSExpr(content, "kicad-net"),
            "kicad-sexpr" => ParseKiCadSExpr(content, "kicad-sexpr"),
            "easyeda-json" => ParseEasyEdaJson(content),
            "eagle-xml" => ParseEagleXml(content),
            "bom-csv" => ParseBomCsv(content),
            _ => throw new InvalidDataException($"不支持的原理图格式: {format}")
        };

        if (format == "kicad-net")
        {
            summary.ConnectivityReliable = summary.PinConnections.Count > 0 && summary.PinConnections.All(p => !string.IsNullOrWhiteSpace(p.PinNumber));
            summary.ConnectivityNote = summary.ConnectivityReliable ? "KiCad 显式网表：器件、物理引脚编号与网络直接对应。" : "网表未包含完整的物理引脚编号。";
        }
        else if (format is "easyeda-json" or "eagle-xml")
            summary.ConnectivityNote = "已解析器件与逻辑网络；尚未验证符号引脚到封装焊盘的映射。请使用 KiCad 显式物理引脚网表。";
        var conflicts = summary.PinConnections.GroupBy(p => (p.ComponentRef, p.PinNumber)).Any(g => g.Select(p => p.NetName).Distinct().Count() > 1);
        if (conflicts) { summary.ConnectivityReliable = false; summary.ConnectivityNote = "同一物理引脚出现在多个网络，必须先修复网表。"; }
        AnalyzeSummary(summary);
        return summary;
    }

    private static string ExtractEasyEdaTextField(string[] fields)
    {
        for (var i = 0; i < fields.Length - 1; i++)
        {
            if (string.Equals(fields[i], "comment", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(fields[i + 1]))
            {
                return fields[i + 1].Trim();
            }
        }

        if (fields.Length > 10 && !string.IsNullOrWhiteSpace(fields[10]))
            return fields[10].Trim();

        return "";
    }

    private static string DetectFormat(string content, string? fileNameOrExtension)
    {
        var ext = string.Empty;
        if (!string.IsNullOrWhiteSpace(fileNameOrExtension))
        {
            var trimmedExt = fileNameOrExtension.Trim();
            ext = trimmedExt.StartsWith('.') ? trimmedExt.ToLowerInvariant() : Path.GetExtension(trimmedExt).ToLowerInvariant();
        }

        var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        // Content sniffing takes priority for ambiguous extensions like .sch
        if (trimmed.StartsWith('<'))
        {
            if (trimmed.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("<eagle", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
            {
                return "eagle-xml";
            }
        }

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return "easyeda-json";

        if (trimmed.StartsWith('('))
        {
            if (trimmed.Contains("(kicad_sch", StringComparison.OrdinalIgnoreCase))
                return "kicad-sexpr";
            return "kicad-net";
        }

        if (ext == ".kicad_net") return "kicad-net";
        if (ext == ".kicad_sch") return "kicad-sexpr";
        if (ext is ".json" or ".epro") return "easyeda-json";
        if (ext == ".csv" || LooksLikeBomCsv(trimmed)) return "bom-csv";

        throw new InvalidDataException("无法识别的原理图或 BOM 文件格式。");
    }

    private static bool LooksLikeBomCsv(string trimmed)
    {
        var newlineIdx = trimmed.IndexOfAny(['\r', '\n']);
        var firstLine = newlineIdx >= 0 ? trimmed[..newlineIdx] : trimmed;
        return firstLine.Contains("Reference", StringComparison.OrdinalIgnoreCase) ||
               firstLine.Contains("Designator", StringComparison.OrdinalIgnoreCase) ||
               (firstLine.Contains(',') && firstLine.Contains("Value", StringComparison.OrdinalIgnoreCase));
    }

    #region KiCad S-Expression Parser

    private sealed class SExprNode
    {
        public string? Atom { get; init; }
        public List<SExprNode> Children { get; } = [];
        public bool IsList => Atom is null;
        public string Head => Children.Count > 0 && Children[0].Atom is not null ? Children[0].Atom! : "";
    }

    private static SchematicSummary ParseKiCadSExpr(string content, string format)
    {
        var root = ParseSExpr(content);
        var summary = new SchematicSummary { SourceFormat = format };
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (format == "kicad-net")
        {
            var componentsNode = FindFirstChild(root, "components");
            if (componentsNode is not null)
            {
                foreach (var comp in FindChildren(componentsNode, "comp"))
                {
                    var reference = GetChildValue(comp, "ref");
                    if (string.IsNullOrWhiteSpace(reference) || !seenRefs.Add(reference))
                        continue;

                    var value = GetChildValue(comp, "value");
                    var footprint = GetChildValue(comp, "footprint");
                    var partNumber = ExtractKiCadField(comp, "PartNumber", "MPN", "LCSC", "Part");
                    summary.Components.Add(new SchematicComponent(reference, value, footprint, partNumber));
                }
            }

            var netsNode = FindFirstChild(root, "nets");
            if (netsNode is not null)
            {
                foreach (var netNode in FindChildren(netsNode, "net"))
                {
                    var netName = GetChildValue(netNode, "name");
                    if (string.IsNullOrWhiteSpace(netName))
                        continue;

                    var nodes = new List<string>();
                    foreach (var nodeExpr in FindChildren(netNode, "node"))
                    {
                        var nodeRef = GetChildValue(nodeExpr, "ref");
                        var pinNum = GetChildValue(nodeExpr, "pin");
                        var pinFunc = GetChildValue(nodeExpr, "pinfunction");
                        if (string.IsNullOrWhiteSpace(nodeRef))
                            continue;

                        var pinLabel = !string.IsNullOrWhiteSpace(pinFunc) ? pinFunc : pinNum;
                        var nodeDisplay = string.IsNullOrWhiteSpace(pinLabel) ? nodeRef : $"{nodeRef}.{pinLabel}";
                        nodes.Add(nodeDisplay);
                        summary.PinConnections.Add(new SchematicPinConnection(nodeRef, pinNum, pinFunc, netName));
                    }

                    summary.Nets.Add(new SchematicNet(netName, nodes));
                }
            }
        }
        else
        {
            // .kicad_sch S-expression
            foreach (var sym in FindChildren(root, "symbol"))
            {
                var reference = GetKiCadProperty(sym, "Reference");
                if (string.IsNullOrWhiteSpace(reference) || reference.StartsWith('#') || !seenRefs.Add(reference))
                    continue;

                var value = GetKiCadProperty(sym, "Value");
                if (string.IsNullOrWhiteSpace(value))
                    value = GetChildValue(sym, "lib_id");
                var footprint = GetKiCadProperty(sym, "Footprint");
                var partNumber = GetKiCadProperty(sym, "MPN");
                if (string.IsNullOrWhiteSpace(partNumber))
                    partNumber = GetKiCadProperty(sym, "PartNumber");
                if (string.IsNullOrWhiteSpace(partNumber))
                    partNumber = GetKiCadProperty(sym, "LCSC");

                summary.Components.Add(new SchematicComponent(reference, value, footprint, partNumber));
            }

            // Optional nets or labels in .kicad_sch
            var netsNode = FindFirstChild(root, "nets");
            if (netsNode is not null)
            {
                foreach (var netNode in FindChildren(netsNode, "net"))
                {
                    var netName = GetChildValue(netNode, "name");
                    if (string.IsNullOrWhiteSpace(netName))
                        continue;
                    var nodes = new List<string>();
                    foreach (var nodeExpr in FindChildren(netNode, "node"))
                    {
                        var nodeRef = GetChildValue(nodeExpr, "ref");
                        var pin = GetChildValue(nodeExpr, "pin");
                        if (!string.IsNullOrWhiteSpace(nodeRef))
                            nodes.Add(string.IsNullOrWhiteSpace(pin) ? nodeRef : $"{nodeRef}.{pin}");
                    }
                    summary.Nets.Add(new SchematicNet(netName, nodes));
                }
            }
            else
            {
                ResolveNativeKiCad(root, summary);
            }
        }

        return summary;
    }

    private static bool TryParseXy(SExprNode node, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (node.Children.Count < 3) return false;
        return double.TryParse(node.Children[1].Atom, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)
            && double.TryParse(node.Children[2].Atom, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out y);
    }

    private static SExprNode ParseSExpr(string input)
    {
        var stack = new Stack<SExprNode>();
        SExprNode? root = null;
        var i = 0;
        var len = input.Length;

        while (i < len)
        {
            var ch = input[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == ';')
            {
                while (i < len && input[i] != '\n') i++;
                continue;
            }

            if (ch == '(')
            {
                if (stack.Count >= MaxSExprDepth)
                    throw new InvalidDataException($"S-表达式嵌套深度超过限制（最大 {MaxSExprDepth} 层）。");

                var node = new SExprNode();
                if (stack.Count > 0)
                    stack.Peek().Children.Add(node);
                else
                    root ??= node;

                stack.Push(node);
                i++;
            }
            else if (ch == ')')
            {
                if (stack.Count == 0)
                    throw new InvalidDataException("S-表达式括号不匹配（多余的右括号）。");

                stack.Pop();
                i++;
                if (stack.Count == 0 && root is not null)
                    break;
            }
            else if (ch == '"')
            {
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < len)
                {
                    var c = input[i++];
                    if (c == '\\' && i < len)
                    {
                        var next = input[i++];
                        sb.Append(next switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            _ => next
                        });
                    }
                    else if (c == '"')
                    {
                        closed = true;
                        break;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }

                if (!closed)
                    throw new InvalidDataException("S-表达式存在未闭合的字符串引号。");

                if (stack.Count > 0)
                    stack.Peek().Children.Add(new SExprNode { Atom = sb.ToString() });
            }
            else
            {
                var start = i;
                while (i < len && !char.IsWhiteSpace(input[i]) && input[i] != '(' && input[i] != ')' && input[i] != '"')
                    i++;

                var token = input[start..i];
                if (stack.Count > 0)
                    stack.Peek().Children.Add(new SExprNode { Atom = token });
            }
        }

        if (stack.Count != 0 || root is null)
            throw new InvalidDataException("S-表达式格式无效或括号未闭合。");

        return root;
    }

    private static SExprNode? FindFirstChild(SExprNode parent, string head)
    {
        foreach (var child in parent.Children)
        {
            if (child.IsList && string.Equals(child.Head, head, StringComparison.OrdinalIgnoreCase))
                return child;
        }
        return null;
    }

    private static IEnumerable<SExprNode> FindChildren(SExprNode parent, string head)
    {
        foreach (var child in parent.Children)
        {
            if (child.IsList && string.Equals(child.Head, head, StringComparison.OrdinalIgnoreCase))
                yield return child;
        }
    }

    private static string GetChildValue(SExprNode parent, string head)
    {
        var child = FindFirstChild(parent, head);
        if (child is null || child.Children.Count < 2)
            return "";
        return child.Children[1].Atom ?? "";
    }

    private static string ExtractKiCadField(SExprNode comp, params string[] fieldNames)
    {
        var fieldsNode = FindFirstChild(comp, "fields");
        if (fieldsNode is null)
            return "";

        foreach (var field in FindChildren(fieldsNode, "field"))
        {
            var name = GetChildValue(field, "name");
            if (!fieldNames.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)))
                continue;

            // (field (name "PartNumber") "STM32...")
            for (var idx = 1; idx < field.Children.Count; idx++)
            {
                if (field.Children[idx].Atom is { Length: > 0 } val)
                    return val;
            }
        }
        return "";
    }

    private static string GetKiCadProperty(SExprNode symbol, string propName)
    {
        foreach (var prop in FindChildren(symbol, "property"))
        {
            if (prop.Children.Count >= 3 &&
                string.Equals(prop.Children[1].Atom, propName, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Children[2].Atom ?? "";
            }
        }
        return "";
    }

    #endregion

    #region EasyEDA JSON Parser

    private static SchematicSummary ParseEasyEdaJson(string content)
    {
        using var doc = JsonDocument.Parse(content, new JsonDocumentOptions
        {
            MaxDepth = MaxJsonDepth,
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        var summary = new SchematicSummary { SourceFormat = "easyeda-json" };
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("EasyEDA JSON 根节点必须是对象。");

        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (TryGetPropertyIgnoreCase(root, "components", out var compsEl) && compsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in compsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var reference = GetJsonString(item, "ref", "reference", "designator", "name");
                if (string.IsNullOrWhiteSpace(reference) || !seenRefs.Add(reference)) continue;
                var value = GetJsonString(item, "value", "comment", "name");
                var footprint = GetJsonString(item, "footprint", "package");
                var partNumber = GetJsonString(item, "partNumber", "mpn", "lcsc", "supplierPart");
                summary.Components.Add(new SchematicComponent(reference, value, footprint, partNumber));
            }
        }

        if (TryGetPropertyIgnoreCase(root, "nets", out var netsEl) && netsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in netsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var netName = GetJsonString(item, "name", "netName");
                if (string.IsNullOrWhiteSpace(netName)) continue;

                var nodes = new List<string>();
                if (TryGetPropertyIgnoreCase(item, "nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in nodesEl.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } nodeStr)
                            nodes.Add(nodeStr);
                        else if (n.ValueKind == JsonValueKind.Object)
                        {
                            var r = GetJsonString(n, "ref", "componentRef", "part");
                            var p = GetJsonString(n, "pin", "pinNumber", "pinName");
                            if (!string.IsNullOrWhiteSpace(r))
                                nodes.Add(string.IsNullOrWhiteSpace(p) ? r : $"{r}.{p}");
                        }
                    }
                }
                summary.Nets.Add(new SchematicNet(netName, nodes));
            }
        }

        // Also support EasyEDA native "shape" array format (e.g., "LIB~..." / "N~..." / "W~...")
        if (TryGetPropertyIgnoreCase(root, "shape", out var shapeEl) && shapeEl.ValueKind == JsonValueKind.Array)
        {
            var netSet = new HashSet<string>(summary.Nets.Select(n => n.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in shapeEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String) continue;
                var raw = entry.GetString();
                if (string.IsNullOrWhiteSpace(raw)) continue;

                if (raw.StartsWith("LIB~", StringComparison.Ordinal))
                {
                    // EasyEDA LIB shape often embeds sub-shapes separated by "#@$" with "T~P~..." for prefix/value
                    var parts = raw.Split("#@$");
                    var reference = "";
                    var value = "";
                    foreach (var part in parts)
                    {
                        if (part.StartsWith("T~P~", StringComparison.Ordinal))
                        {
                            var fields = part.Split('~');
                            reference = ExtractEasyEdaTextField(fields);
                        }
                        else if (part.StartsWith("T~N~", StringComparison.Ordinal))
                        {
                            var fields = part.Split('~');
                            value = ExtractEasyEdaTextField(fields);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(reference) && seenRefs.Add(reference))
                        summary.Components.Add(new SchematicComponent(reference, value));
                }
                else if (raw.StartsWith("N~", StringComparison.Ordinal))
                {
                    var fields = raw.Split('~');
                    if (fields.Length > 5 && !string.IsNullOrWhiteSpace(fields[5]) && netSet.Add(fields[5]))
                        summary.Nets.Add(new SchematicNet(fields[5], []));
                }
            }
        }

        return summary;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string GetJsonString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
        }
        return "";
    }

    #endregion

    #region Eagle XML Parser

    private static SchematicSummary ParseEagleXml(string content)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxFileBytes,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };

        var summary = new SchematicSummary { SourceFormat = "eagle-xml" };
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partsByName = new Dictionary<string, (string Value, string Footprint, string PartNumber)>(StringComparer.OrdinalIgnoreCase);
        var netsByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var stringReader = new StringReader(content);
            using var reader = XmlReader.Create(stringReader, settings);

            string? currentPart = null;
            string? currentNet = null;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    var localName = reader.LocalName;
                    if (string.Equals(localName, "part", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = reader.GetAttribute("name") ?? "";
                        var value = reader.GetAttribute("value") ?? "";
                        var deviceset = reader.GetAttribute("deviceset") ?? "";
                        var device = reader.GetAttribute("device") ?? "";
                        var footprint = !string.IsNullOrWhiteSpace(device) ? device : reader.GetAttribute("package") ?? "";
                        var resolvedValue = !string.IsNullOrWhiteSpace(value) ? value : deviceset;

                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            partsByName[name] = (resolvedValue, footprint, "");
                            currentPart = reader.IsEmptyElement ? null : name;
                        }
                    }
                    else if (string.Equals(localName, "attribute", StringComparison.OrdinalIgnoreCase) && currentPart is not null)
                    {
                        var attrName = reader.GetAttribute("name") ?? "";
                        var attrVal = reader.GetAttribute("value") ?? "";
                        if ((string.Equals(attrName, "MPN", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(attrName, "PARTNUMBER", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(attrName, "LCSC", StringComparison.OrdinalIgnoreCase)) &&
                            !string.IsNullOrWhiteSpace(attrVal) &&
                            partsByName.TryGetValue(currentPart, out var existing))
                        {
                            partsByName[currentPart] = (existing.Value, existing.Footprint, attrVal);
                        }
                    }
                    else if (string.Equals(localName, "net", StringComparison.OrdinalIgnoreCase))
                    {
                        var netName = reader.GetAttribute("name") ?? "";
                        if (!string.IsNullOrWhiteSpace(netName))
                        {
                            if (!netsByName.ContainsKey(netName))
                                netsByName[netName] = [];
                            currentNet = reader.IsEmptyElement ? null : netName;
                        }
                    }
                    else if (string.Equals(localName, "pinref", StringComparison.OrdinalIgnoreCase) && currentNet is not null)
                    {
                        var partRef = reader.GetAttribute("part") ?? "";
                        var pin = reader.GetAttribute("pin") ?? "";
                        if (!string.IsNullOrWhiteSpace(partRef))
                        {
                            var node = string.IsNullOrWhiteSpace(pin) ? partRef : $"{partRef}.{pin}";
                            netsByName[currentNet].Add(node);
                            summary.PinConnections.Add(new SchematicPinConnection(partRef, pin, pin, currentNet));
                        }
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (string.Equals(reader.LocalName, "part", StringComparison.OrdinalIgnoreCase))
                        currentPart = null;
                    else if (string.Equals(reader.LocalName, "net", StringComparison.OrdinalIgnoreCase))
                        currentNet = null;
                }
            }
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Eagle XML 解析失败或包含不安全的 DTD 定义: {ex.Message}", ex);
        }

        foreach (var (name, info) in partsByName)
        {
            if (seenRefs.Add(name))
                summary.Components.Add(new SchematicComponent(name, info.Value, info.Footprint, info.PartNumber));
        }

        foreach (var (netName, nodes) in netsByName)
            summary.Nets.Add(new SchematicNet(netName, nodes));

        return summary;
    }

    #endregion

    #region BOM CSV Parser

    private static SchematicSummary ParseBomCsv(string content)
    {
        var summary = new SchematicSummary { SourceFormat = "bom-csv" };
        var lines = SplitCsvLines(content);
        if (lines.Count == 0)
            throw new InvalidDataException("CSV BOM 文件为空。");

        var header = ParseCsvRow(lines[0]);
        var refIdx = FindColumnIndex(header, "Reference", "Ref", "Designator", "位号");
        var valIdx = FindColumnIndex(header, "Value", "Comment", "Val", "值", "规格");
        var fpIdx = FindColumnIndex(header, "Footprint", "Package", "封装");
        var pnIdx = FindColumnIndex(header, "PartNumber", "MPN", "LCSC", "Part", "料号");

        if (refIdx < 0)
            throw new InvalidDataException("CSV BOM 缺少必需的 Reference/Designator 列。");

        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < lines.Count; i++)
        {
            var row = ParseCsvRow(lines[i]);
            if (row.Count == 0 || refIdx >= row.Count)
                continue;

            var rawRef = row[refIdx].Trim();
            if (string.IsNullOrWhiteSpace(rawRef))
                continue;

            var value = valIdx >= 0 && valIdx < row.Count ? row[valIdx].Trim() : "";
            var footprint = fpIdx >= 0 && fpIdx < row.Count ? row[fpIdx].Trim() : "";
            var partNumber = pnIdx >= 0 && pnIdx < row.Count ? row[pnIdx].Trim() : "";

            // Support comma/space-separated grouped references inside a single BOM cell (e.g., "R1, R2")
            var refs = rawRef.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var r in refs)
            {
                if (!string.IsNullOrWhiteSpace(r) && seenRefs.Add(r))
                    summary.Components.Add(new SchematicComponent(r, value, footprint, partNumber));
            }
        }

        return summary;
    }

    private static List<string> SplitCsvLines(string content)
    {
        var lines = new List<string>();
        using var reader = new StringReader(content.TrimStart('\uFEFF'));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line))
                lines.Add(line);
        }
        return lines;
    }

    private static List<string> ParseCsvRow(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        fields.Add(sb.ToString());
        return fields;
    }

    private static int FindColumnIndex(List<string> header, params string[] candidates)
    {
        for (var i = 0; i < header.Count; i++)
        {
            var col = header[i].Trim();
            if (candidates.Any(c => string.Equals(col, c, StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return -1;
    }

    #endregion

    #region Post-Parse Analysis

    private static void AnalyzeSummary(SchematicSummary summary)
    {
        var powerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var net in summary.Nets)
        {
            if (IsPowerRailName(net.Name) && powerSet.Add(net.Name))
                summary.PowerRails.Add(net.Name);

            if (net.Nodes.Count == 1 && !IsIgnoredSinglePinNet(net.Name))
                summary.PotentialIssues.Add($"单引脚悬空网络: {net.Name} ({net.Nodes[0]})");
        }
    }

    private static bool IsPowerRailName(string netName)
    {
        if (string.IsNullOrWhiteSpace(netName))
            return false;

        foreach (var kw in PowerKeywords)
        {
            if (netName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsIgnoredSinglePinNet(string netName)
    {
        if (string.IsNullOrWhiteSpace(netName))
            return true;

        if (netName.Equals("NC", StringComparison.OrdinalIgnoreCase) ||
            netName.Equals("GND", StringComparison.OrdinalIgnoreCase) ||
            netName.StartsWith("NC_", StringComparison.OrdinalIgnoreCase) ||
            netName.StartsWith("unconnected-", StringComparison.OrdinalIgnoreCase) ||
            netName.Contains("NO_CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    #endregion
}
