using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ClashControllerClient : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string secret;
    public int Port { get; }
    public ClashControllerClient(int port, string secret)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Port = port; this.secret = secret;
    }
    private static string E(string value) => Uri.EscapeDataString(value);
    public async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\') || path.Any(char.IsControl)) throw new ArgumentException("Controller 路径无效。");
        using var request = new HttpRequestMessage(method, "http://127.0.0.1:" + Port + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Controller {method} {path.Split('?')[0]} 失败：HTTP {(int)response.StatusCode}。", null, response.StatusCode);
        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false)) > 0)
        { if (buffer.Length + count > 8 * 1024 * 1024) throw new InvalidDataException("Controller 响应超过 8 MiB。"); buffer.Write(chunk, 0, count); }
        if (buffer.Length == 0) return default;
        using var document = JsonDocument.Parse(buffer.ToArray()); return document.RootElement.Clone();
    }
    public Task<JsonElement> VersionAsync(CancellationToken ct = default) => RequestAsync(HttpMethod.Get, "/version", ct: ct);
    public Task<JsonElement> ConfigsAsync(CancellationToken ct = default) => RequestAsync(HttpMethod.Get, "/configs", ct: ct);
    public Task<JsonElement> RulesAsync(CancellationToken ct = default) => RequestAsync(HttpMethod.Get, "/rules", ct: ct);
    public Task<JsonElement> ProvidersAsync(bool rules, CancellationToken ct = default) => RequestAsync(HttpMethod.Get, rules ? "/providers/rules" : "/providers/proxies", ct: ct);
    public Task<JsonElement> UpdateProviderAsync(bool rules, string name, CancellationToken ct = default) => RequestAsync(HttpMethod.Put, (rules ? "/providers/rules/" : "/providers/proxies/") + E(name), ct: ct);
    public Task<JsonElement> QueryDnsAsync(string name, string type = "A", CancellationToken ct = default) => RequestAsync(HttpMethod.Get, "/dns/query?name=" + E(name) + "&type=" + E(type), ct: ct);
    public Task<JsonElement> FlushDnsAsync(bool fakeIp = false, CancellationToken ct = default) => RequestAsync(HttpMethod.Post, fakeIp ? "/cache/fakeip/flush" : "/cache/dns/flush", ct: ct);
    public Task<JsonElement> SetModeAsync(string mode, CancellationToken ct = default)
    { if (mode is not ("rule" or "direct" or "global")) throw new ArgumentException("模式无效。"); return RequestAsync(HttpMethod.Patch, "/configs", new { mode }, ct); }
    public Task<JsonElement> ReloadAsync(string path, CancellationToken ct = default) => RequestAsync(HttpMethod.Put, "/configs?force=true", new { path }, ct);
    public Task<JsonElement> SelectProxyAsync(string group, string node, CancellationToken ct = default) => RequestAsync(HttpMethod.Put, "/proxies/" + E(group), new { name = node }, ct);
    public async Task<JsonElement> DelayAsync(string name, string url, bool group = false, CancellationToken ct = default)
    {
        var query = "?timeout=5000&url=" + E(url);
        try { return await RequestAsync(HttpMethod.Get, (group ? "/group/" : "/proxies/") + E(name) + "/delay" + query, ct: ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (!group && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            var providers = await ProvidersAsync(false, ct).ConfigureAwait(false);
            foreach (var provider in providers.GetProperty("providers").EnumerateObject())
                if (provider.Value.TryGetProperty("proxies", out var nodes) && nodes.EnumerateArray().Any(n => n.GetProperty("name").GetString() == name))
                    return await RequestAsync(HttpMethod.Get, "/providers/proxies/" + E(provider.Name) + "/" + E(name) + "/healthcheck" + query, ct: ct).ConfigureAwait(false);
            throw;
        }
    }
    public Task<JsonElement> CloseConnectionAsync(string? id = null, CancellationToken ct = default) => RequestAsync(HttpMethod.Delete, "/connections" + (id is null ? "" : "/" + E(id)), ct: ct);
    public async Task<(IReadOnlyList<ClashProxyGroupInfo> Groups, IReadOnlyList<ClashProxyNodeInfo> Nodes)> ProxiesAsync(CancellationToken ct = default)
    {
        var root = await RequestAsync(HttpMethod.Get, "/proxies", ct: ct).ConfigureAwait(false);
        var combined = root.GetProperty("proxies").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        // Provider nodes are absent from /proxies in Mihomo v1.19; include them from the provider endpoint.
        var providers = await ProvidersAsync(false, ct).ConfigureAwait(false);
        foreach (var provider in providers.GetProperty("providers").EnumerateObject())
            if (provider.Value.TryGetProperty("proxies", out var nodes))
                foreach (var node in nodes.EnumerateArray())
                    if (node.TryGetProperty("name", out var name) && name.GetString() is { } value) combined.TryAdd(value, node.Clone());
        return ClashControllerService.ParseProxiesJson(JsonSerializer.Serialize(new { proxies = combined }));
    }
    public async Task<ClashConnectionsSnapshot> ConnectionsAsync(CancellationToken ct = default)
        => ClashControllerService.ParseConnections(await RequestAsync(HttpMethod.Get, "/connections", ct: ct).ConfigureAwait(false), requireSnapshot: true);
    public void Dispose() => http.Dispose();
}
