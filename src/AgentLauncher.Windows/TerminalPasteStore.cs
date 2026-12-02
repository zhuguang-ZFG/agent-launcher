using System.Globalization;

namespace AgentLauncher.Windows;

// 终端剪贴板截图落盘管理：将剪贴板位图生成的 PNG 写入受控临时目录，并有界清理过期/超量历史截图。
public static class TerminalPasteStore
{
    public const int MaxRetainedFiles = 100;
    public static readonly TimeSpan MaxRetentionAge = TimeSpan.FromDays(7);

    public static string DefaultDirectory => Path.Combine(Path.GetTempPath(), "AgentLauncher-pastes");

    public static string SavePngBytes(ReadOnlySpan<byte> pngBytes, string? directory = null, DateTimeOffset? now = null)
    {
        if (pngBytes.IsEmpty) throw new ArgumentException("剪贴板图片内容为空。", nameof(pngBytes));
        var root = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        var timestamp = now ?? DateTimeOffset.Now;
        var tempPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(pngBytes);
            File.SetLastWriteTimeUtc(tempPath, timestamp.UtcDateTime);
            for (var candidate = timestamp; ; candidate = candidate.AddMilliseconds(1))
            {
                var fullPath = Path.Combine(root, candidate.ToString("'paste-'yyyyMMdd-HHmmss-fff'.png'", CultureInfo.InvariantCulture));
                try { File.Move(tempPath, fullPath); }
                catch (IOException) when (File.Exists(fullPath)) { continue; }
                PruneOldPastes(root, timestamp, MaxRetainedFiles - 1, Path.GetFileName(fullPath));
                return fullPath;
            }
        }
        finally { File.Delete(tempPath); }
    }

    private static void PruneOldPastes(string directory, DateTimeOffset now, int keepLatest, string newest)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var files = new DirectoryInfo(directory)
                .GetFiles("paste-*.png", SearchOption.TopDirectoryOnly)
                .Where(file => IsPasteFile(file.Name) && !string.Equals(file.Name, newest, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .ToArray();
            var cutoffUtc = now.UtcDateTime - MaxRetentionAge;
            for (var index = 0; index < files.Length; index++)
            {
                if (index >= Math.Max(0, keepLatest) || files[index].LastWriteTimeUtc < cutoffUtc)
                {
                    try { files[index].Delete(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsPasteFile(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        // Earlier preview names also included a six-digit hex suffix.
        return (stem.Length == 25 || stem.Length == 32 && stem[25] == '-' && stem[26..].All(Uri.IsHexDigit))
            && DateTime.TryParseExact(stem.AsSpan(6, 19), "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }
}
