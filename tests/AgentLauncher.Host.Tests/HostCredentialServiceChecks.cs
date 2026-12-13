using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using AgentLauncher.Host.Credentials;
using System.Text;
using System.Text.Json;

namespace AgentLauncher.Host.Tests;

internal static class HostCredentialServiceChecks
{
    private static readonly DateTimeOffset FixedNow = new(2025, 4, 5, 6, 7, 8, TimeSpan.Zero);
    private static readonly byte[] FixtureSecret = [0x17, 0x31, 0x53, 0x75, 0x97, 0xb9, 0xdb, 0xfd];
    private const string FixtureProvider = "fixture-provider";
    private const string FixtureIdentity = "fixture-principal";
    internal static readonly string[] RequiredNames =
    [
        "credential create persists DPAPI-protected metadata and secret",
        "credential rotation advances only secret version and rejects stale binding",
        "credential revocation deletes secrets and remains idempotent",
        "credential validation and missing IDs return stable error codes",
        "credential metadata and secret corruption fail closed",
        "credential metadata ID must match its filename and default path is local",
        "credential secret ciphertext is bound to its record",
        "credential store serializes cross-instance mutations",
    ];

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var checks = new List<OwnershipCheckResult>();

        Check("credential create persists DPAPI-protected metadata and secret", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-persistence");
            var first = Service(directory, 1);
            var created = first.Create(FixtureProvider, FixtureIdentity, ["chat.read", "models.list"], FixtureSecret);
            var reopened = Service(directory, 2);
            var described = reopened.Describe(created.Ref.Id);
            var resolved = reopened.Resolve(created.Ref.Id);
            try
            {
                Require(described.Ref.StoreKind == "host-protected" && resolved.Ref.StoreKind == "host-protected",
                    "Credential did not use the host-protected store kind.");
                Require(resolved.Secret.AsSpan().SequenceEqual(FixtureSecret), "Resolved secret differs from the created secret.");
                var files = Directory.GetFiles(directory);
                Require(files.Length == 2, "Create did not produce exactly a metadata file and a secret file.");
                foreach (var file in files)
                {
                    var bytes = File.ReadAllBytes(file);
                    Require(!Contains(bytes, FixtureSecret), "A store file contains the plaintext secret bytes.");
                    Require(!Contains(bytes, Encoding.UTF8.GetBytes(FixtureProvider)), "A store file contains the plaintext provider.");
                }
                evidence["storeKind"] = created.Ref.StoreKind;
                evidence["fileCount"] = files.Length;
                evidence["reopenedSecretMatched"] = true;
            }
            finally { CryptographicOperations.ZeroMemory(resolved.Secret); }
        });

        Check("credential rotation advances only secret version and rejects stale binding", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-rotation");
            var service = Service(directory, 3);
            var created = service.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var rotatedSecret = new byte[] { 0x21, 0x43, 0x65, 0x87, 0xa9 };
            var rotated = service.Rotate(created.Ref.Id, created.Ref.BindingRevision, rotatedSecret);
            Require(rotated.SecretVersion == created.SecretVersion + 1, "Rotation did not increment secret version.");
            Require(rotated.Ref.BindingRevision == created.Ref.BindingRevision, "Rotation changed the binding revision.");
            Require(!Directory.GetFiles(directory, $"{created.Ref.Id}.{created.Ref.BindingRevision}.{created.SecretVersion}.secret").Any(),
                "Rotation retained the old secret file.");
            var current = service.Resolve(created.Ref.Id);
            try { Require(current.Secret.AsSpan().SequenceEqual(rotatedSecret), "Rotation did not publish the new secret."); }
            finally { CryptographicOperations.ZeroMemory(current.Secret); }
            ExpectCode(() => service.Rotate(created.Ref.Id, created.Ref.BindingRevision + 1, FixtureSecret),
                HostCredentialErrorCode.CredentialRevisionConflict);
            var afterConflict = service.Resolve(created.Ref.Id);
            try { Require(afterConflict.Secret.AsSpan().SequenceEqual(rotatedSecret), "A stale rotation modified the stored secret."); }
            finally { CryptographicOperations.ZeroMemory(afterConflict.Secret); }
            evidence["secretVersion"] = rotated.SecretVersion;
            evidence["bindingRevision"] = rotated.Ref.BindingRevision;
            evidence["staleRotationPreservedCurrentSecret"] = true;
        });

        Check("credential revocation deletes secrets and remains idempotent", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-revocation");
            var service = Service(directory, 4);
            var created = service.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var revoked = service.Revoke(created.Ref.Id);
            Require(revoked.Revoked && !Directory.EnumerateFiles(directory, "*.secret").Any(),
                "Revocation did not remove the stored secret file.");
            ExpectCode(() => service.Resolve(created.Ref.Id), HostCredentialErrorCode.CredentialRevoked);
            var repeated = service.Revoke(created.Ref.Id);
            Require(repeated.Ref.Id == revoked.Ref.Id && repeated.Ref.BindingRevision == revoked.Ref.BindingRevision &&
                repeated.Ref.Scope.SequenceEqual(revoked.Ref.Scope) && repeated.SecretVersion == revoked.SecretVersion &&
                repeated.Revoked == revoked.Revoked && repeated.UpdatedAt == revoked.UpdatedAt,
                "A repeated revoke changed the description.");
            Require(service.List() is [{ Revoked: true }], "List did not retain the revoked metadata record.");
            Require(service.Describe(created.Ref.Id).Revoked, "Describe cannot read a revoked credential.");
            evidence["revoked"] = true;
            evidence["secretFilesAfterRevoke"] = Directory.EnumerateFiles(directory, "*.secret").Count();
        });

        Check("credential validation and missing IDs return stable error codes", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-validation");
            var service = Service(directory, 5);
            ExpectCode(() => service.Describe("not-a-uuid"), HostCredentialErrorCode.CredentialInvalid);
            ExpectCode(() => service.Describe(Guid.Parse("00000000-0000-0000-0000-000000000006").ToString("N")),
                HostCredentialErrorCode.CredentialNotFound);
            ExpectCode(() => service.Create("Uppercase", FixtureIdentity, ["scope.read"], FixtureSecret), HostCredentialErrorCode.CredentialInvalid);
            ExpectCode(() => service.Create(FixtureProvider, FixtureIdentity, Array.Empty<string>(), FixtureSecret), HostCredentialErrorCode.CredentialInvalid);
            ExpectCode(() => service.Create(FixtureProvider, FixtureIdentity, ["duplicate", "duplicate"], FixtureSecret), HostCredentialErrorCode.CredentialInvalid);
            ExpectCode(() => service.Create(FixtureProvider, FixtureIdentity, ["scope.read"], ReadOnlySpan<byte>.Empty), HostCredentialErrorCode.CredentialInvalid);
            ExpectCode(() => service.Create(FixtureProvider, FixtureIdentity, ["scope.read"], new byte[65_537]), HostCredentialErrorCode.CredentialInvalid);
            var original = service.Create(FixtureProvider, FixtureIdentity, ["scope.read"], FixtureSecret);
            ExpectCode(() => service.Create(FixtureProvider, FixtureIdentity, ["scope.read"], FixtureSecret), HostCredentialErrorCode.CredentialInvalid);
            var preserved = service.Resolve(original.Ref.Id);
            try { Require(preserved.Secret.AsSpan().SequenceEqual(FixtureSecret), "A duplicate ID overwrote the original secret."); }
            finally { CryptographicOperations.ZeroMemory(preserved.Secret); }
            evidence["invalidInputsRejected"] = 8;
            evidence["duplicateIdPreservedOriginal"] = true;
            evidence["unknownCredentialNotFound"] = true;
        });

        Check("credential metadata and secret corruption fail closed", evidence =>
        {
            var metaDirectory = NewDirectory(scratch, "credential-meta-tamper");
            var metaService = Service(metaDirectory, 6);
            var meta = metaService.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            FlipFirstByte(Path.Combine(metaDirectory, meta.Ref.Id + ".meta"));
            ExpectCode(() => metaService.Describe(meta.Ref.Id), HostCredentialErrorCode.CredentialStoreCorrupt);
            ExpectCode(() => metaService.List(), HostCredentialErrorCode.CredentialStoreCorrupt);

            var secretDirectory = NewDirectory(scratch, "credential-secret-tamper");
            var secretService = Service(secretDirectory, 7);
            var secret = secretService.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            FlipFirstByte(Path.Combine(secretDirectory, $"{secret.Ref.Id}.{secret.Ref.BindingRevision}.{secret.SecretVersion}.secret"));
            ExpectCode(() => secretService.Resolve(secret.Ref.Id), HostCredentialErrorCode.CredentialStoreCorrupt);

            var missingDirectory = NewDirectory(scratch, "credential-secret-missing");
            var missingService = Service(missingDirectory, 8);
            var missing = missingService.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            File.Delete(Path.Combine(missingDirectory, $"{missing.Ref.Id}.{missing.Ref.BindingRevision}.{missing.SecretVersion}.secret"));
            ExpectCode(() => missingService.Resolve(missing.Ref.Id), HostCredentialErrorCode.CredentialStoreCorrupt);
            evidence["tamperedMetadata"] = true;
            evidence["tamperedSecret"] = true;
            evidence["missingSecret"] = true;
        });

        Check("credential metadata ID must match its filename and default path is local", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-identity-mismatch");
            var service = Service(directory, 9);
            var created = service.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var originalPath = Path.Combine(directory, created.Ref.Id + ".meta");
            var otherId = Guid.Parse("00000000-0000-0000-0000-000000000010").ToString("N");
            File.Move(originalPath, Path.Combine(directory, otherId + ".meta"));
            ExpectCode(() => service.List(), HostCredentialErrorCode.CredentialStoreCorrupt);
            var defaultDirectory = HostCredentialService.DefaultDirectory;
            Require(Path.IsPathFullyQualified(defaultDirectory) &&
                Path.GetFileName(defaultDirectory).Equals("credentials", StringComparison.OrdinalIgnoreCase),
                "Default credential directory is not a rooted credentials subdirectory.");
            evidence["identityMismatchRejected"] = true;
            evidence["defaultDirectoryRooted"] = true;
        });

        Check("credential secret ciphertext is bound to its record", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-ciphertext-binding");
            var firstService = Service(directory, 10);
            var secondService = Service(directory, 11);
            var first = firstService.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var second = secondService.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var secondSecret = Path.Combine(directory,
                $"{second.Ref.Id}.{second.Ref.BindingRevision}.{second.SecretVersion}.secret");
            File.Copy(Path.Combine(directory,
                $"{first.Ref.Id}.{first.Ref.BindingRevision}.{first.SecretVersion}.secret"), secondSecret, overwrite: true);
            ExpectCode(() => firstService.Resolve(second.Ref.Id), HostCredentialErrorCode.CredentialStoreCorrupt);
            File.Copy(Path.Combine(directory, first.Ref.Id + ".meta"), Path.Combine(directory, second.Ref.Id + ".meta"),
                overwrite: true);
            ExpectCode(() => firstService.Describe(second.Ref.Id), HostCredentialErrorCode.CredentialStoreCorrupt);
            evidence["substitutedSecretRejected"] = true;
            evidence["substitutedMetadataRejected"] = true;
        });

        Check("credential store serializes cross-instance mutations", evidence =>
        {
            var directory = NewDirectory(scratch, "credential-cross-instance");
            var service = Service(directory, 12);
            var alias = Service(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, 12);
            var mutexName = CredentialMutexName(directory);
            using var acquired = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var holder = Task.Run(() =>
            {
                using var mutex = new Mutex(initiallyOwned: false, mutexName);
                mutex.WaitOne();
                acquired.Set();
                try { release.Wait(); }
                finally { mutex.ReleaseMutex(); }
            });
            try
            {
                Require(acquired.Wait(TimeSpan.FromSeconds(5)), "The cross-instance lock was not acquired by the holder.");
                var started = Stopwatch.StartNew();
                ExpectCode(() => alias.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret),
                    HostCredentialErrorCode.CredentialStoreCorrupt);
                Require(started.Elapsed >= TimeSpan.FromSeconds(1), "A mutation did not wait for the cross-instance lock.");
            }
            finally
            {
                release.Set();
                Require(holder.Wait(TimeSpan.FromSeconds(5)), "The cross-instance lock holder did not release the lock.");
            }
            var created = service.Create(FixtureProvider, FixtureIdentity, ["chat.read"], FixtureSecret);
            var revoker = Service(directory, 13);
            revoker.Revoke(created.Ref.Id);
            ExpectCode(() => service.Resolve(created.Ref.Id), HostCredentialErrorCode.CredentialRevoked);
            ExpectCode(() => alias.Resolve(created.Ref.Id), HostCredentialErrorCode.CredentialRevoked);
            evidence["writerWaitedForLock"] = true;
            evidence["pathAliasSharedLock"] = true;
            evidence["staleInstanceObservedRevocation"] = true;
        });

        if (checks.Count != RequiredNames.Length ||
            !checks.Select(check => check.Name).SequenceEqual(RequiredNames, StringComparer.Ordinal))
            throw new InvalidOperationException("Credential check inventory does not match its required names.");
        return checks;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try
            {
                action(evidence);
                checks.Add(new(name, true, null, evidence));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                checks.Add(new(name, false, error.GetType().Name + ": " + error.Message, evidence));
            }
        }
    }

    private static HostCredentialService Service(string directory, int id) => new(directory, () => FixedNow,
        () => Guid.Parse($"00000000-0000-0000-0000-{id:000000000000}"));

    private static string CredentialMutexName(string directory) => "Local\\ChipDeck.HostCredential." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant())))[..24];

    private static string NewDirectory(string scratch, string name)
    {
        var path = Path.Combine(scratch, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void ExpectCode(Action action, HostCredentialErrorCode expected)
    {
        try { action(); }
        catch (HostCredentialException error) when (error.Code == expected) { return; }
        throw new InvalidOperationException($"Expected credential error code {expected}.");
    }

    private static void FlipFirstByte(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 0x80;
        File.WriteAllBytes(path, bytes);
        CryptographicOperations.ZeroMemory(bytes);
    }

    private static bool Contains(byte[] source, byte[] value)
    {
        if (value.Length == 0 || source.Length < value.Length) return false;
        return source.AsSpan().IndexOf(value) >= 0;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
