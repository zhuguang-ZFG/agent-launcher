using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed class DirectoryLease : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousNonAlert = 0x00000020;
    private const uint NonDirectoryFile = 0x00000040;
    private const uint WriteThrough = 0x00000002;
    private const uint OpenExisting = 1;
    private const uint CreateNew = 2;
    internal const string ManifestFile = "provisioning-manifest.json";
    private readonly object gate = new();
    private readonly SafeFileHandle directory;
    private readonly string requestedPath;
    private readonly string volumePath;
    private readonly FileIdentity identity;
    private readonly bool fixedPath;
    private readonly SecurityIdentifier? coordinator;
    private readonly DirectoryLease[] anchors;
    private readonly bool planObservation;
    private readonly bool verifyPlanAnchorAcl;
    private readonly string? payloadServiceSid;
    private readonly string? payloadOwnerSid;
    private DirectoryLease? provisioningParent;
    private bool ownsProvisioningParent;
    private string? frozenProvisioningAnchorDigest;
    private bool disposed;

    private DirectoryLease(SafeFileHandle directory, string requestedPath, string path, string volumePath,
        FileIdentity identity, bool fixedPath, SecurityIdentifier? coordinator, DirectoryLease[] anchors,
        bool planObservation = false, bool verifyPlanAnchorAcl = false, string? payloadServiceSid = null, string? payloadOwnerSid = null)
    {
        this.directory = directory;
        this.requestedPath = requestedPath;
        this.volumePath = volumePath;
        this.identity = identity;
        this.fixedPath = fixedPath;
        this.coordinator = coordinator;
        this.anchors = anchors;
        this.planObservation = planObservation;
        this.verifyPlanAnchorAcl = verifyPlanAnchorAcl;
        this.payloadServiceSid = payloadServiceSid;
        this.payloadOwnerSid = payloadOwnerSid;
        Path = path;
        VolumeIdentity = VolumeRoot(volumePath).ToLowerInvariant();
        RealPathIdentity = "fileid128:" + identity.Low.ToString("x16", CultureInfo.InvariantCulture) + identity.High.ToString("x16", CultureInfo.InvariantCulture);
        IdentityKey = VolumeIdentity + "|" + RealPathIdentity;
    }

    public string Path { get; }
    public string VolumeIdentity { get; }
    public string RealPathIdentity { get; }
    public string IdentityKey { get; }

    // The production factory binds every retained physical ancestor to the
    // approved descriptor as well as its file identity for the whole lease.
    internal void BindProvisioningPlanAnchor(FixedCoordinationStore.PlanAnchor anchor)
    {
        lock (gate)
        {
            VerifyCore();
            if (!fixedPath || planObservation || frozenProvisioningAnchorDigest is not null ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path, anchor.Path) || IdentityKey != anchor.IdentityKey ||
                CoordinationAcl.DescriptorDigest(directory) != anchor.SecurityDescriptorDigest)
                throw Recovery("A retained provisioning ancestor differs from its frozen plan.");
            frozenProvisioningAnchorDigest = anchor.SecurityDescriptorDigest;
            VerifyCore();
        }
    }

    // Creation normally retains a non-owning parent reference. Only the fixed
    // factory explicitly transfers its parent (and that parent's anchor chain).
    internal void TransferProvisioningParentOwnership()
    {
        lock (gate)
        {
            VerifyCore();
            if (provisioningParent is null) throw Recovery("There is no original provisioning parent to transfer.");
            ownsProvisioningParent = true;
        }
    }

    // Provisioning is the only caller. Keep the retained parent handle private
    // and perform the relative native create while this lease is verified.
    internal DirectoryLease CreateExpectedAbsent(string simpleDirectoryName, SecurityIdentifier coordinator)
    {
        if (!fixedPath) throw Recovery("A retained fixed machine parent lease is required for provisioning.");
        return CreateExpectedAbsentCore(simpleDirectoryName, coordinator,
            ProvisioningStoreCreator.BuildProtectedDescriptor(coordinator),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), false);
    }

    // Payload staging has a stricter immutable ACL than the coordination record
    // directory: the service SID can read/execute the image but cannot mutate it.
    internal DirectoryLease CreateExpectedAbsentPayloadDirectory(string leafName, SecurityIdentifier coordinator)
    {
        if (payloadOwnerSid is not null && payloadOwnerSid != AdministratorsSid.Value && payloadServiceSid == coordinator.Value)
            return CreateExpectedAbsentPayloadDirectoryForTest(leafName, coordinator, new SecurityIdentifier(payloadOwnerSid));
        if (coordinator != new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)) ||
            !(StringComparer.OrdinalIgnoreCase.Equals(Path, FixedCoordinationStore.ResolvePath()) && leafName == "bin" ||
              StringComparer.OrdinalIgnoreCase.Equals(Path, System.IO.Path.Combine(FixedCoordinationStore.ResolvePath(), "bin")) && IsDigestLeaf(leafName)))
            throw Recovery("Only the fixed payload bin or a digest leaf under its retained parent may be created.");
        return CreateExpectedAbsentPayloadDirectoryCore(leafName, coordinator,
            ProvisioningStoreCreator.BuildPayloadDirectoryDescriptor(coordinator), AdministratorsSid, fixture: false);
    }

    internal DirectoryLease CreateExpectedAbsentPayloadDirectoryForTest(string leafName, SecurityIdentifier coordinator,
        SecurityIdentifier fixtureOwner) => CreateExpectedAbsentPayloadDirectoryCore(leafName, coordinator,
            ProvisioningStoreCreator.BuildPayloadDirectoryDescriptorForTest(coordinator, fixtureOwner), fixtureOwner, fixture: true);

    // Reopens an existing payload child so a resumed helper can re-prove persisted
    // payload identities without any creation custody. The bin leaf is reopened
    // from the verified store lease; digest leaves and subdirectories from their
    // retained payload parent. Callers compare IdentityKey with the original
    // stage receipt; this method never creates, replaces or re-ACLs an object.
    internal DirectoryLease ReopenPayloadChild(string leafName, SecurityIdentifier? fallbackServiceSid = null,
        SecurityIdentifier? fallbackOwnerSid = null) =>
        ReopenPayloadChildCore(leafName, fallbackServiceSid, fallbackOwnerSid, missingAllowed: false) ??
        throw Recovery("The existing payload child is absent.");

    internal DirectoryLease? TryReopenPayloadChild(string leafName, SecurityIdentifier? fallbackServiceSid = null,
        SecurityIdentifier? fallbackOwnerSid = null) =>
        ReopenPayloadChildCore(leafName, fallbackServiceSid, fallbackOwnerSid, missingAllowed: true);

    private DirectoryLease? ReopenPayloadChildCore(string leafName, SecurityIdentifier? fallbackServiceSid,
        SecurityIdentifier? fallbackOwnerSid, bool missingAllowed)
    {
        lock (gate)
        {
            if (disposed || planObservation) throw Recovery("A retained payload parent lease is required for revalidation.");
            VerifyCore();
            var service = payloadServiceSid is not null ? new SecurityIdentifier(payloadServiceSid)
                : coordinator ?? fallbackServiceSid;
            var owner = payloadOwnerSid is not null ? new SecurityIdentifier(payloadOwnerSid)
                : fallbackOwnerSid ?? AdministratorsSid;
            if (service is null || !IsSafePayloadLeaf(leafName)) throw Recovery("A verified payload service identity and child leaf are required.");
            if (payloadServiceSid is null && !(coordinator is not null && fixedPath && leafName == "bin") && fallbackServiceSid is null)
                throw Recovery("Only the fixed bin may be reopened from a store lease.");
            SafeFileHandle? child = null;
            DirectoryLease? result = null;
            try
            {
                const uint access = 0x001200A0; // READ_CONTROL | READ_ATTRIBUTES | TRAVERSE | SYNCHRONIZE
                child = OpenRelative(leafName, access, 1, OpenExisting, 0, missingAllowed, directoryFile: true);
                if (child is null) return null;
                var id = DirectoryIdentity(child);
                var physical = FinalPath(child, 1);
                RequireSupportedVolume(child);
                if (!physical.Equals(volumePath.TrimEnd('\\') + "\\" + leafName, StringComparison.OrdinalIgnoreCase))
                    throw Recovery("The reopened payload child changed physical location.");
                var canonical = FinalPath(child, 0);
                if (canonical.StartsWith("\\\\?\\", StringComparison.Ordinal)) canonical = canonical[4..];
                if (canonical.Length == 2 && canonical[1] == ':') canonical += "\\";
                result = new DirectoryLease(child, System.IO.Path.Combine(Path, leafName), canonical, physical,
                    id, false, null, [this], payloadServiceSid: service.Value, payloadOwnerSid: owner.Value);
                child = null!;
                result.Verify();
                return result;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result?.Dispose();
                throw Recovery("The existing payload child could not be reopened and revalidated (" + error.GetType().Name + ").");
            }
            finally { child?.Dispose(); }
        }
    }

    // Deletes exactly one digest leaf under the fixed bin. Every child is opened
    // relative to its verified parent handle, reparse points are refused, and
    // the persisted target identity must match before any object is touched.
    internal void DeletePayloadChild(string leafName, string expectedIdentityKey)
    {
        lock (gate)
        {
            if (disposed || planObservation || !fixedPath || payloadServiceSid is null || payloadOwnerSid is null)
                throw Recovery("A retained fixed bin lease is required to retire a payload.");
            if (!IsDigestLeaf(leafName) || !StringComparer.OrdinalIgnoreCase.Equals(Path,
                System.IO.Path.Combine(FixedCoordinationStore.ResolvePath(), "bin")))
                throw Recovery("Only a digest payload under the fixed bin may be retired.");
            VerifyCore();
            {
                using var child = OpenRelative(leafName, DeleteAccess | 0x001200A0, 7, OpenExisting, 0, false,
                    directoryFile: true) ?? throw Recovery("The installed payload directory is absent.");
                var id = DirectoryIdentity(child);
                var actual = VolumeIdentity + "|fileid128:" + id.Low.ToString("x16", CultureInfo.InvariantCulture) +
                    id.High.ToString("x16", CultureInfo.InvariantCulture);
                if (actual != expectedIdentityKey) throw Recovery("The installed payload directory identity changed.");
                DeleteTree(child);
            }
            if (OpenRelative(leafName, 0x001000A0, 7, OpenExisting, 0, true, directoryFile: true) is { } probe)
            {
                probe.Dispose();
                throw Recovery("The installed payload directory still exists after retirement.");
            }
            VerifyCore();
        }
    }

    private static void DeleteTree(SafeFileHandle directoryHandle)
    {
        const int fileIdBothDirectoryInformation = 37;
        const int statusNoMoreFiles = unchecked((int)0x80000006);
        const int statusBufferOverflow = unchecked((int)0x80000005);
        const uint bufferSize = 64 * 1024;
        var buffer = Marshal.AllocHGlobal(checked((int)bufferSize));
        try
        {
            var restart = true;
            while (true)
            {
                var status = NtQueryDirectoryFile(directoryHandle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out _,
                    buffer, bufferSize, fileIdBothDirectoryInformation, false, IntPtr.Zero, restart);
                restart = false;
                if (status == statusNoMoreFiles) break;
                if (status < 0 && status != statusBufferOverflow)
                    throw Recovery("Payload directory enumeration failed.");
                var offset = 0L;
                while (true)
                {
                    var next = Marshal.ReadInt32(buffer, checked((int)offset));
                    var attributes = Marshal.ReadInt32(buffer, checked((int)offset + 56));
                    var nameLength = Marshal.ReadInt32(buffer, checked((int)offset + 60));
                    var name = Marshal.PtrToStringUni(IntPtr.Add(buffer, checked((int)offset + 104)), nameLength / 2);
                    if (name is null || name is "." or "..") throw Recovery("Payload enumeration returned an invalid name.");
                    if ((attributes & 0x400) != 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
                        name.Contains('\\') || name.Contains('/')) throw Recovery("Payload contains a reparse or invalid entry.");
                    if ((attributes & 0x10) != 0)
                    {
                        using var child = OpenRelativeAt(directoryHandle, name, DeleteAccess | 0x001200A0, 7,
                            OpenExisting, 0, false, directoryFile: true) ?? throw Recovery("A payload subdirectory vanished.");
                        DeleteTree(child);
                    }
                    else
                    {
                        using var file = OpenRelativeAt(directoryHandle, name, DeleteAccess | 0x00000100, 7,
                            OpenExisting, 0, false) ?? throw Recovery("A payload file vanished.");
                        MarkDelete(file);
                    }
                    if (next == 0) break;
                    offset += next;
                }
            }
            MarkDelete(directoryHandle);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void MarkDelete(SafeFileHandle handle)
    {
        var disposition = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(disposition, 1);
            if (!SetFileInformationByHandle(handle, 4, disposition, sizeof(int)))
                throw Recovery("A payload object could not be marked for deletion.");
        }
        finally { Marshal.FreeHGlobal(disposition); }
    }

    internal DirectoryLease CreateExpectedAbsentPayloadSubdirectory(string leafName)
    {
        if (payloadServiceSid is null || payloadOwnerSid is null) throw Recovery("A payload parent directory lease is required.");
        var serviceSid = new SecurityIdentifier(payloadServiceSid);
        var ownerSid = new SecurityIdentifier(payloadOwnerSid);
        var descriptor = payloadOwnerSid == AdministratorsSid.Value
            ? ProvisioningStoreCreator.BuildPayloadDirectoryDescriptor(serviceSid)
            : ProvisioningStoreCreator.BuildPayloadDirectoryDescriptorForTest(serviceSid, ownerSid);
        return CreateExpectedAbsentPayloadDirectoryCore(leafName, serviceSid, descriptor, ownerSid,
            fixture: payloadOwnerSid != AdministratorsSid.Value, allowSubdirectory: true);
    }

    private DirectoryLease CreateExpectedAbsentPayloadDirectoryCore(string leafName, SecurityIdentifier coordinator,
        System.Security.AccessControl.RawSecurityDescriptor descriptor, SecurityIdentifier expectedOwner, bool fixture,
        bool allowSubdirectory = false)
    {
        lock (gate)
        {
            if (planObservation || disposed || !(allowSubdirectory ? IsSafePayloadLeaf(leafName) : IsDigestLeafOrBin(leafName)) ||
                (!fixture && !fixedPath && payloadServiceSid is null) || (fixture && !IsServiceSid(coordinator)))
                throw Recovery("A retained parent and valid payload leaf are required.");
            VerifyCore();
            var child = ProvisioningStoreCreator.CreateRelative(directory, leafName, descriptor);
            DirectoryLease? result = null;
            try
            {
                var id = DirectoryIdentity(child);
                var physical = FinalPath(child, 1);
                RequireSupportedVolume(child);
                var canonical = FinalPath(child, 0);
                if (canonical.StartsWith("\\\\?\\", StringComparison.Ordinal)) canonical = canonical[4..];
                if (canonical.Length == 2 && canonical[1] == ':') canonical += "\\";
                result = new DirectoryLease(child, System.IO.Path.Combine(Path, leafName), canonical, physical,
                    id, false, null, [this], payloadServiceSid: coordinator.Value, payloadOwnerSid: expectedOwner.Value);
                child = null!;
                result.Verify();
                if (fixture)
                    ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptorForTest(
                        ProvisioningStoreCreator.ReadDescriptor(result.directory), coordinator, expectedOwner);
                else ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptor(
                    ProvisioningStoreCreator.ReadDescriptor(result.directory), coordinator);
                VerifyCore();
                return result;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result?.Dispose();
                throw Recovery("The new payload directory needs recovery and was retained (" + error.GetType().Name + ": " + error.Message + ").");
            }
            finally { child?.Dispose(); }
        }
    }

    internal SafeFileHandle CreateExpectedAbsentPayloadFile(string leafName)
    {
        lock (gate)
        {
            if (disposed || payloadServiceSid is null || !IsSafePayloadLeaf(leafName))
                throw Recovery("A verified payload directory lease and simple file leaf are required.");
            VerifyCore();
            var descriptor = ProvisioningStoreCreator.BuildPayloadFileDescriptor(new SecurityIdentifier(payloadServiceSid),
                new SecurityIdentifier(payloadOwnerSid!));
            var file = ProvisioningStoreCreator.CreatePayloadFileRelative(directory, leafName, descriptor);
            try
            {
                VerifyPayloadFile(file, leafName);
                return file;
            }
            catch { file.Dispose(); throw; }
        }
    }

    internal string GetPayloadFileIdentity(SafeFileHandle file, string leafName)
    {
        lock (gate)
        {
            if (disposed || payloadServiceSid is null || !IsSafePayloadLeaf(leafName)) throw Recovery("A payload file lease is required.");
            VerifyCore();
            VerifyPayloadFile(file, leafName);
            return Identity(file).Key;
        }
    }

    // Isolated native-mechanics fixture only. The substituted owner is explicit
    // and this result must never be treated as a production trust anchor.
    internal DirectoryLease CreateExpectedAbsentForTest(string simpleDirectoryName, SecurityIdentifier coordinator,
        SecurityIdentifier fixtureOwner, Action? beforePostCreateVerification = null)
        => CreateExpectedAbsentCore(simpleDirectoryName, coordinator,
            ProvisioningStoreCreator.BuildProtectedDescriptor(coordinator, fixtureOwner, fixtureOwner), fixtureOwner, true,
            beforePostCreateVerification);

    private DirectoryLease CreateExpectedAbsentCore(string simpleDirectoryName, SecurityIdentifier coordinator,
        System.Security.AccessControl.RawSecurityDescriptor descriptor, SecurityIdentifier expectedOwner, bool fixture,
        Action? beforePostCreateVerification = null)
    {
        lock (gate)
        {
            if (planObservation || disposed) throw Recovery("A retained parent lease is required for provisioning.");
            ValidateName(simpleDirectoryName);
            VerifyCore();
            var child = ProvisioningStoreCreator.CreateRelative(directory, simpleDirectoryName, descriptor);
            DirectoryLease? result = null;
            try
            {
                var id = DirectoryIdentity(child);
                var physical = FinalPath(child, 1);
                RequireSupportedVolume(child);
                var canonical = FinalPath(child, 0);
                if (canonical.StartsWith("\\\\?\\", StringComparison.Ordinal)) canonical = canonical[4..];
                if (canonical.Length == 2 && canonical[1] == ':') canonical += "\\";
                result = new DirectoryLease(child, System.IO.Path.Combine(Path, simpleDirectoryName), canonical, physical,
                    id, !fixture, fixture ? null : coordinator, []) { provisioningParent = this };
                child = null!;
                beforePostCreateVerification?.Invoke();
                result.Verify();
                if (fixture) ProvisioningStoreCreator.VerifyDescriptorPolicy(
                    ProvisioningStoreCreator.ReadDescriptor(result.directory), coordinator, expectedOwner, expectedOwner);
                else
                {
                    CoordinationAcl.VerifyStore(result.directory, coordinator);
                    ProvisioningStoreCreator.VerifyOwnerAndGroup(result.directory, coordinator);
                }
                VerifyCore();
                return result;
            }
            catch (Exception error)
            {
                // Once FILE_CREATE succeeds, the directory is a recovery artifact.
                // Never remove it here, even when post-create verification fails.
                result?.Dispose();
                if (error is OutOfMemoryException) throw;
                throw Recovery("The newly created coordination directory needs recovery; it was retained (" + error.GetType().Name + ": " + error.Message + ").");
            }
            finally { child?.Dispose(); }
        }
    }

    public static DirectoryLease Open(string existingAbsoluteLocalPath) => Open(existingAbsoluteLocalPath, false, null);

    // The machine namespace disallows aliases; project/root leases still resolve physical aliases.
    internal static DirectoryLease OpenFixed(string path, SecurityIdentifier? coordinator = null, DirectoryLease[]? anchors = null)
    {
        try { return Open(path, true, coordinator, anchors); }
        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired")
        { throw new ContractError("HostAuthorityUnavailable", "The fixed coordination path cannot be verified."); }
    }

    // Plan observation owns only read/traverse/READ_CONTROL handles. It never opens
    // ownership records or acquires a writer, and never creates a missing path.
    internal static DirectoryLease OpenForPlan(string path, bool verifyAnchorAcl)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || string.IsNullOrWhiteSpace(path) ||
            !System.IO.Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || path[2] != '\\' ||
            path.Contains('\0') || !StringComparer.OrdinalIgnoreCase.Equals(System.IO.Path.GetFullPath(path), path))
            throw Recovery("A canonical absolute local observation path is required.");
        return FromPlanHandle(OpenDirectory(path, true), path, verifyAnchorAcl);
    }

    private static DirectoryLease FromPlanHandle(SafeFileHandle handle, string requested, bool verifyAnchorAcl)
    {
        try
        {
            var id = DirectoryIdentity(handle);
            var physical = FinalPath(handle, 1);
            RequireSupportedVolume(handle);
            var canonical = FinalPath(handle, 0);
            if (canonical.StartsWith("\\\\?\\", StringComparison.Ordinal)) canonical = canonical[4..];
            if (canonical.Length == 2 && canonical[1] == ':') canonical += "\\";
            var result = new DirectoryLease(handle, requested, canonical, physical, id, true, null, [], true, verifyAnchorAcl);
            result.Verify();
            return result;
        }
        catch { handle.Dispose(); throw; }
    }

    internal DirectoryLease? ObserveChildForPlan(string name)
    {
        lock (gate)
        {
            if (!planObservation) throw Recovery("A read-only observation parent is required.");
            VerifyCore();
            ValidateName(name);
            var text = Marshal.StringToHGlobalUni(name);
            var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            var retained = false;
            SafeFileHandle? handle = null;
            try
            {
                directory.DangerousAddRef(ref retained);
                Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)(name.Length * 2)),
                    MaximumLength = checked((ushort)((name.Length + 1) * 2)), Buffer = text }, unicode, false);
                var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = directory.DangerousGetHandle(), ObjectName = unicode, Attributes = 0x40 };
                const uint access = 0x001200A0; // READ_CONTROL | READ_ATTRIBUTES | TRAVERSE | SYNCHRONIZE
                var status = NtCreateFile(out handle, access, ref attributes, out _, IntPtr.Zero, 0, 3,
                    OpenExisting, 1 | SynchronousNonAlert | OpenReparsePoint, IntPtr.Zero, 0); // FILE_DIRECTORY_FILE
                if (status < 0 || handle.IsInvalid)
                {
                    // Only this exact leaf-only native result proves absence. In
                    // particular PATH_NOT_FOUND, access denial and reparses do not.
                    if (status == unchecked((int)0xC0000034))
                    {
                        VerifyCore();
                        return null;
                    }
                    throw new Win32Exception(checked((int)RtlNtStatusToDosError(status)));
                }
                var child = FromPlanHandle(handle, System.IO.Path.Combine(Path, name), false);
                handle = null;
                try
                {
                    if (!child.volumePath.Equals(volumePath.TrimEnd('\\') + "\\" + name, StringComparison.OrdinalIgnoreCase) ||
                        child.identity.Volume != identity.Volume) throw Recovery("The observed child changed physical location.");
                    VerifyCore();
                    return child;
                }
                catch { child.Dispose(); throw; }
            }
            finally
            {
                handle?.Dispose();
                if (retained) directory.DangerousRelease();
                Marshal.FreeHGlobal(unicode);
                Marshal.FreeHGlobal(text);
            }
        }
    }

    internal string ObserveSecurityDescriptorDigest()
    {
        lock (gate)
        {
            if (!planObservation) throw Recovery("A read-only observation lease is required.");
            VerifyCore();
            var digest = CoordinationAcl.DescriptorDigest(directory);
            VerifyCore();
            return digest;
        }
    }

    private static DirectoryLease Open(string existingAbsoluteLocalPath, bool fixedPath, SecurityIdentifier? coordinator, DirectoryLease[]? anchors = null)
    {
        SafeFileHandle? handle = null;
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || string.IsNullOrWhiteSpace(existingAbsoluteLocalPath) ||
                existingAbsoluteLocalPath.Contains('\0') || !System.IO.Path.IsPathFullyQualified(existingAbsoluteLocalPath) ||
                existingAbsoluteLocalPath.StartsWith("\\\\", StringComparison.Ordinal))
                throw Recovery("An existing absolute local Windows directory is required.");
            var requested = System.IO.Path.GetFullPath(existingAbsoluteLocalPath);
            handle = OpenDirectory(requested, fixedPath);
            var id = DirectoryIdentity(handle);
            var physical = FinalPath(handle, 1); // VOLUME_NAME_GUID, not a mount-letter identity
            _ = VolumeRoot(physical);
            RequireSupportedVolume(handle);
            var canonical = FinalPath(handle, 0);
            if (canonical.StartsWith("\\\\?\\", StringComparison.Ordinal)) canonical = canonical[4..];
            if (canonical.Length == 2 && canonical[1] == ':') canonical += "\\";
            if (!System.IO.Path.IsPathFullyQualified(canonical) || canonical.StartsWith("\\\\", StringComparison.Ordinal))
                throw Recovery("The directory is not on a supported local volume.");
            var result = new DirectoryLease(handle, requested, canonical, physical, id, fixedPath, coordinator, anchors ?? []);
            result.Verify();
            return result;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            handle?.Dispose();
            if (error is ContractError) throw;
            throw Recovery("The selected directory identity cannot be retained.");
        }
    }

    public void Verify()
    {
        lock (gate)
        {
            try { VerifyCore(); }
            catch (Exception error) when (error is not OutOfMemoryException and not ContractError)
            { throw Recovery("The selected directory identity cannot be verified."); }
        }
    }

    private void VerifyCore()
    {
        if (disposed || directory.IsClosed || directory.IsInvalid) throw Recovery("The directory lease is closed.");
        provisioningParent?.Verify();
        foreach (var anchor in anchors) anchor.Verify();
        if (DirectoryIdentity(directory) != identity || !FinalPath(directory, 1).Equals(volumePath, StringComparison.OrdinalIgnoreCase))
            throw Recovery("The retained directory identity or location changed.");
        using var alias = OpenDirectory(requestedPath, fixedPath);
        if (DirectoryIdentity(alias) != identity || !FinalPath(alias, 1).Equals(volumePath, StringComparison.OrdinalIgnoreCase))
            throw Recovery("The requested directory alias no longer identifies the retained directory.");
        if (fixedPath)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path, requestedPath))
                throw new ContractError("HostAuthorityUnavailable", "A fixed coordination path resolves through an alias.");
            if (planObservation)
            {
                if (verifyPlanAnchorAcl) CoordinationAcl.VerifyAnchor(directory);
            }
            else if (coordinator is null) CoordinationAcl.VerifyAnchor(directory);
            else CoordinationAcl.VerifyStore(directory, coordinator);
        }
        if (frozenProvisioningAnchorDigest is not null &&
            CoordinationAcl.DescriptorDigest(directory) != frozenProvisioningAnchorDigest)
            throw Recovery("The approved provisioning ancestor descriptor changed.");
        if (payloadServiceSid is not null)
        {
            var descriptor = ProvisioningStoreCreator.ReadDescriptor(directory);
            if (payloadOwnerSid == AdministratorsSid.Value)
                ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptor(descriptor, new SecurityIdentifier(payloadServiceSid));
            else ProvisioningStoreCreator.VerifyPayloadDirectoryDescriptorForTest(descriptor,
                new SecurityIdentifier(payloadServiceSid), new SecurityIdentifier(payloadOwnerSid!));
        }
    }

    private void VerifyPayloadFile(SafeFileHandle file, string leafName)
    {
        if (file.IsClosed || file.IsInvalid) throw Recovery("The staged payload file handle is closed or invalid.");
        if (!GetFileInformationByHandle(file, out var info))
            throw Recovery("The staged payload file information is unavailable (" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").");
        if (info.Links != 1 || (info.Attributes & (0x10 | 0x400)) != 0)
            throw Recovery("The staged payload file is not regular/single-link (attributes=" + info.Attributes.ToString("x8", CultureInfo.InvariantCulture) +
                ", links=" + info.Links.ToString(CultureInfo.InvariantCulture) + ").");
        var actualPath = FinalPath(file, 1);
        var expectedPath = volumePath.TrimEnd('\\') + "\\" + leafName;
        if (!actualPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
            throw Recovery("The staged payload file path differs from its retained directory.");
        ProvisioningStoreCreator.VerifyPayloadFileDescriptor(ProvisioningStoreCreator.ReadDescriptor(file),
            new SecurityIdentifier(payloadServiceSid!), new SecurityIdentifier(payloadOwnerSid!));
    }

    private static bool IsDigestLeaf(string value) => value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IsDigestLeafOrBin(string value) => value == "bin" || IsDigestLeaf(value);
    private static SecurityIdentifier AdministratorsSid { get; } = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static bool IsServiceSid(SecurityIdentifier sid) => sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) && sid.Value.Split('-').Length == 9;
    private static bool IsSafePayloadLeaf(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 240 &&
        value is not ("." or "..") && !value.EndsWith('.') && !value.EndsWith(' ') && !value.Contains('/') && !value.Contains('\\') &&
        !value.Contains(':') && !value.Contains('\0');

    public FileStream OpenExclusive(string simpleFileName) => OpenExclusive(simpleFileName, out _);

    internal FileStream OpenExclusive(string simpleFileName, out bool created, bool existingOnly = false)
    {
        lock (gate)
        {
            if (planObservation) throw Recovery("A plan observation lease cannot open an ownership writer.");
            SafeFileHandle? handle = null;
            try
            {
                VerifyCore();
                ValidateName(simpleFileName);
                handle = OpenRelative(simpleFileName, GenericRead | GenericWrite, 0, OpenExisting, WriteThrough, !existingOnly, true);
                created = handle is null;
                if (created)
                    handle = OpenRelative(simpleFileName, GenericRead | GenericWrite, 0, CreateNew, WriteThrough, false, true);
                _ = ValidateFile(handle!, simpleFileName);
                VerifyCore();
                var stream = new FileStream(handle!, FileAccess.ReadWrite, 4096, false);
                handle = null; // FileStream owns the handle until the caller releases the lock.
                return stream;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not ContractError)
            { throw Recovery("The exclusive ownership file could not be verified."); }
            finally { handle?.Dispose(); }
        }
    }

    internal FileStream RetainReadOnlyFile(string name, bool writerActive = false)
    {
        lock (gate)
        {
            VerifyCore();
            ValidateName(name);
            var handle = OpenRelative(name, GenericRead, 1, OpenExisting, 0, false, busyCode: writerActive ? "OwnerWriterActive" : null)!;
            try
            {
                _ = ValidateFile(handle, name);
                return new FileStream(handle, FileAccess.Read, 4096, false);
            }
            catch { handle.Dispose(); throw; }
        }
    }

    public byte[]? Read(string simpleFileName, int maxBytes = 65536)
    {
        lock (gate)
        {
            try
            {
                VerifyCore();
                ValidateName(simpleFileName);
                if (maxBytes <= 0 || maxBytes > AuthorityJson.MaxBytes) throw Recovery("The metadata read bound is invalid.");
                using var handle = OpenRelative(simpleFileName, GenericRead, 5, OpenExisting, 0, true);
                if (handle is null) { VerifyCore(); return null; }
                var original = ValidateFile(handle, simpleFileName);
                using var stream = new FileStream(handle, FileAccess.Read, 4096, false);
                if (stream.Length > maxBytes) throw Recovery("The metadata exceeds its read bound.");
                using var output = new MemoryStream();
                var buffer = new byte[Math.Min(maxBytes + 1, 4096)];
                while (true)
                {
                    var count = stream.Read(buffer, 0, Math.Min(buffer.Length, maxBytes + 1 - (int)output.Length));
                    if (count == 0) break;
                    output.Write(buffer, 0, count);
                    if (output.Length > maxBytes) throw Recovery("The metadata exceeds its read bound.");
                }
                if (ValidateFile(handle, simpleFileName) != original || output.Length != stream.Length)
                    throw Recovery("The metadata changed during its read.");
                VerifyCore();
                return output.ToArray();
            }
            catch (Exception error) when (error is not OutOfMemoryException and not ContractError)
            { throw Recovery("The ownership metadata could not be read safely."); }
        }
    }

    public void Publish(string simpleFileName, byte[] bytes, byte[]? expected = null)
    {
        lock (gate)
        {
            if (planObservation) throw Recovery("A plan observation lease cannot publish metadata.");
            SafeFileHandle? temporary = null;
            FileStream? temporaryStream = null;
            var renamed = false;
            var stage = "verify-directory";
            try
            {
                VerifyCore();
                ValidateName(simpleFileName);
                if (bytes is null || bytes.Length > AuthorityJson.MaxBytes) throw Recovery("The metadata exceeds its publication bound.");
                var frozenBytes = bytes.ToArray();
                stage = "open-target";
                using var target = OpenRelative(simpleFileName, GenericRead, 5, OpenExisting, 0, true);
                var targetIdentity = target is null ? (FileIdentity?)null : ValidateFile(target, simpleFileName);
                var temporaryName = ".chipdeck-temp-" + Guid.NewGuid().ToString("N") + ".tmp";
                stage = "create-temporary";
                temporary = OpenRelative(temporaryName, GenericRead | GenericWrite | DeleteAccess, 0, CreateNew, WriteThrough, false)!;
                stage = "verify-temporary";
                var temporaryIdentity = ValidateFile(temporary, temporaryName);
                // Do not close and reopen the temp by name: flush and rename the exact owned handle.
                stage = "open-temporary-stream";
                temporaryStream = new FileStream(temporary, FileAccess.ReadWrite, 4096, false);
                stage = "write-temporary";
                temporaryStream.Write(frozenBytes);
                stage = "flush-temporary";
                temporaryStream.Flush(true);
                stage = "verify-before-rename";
                VerifyCore();
                if (ValidateFile(temporary, temporaryName) != temporaryIdentity) throw Recovery("The temporary metadata identity changed.");
                using (var current = OpenRelative(simpleFileName, GenericRead, 5, OpenExisting, 0, true))
                {
                    var currentIdentity = current is null ? (FileIdentity?)null : ValidateFile(current, simpleFileName);
                    if (currentIdentity != targetIdentity) throw Recovery("The target metadata identity changed before publication.");
                    if (expected is not null)
                    {
                        var actual = Read(simpleFileName);
                        if (actual is null || !actual.AsSpan().SequenceEqual(expected))
                            throw Recovery("The expected metadata changed before publication.");
                    }
                }
                // Non-POSIX native replacement refuses an existing target with
                // open handles, including our inspection handle. The coordinator
                // holds its exclusive ownership lock across this publication.
                // Keep the verified target identity value, then close this handle
                // before rename; no shared-delete/POSIX relaxation is required.
                target?.Dispose();
                stage = "rename-relative";
                RenameRelative(temporary, simpleFileName, targetIdentity is not null);
                renamed = true;
                stage = "flush-published";
                temporaryStream.Flush(true);
                stage = "verify-published";
                if (ValidateFile(temporary, simpleFileName) != temporaryIdentity) throw Recovery("The published metadata identity changed.");
                VerifyCore();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Delete by our retained handle only, never by an attacker-rebindable path.
                // A successful rename with uncertain confirmation stays on disk for recovery.
                if (!renamed && temporary is { IsClosed: false, IsInvalid: false })
                {
                    var disposition = Marshal.AllocHGlobal(sizeof(int));
                    try
                    {
                        Marshal.WriteInt32(disposition, 1);
                        if (!SetFileInformationByHandle(temporary, 4, disposition, sizeof(int)))
                            throw Recovery("Metadata publication failed at " + stage + " (" + ErrorCode(error) +
                                "); owned temporary-file cleanup failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").");
                    }
                    finally { Marshal.FreeHGlobal(disposition); }
                }
                if (error is ContractError) throw;
                throw Recovery("Metadata publication failed at " + stage + " (" + ErrorCode(error) + ").");
            }
            finally
            {
                try { temporaryStream?.Dispose(); }
                finally { temporary?.Dispose(); }
            }
        }
    }

    // The provisioning manifest is the only client-readable object in the
    // coordination store. It is a static locator; readiness still requires the
    // authenticated record and live service proof.
    internal byte[]? ReadManifest(SecurityIdentifier? owner = null)
    {
        lock (gate)
        {
            try
            {
                return ReadManifestCore(owner);
            }
            catch (Exception error) when (error is not OutOfMemoryException and not ContractError)
            {
                throw Recovery("The provisioning manifest could not be read safely.");
            }
        }
    }

    internal void PublishManifest(byte[] bytes, SecurityIdentifier? owner = null) =>
        PublishManifestCore(bytes, owner, replace: false);

    // Rollback replaces the target locator with the frozen original manifest only
    // after the existing publication parses as a complete, tamper-evident manifest.
    internal void ReplaceManifest(byte[] bytes, SecurityIdentifier? owner = null) =>
        PublishManifestCore(bytes, owner, replace: true);

    private void PublishManifestCore(byte[] bytes, SecurityIdentifier? owner, bool replace)
    {
        lock (gate)
        {
            if (planObservation) throw Recovery("A plan observation lease cannot publish the manifest.");
            if (bytes is null || bytes.Length > AuthorityJson.MaxBytes)
                throw Recovery("The provisioning manifest exceeds its publication bound.");
            try
            {
                var existing = ReadManifestCore(owner);
                if (existing is not null)
                {
                    if (existing.AsSpan().SequenceEqual(bytes)) return;
                    if (!replace) throw Recovery("The published provisioning manifest differs from the frozen operation.");
                    _ = ProvisioningManifestContract.Read(existing);
                }
                VerifyCore();
                owner ??= ProvisioningStoreCreator.ReadDescriptor(directory).Owner ??
                    throw Recovery("The coordination store owner is unavailable.");
                var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
                var descriptor = ProvisioningStoreCreator.BuildManifestDescriptor(owner, serviceSid);
                var temporaryName = ".chipdeck-manifest-" + Guid.NewGuid().ToString("N") + ".tmp";
                SafeFileHandle? temporary = null;
                FileStream? stream = null;
                var renamed = false;
                try
                {
                    temporary = ProvisioningStoreCreator.CreatePayloadFileRelative(directory, temporaryName, descriptor,
                        deleteAccess: true);
                    var identity = ValidateManifestFile(temporary, temporaryName, owner);
                    stream = new FileStream(temporary, FileAccess.ReadWrite, 4096, false);
                    stream.Write(bytes);
                    stream.Flush(true);
                    VerifyCore();
                    if (ValidateManifestFile(temporary, temporaryName, owner) != identity)
                        throw Recovery("The temporary provisioning manifest identity changed.");
                    RenameRelative(temporary, ManifestFile, replace);
                    renamed = true;
                    stream.Flush(true);
                    if (ValidateManifestFile(temporary, ManifestFile, owner) != identity)
                        throw Recovery("The published provisioning manifest identity changed.");
                    VerifyCore();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (!renamed && temporary is { IsClosed: false, IsInvalid: false })
                    {
                        var disposition = Marshal.AllocHGlobal(sizeof(int));
                        try
                        {
                            Marshal.WriteInt32(disposition, 1);
                            _ = SetFileInformationByHandle(temporary, 4, disposition, sizeof(int));
                        }
                        finally { Marshal.FreeHGlobal(disposition); }
                    }
                    throw;
                }
                finally
                {
                    try { stream?.Dispose(); }
                    finally { temporary?.Dispose(); }
                }
            }
            catch (ContractError) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw Recovery("Provisioning manifest publication failed (" + error.GetType().Name + ").");
            }
        }
    }

    private byte[]? ReadManifestCore(SecurityIdentifier? owner)
    {
        VerifyCore();
        using var handle = OpenRelative(ManifestFile, GenericRead, 5, OpenExisting, 0, true);
        if (handle is null) { VerifyCore(); return null; }
        var original = ValidateManifestFile(handle, ManifestFile, owner);
        using var stream = new FileStream(handle, FileAccess.Read, 4096, false);
        if (stream.Length > AuthorityJson.MaxBytes) throw Recovery("The provisioning manifest exceeds its read bound.");
        var bytes = new byte[checked((int)stream.Length)];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = stream.Read(bytes, offset, bytes.Length - offset);
            if (count == 0) throw Recovery("The provisioning manifest ended during its read.");
            offset += count;
        }
        if (ValidateManifestFile(handle, ManifestFile, owner) != original || stream.ReadByte() != -1)
            throw Recovery("The provisioning manifest changed during its read.");
        VerifyCore();
        return bytes;
    }

    private FileIdentity ValidateManifestFile(SafeFileHandle handle, string name, SecurityIdentifier? expectedOwner)
    {
        Check(GetFileInformationByHandle(handle, out var info));
        if ((info.Attributes & (0x10u | 0x400u)) != 0 || info.Links != 1 || GetFileType(handle) != 1)
            throw Recovery("The provisioning manifest must be a regular, non-reparse, single-link file.");
        var actual = FinalPath(handle, 1);
        if (!actual.Equals(volumePath.TrimEnd('\\') + "\\" + name, StringComparison.OrdinalIgnoreCase))
            throw Recovery("The provisioning manifest is outside the retained directory or has another name.");
        var id = Identity(handle);
        if (id.Volume != identity.Volume) throw Recovery("The provisioning manifest is on another volume.");
        expectedOwner ??= ProvisioningStoreCreator.ReadDescriptor(directory).Owner ??
            throw Recovery("The coordination store owner is unavailable.");
        ProvisioningStoreCreator.VerifyManifestDescriptor(ProvisioningStoreCreator.ReadDescriptor(handle), expectedOwner,
            new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)));
        return id;
    }

    private SafeFileHandle? OpenRelative(string name, uint access, uint share, uint disposition, uint options, bool missingAllowed, bool exclusive = false, bool directoryFile = false, string? busyCode = null) =>
        OpenRelativeAt(directory, name, access, share, disposition, options, missingAllowed, exclusive, directoryFile, busyCode);

    private static SafeFileHandle? OpenRelativeAt(SafeFileHandle parent, string name, uint access, uint share, uint disposition,
        uint options, bool missingAllowed, bool exclusive = false, bool directoryFile = false, string? busyCode = null)
    {
        // A leaf-only UNICODE_STRING plus RootDirectory prevents an alias/ancestor
        // retarget between validation and CreateFile from redirecting the operation.
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var retained = false;
        try
        {
            parent.DangerousAddRef(ref retained);
            Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)(name.Length * 2)), MaximumLength = checked((ushort)((name.Length + 1) * 2)), Buffer = text }, unicode, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(), ObjectName = unicode, Attributes = 0x40 };
            // A publication renames its exclusively held temporary onto this name, so a
            // concurrent non-exclusive open can transiently see a Windows sharing violation
            // or lock violation until the publisher closes its handle. Retry those, like any
            // reader of an atomically replaced file, instead of reporting recovery.
            var retryUntil = Environment.TickCount64 + 250;
            while (true)
            {
                var status = NtCreateFile(out var handle, access | Synchronize, ref attributes, out _, IntPtr.Zero, 0x80, share,
                    disposition, options | SynchronousNonAlert | (directoryFile ? 0x1u : NonDirectoryFile) | OpenReparsePoint, IntPtr.Zero, 0);
                if (status >= 0 && !handle.IsInvalid) return handle;
                handle.Dispose();
                var error = RtlNtStatusToDosError(status);
                if (missingAllowed && error == 2) return null;
                if (exclusive && (error is 32 or 33 || disposition == CreateNew && error is 80 or 183))
                    throw new ContractError("ResourceBusy", "The ownership file is held by another owner.");
                if (!exclusive && error is 32 or 33 && Environment.TickCount64 < retryUntil)
                {
                    Thread.Sleep(5);
                    continue;
                }
                if (!exclusive && error is 32 or 33 && busyCode is not null)
                    throw new ContractError(busyCode, "The ownership file is held by a live writer.");
                throw Recovery("The relative metadata file could not be opened (" + error.ToString(CultureInfo.InvariantCulture) + ").");
            }
        }
        finally
        {
            if (retained) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
        }
    }

    internal FileIdentity GetOwnershipLockIdentity(FileStream stream, string name)
    {
        lock (gate)
        {
            VerifyCore();
            return ValidateFile(stream.SafeFileHandle, name);
        }
    }

    private FileIdentity ValidateFile(SafeFileHandle handle, string name)
    {
        Check(GetFileInformationByHandle(handle, out var info));
        if ((info.Attributes & (0x10u | 0x400u)) != 0 || info.Links != 1 || GetFileType(handle) != 1)
            throw Recovery("Metadata must be a regular, non-reparse, single-link file.");
        var actual = FinalPath(handle, 1);
        if (!actual.Equals(volumePath.TrimEnd('\\') + "\\" + name, StringComparison.OrdinalIgnoreCase))
            throw Recovery("The metadata file is outside the retained directory or has another name.");
        var id = Identity(handle);
        if (id.Volume != identity.Volume) throw Recovery("The metadata file is on another volume.");
        if (coordinator is not null) CoordinationAcl.VerifyRecord(handle, coordinator);
        return id;
    }

    private void RenameRelative(SafeFileHandle file, string name, bool replace)
    {
        // FILE_RENAME_INFORMATION, x64: BOOLEAN/flags union at 0, HANDLE at 8,
        // DWORD FileNameLength at 16, variable WCHAR filename at 20 (sizeof=24).
        // Use the native relative-handle contract directly: the Win32
        // SetFileInformationByHandle rename adapter rejects this root-relative
        // request with ERROR_INVALID_PARAMETER on the verified target Windows.
        var filename = Encoding.Unicode.GetBytes(name);
        var size = checked(24 + filename.Length);
        var buffer = Marshal.AllocHGlobal(size);
        var retained = false;
        try
        {
            directory.DangerousAddRef(ref retained);
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, replace ? 1 : 0);
            Marshal.WriteIntPtr(buffer, 8, directory.DangerousGetHandle());
            Marshal.WriteInt32(buffer, 16, filename.Length);
            Marshal.Copy(filename, 0, IntPtr.Add(buffer, 20), filename.Length);
            var status = NtSetInformationFile(file, out _, buffer, checked((uint)size), 10); // FileRenameInformation
            if (status != 0)
                throw Recovery("Native relative rename failed (ntstatus=" + unchecked((uint)status).ToString("x8", CultureInfo.InvariantCulture) +
                    ",win32=" + RtlNtStatusToDosError(status).ToString(CultureInfo.InvariantCulture) + ").");
        }
        finally
        {
            if (retained) directory.DangerousRelease();
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static SafeFileHandle OpenDirectory(string path, bool fixedPath)
    {
        const uint access = 0x001000A0; // READ_ATTRIBUTES | TRAVERSE | SYNCHRONIZE
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        const uint readControl = 0x00020000;
        var handle = CreateFile(path, fixedPath ? access | readControl : access, 3, IntPtr.Zero, 3,
            fixedPath ? backupSemantics | openReparsePoint : backupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) return handle; // deny delete and rename sharing
        handle.Dispose();
        throw Recovery("The directory cannot be retained without delete sharing.");
    }

    private static FileIdentity DirectoryIdentity(SafeFileHandle handle)
    {
        Check(GetFileInformationByHandle(handle, out var info));
        if ((info.Attributes & 0x10) == 0 || (info.Attributes & 0x400) != 0 || GetFileType(handle) != 1)
            throw Recovery("The resolved target is not a regular local directory.");
        return Identity(handle);
    }

    private static FileIdentity Identity(SafeFileHandle handle)
    {
        Check(GetFileInformationByHandleEx(handle, 18, out var id, (uint)Marshal.SizeOf<FileIdInformation>()));
        if (id.Low == 0 && id.High == 0) throw Recovery("A stable FILE_ID_INFO identity is unavailable.");
        return new(id.Volume, id.Low, id.High);
    }

    private static string FinalPath(SafeFileHandle handle, uint flags)
    {
        var text = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, flags);
        if (length == 0 || length >= text.Capacity) throw Recovery("The physical path is unavailable.");
        return text.ToString().TrimEnd('\\');
    }

    private static string VolumeRoot(string path)
    {
        if (!path.StartsWith("\\\\?\\Volume{", StringComparison.OrdinalIgnoreCase)) throw Recovery("A local volume GUID is required.");
        var end = path.IndexOf('}');
        if (end <= 11 || !Guid.TryParse(path.AsSpan(11, end - 11), out var guid) || guid == Guid.Empty ||
            (end + 1 < path.Length && path[end + 1] != '\\')) throw Recovery("The volume GUID is invalid.");
        return path[..(end + 1)] + "\\";
    }

    private static void RequireSupportedVolume(SafeFileHandle handle)
    {
        var filesystem = new StringBuilder(64);
        Check(GetVolumeInformationByHandle(handle, null, 0, out _, out _, out _, filesystem, (uint)filesystem.Capacity));
        if (filesystem.ToString() is not ("NTFS" or "ReFS")) throw Recovery("The filesystem cannot provide supported ownership guarantees.");
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw Recovery("Metadata names must be simple local file names.");
    }

    private static ContractError Recovery(string message) => new("OwnerRecoveryRequired", message);
    private static string ErrorCode(Exception error) => error is Win32Exception native
        ? "win32=" + native.NativeErrorCode.ToString(CultureInfo.InvariantCulture)
        : "type=" + error.GetType().Name + ",hresult=" + error.HResult.ToString("x8", CultureInfo.InvariantCulture);
    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            try { directory.Dispose(); }
            finally
            {
                try
                {
                    for (var index = anchors.Length - 1; index >= 0; index--) anchors[index].Dispose();
                }
                finally
                {
                    if (ownsProvisioningParent) provisioningParent?.Dispose();
                }
            }
        }
    }

    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High)
    {
        internal string Key => FormattableString.Invariant($"{Volume:x16}:{Low:x16}{High:x16}");
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInformation { public ulong Volume; public ulong Low; public ulong High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME AccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME WriteTime;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdInformation information, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, StringBuilder? volumeName, uint volumeSize,
        out uint serial, out uint maximumComponent, out uint flags, StringBuilder filesystemName, uint filesystemSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, IntPtr information, uint size);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes, out IoStatusBlock ioStatus,
        IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(SafeFileHandle file, IntPtr eventHandle, IntPtr apcRoutine, IntPtr apcContext,
        out IoStatusBlock ioStatus, IntPtr fileInformation, uint length, int informationClass,
        [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry, IntPtr fileName,
        [MarshalAs(UnmanagedType.U1)] bool restartScan);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatus,
        IntPtr information, uint size, int kind);
}
