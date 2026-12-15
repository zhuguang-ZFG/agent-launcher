import { createHash, verify, type KeyObject } from "node:crypto";
import { canonicalize, ContractError, type ExecutorRunBinding } from "../../../contracts/src/index.ts";
import type { DispatchDecision } from "./pool.ts";
import type { DispatchLinuxRunOptions, DispatchLinuxRunSpec } from "./dispatch.ts";
import { validateExecutorRunBinding } from "./profiles.ts";

export interface CompletionProof {
    issuedAt: number;
    expiresAt: number;
    signature: string;
}

export interface CompletionAuthority {
    /** Host-supplied trust anchor. Never take the key from the receipt. */
    publicKey: KeyObject;
    proofFor: (runId: string) => Promise<CompletionProof | undefined>;
    signedRunFor?: (runId: string) => Promise<{ run: VerifiedCompletionRun; proof: CompletionProof } | undefined>;
}

type ImportPlan = NonNullable<DispatchLinuxRunOptions["erc" | "simulation" | "firmware"]>["plan"];

/** One authenticated control-plane snapshot. The digest is the original e19_queue.bindingSha256. */
export interface VerifiedCompletionRun {
    decision: DispatchDecision;
    binding: ExecutorRunBinding;
    spec: DispatchLinuxRunSpec;
    plan: ImportPlan;
    bindingSha256: string;
    /** Independently verified output, or the verified firmware manifest covering the image and all parts. */
    artifact: { bindingSha256: string; path: string; sha256: string; remoteRoot?: string };
    /** Requires a verified process-tree or cgroup termination record, beyond the helper exit status. */
    termination: { bindingSha256: string; processTreeTerminated: true; status: "succeeded" | "failed"; exitCode: number };
    expiresAt: number;
}

export interface CompletionCustodian {
    publicKey: KeyObject;
    /** Only active, admitted reservations with a live claim and independently authenticated evidence. */
    readVerifiedRuns: (runId: string) => Promise<readonly VerifiedCompletionRun[]>;
    /** The signing key stays with the custodian. */
    sign: (payload: Uint8Array) => Promise<Uint8Array>;
}

const text = (value: unknown): value is string => typeof value === "string" && !!value.trim() && !value.includes("\0");
const digest = (value: unknown) => typeof value === "string" && /^[a-f0-9]{64}$/u.test(value);

function receiptFor(runId: string, run: VerifiedCompletionRun) {
    const { decision, binding, spec, plan, bindingSha256, artifact, termination } = run;
    if (!decision || !binding || !spec || !plan || !artifact || !termination ||
        decision.runId !== runId || decision.state !== "dispatched" || decision.userConfirmationRequired !== false ||
        binding.remoteRunId !== runId || !digest(decision.inputSha256) || binding.inputManifestRef?.digest !== decision.inputSha256 ||
        plan.tenantId !== decision.tenantId || plan.taskId !== decision.taskId || !digest(plan.toolchainSha256) ||
        ![decision.tenantId, decision.taskId, decision.executorId, plan.projectId, spec.executable].every(text) ||
        !Array.isArray(spec.args) || !spec.args.every(arg => typeof arg === "string" && !arg.includes("\0")) ||
        termination.processTreeTerminated !== true || termination.bindingSha256 !== bindingSha256 ||
        artifact.bindingSha256 !== bindingSha256 || !digest(artifact.sha256)) return undefined;
    try {
        validateExecutorRunBinding(binding);
        const frozen = createHash("sha256").update(canonicalize({ decision, binding, spec, plan })).digest("hex");
        if (bindingSha256 !== frozen) return undefined;
    } catch (error) {
        if (error instanceof ContractError) return undefined;
        throw error;
    }

    const findings = decision.capability === "kicad-erc" && termination.status === "failed" && termination.exitCode === 5;
    if (!findings && (termination.status !== "succeeded" || termination.exitCode !== 0)) return undefined;
    const identity = { tenantId: decision.tenantId, taskId: decision.taskId, projectId: plan.projectId,
        toolchainSha256: plan.toolchainSha256, executorId: decision.executorId, remoteRunId: runId, inputSha256: decision.inputSha256 };
    if (decision.capability === "ngspice" && !("path" in plan) && artifact.path === "ngspice.log") {
        return { ...identity, outputSha256: artifact.sha256 };
    }
    if (decision.capability === "kicad-erc" && "source" in plan && artifact.path === plan.path &&
        digest(plan.projectSha256) && text(plan.version) && text(plan.source) && /^[^/\\:\x00-\x1f]+\.kicad_sch$/u.test(plan.source) &&
        text(plan.path) && /^[^/\\:\x00-\x1f]+\.erc\.json$/u.test(plan.path)) {
        return { ...identity, projectSha256: plan.projectSha256, source: plan.source, version: plan.version, path: plan.path,
            outputSha256: artifact.sha256, status: findings ? "violations" : "clean" };
    }
    if (["firmware", "esp32", "stm32"].includes(decision.capability) && "target" in plan && text(plan.target) &&
        artifact.path === "firmware-manifest.json" && text(artifact.remoteRoot) && text(plan.path) &&
        plan.path !== artifact.path && !/[\\:\x00-\x1f]/u.test(plan.path) &&
        plan.path.split("/").every(part => part && part !== "." && part !== "..")) {
        return { ...identity, target: plan.target, path: plan.path, remoteRoot: artifact.remoteRoot, manifestSha256: artifact.sha256 };
    }
    return undefined;
}

/** Construct only inside the trusted control plane. The pool can request a proof by run ID alone. */
export function createCompletionAuthority(custodian: CompletionCustodian): CompletionAuthority {
    const { publicKey } = custodian;
    if (publicKey?.type !== "public" || publicKey.asymmetricKeyType !== "ed25519" ||
        typeof custodian.readVerifiedRuns !== "function" || typeof custodian.sign !== "function") {
        throw new Error("invalid completion custodian");
    }
    const read = custodian.readVerifiedRuns.bind(custodian);
    const sign = custodian.sign.bind(custodian);
    async function signedRunFor(runId: string) {
        if (!text(runId)) return undefined;
        const matches = await read(runId);
        if (!Array.isArray(matches) || matches.length !== 1 || !matches[0]) return undefined;
        const run: VerifiedCompletionRun = structuredClone(matches[0]);
        const completion = receiptFor(runId, run);
        if (!completion) return undefined;
        const { decision, binding, spec, expiresAt } = run;
        const issuedAt = Date.now();
        if (!Number.isSafeInteger(issuedAt) || !Number.isSafeInteger(expiresAt) || issuedAt >= expiresAt) return undefined;
        const bytes = await sign(completionPayload(decision, binding, spec, completion, { issuedAt, expiresAt }));
        if (!(bytes instanceof Uint8Array) || bytes.length !== 64) return undefined;
        const proof = { issuedAt, expiresAt, signature: Buffer.from(bytes).toString("base64") };
        return checkCompletion(publicKey, proof, decision, binding, spec, completion) ? { run, proof } : undefined;
    }
    return Object.freeze({ publicKey, signedRunFor, proofFor: async (runId: string) => (await signedRunFor(runId))?.proof });
}

/** The Host only reports process status. Bind it to the independently observed output and termination. */
export async function verifyHostCompletion(authority: CompletionAuthority, runId: string, bindingSha256: string,
    result: { status: string; exitCode: number | null }) {
    const signed = structuredClone(await authority.signedRunFor?.(runId));
    if (!signed || signed.run.bindingSha256 !== bindingSha256) return false;
    const { decision, binding, spec, termination } = signed.run;
    const receipt = receiptFor(runId, signed.run);
    return !!receipt && termination.status === result.status && termination.exitCode === result.exitCode &&
        checkCompletion(authority.publicKey, signed.proof, decision, binding, spec, receipt);
}

export function completionPayload(decision: DispatchDecision, binding: ExecutorRunBinding,
    spec: DispatchLinuxRunSpec, completion: unknown, validity: Pick<CompletionProof, "issuedAt" | "expiresAt">) {
    const { issuedAt, expiresAt } = validity;
    return Buffer.from(canonicalize({ domain: "embit.e19.completion.v1", decision: { ...decision },
        binding, spec, completion, issuedAt, expiresAt }), "utf8");
}

export function checkCompletion(publicKey: KeyObject, proof: CompletionProof | undefined,
    decision: DispatchDecision, binding: ExecutorRunBinding, spec: DispatchLinuxRunSpec, completion: unknown) {
    if (!proof || publicKey.type !== "public" || publicKey.asymmetricKeyType !== "ed25519") return false;
    const { issuedAt, expiresAt, signature } = proof;
    const now = Date.now();
    if (!Number.isSafeInteger(issuedAt) || !Number.isSafeInteger(expiresAt) || issuedAt > now || now >= expiresAt ||
        typeof signature !== "string" || signature.length !== 88) return false;
    const bytes = Buffer.from(signature, "base64");
    return bytes.length === 64 && bytes.toString("base64") === signature &&
        verify(null, completionPayload(decision, binding, spec, completion, { issuedAt, expiresAt }), publicKey, bytes);
}
