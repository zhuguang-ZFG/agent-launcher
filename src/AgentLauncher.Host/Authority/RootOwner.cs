using System.Security.Cryptography;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed class RootOwner : IDisposable
{
    private const string LockFile = ".chipdeck-root.lock";
    private const string IdentityFile = ".chipdeck-root.json";
    private const string OwnerFile = ".chipdeck-owner.json";
    private readonly object sync = new();
    private readonly DirectoryLease directory;
    private readonly FileStream ownershipLock;
    private readonly byte[] identityBytes;
    private byte[] ownerBytes;
    private readonly byte[] intentBytes;
    private readonly LegacyEnrollmentPermit? enrollment;
    private readonly string lockIdentity;
    private bool published;
    private bool disposed;
    // Monotonic under the authority's admission lock, even before the descriptor can be replaced.
    internal bool DrainRequested { get; private set; }
    internal bool LegacyEnrollmentPending { get; private set; }

    private sealed record RootIdentityRecord(int SchemaVersion, DataRootIdentity DataRoot, string RestoreGeneration);
    private sealed record RootClaimIntent(int SchemaVersion, RootOwnerBinding Binding, string CoordinationStoreIdentity);

    private RootOwner(DirectoryLease directory, FileStream ownershipLock, OwnerDescriptor descriptor,
        RootOwnerBinding binding, byte[] identityBytes, byte[] ownerBytes, byte[] intentBytes, LegacyEnrollmentPermit? enrollment,
        string lockIdentity)
    {
        this.lockIdentity = lockIdentity;
        this.directory = directory;
        this.ownershipLock = ownershipLock;
        this.identityBytes = identityBytes;
        this.ownerBytes = ownerBytes;
        this.intentBytes = intentBytes;
        this.enrollment = enrollment;
        LegacyEnrollmentPending = enrollment is not null;
        Descriptor = descriptor;
        Binding = binding;
    }

    internal OwnerDescriptor Descriptor { get; private set; }
    internal RootOwnerBinding Binding { get; }
    internal string IdentityKey => directory.IdentityKey;
    internal string RootPath => directory.Path;
    internal string LockIdentity => lockIdentity;

    internal string PublishedOwnerDigest()
    {
        lock (sync)
        {
            VerifyPublished();
            return Convert.ToHexStringLower(SHA256.HashData(ownerBytes));
        }
    }

    internal static RootOwner Prepare(DirectoryLease directory, ContractRegistry registry,
        HostAuthorityDescriptor authority, ProcessEvidence process, string productVersion, Action beforeIntent,
        LegacyEnrollmentPermit? enrollment = null)
    {
        FileStream? ownershipLock = null;
        try
        {
            ownershipLock = directory.OpenExclusive(LockFile);
            var ownershipIdentity = directory.GetOwnershipLockIdentity(ownershipLock, LockFile);
            var lockIdentity = directory.VolumeIdentity + "|fileid128:" +
                ownershipIdentity.Low.ToString("x16", System.Globalization.CultureInfo.InvariantCulture) +
                ownershipIdentity.High.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            var identity = directory.Read(IdentityFile);
            var owner = directory.Read(OwnerFile);
            if (identity is not null || owner is not null)
            {
                ValidatePrevious(identity, owner, registry, productVersion);
                throw HostAuthority.Recovery();
            }
            if (ownershipLock.Length != 0) throw HostAuthority.Recovery();
            if (enrollment is null) HostAuthority.RequirePristine(directory, LockFile);
            else enrollment.VerifyContents(directory, LockFile);
            var dataRoot = new DataRootIdentity(1, Guid.NewGuid().ToString("D"), directory.Path,
                directory.VolumeIdentity, directory.RealPathIdentity);
            var restoreGeneration = Guid.NewGuid().ToString("D");
            var binding = new RootOwnerBinding(dataRoot.RootId, restoreGeneration, Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), process.UserSid, authority.AuthorityId, authority.AuthorityEpoch,
                Guid.NewGuid().ToString("D"), process.LogonSessionId, ProductVersion: productVersion);
            var descriptor = new OwnerDescriptor(binding.OwnerId, dataRoot, process.UserSid, process.LogonSessionId,
                process.BootIdentity, process.Identity, binding.OwnerEpoch, restoreGeneration, authority.AuthorityId,
                authority.AuthorityEpoch, binding.RootClaimId, 1, productVersion, authority.Endpoint, "starting");
            AuthorityJson.Validate(registry, "DataRootIdentity", dataRoot);
            AuthorityJson.Validate(registry, "RootOwnerBinding", binding);
            AuthorityJson.Validate(registry, "OwnerDescriptor", descriptor);
            var identityBytes = AuthorityJson.Bytes(new RootIdentityRecord(1, dataRoot, restoreGeneration));
            var ownerBytes = AuthorityJson.Bytes(descriptor);
            var intentBytes = AuthorityJson.Bytes(new RootClaimIntent(1, binding, authority.CoordinationStoreIdentity));
            // Persist on the root before the authority can commit this claim. Even a
            // partial write makes a later free lock recovery-required, never pristine.
            beforeIntent();
            ownershipLock.Write(intentBytes);
            ownershipLock.Flush(true);
            return new RootOwner(directory, ownershipLock, descriptor, binding, identityBytes, ownerBytes, intentBytes, enrollment,
                lockIdentity);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ownershipLock?.Dispose();
            directory.Dispose();
            throw HostAuthority.OwnershipError(error);
        }
    }

    internal void Publish()
    {
        lock (sync)
        {
            RequireOpen();
            if (published) throw HostAuthority.Recovery();
            VerifyIntent();
            // The authority has already retained the claim before this method is called.
            if (directory.Read(IdentityFile) is not null || directory.Read(OwnerFile) is not null)
                throw HostAuthority.Recovery();
            RequirePreparedContents(LockFile);
            directory.Publish(IdentityFile, identityBytes);
            if (directory.Read(OwnerFile) is not null) throw HostAuthority.Recovery();
            RequirePreparedContents(LockFile, IdentityFile);
            var actualIdentity = directory.Read(IdentityFile);
            if (actualIdentity is null || !actualIdentity.AsSpan().SequenceEqual(identityBytes))
                throw HostAuthority.Recovery();
            directory.Publish(OwnerFile, ownerBytes);
            published = true;
        }
    }

    private void RequirePreparedContents(params string[] allowed)
    {
        if (enrollment is null) HostAuthority.RequirePristine(directory, allowed);
        else enrollment.VerifyContents(directory, allowed);
    }

    internal void CompleteLegacyEnrollment(HostAuthority authority, LegacyEnrollmentPermit permit)
    {
        lock (sync)
        {
            RequireOpen(); VerifyPublished();
            if (!LegacyEnrollmentPending || !ReferenceEquals(enrollment, permit) || DrainRequested) throw HostAuthority.Recovery();
            permit.Complete(authority, Binding);
            LegacyEnrollmentPending = false;
        }
    }

    // The authority owns ordering against all new admission for this root.
    internal OwnerDescriptor BeginDrain(ContractRegistry registry)
    {
        lock (sync)
        {
            DrainRequested = true;
            VerifyPublished();
            if (Descriptor.State == "draining") return Descriptor;
            var next = Descriptor with { State = "draining" };
            AuthorityJson.Validate(registry, "OwnerDescriptor", next);
            var bytes = AuthorityJson.Bytes(next);
            directory.Publish(OwnerFile, bytes);
            ownerBytes = bytes;
            Descriptor = next;
            VerifyPublished();
            return next;
        }
    }

    internal void VerifyPublished()
    {
        lock (sync)
        {
            RequireOpen();
            if (!published) throw HostAuthority.Recovery();
            VerifyIntent();
            directory.Verify();
            var actualIdentity = directory.Read(IdentityFile);
            var actualOwner = directory.Read(OwnerFile);
            if (actualIdentity is null || actualOwner is null ||
                !actualIdentity.AsSpan().SequenceEqual(identityBytes) || !actualOwner.AsSpan().SequenceEqual(ownerBytes))
                throw HostAuthority.Recovery();
        }
    }

    private void VerifyIntent()
    {
        if (ownershipLock.Length != intentBytes.Length) throw HostAuthority.Recovery();
        ownershipLock.Position = 0;
        var actual = new byte[intentBytes.Length];
        ownershipLock.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(intentBytes)) throw HostAuthority.Recovery();
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try { ownershipLock.Dispose(); }
            finally { directory.Dispose(); }
        }
    }

    private void RequireOpen()
    {
        if (disposed) throw new ContractError("OwnerEpochStale");
    }

    private static void ValidatePrevious(byte[]? identityBytes, byte[]? ownerBytes,
        ContractRegistry registry, string productVersion)
    {
        RootIdentityRecord? identity = null;
        OwnerDescriptor? owner = null;
        if (identityBytes is not null)
        {
            var json = HostAuthority.ReadMetadata(identityBytes);
            HostAuthority.RequireVersion(json, "schemaVersion");
            HostAuthority.RequireVersion(HostAuthority.RequiredObject(json, "dataRoot"), "schemaVersion");
            identity = AuthorityJson.Read<RootIdentityRecord>(identityBytes);
            AuthorityJson.Validate(registry, "DataRootIdentity", identity.DataRoot);
            AuthorityJson.Validate(registry, "Uuid", identity.RestoreGeneration);
        }
        if (ownerBytes is not null)
        {
            var json = HostAuthority.ReadMetadata(ownerBytes);
            HostAuthority.RequireVersion(json, "protocolVersion");
            HostAuthority.RequireVersion(HostAuthority.RequiredObject(json, "dataRoot"), "schemaVersion");
            owner = AuthorityJson.Read<OwnerDescriptor>(ownerBytes);
            if (owner.ProductVersion != productVersion) throw new ContractError("OwnerVersionConflict");
            AuthorityJson.Validate(registry, "OwnerDescriptor", owner);
        }
        if (identity is not null && owner is not null &&
            (identity.DataRoot != owner.DataRoot || identity.RestoreGeneration != owner.RestoreGeneration))
            throw HostAuthority.Recovery();
    }
}
