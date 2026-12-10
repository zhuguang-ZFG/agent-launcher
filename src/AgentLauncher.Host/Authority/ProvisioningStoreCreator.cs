using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

/// <summary>Creates the fixed machine trust anchor exactly once from a retained parent lease.</summary>
internal static class ProvisioningStoreCreator
{
    private const uint GenericReadExecute = 0xA0000000;
    private const uint ReadControl = 0x00020000;
    private const uint Synchronize = 0x00100000;
    private const uint TraverseAndMetadata = 0x001200A9;
    private const uint WriteRecords = 0x42; // FILE_ADD_FILE | FILE_DELETE_CHILD
    private const uint WriteFile = 0x40010116; // constrained generic file write
    private const uint FullControl = 0x001F01FF;
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);

    internal static DirectoryLease CreateExpectedAbsent(DirectoryLease retainedProgramDataParent, string leafName,
        SecurityIdentifier coordinatorSid)
    {
        ArgumentNullException.ThrowIfNull(retainedProgramDataParent);
        ArgumentNullException.ThrowIfNull(coordinatorSid);
        if (leafName != AuthorityPlanning.ServiceName ||
            coordinatorSid != new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)) ||
            !StringComparer.OrdinalIgnoreCase.Equals(retainedProgramDataParent.Path,
                Path.GetDirectoryName(FixedCoordinationStore.ResolvePath())))
            throw Recovery("Only the fixed machine coordination location and service SID may be provisioned.");
        return retainedProgramDataParent.CreateExpectedAbsent(leafName, coordinatorSid);
    }

    internal static DirectoryLease CreateExpectedAbsentForTest(DirectoryLease retainedFixtureParent, string leafName,
        SecurityIdentifier coordinatorSid, SecurityIdentifier fixtureOwner, Action? beforePostCreateVerification = null)
    {
        ArgumentNullException.ThrowIfNull(retainedFixtureParent);
        ArgumentNullException.ThrowIfNull(coordinatorSid);
        ArgumentNullException.ThrowIfNull(fixtureOwner);
        if (!IsServiceSid(coordinatorSid)) throw Recovery("A fixed virtual service SID is required.");
        return retainedFixtureParent.CreateExpectedAbsentForTest(leafName, coordinatorSid, fixtureOwner, beforePostCreateVerification);
    }

    internal static RawSecurityDescriptor BuildProtectedDescriptor(SecurityIdentifier coordinatorSid)
        => BuildProtectedDescriptor(coordinatorSid, Administrators, Administrators);

    internal static RawSecurityDescriptor BuildProtectedDescriptor(SecurityIdentifier coordinatorSid,
        SecurityIdentifier owner, SecurityIdentifier group)
    {
        if (!IsServiceSid(coordinatorSid)) throw Recovery("A fixed virtual service SID is required.");
        var dacl = new RawAcl(GenericAcl.AclRevision, 7);
        var inherited = AceFlags.ObjectInherit | AceFlags.ContainerInherit;
        Add(Administrators, FullControl, inherited);
        Add(System, FullControl, inherited);
        if (owner != Administrators && owner != System) Add(owner, FullControl, inherited);
        Add(coordinatorSid, GenericReadExecute | ReadControl | Synchronize, inherited);
        Add(coordinatorSid, TraverseAndMetadata | WriteRecords, AceFlags.None);
        Add(coordinatorSid, WriteFile, AceFlags.ObjectInherit | AceFlags.InheritOnly);
        // Ordinary clients may traverse to the client-readable provisioning
        // manifest. This grants no listing, record read or mutation.
        Add(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), 0x00100020, AceFlags.None);
        return new RawSecurityDescriptor(ControlFlags.SelfRelative | ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, owner, group, null, dacl);

        void Add(SecurityIdentifier sid, uint accessMask, AceFlags flags) => dacl.InsertAce(dacl.Count,
            new CommonAce(flags, AceQualifier.AccessAllowed, unchecked((int)accessMask), sid, false, null));
    }

    internal static RawSecurityDescriptor BuildPayloadDirectoryDescriptor(SecurityIdentifier coordinatorSid) =>
        BuildPayloadDescriptor(coordinatorSid, Administrators);

    internal static RawSecurityDescriptor BuildPayloadDirectoryDescriptorForTest(SecurityIdentifier coordinatorSid,
        SecurityIdentifier fixtureOwner) => BuildPayloadDescriptor(coordinatorSid, fixtureOwner);

    internal static RawSecurityDescriptor BuildPayloadFileDescriptor(SecurityIdentifier coordinatorSid, SecurityIdentifier? owner = null) =>
        BuildPayloadDescriptor(coordinatorSid, owner ?? Administrators);

    // The provisioning manifest is a static locator, not readiness evidence.
    // Protected SYSTEM/owner full control, service read and ordinary-user read
    // (never write/delete) let unprivileged clients find the fixed service while
    // keeping the record itself inaccessible.
    internal static RawSecurityDescriptor BuildManifestDescriptor(SecurityIdentifier owner, SecurityIdentifier serviceSid)
    {
        if (!IsServiceSid(serviceSid)) throw Recovery("A fixed virtual service SID is required.");
        const uint readExecute = 0x001200A9; // FILE_GENERIC_READ | FILE_GENERIC_EXECUTE
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var acl = new RawAcl(GenericAcl.AclRevision, 4);
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
            unchecked((int)FullControl), System, false, null));
        if (owner != System)
            acl.InsertAce(1, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
                unchecked((int)FullControl), owner, false, null));
        acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
            unchecked((int)readExecute), serviceSid, false, null));
        acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
            unchecked((int)readExecute), users, false, null));
        return new RawSecurityDescriptor(ControlFlags.SelfRelative | ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, owner, owner, null, acl);
    }

    internal static void VerifyManifestDescriptor(RawSecurityDescriptor descriptor, SecurityIdentifier expectedOwner,
        SecurityIdentifier serviceSid)
    {
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var expectedCount = expectedOwner == System ? 3 : 4;
        if (!IsServiceSid(serviceSid) || descriptor.Owner != expectedOwner || descriptor.Group != expectedOwner ||
            descriptor.DiscretionaryAcl is not { } acl || acl.Count != expectedCount ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            throw Recovery("The provisioning manifest requires a protected owner/SYSTEM descriptor with service and user read.");
        var system = false;
        var owner = false;
        var service = false;
        var user = false;
        foreach (GenericAce genericAce in acl)
        {
            if (genericAce is not CommonAce { IsCallback: false } ace || ace.AceQualifier != AceQualifier.AccessAllowed ||
                ace.AceFlags != AceFlags.None)
                throw Recovery("The provisioning manifest contains an unsupported or inheritable access rule.");
            var sid = ace.SecurityIdentifier;
            var rights = unchecked((uint)ace.AccessMask);
            if (sid == System && !system && rights == 0x001F01FF) system = true;
            else if (sid == expectedOwner && !owner && rights == 0x001F01FF) owner = true;
            else if (sid == serviceSid && !service && rights == 0x001200A9) service = true;
            else if (sid == users && !user && rights == 0x001200A9) user = true;
            else throw Recovery("The provisioning manifest grants access beyond SYSTEM/owner full control and service/user read.");
        }
        if (!system || expectedOwner != System && !owner || !service || !user)
            throw Recovery("The provisioning manifest descriptor is missing a required principal.");
    }

    private static RawSecurityDescriptor BuildPayloadDescriptor(SecurityIdentifier coordinatorSid, SecurityIdentifier owner)
    {
        if (!IsServiceSid(coordinatorSid)) throw Recovery("A fixed virtual service SID is required.");
        const uint fullControl = 0x001F01FF;
        const uint serviceReadExecute = 0x001200A9; // mapped FILE_GENERIC_READ | FILE_GENERIC_EXECUTE
        var inherited = AceFlags.ObjectInherit | AceFlags.ContainerInherit;
        var acl = new RawAcl(GenericAcl.AclRevision, 3);
        acl.InsertAce(0, new CommonAce(inherited, AceQualifier.AccessAllowed, unchecked((int)fullControl), System, false, null));
        if (owner != System) acl.InsertAce(1, new CommonAce(inherited, AceQualifier.AccessAllowed, unchecked((int)fullControl), owner, false, null));
        acl.InsertAce(acl.Count, new CommonAce(inherited, AceQualifier.AccessAllowed, unchecked((int)serviceReadExecute), coordinatorSid, false, null));
        return new RawSecurityDescriptor(ControlFlags.SelfRelative | ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, owner, owner, null, acl);
    }

    internal static void VerifyPayloadDirectoryDescriptor(RawSecurityDescriptor descriptor, SecurityIdentifier coordinatorSid)
        => VerifyPayloadDescriptor(descriptor, coordinatorSid, Administrators);

    internal static void VerifyPayloadDirectoryDescriptorForTest(RawSecurityDescriptor descriptor,
        SecurityIdentifier coordinatorSid, SecurityIdentifier fixtureOwner) => VerifyPayloadDescriptor(descriptor, coordinatorSid, fixtureOwner);

    internal static void VerifyPayloadFileDescriptor(RawSecurityDescriptor descriptor, SecurityIdentifier coordinatorSid,
        SecurityIdentifier? owner = null) => VerifyPayloadDescriptor(descriptor, coordinatorSid, owner ?? Administrators);

    private static void VerifyPayloadDescriptor(RawSecurityDescriptor descriptor, SecurityIdentifier coordinatorSid, SecurityIdentifier expectedOwner)
    {
        var expectedAceCount = expectedOwner == System ? 2 : 3;
        if (!IsServiceSid(coordinatorSid) || descriptor.Owner != expectedOwner || descriptor.Group != expectedOwner ||
            descriptor.DiscretionaryAcl is not { } acl || acl.Count != expectedAceCount ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            throw Recovery("Payload objects require a protected Administrators-owned/grouped descriptor with the exact principals.");
        var system = false;
        var admins = false;
        var service = false;
        foreach (GenericAce genericAce in acl)
        {
            if (genericAce is not CommonAce { IsCallback: false } ace || ace.AceQualifier != AceQualifier.AccessAllowed ||
                ace.AceFlags != (AceFlags.ObjectInherit | AceFlags.ContainerInherit))
                throw Recovery("Payload objects contain an unsupported or unprotected access rule.");
            var sid = ace.SecurityIdentifier;
            var rights = unchecked((uint)ace.AccessMask);
            if (sid == System && !system && rights == 0x001F01FF) system = true;
            else if (sid == expectedOwner && !admins && rights == 0x001F01FF) admins = true;
            else if (sid == coordinatorSid && !service && rights == 0x001200A9) service = true;
            else throw Recovery("Payload access is broader than SYSTEM/Administrators full control and service read/execute.");
        }
        if (!system || !admins || !service)
            throw Recovery("Payload descriptor is missing a required principal.");
    }

    internal static SafeFileHandle CreateRelative(SafeFileHandle parent, string name, RawSecurityDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw Recovery("A single local directory leaf is required.");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var security = Marshal.AllocHGlobal(bytes.Length);
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var retained = false;
        try
        {
            Marshal.Copy(bytes, 0, security, bytes.Length);
            parent.DangerousAddRef(ref retained);
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)),
                Buffer = text
            }, unicode, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode,
                Attributes = 0x40, // OBJ_CASE_INSENSITIVE
                SecurityDescriptor = security
            };
            const uint desiredAccess = TraverseAndMetadata | WriteRecords;
            const uint options = 0x00000001 | 0x00000020 | 0x00200000; // DIRECTORY | SYNCHRONOUS | OPEN_REPARSE_POINT
            var status = NtCreateFile(out var child, desiredAccess, ref attributes, out var ioStatus, IntPtr.Zero, 0x10, 3,
                2, options, IntPtr.Zero, 0); // FILE_CREATE: never opens an existing leaf
            if (status >= 0 && !child.IsInvalid && ioStatus.Information.ToUInt64() == 2) return child; // FILE_CREATED
            child.Dispose();
            if (status == StatusObjectNameCollision) throw Recovery("The fixed coordination leaf already exists.");
            throw new Win32Exception(checked((int)RtlNtStatusToDosError(status)));
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { throw Recovery("The coordination directory creation outcome requires recovery (" + error.GetType().Name + ")."); }
        finally
        {
            if (retained) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(security);
        }
    }

    internal static SafeFileHandle CreatePayloadFileRelative(SafeFileHandle parent, string name, RawSecurityDescriptor descriptor,
        bool deleteAccess = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Contains('/') || name.Contains('\\') || name.Contains(':') || name.Contains('\0'))
            throw Recovery("A single payload file leaf is required.");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var security = Marshal.AllocHGlobal(bytes.Length);
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var retained = false;
        try
        {
            Marshal.Copy(bytes, 0, security, bytes.Length);
            parent.DangerousAddRef(ref retained);
            Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)), Buffer = text }, unicode, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(), ObjectName = unicode, Attributes = 0x40, SecurityDescriptor = security };
            var access = 0x40020080u | 0x00100000u | (deleteAccess ? 0x00010000u : 0u); // GENERIC_WRITE | READ_CONTROL | READ_ATTRIBUTES | SYNCHRONIZE[ | DELETE]
            const uint shareRead = 0x00000001;
            const uint options = 0x00000040 | 0x00000020 | 0x00200000; // NON_DIRECTORY | SYNCHRONOUS | OPEN_REPARSE_POINT
            var status = NtCreateFile(out var file, access, ref attributes, out var io, IntPtr.Zero, 0, shareRead,
                2, options, IntPtr.Zero, 0); // FILE_CREATE only
            if (status < 0 || file.IsInvalid)
            {
                file?.Dispose();
                var code = RtlNtStatusToDosError(status);
                throw Recovery("A payload file could not be created expected-absent (win32=" + code.ToString(CultureInfo.InvariantCulture) + ").");
            }
            if (io.Information != (UIntPtr)2)
            {
                file.Dispose();
                throw Recovery("Native payload creation did not report FILE_CREATED.");
            }
            return file;
        }
        finally
        {
            if (retained) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(security);
        }
    }

    internal static void VerifyOwnerAndGroup(SafeFileHandle handle, SecurityIdentifier coordinatorSid)
    {
        var result = GetSecurityInfo(handle, 1, 0x7, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) throw Recovery("The created directory security descriptor cannot be read.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 131_072) throw Recovery("The created directory security descriptor is invalid.");
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, (int)length);
            VerifyDescriptorPolicy(new RawSecurityDescriptor(bytes, 0), coordinatorSid, Administrators, Administrators);
        }
        catch (ArgumentException) { throw Recovery("The created directory security descriptor is malformed."); }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    internal static void VerifyDescriptorPolicy(RawSecurityDescriptor descriptor, SecurityIdentifier coordinatorSid)
        => VerifyDescriptorPolicy(descriptor, coordinatorSid, Administrators, Administrators);

    internal static void VerifyDescriptorPolicy(RawSecurityDescriptor descriptor, SecurityIdentifier coordinatorSid,
        SecurityIdentifier expectedOwner, SecurityIdentifier expectedGroup)
    {
        if (descriptor.Owner != expectedOwner || descriptor.Group != expectedGroup ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 || descriptor.DiscretionaryAcl is not { } acl)
            throw Recovery("The created directory owner, group, or protected DACL is invalid.");
        var adminSeen = false;
        var systemSeen = false;
        var coordinatorReadSeen = false;
        var coordinatorDirectorySeen = false;
        var coordinatorFileSeen = false;
        var usersSeen = false;
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        foreach (GenericAce genericAce in acl)
        {
            if (genericAce is not CommonAce { IsCallback: false } ace || ace.AceQualifier != AceQualifier.AccessAllowed)
                throw Recovery("The created directory has an unsupported access control entry.");
            var sid = ace.SecurityIdentifier;
            var rights = unchecked((uint)ace.AccessMask);
            if (sid == Administrators || sid == System || sid == expectedOwner)
            {
                if (rights != FullControl || ace.AceFlags != (AceFlags.ObjectInherit | AceFlags.ContainerInherit))
                    throw Recovery("Administrator and SYSTEM access must be inherited full control.");
                if (sid == Administrators) adminSeen = true;
                if (sid == System) systemSeen = true;
                continue;
            }
            if (sid == users)
            {
                if (rights != 0x00100020 || ace.AceFlags != AceFlags.None || usersSeen)
                    throw Recovery("Ordinary-user access must be traverse-only and non-inheritable.");
                usersSeen = true;
                continue;
            }
            if (sid != coordinatorSid) throw Recovery("An unapproved principal has access to the coordination directory.");
            var flags = ace.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit | AceFlags.InheritOnly);
            if (flags == (AceFlags.ObjectInherit | AceFlags.InheritOnly))
            {
                if (rights != WriteFile || coordinatorFileSeen) throw Recovery("The service file rights differ from the provisioning policy.");
                coordinatorFileSeen = true;
            }
            else if (flags == (AceFlags.ObjectInherit | AceFlags.ContainerInherit))
            {
                // The configured self-relative ACE retains GENERIC bits; the filesystem may return
                // its mapped directory equivalent (TRAVERSE_AND_METADATA) when read back by handle.
                var configuredRead = GenericReadExecute | ReadControl | Synchronize;
                if ((rights != configuredRead && rights != TraverseAndMetadata) || coordinatorReadSeen)
                    throw Recovery("The inherited service read rights differ from the provisioning policy (mask=0x" +
                        rights.ToString("x8", CultureInfo.InvariantCulture) + ",flags=" + flags + ").");
                coordinatorReadSeen = true;
            }
            else if (flags == AceFlags.None)
            {
                if (rights != (TraverseAndMetadata | WriteRecords) || coordinatorDirectorySeen)
                    throw Recovery("The service directory rights differ from the provisioning policy.");
                coordinatorDirectorySeen = true;
            }
            else throw Recovery("The service access inheritance is invalid.");
        }
        if (!IsServiceSid(coordinatorSid) || !adminSeen || !systemSeen || !coordinatorReadSeen ||
            !coordinatorDirectorySeen || !coordinatorFileSeen || !usersSeen)
            throw Recovery("The required protected directory principals are missing.");
    }

    internal static RawSecurityDescriptor ReadDescriptor(SafeFileHandle handle)
    {
        var result = GetSecurityInfo(handle, 1, 0x7, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) throw Recovery("The directory security descriptor cannot be read.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 131_072) throw Recovery("The directory security descriptor is invalid.");
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, (int)length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        catch (ArgumentException) { throw Recovery("The directory security descriptor is malformed."); }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    private static bool IsServiceSid(SecurityIdentifier sid)
    {
        // NT SERVICE virtual accounts use S-1-5-80 followed by five sub-authorities.
        var text = sid.Value.Split('-');
        return text.Length == 9 && text[0] == "S" && text[1] == "1" && text[2] == "5" && text[3] == "80" &&
            text.Skip(4).All(part => uint.TryParse(part, out _));
    }

    private static ContractError Recovery(string message) => new("OwnerRecoveryRequired", message);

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

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock ioStatus, IntPtr allocation, uint fileAttributes, uint share, uint disposition,
        uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
