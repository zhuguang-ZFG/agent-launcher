using System.Globalization;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Durable machine-level inventory. These records contain coordination
// metadata only: no user file content, credentials or external project data.
internal sealed record ProductInstallDataRootBinding(string RootId, string RestoreGeneration);

internal sealed record ProductInstallRegistration(string InstallId, string OwnerSid, string InstallKind,
    string InstallRootIdentity, ProductInstallDataRootBinding[] DataRootBindings, string ProductVersion,
    string PackageManifestDigest, string InstallState, string? PendingOperationId);

internal sealed record RetentionPin(string Id, string ArtifactOrGenerationId, string Reason, string OwnerRef,
    string[] DependencyRefs, string CreatedAt, string ReleaseCondition);

internal static class AuthorityLifecycleLedger
{
    internal static readonly string[] InstallKinds = ["managed", "portable"];
    internal static readonly string[] InstallStates = ["active", "pending", "unknown", "removing", "committed"];

    // A ledger is trusted only after every field is structurally valid. Unknown
    // install states are rejected instead of being silently treated as terminal.
    internal static void Validate(ProductInstallRegistration[]? installs, RetentionPin[]? pins)
    {
        if (installs is not null)
        {
            var installIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var install in installs)
            {
                if (install is null || !Text(install.InstallId, 128) || !installIds.Add(install.InstallId) ||
                    !Sid(install.OwnerSid) || !InstallKinds.Contains(install.InstallKind, StringComparer.Ordinal) ||
                    !Text(install.InstallRootIdentity, 512) || install.DataRootBindings is null ||
                    !Text(install.ProductVersion, 128) || !Digest(install.PackageManifestDigest) ||
                    !InstallStates.Contains(install.InstallState, StringComparer.Ordinal) ||
                    install.PendingOperationId is not null && !Uuid(install.PendingOperationId))
                    throw Recovery();
                var roots = new HashSet<string>(StringComparer.Ordinal);
                foreach (var binding in install.DataRootBindings)
                {
                    if (binding is null || !Text(binding.RootId, 128) || !Text(binding.RestoreGeneration, 128) ||
                        !roots.Add(binding.RootId))
                        throw Recovery();
                }
            }
        }
        if (pins is not null)
        {
            var pinIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pin in pins)
            {
                if (pin is null || !Text(pin.Id, 128) || !pinIds.Add(pin.Id) || !Text(pin.ArtifactOrGenerationId, 256) ||
                    !Text(pin.Reason, 512) || !Text(pin.OwnerRef, 512) || pin.DependencyRefs is null ||
                    pin.DependencyRefs.Any(reference => !Text(reference, 256)) ||
                    pin.DependencyRefs.Distinct(StringComparer.Ordinal).Count() != pin.DependencyRefs.Length ||
                    !Timestamp(pin.CreatedAt) || !Text(pin.ReleaseCondition, 512))
                    throw Recovery();
            }
        }
    }

    private static bool Text(string? value, int maximum) =>
        value is { Length: > 0 } && value.Length <= maximum && value.All(character => !char.IsControl(character));

    private static bool Sid(string value)
    {
        try { _ = new SecurityIdentifier(value); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool Uuid(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    private static bool Digest(string value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Timestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) &&
        parsed.Offset == TimeSpan.Zero;

    private static ContractError Recovery() =>
        new("RecoveryRequired", "The durable lifecycle ledger contains an invalid record.");
}
