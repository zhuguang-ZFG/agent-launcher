import { createHash } from "node:crypto";
import { canonicalize } from "../../../contracts/src/index.ts";
import type {
    ContentRef,
    ExecutorRunBinding,
    LinuxBuildExecutorProfile,
} from "../../../contracts/src/index.ts";
import type { RunRecordView } from "../../../linux-executor/src/index.ts";
import type { ContentStore } from "../content/store.ts";
import { parseOperatingPoint } from "../../../embedded-tools/src/ngspice.ts";
import { parseErcReport } from "../../../embedded-tools/src/kicad-erc.ts";
import { ExecutorClientError, type ExecutorClient, type FirmwareExpectation } from "./client.ts";
export { dispatchHostRun, hostRunIntent, type HostRunAdmission } from "./client.ts";
import {
    loadSealedLinuxProfile,
    validateConnectedExecutorIdentity,
    validateExecutorRunBinding,
} from "./profiles.ts";

export interface DispatchLinuxRunSpec {
    executable: string;
    args: string[];
}

interface ErcPlan {
    tenantId: string; projectId: string; taskId: string; toolchainSha256: string;
    projectSha256: string; source: string; version: string; path: string;
}

export interface DispatchLinuxRunOptions {
    erc?: {
        plan: ErcPlan;
        currentFencingToken: (claim: string) => string;
        verifiedCompletion: (binding: ExecutorRunBinding) => Promise<undefined | ErcPlan & {
            executorId: string; remoteRunId: string; inputSha256: string; outputSha256: string;
            status: "clean" | "violations";
        }>;
    };
    simulation?: {
        plan: { tenantId: string; projectId: string; taskId: string; toolchainSha256: string };
        currentFencingToken: (claim: string) => string;
        verifiedCompletion: (binding: ExecutorRunBinding) => Promise<undefined | {
            tenantId: string; projectId: string; taskId: string; toolchainSha256: string;
            executorId: string; remoteRunId: string; inputSha256: string; outputSha256: string;
        }>;
    };
    /** Host-only hooks. A remote status or an artifact's own digest cannot authorize import. */
    firmware?: {
        plan: Pick<FirmwareExpectation, "tenantId" | "taskId" | "projectId" | "target" | "toolchainSha256" | "path">;
        verifiedCompletion: (binding: ExecutorRunBinding) => Promise<FirmwareExpectation | undefined>;
        currentFencingToken: (claim: string) => string;
    };
    remoteRoot: string;
    /**
     * Fencing token of the live claim in Host authority state. The binding
     * must carry exactly this token; sourcing it from claim state is the
     * Host wiring layer's job (the C# bridge rechecks the same gate).
     */
    expectedFencingToken: string;
    timeoutMs?: number;
    pollIntervalMs?: number;
    sleep?: (milliseconds: number) => Promise<void>;
    now?: () => number;
}

export interface DispatchLinuxRunResult {
    erc?: { report: ContentRef; data: ReturnType<typeof parseErcReport>; status: "clean" | "violations" };
    simulation?: { log: ContentRef; data: ReturnType<typeof parseOperatingPoint> };
    firmware?: ContentRef;
    profile: LinuxBuildExecutorProfile;
    final: RunRecordView;
    timedOut: boolean;
}

const TERMINAL_STATUSES: Partial<Record<RunRecordView["status"], true>> = {
    succeeded: true,
    failed: true,
    cancelled: true,
};

/**
 * Dispatches one Linux executor run end to end: validates the binding
 * (frozen schema, non-empty fields, fencing equality with the live claim
 * token), loads the sealed executor profile and rechecks the connected
 * helper identity, then drives prepare/run and polls status until a terminal
 * state or the timeout.
 * A timeout returns the last non-terminal view with timedOut=true and
 * leaves the remote process running; cancellation stays an explicit
 * client.cancel call by the owner.
 */
export async function dispatchLinuxRun(
    client: ExecutorClient,
    store: ContentStore,
    binding: ExecutorRunBinding,
    spec: DispatchLinuxRunSpec,
    options: DispatchLinuxRunOptions,
    mode: "start" | "recover" = "start",
): Promise<DispatchLinuxRunResult> {
    const validated = structuredClone(validateExecutorRunBinding(binding));
    const erc = options.erc && { ...options.erc, plan: { ...options.erc.plan } };
    if (erc && (options.firmware || options.simulation || !erc.plan.tenantId || !erc.plan.projectId || !erc.plan.taskId
        || !erc.plan.version || !/^[a-f0-9]{64}$/u.test(erc.plan.projectSha256) || !/^[a-f0-9]{64}$/u.test(erc.plan.toolchainSha256)
        || !/^[^/\\:\x00-\x1f]+\.kicad_sch$/u.test(erc.plan.source) || !/^[^/\\:\x00-\x1f]+\.erc\.json$/u.test(erc.plan.path))) {
        throw new ExecutorClientError("ProtocolMismatch", "invalid ERC plan");
    }
    const firmware = options.firmware && { ...options.firmware, plan: { ...options.firmware.plan } };
    const simulation = options.simulation && { ...options.simulation, plan: { ...options.simulation.plan } };
    if (simulation && (firmware || !simulation.plan.tenantId || !simulation.plan.projectId || !simulation.plan.taskId
        || !/^[a-f0-9]{64}$/u.test(simulation.plan.toolchainSha256))) {
        throw new ExecutorClientError("ProtocolMismatch", "invalid simulation plan");
    }
    // Snapshot every caller-owned mutable input before the first await so the
    // inspected root and the subsequently authorized run cannot drift apart.
    const remoteRoot = options.remoteRoot;
    const expectedFencingToken = options.expectedFencingToken;
    const executorBootId = validated.executorBootId;
    const remoteRunId = validated.remoteRunId;
    const authority = { ...validated.authorityBinding };
    const executable = spec.executable;
    const args = [...spec.args];
    if (authority.fencingToken !== expectedFencingToken) {
        throw new ExecutorClientError(
            "OperationConflict",
            "ExecutorRunBinding fencing token does not match the current claim",
        );
    }
    const profile = loadSealedLinuxProfile(store, validated.executorProfileRef);
    if (validated.executorProfileRef.version !== String(profile.revision) || executorBootId !== profile.identity.bootId) {
        throw new ExecutorClientError(
            "ExecutorIdentityMismatch",
            "ExecutorRunBinding revision or bootId does not match the sealed executor profile",
        );
    }
    if (remoteRoot !== profile.remoteRoot) {
        throw new ExecutorClientError(
            "ExecutorIdentityMismatch",
            "dispatch remoteRoot does not match the sealed executor profile",
        );
    }
    const assertLive = () => {
        const output = simulation ?? firmware ?? erc;
        if (output && output.currentFencingToken(validated.processClaimId) !== expectedFencingToken) {
            throw new ExecutorClientError("OperationConflict", "output claim is stale");
        }
    };
    assertLive();
    const connectedFacts = await client.inspect(remoteRoot);
    validateConnectedExecutorIdentity(profile, connectedFacts);
    assertLive();
    if (mode === "start") {
        await client.prepare({ remoteRoot, remoteRunId, executable, args, authority });
        assertLive();
        await client.run(remoteRoot, remoteRunId);
    }
    const sleep = options.sleep ?? ((milliseconds: number) =>
        new Promise<void>((resolve) => setTimeout(resolve, milliseconds)));
    const now = options.now ?? (() => Date.now());
    const timeoutMs = options.timeoutMs ?? 600_000;
    const pollIntervalMs = options.pollIntervalMs ?? 250;
    const deadline = now() + timeoutMs;
    const readStatus = async () => {
        const view = await client.status(remoteRoot, remoteRunId);
        assertLive();
        if (!view || !["prepared", "running", "unknown", "succeeded", "failed", "cancelled"].includes(view.status)
            || view.remoteRunId !== remoteRunId || view.executable !== executable
            || JSON.stringify(view.args) !== JSON.stringify(args)
            || Object.entries(authority).some(([key, value]) => view.authority?.[key as keyof typeof authority] !== value)) {
            throw new ExecutorClientError("ProtocolMismatch", "status does not match the dispatched build");
        }
        return view;
    };
    let view = await readStatus();
    while (!TERMINAL_STATUSES[view.status] && now() < deadline) {
        await sleep(pollIntervalMs);
        assertLive();
        view = await readStatus();
    }
    const result = { profile, final: view, timedOut: TERMINAL_STATUSES[view.status] !== true };
    if (!firmware && !simulation && !erc) return result;
    // verify-kicad exits 5 for a completed check with findings. Preserve the failed run status.
    const findings = !!erc && view.status === "failed" && view.exitCode === 5;
    if (view.status !== "succeeded" && !findings) return result;
    if (!findings && view.exitCode !== 0) {
        throw new ExecutorClientError("ProtocolMismatch", "completion does not match the dispatched build");
    }
    // A single-writer ContentStore already journals sealed outputs across restarts.
    // Reuse only this run's exact transformation, after verifying the fresh download.
    const input = validated.inputManifestRef;
    const transformDigest = createHash("sha256").update(canonicalize({ binding: validated, executable, args,
        plan: (erc ?? simulation ?? firmware)!.plan })).digest("hex");
    const seal = (bytes: Buffer, mimeType: string, sourceRevision = input.digest): ContentRef => {
        const existing = store.records().find(record => record.derivedFrom?.transformDigest === transformDigest);
        assertLive();
        if (!existing) return store.put(bytes, { mimeType, sourceId: input.id, sourceRevision,
            derivedFrom: { artifactId: input.id, digest: input.digest, transformDigest } });
        const { state, ...reference } = existing;
        if (state !== "sealed" || reference.sourceId !== input.id || reference.sourceRevision !== sourceRevision ||
            reference.derivedFrom?.artifactId !== input.id || reference.derivedFrom.digest !== input.digest ||
            reference.mimeType !== mimeType || !bytes.equals(store.get(reference))) {
            throw new ExecutorClientError("OperationConflict", "run output conflicts with the original import");
        }
        return reference;
    };
    if (erc) {
        const completion = await erc.verifiedCompletion(structuredClone(validated));
        const status = findings ? "violations" : "clean";
        const expected = { ...erc.plan, status, executorId: profile.id, remoteRunId, inputSha256: validated.inputManifestRef.digest };
        if (!completion || Object.entries(expected).some(([key, value]) => completion[key as keyof typeof completion] !== value)) {
            throw new ExecutorClientError("ProtocolMismatch", "missing or mismatched ERC receipt");
        }
        const digest = completion.outputSha256;
        assertLive();
        const artifact = await client.readArtifact({ remoteRoot, remoteRunId, path: erc.plan.path });
        assertLive();
        if (artifact.sha256 !== digest) throw new ExecutorClientError("ProtocolMismatch", "ERC report mismatch");
        const bytes = Buffer.from(artifact.contentBase64, "base64");
        const data = parseErcReport(bytes);
        if (data.source !== erc.plan.source || data.version !== erc.plan.version || (data.errors + data.warnings > 0) !== findings) {
            throw new ExecutorClientError("ProtocolMismatch", "ERC report conflicts with run");
        }
        const report = seal(bytes, "application/json");
        return { ...result, erc: { report, data, status } };
    }
    if (simulation) {
        const completion = await simulation.verifiedCompletion(structuredClone(validated));
        const identity = { ...simulation.plan, executorId: profile.id, remoteRunId, inputSha256: validated.inputManifestRef.digest };
        if (!completion || Object.entries(identity).some(([key, value]) => completion[key as keyof typeof completion] !== value)) {
            throw new ExecutorClientError("ProtocolMismatch", "missing or mismatched simulation receipt");
        }
        const digest = completion.outputSha256;
        assertLive();
        const artifact = await client.readArtifact({ remoteRoot, remoteRunId, path: "ngspice.log" });
        assertLive();
        if (artifact.sha256 !== digest) throw new ExecutorClientError("ProtocolMismatch", "simulation log mismatch");
        const bytes = Buffer.from(artifact.contentBase64, "base64");
        const data = parseOperatingPoint(bytes);
        const log = seal(bytes, "text/plain");
        return { ...result, simulation: { log, data } };
    }
    if (!firmware) return result;
    const receipt = await firmware.verifiedCompletion(structuredClone(validated));
    const expected = { ...firmware.plan, executorId: profile.id, inputSha256: validated.inputManifestRef.digest,
        remoteRoot, remoteRunId };
    if (!receipt || Object.entries(expected).some(([key, value]) => receipt[key as keyof FirmwareExpectation] !== value)) {
        throw new ExecutorClientError("ProtocolMismatch", "missing or mismatched firmware completion receipt");
    }
    const manifestSha256 = receipt.manifestSha256;
    assertLive();
    const artifact = await client.readFirmware({ ...expected, manifestSha256 });
    assertLive();
    const content = seal(Buffer.from(artifact.contentBase64, "base64"), "application/octet-stream", manifestSha256);
    return { ...result, firmware: content };
}
