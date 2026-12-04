using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ApiHubBrowser : IApiHubTransport, IAsyncDisposable
{
    private const int BodyLimit = 2 * 1024 * 1024;
    private readonly string profileRoot;
    private readonly string? browserPath;
    private readonly bool headless;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, BrowserSession> sessions = new();
    private readonly ConcurrentDictionary<int, Process> ownedProcesses = new();
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;

    public ApiHubBrowser(string profileRoot, string? browserPath = null, bool headless = false)
    {
        this.profileRoot = Path.GetFullPath(profileRoot);
        this.browserPath = browserPath;
        this.headless = headless;
    }

    public Task OpenLoginAsync(HubAccount account, CancellationToken ct = default) => OpenPageAsync(account, "/", ct);

    public async Task ClearSessionAndOpenLoginAsync(HubAccount account, CancellationToken ct = default)
    {
        var snapshot = account.Copy(); snapshot.Validate(); var destination = Resolve(snapshot, "/");
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var session = await GetSessionAsync(snapshot, !headless, timeout.Token);
            session.IdentityCookieStamp = null;
            try
            {
                await session.Client.CallAsync("Network.clearBrowserCookies", new { }, session.TargetSession, timeout.Token);
                await session.Client.CallAsync("Storage.clearDataForOrigin", new { origin = session.Origin, storageTypes = "cookies,local_storage,session_storage" }, session.TargetSession, timeout.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                // Ignore if origin storage clear is unsupported; still navigate to login page.
            }
            await NavigateAsync(session, destination.AbsoluteUri, timeout.Token);
            await session.Client.CallAsync("Page.bringToFront", new { }, session.TargetSession, timeout.Token);
        }
        catch (OperationCanceledException) { await RemoveSessionAsync(snapshot.Id); throw; }
        finally { gate.Release(); }
    }

    public async Task OpenPageAsync(HubAccount account, string path, CancellationToken ct = default)
    {
        var snapshot = account.Copy(); snapshot.Validate(); var destination = Resolve(snapshot, path);
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var session = await GetSessionAsync(snapshot, !headless, timeout.Token);
            await NavigateAsync(session, destination.AbsoluteUri, timeout.Token);
            await session.Client.CallAsync("Page.bringToFront", new { }, session.TargetSession, timeout.Token);
        }
        catch (OperationCanceledException) { await RemoveSessionAsync(snapshot.Id); throw; }
        finally { gate.Release(); }
    }

    public async Task<ApiHubResponse> SendAsync(HubAccount account, string method, string path, string? body, CancellationToken ct = default)
    {
        var snapshot = account.Copy(); snapshot.Validate(); var destination = Resolve(snapshot, path);
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") || method == "GET" && body is not null)
            throw new InvalidDataException("站点请求方法无效。");
        if (body is not null && Encoding.UTF8.GetByteCount(body) > BodyLimit) throw new InvalidDataException("站点请求超过大小限制。");
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var session = await GetSessionAsync(snapshot, false, timeout.Token);
            var tree = await session.Client.CallAsync("Page.getFrameTree", new { }, session.TargetSession, timeout.Token);
            var frame = tree.GetProperty("frameTree").GetProperty("frame");
            if (!SameOrigin(frame.GetProperty("url").GetString(), session.Origin))
                throw new InvalidDataException("浏览器尚未返回此账户的站点，请完成登录后重试。");
            var isolated = await session.Client.CallAsync("Page.createIsolatedWorld", new { frameId = frame.GetProperty("id").GetString(), worldName = "AgentLauncherAccount" }, session.TargetSession, timeout.Token);
            var identityRequest = method == "GET" && (destination.AbsolutePath.EndsWith("/api/user/self", StringComparison.Ordinal) || destination.AbsolutePath.EndsWith("/api/v1/auth/me", StringComparison.Ordinal));
            var cookieStamp = await CookieStampAsync(session, destination, timeout.Token);
            if (method != "GET" && (snapshot.UserId.Length == 0 || session.IdentityCookieStamp != cookieStamp))
                throw new InvalidDataException("账户会话已变化或尚未确认身份，操作未提交。");
            if (identityRequest) session.IdentityCookieStamp = null;
            var input = JsonSerializer.Serialize(new { origin = session.Origin, url = destination.AbsoluteUri, method, body, family = snapshot.Family, limit = BodyLimit, expectedId = snapshot.UserId, identityRequest });
            // Only this fixed program executes. URL, method and body are JSON data; server response text is never evaluated.
            var script = "(async () => { const p = " + input + ";" + FetchScript + "})()";
            JsonElement evaluated;
            try
            {
                evaluated = await session.Client.CallAsync("Runtime.evaluate", new { expression = script, contextId = isolated.GetProperty("executionContextId").GetInt32(), awaitPromise = true, returnByValue = true, userGesture = false }, session.TargetSession, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // Cancellation must stop the outstanding browser fetch; never replay an uncertain request.
                await RemoveSessionAsync(snapshot.Id); throw;
            }
            if (evaluated.TryGetProperty("exceptionDetails", out _) || !evaluated.TryGetProperty("result", out var result) || !result.TryGetProperty("value", out var value))
                throw new IOException("站点请求未完成；未自动重试，请在原站核对。");
            if (value.TryGetProperty("error", out _)) throw new IOException("站点请求被阻止、超时或超过大小限制；未自动重试。");
            if (!value.TryGetProperty("status", out var status) || !status.TryGetInt32(out var code) || code is < 100 or > 599 || !value.TryGetProperty("body", out var responseBody) || responseBody.ValueKind != JsonValueKind.String)
                throw new IOException("站点响应格式无效。");
            var text = responseBody.GetString()!;
            if (Encoding.UTF8.GetByteCount(text) > BodyLimit) throw new IOException("站点响应超过大小限制。");
            var challenge = value.TryGetProperty("challenge", out var challengeProp) && challengeProp.ValueKind == JsonValueKind.True;
            var denied = value.TryGetProperty("denied", out var deniedProp) && deniedProp.ValueKind == JsonValueKind.True;
            if (identityRequest && code == 200 && await CookieStampAsync(session, destination, timeout.Token) == cookieStamp)
                session.IdentityCookieStamp = cookieStamp;
            return new(code, text, challenge, denied);
        }
        catch (OperationCanceledException) { await RemoveSessionAsync(snapshot.Id); throw; }
        finally { gate.Release(); }
    }

    private const string FetchScript = """
        if (location.origin !== p.origin || new URL(p.url).origin !== p.origin) return {error: true};
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), 30000);
        try {
            const credentials = () => JSON.stringify([localStorage.getItem('user'),localStorage.getItem('auth_user'),localStorage.getItem('auth_token'),document.cookie]);
            const before = credentials();
            if (p.identityRequest) delete globalThis.__agentLauncherIdentity;
            if (p.method !== 'GET') {
                const confirmed = globalThis.__agentLauncherIdentity;
                if (!confirmed || confirmed.id !== p.expectedId || confirmed.credentials !== before) return {error:true};
                const key = p.family.startsWith('sub2api') || p.family === 'xiaobai' ? 'auth_user' : 'user';
                const rawUser = localStorage.getItem(key);
                if (rawUser) {
                    try { if (String(JSON.parse(rawUser).id) !== p.expectedId) return {error:true}; }
                    catch {return {error:true};}
                }
            }
            const headers = {'Accept': 'application/json'};
            if (p.body !== null) headers['Content-Type'] = 'application/json';
            if (p.family === 'auto' || p.family === 'new-api' || p.family === 'veloera') {
                try {
                    const raw = localStorage.getItem('user');
                    const user = raw && raw.length <= 65536 ? JSON.parse(raw) : null;
                    const id = user && user.id;
                    if ((typeof id === 'number' && Number.isSafeInteger(id) && id > 0) || (typeof id === 'string' && /^[1-9][0-9]{0,19}$/.test(id))) headers['New-Api-User'] = String(id);
                } catch {}
            }
            if (p.family === 'auto' || p.family.startsWith('sub2api') || p.family === 'xiaobai') {
                const token = localStorage.getItem('auth_token');
                if (token && token.length <= 16384 && !/[\r\n]/.test(token)) headers['Authorization'] = 'Bearer ' + token;
            }
            const response = await fetch(p.url, {method:p.method, headers, body:p.body, credentials:'include', redirect:'error', cache:'no-store', signal:controller.signal});
            if (response.url && new URL(response.url).origin !== p.origin) return {error:true};
            const declared = Number(response.headers.get('content-length'));
            if (declared > p.limit) {controller.abort(); return {error:true};}
            const reader = response.body?.getReader();
            const chunks = []; let length = 0;
            if (reader) for (;;) {
                const {done, value} = await reader.read(); if (done) break;
                length += value.length;
                if (length > p.limit) {await reader.cancel(); controller.abort(); return {error:true};}
                chunks.push(value);
            }
            const bytes = new Uint8Array(length); let offset = 0;
            for (const chunk of chunks) {bytes.set(chunk, offset); offset += chunk.length;}
            const text = new TextDecoder().decode(bytes);
            if (p.identityRequest && response.status === 200 && credentials() === before) {
                try {
                    const payload = JSON.parse(text);
                    const user = payload.data?.user ?? payload.data ?? payload.user ?? payload;
                    const id = user.id ?? user.user_id;
                    if ((typeof id === 'number' && Number.isSafeInteger(id) && id > 0) || (typeof id === 'string' && id.length > 0 && id.length <= 128))
                        globalThis.__agentLauncherIdentity = {id:String(id), credentials:before};
                } catch {}
            }
            const challenge = (response.headers.get('cf-mitigated') || '').toLowerCase() === 'challenge';
            const denied = (response.headers.get('x-tengine-error') || '').toLowerCase().startsWith('denied');
            return {status:response.status, body:text, challenge, denied};
        } catch {return {error:true};}
        finally {clearTimeout(timer);}
        """;

    private async Task<BrowserSession> GetSessionAsync(HubAccount account, bool visible, CancellationToken ct)
    {
        var origin = Origin(new Uri(HubUrls.Normalize(account.BaseUrl)));
        if (sessions.TryGetValue(account.Id, out var current))
        {
            if (current.Origin != origin) throw new InvalidDataException("账户浏览器资料已绑定其他站点；请添加新账户。");
            if (!current.Process.HasExited && (!visible || current.Visible)) return current;
            await RemoveSessionAsync(account.Id);
        }
        // Batch check-in may visit hundreds of accounts. Keep only two idle headless browsers;
        // visible login windows remain under the user's control until the launcher closes.
        if (!visible)
        {
            while (sessions.Values.Count(item => !item.Visible) >= 2)
                await RemoveSessionAsync(sessions.First(item => !item.Value.Visible).Key);
        }
        var profile = Path.Combine(profileRoot, account.Id.ToString("N"));
        Directory.CreateDirectory(profileRoot);
        var profileExisted = Directory.Exists(profile);
        Directory.CreateDirectory(profile);
        var ownership = new FileStream(Path.Combine(profile, "launcher-session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Process? process = null; CdpClient? client = null;
        try
        {
            ValidateProfile(profile, profileExisted, account.Id, origin);
            var activePort = Path.Combine(profile, "DevToolsActivePort");
            if (File.Exists(activePort)) File.Delete(activePort);
            var start = new ProcessStartInfo(FindBrowser())
            {
                UseShellExecute = false, CreateNoWindow = !visible,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "--user-data-dir=" + profile, "--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1", "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--disable-sync", "--disable-extensions", "--disable-component-update", "--disable-features=msEdgeSidebarV2", "--new-window" }) start.ArgumentList.Add(argument);
            if (!visible) start.ArgumentList.Add("--headless=new");
            start.ArgumentList.Add("about:blank");
            process = Process.Start(start) ?? throw new IOException("无法启动专用浏览器。");
            _ = DiscardBrowserOutputAsync(process.StandardOutput.BaseStream);
            _ = DiscardBrowserOutputAsync(process.StandardError.BaseStream);
            if (!ownedProcesses.TryAdd(process.Id, process)) throw new IOException("浏览器进程身份冲突。");
            string[]? endpoint = null;
            while (endpoint is null)
            {
                ct.ThrowIfCancellationRequested();
                if (process.HasExited) throw new IOException("专用浏览器退出或资料目录已被占用。");
                if (File.Exists(activePort))
                {
                    try
                    {
                        var info = new FileInfo(activePort);
                        if (info.Length > 4096) throw new InvalidDataException("专用浏览器调试地址无效。");
                        var lines = await File.ReadAllLinesAsync(activePort, ct);
                        if (lines.Length >= 2) endpoint = lines;
                    }
                    catch (IOException) { }
                }
                if (endpoint is null) await Task.Delay(100, ct);
            }
            if (!int.TryParse(endpoint[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535
                || !endpoint[1].StartsWith("/devtools/browser/", StringComparison.Ordinal) || !Guid.TryParse(endpoint[1][18..], out _))
                throw new InvalidDataException("专用浏览器调试地址无效。");
            var socketUri = new Uri("ws://127.0.0.1:" + port + endpoint[1]);
            if (!socketUri.IsLoopback || socketUri.Host != "127.0.0.1" || socketUri.Scheme != "ws" || socketUri.UserInfo.Length > 0 || socketUri.Query.Length > 0 || socketUri.Fragment.Length > 0)
                throw new InvalidDataException("拒绝非本机专用浏览器调试地址。");
            client = await CdpClient.ConnectAsync(socketUri, ct);
            var targets = await client.CallAsync("Target.getTargets", new { }, null, ct);
            var page = targets.GetProperty("targetInfos").EnumerateArray().FirstOrDefault(item => item.GetProperty("type").GetString() == "page" && item.GetProperty("url").GetString() == "about:blank");
            var targetId = page.ValueKind != JsonValueKind.Undefined ? page.GetProperty("targetId").GetString()!
                : (await client.CallAsync("Target.createTarget", new { url = "about:blank" }, null, ct)).GetProperty("targetId").GetString()!;
            var attached = await client.CallAsync("Target.attachToTarget", new { targetId, flatten = true }, null, ct);
            var session = new BrowserSession(process, client, ownership, origin, attached.GetProperty("sessionId").GetString()!, visible);
            await client.CallAsync("Page.enable", new { }, session.TargetSession, ct);
            await client.CallAsync("Network.enable", new { }, session.TargetSession, ct);
            await client.CallAsync("Network.setBypassServiceWorker", new { bypass = true }, session.TargetSession, ct);
            await NavigateAsync(session, HubUrls.Normalize(account.BaseUrl) + "/", ct);
            if (!sessions.TryAdd(account.Id, session)) throw new IOException("账户浏览器会话已存在。");
            return session;
        }
        catch
        {
            if (client is not null) await client.DisposeAsync();
            if (process is not null)
            {
                try { await StopProcessAsync(process); }
                finally { ownedProcesses.TryRemove(process.Id, out _); process.Dispose(); }
            }
            ownership.Dispose(); throw;
        }
    }

    private static void ValidateProfile(string profile, bool existed, Guid accountId, string origin)
    {
        var bindingPath = Path.Combine(profile, "launcher-origin.json");
        if (File.Exists(bindingPath + ".bak"))
        {
            var backup = Store.Read<ProfileBinding>(bindingPath + ".bak");
            if (backup is null || backup.SchemaVersion != 1 || backup.AccountId != accountId || backup.Origin != origin)
                throw new InvalidDataException("账户浏览器资料备份与站点绑定不匹配。");
        }
        var binding = Store.Read<ProfileBinding>(bindingPath);
        if (binding is null)
        {
            if (File.Exists(bindingPath + ".bak") || existed && Directory.EnumerateFileSystemEntries(profile).Any(path => Path.GetFileName(path) != "launcher-session.lock"))
                throw new InvalidDataException("浏览器资料缺少站点绑定，不能复用已有浏览器配置。");
            Store.Save(bindingPath, new ProfileBinding(1, accountId, origin));
        }
        else if (binding.SchemaVersion != 1 || binding.AccountId != accountId || binding.Origin != origin)
            throw new InvalidDataException("账户浏览器资料与站点绑定不匹配，请添加新账户。");
    }

    private static async Task NavigateAsync(BrowserSession session, string url, CancellationToken ct)
    {
        var navigation = await session.Client.CallAsync("Page.navigate", new { url }, session.TargetSession, ct);
        if (navigation.TryGetProperty("errorText", out _)) throw new IOException("浏览器无法打开站点，请检查地址或网络。");
        var expectedOrigin = Origin(new Uri(url));
        // OAuth may leave this origin. Only inspect the target URL until it returns;
        // do not execute script or read any DOM/storage on the identity provider.
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var tree = await session.Client.CallAsync("Page.getFrameTree", new { }, session.TargetSession, ct);
            var frame = tree.GetProperty("frameTree").GetProperty("frame");
            var actualUrl = frame.GetProperty("url").GetString();
            if (!SameOrigin(actualUrl, expectedOrigin))
            {
                if (actualUrl != "about:blank") return;
                await Task.Delay(100, ct); continue;
            }
            var result = await session.Client.CallAsync("Runtime.evaluate", new { expression = "location.origin === " + JsonSerializer.Serialize(expectedOrigin) + " ? document.readyState : 'other-origin'", returnByValue = true }, session.TargetSession, ct);
            if (result.TryGetProperty("result", out var remote) && remote.TryGetProperty("value", out var state) && state.GetString() is "complete" or "other-origin") return;
            await Task.Delay(100, ct);
        }
        throw new IOException("站点页面仍在加载，请稍后重试。");
    }

    private static string? FindChromeExecutable()
    {
        var paths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
        };
        return paths.FirstOrDefault(File.Exists);
    }

    public static bool TryOpenInDefaultChromeProfile(string url, out string message)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            message = "无效的站点地址。";
            return false;
        }

        var chromePath = FindChromeExecutable();
        if (chromePath is not null)
        {
            Process.Start(new ProcessStartInfo(chromePath)
            {
                Arguments = $"\"{uri.AbsoluteUri}\"",
                UseShellExecute = false
            });
            message = "已通过系统 Google Chrome 默认配置打开登录页（可直接复用已保存密码）。";
            return true;
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        message = "未检测到 Google Chrome，已回退使用系统默认浏览器打开。";
        return true;
    }

    private string FindBrowser()
    {
        if (browserPath is not null)
        {
            if (!Path.IsPathFullyQualified(browserPath) || !File.Exists(browserPath)) throw new FileNotFoundException("专用浏览器路径不存在。");
            return browserPath;
        }
        var paths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        };
        return paths.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("请先安装 Google Chrome 或 Microsoft Edge。");
    }

    private static Uri Resolve(HubAccount account, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\') || path.Contains('#') || path.Any(char.IsControl))
            throw new InvalidDataException("站点操作必须使用本账户的相对路径。");
        var baseUri = new Uri(HubUrls.Normalize(account.BaseUrl) + "/");
        var destination = new Uri(baseUri, path.TrimStart('/'));
        if (Origin(destination) != Origin(baseUri) || destination.UserInfo.Length != 0) throw new InvalidDataException("拒绝跨站点账户请求。");
        return destination;
    }
    private static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);
    private static bool SameOrigin(string? value, string origin) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && Origin(uri) == origin;

    private static async Task<string> CookieStampAsync(BrowserSession session, Uri destination, CancellationToken ct)
    {
        // Hash only cookies scoped to this request URL. Values never reach a response, log or saved state.
        var result = await session.Client.CallAsync("Network.getCookies", new { urls = new[] { destination.AbsoluteUri } }, session.TargetSession, ct);
        var cookies = result.GetProperty("cookies").EnumerateArray().Select(cookie => new
        {
            Name = cookie.GetProperty("name").GetString(), Value = cookie.GetProperty("value").GetString(),
            Domain = cookie.GetProperty("domain").GetString(), Path = cookie.GetProperty("path").GetString()
        }).OrderBy(cookie => cookie.Domain, StringComparer.Ordinal).ThenBy(cookie => cookie.Path, StringComparer.Ordinal).ThenBy(cookie => cookie.Name, StringComparer.Ordinal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(cookies);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task RemoveSessionAsync(Guid id)
    {
        if (!sessions.TryRemove(id, out var session)) return;
        try
        {
            if (!session.Process.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    // A cancelled ReceiveAsync aborts that WebSocket. Use a new owned-browser connection
                    // to close cleanly so Chromium flushes persistent cookies before releasing the profile.
                    await using var closing = await CdpClient.ConnectAsync(session.Client.Endpoint, timeout.Token);
                    await closing.CallAsync("Browser.close", new { }, null, timeout.Token);
                }
                catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException) { }
                await StopProcessAsync(session.Process);
            }
        }
        finally
        {
            await session.Client.DisposeAsync(); ownedProcesses.TryRemove(session.Process.Id, out _);
            session.Process.Dispose(); session.Ownership.Dispose();
        }
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (process.HasExited) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private static async Task DiscardBrowserOutputAsync(Stream stream)
    {
        // Chromium may forward page console errors, including credentials, to stderr.
        // Drain both pipes without decoding or retaining bytes, including during startup failures.
        try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { if (disposed) return; disposed = true; foreach (var id in sessions.Keys.ToArray()) await RemoveSessionAsync(id); }
        finally { gate.Release(); }
    }

    public void RequestStop()
    {
        lifetime.Cancel();
        foreach (var process in ownedProcesses.Values)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private sealed record ProfileBinding(int SchemaVersion, Guid AccountId, string Origin);
    private sealed record BrowserSession(Process Process, CdpClient Client, FileStream Ownership, string Origin, string TargetSession, bool Visible)
    {
        public string? IdentityCookieStamp { get; set; }
    }

    private sealed class CdpClient : IAsyncDisposable
    {
        private readonly ClientWebSocket socket = new();
        private int requestId;
        public Uri Endpoint { get; }
        private CdpClient(Uri endpoint) { Endpoint = endpoint; }
        public static async Task<CdpClient> ConnectAsync(Uri uri, CancellationToken ct)
        {
            var client = new CdpClient(uri);
            try { client.socket.Options.Proxy = null; await client.socket.ConnectAsync(uri, ct); return client; }
            catch { client.socket.Dispose(); throw; }
        }
        public async Task<JsonElement> CallAsync(string method, object parameters, string? sessionId, CancellationToken ct)
        {
            var id = ++requestId;
            var request = sessionId is null ? JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters })
                : JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters, sessionId });
            await socket.SendAsync(request, WebSocketMessageType.Text, true, ct);
            var buffer = new byte[16384];
            for (;;)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer, ct);
                    if (part.MessageType != WebSocketMessageType.Text) throw new IOException("专用浏览器连接已关闭。");
                    if (message.Length + part.Count > 14 * 1024 * 1024) throw new IOException("专用浏览器响应超过大小限制。");
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var root = json.RootElement;
                if (!root.TryGetProperty("id", out var replyId) || replyId.GetInt32() != id) continue;
                if (root.TryGetProperty("error", out var error)) throw new IOException("专用浏览器操作失败（" + method + ", " + error.GetProperty("code").GetInt32() + "），请在原站核对登录状态。");
                return root.GetProperty("result").Clone();
            }
        }
        public ValueTask DisposeAsync() { socket.Abort(); socket.Dispose(); return ValueTask.CompletedTask; }
    }
}
