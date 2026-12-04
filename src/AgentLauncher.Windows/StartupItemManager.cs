using System.Security.Cryptography;
using System.Text;
using System.ComponentModel;
using System.Runtime.InteropServices;
using AgentLauncher.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

public sealed record StartupRunValue(string Command, RegistryValueKind Kind);

public interface IStartupRunStore
{
    IReadOnlyDictionary<string, StartupRunValue> ReadActive();
    IReadOnlyDictionary<string, StartupRunValue> ReadBackups();
    void SaveBackup(string name, StartupRunValue value);
    void RemoveActive(string name);
    void RestoreActive(string name, StartupRunValue value);
    void RemoveBackup(string name);
}

public sealed class StartupItemManager
{
    public const string CurrentUserRunLocation = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string recordsPath;
    private readonly string[] startupFolders;
    private readonly IStartupRunStore runStore;

    public StartupItemManager(string recordsPath, IReadOnlyList<string> startupFolders, IStartupRunStore runStore)
    {
        if (!Path.IsPathFullyQualified(recordsPath) || startupFolders.Any(path => !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("启动项记录和目录必须使用绝对路径。");
        this.recordsPath = Path.GetFullPath(recordsPath);
        this.startupFolders = startupFolders.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
        this.runStore = runStore;
    }

    public static StartupItemManager CreateDefault() => new(Path.Combine(Store.Root, "disabled-startup-files.json"),
        new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) }
            .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray(), new RegistryStartupRunStore());

    public bool Disable(StartupEntryInfo item, out string message)
    {
        try
        {
            WithLock(() =>
            {
                if (item.Location.Equals(CurrentUserRunLocation, StringComparison.OrdinalIgnoreCase))
                {
                    if (!runStore.ReadActive().TryGetValue(item.Name, out var value)
                        || item.Command != value.Command && (value.Kind != RegistryValueKind.ExpandString || item.Command != Environment.ExpandEnvironmentVariables(value.Command)))
                        throw new InvalidDataException("启动项内容已变化，请重新检查后再禁用。");
                    if (runStore.ReadBackups().TryGetValue(item.Name, out var previous) && previous != value)
                        throw new InvalidDataException("同名启动项已有不同备份，保留两者并停止操作。");
                    runStore.SaveBackup(item.Name, value);
                    if (!runStore.ReadActive().TryGetValue(item.Name, out var latest) || latest != value)
                        throw new InvalidDataException("启动项在备份后发生变化，未删除当前项。");
                    runStore.RemoveActive(item.Name);
                    return;
                }

                var path = ValidateStartupFile(item.Location);
                var disabledPath = path + ".disabled";
                RejectReparse(disabledPath);
                if (File.Exists(disabledPath) || Directory.Exists(disabledPath))
                    throw new InvalidDataException("同名 .disabled 文件已存在，保留原文件与备份。");
                var state = LoadRecords();
                if (state.Files.Any(record => record.OriginalPath.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("此启动项已有未完成的恢复记录，请先核对备份。");
                using var source = OpenForRename(path);
                var record = new StartupFileBackup(path, disabledPath, Convert.ToHexString(SHA256.HashData(source)), Identity(source));
                state.Files.Add(record);
                SaveRecords(state); // Persist ownership before the move so an interrupted disable remains recoverable.
                RenameByHandle(source.SafeFileHandle, disabledPath);
            });
            message = $"已禁用启动项「{item.Name}」，可从本程序备份恢复。";
            return true;
        }
        catch (Exception error) when (Expected(error))
        {
            message = $"未禁用启动项「{item.Name}」：{error.Message}";
            return false;
        }
    }

    public int Restore(out string message)
    {
        var restored = 0;
        var failures = new List<string>();
        try
        {
            WithLock(() =>
            {
                try
                {
                    foreach (var (name, value) in runStore.ReadBackups())
                    {
                        try
                        {
                            if (runStore.ReadActive().TryGetValue(name, out var active))
                            {
                                if (active != value) throw new InvalidDataException("当前 Run 项已存在，未覆盖；备份已保留。");
                                runStore.RemoveBackup(name); // Finish cleanup after a previously completed restoration, without writing Run.
                                continue;
                            }
                            runStore.RestoreActive(name, value);
                            restored++;
                            try { runStore.RemoveBackup(name); }
                            catch (Exception error) when (Expected(error)) { failures.Add($"{name}：启动项已恢复，但备份清理失败：{error.Message}"); }
                        }
                        catch (Exception error) when (Expected(error)) { failures.Add($"{name}：{error.Message}"); }
                    }
                }
                catch (Exception error) when (Expected(error)) { failures.Add("读取启动项注册表备份失败：" + error.Message); }

                var state = LoadRecords();
                foreach (var record in state.Files.ToArray())
                {
                    try
                    {
                        ValidateStartupFile(record.OriginalPath);
                        RejectReparse(record.DisabledPath);
                        if (File.Exists(record.OriginalPath) || Directory.Exists(record.OriginalPath))
                        {
                            if (File.Exists(record.DisabledPath) || Directory.Exists(record.DisabledPath)
                                || !File.Exists(record.OriginalPath) || !MatchesBackup(record.OriginalPath, record))
                                throw new InvalidDataException("原路径已有文件，未覆盖；备份已保留。");
                            // The file was restored before the last record write, or disable never moved it.
                        }
                        else
                        {
                            using var source = OpenForRename(record.DisabledPath);
                            if (Identity(source) != record.FileIdentity || Convert.ToHexString(SHA256.HashData(source)) != record.Sha256)
                                throw new InvalidDataException("备份身份或内容已被外部修改，停止恢复。");
                            RenameByHandle(source.SafeFileHandle, record.OriginalPath);
                            restored++;
                        }
                        state.Files.Remove(record);
                        SaveRecords(state);
                    }
                    catch (Exception error) when (Expected(error)) { failures.Add($"{record.OriginalPath}：{error.Message}"); }
                }
            });
        }
        catch (Exception error) when (Expected(error)) { failures.Add("读取或保存启动文件备份记录失败：" + error.Message); }
        message = $"已恢复 {restored} 项。" + (failures.Count == 0 ? "仅处理本程序备份的启动项。" : $"另有 {failures.Count} 项未完成：\n" + string.Join("\n", failures));
        return restored;
    }

    private StartupFileState LoadRecords()
    {
        RejectReparse(recordsPath);
        RejectReparse(recordsPath + ".bak");
        if (!File.Exists(recordsPath))
        {
            if (File.Exists(recordsPath + ".bak")) throw new InvalidDataException("启动文件备份主记录缺失，请先核对备份。");
            return new();
        }
        var state = Store.Read<StartupFileState>(recordsPath) ?? throw new InvalidDataException("启动文件备份记录为空。");
        if (state.SchemaVersion != 1 || state.Files is null || state.Files.Count > 1000
            || state.Files.Any(record => record is null || string.IsNullOrWhiteSpace(record.OriginalPath)
                || record.DisabledPath != record.OriginalPath + ".disabled" || record.Sha256 is null || record.Sha256.Length != 64 || record.Sha256.Any(c => !Uri.IsHexDigit(c))
                || record.FileIdentity is null || record.FileIdentity.Length != 40 || record.FileIdentity.Any(c => !Uri.IsHexDigit(c)))
            || state.Files.Select(record => record.OriginalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Files.Count)
            throw new InvalidDataException("启动文件备份记录格式无效，停止修改。");
        foreach (var record in state.Files) ValidateStartupFile(record.OriginalPath);
        return state;
    }

    private void SaveRecords(StartupFileState state)
    {
        if (state.Files.Count > 1000) throw new InvalidDataException("启动文件备份记录已达上限。");
        RejectReparse(recordsPath);
        RejectReparse(recordsPath + ".bak");
        Store.Save(recordsPath, state);
    }

    private string ValidateStartupFile(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("启动文件路径无效。");
        var full = Path.GetFullPath(path);
        if (!startupFolders.Contains(Path.GetDirectoryName(full), StringComparer.OrdinalIgnoreCase)
            || full.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("目标不是本次管理的启动目录文件。");
        RejectReparse(full);
        return full;
    }

    private void WithLock(Action action)
    {
        var name = "Local\\AgentLauncher-startup-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recordsPath.ToUpperInvariant())));
        using var mutex = new Mutex(false, name);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException("另一个启动项操作尚未完成，请稍后重试。");
            action();
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    private static bool MatchesBackup(string path, StartupFileBackup record)
    {
        using var file = OpenForRename(path);
        return Identity(file) == record.FileIdentity && Convert.ToHexString(SHA256.HashData(file)) == record.Sha256;
    }
    private static FileStream OpenForRename(string path)
    {
        var handle = Native.CreateFile(path, 0x80010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) { var code = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(code); }
        try
        {
            var stream = new FileStream(handle, FileAccess.Read);
            try { _ = Identity(stream); return stream; } catch { stream.Dispose(); throw; }
        }
        catch { handle.Dispose(); throw; }
    }
    private static string Identity(FileStream stream)
    {
        Native.Check(Native.GetFileInformationByHandle(stream.SafeFileHandle, out var info));
        if ((info.Attributes & ((uint)FileAttributes.Directory | (uint)FileAttributes.ReparsePoint)) != 0 || info.Links != 1)
            throw new InvalidDataException("启动备份不是独立的普通文件。");
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}{info.Created.dwHighDateTime:X8}{info.Created.dwLowDateTime:X8}";
    }
    private static void RenameByHandle(SafeFileHandle handle, string target)
    {
        RejectReparse(target);
        var bytes = Encoding.Unicode.GetBytes(target);
        var lengthOffset = (IntPtr.Size == 8 ? 8 : 4) + IntPtr.Size;
        var nameOffset = lengthOffset + 4;
        var size = nameOffset + bytes.Length + sizeof(char);
        var info = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, info, size); // ReplaceIfExists=false and RootDirectory=null.
            Marshal.WriteInt32(info, lengthOffset, bytes.Length);
            Marshal.Copy(bytes, 0, IntPtr.Add(info, nameOffset), bytes.Length);
            Native.Check(SetFileInformationByHandle(handle, 3, info, (uint)size));
        }
        finally { Marshal.FreeHGlobal(info); }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, IntPtr information, uint size);
    private static void RejectReparse(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("启动项路径包含重解析点，停止操作。"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    private static bool Expected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or System.Text.Json.JsonException or ArgumentException or System.ComponentModel.Win32Exception;

    public sealed record StartupFileBackup(string OriginalPath, string DisabledPath, string Sha256, string FileIdentity);
    public sealed class StartupFileState
    {
        [System.Text.Json.Serialization.JsonRequired]
        public int SchemaVersion { get; set; } = 1;
        [System.Text.Json.Serialization.JsonRequired]
        public List<StartupFileBackup> Files { get; set; } = [];
    }
}

internal sealed class RegistryStartupRunStore : IStartupRunStore
{
    private const string ActivePath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string BackupPath = @"Software\AgentLauncher\DisabledStartupRun";
    public IReadOnlyDictionary<string, StartupRunValue> ReadActive() => Read(ActivePath);
    public IReadOnlyDictionary<string, StartupRunValue> ReadBackups() => Read(BackupPath);
    private static IReadOnlyDictionary<string, StartupRunValue> Read(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        var values = new Dictionary<string, StartupRunValue>(StringComparer.OrdinalIgnoreCase);
        if (key is null) return values;
        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)
                || key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command)
                throw new InvalidDataException("启动项包含不支持的注册表值类型。");
            values.Add(name, new(command, kind));
        }
        return values;
    }
    public void SaveBackup(string name, StartupRunValue value) { using var key = Registry.CurrentUser.CreateSubKey(BackupPath); key.SetValue(name, value.Command, value.Kind); }
    public void RemoveActive(string name) { using var key = Registry.CurrentUser.OpenSubKey(ActivePath, writable: true); if (key is null) throw new IOException("启动项注册表不存在。"); key.DeleteValue(name); }
    public void RestoreActive(string name, StartupRunValue value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ActivePath);
        if (key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) throw new IOException("当前 Run 项已存在，未覆盖。");
        key.SetValue(name, value.Command, value.Kind);
    }
    public void RemoveBackup(string name) { using var key = Registry.CurrentUser.OpenSubKey(BackupPath, writable: true); if (key is null) throw new IOException("启动项备份注册表不存在。"); key.DeleteValue(name); }
}
