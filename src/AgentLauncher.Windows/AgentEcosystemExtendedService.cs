using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record AgentPluginItem(
    string Client,
    string Kind,
    string Name,
    string VersionOrSource,
    string Scope,
    bool Enabled,
    string Location);

public sealed record AgentPromptFileItem(
    string Client,
    string Name,
    string FilePath,
    long SizeBytes,
    string Preview);

/// <summary>
/// Unified manager for OMP (~/.omp), Pi (~/.pi), Claude (~/.claude), and Codex (~/.codex)
/// Plugins, Extensions, Prompts, Skills, and Pi MCP (mcp.json) sync/import.
/// </summary>
public static class AgentEcosystemExtendedService
{
    private static string DefaultHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string OmpAgentDir(string? home = null) => Path.Combine(home ?? DefaultHome, ".omp", "agent");
    public static string OmpPluginsDir(string? home = null) => Path.Combine(home ?? DefaultHome, ".omp", "plugins");
    public static string PiAgentDir(string? home = null) => Path.Combine(home ?? DefaultHome, ".pi", "agent");

    /// <summary>
    /// Scans skills across Claude, Codex, OMP (~/.omp/agent/skills), and Pi (~/.pi/agent/skills).
    /// </summary>
    public static IReadOnlyList<HubSkillSummary> ListAllSkills(string? claudeDir, string? codexHome, string? userHome = null)
    {
        var results = new List<HubSkillSummary>(ApiHubEcosystemManager.ListSkills(claudeDir, codexHome));
        var home = userHome ?? DefaultHome;
        ScanAgentSkills(Path.Combine(home, ".omp", "agent", "skills"), "omp", results);
        ScanAgentSkills(Path.Combine(home, ".pi", "agent", "skills"), "pi", results);
        return results
            .OrderBy(s => s.Client, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ScanAgentSkills(string skillsRoot, string clientName, List<HubSkillSummary> results)
    {
        if (!Directory.Exists(skillsRoot)) return;
        foreach (var entry in Directory.EnumerateDirectories(skillsRoot))
        {
            var info = new DirectoryInfo(entry);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (info.Name is "." or ".." || info.Name.StartsWith('.')) continue;
            try
            {
                long bytes = 0;
                var fileCount = 0;
                foreach (var file in Directory.EnumerateFiles(info.FullName, "*", SearchOption.AllDirectories))
                {
                    if (++fileCount > 1000) break;
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    bytes += fi.Length;
                }
                var hasMd = File.Exists(Path.Combine(info.FullName, "SKILL.md"));
                results.Add(new HubSkillSummary(info.Name, clientName, info.FullName, hasMd, bytes));
            }
            catch { }
        }
    }

    /// <summary>
    /// Lists all plugins and extensions across Claude, OMP, and Pi.
    /// </summary>
    public static IReadOnlyList<AgentPluginItem> ListPluginsAndExtensions(string? claudeDir = null, string? userHome = null)
    {
        var home = userHome ?? DefaultHome;
        var effectiveClaudeDir = string.IsNullOrWhiteSpace(claudeDir) ? Path.Combine(home, ".claude") : claudeDir;
        var items = new List<AgentPluginItem>();

        // 1. Claude installed_plugins.json
        ReadInstalledPluginsJson(Path.Combine(effectiveClaudeDir, "plugins", "installed_plugins.json"), "claude", items);

        // 2. OMP installed_plugins.json & package.json & extensions/ & hooks/
        var ompPluginsDir = OmpPluginsDir(home);
        ReadInstalledPluginsJson(Path.Combine(ompPluginsDir, "installed_plugins.json"), "omp", items);
        ReadOmpPackageJson(Path.Combine(ompPluginsDir, "package.json"), items);
        ScanExtensionFiles(Path.Combine(OmpAgentDir(home), "extensions"), "omp", "extension", items);
        ScanExtensionFiles(Path.Combine(OmpAgentDir(home), "hooks"), "omp", "hook", items);

        // 3. Pi settings.json packages[] & extensions/
        ReadPiPackages(Path.Combine(PiAgentDir(home), "settings.json"), items);
        ScanExtensionFiles(Path.Combine(PiAgentDir(home), "extensions"), "pi", "extension", items);

        return items
            .OrderBy(p => p.Client, StringComparer.Ordinal)
            .ThenBy(p => p.Kind, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ReadInstalledPluginsJson(string path, string client, List<AgentPluginItem> items)
    {
        if (!File.Exists(path)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (node?["plugins"] is not JsonObject plugins) return;
            foreach (var kv in plugins)
            {
                if (kv.Value is not JsonArray arr || arr.Count == 0) continue;
                var first = arr[0] as JsonObject;
                var version = first?["version"]?.ToString() ?? "unknown";
                var scope = first?["scope"]?.ToString() ?? "user";
                var installPath = first?["installPath"]?.ToString() ?? path;
                items.Add(new AgentPluginItem(client, "plugin", kv.Key, version, scope, true, installPath));
            }
        }
        catch { }
    }

    private static void ReadOmpPackageJson(string path, List<AgentPluginItem> items)
    {
        if (!File.Exists(path)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (node?["dependencies"] is not JsonObject deps) return;
            foreach (var kv in deps)
            {
                items.Add(new AgentPluginItem("omp", "npm-plugin", kv.Key, kv.Value?.ToString() ?? "*", "user", true, path));
            }
        }
        catch { }
    }

    private static void ReadPiPackages(string settingsPath, List<AgentPluginItem> items)
    {
        if (!File.Exists(settingsPath)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(settingsPath, Encoding.UTF8)) as JsonObject;
            if (node?["packages"] is not JsonArray pkgs) return;
            var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (node["extensionChangelogVersions"] is JsonObject verObj)
            {
                foreach (var kv in verObj)
                {
                    if (kv.Key.Contains("\"source\":\"", StringComparison.Ordinal))
                    {
                        var start = kv.Key.IndexOf("\"source\":\"", StringComparison.Ordinal) + 10;
                        var end = kv.Key.IndexOf('"', start);
                        if (end > start) versions[kv.Key[start..end]] = kv.Value?.ToString() ?? "";
                    }
                }
            }
            foreach (var pkg in pkgs)
            {
                var raw = pkg?.ToString()?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                var ver = versions.TryGetValue(raw, out var v) && !string.IsNullOrEmpty(v) ? v : "installed";
                items.Add(new AgentPluginItem("pi", "package", raw, ver, "user", true, settingsPath));
            }
        }
        catch { }
    }

    private static void ScanExtensionFiles(string dir, string client, string kind, List<AgentPluginItem> items)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (name.Contains(".bak", StringComparison.OrdinalIgnoreCase)) continue;
            var enabled = !name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var ext = Path.GetExtension(enabled ? name : name[..^".disabled".Length]);
            if (ext is not (".js" or ".ts" or ".mjs")) continue;
            items.Add(new AgentPluginItem(client, kind, name, ext.TrimStart('.'), "local", enabled, file));
        }
    }

    /// <summary>
    /// Toggles a local extension/hook file by renaming between *.js/*.ts and *.js.disabled/*.ts.disabled.
    /// </summary>
    public static AgentPluginItem ToggleLocalExtension(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("未找到指定的扩展文件。", filePath);

        var dir = Path.GetDirectoryName(filePath)!;
        var name = Path.GetFileName(filePath);
        string targetPath;
        bool nowEnabled;
        if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
        {
            targetPath = Path.Combine(dir, name[..^".disabled".Length]);
            nowEnabled = true;
        }
        else
        {
            targetPath = filePath + ".disabled";
            nowEnabled = false;
        }
        File.Move(filePath, targetPath, overwrite: false);
        var client = filePath.Contains(".omp", StringComparison.OrdinalIgnoreCase) ? "omp" : "pi";
        return new AgentPluginItem(client, "extension", Path.GetFileName(targetPath), Path.GetExtension(targetPath).TrimStart('.'), "local", nowEnabled, targetPath);
    }

    /// <summary>
    /// Adds or removes a Pi package entry in ~/.pi/agent/settings.json packages[].
    /// </summary>
    public static void UpsertPiPackage(string settingsPath, string packageSpec, bool remove = false)
    {
        if (string.IsNullOrWhiteSpace(packageSpec))
            throw new InvalidDataException("Pi 包名不能为空（例如 npm:pi-web-access）。");
        var spec = packageSpec.Trim();
        JsonObject root;
        if (File.Exists(settingsPath))
        {
            root = JsonNode.Parse(File.ReadAllText(settingsPath, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            root = new JsonObject();
        }

        var pkgs = root["packages"] as JsonArray ?? new JsonArray();
        var list = pkgs.Select(p => p?.ToString() ?? "").Where(s => s.Length > 0).ToList();
        if (remove)
            list.RemoveAll(s => string.Equals(s, spec, StringComparison.OrdinalIgnoreCase));
        else if (!list.Any(s => string.Equals(s, spec, StringComparison.OrdinalIgnoreCase)))
            list.Add(spec);

        var nextArr = new JsonArray();
        foreach (var item in list) nextArr.Add(item);
        root["packages"] = nextArr;

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
        File.WriteAllText(settingsPath, json + Environment.NewLine, new UTF8Encoding(false));
    }

    /// <summary>
    /// Lists custom prompt / slash-command markdown files across Claude (~/.claude/commands), OMP (~/.omp/agent/prompts), and Pi (~/.pi/agent/prompts).
    /// </summary>
    public static IReadOnlyList<AgentPromptFileItem> ListPromptFiles(string? claudeDir = null, string? userHome = null)
    {
        var home = userHome ?? DefaultHome;
        var effectiveClaudeDir = string.IsNullOrWhiteSpace(claudeDir) ? Path.Combine(home, ".claude") : claudeDir;
        var list = new List<AgentPromptFileItem>();

        ScanPromptsDir(Path.Combine(effectiveClaudeDir, "commands"), "claude", list);
        ScanPromptsDir(Path.Combine(OmpAgentDir(home), "prompts"), "omp", list);
        ScanPromptsDir(Path.Combine(PiAgentDir(home), "prompts"), "pi", list);
        return list.OrderBy(p => p.Client, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ScanPromptsDir(string dir, string client, List<AgentPromptFileItem> list)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
        {
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length > 256 * 1024) continue;
                var text = File.ReadAllText(file, Encoding.UTF8).Replace("\r", "").Replace("\n", " ").Trim();
                var preview = text.Length > 80 ? text[..80] + "…" : text;
                var rel = Path.GetRelativePath(dir, file);
                list.Add(new AgentPromptFileItem(client, rel, file, fi.Length, preview));
            }
            catch { }
        }
    }

    public static void SavePromptFile(string client, string fileName, string markdownContent, string? claudeDir = null, string? userHome = null)
    {
        var home = userHome ?? DefaultHome;
        var safeName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(safeName) || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("提示词文件名无效。");
        if (!safeName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            safeName += ".md";

        var dir = client.ToLowerInvariant() switch
        {
            "omp" => Path.Combine(OmpAgentDir(home), "prompts"),
            "pi" => Path.Combine(PiAgentDir(home), "prompts"),
            _ => Path.Combine(string.IsNullOrWhiteSpace(claudeDir) ? Path.Combine(home, ".claude") : claudeDir, "commands")
        };
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, safeName), markdownContent, new UTF8Encoding(false));
    }

    /// <summary>
    /// Reads MCP servers from Pi's ~/.pi/agent/mcp.json into HubMcpServer objects for import.
    /// </summary>
    public static IReadOnlyList<HubMcpServer> ImportPiMcpServers(string piMcpJsonPath)
    {
        if (!File.Exists(piMcpJsonPath)) return [];
        var root = JsonNode.Parse(File.ReadAllText(piMcpJsonPath, Encoding.UTF8)) as JsonObject;
        if (root?["mcpServers"] is not JsonObject servers) return [];
        var result = new List<HubMcpServer>();
        foreach (var kv in servers)
        {
            if (kv.Value is not JsonObject obj) continue;
            var url = obj["url"]?.ToString()?.Trim() ?? "";
            var command = obj["command"]?.ToString()?.Trim() ?? "";
            var transport = !string.IsNullOrEmpty(url)
                ? (string.Equals(obj["type"]?.ToString(), "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http")
                : "stdio";
            var args = obj["args"] is JsonArray arr
                ? arr.Select(a => a?.ToString() ?? "").Where(s => s.Length > 0).ToList()
                : [];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (obj["env"] is JsonObject envObj)
            {
                foreach (var e in envObj)
                {
                    if (e.Value is not null) env[e.Key] = e.Value.ToString();
                }
            }
            var item = new HubMcpServer
            {
                Name = kv.Key,
                Transport = transport,
                Command = transport == "stdio" ? command : "",
                Arguments = args,
                Url = transport == "stdio" ? "" : url,
                Environment = env,
                Enabled = true,
                SyncClaude = true,
                SyncCodex = true,
                SyncPi = true
            };
            try { item.Validate(); result.Add(item); }
            catch { }
        }
        return result;
    }

    /// <summary>
    /// Writes enabled SyncPi MCP servers into ~/.pi/agent/mcp.json (preserving a .bak backup).
    /// </summary>
    public static int ExportToPiMcpJson(string piMcpJsonPath, IEnumerable<HubMcpServer> servers)
    {
        var list = servers.Where(s => s.Enabled && s.SyncPi).ToList();
        JsonObject root;
        if (File.Exists(piMcpJsonPath))
        {
            File.Copy(piMcpJsonPath, piMcpJsonPath + ".bak-agentlauncher", overwrite: true);
            root = JsonNode.Parse(File.ReadAllText(piMcpJsonPath, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(piMcpJsonPath)!);
            root = new JsonObject();
        }

        var mcpObj = new JsonObject();
        foreach (var s in list)
        {
            s.Validate();
            var entry = new JsonObject();
            if (s.Transport == "stdio")
            {
                entry["command"] = s.Command;
                var arr = new JsonArray();
                foreach (var arg in s.Arguments) arr.Add(arg);
                entry["args"] = arr;
            }
            else
            {
                entry["type"] = s.Transport;
                entry["url"] = s.Url;
            }
            if (s.Environment.Count > 0)
            {
                var envObj = new JsonObject();
                foreach (var kv in s.Environment) envObj[kv.Key] = kv.Value;
                entry["env"] = envObj;
            }
            mcpObj[s.Name] = entry;
        }
        root["mcpServers"] = mcpObj;
        File.WriteAllText(piMcpJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }) + Environment.NewLine, new UTF8Encoding(false));
        return list.Count;
    }

    /// <summary>
    /// Reads OMP modelRoles from ~/.omp/agent/config.yml as role -> provider/model pairs.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadOmpModelRoles(string? userHome = null)
    {
        var configPath = Path.Combine(OmpAgentDir(userHome), "config.yml");
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath)) return roles;
        var inRoles = false;
        foreach (var raw in File.ReadAllLines(configPath, Encoding.UTF8))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (!raw.StartsWith(' ') && !raw.StartsWith('\t'))
            {
                inRoles = trimmed.StartsWith("modelRoles:", StringComparison.Ordinal);
                continue;
            }
            if (inRoles)
            {
                var colon = trimmed.IndexOf(':');
                if (colon > 0)
                    roles[trimmed[..colon].Trim()] = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
            }
        }
        return roles;
    }

    /// <summary>
    /// Updates a single role under modelRoles in ~/.omp/agent/config.yml (preserving other lines & creating a backup).
    /// </summary>
    public static void UpdateOmpModelRole(string role, string modelTarget, string? userHome = null)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(modelTarget))
            throw new InvalidDataException("OMP 角色名与目标模型不能为空。");
        var configPath = Path.Combine(OmpAgentDir(userHome), "config.yml");
        if (!File.Exists(configPath))
            throw new FileNotFoundException("未找到 OMP config.yml。", configPath);

        File.Copy(configPath, configPath + ".bak-agentlauncher", overwrite: true);
        var lines = File.ReadAllLines(configPath, Encoding.UTF8).ToList();
        var rolesHeaderIdx = lines.FindIndex(l => l.TrimStart().StartsWith("modelRoles:", StringComparison.Ordinal) && !l.StartsWith(' '));
        if (rolesHeaderIdx < 0)
        {
            lines.Insert(0, "modelRoles:");
            lines.Insert(1, $"  {role.Trim()}: {modelTarget.Trim()}");
        }
        else
        {
            var replaced = false;
            var insertAt = rolesHeaderIdx + 1;
            for (var i = rolesHeaderIdx + 1; i < lines.Count; i++)
            {
                var raw = lines[i];
                var trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                if (!raw.StartsWith(' ') && !raw.StartsWith('\t')) break;
                insertAt = i + 1;
                var colon = trimmed.IndexOf(':');
                if (colon > 0 && string.Equals(trimmed[..colon].Trim(), role.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = $"  {role.Trim()}: {modelTarget.Trim()}";
                    replaced = true;
                    break;
                }
            }
            if (!replaced) lines.Insert(insertAt, $"  {role.Trim()}: {modelTarget.Trim()}");
        }
        File.WriteAllLines(configPath, lines, new UTF8Encoding(false));
    }
}
