using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using Microsoft.Win32;

namespace AgentLauncher.Windows;

public static class ClashControllerService
{
    private const string StoreFileName = "clash-state.json";
    private const string InternetSettingsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;
    private const string DefaultProxyOverride = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentLauncher/1.0 clash-verge-compat");
        return client;
    }

    public static ClashStoreState LoadState(string? dataDir = null)
    {
        var path = GetStorePath(dataDir);
        var state = Store.Read<ClashStoreState>(path) ?? new ClashStoreState();
        state.Profiles ??= [];
        if (state.MixedPort is < 1 or > 65535) state.MixedPort = 7890;
        if (state.ControllerPort is < 1 or > 65535) state.ControllerPort = 9090;
        if (string.IsNullOrWhiteSpace(state.Mode)) state.Mode = "rule";
        return state;
    }

    public static void SaveState(ClashStoreState state, string? dataDir = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Profiles ??= [];
        if (state.Profiles.Any(p => !string.IsNullOrEmpty(p.SubscriptionUrl) || !string.IsNullOrEmpty(p.LocalConfigPath)))
            throw new InvalidDataException("存在旧版明文订阅，请先使用「迁移旧明文配置」再保存。");
        foreach (var profile in state.Profiles)
        {
            if (profile.EncryptedConfig.Length > 0) _ = ClashProfileSecrets.Unprotect(profile.EncryptedConfig);
            if (profile.EncryptedSubscriptionUrl.Length > 0) _ = ClashProfileSecrets.Unprotect(profile.EncryptedSubscriptionUrl);
            if (profile.EncryptedEnhancements.Length > 0) _ = ClashProfileSecrets.Unprotect(profile.EncryptedEnhancements);
            if (profile.UpdateIntervalMinutes is < 5 or > 10080) throw new InvalidDataException("订阅更新间隔须为 5–10080 分钟。");
        }
        var path = GetStorePath(dataDir);
        if (JsonSerializer.SerializeToUtf8Bytes(state, Store.Json).Length > 8 * 1024 * 1024) throw new InvalidDataException("代理配置总量超过 8 MiB，请减少配置数量。");
        _ = Store.Read<ClashStoreState>(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Store.Save(path, state);
    }

    public static (bool Enabled, string ProxyServer, string ProxyOverride) GetSystemProxyStatus()
    {
        if (!OperatingSystem.IsWindows())
            return (false, "", "");

        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
        if (key is null)
            return (false, "", "");

        var enabled = key.GetValue("ProxyEnable") is int val && val != 0;
        var server = key.GetValue("ProxyServer")?.ToString() ?? "";
        var proxyOverride = key.GetValue("ProxyOverride")?.ToString() ?? "";
        return (enabled, server, proxyOverride);
    }

    public static SystemProxySnapshot ReadSystemProxySnapshot()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
        object? Read(string name, RegistryValueKind kind)
        {
            if (key is null || !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
            if (key.GetValueKind(name) != kind) throw new IOException($"系统代理字段 {name} 类型异常，未修改设置。");
            return key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        return new((int?)Read("ProxyEnable", RegistryValueKind.DWord), (string?)Read("ProxyServer", RegistryValueKind.String),
            (string?)Read("ProxyOverride", RegistryValueKind.String), (string?)Read("AutoConfigURL", RegistryValueKind.String),
            (int?)Read("AutoDetect", RegistryValueKind.DWord));
    }

    internal static void WriteSystemProxySnapshot(SystemProxySnapshot snapshot)
    {
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsSubKey, writable: true)
            ?? throw new IOException("无法打开系统代理设置。");
        void Write(string name, object? value, RegistryValueKind kind)
        {
            if (value is null) key.DeleteValue(name, throwOnMissingValue: false); else key.SetValue(name, value, kind);
        }
        Write("ProxyEnable", snapshot.Enabled, RegistryValueKind.DWord);
        Write("ProxyServer", snapshot.Server, RegistryValueKind.String);
        Write("ProxyOverride", snapshot.Bypass, RegistryValueKind.String);
        Write("AutoConfigURL", snapshot.PacUrl, RegistryValueKind.String);
        Write("AutoDetect", snapshot.AutoDetect, RegistryValueKind.DWord);
        _ = InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        _ = InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    public static Task EnableSystemProxyAsync(int port, System.Diagnostics.Process? kernel = null, CancellationToken ct = default)
        => ClashProxyLease.EnableAsync(port, DefaultProxyOverride, kernel, ct);

    public static bool RestoreSystemProxyIfManaged(int managedPort) => ClashProxyLease.RestoreOwned();

    public static async Task<ClashProfileEntry> DownloadSubscriptionAsync(
        string name,
        string url,
        string? dataDir = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("订阅名称不能为空。", nameof(name));
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("订阅链接必须是有效的 HTTP/HTTPS 地址。", nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var content = await ReadSubscriptionAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"订阅下载失败：HTTP {(int)response.StatusCode} ({response.ReasonPhrase})", null, response.StatusCode);

        var nodeCount = 0;
        try
        {
            nodeCount = ProxySubscriptionParser.Parse(content).Count;
        }
        catch (InvalidDataException)
        {
            nodeCount = 0;
        }

        var id = Guid.NewGuid();


        var entry = new ClashProfileEntry
        {
            Id = id,
            Name = name.Trim(),
            EncryptedSubscriptionUrl = ClashProfileSecrets.Protect(uri.ToString()),
            EncryptedConfig = ClashProfileSecrets.Protect(content),
            NodeCount = nodeCount,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            IsActive = false
        };

        var state = LoadState(dataDir);
        if (state.Profiles.Count == 0 || state.ActiveProfileId is null)
        {
            entry.IsActive = true;
            state.ActiveProfileId = entry.Id;
        }
        state.Profiles.Add(entry);
        SaveState(state, dataDir);
        return entry;
    }

    public static ClashProfileEntry ImportLocalProfile(string name, string sourceFilePath, string? dataDir = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("配置名称不能为空。", nameof(name));
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("指定的本地配置文件不存在。", sourceFilePath);

        if (new FileInfo(sourceFilePath).Length > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("代理配置超过 2 MiB。");
        var entry = CreateLocalProfile(name, File.ReadAllText(sourceFilePath, Encoding.UTF8));
        return Store.WithFileLock(GetStorePath(dataDir), () =>
        {
            var state = LoadState(dataDir);
            AddProfile(state, entry);
            SaveState(state, dataDir);
            return entry;
        });
    }

    internal static ClashProfileEntry CreateLocalProfile(string name, string content)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("配置名称不能为空。", nameof(name));
        var nodeCount = 0;
        try
        {
            nodeCount = ProxySubscriptionParser.Parse(content).Count;
        }
        catch (InvalidDataException)
        {
            nodeCount = 0;
        }

        return new ClashProfileEntry
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            EncryptedConfig = ClashProfileSecrets.Protect(content),
            NodeCount = nodeCount,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    internal static void AddProfile(ClashStoreState state, ClashProfileEntry entry)
    {
        if (state.Profiles.Count == 0 || state.ActiveProfileId is null)
        {
            entry.IsActive = true;
            state.ActiveProfileId = entry.Id;
        }
        state.Profiles.Add(entry);
    }

    public static ClashStoreState SetActiveProfile(Guid profileId, string? dataDir = null) => Store.WithFileLock(GetStorePath(dataDir), () =>
    {
        var state = LoadState(dataDir);
        SelectActiveProfile(state, profileId);
        SaveState(state, dataDir);
        return state;
    });

    internal static void SelectActiveProfile(ClashStoreState state, Guid profileId)
    {
        var found = false;
        foreach (var profile in state.Profiles)
        {
            if (profile.Id == profileId)
            {
                profile.IsActive = true;
                found = true;
            }
            else
            {
                profile.IsActive = false;
            }
        }

        if (!found)
            throw new InvalidOperationException("未找到指定的订阅配置。");

        state.ActiveProfileId = profileId;
    }

    public static async Task<ClashProfileEntry> RefreshSubscriptionAsync(
        Guid profileId,
        string? dataDir = null,
        CancellationToken ct = default)
    {
        var candidate = await DownloadRefreshCandidateAsync(profileId, dataDir, ct).ConfigureAwait(false);
        var state = LoadState(dataDir); var position = state.Profiles.FindIndex(p => p.Id == profileId);
        if (position < 0) throw new InvalidOperationException("订阅已被删除。");
        state.Profiles[position] = candidate; SaveState(state, dataDir); return candidate;
    }

    public static async Task<ClashProfileEntry> DownloadRefreshCandidateAsync(Guid profileId, string? dataDir = null, CancellationToken ct = default)
    {
        var state = LoadState(dataDir);
        var existing = state.Profiles.FirstOrDefault(p => p.Id == profileId)
            ?? throw new InvalidOperationException("未找到指定的订阅配置。");
        if (string.IsNullOrWhiteSpace(existing.EncryptedSubscriptionUrl))
            throw new InvalidOperationException("本地导入的配置没有远程订阅链接，无法在线更新。");

        using var request = new HttpRequestMessage(HttpMethod.Get, ClashProfileSecrets.Unprotect(existing.EncryptedSubscriptionUrl));
        using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var content = await ReadSubscriptionAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"订阅更新失败：HTTP {(int)response.StatusCode} ({response.ReasonPhrase})", null, response.StatusCode);

        var nodeCount = 0;
        try { nodeCount = ProxySubscriptionParser.Parse(content).Count; }
        catch (InvalidDataException) { nodeCount = 0; }

        existing.EncryptedConfig = ClashProfileSecrets.Protect(content);

        existing.NodeCount = nodeCount;
        existing.UpdatedAtUtc = DateTimeOffset.UtcNow;
        existing.LastRefreshAttemptUtc = DateTimeOffset.UtcNow; existing.LastRefreshError = "";
        return existing;
    }

    public static ClashStoreState DeleteProfile(Guid profileId, string? dataDir = null)
    {
        var state = LoadState(dataDir);
        var target = state.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (target is not null)
        {
            state.Profiles.Remove(target);
            if (state.ActiveProfileId == profileId)
            {
                var next = state.Profiles.FirstOrDefault();
                state.ActiveProfileId = next?.Id;
                if (next is not null) next.IsActive = true;
            }
            SaveState(state, dataDir);
        }
        return state;
    }

    public static ClashConnectionsSnapshot ParseConnectionsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ClashConnectionsSnapshot(0, 0, []);

        using var doc = JsonDocument.Parse(json);
        return ParseConnections(doc.RootElement, requireSnapshot: false);
    }

    internal static ClashConnectionsSnapshot ParseConnections(JsonElement root, bool requireSnapshot)
    {
        if (requireSnapshot && root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("内核未返回有效的连接列表。");
        var hasConnections = root.TryGetProperty("connections", out var arr);
        if (requireSnapshot && (!hasConnections || arr.ValueKind is not (JsonValueKind.Null or JsonValueKind.Array)))
            throw new InvalidDataException("内核未返回有效的连接列表。");
        var upTotal = root.TryGetProperty("uploadTotal", out var upProp) && upProp.TryGetInt64(out var upVal) ? upVal : 0L;
        var downTotal = root.TryGetProperty("downloadTotal", out var downProp) && downProp.TryGetInt64(out var downVal) ? downVal : 0L;

        var list = new List<ClashConnectionInfo>();
        if (hasConnections && arr.ValueKind == JsonValueKind.Array)
        {
            var ids = requireSnapshot && arr.GetArrayLength() > 0 ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var item in arr.EnumerateArray())
            {
                if (requireSnapshot && item.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("内核返回了无效的连接条目。");
                var id = item.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                if (ids is not null && (string.IsNullOrWhiteSpace(id) || !ids.Add(id)))
                    throw new InvalidDataException("内核返回的连接 ID 缺失或重复。");
                var upload = item.TryGetProperty("upload", out var uP) && uP.TryGetInt64(out var uV) ? uV : 0L;
                var download = item.TryGetProperty("download", out var dP) && dP.TryGetInt64(out var dV) ? dV : 0L;
                var rule = item.TryGetProperty("rule", out var rP) ? rP.GetString() ?? "" : "";
                var chains = item.TryGetProperty("chains", out var cP) && cP.ValueKind == JsonValueKind.Array
                    ? string.Join(" -> ", cP.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrEmpty(s)))
                    : "";

                var host = "";
                var network = "";
                var type = "";
                if (item.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    host = meta.TryGetProperty("host", out var hP) ? hP.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(host))
                        host = meta.TryGetProperty("destinationIP", out var ipP) ? ipP.GetString() ?? "" : "";
                    var port = meta.TryGetProperty("destinationPort", out var pP) ? pP.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(port)) host = $"{host}:{port}";
                    network = meta.TryGetProperty("network", out var nP) ? nP.GetString() ?? "" : "";
                    type = meta.TryGetProperty("type", out var tP) ? tP.GetString() ?? "" : "";
                }

                list.Add(new ClashConnectionInfo(id, host, network, type, rule, chains, upload, download));
            }
        }

        return new ClashConnectionsSnapshot(upTotal, downTotal, list);
    }

    public static async Task<ClashConnectionsSnapshot> GetConnectionsAsync(int controllerPort, CancellationToken ct = default, string? secret = null)
    {
        var url = $"http://127.0.0.1:{controllerPort}/connections";
        using var request = CreateControllerRequest(HttpMethod.Get, controllerPort, url, secret);
        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"获取连接列表失败：HTTP {(int)response.StatusCode}", null, response.StatusCode);
        return ParseConnectionsJson(body);
    }

    public static async Task CloseAllConnectionsAsync(int controllerPort, CancellationToken ct = default, string? secret = null)
    {
        var url = $"http://127.0.0.1:{controllerPort}/connections";
        using var request = CreateControllerRequest(HttpMethod.Delete, controllerPort, url, secret);
        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"关闭连接失败：HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    public static (IReadOnlyList<ClashProxyGroupInfo> Groups, IReadOnlyList<ClashProxyNodeInfo> Nodes) ParseProxiesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ([], []);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("proxies", out var proxiesObj) || proxiesObj.ValueKind != JsonValueKind.Object)
            return ([], []);

        var groups = new List<ClashProxyGroupInfo>();
        var nodes = new List<ClashProxyNodeInfo>();

        foreach (var prop in proxiesObj.EnumerateObject())
        {
            var name = prop.Name;
            var obj = prop.Value;
            if (obj.ValueKind != JsonValueKind.Object)
                continue;

            var type = obj.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString() ?? ""
                : "";

            var hasAll = obj.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array;
            if (hasAll)
            {
                var allNodes = new List<string>();
                foreach (var item in allProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } nodeName)
                        allNodes.Add(nodeName);
                }

                var now = obj.TryGetProperty("now", out var nowProp) && nowProp.ValueKind == JsonValueKind.String
                    ? nowProp.GetString() ?? ""
                    : "";

                groups.Add(new ClashProxyGroupInfo(name, type, now, allNodes));
            }
            else
            {
                var alive = !obj.TryGetProperty("alive", out var aliveProp) || aliveProp.ValueKind != JsonValueKind.False;
                int? delayMs = null;
                if (obj.TryGetProperty("history", out var histProp) && histProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var h in histProp.EnumerateArray())
                    {
                        if (h.ValueKind == JsonValueKind.Object
                            && h.TryGetProperty("delay", out var delayProp)
                            && delayProp.TryGetInt32(out var d))
                        {
                            delayMs = d > 0 ? d : null;
                        }
                    }
                }

                nodes.Add(new ClashProxyNodeInfo(name, type, delayMs, alive));
            }
        }

        return (groups, nodes);
    }

    public static async Task<(IReadOnlyList<ClashProxyGroupInfo> Groups, IReadOnlyList<ClashProxyNodeInfo> Nodes)> GetProxiesAsync(
        int controllerPort,
        CancellationToken ct = default, string? secret = null)
    {
        var url = $"http://127.0.0.1:{controllerPort}/proxies";
        using var request = CreateControllerRequest(HttpMethod.Get, controllerPort, url, secret);
        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Clash Controller /proxies 返回 {(int)response.StatusCode}", null, response.StatusCode);

        return ParseProxiesJson(body);
    }

    public static async Task SwitchProxyAsync(
        int controllerPort,
        string groupName,
        string nodeName,
        CancellationToken ct = default, string? secret = null)
    {
        var url = $"http://127.0.0.1:{controllerPort}/proxies/{Uri.EscapeDataString(groupName)}";
        var payload = JsonSerializer.Serialize(new { name = nodeName });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = CreateControllerRequest(HttpMethod.Put, controllerPort, url, secret);
        request.Content = content;
        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"切换节点失败：HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    public static async Task<int?> TestProxyDelayAsync(
        int controllerPort,
        string nodeName,
        int timeoutMs = 5000,
        string testUrl = "https://www.gstatic.com/generate_204",
        CancellationToken ct = default, string? secret = null)
    {
        var url = $"http://127.0.0.1:{controllerPort}/proxies/{Uri.EscapeDataString(nodeName)}/delay?timeout={timeoutMs}&url={Uri.EscapeDataString(testUrl)}";
        using var request = CreateControllerRequest(HttpMethod.Get, controllerPort, url, secret);
        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("delay", out var delayProp) && delayProp.TryGetInt32(out var delay))
            return delay;
        return null;
    }

    public static async Task SetModeAsync(
        int controllerPort,
        string mode,
        CancellationToken ct = default, string? secret = null)
    {
        var normalized = mode?.Trim().ToLowerInvariant() switch
        {
            "global" => "global",
            "direct" => "direct",
            _ => "rule"
        };

        var url = $"http://127.0.0.1:{controllerPort}/configs";
        var payload = JsonSerializer.Serialize(new { mode = normalized });
        using var request = CreateControllerRequest(HttpMethod.Patch, controllerPort, url, secret);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await ControllerHttpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"设置代理模式失败：HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    public static ClashStoreState MigrateLegacyProfiles(string? dataDir = null)
    {
        var state = LoadState(dataDir);
        var managedRoot = Path.GetFullPath(Path.Combine(GetDataRoot(dataDir), "clash-profiles")) + Path.DirectorySeparatorChar;
        var cleanupPath = Path.Combine(GetDataRoot(dataDir), "clash-migration-cleanup.json");
        var managedFiles = (Store.Read<string[]>(cleanupPath) ?? []).ToList();
        if (Directory.Exists(managedRoot) && (File.GetAttributes(managedRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("旧代理配置目录是链接，不能自动迁移删除。");
        foreach (var profile in state.Profiles)
        {
            if (profile.LocalConfigPath.Length > 0)
            {
                var file = Path.GetFullPath(profile.LocalConfigPath);
                if (!File.Exists(file) || new FileInfo(file).Length > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("旧配置缺失或过大，迁移中止。");
                profile.EncryptedConfig = ClashProfileSecrets.Protect(File.ReadAllText(file, Encoding.UTF8));
                if (file.StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetDirectoryName(file), managedRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(file).Equals(profile.Id.ToString("N") + ".yaml", StringComparison.OrdinalIgnoreCase)
                    && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) managedFiles.Add(file);
                profile.LocalConfigPath = "";
            }
            if (profile.SubscriptionUrl.Length > 0) { profile.EncryptedSubscriptionUrl = ClashProfileSecrets.Protect(profile.SubscriptionUrl); profile.SubscriptionUrl = ""; }
        }
        foreach (var file in managedFiles)
            if (!Path.GetFullPath(file).StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), managedRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(file) != ".yaml" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _))
                throw new InvalidDataException("旧代理明文清理记录无效，未删除文件。");
        Store.Save(cleanupPath, managedFiles.Distinct().ToArray());
        SaveState(state, dataDir);
        // Replace the backup too: a one-time migration must not retain the old plaintext JSON.
        SaveState(state, dataDir);
        foreach (var file in managedFiles) File.Delete(file);
        File.Delete(cleanupPath); File.Delete(cleanupPath + ".bak");
        return state;
    }

    private static async Task<string> ReadSubscriptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream(); var bytes = new byte[8192]; int count;
        while ((count = await input.ReadAsync(bytes, ct).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > ClashProfileSecrets.MaxConfigBytes) throw new InvalidDataException("代理订阅超过 2 MiB。");
            output.Write(bytes, 0, count);
        }
        return new UTF8Encoding(false, true).GetString(output.ToArray());
    }

    private static readonly HttpClient ControllerHttpClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public static HttpRequestMessage CreateControllerRequest(HttpMethod method, int port, string url, string? secret)
    {
        if (port is < 1 or > 65535 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port != port || uri.UserInfo.Length != 0)
            throw new ArgumentException("Controller 仅允许指定端口的本机 HTTP 地址。");
        var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrWhiteSpace(secret)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return request;
    }

    private static string GetDataRoot(string? dataDir)
        => string.IsNullOrWhiteSpace(dataDir) ? Store.Root : Path.GetFullPath(dataDir);

    internal static string GetStorePath(string? dataDir)
        => Path.Combine(GetDataRoot(dataDir), StoreFileName);

    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
}
