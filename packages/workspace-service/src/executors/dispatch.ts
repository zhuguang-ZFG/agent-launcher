import type {
    ExecutorRunBinding,
    LinuxBuildExecutorProfile,
} from "../../../contracts/src/index.ts";
import type { RunRecordView } from "../../../linux-executor/src/index.ts";
import type { ContentStore } from "../content/store.ts";
import { ExecutorClientError, type ExecutorClient } from "./client.ts";
import { loadSealedLinuxProfile, validateExecutorRunBinding } from "./profiles.ts";

export interface DispatchLinuxRunSpec {
    executable: string;
    args: string[];
}

export interface DispatchLinuxRunOptions {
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
 * token), loads and revalidates the sealed executor profile, then drives
 * prepare/run and polls status until a terminal state or the timeout.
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
): Promise<DispatchLinuxRunResult> {
    const validated = validateExecutorRunBinding(binding);
    if (validated.authorityBinding.fencingToken !== options.expectedFencingToken) {
        throw new ExecutorClientError(
            "OperationConflict",
            "ExecutorRunBinding fencing token does not match the current claim",
        );
    }
    const profile = loadSealedLinuxProfile(store, validated.executorProfileRef);
    await client.prepare({
        remoteRoot: options.remoteRoot,
        remoteRunId: validated.remoteRunId,
        executable: spec.executable,
        args: spec.args,
        authority: validated.authorityBinding,
    });
    await client.run(options.remoteRoot, validated.remoteRunId);
    const sleep = options.sleep ?? ((milliseconds: number) =>
        new Promise<void>((resolve) => setTimeout(resolve, milliseconds)));
    const now = options.now ?? (() => Date.now());
    const timeoutMs = options.timeoutMs ?? 600_000;
    const pollIntervalMs = options.pollIntervalMs ?? 250;
    const deadline = now() + timeoutMs;
    let view = await client.status(options.remoteRoot, validated.remoteRunId);
    while (!TERMINAL_STATUSES[view.status] && now() < deadline) {
        await sleep(pollIntervalMs);
        view = await client.status(options.remoteRoot, validated.remoteRunId);
    }
    return { profile, final: view, timedOut: TERMINAL_STATUSES[view.status] !== true };
}
