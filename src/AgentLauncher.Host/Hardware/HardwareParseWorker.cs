using System.Diagnostics;
using System.Text;

namespace AgentLauncher.Host.Hardware;

/// <summary>
/// Controlled E17 parse worker boundary: spawn the packaged Node worker for one
/// request file, bound its output, and forward its single JSON result. The worker
/// itself returns structured rejections; a crash, timeout or oversized output is
/// reported here as a distinct failure instead of being parsed as data.
/// </summary>
internal static class HardwareParseWorker
{
    private const int MaxStdoutBytes = 16 * 1024 * 1024;
    private const int MaxStderrBytes = 64 * 1024;
    private const int TimeoutMilliseconds = 60_000;

    internal static int Run(string[] args)
    {
        string? requestPath = null;
        for (var index = 2; index < args.Length; index++)
        {
            if (args[index] == "--request" && index + 1 < args.Length && requestPath is null)
            {
                requestPath = args[++index];
                continue;
            }
            Console.Error.WriteLine($"未知、重复或缺少取值的选项：{args[index]}。");
            return 2;
        }
        if (requestPath is null || !Path.IsPathFullyQualified(requestPath) || !File.Exists(requestPath))
        {
            Console.Error.WriteLine("--request 必须是已存在的绝对文件路径。");
            return 2;
        }
        var runtime = AppContext.BaseDirectory;
        var node = Path.Combine(runtime, "node.exe");
        var worker = Path.Combine(runtime, "packages", "embedded-tools", "src", "hardware-context", "parse-worker.js");
        if (!File.Exists(node) || !File.Exists(worker))
        {
            Console.Error.WriteLine("产品包缺少受控解析 worker（runtime/node.exe 或 parse-worker.js）。");
            return 4;
        }
        var info = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(worker);
        info.ArgumentList.Add(requestPath);
        using var child = Process.Start(info);
        if (child is null)
        {
            Console.Error.WriteLine("解析 worker 无法启动。");
            return 5;
        }
        var stdout = DrainAsync(child.StandardOutput, MaxStdoutBytes);
        var stderr = DrainAsync(child.StandardError, MaxStderrBytes);
        if (!child.WaitForExit(TimeoutMilliseconds))
        {
            try { child.Kill(entireProcessTree: true); } catch { /* already gone */ }
            Console.Error.WriteLine("解析 worker 超时，已终止。");
            return 5;
        }
        // The worker can exit while a descendant still holds the inherited stdout/stderr
        // handles; an unbounded drain would bypass the timeout above.
        if (!Task.WaitAll([stdout, stderr], TimeoutMilliseconds))
        {
            try { child.Kill(entireProcessTree: true); } catch { /* already gone */ }
            Console.Error.WriteLine("解析 worker 输出通道未在限定时间内关闭。");
            return 5;
        }
        var (output, stdoutExceeded) = stdout.GetAwaiter().GetResult();
        var (error, stderrExceeded) = stderr.GetAwaiter().GetResult();
        if (stdoutExceeded || stderrExceeded)
        {
            try { child.Kill(entireProcessTree: true); } catch { /* already gone */ }
            Console.Error.WriteLine("解析 worker 输出超出上限。");
            return 5;
        }
        if (child.ExitCode is not (0 or 2))
        {
            if (error.Length > 0) Console.Error.Write(error);
            Console.Error.WriteLine($"解析 worker 异常退出（{child.ExitCode}），结果不可用。");
            return 5;
        }
        if (error.Length > 0) Console.Error.Write(error);
        Console.Write(output);
        return child.ExitCode;
    }

    /// <summary>Read one pipe up to a hard byte budget instead of buffering without limit.</summary>
    private static async Task<(string Text, bool Exceeded)> DrainAsync(StreamReader reader, int maxBytes)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        var bytes = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read == 0) return (text.ToString(), false);
            var chunk = new string(buffer, 0, read);
            bytes += Encoding.UTF8.GetByteCount(chunk);
            if (bytes > maxBytes) return (text.ToString(), true);
            text.Append(chunk);
        }
    }
}
