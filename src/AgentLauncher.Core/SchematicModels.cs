using System.Text;

namespace AgentLauncher.Core;

public sealed record SchematicComponent(
    string Reference,
    string Value,
    string Footprint = "",
    string PartNumber = "");

public sealed record SchematicPinConnection(
    string ComponentRef,
    string PinNumber,
    string PinName = "",
    string NetName = "");

public sealed class SchematicNet
{
    public string Name { get; set; } = "";
    public List<string> Nodes { get; set; } = [];

    public SchematicNet()
    {
    }

    public SchematicNet(string name, List<string> nodes)
    {
        Name = name;
        Nodes = nodes;
    }
}

public sealed class SchematicSummary
{
    public string SourceFormat { get; set; } = "";
    public bool ConnectivityReliable { get; set; }
    public string ConnectivityNote { get; set; } = "尚未证明引脚连接；仅供器件清单参考。";
    public List<SchematicComponent> Components { get; set; } = [];
    public List<SchematicNet> Nets { get; set; } = [];
    public List<SchematicPinConnection> PinConnections { get; set; } = [];
    public List<string> PowerRails { get; set; } = [];
    public List<string> PotentialIssues { get; set; } = [];

    public void RequireReliableConnectivity()
    {
        if (!ConnectivityReliable || PinConnections.Count == 0)
            throw new InvalidDataException("不能将这份结果用作硬件引脚依据。" + ConnectivityNote + " 请从 KiCad 导出 S-expression 网表（.net）后重新导入。");
    }

    public string ToKiCadNetlist()
    {
        RequireReliableConnectivity();
        static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        var builder = new StringBuilder("(export (version \"E\")\n (components\n");
        foreach (var c in Components) builder.AppendLine($"  (comp (ref {Quote(c.Reference)}) (value {Quote(c.Value)}) (footprint {Quote(c.Footprint)}))");
        builder.AppendLine(" )\n (nets");
        var code = 0;
        foreach (var group in PinConnections.GroupBy(p => p.NetName))
        {
            builder.AppendLine($"  (net (code {++code}) (name {Quote(group.Key)})");
            foreach (var p in group) builder.AppendLine($"   (node (ref {Quote(p.ComponentRef)}) (pin {Quote(p.PinNumber)}) (pinfunction {Quote(p.PinName)}))");
            builder.AppendLine("  )");
        }
        return builder.AppendLine(" ))").ToString();
    }

    public string ToHardwarePinoutMarkdown()
    {
        const int maxComponents = 200;
        const int maxNets = 200;

        var sb = new StringBuilder();
        var formatLabel = string.IsNullOrWhiteSpace(SourceFormat) ? "unknown" : SourceFormat;
        sb.AppendLine($"# 硬件原理图摘要 ({formatLabel})");
        sb.AppendLine($"器件: {Components.Count} | 网络: {Nets.Count} | 电源轨: {PowerRails.Count}");
        sb.AppendLine($"连接依据：{ConnectivityNote}");
        if (!ConnectivityReliable) sb.AppendLine("警告：连接未完整证明。不可据此接线、分配引脚或注入项目硬件规则。");

        if (PowerRails.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 电源轨");
            sb.AppendLine(string.Join(", ", PowerRails));
        }

        if (Components.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 器件列表");
            var count = Math.Min(Components.Count, maxComponents);
            for (var i = 0; i < count; i++)
            {
                var c = Components[i];
                sb.Append("- ").Append(c.Reference).Append(": ").Append(string.IsNullOrWhiteSpace(c.Value) ? "(未标注)" : c.Value);
                if (!string.IsNullOrWhiteSpace(c.Footprint))
                    sb.Append(" [").Append(c.Footprint).Append(']');
                if (!string.IsNullOrWhiteSpace(c.PartNumber))
                    sb.Append(" (").Append(c.PartNumber).Append(')');
                sb.AppendLine();
            }

            if (Components.Count > maxComponents)
                sb.AppendLine($"- ... 其余 {Components.Count - maxComponents} 个器件已省略");
        }

        if (Nets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 网络连接");
            var count = Math.Min(Nets.Count, maxNets);
            for (var i = 0; i < count; i++)
            {
                var net = Nets[i];
                var nodesText = net.Nodes.Count > 0 ? string.Join(", ", net.Nodes) : "(无节点)";
                sb.Append("- ").Append(net.Name).Append(": ").AppendLine(nodesText);
            }

            if (Nets.Count > maxNets)
                sb.AppendLine($"- ... 其余 {Nets.Count - maxNets} 个网络已省略");
        }

        if (PotentialIssues.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 潜在问题");
            foreach (var issue in PotentialIssues)
                sb.Append("- ").AppendLine(issue);
        }

        return sb.ToString().TrimEnd();
    }
}
