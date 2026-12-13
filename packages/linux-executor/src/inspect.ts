import { existsSync, lstatSync, readFileSync, readlinkSync, statfsSync, statSync, symlinkSync, unlinkSync, writeFileSync } from "node:fs";
import { userInfo } from "node:os";
import { join } from "node:path";
import type { InspectFacts } from "./protocol.ts";

export const AGENT_PROTOCOL_VERSION = "1";

export type HelperErrorCode = "InspectUnavailable" | "InvalidRun" | "RunConflict" | "RunNotFound" | "RunUnavailable"
    | "ArtifactNotFound" | "ArtifactTooLarge" | "ManifestInvalid" | "ExecutorUnsupported" | "ExecutorIdentityMismatch"
    | "ResourceBusy" | "FilesystemSemanticsUnsupported";

export class HelperError extends Error {
    readonly code: HelperErrorCode;

    constructor(code: HelperErrorCode, message: string) {
        super(message);
        this.name = "HelperError";
        this.code = code;
    }
}

/**
 * Source of host facts for inspect. Every method may throw; the collector
 * normalizes failures to InspectUnavailable. Tests inject fakes so unit
 * coverage never depends on the machine running the test.
 */
export interface SystemFactsProvider {
    machineId(): string;
    bootId(): string;
    userId(): string;
    distributionId(): string | undefined;
    statfs(path: string): { type: number; bsize: number; bfree: number };
    probeCaseSensitive(directory: string): boolean;
    symlinksSupported(directory: string): boolean;
    unixModesSupported(directory: string): boolean;
}

/**
 * Prepare refuses a remote root whose filesystem cannot preserve the exact
 * case, symlink and unix-mode semantics the run contract relies on. Facts are
 * probed before any run directory, lock or process is created.
 */
export function assertFilesystemSemantics(facts: SystemFactsProvider, remoteRoot: string): void {
    let caseSensitive: boolean;
    let symlinks: boolean;
    let unixModes: boolean;
    try {
        caseSensitive = facts.probeCaseSensitive(remoteRoot);
        symlinks = facts.symlinksSupported(remoteRoot);
        unixModes = facts.unixModesSupported(remoteRoot);
    } catch {
        throw new HelperError("FilesystemSemanticsUnsupported", `cannot verify filesystem semantics for ${remoteRoot}`);
    }
    if (!caseSensitive) throw new HelperError("FilesystemSemanticsUnsupported", `filesystem at ${remoteRoot} is not case-sensitive`);
    if (!symlinks) throw new HelperError("FilesystemSemanticsUnsupported", `filesystem at ${remoteRoot} does not support symlinks`);
    if (!unixModes) throw new HelperError("FilesystemSemanticsUnsupported", `filesystem at ${remoteRoot} does not preserve unix modes`);
}

let probeSequence = 0;

function probeName(kind: string): string {
    probeSequence += 1;
    return `.chipdeck-${kind}-probe-${process.pid}-${probeSequence}`;
}

function readTrimmed(path: string): string {
    return readFileSync(path, "utf8").trim();
}

function unavailable(what: string): never {
    throw new HelperError("InspectUnavailable", `${what} unavailable`);
}

export const realSystemFactsProvider: SystemFactsProvider = {
    machineId(): string {
        try {
            return readTrimmed("/etc/machine-id");
        } catch {
            return unavailable("machine-id");
        }
    },
    bootId(): string {
        try {
            return readTrimmed("/proc/sys/kernel/random/boot_id");
        } catch {
            return unavailable("boot-id");
        }
    },
    userId(): string {
        try {
            return userInfo().username;
        } catch {
            return unavailable("user identity");
        }
    },
    distributionId(): string | undefined {
        try {
            const release = readFileSync("/etc/os-release", "utf8");
            for (const line of release.split("\n")) {
                if (line.startsWith("ID=")) {
                    const value = line.slice("ID=".length).trim().replace(/^"|"$/gu, "");
                    return value === "" ? undefined : value;
                }
            }
            return undefined;
        } catch {
            return undefined;
        }
    },
    statfs(path: string): { type: number; bsize: number; bfree: number } {
        try {
            const stats = statfsSync(path);
            return { type: stats.type, bsize: stats.bsize, bfree: stats.bfree };
        } catch {
            return unavailable(`statfs for ${path}`);
        }
    },
    probeCaseSensitive(directory: string): boolean {
        const probe = probeName("case");
        const created = join(directory, probe);
        try {
            writeFileSync(created, "", { flag: "wx" });
        } catch {
            return unavailable(`case probe in ${directory}`);
        }
        try {
            const variant = join(directory, probe.replace("chipdeck", "CHIPDECK"));
            return !existsSync(variant);
        } finally {
            try {
                unlinkSync(created);
            } catch {
                // The probe file is best-effort cleanup; a leftover probe does
                // not change the measured fact.
            }
        }
    },
    symlinksSupported(directory: string): boolean {
        const target = join(directory, probeName("symlink-target"));
        const link = join(directory, probeName("symlink-link"));
        try {
            writeFileSync(target, "", { flag: "wx" });
            symlinkSync(target, link);
            return lstatSync(link).isSymbolicLink() && readlinkSync(link) === target;
        } catch {
            return false;
        } finally {
            try {
                unlinkSync(link);
            } catch {
                // Best-effort cleanup of the probe link.
            }
            try {
                unlinkSync(target);
            } catch {
                // Best-effort cleanup of the probe target.
            }
        }
    },
    unixModesSupported(directory: string): boolean {
        if (process.platform !== "linux") return false;
        const probe = join(directory, probeName("mode"));
        try {
            writeFileSync(probe, "", { flag: "wx", mode: 0o600 });
            return (statSync(probe).mode & 0o777) === 0o600;
        } catch {
            return false;
        } finally {
            try {
                unlinkSync(probe);
            } catch {
                // Best-effort cleanup of the probe file.
            }
        }
    },
};

function requireNonEmpty(value: string, what: string): string {
    if (value.trim() === "") unavailable(what);
    return value;
}

function callProvider<T>(what: string, action: () => T): T {
    try {
        return action();
    } catch (error) {
        if (error instanceof HelperError) throw error;
        return unavailable(what);
    }
}

export function collectInspectFacts(provider: SystemFactsProvider, remoteRoot: string): InspectFacts {
    const stats = callProvider(`statfs for ${remoteRoot}`, () => provider.statfs(remoteRoot));
    const freeBytes = stats.bsize * stats.bfree;
    if (!Number.isSafeInteger(freeBytes) || freeBytes < 0) unavailable("filesystem free space");
    const hostId = requireNonEmpty(callProvider("machine-id", () => provider.machineId()), "machine-id");
    const bootId = requireNonEmpty(callProvider("boot-id", () => provider.bootId()), "boot-id");
    const userId = requireNonEmpty(callProvider("user identity", () => provider.userId()), "user identity");
    let distributionId: string | undefined;
    try {
        distributionId = provider.distributionId();
    } catch {
        distributionId = undefined;
    }
    return {
        agentProtocolVersion: AGENT_PROTOCOL_VERSION,
        identity: {
            hostId,
            bootId,
            ...(distributionId !== undefined ? { distributionId } : {}),
            userId,
        },
        filesystem: {
            identity: `statfs:${stats.type}:${stats.bsize}`,
            caseSensitive: callProvider("case probe", () => provider.probeCaseSensitive(remoteRoot)),
            symlinks: callProvider("symlink capability", () => provider.symlinksSupported(remoteRoot)),
            unixModes: callProvider("unix mode capability", () => provider.unixModesSupported(remoteRoot)),
            freeBytes,
        },
        capabilities: ["inspect", "prepare", "run", "status", "cancel", "readArtifact"],
    };
}
