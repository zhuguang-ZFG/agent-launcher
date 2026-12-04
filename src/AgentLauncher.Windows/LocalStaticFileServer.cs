using System.Net;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class LocalStaticFileServer : IAsyncDisposable
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain; charset=utf-8",
        [".log"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".svg"] = "image/svg+xml",
        [".pdf"] = "application/pdf"
    };

    private readonly StaticShareOptions _options;
    private readonly string _rootFullPath;
    private readonly string _rootWithSeparator;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;
    private bool _disposed;

    public string BaseUrl { get; }

    public LocalStaticFileServer(StaticShareOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var fullRoot = Path.GetFullPath(options.RootDirectory);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"静态文件共享根目录不存在：{fullRoot}");
        if (HasReparsePointInHierarchy(fullRoot, null))
            throw new UnauthorizedAccessException($"静态文件共享根目录不能包含符号链接或联接点：{fullRoot}");
        _options = options.Copy();
        _rootFullPath = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _rootWithSeparator = _rootFullPath + Path.DirectorySeparatorChar;
        var hostPrefix = _options.LoopbackOnly ? $"http://127.0.0.1:{_options.Port}/" : $"http://+:{_options.Port}/";
        BaseUrl = $"http://127.0.0.1:{_options.Port}/";
        _listener.Prefixes.Add(hostPrefix);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listener.IsListening) return;
        try { _listener.Start(); }
        catch (HttpListenerException ex) when (ex.ErrorCode == 5 && !_options.LoopbackOnly)
        {
            throw new UnauthorizedAccessException("绑定局域网监听地址需要管理员权限或 URL ACL 授权，请改用仅本机回环模式。", ex);
        }
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleContextSafeAsync(context, token), token);
        }
    }

    private async Task HandleContextSafeAsync(HttpListenerContext context, CancellationToken token)
    {
        try { await HandleContextAsync(context, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { WriteError(context.Response, HttpStatusCode.InternalServerError, "服务器处理请求失败。"); }
            catch (Exception closeEx) when (closeEx is not OutOfMemoryException) { }
        }
        finally
        {
            try { context.Response.Close(); }
            catch (Exception closeEx) when (closeEx is not OutOfMemoryException) { }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken token)
    {
        var method = context.Request.HttpMethod;
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            WriteError(context.Response, HttpStatusCode.MethodNotAllowed, "仅支持只读 GET/HEAD 请求。");
            return;
        }

        var rawUrl = context.Request.RawUrl ?? "/";
        var queryIndex = rawUrl.IndexOf('?');
        var rawPath = queryIndex >= 0 ? rawUrl[..queryIndex] : rawUrl;
        if (!TryResolveSafePath(rawPath, out var fullPath, out var statusCode, out var errorMessage))
        {
            WriteError(context.Response, statusCode, errorMessage);
            return;
        }

        if (Directory.Exists(fullPath))
        {
            if (HasReparsePointInHierarchy(fullPath, _rootFullPath))
            {
                WriteError(context.Response, HttpStatusCode.Forbidden, "禁止访问符号链接或联接点目录。");
                return;
            }
            WriteDirectoryListing(context.Response, rawPath, fullPath, string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase));
            return;
        }

        if (!File.Exists(fullPath))
        {
            WriteError(context.Response, HttpStatusCode.NotFound, "请求的文件不存在。");
            return;
        }

        if (HasReparsePointInHierarchy(fullPath, _rootFullPath))
        {
            WriteError(context.Response, HttpStatusCode.Forbidden, "禁止访问符号链接或联接点文件。");
            return;
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length > _options.MaxFileSizeBytes)
        {
            WriteError(context.Response, HttpStatusCode.RequestEntityTooLarge, $"文件体积超过限制（最大 {_options.MaxFileSizeBytes / (1024 * 1024)} MB）。");
            return;
        }

        context.Response.StatusCode = (int)HttpStatusCode.OK;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.ContentType = MimeTypes.TryGetValue(fileInfo.Extension, out var mime) ? mime : "application/octet-stream";
        context.Response.ContentLength64 = fileInfo.Length;

        if (string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)) return;

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.CopyToAsync(context.Response.OutputStream, 65536, token).ConfigureAwait(false);
    }

    private bool TryResolveSafePath(string rawPath, out string resolvedPath, out HttpStatusCode statusCode, out string errorMessage)
    {
        resolvedPath = "";
        statusCode = HttpStatusCode.BadRequest;
        errorMessage = "请求路径无效。";

        if (string.IsNullOrEmpty(rawPath)) rawPath = "/";
        if (rawPath.Contains('\\') || rawPath.Contains(':'))
        {
            statusCode = HttpStatusCode.Forbidden;
            errorMessage = "请求路径包含非法字符。";
            return false;
        }

        var decoded = WebUtility.UrlDecode(rawPath);
        if (string.IsNullOrEmpty(decoded)) decoded = "/";
        if (decoded.Contains('\0') || decoded.Contains('\\') || decoded.Contains(':'))
        {
            statusCode = HttpStatusCode.Forbidden;
            errorMessage = "解码后的请求路径包含非法字符。";
            return false;
        }

        var segments = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
            {
                statusCode = HttpStatusCode.Forbidden;
                errorMessage = "禁止路径穿越访问。";
                return false;
            }
        }

        var combined = segments.Length == 0 ? _rootFullPath : Path.Combine([_rootFullPath, .. segments]);
        var full = Path.GetFullPath(combined).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var insideRoot = string.Equals(full, _rootFullPath, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(_rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        if (!insideRoot)
        {
            statusCode = HttpStatusCode.Forbidden;
            errorMessage = "禁止访问共享根目录以外的路径。";
            return false;
        }

        resolvedPath = full;
        statusCode = HttpStatusCode.OK;
        errorMessage = "";
        return true;
    }

    private static bool HasReparsePointInHierarchy(string targetPath, string? stopAtAncestor)
    {
        var current = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var stop = stopAtAncestor is null ? null : Path.GetFullPath(stopAtAncestor).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(current))
        {
            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
            if (stop is not null && string.Equals(current, stop, StringComparison.OrdinalIgnoreCase)) break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        return false;
    }

    private static void WriteDirectoryListing(HttpListenerResponse response, string rawPath, string directoryPath, bool headOnly)
    {
        var normalizedUrl = WebUtility.UrlDecode(rawPath);
        if (string.IsNullOrEmpty(normalizedUrl) || !normalizedUrl.StartsWith('/')) normalizedUrl = "/";
        if (!normalizedUrl.EndsWith('/')) normalizedUrl += "/";

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>目录列表 - ");
        sb.Append(WebUtility.HtmlEncode(normalizedUrl));
        sb.Append("</title></head><body><h1>目录列表：");
        sb.Append(WebUtility.HtmlEncode(normalizedUrl));
        sb.Append("</h1><ul>");

        var dirInfo = new DirectoryInfo(directoryPath);
        foreach (var entry in dirInfo.EnumerateFileSystemInfos().OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var isDir = entry is DirectoryInfo;
            var displayName = isDir ? entry.Name + "/" : entry.Name;
            var href = Uri.EscapeDataString(entry.Name) + (isDir ? "/" : "");
            sb.Append("<li><a href=\"");
            sb.Append(WebUtility.HtmlEncode(href));
            sb.Append("\">");
            sb.Append(WebUtility.HtmlEncode(displayName));
            sb.Append("</a></li>");
        }
        sb.Append("</ul></body></html>");

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        response.StatusCode = (int)HttpStatusCode.OK;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        if (!headOnly) response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteError(HttpListenerResponse response, HttpStatusCode statusCode, string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        response.StatusCode = (int)statusCode;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _listener.Close(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        _cts.Dispose();
    }
}
