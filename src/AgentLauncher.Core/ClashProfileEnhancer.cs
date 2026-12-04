using System.Text.RegularExpressions;

namespace AgentLauncher.Core;

public sealed record ClashEnhancementBundle
{
    public string GlobalMerge { get; init; } = "";
    public string ProfileMerge { get; init; } = "";
    public string Rules { get; init; } = "";
    public string Proxies { get; init; } = "";
    public string Groups { get; init; } = "";
    public string GlobalScript { get; init; } = "";
    public string ProfileScript { get; init; } = "";
}

public static class ClashProfileEnhancer
{
    public static bool IsIdentityScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return true;
        var withoutComments = Regex.Replace(Regex.Replace(script, @"/\*[\s\S]*?\*/", ""), @"(?m)//[^\r\n]*", "");
        var text = Regex.Replace(withoutComments, @"\s", "");
        return Regex.IsMatch(text, @"^functionmain\(([A-Za-z_$][A-Za-z0-9_$]*)(?:,[A-Za-z_$][A-Za-z0-9_$]*)?\)\{return\1;?\}$");
    }
    public static string Apply(string source, ClashEnhancementBundle bundle)
    {
        if (!IsIdentityScript(bundle.GlobalScript) || !IsIdentityScript(bundle.ProfileScript)) throw new InvalidDataException("该配置包含非 identity 的 Verge JavaScript，尚未加载。请先从 Verge 导出增强后的完整配置。");
        var root = ClashYamlDocument.Parse(source); var map = root.Map ?? throw new InvalidDataException("Mihomo 配置必须是映射。");
        ApplySequence(map, "rules", bundle.Rules); ApplySequence(map, "proxies", bundle.Proxies); ApplySequence(map, "proxy-groups", bundle.Groups);
        Merge(map, bundle.GlobalMerge); Merge(map, bundle.ProfileMerge);
        return ClashYamlDocument.Write(root);
    }
    public static bool RoutingSectionsEqual(string first, string second)
        => DifferentRoutingSections(first, second).Count == 0;
    public static IReadOnlyList<string> DifferentRoutingSections(string first, string second)
    {
        var a = ClashYamlDocument.Parse(first).Map ?? throw new InvalidDataException("配置必须是映射。");
        var b = ClashYamlDocument.Parse(second).Map ?? throw new InvalidDataException("配置必须是映射。");
        return new[] { "proxies", "proxy-groups", "rules", "proxy-providers", "rule-providers" }.Where(key =>
            !(!a.ContainsKey(key) && !b.ContainsKey(key) || a.TryGetValue(key, out var left) && b.TryGetValue(key, out var right) && Equal(left, right))).ToArray();
    }
    private static bool Equal(ClashYamlValue a, ClashYamlValue b)
    {
        if (a.Map is { } am) return b.Map is { } bm && am.Count == bm.Count && am.All(pair => bm.TryGetValue(pair.Key, out var value) && Equal(pair.Value, value));
        if (a.Sequence is { } al) return b.Sequence is { } bl && al.Count == bl.Count && al.Zip(bl).All(pair => Equal(pair.First, pair.Second));
        return b.Map is null && b.Sequence is null && a.Text == b.Text;
    }
    private static void Merge(Dictionary<string, ClashYamlValue> target, string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return;
        var overlay = ClashYamlDocument.Parse(yaml).Map ?? throw new InvalidDataException("Verge merge 附件必须是映射。");
        foreach (var pair in overlay)
        {
            var key = pair.Key.ToLowerInvariant();
            if (key == "dns" && target.TryGetValue(key, out var dns) && dns.Map is { } dnsMap && pair.Value.Map is { } fields)
                foreach (var field in fields) dnsMap[field.Key] = field.Value.Copy();
            else if (key != "hosts" && target.TryGetValue(key, out var old)) target[key] = DeepMerge(old, pair.Value);
            else target[key] = pair.Value.Copy();
        }
    }
    private static ClashYamlValue DeepMerge(ClashYamlValue old, ClashYamlValue addition)
    {
        if (old.Map is not { } existing || addition.Map is not { } incoming) return addition.Copy();
        foreach (var pair in incoming) existing[pair.Key] = existing.TryGetValue(pair.Key, out var value) ? DeepMerge(value, pair.Value) : pair.Value.Copy();
        return old;
    }
    private static void ApplySequence(Dictionary<string, ClashYamlValue> root, string field, string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return;
        var patch = ClashYamlDocument.Parse(yaml).Map ?? throw new InvalidDataException("Verge 列表附件必须是映射。");
        List<ClashYamlValue> Items(string key) => !patch.TryGetValue(key, out var value) || value.Scalar == "null" && value.Map is null && value.Sequence is null ? []
            : value.Sequence ?? throw new InvalidDataException("Verge 附件的 prepend/append/delete 必须为列表。");
        var before = Items("prepend"); var after = Items("append"); var deleted = Items("delete").Select(v => v.Text).ToHashSet(StringComparer.Ordinal);
        if (before.Count == 0 && after.Count == 0 && deleted.Count == 0) return;
        var existing = root.TryGetValue(field, out var source) ? source.Sequence ?? throw new InvalidDataException("被增强的字段必须是列表。") : [];
        static string Name(ClashYamlValue item) => item.Map is { } map ? map.GetValueOrDefault("name")?.Text ?? "" : item.Text;
        root[field] = new() { Sequence = before.Concat(existing.Where(item => !deleted.Contains(Name(item)))).Concat(after).Select(v => v.Copy()).ToList() };
        if (field != "proxies" || !root.TryGetValue("proxy-groups", out var groups) || groups.Sequence is null) return;
        var added = before.Concat(after).Select(Name).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray(); var applied = false;
        foreach (var group in groups.Sequence)
        {
            if (group.Map is not { } mapping) continue;
            var members = mapping.GetValueOrDefault("proxies")?.Sequence;
            if (members is not null) members.RemoveAll(item => deleted.Contains(item.Text));
            if (!applied && added.Length > 0 && mapping.GetValueOrDefault("type")?.Text.ToLowerInvariant() is "select" or "selector")
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                mapping["proxies"] = new() { Sequence = added.Select(ClashYamlValue.String).Concat(members ?? []).Where(item => seen.Add(item.Text)).ToList() }; applied = true;
            }
        }
    }
}
