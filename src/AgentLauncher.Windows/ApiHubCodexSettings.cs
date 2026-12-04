using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

public sealed class HubCodexConfigPreview : IDisposable
{
    private readonly object sync = new();
    private readonly Guid owner;
    private byte[]? candidate;
    internal string TargetPath { get; }
    internal string EvidenceFingerprint { get; }
    internal string CandidateHash { get; }
    public string ProfilePath => TargetPath;
    public string Summary { get; }

    internal HubCodexConfigPreview(Guid owner, string targetPath, string evidenceFingerprint, byte[] candidate)
    {
        this.owner = owner;
        TargetPath = targetPath;
        EvidenceFingerprint = evidenceFingerprint;
        this.candidate = candidate;
        CandidateHash = ApiHubCodexSettings.Hash(candidate);
        var profileName = Path.GetFileName(targetPath)[..^".config.toml".Length];
        Summary = $"将新建 Codex 命名 profile：{Path.GetFileName(targetPath)}。不会覆盖已有文件；TOML 只引用环境变量名，不包含密钥值。使用时通过 --profile {profileName} 选择。";
    }

    internal byte[] TakeCandidate(Guid expectedOwner)
    {
        lock (sync)
        {
            if (owner != expectedOwner || candidate is null) throw new InvalidDataException("Codex profile 预览已取消、使用或失效。");
            var result = candidate;
            candidate = null;
            return result;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (candidate is not null) CryptographicOperations.ZeroMemory(candidate);
            candidate = null;
        }
    }
}

public sealed record HubCodexConfigStatus(string State, string Message, bool CanRestore);

/// <summary>Creates only named Codex profiles, retaining authenticated ownership evidence outside CODEX_HOME.</summary>
public sealed class ApiHubCodexSettings
{
    private const int MaximumCandidateBytes = 64 * 1024;
    private const int MaximumEvidenceBytes = 32 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string evidenceRoot;
    private readonly string codexHome;
    private readonly ApiHubStore protector;
    private readonly Guid owner = Guid.NewGuid();

    internal Action<string>? FaultInjector { get; set; }

    public ApiHubCodexSettings(string evidenceRoot, string codexHome)
    {
        if (!Path.IsPathFullyQualified(evidenceRoot) || !Path.IsPathFullyQualified(codexHome))
            throw new InvalidDataException("请明确选择管理记录目录与 CODEX_HOME 的绝对路径。");
        this.evidenceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceRoot));
        this.codexHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
        if (IsSameOrChild(this.evidenceRoot, this.codexHome) || IsSameOrChild(this.codexHome, this.evidenceRoot))
            throw new InvalidDataException("Codex profile 管理记录必须存放在 CODEX_HOME 之外。");
        protector = new ApiHubStore(this.evidenceRoot);
    }

    /// <summary>Previews without writing files or creating directories.</summary>
    public HubCodexConfigPreview Preview(string profileName, byte[] candidate) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var targetPath = GetTargetPath(profileName);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, profileName);
            using var target = OpenClientFile(targetPath, deleteAccess: false);
            if (target is not null || evidence is not null && evidence.State != "Restored")
                throw new InvalidDataException("目标 profile 已存在或有未完成事务，请先检查状态。");
            if (candidate.Length is 0 or > MaximumCandidateBytes) throw new InvalidDataException("Codex profile 候选大小无效。");
            _ = StrictUtf8.GetCharCount(candidate);
            return new HubCodexConfigPreview(owner, targetPath, EvidenceFingerprint(targetPath), candidate.ToArray());
        });
    });

    /// <summary>Publishes the same staged Windows file handle without replacing a destination.</summary>
    public void Apply(HubCodexConfigPreview preview) => Guard(() =>
    {
        ArgumentNullException.ThrowIfNull(preview);
        var candidate = preview.TakeCandidate(owner);
        try
        {
            return WithLock(preview.TargetPath, () =>
            {
                var targetPath = preview.TargetPath;
                ValidatePaths(targetPath);
                var profileName = GetProfileName(targetPath);
                var latest = ReadEvidence(targetPath, profileName);
                using (var target = OpenClientFile(targetPath, deleteAccess: false))
                {
                    if (target is not null || preview.EvidenceFingerprint != EvidenceFingerprint(targetPath)
                        || latest is not null && latest.State != "Restored")
                        throw new InvalidDataException("预览后的文件或管理记录已改变，请重新预览。");
                }

                Directory.CreateDirectory(codexHome);
                var tempPath = targetPath + ".agent-launcher-" + Guid.NewGuid().ToString("N") + ".tmp";
                ValidatePaths(targetPath, tempPath);
                using var staged = OpenClientFile(tempPath, deleteAccess: true, create: true)!;
                staged.Write(candidate);
                staged.Flush(true);
                var evidence = new Evidence
                {
                    ProfileName = profileName, TargetPath = targetPath, State = "Prepared", TempPath = tempPath,
                    CandidateHash = preview.CandidateHash, FileIdentity = Identity(staged), RestorePath = ""
                };
                RequireMatches(staged, evidence);
#if INTEGRATION_TESTS
                FaultInjector?.Invoke("StageWritten");
#endif
                // Ownership is durable before publish. A failure before this point leaves an untracked temp untouched.
                WriteEvidence(evidence);
#if INTEGRATION_TESTS
                FaultInjector?.Invoke("Prepared");
#endif
                ValidatePaths(targetPath, tempPath);
                RenameByHandle(staged.SafeFileHandle, targetPath);
#if INTEGRATION_TESTS
                FaultInjector?.Invoke("Published");
#endif
                evidence.State = "Applied";
                WriteEvidence(evidence);
                return true;
            });
        }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    });

    public HubCodexConfigStatus Inspect(string profileName)
    {
        try
        {
            var targetPath = GetTargetPath(profileName);
            return WithLock(targetPath, () =>
            {
                ValidatePaths(targetPath);
                var evidence = ReadEvidence(targetPath, profileName);
                using var target = OpenClientFile(targetPath, deleteAccess: false);
                if (evidence is null)
                    return target is null ? Status("None", "尚未创建此 Codex profile。", false) : Blocked();
                if (evidence.State == "Restored")
                    return target is null ? Status("Restored", "已移除 Agent Launcher 创建的 Codex profile。", false) : Blocked();
                if (evidence.State == "Restoring")
                {
                    if (evidence.RestorePath == targetPath)
                    {
                        if (target is not null) RequireMatches(target, evidence);
                    }
                    else
                    {
                        if (target is not null) return Blocked();
                        ValidatePaths(targetPath, evidence.TempPath);
                        using var pending = OpenClientFile(evidence.TempPath, deleteAccess: false);
                        if (pending is not null) RequireMatches(pending, evidence);
                    }
                    return Status("Restoring", "上次恢复曾中断，可继续核对并完成恢复。", true);
                }
                if (target is not null)
                {
                    RequireMatches(target, evidence);
                    return Status(evidence.State, "profile 的文件身份与内容均匹配，可安全恢复。", true);
                }
                if (evidence.State != "Prepared") return Blocked();
                ValidatePaths(targetPath, evidence.TempPath);
                using var staged = OpenClientFile(evidence.TempPath, deleteAccess: false);
                if (staged is not null) RequireMatches(staged, evidence);
                return Status("Prepared", "创建曾中断，可核对并清理已证明属于本事务的临时文件。", true);
            });
        }
        catch (Exception error) when (IsExpected(error)) { return Blocked(); }
    }

    public void RequireAppliedCandidate(string profileName, byte[] candidate)
    {
        var targetPath = GetTargetPath(profileName);
        WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, profileName);
            using var target = OpenClientFile(targetPath, deleteAccess: false);
            if (target is null || evidence is null || evidence.State != "Applied" || evidence.CandidateHash != Hash(candidate))
                throw new InvalidDataException("已应用的 Codex profile 与当前模板不一致。请恢复旧文件，再预览应用当前配置。");
            RequireMatches(target, evidence);
            return true;
        });
    }

    /// <summary>Validates identity and content, records intent, then deletes through the same locked handle.</summary>
    public void Restore(string profileName) => Guard(() =>
    {
        var targetPath = GetTargetPath(profileName);
        return WithLock(targetPath, () =>
        {
            ValidatePaths(targetPath);
            var evidence = ReadEvidence(targetPath, profileName) ?? throw new InvalidDataException("缺少 Codex profile 的管理证据。");
            var deletePath = targetPath;
            if (evidence.State == "Restoring") deletePath = evidence.RestorePath;
            else
            {
                using var target = OpenClientFile(targetPath, deleteAccess: false);
                if (evidence.State == "Restored")
                {
                    if (target is not null) throw new InvalidDataException("原目标路径出现了外部文件。");
                    return true;
                }
                if (target is null)
                {
                    if (evidence.State != "Prepared") throw new InvalidDataException("已应用的 profile 已从外部移除。");
                    deletePath = evidence.TempPath;
                }
            }

            if (deletePath != targetPath)
            {
                ValidatePaths(targetPath, deletePath);
                using var target = OpenClientFile(targetPath, deleteAccess: false);
                if (target is not null) throw new InvalidDataException("目标路径已出现外部文件，停止恢复。");
            }
            using (var deleting = OpenClientFile(deletePath, deleteAccess: true))
            {
                if (deleting is not null)
                {
                    RequireMatches(deleting, evidence);
#if INTEGRATION_TESTS
                    FaultInjector?.Invoke("RestoreValidated");
#endif
                    evidence.State = "Restoring";
                    evidence.RestorePath = deletePath;
                    WriteEvidence(evidence);
#if INTEGRATION_TESTS
                    FaultInjector?.Invoke("RestoreIntentWritten");
#endif
                    DeleteByHandle(deleting.SafeFileHandle);
                }
                else if (evidence.State != "Restoring" && !(evidence.State == "Prepared" && deletePath == evidence.TempPath))
                    throw new InvalidDataException("待恢复文件已从外部移除。");
            }
#if INTEGRATION_TESTS
            FaultInjector?.Invoke("RestoreDeleted");
#endif
            // A resumed Restoring + missing path completes here without deleting any other path.
            using (var target = OpenClientFile(targetPath, deleteAccess: false))
                if (target is not null) throw new InvalidDataException("恢复期间目标路径出现了外部文件。");
            evidence.State = "Restored";
            WriteEvidence(evidence);
            return true;
        });
    });

    private string GetTargetPath(string profileName)
    {
        var path = Path.GetFullPath(Path.Combine(codexHome, ApiHubCodexProfile.GetFileName(profileName)));
        if (!string.Equals(Path.GetDirectoryName(path), codexHome, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Codex profile 目标超出了 CODEX_HOME。");
        return path;
    }

    private Evidence? ReadEvidence(string targetPath, string profileName)
    {
        var bytes = ReadBounded(GetEvidencePath(targetPath), MaximumEvidenceBytes);
        if (bytes is null) return null;
        try
        {
            var envelope = Deserialize<Envelope>(bytes);
            if (envelope.SchemaVersion != 2 || envelope.TargetPath != targetPath
                || envelope.ProtectedPayload is not { Length: > 0 and <= 24 * 1024 }) throw new InvalidDataException();
            var plaintext = StrictUtf8.GetBytes(protector.Unprotect(envelope.ProtectedPayload));
            try
            {
                var record = Deserialize<Evidence>(plaintext);
                if (record.ProfileName != profileName || record.TargetPath != targetPath
                    || record.State is not ("Prepared" or "Applied" or "Restoring" or "Restored")
                    || !ValidHex(record.CandidateHash, 64) || !ValidHex(record.FileIdentity, 40)
                    || !IsValidTempPath(targetPath, record.TempPath) || record.RestorePath is null
                    || record.State is "Prepared" or "Applied" && record.RestorePath.Length != 0
                    || record.State == "Restoring" && record.RestorePath != targetPath && record.RestorePath != record.TempPath
                    || record.State == "Restored" && record.RestorePath.Length != 0 && record.RestorePath != targetPath && record.RestorePath != record.TempPath)
                    throw new InvalidDataException();
                return record;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void WriteEvidence(Evidence evidence)
    {
        var path = GetEvidencePath(evidence.TargetPath);
        ValidatePaths(evidence.TargetPath);
        Directory.CreateDirectory(evidenceRoot);
        ValidatePaths(evidence.TargetPath);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(evidence, Store.Json);
        string protectedPayload;
        try { protectedPayload = protector.Protect(StrictUtf8.GetString(plaintext)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope { SchemaVersion = 2, TargetPath = evidence.TargetPath, ProtectedPayload = protectedPayload }, Store.Json);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (bytes.Length > MaximumEvidenceBytes) throw new InvalidDataException();
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            ValidatePaths(evidence.TargetPath);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            // A failed journal write keeps its temp as diagnostic evidence; client files are never cleaned by path.
        }
    }

    private static FileStream? OpenClientFile(string path, bool deleteAccess, bool create = false)
    {
        const uint genericRead = 0x80000000;
        const uint genericWrite = 0x40000000;
        const uint delete = 0x00010000;
        const uint shareRead = 1;
        const uint openReparsePoint = 0x00200000;
        var access = genericRead | (deleteAccess ? delete : 0) | (create ? genericWrite : 0);
        var handle = CreateFile(path, access, shareRead, IntPtr.Zero, create ? 1U : 3U, openReparsePoint | (create ? 0x80000000U : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (!create && error is 2 or 3) return null;
            throw new Win32Exception(error);
        }
        try
        {
            _ = Identity(handle);
            return new FileStream(handle, create ? FileAccess.ReadWrite : FileAccess.Read, 4096, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    private static string Identity(FileStream stream) => Identity(stream.SafeFileHandle);
    private static string Identity(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & (0x10U | 0x40U | 0x400U)) != 0 || info.NumberOfLinks != 1 || (info.FileIndexHigh | info.FileIndexLow) == 0)
            throw new InvalidDataException("Codex profile 文件类型或身份无效。");
        return info.VolumeSerialNumber.ToString("X8") + info.FileIndexHigh.ToString("X8") + info.FileIndexLow.ToString("X8")
            + info.CreationTimeHigh.ToString("X8") + info.CreationTimeLow.ToString("X8");
    }

    private static void RequireMatches(FileStream stream, Evidence evidence)
    {
        if (Identity(stream) != evidence.FileIdentity || stream.Length is < 0 or > MaximumCandidateBytes) throw new InvalidDataException();
        stream.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        if (hash != evidence.CandidateHash) throw new InvalidDataException();
    }

    private static void RenameByHandle(SafeFileHandle handle, string targetPath)
    {
        var bytes = Encoding.Unicode.GetBytes(targetPath);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + 4;
        // Keep a UTF-16 terminator in the backing buffer as well. FileNameLength remains
        // the exact byte count, while this also accommodates implementations that inspect
        // the trailing WCHAR when validating FILE_RENAME_INFO.
        var size = nameOffset + bytes.Length + sizeof(char);
        var info = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, info, size);
            // FILE_RENAME_INFO: ReplaceIfExists=false, RootDirectory=null, absolute filename.
            Marshal.WriteInt32(info, lengthOffset, bytes.Length);
            Marshal.Copy(bytes, 0, IntPtr.Add(info, nameOffset), bytes.Length);
            if (!SetFileInformationByHandle(handle, 3, info, (uint)size)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    private static void DeleteByHandle(SafeFileHandle handle)
    {
        var info = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(info, 1);
            if (!SetFileInformationByHandle(handle, 4, info, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    private string EvidenceFingerprint(string targetPath)
    {
        var bytes = ReadBounded(GetEvidencePath(targetPath), MaximumEvidenceBytes);
        try { return Hash(bytes); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }
    private string GetEvidencePath(string targetPath) => Path.Combine(evidenceRoot, "codex-profile-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())) + ".json");
    private static string GetProfileName(string targetPath) => Path.GetFileName(targetPath)[..^".config.toml".Length];
    private static bool IsValidTempPath(string targetPath, string? tempPath) => tempPath is not null
        && tempPath.StartsWith(targetPath + ".agent-launcher-", StringComparison.OrdinalIgnoreCase)
        && tempPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        && tempPath.Length == targetPath.Length + ".agent-launcher-".Length + 32 + ".tmp".Length
        && Guid.TryParseExact(tempPath[(targetPath.Length + ".agent-launcher-".Length)..^".tmp".Length], "N", out _);

    private void ValidatePaths(string targetPath, string? tempPath = null)
    {
        var paths = new List<string> { codexHome, targetPath, evidenceRoot, GetEvidencePath(targetPath) };
        if (tempPath is not null)
        {
            if (!IsValidTempPath(targetPath, tempPath)) throw new InvalidDataException();
            paths.Add(tempPath);
        }
        foreach (var path in paths)
        {
            for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
    }

    private static byte[]? ReadBounded(string path, int maximum)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maximum) throw new InvalidDataException();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static T Deserialize<T>(byte[] bytes) where T : class
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException();
        return document.RootElement.Deserialize<T>(Store.Json) ?? throw new InvalidDataException();
    }

    private static T WithLock<T>(string targetPath, Func<T> action)
    {
        using var mutex = new Mutex(false, @"Local\AgentLauncher-codex-profile-" + Hash(Encoding.UTF8.GetBytes(targetPath.ToUpperInvariant())));
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException();
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (IsExpected(error))
        {
            throw new InvalidDataException("Codex profile 操作无法安全完成：文件、预览或恢复证据已变化。请检查状态后重试，外部文件已保留。");
        }
    }
    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or CryptographicException or ArgumentException or FormatException or InvalidOperationException or Win32Exception;
    internal static string Hash(byte[]? bytes) => bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidHex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);
    private static HubCodexConfigStatus Status(string state, string message, bool canRestore) => new(state, message, canRestore);
    private static HubCodexConfigStatus Blocked() => Status("Blocked", "Codex profile 的文件身份、内容或管理证据无法安全核对；已保留原文件。", false);
    private static bool IsSameOrChild(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private sealed class Envelope
    {
        [JsonRequired] public int SchemaVersion { get; set; }
        [JsonRequired] public string TargetPath { get; set; } = "";
        [JsonRequired] public string ProtectedPayload { get; set; } = "";
    }
    private sealed class Evidence
    {
        [JsonRequired] public string ProfileName { get; set; } = "";
        [JsonRequired] public string TargetPath { get; set; } = "";
        [JsonRequired] public string State { get; set; } = "";
        [JsonRequired] public string CandidateHash { get; set; } = "";
        [JsonRequired] public string TempPath { get; set; } = "";
        [JsonRequired] public string FileIdentity { get; set; } = "";
        [JsonRequired] public string RestorePath { get; set; } = "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh,
            LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, IntPtr information, uint size);
}
