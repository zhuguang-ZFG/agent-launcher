export interface ProjectGitBinding {
    readonly worktreePath: string;
    readonly branch: string | null;
    readonly head: string | null;
    readonly isDetached: boolean;
    readonly gitCommonDir?: string;
}

export interface ProjectFileRecord {
    readonly path: string;
    readonly size: number;
    readonly sha256: string;
    readonly readonly: boolean;
}

export interface ProjectSnapshot {
    readonly files: ProjectFileRecord[];
    readonly totalFiles: number;
    readonly totalBytes: number;
    readonly excluded: string[];
    readonly overflow: string[];
}

export interface ProjectRecord {
    readonly schemaVersion: 1;
    readonly projectId: string;
    readonly name: string;
    readonly sourceRoot: string;
    readonly sourceRealPathIdentity: string;
    readonly importedAt: string;
    readonly updatedAt: string;
    readonly rootRevision: number;
    readonly snapshotDigest: string;
    readonly snapshot: ProjectSnapshot;
    readonly gitBinding: ProjectGitBinding | null;
}

export interface ProjectStoreState {
    readonly schemaVersion: 1;
    readonly projects: ProjectRecord[];
}

export interface ImportProjectInput {
    readonly sourceRoot: string;
    readonly name?: string;
    readonly gitBinding?: ProjectGitBinding | null;
    readonly exclude?: string[];
    readonly maxFiles?: number;
    readonly maxTotalBytes?: number;
    readonly maxFileBytes?: number;
}

export interface RelinkProjectInput {
    readonly projectId: string;
    readonly newSourceRoot: string;
}

export interface ProjectServiceOptions {
    readonly dataRoot: string;
    readonly now?: () => string;
}

export type ProjectErrorCode =
    | "InvalidInput"
    | "SourceNotFound"
    | "SourceNotDirectory"
    | "SnapshotOverflow"
    | "DuplicateProjectIdentity"
    | "ProjectNotFound"
    | "RebindIdentityMismatch"
    | "RebindConflict"
    | "AtomicWriteFailed";

export class ProjectServiceError extends Error {
    readonly code: ProjectErrorCode;
    readonly details?: Record<string, unknown>;

    constructor(code: ProjectErrorCode, message: string, details?: Record<string, unknown>) {
        super(message);
        this.name = "ProjectServiceError";
        this.code = code;
        this.details = details;
    }
}
