import type { JsonValue } from "./json.ts";

export interface ModelRequestLink {
    schemaVersion: 1;
    operationId: Uuid;
    parentPromptOperationId: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    requestOrdinal: number;
    previousModelOperationId?: Uuid;
    contextSnapshotRef: DigestReference;
    modelBindingRef: ImmutableReference;
    admissionEpoch: number;
    requestDigest: Sha256;
}

export type ToolEventSource = {
    kind: "model";
    sourceModelOperationId: Uuid;
    parentPromptOperationId: Uuid;
} | {
    kind: "agent-runtime";
    bridgeCallRef: ImmutableReference;
};

export type Uuid = string;

export type Sha256 = string;

export type UtcTimestamp = string;

export interface ImmutableReference {
    id: Uuid;
    version: string;
    digest: Sha256;
}

export interface DigestReference {
    id: Uuid;
    digest: Sha256;
}

export interface EventCursor {
    streamId: Uuid;
    streamEpoch: Uuid;
    sequence: number;
}

export type OperationErrorCode =
    | "AmbiguousCommand"
    | "AttachmentInvalid"
    | "BackupCheckpointUnavailable"
    | "BackupDependencyMissing"
    | "BackupIntegrityFailed"
    | "CapabilityNegotiationFailed"
    | "CapabilityUnavailable"
    | "CapabilityUnsupported"
    | "CaptureCorrelationMismatch"
    | "CaptureNotArmed"
    | "CaptureOverflow"
    | "ChangeSetDependency"
    | "ChangeSetInterrupted"
    | "ChangeSetPartial"
    | "CleanupPlanStale"
    | "ContextTooLarge"
    | "CredentialExpired"
    | "CredentialRebindRequired"
    | "CursorExpired"
    | "DataRootUnavailable"
    | "DestinationConflict"
    | "DeviceDisconnected"
    | "DocumentBindingStale"
    | "DocumentDeleted"
    | "EgressDenied"
    | "EncodingAmbiguous"
    | "EncodingUnrepresentable"
    | "EventGap"
    | "EvidenceIncomplete"
    | "EvidenceStale"
    | "FirmwareIdentityUnverified"
    | "FrozenDependencyChanged"
    | "HostAuthorityConflict"
    | "HostAuthorityUnavailable"
    | "InputAdmissionStale"
    | "InputSequenceMismatch"
    | "InputUnproven"
    | "InvalidCommandDefinition"
    | "InvalidEncoding"
    | "InvalidInput"
    | "LfsPayloadMismatch"
    | "LfsPayloadUnavailable"
    | "LfsPointerInvalid"
    | "MigrationConflict"
    | "ModeBindingStale"
    | "ModeUnavailable"
    | "ModelSourceBindingMismatch"
    | "OperationConflict"
    | "OwnerEpochStale"
    | "OwnerIdentityMismatch"
    | "OwnerRecoveryRequired"
    | "OwnerVersionConflict"
    | "PermissionDenied"
    | "PreviewStale"
    | "ProjectBusy"
    | "ProjectIdentityMismatch"
    | "ProjectRootMissing"
    | "ProtocolUnsupported"
    | "ProviderInterrupted"
    | "ProviderRateLimited"
    | "RecoveryConflict"
    | "RepositoryBusy"
    | "ResizeRevisionStale"
    | "ResourceBusy"
    | "RestoreSchemaUnsupported"
    | "RestoreTargetChanged"
    | "RetentionPinned"
    | "RuntimeIncompatible"
    | "RuntimeUnavailable"
    | "SnapshotInconsistent"
    | "SessionRevisionStale"
    | "SourceChanged"
    | "StateCorrupt"
    | "StorageCapacityExceeded"
    | "StorageReservationConflict"
    | "StorageUnavailable"
    | "StorageWriteFailed"
    | "StreamReset"
    | "SymbolMismatch"
    | "TerminalInputFrozen"
    | "TerminalTargetStale"
    | "ToolFailed"
    | "UnknownCommand"
    | "VirtualGenerationMismatch"
    | "WorktreeBaselineConflict"
    | "WorktreeIncomplete"
    | "WriterLeaseStale";

export interface OperationError {
    code: OperationErrorCode;
    message: string;
    retryable: boolean;
    diagnosticId: Uuid;
}

export interface OperationReceipt<T = JsonValue> {
    operationId: Uuid;
    state: "accepted" | "running" | "succeeded" | "failed" | "cancelled" | "interrupted";
    result?: T;
    error?: OperationError;
}

export interface CommandEnvelope<T = JsonValue> {
    protocolVersion: 1;
    negotiationDigest: Sha256;
    operationId: Uuid;
    workspaceId: Uuid;
    sessionId?: Uuid;
    attemptId?: Uuid;
    expectedRevision?: number;
    name: string;
    payload: T;
}

export interface EventEnvelope<T = JsonValue> {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    operationId?: Uuid;
    sessionId?: Uuid;
    attemptId?: Uuid;
    sequence: number;
    kind: string;
    timestampUtc: UtcTimestamp;
    payload: T;
}

export type ConnectionState = "connecting" | "connected" | "disconnected" | "resyncing";
