using System.Net;
using System.Net.Http;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record HubSiteProbeResult(
    Guid AccountId,
    string Name,
    string BaseUrl,
    string DetectedFamily,
    string SystemName,
    string Version,
    bool Reachable,
    bool RequiresBrowserChallenge,
    string Summary);

public sealed record BrowserBookmarkEntry(
    string Browser,
    string Profile,
    string Title,
    string Url);

public static class ApiHubSiteDiscovery
{
    private static readonly HttpClient SharedHttp = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
    }

    public static async Task<HubSiteProbeResult> ProbeSiteAsync(HubAccount account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var baseUrl = HubUrls.Normalize(account.BaseUrl);

        try
        {
            // 1. Probe /api/status (New API / One-API / Veloera)
            var (stCode, stBody) = await GetAsync(baseUrl + "/api/status", ct).ConfigureAwait(false);
            if (stCode == 200 && stBody.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(stBody);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    {
                        var sysName = GetString(data, "system_name");
                        var version = GetString(data, "version");
                        var isVeloera = data.TryGetProperty("check_in_enabled", out var ciProp) &&
                                        ciProp.ValueKind is JsonValueKind.True or JsonValueKind.False;
                        var family = isVeloera ? "veloera" : "new-api";
                        var ciNote = isVeloera && !ciProp.GetBoolean() ? "（签到未开启）" : "";
                        var title = string.IsNullOrWhiteSpace(sysName) ? family : $"{family} · {sysName}";
                        return new HubSiteProbeResult(
                            account.Id, account.Name, baseUrl, family, sysName, version,
                            Reachable: true, RequiresBrowserChallenge: false,
                            Summary: $"已识别 {title}{ciNote} · 待登录绑定");
                    }
                }
                catch (JsonException) { }
            }

            if (stCode == 200 && (stBody.Contains("arg1=", StringComparison.Ordinal) || stBody.Contains("cf-mitigated", StringComparison.OrdinalIgnoreCase)))
            {
                var inferred = account.Family != "auto" ? account.Family : "new-api";
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, inferred, "", "",
                    Reachable: true, RequiresBrowserChallenge: true,
                    Summary: "需 Chrome 浏览器过盾并登录绑定");
            }

            if (stCode == 403)
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, account.Family, "", "",
                    Reachable: true, RequiresBrowserChallenge: true,
                    Summary: "站点开启防护 (403)，请用 Chrome 登录后绑定");
            }

            // 2. Probe Sub2API & Xiaobai endpoints
            var (proCode, proBody) = await GetAsync(baseUrl + "/api/v1/redeem/checkin/status", ct).ConfigureAwait(false);
            if (proCode == 401 || (proCode == 200 && proBody.TrimStart().StartsWith('{')))
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, "sub2api-pro", "", "",
                    Reachable: true, RequiresBrowserChallenge: false,
                    Summary: "已识别 sub2api-pro · 待登录绑定");
            }

            var (userCode, userBody) = await GetAsync(baseUrl + "/api/v1/user/checkin/status", ct).ConfigureAwait(false);
            if (userCode == 401 || (userCode == 200 && userBody.TrimStart().StartsWith('{')))
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, "sub2api-user", "", "",
                    Reachable: true, RequiresBrowserChallenge: false,
                    Summary: "已识别 sub2api-user · 待登录绑定");
            }

            var (xbCode, xbBody) = await GetAsync(baseUrl + "/checkin/api/status", ct).ConfigureAwait(false);
            if (xbCode == 401 || (xbCode == 200 && xbBody.TrimStart().StartsWith('{')))
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, "xiaobai", "", "",
                    Reachable: true, RequiresBrowserChallenge: false,
                    Summary: "已识别 xiaobai 签到 · 待登录绑定");
            }

            var (meCode, meBody) = await GetAsync(baseUrl + "/api/v1/auth/me", ct).ConfigureAwait(false);
            if (meCode == 401 || (meCode == 200 && meBody.TrimStart().StartsWith('{')))
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, "sub2api", "", "",
                    Reachable: true, RequiresBrowserChallenge: false,
                    Summary: "已识别 sub2api · 待登录绑定");
            }

            if (xbCode == 200 && xbBody.Contains("<html", StringComparison.OrdinalIgnoreCase))
            {
                return new HubSiteProbeResult(
                    account.Id, account.Name, baseUrl, "xiaobai", "", "",
                    Reachable: true, RequiresBrowserChallenge: false,
                    Summary: "疑似前端 SPA/小白站点 · 请用 Chrome 登录后绑定");
            }

            return new HubSiteProbeResult(
                account.Id, account.Name, baseUrl, account.Family, "", "",
                Reachable: stCode > 0, RequiresBrowserChallenge: false,
                Summary: stCode > 0 ? $"HTTP {stCode} · 请用 Chrome 登录后绑定" : "站点暂无标准响应");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new HubSiteProbeResult(
                account.Id, account.Name, baseUrl, account.Family, "", "",
                Reachable: false, RequiresBrowserChallenge: false,
                Summary: $"连接异常：{ShortError(ex.Message)}");
        }
    }

    public static async Task<HubSiteProbeResult[]> ProbeAllAsync(IEnumerable<HubAccount> accounts, int maxConcurrency = 8, CancellationToken ct = default)
    {
        var list = accounts.Where(static a => a is not null).ToArray();
        if (list.Length == 0) return [];

        using var sem = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 16));
        var tasks = list.Select(async account =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try { return await ProbeSiteAsync(account, ct).ConfigureAwait(false); }
            finally { sem.Release(); }
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static BrowserBookmarkEntry[] ReadBrowserBookmarks()
    {
        var results = new List<BrowserBookmarkEntry>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return [];

        var roots = new (string Browser, string UserData)[]
        {
            ("Google Chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
            ("Microsoft Edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data"))
        };

        foreach (var (browser, userData) in roots)
        {
            if (!Directory.Exists(userData)) continue;
            IEnumerable<string> profiles;
            try { profiles = Directory.EnumerateDirectories(userData); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var profileDir in profiles)
            {
                var bookmarkFile = Path.Combine(profileDir, "Bookmarks");
                if (!File.Exists(bookmarkFile)) continue;
                var profileName = Path.GetFileName(profileDir);
                try
                {
                    using var stream = new FileStream(bookmarkFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("roots", out var rootsElem) && rootsElem.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var rootProp in rootsElem.EnumerateObject())
                        {
                            CollectBookmarkNodes(browser, profileName, rootProp.Value, results);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
        }

        return results
            .GroupBy(b => b.Url, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();
    }

    private static void CollectBookmarkNodes(string browser, string profile, JsonElement node, List<BrowserBookmarkEntry> results)
    {
        if (node.ValueKind != JsonValueKind.Object) return;

        var type = GetString(node, "type");
        if (type == "url")
        {
            var url = GetString(node, "url");
            var title = GetString(node, "name");
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                results.Add(new BrowserBookmarkEntry(browser, profile, string.IsNullOrWhiteSpace(title) ? uri.Host : title, uri.GetLeftPart(UriPartial.Authority)));
            }
            return;
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                CollectBookmarkNodes(browser, profile, child, results);
            }
        }
    }

    private static async Task<(int StatusCode, string Body)> GetAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/html;q=0.9");
        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.Length > 16384) text = text[..16384];
        return ((int)resp.StatusCode, text);
    }

    private static string GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";

    private static string ShortError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "请求失败";
        var line = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        return line.Length > 48 ? line[..48] + "..." : line;
    }
}
