import type { Sha256, UtcTimestamp, Uuid } from "./operations.ts";

export interface DocumentByteFormat {
    encoding: "utf-8" | "utf-16le" | "utf-16be" | "gbk";
    bom: "none" | "utf8" | "utf16le" | "utf16be";
    newline: "lf" | "crlf" | "cr" | "mixed" | "none";
    finalNewline: boolean;
    encodingSource: "bom" | "strict-utf8" | "project-config" | "user";
    rawByteHash: Sha256;
    codecVersion: string;
}

export interface ActiveDocumentExpectation {
    bufferId: Uuid;
    bufferRevision: number;
    bindingRevision: number;
}

export interface DocumentBindingTransition {
    bufferId: Uuid;
    expectedBindingRevision: number;
    nextBindingRevision: number;
    fromPath: string;
    to: {
        state: "bound";
        path: string;
    } | {
        state: "deleted";
        previousPath: string;
    };
}

export interface DocumentSnapshot {
    projectId: Uuid;
    worktreeId: Uuid;
    rootRevision: number;
    path: string;
    diskHash: Sha256 | null;
    bufferId: Uuid;
    bufferRevision: number;
    bindingRevision: number;
    bindingState: "bound" | "deleted";
    dirty: boolean;
    contentHash: Sha256;
    byteFormat: DocumentByteFormat;
}

export interface ActiveDocuments {
    source: Array<ActiveDocumentExpectation>;
    destination?: Array<ActiveDocumentExpectation>;
}

export interface ChangeSetEntry {
    entryId: Uuid;
    kind: "create" | "write" | "delete" | "rename";
    path: string;
    destination?: string;
    renameMode?: "move" | "case-only";
    expectedByteHash: Sha256 | null;
    expectedDestinationHash?: Sha256 | null;
    expectedDocuments: ActiveDocuments;
    bindingTransitions?: Array<DocumentBindingTransition>;
    afterArtifactRef?: Uuid;
    byteFormat?: DocumentByteFormat;
}

export interface ChangeSet {
    id: Uuid;
    projectId: Uuid;
    worktreeId: Uuid;
    rootRevision: number;
    sourceRevision: number;
    previewHash: Sha256;
    selectedEntryIds: Array<Uuid>;
    entries: Array<ChangeSetEntry>;
    state: "preview" | "staged" | "applying" | "applied" | "partial" | "interrupted" | "conflict" | "recovering" | "rolledBack" | "cancelled";
    resolution?: {
        kind: "continued" | "rolledBack" | "keptPartial";
        recoveryOperationId: Uuid;
        verifiedSourceRevision: number;
        verifiedManifestRef: Uuid;
        verifiedManifestDigest: Sha256;
    };
    bindingCommit?: {
        transitionsRef: Uuid;
        transitionsDigest: Sha256;
        sourceRevision: number;
        committedAt: UtcTimestamp;
    };
    receipts: Array<{
        entryId: Uuid;
        beforeHash: Sha256 | null;
        intendedAfterHash: Sha256 | null;
        state: "pending" | "unknown" | "applied" | "restored" | "conflict" | "retained";
        verification?: {
            manifestRef: Uuid;
            manifestDigest: Sha256;
            sourceHash: Sha256 | null;
            destinationHash?: Sha256 | null;
            documents: ActiveDocuments;
            verifiedAt: UtcTimestamp;
        };
        recoveryOperationId?: Uuid;
    }>;
}

export interface ProjectRootBinding {
    projectId: Uuid;
    worktreeId: Uuid;
    root: string;
    realPathIdentity: string;
    rootRevision: number;
    state: "available" | "missing" | "identityMismatch" | "rebindPending";
}
