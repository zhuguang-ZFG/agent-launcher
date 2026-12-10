using System.Security.AccessControl;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// A frozen description of the only supported coordinator service installation.
// This type describes configuration; it does not create or change an SCM object.
internal sealed record InstallationSpec(
    string ServiceName,
    string AccountName,
    string ServiceSid,
    uint ServiceType,
    uint StartType,
    uint ErrorControl,
    string ImagePath)
{
    internal uint ServiceSidType => CoordinatorServiceInstallation.RestrictedServiceSidType;
}

internal static class CoordinatorServiceInstallation
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceErrorNormal = 0x00000001;
    private const uint ServiceSidTypeRestricted = 0x00000003;
    private const uint FullControl = 0x000F01FF;

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier AuthenticatedUsersSid = new(WellKnownSidType.AuthenticatedUserSid, null);

    // Kept in the source contract so that the later, authorized SCM writer can
    // apply exactly the descriptor already enforced by CoordinatorServiceProcessProof.
    internal static string ServiceSecurityDescriptorSddl { get; } = CreateServiceSecurityDescriptor();

    // The digest is the sole caller-controlled value. Every service identity,
    // option, directory, executable name, and argument is fixed here.
    internal static InstallationSpec BuildSpec(string payloadDigest)
    {
        if (!IsLowercaseSha256(payloadDigest))
            throw new ArgumentException("A lowercase SHA-256 payload digest is required.", nameof(payloadDigest));

        var storePath = FixedCoordinationStore.ResolvePath();
        var programData = Path.GetDirectoryName(storePath);
        if (string.IsNullOrWhiteSpace(programData) || !Path.IsPathFullyQualified(programData))
            throw new ContractError("HostAuthorityUnavailable", "The ProgramData Known Folder path is unavailable.");

        var executable = Path.Combine(programData, CoordinatorServiceInspection.ServiceName, "bin", payloadDigest,
            "AgentLauncher.Host.exe");
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            throw new ContractError("HostAuthorityUnavailable", "The fixed service executable path is invalid.");

        return new InstallationSpec(
            CoordinatorServiceInspection.ServiceName,
            AuthorityPlanning.AccountName,
            AuthorityPlanning.ServiceSid(CoordinatorServiceInspection.ServiceName),
            ServiceWin32OwnProcess,
            ServiceAutoStart,
            ServiceErrorNormal,
            "\"" + executable + "\" authority serve");
    }

    // The helper may transfer authority only after the original intent is durable,
    // the fixed service is registered, and the helper has released the original lock.
    internal static bool ValidateHandoffOrder(bool intentFlushed, bool serviceRegistered, bool helperLockReleased) =>
        intentFlushed && serviceRegistered && helperLockReleased;

    // SCM error translation is read-only and stable across caller locales.
    internal static string TranslateNativeError(uint error) => error switch
    {
        5 => "AccessDenied",
        1060 => "ServiceAbsent",
        1072 => "ServiceMarkedForDelete",
        1073 => "ServiceAlreadyExists",
        _ => "Win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    internal static uint RestrictedServiceSidType => ServiceSidTypeRestricted;

    internal static bool HasExactServiceSecurityDescriptor(string? sddl)
    {
        if (sddl is null) return false;
        RawSecurityDescriptor descriptor;
        try { descriptor = new RawSecurityDescriptor(sddl); }
        catch (ArgumentException) { return false; }
        if (descriptor.Owner != SystemSid || descriptor.Group != SystemSid ||
            descriptor.DiscretionaryAcl is not { Count: 4 } acl ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0) return false;
        var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (GenericAce genericAce in acl)
        {
            if (genericAce is not CommonAce { IsCallback: false } ace || ace.AceQualifier != AceQualifier.AccessAllowed ||
                ace.AceFlags != AceFlags.None || !seen.Add(ace.SecurityIdentifier.Value)) return false;
            var expected = ace.SecurityIdentifier == serviceSid || ace.SecurityIdentifier == AuthenticatedUsersSid ? 0x20005u :
                ace.SecurityIdentifier == SystemSid || ace.SecurityIdentifier == AdministratorsSid ? FullControl : 0u;
            if (expected == 0 || unchecked((uint)ace.AccessMask) != expected) return false;
        }
        return seen.Count == 4;
    }

    private static string CreateServiceSecurityDescriptor()
    {
        var acl = new RawAcl(2, 4);
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)FullControl),
            SystemSid, false, null));
        acl.InsertAce(1, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)FullControl),
            AdministratorsSid, false, null));
        // The restricted virtual service must query its own OS-backed proof.
        // QUERY_CONFIG | QUERY_STATUS | READ_CONTROL grants no SCM mutation.
        acl.InsertAce(2, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x20005,
            new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)), false, null));
        // Unprivileged clients may read the fixed service state and evidence;
        // the same read-only mask cannot change, start, stop or delete it.
        acl.InsertAce(3, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x20005,
            AuthenticatedUsersSid, false, null));
        var descriptor = new RawSecurityDescriptor(ControlFlags.SelfRelative | ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, SystemSid, SystemSid, null, acl);
        return descriptor.GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
    }

    private static bool IsLowercaseSha256(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
