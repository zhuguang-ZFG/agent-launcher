import { canonicalDigest, canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    ExecutorRunBinding,
    ImmutableReference,
    LinuxBuildExecutorProfile,
    SystemFamily,
    Uuid,
} from "../../../contracts/src/index.ts";
import { AGENT_PROTOCOL_VERSION, type InspectFacts } from "../../../linux-executor/src/index.ts";
import type { ContentStore } from "../content/store.ts";
import { ExecutorClientError } from "./client.ts";

export interface LinuxProfileAssemblyInput {
    id: string;
    revision: number;
    kind: "linux-connector" | "wsl2";
    facts: InspectFacts;
    agentBinaryDigest: string;
    credentialRef?: string;
    remoteRoot: string;
    environmentRef: ImmutableReference;
    networkPolicyRef: ImmutableReference;
    supportedFamilies: SystemFamily[];
    sshHostKeyDigest?: string;
    sshHostPublicKey?: string;
}

/**
 * Assembles a LinuxBuildExecutorProfile from helper inspect facts and
 * validates it against the frozen contracts schema. The caller supplies
 * everything inspect cannot know: profile identity, the pinned agent digest,
 * environment/network references and the SSH host-key digest (resolved by
 * the Host side, never self-reported by the helper).
 */
export function assembleLinuxProfile(input: LinuxProfileAssemblyInput): LinuxBuildExecutorProfile {
    if (input.facts.agentProtocolVersion !== AGENT_PROTOCOL_VERSION) {
        throw new ExecutorClientError(
            "UnsupportedAgentProtocol",
            `helper protocol ${input.facts.agentProtocolVersion} is not ${AGENT_PROTOCOL_VERSION}`,
        );
    }
    if (input.kind === "linux-connector"
        && (input.sshHostKeyDigest === undefined || input.sshHostPublicKey === undefined)) {
        throw new ExecutorClientError("InvalidContract", "linux-connector requires a pinned SSH host key");
    }
    if (input.kind === "wsl2"
        && (input.sshHostKeyDigest !== undefined || input.sshHostPublicKey !== undefined)) {
        throw new ExecutorClientError("InvalidContract", "wsl2 profile must not contain SSH host key pins");
    }
    const profile = {
        id: input.id,
        revision: input.revision,
        kind: input.kind,
        identity: {
            hostId: input.facts.identity.hostId,
            bootId: input.facts.identity.bootId,
            ...(input.facts.identity.distributionId !== undefined
                ? { distributionId: input.facts.identity.distributionId }
                : {}),
            ...(input.sshHostKeyDigest !== undefined ? { sshHostKeyDigest: input.sshHostKeyDigest } : {}),
            ...(input.sshHostPublicKey !== undefined ? { sshHostPublicKey: input.sshHostPublicKey } : {}),
            userId: input.facts.identity.userId,
        },
        agentProtocolVersion: input.facts.agentProtocolVersion,
        agentBinaryDigest: input.agentBinaryDigest,
        ...(input.credentialRef !== undefined ? { credentialRef: input.credentialRef } : {}),
        remoteRoot: input.remoteRoot,
        filesystem: input.facts.filesystem,
        environmentRef: input.environmentRef,
        supportedFamilies: input.supportedFamilies,
        networkPolicyRef: input.networkPolicyRef,
    };
    validateContract("LinuxBuildExecutorProfile", profile);
    return profile;
}

/**
 * Validates an ExecutorRunBinding against the frozen schema plus the
 * bridge-level non-empty checks schema strings alone cannot express
 * (identifiers and the fencing token). Epoch/fencing equality against the
 * current Host authority is rechecked by the Host bridge at dispatch time;
 * this validator is the frozen-shape gate every binding must pass first.
 */
export function validateExecutorRunBinding(binding: unknown): ExecutorRunBinding {
    validateContract("ExecutorRunBinding", binding);
    const record = binding as ExecutorRunBinding;
    const required: Array<[string, string]> = [
        ["parentOperationId", record.parentOperationId],
        ["remoteRunId", record.remoteRunId],
        ["executorBootId", record.executorBootId],
        ["processClaimId", record.processClaimId],
        ["authorityBinding.rootId", record.authorityBinding.rootId],
        ["authorityBinding.restoreGeneration", record.authorityBinding.restoreGeneration],
        ["authorityBinding.authorityId", record.authorityBinding.authorityId],
        ["authorityBinding.authorityEpoch", record.authorityBinding.authorityEpoch],
        ["authorityBinding.fencingToken", record.authorityBinding.fencingToken],
    ];
    for (const [name, value] of required) {
        if (value === "") throw new ContractError("InvalidContract", `ExecutorRunBinding.${name} must be non-empty`);
    }
    return record;
}

/**
 * Rechecks the connected helper against the immutable profile before a run
 * can be prepared. Capacity is intentionally live data and may change; the
 * filesystem identity and semantics must remain the same.
 */
export function validateConnectedExecutorIdentity(
    profile: LinuxBuildExecutorProfile,
    facts: InspectFacts,
): void {
    if (facts === null || typeof facts !== "object") {
        throw new ExecutorClientError("ProtocolMismatch", "connected executor inspect facts are missing");
    }
    if (facts.agentProtocolVersion !== profile.agentProtocolVersion) {
        throw new ExecutorClientError(
            "UnsupportedAgentProtocol",
            "connected executor helper protocol does not match the sealed profile",
        );
    }

    const expectedIdentity = profile.identity;
    const actualIdentity = facts.identity;
    const identityFields: Array<[string, unknown, unknown]> = [
        ["hostId", expectedIdentity.hostId, actualIdentity?.hostId],
        ["bootId", expectedIdentity.bootId, actualIdentity?.bootId],
        ["userId", expectedIdentity.userId, actualIdentity?.userId],
    ];
    for (const [name, expected, actual] of identityFields) {
        if (typeof expected !== "string" || expected === "" || typeof actual !== "string" || actual === "" || expected !== actual) {
            throw new ExecutorClientError(
                "ExecutorIdentityMismatch",
                `connected executor ${name} does not match the sealed profile`,
            );
        }
    }
    const expectedDistribution = expectedIdentity.distributionId;
    const actualDistribution = actualIdentity?.distributionId;
    if (expectedDistribution !== undefined || actualDistribution !== undefined) {
        if (typeof expectedDistribution !== "string" || expectedDistribution === "" ||
            typeof actualDistribution !== "string" || actualDistribution === "" ||
            expectedDistribution !== actualDistribution) {
            throw new ExecutorClientError(
                "ExecutorIdentityMismatch",
                "connected executor distributionId does not match the sealed profile",
            );
        }
    }

    const expectedFilesystem = profile.filesystem;
    const actualFilesystem = facts.filesystem;
    if (!actualFilesystem ||
        expectedFilesystem.identity !== actualFilesystem.identity ||
        expectedFilesystem.caseSensitive !== actualFilesystem.caseSensitive ||
        expectedFilesystem.symlinks !== actualFilesystem.symlinks ||
        expectedFilesystem.unixModes !== actualFilesystem.unixModes) {
        throw new ExecutorClientError(
            "FilesystemSemanticsUnsupported",
            "connected executor filesystem does not match the sealed profile",
        );
    }
}

export interface ExecutorInspectSource {
    inspect(remoteRoot: string): Promise<InspectFacts>;
}

export interface LinuxProfileInspectionInput extends Omit<LinuxProfileAssemblyInput, "facts"> {
    sourceId: Uuid;
}

/**
 * Runs helper inspect, assembles the frozen Linux profile and seals it into
 * the content store. This is the single Host/SSH inspect-to-profile path;
 * callers still perform the Host-side profile/binding validation.
 */
export async function inspectLinuxProfile(
    client: ExecutorInspectSource,
    store: ContentStore,
    input: LinuxProfileInspectionInput,
): Promise<{ profile: LinuxBuildExecutorProfile; sealed: ImmutableReference }> {
    const facts = await client.inspect(input.remoteRoot);
    const { sourceId, ...assembly } = input;
    const profile = assembleLinuxProfile({ ...assembly, facts });
    return { profile, sealed: sealLinuxProfile(store, profile, sourceId) };
}

/**
 * Seals an assembled Linux executor profile into the workspace content
 * store and returns its immutable reference (store artifact id, profile
 * revision as version, canonical digest). The profile is revalidated
 * against the frozen schema plus the sha256-hex digest shape before any
 * bytes are stored, mirroring the Host-side bridge gate.
 */
export function sealLinuxProfile(
    store: ContentStore,
    profile: LinuxBuildExecutorProfile,
    sourceId: Uuid,
): ImmutableReference {
    validateContract("LinuxBuildExecutorProfile", profile);
    if (!/^[0-9a-f]{64}$/u.test(profile.agentBinaryDigest)) {
        throw new ContractError("InvalidContract", "agentBinaryDigest must be 64 hex characters");
    }
    const bytes = new TextEncoder().encode(canonicalize(profile));
    const sealed = store.put(bytes, {
        mimeType: "application/json",
        sourceId,
        sourceRevision: String(profile.revision),
    });
    return { id: sealed.artifactId, version: String(profile.revision), digest: sealed.digest };
}

/**
 * Loads a sealed executor profile by immutable reference. The store record
 * must be sealed and digest-bound to the reference; bytes are re-verified
 * against the canonical digest and the frozen schema before returning.
 */
export function loadSealedLinuxProfile(store: ContentStore, reference: ImmutableReference): LinuxBuildExecutorProfile {
    const record = store.record(reference.id);
    if (!record || record.state !== "sealed") {
        throw new ContractError("AttachmentInvalid", "executor profile is not sealed");
    }
    if (record.digest !== reference.digest) {
        throw new ContractError("AttachmentInvalid", "executor profile digest mismatch");
    }
    const { state: _state, ...contentRef } = record;
    const bytes = store.get(contentRef);
    if (canonicalDigest(bytes) !== reference.digest) {
        throw new ContractError("AttachmentInvalid", "executor profile bytes changed");
    }
    const profile = JSON.parse(new TextDecoder().decode(bytes)) as LinuxBuildExecutorProfile;
    validateContract("LinuxBuildExecutorProfile", profile);
    return profile;
}
