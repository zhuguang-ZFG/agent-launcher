using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal static class CoordinationAcl
{
    private const uint Delete = 0x00010000;
    private const uint ChangeSecurity = 0x000C0000; // WRITE_DAC | WRITE_OWNER
    private const uint GenericMutation = 0x50000000; // GENERIC_ALL | GENERIC_WRITE
    private const uint ReplaceChild = 0x40; // FILE_DELETE_CHILD
    private const uint WriteRecords = 0x42; // FILE_ADD_FILE | FILE_DELETE_CHILD
    private const uint ReadOnly = 0xA01200A9; // GENERIC_READ/EXECUTE, read control, sync, read/list/EA/attrs and traverse
    private const uint WriteFile = 0x40010116; // generic write, delete, write data/append/EA/attributes
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    internal static void VerifyAnchor(SafeFileHandle handle) => VerifyAnchor(Read(handle));

    internal static string DescriptorDigest(SafeFileHandle handle)
    {
        var result = GetSecurityInfo(handle, 1, 0x7, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) throw Unavailable();
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 131_072) throw Unavailable();
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, (int)length);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    internal static void VerifyAnchor(RawSecurityDescriptor security)
    {
        if (!IsAdministrator(security.Owner) && security.Owner != TrustedInstaller) throw Unavailable();
        foreach (var ace in AllowRules(security))
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 || IsAdministrator(ace.SecurityIdentifier) || ace.SecurityIdentifier == TrustedInstaller)
                continue;
            // Stock Windows grants creation in ProgramData. Replacement of an existing child must remain privileged.
            if ((unchecked((uint)ace.AccessMask) & (Delete | ChangeSecurity | GenericMutation | ReplaceChild)) != 0) throw Unavailable();
        }
    }

    internal static void VerifyStore(SafeFileHandle handle, SecurityIdentifier coordinator) => VerifyStore(Read(handle), coordinator);

    internal static void VerifyStore(RawSecurityDescriptor security, SecurityIdentifier coordinator)
    {
        if (!IsAdministrator(security.Owner) || (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0) throw Unavailable();
        foreach (var ace in AllowRules(security))
        {
            var sid = ace.SecurityIdentifier;
            if (IsAdministrator(sid)) continue;
            var rights = unchecked((uint)ace.AccessMask);
            var allowed = ReadOnly;
            if (sid == coordinator)
            {
                var fileOnly = (ace.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit | AceFlags.InheritOnly)) ==
                    (AceFlags.ObjectInherit | AceFlags.InheritOnly);
                allowed |= fileOnly ? WriteFile : WriteRecords;
            }
            if ((rights & ~allowed) != 0) throw Unavailable();
        }
    }

    internal static void VerifyRecord(SafeFileHandle handle, SecurityIdentifier coordinator)
    {
        var security = Read(handle);
        // The coordinator may own a newly published file: it already has exclusive replacement rights.
        // No other non-administrator may own it or receive mutation rights from its own DACL.
        if (!IsAdministrator(security.Owner) && security.Owner != coordinator) throw Unavailable();
        foreach (var ace in AllowRules(security))
        {
            if (IsAdministrator(ace.SecurityIdentifier)) continue;
            var allowed = ReadOnly | (ace.SecurityIdentifier == coordinator ? WriteFile : 0);
            if ((unchecked((uint)ace.AccessMask) & ~allowed) != 0) throw Unavailable();
        }
    }

    private static bool IsAdministrator(SecurityIdentifier? sid) => sid == System || sid == Administrators;

    private static IEnumerable<CommonAce> AllowRules(RawSecurityDescriptor security)
    {
        if (security.DiscretionaryAcl is not { } acl) throw Unavailable();
        foreach (var entry in acl)
        {
            if (entry is not CommonAce { IsCallback: false } ace) throw Unavailable();
            if (ace.AceQualifier == AceQualifier.AccessAllowed) yield return ace;
            else if (ace.AceQualifier != AceQualifier.AccessDenied) throw Unavailable();
        }
    }

    private static RawSecurityDescriptor Read(SafeFileHandle handle)
    {
        var result = GetSecurityInfo(handle, 1, 0x5, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) throw Unavailable();
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 131_072) throw Unavailable();
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, (int)length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        catch (ArgumentException) { throw Unavailable(); }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    private static ContractError Unavailable() => new("HostAuthorityUnavailable", "The fixed coordination directory has untrusted access control.");

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
