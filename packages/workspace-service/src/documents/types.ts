import type { DocumentByteFormat, DocumentSnapshot } from "../../../contracts/src/project-lifecycle.ts";

export type { DocumentByteFormat, DocumentSnapshot };

export type DocumentEncoding = DocumentByteFormat["encoding"];
export type DocumentNewline = DocumentByteFormat["newline"];

export interface DocumentRecord extends DocumentSnapshot {
    /** Decoded text for text documents; undefined for binary. */
    readonly text?: string;
    /** Original bytes as opened/last saved. */
    readonly bytes: Uint8Array;
    /** Canonical real-path identity when available (fs-specific). */
    readonly realPathIdentity: string | null;
}

export interface OpenDocumentInput {
    readonly projectId: string;
    readonly worktreeId: string;
    readonly rootRevision: number;
    readonly path: string;
    /** Explicit encoding selection for undecodable/ambiguous files. */
    readonly encoding?: DocumentEncoding;
}

export interface SaveDocumentInput {
    readonly snapshot: DocumentRecord;
    /** New text content for text documents. Omit for byte-round-trip save. */
    readonly text?: string;
    /** Explicit force policy for stale conflict (caller must have done diff/merge). */
    readonly force?: boolean;
    /** Injected pre-commit hook for tests (runs after temp write, before rename). */
    readonly beforeCommit?: (tempPath: string, targetPath: string) => void | Promise<void>;
}

export interface ExpectedExistingTarget {
    readonly sha256: string;
    readonly byteLength: number;
}

export interface SaveAsInput {
    readonly snapshot: DocumentRecord;
    readonly targetPath: string;
    readonly text?: string;
    /** Required to replace an existing target; must match the exact bytes observed during validation. */
    readonly expectedExistingTarget?: ExpectedExistingTarget;
    readonly beforeCommit?: (tempPath: string, targetPath: string) => void | Promise<void>;
}

export interface RenameBindingInput {
    readonly snapshot: DocumentRecord;
    readonly nextPath: string;
    /** Injected FS rename observation (e.g. from watcher). */
    readonly observedRealPathIdentity?: string | null;
}

export interface PersistedDocumentState {
    readonly schemaVersion: 1;
    readonly documentId: string;
    readonly projectId: string;
    readonly worktreeId: string;
    readonly rootRevision: number;
    readonly path: string;
    readonly bindingState: "bound" | "deleted";
    readonly bindingRevision: number;
    readonly bufferRevision: number;
    readonly diskHash: string | null;
    readonly contentHash: string;
    readonly rawByteHash: string;
    readonly byteLength: number;
    readonly byteFormat: DocumentByteFormat;
    readonly realPathIdentity: string | null;
    /** Base64 original bytes for safe reopen/rebind when disk path is unavailable. */
    readonly bytesBase64: string;
}

export type DocumentErrorCode =
    | "InvalidInput"
    | "NotFound"
    | "IoError"
    | "BinaryTextEdit"
    | "EncodingUnrepresentable"
    | "StaleConflict"
    | "BindingStale"
    | "DocumentDeleted"
    | "TargetExists"
    | "TargetIdentityConflict"
    | "PathOwnershipConflict"
    | "DecodeError"
    | "DigestMismatch";

export class DocumentServiceError extends Error {
    readonly code: DocumentErrorCode;
    readonly details?: Record<string, unknown>;

    constructor(code: DocumentErrorCode, message: string, details?: Record<string, unknown>) {
        super(message);
        this.name = "DocumentServiceError";
        this.code = code;
        this.details = details;
    }
}
