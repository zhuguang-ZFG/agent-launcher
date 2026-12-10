// F10 备份组合根：把 app 级工作台写者绑定到一份真实的 BackupService。
// 绑定只冻结身份，不创建目录；会话转录的唯一物理目录是 <dataRoot>/sessions。

import { lstatSync, realpathSync } from "node:fs";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { ContractError, validateContract } from "../../contracts/src/index.ts";
import type { RootOwnerBinding } from "../../contracts/src/index.ts";
import { BackupService, capturePathIdentity } from "../../workspace-service/src/backup/manifest.ts";
import type { BackupServiceOptions, PathIdentity } from "../../workspace-service/src/backup/manifest.ts";
import type { ContentStore } from "../../workspace-service/src/content/store.ts";
import type { SessionEventStore } from "../../workspace-service/src/events.ts";
import type { VolumeProbe } from "../../workspace-service/src/storage/capacity.ts";
import type { WorkspaceStore } from "../../workspace-service/src/store.ts";
import { createWorkbenchCheckpointRegistry } from "./checkpoint.ts";

export type WorkbenchBackupOptions = Omit<BackupServiceOptions, "registry"> & {
    workspaceStore: WorkspaceStore;
    contentStore: ContentStore;
};

export interface WorkbenchBackupBinding {
    service: BackupService;
    /** The same dedicated Pi directory the checkpoint writer captured. */
    sessionDirectory: string;
    /** Recheck frozen sources before accepting a session or dispatching a backup. */
    verifySources: () => void;
}

function contains(root: string, path: string): boolean {
    const rel = relative(root, path);
    return !isAbsolute(rel) && rel !== ".." && !rel.startsWith(`..${sep}`);
}

/**
 * The on-disk location of a path whose leaf may not exist yet: resolve the nearest existing
 * ancestor so a junction on the way out cannot hide the real destination.
 */
function physicalLocation(path: string): string {
    let current = resolve(path);
    const tail: string[] = [];
    for (;;) {
        try {
            const real = realpathSync.native(current);
            return tail.length === 0 ? real : join(real, ...tail.reverse());
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
            const parent = dirname(current);
            if (parent === current) throw new ContractError("StorageUnavailable", "the path has no existing ancestor");
            tail.push(basename(current));
            current = parent;
        }
    }
}

function samePath(left: PathIdentity, right: PathIdentity): boolean {
    return relative(left.canonicalPath, right.canonicalPath) === "" &&
        left.volumeIdentity === right.volumeIdentity && left.realPathIdentity === right.realPathIdentity;
}

/**
 * Freeze one physical directory. A captured identity whose canonical path is not the requested
 * one means a component redirected, so the directory is not the one the caller named.
 */
function freezeDirectory(path: string, probe: VolumeProbe | undefined,
    code: "OwnerIdentityMismatch" | "BackupCheckpointUnavailable", message: string): PathIdentity {
    const entry = lstatSync(path, { throwIfNoEntry: false });
    if (!entry?.isDirectory()) throw new ContractError(code, message);
    const identity = capturePathIdentity(path, probe);
    if (!identity || relative(path, identity.canonicalPath) !== "") throw new ContractError(code, message);
    return identity;
}

/** Reject a writer handle whose opened location is outside the root or inside the Pi transcript subtree. */
function requireInsideRoot(label: string, openedPath: string, root: string, piDirectory: string): void {
    const location = realpathSync.native(openedPath);
    if (relative(openedPath, location) !== "" || !contains(root, location)) {
        throw new ContractError("OwnerIdentityMismatch", `the ${label} writer is not physically inside the data root`);
    }
    if (contains(piDirectory, location)) {
        throw new ContractError("OwnerIdentityMismatch", `the ${label} writer is inside the Pi session directory`);
    }
}

/**
 * Binds the app-level workbench stores to one BackupService over the dedicated Pi directory.
 * Only reads stores and directory identities; binding never creates or mutates a directory.
 */
export function bindWorkbenchBackup(
    options: WorkbenchBackupOptions, owner: RootOwnerBinding, events: SessionEventStore,
): WorkbenchBackupBinding {
    if (options === null || typeof options !== "object" || Array.isArray(options) ||
        typeof options.stateDirectory !== "string" || !isAbsolute(options.stateDirectory)) {
        throw new ContractError("InvalidContract", "workbench backup requires an absolute state directory");
    }
    validateContract("RootOwnerBinding", owner);
    const rootIdentity = validateContract("DataRootIdentity", options.sourceRootIdentity);
    if (rootIdentity.rootId !== owner.rootId || !isAbsolute(rootIdentity.canonicalPath)) {
        throw new ContractError("OwnerIdentityMismatch", "the supplied root identity belongs to a different root");
    }
    const probe = options.probe;
    const root = freezeDirectory(rootIdentity.canonicalPath, probe, "OwnerIdentityMismatch",
        "the supplied data root is not a physical directory");
    if (!samePath(root, rootIdentity)) {
        throw new ContractError("OwnerIdentityMismatch", "the live data root does not match its frozen identity");
    }

    // The Pi transcript directory is the root's dedicated `sessions` child, and nothing else.
    const piDirectory = join(root.canonicalPath, "sessions");
    const piIdentity = freezeDirectory(piDirectory, probe, "BackupCheckpointUnavailable",
        "the Pi session directory is missing or unusable");

    // The backup's own state must never sit where the next capture would read it as a transcript.
    const state = physicalLocation(options.stateDirectory);
    if (contains(piDirectory, state)) {
        throw new ContractError("InvalidInput", "backup state must live outside the Pi session directory");
    }

    const { workspaceStore, contentStore, ...serviceOptions } = options;
    const binding = workspaceStore.read().binding;
    if (binding.rootId !== owner.rootId || binding.restoreGeneration !== owner.restoreGeneration ||
        (binding.userSid !== undefined && binding.userSid !== owner.userSid)) {
        throw new ContractError("OwnerIdentityMismatch", "the workspace store belongs to a different root");
    }
    if (!events.belongsTo(owner)) {
        throw new ContractError("OwnerIdentityMismatch", "the workspace and session event stores belong to different roots");
    }
    requireInsideRoot("workspace", workspaceStore.path, root.canonicalPath, piDirectory);
    requireInsideRoot("session event", events.path, root.canonicalPath, piDirectory);
    requireInsideRoot("content", contentStore.directory, root.canonicalPath, piDirectory);
    const content = freezeDirectory(contentStore.directory, probe, "OwnerIdentityMismatch", "the content writer directory is unavailable");

    const sessionDirectory = piIdentity.canonicalPath;
    const verifySources = (): void => {
        if (workspaceStore.isClosed || events.isClosed || contentStore.isClosed) {
            throw new ContractError("BackupCheckpointUnavailable", "a workbench backup writer is closed");
        }
        const liveRoot = freezeDirectory(root.canonicalPath, probe, "OwnerIdentityMismatch",
            "the data root is no longer a physical directory");
        if (!samePath(liveRoot, root)) {
            throw new ContractError("OwnerIdentityMismatch", "the data root changed after the backup binding was frozen");
        }
        const livePi = freezeDirectory(piDirectory, probe, "BackupCheckpointUnavailable",
            "the Pi session directory is missing or unusable");
        if (!samePath(livePi, piIdentity)) {
            throw new ContractError("BackupCheckpointUnavailable", "the Pi session directory changed after the backup binding was frozen");
        }
        const liveContent = freezeDirectory(content.canonicalPath, probe, "OwnerIdentityMismatch",
            "the content writer directory is unavailable");
        if (!samePath(liveContent, content) || relative(state, physicalLocation(state)) !== "") {
            throw new ContractError("OwnerIdentityMismatch", "a backup writer or state directory moved");
        }
    };

    const registry = createWorkbenchCheckpointRegistry({
        workspace: workspaceStore, content: contentStore, events, piSessionDirectory: sessionDirectory,
    });
    const service = new BackupService({
        ...serviceOptions, registry, stateDirectory: state, sourceRootIdentity: { ...rootIdentity, ...root },
    });
    return { service, sessionDirectory, verifySources };
}
