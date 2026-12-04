using System.Globalization;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class SchematicParser
{
    private readonly record struct SchPoint(long X, long Y);
    private static SchPoint Point(double x, double y) => new((long)Math.Round(x * 1_000_000), (long)Math.Round(y * 1_000_000));

    private static void ResolveNativeKiCad(SExprNode root, SchematicSummary summary)
    {
        var unsupported = new HashSet<string>();
        foreach (var tag in new[] { "sheet", "bus", "bus_entry", "hierarchical_label" })
            if (FindFirstChild(root, tag) is not null) unsupported.Add(tag);
        var points = new Dictionary<SchPoint, int>();
        var parents = new List<int>();
        int Add(SchPoint point)
        {
            if (points.TryGetValue(point, out var existing)) return existing;
            var id = parents.Count; points.Add(point, id); parents.Add(id); return id;
        }
        int Root(int id) { while (parents[id] != id) { parents[id] = parents[parents[id]]; id = parents[id]; } return id; }
        void Join(int a, int b) { parents[Root(b)] = Root(a); }
        var wires = new List<(SchPoint A, SchPoint B)>();
        foreach (var wire in FindChildren(root, "wire"))
        {
            var pts = FindFirstChild(wire, "pts");
            var xy = pts is null ? [] : FindChildren(pts, "xy").ToArray();
            if (xy.Length != 2 || !TryParseXy(xy[0], out var ax, out var ay) || !TryParseXy(xy[1], out var bx, out var by))
            { unsupported.Add("无效线段"); continue; }
            var a = Point(ax, ay); var b = Point(bx, by);
            wires.Add((a, b)); Join(Add(a), Add(b));
        }
        var labels = new List<(string Name, int Point)>();
        foreach (var tag in new[] { "label", "global_label" })
            foreach (var label in FindChildren(root, tag))
            {
                var at = FindFirstChild(label, "at");
                if (at is not null && TryParseXy(at, out var x, out var y) && label.Children.Count > 1)
                    labels.Add((label.Children[1].Atom ?? "", Add(Point(x, y))));
            }
        foreach (var junction in FindChildren(root, "junction"))
        {
            var at = FindFirstChild(junction, "at");
            if (at is not null && TryParseXy(at, out var x, out var y)) Add(Point(x, y));
        }
        var libraries = FindFirstChild(root, "lib_symbols");
        var pins = new List<(string Ref, string Number, string Name, int Point)>();
        foreach (var symbol in FindChildren(root, "symbol"))
        {
            var reference = GetKiCadProperty(symbol, "Reference");
            var libraryId = GetChildValue(symbol, "lib_id");
            if (reference.StartsWith('#')) { unsupported.Add("电源符号或隐式电源脚"); continue; }
            var at = FindFirstChild(symbol, "at");
            if (string.IsNullOrWhiteSpace(reference) || at is null || !TryParseXy(at, out var sx, out var sy)) { unsupported.Add("无坐标器件"); continue; }
            var rotation = at.Children.Count > 3 && double.TryParse(at.Children[3].Atom, NumberStyles.Float, CultureInfo.InvariantCulture, out var angle) ? angle : 0;
            if (rotation % 90 != 0) { unsupported.Add("非直角旋转"); continue; }
            var unit = int.TryParse(GetChildValue(symbol, "unit"), out var u) ? u : 1;
            if (GetChildValue(symbol, "convert") is not ("" or "1") || GetChildValue(symbol, "body_style") is not ("" or "1")) unsupported.Add("替代符号样式");
            var library = libraries is null ? null : FindChildren(libraries, "symbol").FirstOrDefault(l => l.Children.Count > 1 && l.Children[1].Atom == libraryId);
            if (library is null || FindFirstChild(library, "extends") is not null) { unsupported.Add("缺失或继承符号库"); continue; }
            var symbolPins = new List<SExprNode>(FindChildren(library, "pin"));
            foreach (var part in FindChildren(library, "symbol"))
            {
                var name = part.Children.Count > 1 ? part.Children[1].Atom ?? "" : "";
                var pieces = name.Split('_');
                if (pieces.Length >= 3 && int.TryParse(pieces[^2], out var partUnit) && (partUnit == 0 || partUnit == unit)
                    && pieces[^1] is "0" or "1") symbolPins.AddRange(FindChildren(part, "pin"));
            }
            if (symbolPins.Count == 0) unsupported.Add("缺失引脚定义");
            var mirror = GetChildValue(symbol, "mirror");
            foreach (var pin in symbolPins)
            {
                var pinAt = FindFirstChild(pin, "at");
                var number = GetChildValue(pin, "number");
                if (pinAt is null || !TryParseXy(pinAt, out var x, out var y) || string.IsNullOrWhiteSpace(number)) { unsupported.Add("无效引脚"); continue; }
                if (pin.Children.Any(c => c.Atom == "hide" || c.Head == "hide")) unsupported.Add("隐藏引脚");
                if (mirror == "x") y = -y; else if (mirror == "y") x = -x; else if (mirror.Length != 0) unsupported.Add("未知镜像");
                var radians = rotation * Math.PI / 180;
                var absolute = Point(sx + x * Math.Cos(radians) - y * Math.Sin(radians), sy - x * Math.Sin(radians) - y * Math.Cos(radians));
                pins.Add((reference, number, GetChildValue(pin, "name"), Add(absolute)));
            }
        }
        if (points.Count > 20000 || wires.Count > 10000 || (long)points.Count * wires.Count > 20_000_000) throw new InvalidDataException("原生原理图过大，请导出网表后导入。");
        // Endpoints, explicit junctions, labels and pins split wires. A geometric crossing alone does not.
        foreach (var (a, b) in wires)
            foreach (var (point, id) in points)
            {
                var cross = (decimal)(point.X - a.X) * (b.Y - a.Y) - (decimal)(point.Y - a.Y) * (b.X - a.X);
                if (cross == 0 && point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X)
                    && point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y)) Join(points[a], id);
            }
        foreach (var group in labels.GroupBy(l => l.Name, StringComparer.Ordinal))
            foreach (var label in group.Skip(1)) Join(group.First().Point, label.Point);
        var netNames = labels.GroupBy(l => Root(l.Point)).ToDictionary(g => g.Key, g => g.Select(l => l.Name).Distinct().ToArray());
        if (netNames.Values.Any(n => n.Length != 1)) unsupported.Add("同一网络存在冲突标签");
        foreach (var group in pins.GroupBy(p => Root(p.Point)))
        {
            // An isolated pin has no claimed connection.
            if (group.Count() == 1 && !netNames.ContainsKey(group.Key) && !wires.Any(w => Root(points[w.A]) == group.Key)) continue;
            var name = netNames.TryGetValue(group.Key, out var names) ? names[0] : $"Net-({group.First().Ref}-Pad{group.First().Number})";
            var connections = group.Distinct().Select(p => new SchematicPinConnection(p.Ref, p.Number, p.Name, name)).ToArray();
            summary.PinConnections.AddRange(connections);
            summary.Nets.Add(new SchematicNet(name, connections.Select(p => $"{p.ComponentRef}.{p.PinNumber}").ToList()));
        }
        foreach (var label in labels.Select(l => l.Name).Distinct())
            if (summary.Nets.All(n => n.Name != label)) summary.Nets.Add(new SchematicNet(label, []));
        summary.ConnectivityReliable = unsupported.Count == 0 && summary.PinConnections.Count > 0;
        summary.ConnectivityNote = summary.ConnectivityReliable
            ? "原生 KiCad 单页：库引脚坐标、直角旋转/镜像、连续线段、显式交点与同名标签已解析。"
            : "原生 KiCad 连接不完整：" + (unsupported.Count == 0 ? "未找到可证明的引脚连接" : string.Join("、", unsupported)) + "。请导出网表。";
    }
}
