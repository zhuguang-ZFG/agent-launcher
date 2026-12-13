using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Credentials;

internal enum HostCredentialErrorCode
{
    CredentialInvalid,
    CredentialNotFound,
    CredentialRevoked,
    CredentialRevisionConflict,
    CredentialStoreCorrupt,
}

internal sealed class HostCredentialException(HostCredentialErrorCode code, string message) : Exception(message)
{
    internal HostCredentialErrorCode Code { get; } = code;
}

internal sealed record HostCredentialRef(string Id, string Provider, string PrincipalIdentity, int BindingRevision,
    string[] Scope, string StoreKind);
internal sealed record HostCredentialDescription(HostCredentialRef Ref, int SecretVersion, bool Revoked, string UpdatedAt);
internal sealed record HostResolvedCredential(HostCredentialRef Ref, int SecretVersion, byte[] Secret);

internal sealed class HostCredentialService
{
    private const string StoreKind = "host-protected";
    private const string EntropyText = "ChipDeck.HostCredentialService.v1";
    private const int CryptProtectUiForbidden = 0x1;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int MaximumSecretLength = 65_536;
    private static readonly JsonSerializerOptions MetadataJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly Regex NamePattern = new("\\A[a-z0-9][a-z0-9._-]{0,63}\\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Mutex _mutex;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<Guid> _idFactory;

    internal HostCredentialService(string directory, Func<DateTimeOffset>? now = null, Func<Guid>? idFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = CanonicalDirectory(directory);
        var mutexName = "Local\\ChipDeck.HostCredential." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_directory.ToUpperInvariant())))[..24];
        _mutex = new Mutex(initiallyOwned: false, mutexName);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _idFactory = idFactory ?? Guid.NewGuid;
    }

    internal static string DefaultDirectory => Path.Combine(
        ApplicationDataDirectory.Resolve(Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName)), "credentials");

    private static string CanonicalDirectory(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        try
        {
            Directory.CreateDirectory(full);
            using var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                (FileOptions)0x02000000);
            var buffer = new StringBuilder(32_768);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
                throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential directory identity is unavailable.");
            var resolved = buffer.ToString();
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) resolved = @"\\" + resolved[8..];
            else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
            return Path.TrimEndingDirectorySeparator(resolved);
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential directory is unavailable.");
        }
    }

    internal HostCredentialDescription Create(string provider, string principalIdentity, string[] scope, ReadOnlySpan<byte> secret)
    {
        ValidateFields(provider, principalIdentity, scope, secret);
        lock (_gate)
        {
            using var lease = Enter();
            EnsureDirectory();
            var generated = _idFactory();
            if (generated == Guid.Empty) throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential ID is invalid.");
            var id = generated.ToString("N");
            if (File.Exists(MetaPath(id)) || Directory.EnumerateFiles(_directory, id + ".*.secret").Any())
                throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential already exists.");
            var metadata = new Metadata(1, id, provider, principalIdentity, scope.ToArray(), 1, StoreKind, 1, false, Timestamp());
            var secretPath = SecretPath(metadata);
            var metaPath = MetaPath(id);
            EnsureTargetIsNotReparsePoint(secretPath);
            EnsureTargetIsNotReparsePoint(metaPath);
            if (File.Exists(metaPath) || Directory.EnumerateFiles(_directory, id + ".*.secret", SearchOption.TopDirectoryOnly).Any())
                throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential ID is already in use.");
            WriteProtected(secretPath, secret, SecretEntropy(metadata));
            try
            {
                WriteMetadata(metaPath, metadata);
            }
            catch
            {
                TryDelete(secretPath);
                throw;
            }
            return Describe(metadata);
        }
    }

    internal HostCredentialDescription Create(string provider, string principalIdentity, string[] scope, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return Create(provider, principalIdentity, scope, secret.AsSpan());
    }

    internal HostCredentialDescription Rotate(string id, int expectedBindingRevision, ReadOnlySpan<byte> secret)
    {
        ValidateSecret(secret);
        lock (_gate)
        {
            using var lease = Enter();
            var metadata = ReadMetadata(id);
            if (metadata.Revoked) throw Error(HostCredentialErrorCode.CredentialRevoked, "Credential is revoked.");
            if (expectedBindingRevision != metadata.BindingRevision)
                throw Error(HostCredentialErrorCode.CredentialRevisionConflict, "Credential binding revision does not match.");
            var updated = metadata with { SecretVersion = checked(metadata.SecretVersion + 1), UpdatedAt = Timestamp() };
            var newSecretPath = SecretPath(updated);
            EnsureTargetIsNotReparsePoint(newSecretPath);
            WriteProtected(newSecretPath, secret, SecretEntropy(updated));
            try
            {
                WriteMetadata(MetaPath(metadata.Id), updated);
            }
            catch
            {
                TryDelete(newSecretPath);
                throw;
            }
            DeleteSecretFiles(metadata.Id, exceptPath: newSecretPath);
            return Describe(updated);
        }
    }

    internal HostCredentialDescription Revoke(string id)
    {
        lock (_gate)
        {
            using var lease = Enter();
            var metadata = ReadMetadata(id);
            if (!metadata.Revoked)
            {
                metadata = metadata with { Revoked = true, UpdatedAt = Timestamp() };
                WriteMetadata(MetaPath(metadata.Id), metadata);
            }
            DeleteSecretFiles(metadata.Id);
            return Describe(metadata);
        }
    }

    internal HostCredentialDescription Describe(string id)
    {
        lock (_gate)
        {
            using var lease = Enter();
            return Describe(ReadMetadata(id));
        }
    }

    internal HostResolvedCredential Resolve(string id)
    {
        lock (_gate)
        {
            using var lease = Enter();
            var metadata = ReadMetadata(id);
            if (metadata.Revoked) throw Error(HostCredentialErrorCode.CredentialRevoked, "Credential is revoked.");
            var path = SecretPath(metadata);
            try
            {
                EnsureTargetIsNotReparsePoint(path);
                if (!File.Exists(path)) throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential secret is missing.");
                var protectedBytes = ReadFile(path);
                byte[]? secret = null;
                try
                {
                    secret = Unprotect(protectedBytes, SecretEntropy(metadata), HostCredentialErrorCode.CredentialStoreCorrupt);
                    if (secret.Length is < 1 or > MaximumSecretLength)
                        throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential secret is invalid.");
                    return new HostResolvedCredential(ToRef(metadata), metadata.SecretVersion, secret);
                }
                catch
                {
                    if (secret is not null) CryptographicOperations.ZeroMemory(secret);
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(protectedBytes);
                }
            }
            catch (HostCredentialException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential secret cannot be read.");
            }
        }
    }

    internal IReadOnlyList<HostCredentialDescription> List()
    {
        lock (_gate)
        {
            using var lease = Enter();
            EnsureDirectory();
            var result = new List<HostCredentialDescription>();
            try
            {
                foreach (var path in Directory.EnumerateFiles(_directory, "*.meta", SearchOption.TopDirectoryOnly))
                {
                    EnsureTargetIsNotReparsePoint(path);
                    var id = Path.GetFileNameWithoutExtension(path);
                    var metadata = ReadMetadataFile(path, id);
                    result.Add(Describe(metadata));
                }
            }
            catch (HostCredentialException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential metadata cannot be listed.");
            }
            result.Sort((left, right) => StringComparer.Ordinal.Compare(left.Ref.Id, right.Ref.Id));
            return result;
        }
    }

    private HostCredentialDescription Describe(Metadata metadata) =>
        new(ToRef(metadata), metadata.SecretVersion, metadata.Revoked, metadata.UpdatedAt);

    private static HostCredentialRef ToRef(Metadata metadata) => new(metadata.Id, metadata.Provider, metadata.PrincipalIdentity,
        metadata.BindingRevision, metadata.Scope.ToArray(), metadata.StoreKind);

    private IDisposable Enter()
    {
        bool acquired;
        try { acquired = _mutex.WaitOne(TimeSpan.FromSeconds(2)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential store is busy.");
        return new MutexLease(_mutex);
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        public void Dispose() => mutex.ReleaseMutex();
    }

    private string Timestamp()
    {
        try { return _now().ToString("O", CultureInfo.InvariantCulture); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential timestamp is unavailable.");
        }
    }

    private Metadata ReadMetadata(string id)
    {
        if (!IsId(id)) throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential ID is invalid.");
        EnsureDirectory();
        var path = MetaPath(id);
        try
        {
            EnsureTargetIsNotReparsePoint(path);
            if (!File.Exists(path)) throw Error(HostCredentialErrorCode.CredentialNotFound, "Credential was not found.");
            return ReadMetadataFile(path, id);
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential metadata cannot be read.");
        }
    }

    private Metadata ReadMetadataFile(string path, string expectedId)
    {
        try
        {
            var protectedBytes = ReadFile(path);
            byte[]? json = null;
            try
            {
                json = Unprotect(protectedBytes, MetadataEntropy(expectedId), HostCredentialErrorCode.CredentialStoreCorrupt);
                var metadata = JsonSerializer.Deserialize<Metadata>(json, MetadataJson)
                    ?? throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential metadata is invalid.");
                ValidateMetadata(metadata, expectedId);
                return metadata;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
                if (json is not null) CryptographicOperations.ZeroMemory(json);
            }
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential metadata is invalid.");
        }
    }

    private static void ValidateMetadata(Metadata metadata, string expectedId)
    {
        if (metadata.SchemaVersion != 1 || !IsId(metadata.Id) || !StringComparer.Ordinal.Equals(metadata.Id, expectedId) ||
            !ValidName(metadata.Provider) || !ValidPrincipal(metadata.PrincipalIdentity) ||
            !ValidScope(metadata.Scope) || metadata.BindingRevision < 1 || metadata.SecretVersion < 1 ||
            !StringComparer.Ordinal.Equals(metadata.StoreKind, StoreKind) || !ValidTimestamp(metadata.UpdatedAt))
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential metadata is invalid.");
    }

    private static void ValidateFields(string provider, string principalIdentity, string[] scope, ReadOnlySpan<byte> secret)
    {
        if (!ValidName(provider) || !ValidPrincipal(principalIdentity) || !ValidScope(scope))
            throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential fields are invalid.");
        ValidateSecret(secret);
    }

    private static void ValidateSecret(ReadOnlySpan<byte> secret)
    {
        if (secret.Length is < 1 or > MaximumSecretLength)
            throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential secret length is invalid.");
    }

    private static bool ValidName(string? value) => value is not null && NamePattern.IsMatch(value);
    private static bool ValidPrincipal(string? value) => value is { Length: >= 1 and <= 256 } && !value.Contains('\0');
    private static bool ValidScope(string[]? scope) => scope is { Length: >= 1 and <= 64 } &&
        scope.All(ValidName) && scope.Distinct(StringComparer.Ordinal).Count() == scope.Length;
    private static bool ValidTimestamp(string value) => DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var parsed) && StringComparer.Ordinal.Equals(parsed.ToString("O", CultureInfo.InvariantCulture), value);
    private static bool IsId(string? id) => id is not null && Guid.TryParseExact(id, "N", out var guid) &&
        StringComparer.Ordinal.Equals(id, guid.ToString("N"));

    private string MetaPath(string id) => Path.Combine(_directory, id + ".meta");
    private string SecretPath(Metadata metadata) => Path.Combine(_directory,
        $"{metadata.Id}.{metadata.BindingRevision}.{metadata.SecretVersion}.secret");

    private void EnsureDirectory()
    {
        try
        {
            if (!Directory.Exists(_directory)) Directory.CreateDirectory(_directory);
            if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
                throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential directory is a reparse point.");
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential directory is unavailable.");
        }
    }

    private static void EnsureTargetIsNotReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential file is a reparse point.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static byte[] ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        if (stream.Length is < 1 or > 1_048_576)
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential file size is invalid.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void WriteMetadata(string path, Metadata metadata)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, MetadataJson);
        try { WriteProtected(path, json, MetadataEntropy(metadata.Id)); }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    private static void WriteProtected(string path, ReadOnlySpan<byte> plain, byte[] entropy)
    {
        byte[]? protectedBytes = null;
        try
        {
            protectedBytes = Protect(plain, entropy);
            WriteAtomic(path, protectedBytes);
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialInvalid, "Credential data could not be protected.");
        }
        finally
        {
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static void WriteAtomic(string targetPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var temporaryPath = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            }))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporaryPath, targetPath, overwrite: true);
                    return;
                }
                catch (IOException error) when (attempt < 4 && IsSharingViolation(error))
                {
                    Thread.Sleep(10);
                }
            }
        }
        finally { TryDelete(temporaryPath); }
    }

    private static bool IsSharingViolation(IOException error)
    {
        var win32Error = error.HResult & 0xffff;
        return win32Error is SharingViolation or LockViolation;
    }

    private void DeleteSecretFiles(string id, string? exceptPath = null)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directory, id + ".*.secret", SearchOption.TopDirectoryOnly))
            {
                if (exceptPath is not null && StringComparer.OrdinalIgnoreCase.Equals(path, exceptPath)) continue;
                EnsureTargetIsNotReparsePoint(path);
                TryDelete(path);
            }
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(HostCredentialErrorCode.CredentialStoreCorrupt, "Credential secret files cannot be removed.");
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static byte[] Protect(ReadOnlySpan<byte> plain, byte[] entropy) =>
        Transform(plain, entropy, protect: true, HostCredentialErrorCode.CredentialInvalid);
    private static byte[] Unprotect(ReadOnlySpan<byte> protectedBytes, byte[] entropy, HostCredentialErrorCode errorCode) =>
        Transform(protectedBytes, entropy, protect: false, errorCode);

    private static byte[] EntropyFor(string kind, params string[] parts)
    {
        var builder = new StringBuilder(EntropyText);
        builder.Append('\0').Append(kind);
        foreach (var part in parts)
            builder.Append('\0').Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static byte[] MetadataEntropy(string id) => EntropyFor("meta", id);

    private static byte[] SecretEntropy(Metadata metadata)
    {
        var parts = new List<string>(metadata.Scope.Length + 6)
        {
            metadata.Id, metadata.Provider, metadata.PrincipalIdentity,
            metadata.BindingRevision.ToString(CultureInfo.InvariantCulture),
            metadata.SecretVersion.ToString(CultureInfo.InvariantCulture),
            metadata.Scope.Length.ToString(CultureInfo.InvariantCulture),
        };
        parts.AddRange(metadata.Scope);
        return EntropyFor("secret", parts.ToArray());
    }

    private static byte[] Transform(ReadOnlySpan<byte> input, byte[] entropy, bool protect, HostCredentialErrorCode errorCode)
    {
        var inputPointer = IntPtr.Zero;
        var entropyPointer = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            inputPointer = Marshal.AllocHGlobal(Math.Max(input.Length, 1));
            for (var index = 0; index < input.Length; index++) Marshal.WriteByte(inputPointer, index, input[index]);
            entropyPointer = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(entropy, 0, entropyPointer, entropy.Length);
            var inputBlob = new DataBlob { Length = input.Length, Data = inputPointer };
            var entropyBlob = new DataBlob { Length = entropy.Length, Data = entropyPointer };
            var succeeded = protect
                ? CryptProtectData(ref inputBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            if (!succeeded)
            {
                _ = Marshal.GetLastWin32Error();
                throw Error(errorCode, protect ? "Credential protection failed." : "Credential data is corrupt.");
            }
            if (output.Length < 0 || output.Length > MaximumSecretLength + 65_536 || (output.Length > 0 && output.Data == IntPtr.Zero))
                throw Error(errorCode, "Credential data is invalid.");
            var result = new byte[output.Length];
            if (output.Length > 0) Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        catch (HostCredentialException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Error(errorCode, protect ? "Credential protection failed." : "Credential data is corrupt.");
        }
        finally
        {
            ZeroAndFree(inputPointer, input.Length);
            ZeroAndFree(entropyPointer, entropy.Length);
            if (output.Data != IntPtr.Zero)
            {
                // DPAPI returns LocalAlloc memory; zero it in place and release
                // it only with LocalFree. FreeHGlobal here would double free.
                for (var index = 0; index < output.Length; index++) Marshal.WriteByte(output.Data, index, 0);
                _ = LocalFree(output.Data);
            }
        }
    }

    private static void ZeroAndFree(IntPtr pointer, int length)
    {
        if (pointer == IntPtr.Zero) return;
        for (var index = 0; index < length; index++) Marshal.WriteByte(pointer, index, 0);
        Marshal.FreeHGlobal(pointer);
    }

    private static HostCredentialException Error(HostCredentialErrorCode code, string message) => new(code, message);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        internal int Length;
        internal IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

    private sealed record Metadata(int SchemaVersion, string Id, string Provider, string PrincipalIdentity, string[] Scope,
        int BindingRevision, string StoreKind, int SecretVersion, bool Revoked, string UpdatedAt);
}
