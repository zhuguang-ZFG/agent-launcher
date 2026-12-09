using System.Globalization;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Static, client-readable locator for the fixed service. It deliberately
// contains no live process identity or readiness claim: those still come from
// the authenticated service and the original HostAuthority record.
internal sealed record ProvisioningManifestBody(int SchemaVersion, string MachineName, string? MachineGuid,
    string ProvisioningId, string OperationId, string PlanDigest, string RequestDigest, string AuthorityId,
    string AuthorityEpoch, string CoordinationStoreIdentity, string ServiceName, string AccountName, string ServiceSid,
    string Endpoint, string InstallRoot, string PayloadDigest, string RawManifestDigest, string CanonicalManifestDigest,
    string ServiceConfigurationDigest, string PublishedAt, int ProtocolVersion, string[] ClientSids);

internal sealed record ProvisioningManifest(int SchemaVersion, ProvisioningManifestBody Body, string ManifestDigest);

internal static class ProvisioningManifestContract
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal static ProvisioningManifest ReadFixedForClient() =>
        ReadForClient(Path.Combine(FixedCoordinationStore.ResolvePath(), DirectoryLease.ManifestFile), Administrators);

    internal static bool TryReadFixedForClient(out ProvisioningManifest? manifest)
    {
        var path = Path.Combine(FixedCoordinationStore.ResolvePath(), DirectoryLease.ManifestFile);
        if (!File.Exists(path)) { manifest = null; return false; }
        manifest = ReadForClient(path, Administrators);
        return true;
    }

    // Ordinary-user path: the coordination directory grants traverse only, so
    // the manifest is opened by its fixed absolute name. The exact protected
    // descriptor and canonical digest are revalidated before any field is used.
    internal static ProvisioningManifest ReadForClient(string path, SecurityIdentifier expectedOwner)
    {
        ArgumentNullException.ThrowIfNull(expectedOwner);
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != DirectoryLease.ManifestFile)
            throw Recovery();
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Recovery();
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None);
            using var stream = new FileStream(handle, FileAccess.Read, 4096, false);
            if (stream.Length > AuthorityJson.MaxBytes) throw Recovery();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            ProvisioningStoreCreator.VerifyManifestDescriptor(ProvisioningStoreCreator.ReadDescriptor(handle),
                expectedOwner, new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)));
            return Read(bytes);
        }
        catch (ContractError) { throw Recovery(); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw Recovery(); }
    }
    internal static string ImagePath(string storePath, string payloadDigest)
    {
        if (string.IsNullOrWhiteSpace(storePath) || !Path.IsPathFullyQualified(storePath) || !Digest(payloadDigest))
            throw Recovery();
        return "\"" + Path.Combine(storePath, "bin", payloadDigest, "AgentLauncher.Host.exe") + "\" authority serve";
    }

    internal static ProvisioningManifestBody Create(MachineProvisioningIntent intent, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.FrozenPlan is null || intent.ProvisionedReceipt is not { } receipt ||
            intent.PayloadStage is not { } stage || intent.Phase != "provisioned" || intent.Revision != 8)
            throw Recovery();
        var frozen = intent.FrozenPlan;
        if (stage.PayloadDigest != receipt.PayloadDigest) throw Recovery();
        var storePath = frozen.CoordinationStore.Path ?? throw Recovery();
        var installRoot = Path.Combine(storePath, "bin", stage.PayloadDigest);
        if (!Path.IsPathFullyQualified(installRoot) || !Path.IsPathFullyQualified(storePath))
            throw Recovery();
        return new(1, frozen.Machine.MachineName, frozen.Machine.MachineGuid, intent.ProvisioningId,
            intent.OperationId, intent.PlanDigest, intent.RequestDigest, intent.AuthorityId, intent.AuthorityEpoch,
            intent.StoreIdentity, frozen.Policy.ServiceName, frozen.Policy.AccountName, frozen.Policy.ServiceSid,
            endpoint, installRoot, receipt.PayloadDigest, receipt.RawManifestDigest, receipt.CanonicalManifestDigest,
            receipt.ServiceConfigurationDigest, receipt.PublishedAt, 1, frozen.Policy.ClientSids.ToArray());
    }

    internal static ProvisioningManifestBody CreateForUpgrade(MachineProvisioningIntent provisioning,
        UpgradeIntent upgrade, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(provisioning);
        ArgumentNullException.ThrowIfNull(upgrade);
        if (provisioning.FrozenPlan is null || provisioning.ProvisionedReceipt is not { } receipt ||
            provisioning.PayloadStage is not { } stage || provisioning.Phase != "provisioned" || provisioning.Revision != 8 ||
            upgrade.OriginalPayloadDigest != receipt.PayloadDigest ||
            upgrade.OriginalPayloadDigest != stage.PayloadDigest ||
            upgrade.OriginalServiceConfigurationDigest != receipt.ServiceConfigurationDigest ||
            upgrade.TargetPayloadDigest == upgrade.OriginalPayloadDigest) throw Recovery();
        var frozen = provisioning.FrozenPlan;
        var storePath = frozen.CoordinationStore.Path ?? throw Recovery();
        var installRoot = Path.Combine(storePath, "bin", upgrade.TargetPayloadDigest);
        if (!Path.IsPathFullyQualified(installRoot) || !Path.IsPathFullyQualified(storePath)) throw Recovery();
        return new(1, frozen.Machine.MachineName, frozen.Machine.MachineGuid, provisioning.ProvisioningId,
            provisioning.OperationId, provisioning.PlanDigest, provisioning.RequestDigest,
            provisioning.AuthorityId, provisioning.AuthorityEpoch, provisioning.StoreIdentity,
            frozen.Policy.ServiceName, frozen.Policy.AccountName, frozen.Policy.ServiceSid, endpoint, installRoot,
            upgrade.TargetPayloadDigest, upgrade.TargetRawManifestDigest, upgrade.TargetManifestDigest,
            upgrade.TargetServiceConfigurationDigest, upgrade.RecordedAt, 1, frozen.Policy.ClientSids.ToArray());
    }

    internal static byte[] Bytes(ProvisioningManifestBody body)
    {
        ValidateBody(body);
        return AuthorityJson.Bytes(new ProvisioningManifest(1, body,
            WireJson.Digest(AuthorityJson.Bytes(body))));
    }

    internal static ProvisioningManifest Read(byte[] bytes)
    {
        try
        {
            var manifest = AuthorityJson.Read<ProvisioningManifest>(bytes);
            if (manifest.SchemaVersion != 1 || manifest.Body is null ||
                manifest.ManifestDigest != WireJson.Digest(AuthorityJson.Bytes(manifest.Body)))
                throw Recovery();
            ValidateBody(manifest.Body);
            return manifest;
        }
        catch (ContractError) { throw Recovery(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw Recovery();
        }
    }

    private static void ValidateBody(ProvisioningManifestBody body)
    {
        if (body.SchemaVersion != 1 || !Text(body.MachineName, 256) ||
            body.MachineGuid is not null && !Guid.TryParse(body.MachineGuid, out _) ||
            !Uuid(body.ProvisioningId) || !Uuid(body.OperationId) || !Digest(body.PlanDigest) ||
            !Digest(body.RequestDigest) || !Uuid(body.AuthorityId) || !Uuid(body.AuthorityEpoch) ||
            !Text(body.CoordinationStoreIdentity, 512) ||
            body.ServiceName != AuthorityPlanning.ServiceName || body.AccountName != AuthorityPlanning.AccountName ||
            body.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
            !Endpoint(body.Endpoint) || !Root(body.InstallRoot) || !Digest(body.PayloadDigest) ||
            !Digest(body.RawManifestDigest) || !Digest(body.CanonicalManifestDigest) ||
            !Digest(body.ServiceConfigurationDigest) || !Timestamp(body.PublishedAt) ||
            body.ProtocolVersion != 1 ||
            body.ClientSids is not { Length: > 0 and <= 32 } || body.ClientSids.Any(sid => !Sid(sid)) ||
            body.ClientSids.Distinct(StringComparer.Ordinal).Count() != body.ClientSids.Length)
            throw Recovery();
    }

    private static bool Text(string? value, int maximum) =>
        value is { Length: > 0 } && value.Length <= maximum && value.All(character => !char.IsControl(character));

    private static bool Uuid(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    private static bool Digest(string value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Timestamp(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed) &&
        parsed.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) == value;

    private static bool Sid(string value)
    {
        try { _ = new SecurityIdentifier(value); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool Endpoint(string value) =>
        value.Length == "ChipDeck-Authority-".Length + 64 &&
        value.StartsWith("ChipDeck-Authority-", StringComparison.Ordinal) &&
        value["ChipDeck-Authority-".Length..].All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool Root(string value) =>
        Text(value, 512) && Path.IsPathFullyQualified(value) && !value.Contains("..", StringComparison.Ordinal);

    private static ContractError Recovery() =>
        new("RecoveryRequired", "The provisioning manifest is invalid or does not bind a frozen operation.");
}
