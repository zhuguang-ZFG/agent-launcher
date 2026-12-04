using System.Security.Cryptography;
using System.Text;

namespace AgentLauncher.Windows;

public static class HardwareContextInjector
{
    public const string StartMarker = "<!-- AGENT_LAUNCHER_HARDWARE:START -->";
    public const string EndMarker = "<!-- AGENT_LAUNCHER_HARDWARE:END -->";

    public static string InjectToProjectRuleFile(string projectDirectory, string targetFileName, string hardwarePinoutMarkdown)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || projectDirectory.Contains('\0'))
            throw new ArgumentException("项目目录路径无效。", nameof(projectDirectory));

        if (targetFileName is not ("CLAUDE.md" or "AGENTS.md"))
            throw new ArgumentException("仅支持注入到 CLAUDE.md 或 AGENTS.md。", nameof(targetFileName));

        ArgumentNullException.ThrowIfNull(hardwarePinoutMarkdown);

        var fullDirectory = Path.GetFullPath(projectDirectory);
        if (!Directory.Exists(fullDirectory))
            throw new DirectoryNotFoundException($"项目目录不存在：{fullDirectory}");

        RejectReparsePoint(fullDirectory);

        var targetPath = Path.GetFullPath(Path.Combine(fullDirectory, targetFileName));
        var expectedParent = Path.GetFullPath(Path.GetDirectoryName(targetPath)!);
        if (!string.Equals(expectedParent, fullDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("目标文件路径超出项目目录边界。", nameof(targetFileName));

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\AgentLauncher-hw-" + key);
        bool owned;
        try { owned = mutex.WaitOne(2000); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("目标规则文件正在被其他进程写入，请稍后重试。");

        try
        {
            RejectReparsePoint(fullDirectory);
            if (File.Exists(targetPath))
                RejectReparsePoint(targetPath);

            var block = BuildMarkedBlock(hardwarePinoutMarkdown);
            string updatedContent;
            if (File.Exists(targetPath))
            {
                var existing = File.ReadAllText(targetPath, Encoding.UTF8);
                updatedContent = MergeContent(existing, block);
            }
            else
            {
                updatedContent = block + Environment.NewLine;
            }

            WriteAtomicUtf8(targetPath, updatedContent);
            return targetPath;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static string BuildMarkedBlock(string hardwarePinoutMarkdown)
    {
        var body = hardwarePinoutMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var nl = Environment.NewLine;
        return body.Length == 0
            ? $"{StartMarker}{nl}{EndMarker}"
            : $"{StartMarker}{nl}{body.Replace("\n", nl, StringComparison.Ordinal)}{nl}{EndMarker}";
    }

    private static string MergeContent(string existing, string block)
    {
        var startIndex = existing.IndexOf(StartMarker, StringComparison.Ordinal);
        var endIndex = existing.IndexOf(EndMarker, StringComparison.Ordinal);

        if (startIndex >= 0 || endIndex >= 0)
        {
            if (startIndex < 0 || endIndex < 0 || endIndex < startIndex)
                throw new InvalidDataException("目标文件中的硬件上下文标记块不完整，请先修复后重试。");

            var afterEnd = endIndex + EndMarker.Length;
            return string.Concat(existing.AsSpan(0, startIndex), block, existing.AsSpan(afterEnd));
        }

        if (string.IsNullOrEmpty(existing))
            return block + Environment.NewLine;

        var separator = existing.EndsWith("\r\n\r\n", StringComparison.Ordinal) || existing.EndsWith("\n\n", StringComparison.Ordinal)
            ? ""
            : existing.EndsWith('\n') || existing.EndsWith('\r')
                ? Environment.NewLine
                : Environment.NewLine + Environment.NewLine;

        return existing + separator + block + Environment.NewLine;
    }

    private static void RejectReparsePoint(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"检测到重解析点（符号链接或目录联接），已拒绝访问：{path}");
    }

    private static void WriteAtomicUtf8(string targetPath, string content)
    {
        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(targetPath))
                        File.Replace(tempPath, targetPath, targetPath + ".bak");
                    else
                        File.Move(tempPath, targetPath);
                    break;
                }
                catch (IOException e) when (attempt < 5 && (e.HResult & 0xffff) is 32 or 33)
                {
                    Thread.Sleep(10);
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}
