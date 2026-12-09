namespace AgentLauncher.Host.Authority;

// Read-only projection of the durable authority record used by lifecycle
// planning. It contains coordination metadata only; never user file content.
internal sealed record LifecycleRootInventory(string RootId, string RestoreGeneration, string OwnerId, string OwnerEpoch,
    string UserSid, string RootClaimId);

internal sealed record LifecycleClaimInventory(string Kind, string Id, string State, string? RootId,
    string? OperationId, string? OwnerSid);

internal sealed record LifecycleDataRootBinding(string RootId, string RestoreGeneration);

internal sealed record LifecycleInstallInventory(string InstallId, string OwnerSid, string InstallKind,
    string InstallRootIdentity, LifecycleDataRootBinding[] DataRootBindings, string ProductVersion,
    string PackageManifestDigest, string InstallState, string? PendingOperationId);

internal sealed record LifecycleRetentionPinInventory(string Id, string ArtifactOrGenerationId, string Reason,
    string OwnerRef, string[] DependencyRefs, string CreatedAt, string ReleaseCondition);

internal sealed record AuthorityLifecycleInventory(int SchemaVersion, string MachineName, string? MachineGuid,
    string ProvisioningId, string OperationId, string PlanDigest, string RequestDigest, long Revision, string Phase,
    string StoreIdentity, string LockIdentity, string AuthorityId, string AuthorityEpoch, string? PayloadDigest,
    string? ServiceConfigurationDigest, string ServiceName, string AccountName, string ServiceSid, string? ImagePath,
    string[] ClientSids, LifecycleRootInventory[] Roots, LifecycleClaimInventory[] Claims, string[] DeviceTopologyRoots,
    string[] LegacyAttemptIds, bool RootAdmissionStarted,
    string? RootRecoveryOperationId,
    string? RootRecoveryPhase,
    string RecordDigest,
    LifecycleInstallInventory[] ProductInstalls,
    LifecycleRetentionPinInventory[] RetentionPins,
    int ProtocolVersion = 0, long ResourceNamespaceVersion = 0);
