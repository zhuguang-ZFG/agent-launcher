import { verify, type KeyObject } from "node:crypto";
import { canonicalize, ContractError, type ExecutorDispatchRequest } from "../../../contracts/src/index.ts";
import type { InspectFacts } from "../../../linux-executor/src/index.ts";
import type { ContentStore } from "../content/store.ts";
import type { DispatchDecision } from "./pool.ts";
import { loadSealedLinuxProfile, validateConnectedExecutorIdentity } from "./profiles.ts";

/** Live Host observations, independent of task arguments and the signed approval. */
export interface NodeObservation {
    facts: InspectFacts;
    effectiveUid: number;
    hostKeyDigest: string;
    bundleDigest: string;
    helperDigest: string;
    startupDigest: string;
    executableDigest: string;
    capacity: number;
}

export interface LaunchApproval {
    issuedAt: number;
    expiresAt: number;
    signature: string;
}

export interface NodeAuthority {
    publicKey: KeyObject;
    observe(executorId: string, executable: string): NodeObservation | undefined;
    approvalFor(runId: string): LaunchApproval | undefined;
}

// A release custodian approves one exact command and one observed generation.
// Inspect facts are verified against the immutable profile, independently of the approval.
export function launchPayload(decision: DispatchDecision, request: ExecutorDispatchRequest, node: NodeObservation,
    bindingSha256: string, { issuedAt, expiresAt }: Pick<LaunchApproval, "issuedAt" | "expiresAt">) {
    const { facts: _facts, ...generation } = node;
    return Buffer.from(canonicalize({ domain: "embit.e19.launch.v1", decision: { ...decision }, request,
        bindingSha256, generation, issuedAt, expiresAt }), "utf8");
}

export function requireNodeApproval(store: ContentStore, authority: NodeAuthority, decision: DispatchDecision,
    request: ExecutorDispatchRequest, maxTasks: number, bindingSha256: string) {
    const profile = loadSealedLinuxProfile(store, request.binding.executorProfileRef);
    const node = authority.observe(decision.executorId, request.executable);
    const proof = authority.approvalFor(decision.runId);
    const now = Date.now();
    const key = authority.publicKey;
    if (!node || !proof || key.type !== "public" || key.asymmetricKeyType !== "ed25519" ||
        !Number.isSafeInteger(proof.issuedAt) || !Number.isSafeInteger(proof.expiresAt) ||
        proof.issuedAt > now || proof.expiresAt <= now || typeof proof.signature !== "string" || proof.signature.length !== 88 ||
        !Number.isSafeInteger(node.effectiveUid) || node.effectiveUid <= 0 || profile.identity.userId === "root" ||
        !Number.isSafeInteger(node.capacity) || node.capacity < maxTasks ||
        profile.kind !== "linux-connector" || profile.id !== decision.executorId || !profile.identity.sshHostKeyDigest ||
        String(profile.revision) !== request.binding.executorProfileRef.version ||
        profile.identity.sshHostKeyDigest !== node.hostKeyDigest || profile.identity.bootId !== request.binding.executorBootId ||
        decision.runId !== request.binding.remoteRunId || decision.inputSha256 !== request.binding.inputManifestRef.digest ||
        profile.agentBinaryDigest !== node.helperDigest || ![node.bundleDigest, node.startupDigest, node.helperDigest,
            node.executableDigest].every(digest => typeof digest === "string" && /^[0-9a-f]{64}$/u.test(digest))) {
        throw new ContractError("OperationConflict", "missing or stale executor admission");
    }
    validateConnectedExecutorIdentity(profile, node.facts);
    const bytes = Buffer.from(proof.signature, "base64");
    if (bytes.length !== 64 || bytes.toString("base64") !== proof.signature ||
        !verify(null, launchPayload(decision, request, node, bindingSha256, proof), key, bytes)) {
        throw new ContractError("OperationConflict", "executor admission signature mismatch");
    }
}
