/**
 * E19 admission and recovery. The trusted resolver supplies a Host bridge
 * for the selected executor. Recovery may only query the original run.
 */

import { DatabaseSync } from "node:sqlite";
import { createHash, randomUUID } from "node:crypto";
import { canonicalize, ContractError, validateContract, type ExecutorDispatchRequest, type ExecutorRunBinding } from "../../../contracts/src/index.ts";
import type { ContentStore } from "../content/store.ts";
import type { BoundRootControl } from "../lifecycle/root-drain.ts";
import { requireNodeApproval, type NodeAuthority } from "./admission.ts";
import { dispatchHostRun, type HostRunAdmission } from "./client.ts";
import { ExecutorClientError } from "./client.ts";
import { checkCompletion, verifyHostCompletion, type CompletionAuthority, type VerifiedCompletionRun } from "./completion.ts";
import { dispatchLinuxRun } from "./dispatch.ts";
import { loadSealedLinuxProfile, validateExecutorRunBinding } from "./profiles.ts";

export type PoolTaskState = "queued" | "dispatched" | "completed" | "blocked";

export interface PoolExecutor {
    id: string;
    capabilities: readonly string[];
    available: boolean;
    /** Product E19 admission is required even when a node is reachable. */
    productAdmitted: boolean;
    activeTasks: number;
    maxTasks: number;
}

export interface PoolTask {
    inputSha256: string;
    id: string;
    tenantId: string;
    capability: string;
    /** A single task is always assigned to one executor. */
    state: PoolTaskState;
    sequence: number;
}

export interface DispatchDecision {
    inputSha256: string;
    runId: string;
    taskId: string;
    tenantId: string;
    executorId: string;
    capability: string;
    state: "dispatched";
    userConfirmationRequired: false;
}

export interface PoolOptions {
    /** Shared control-plane connection. Defaults to an isolated transient queue. */
    database?: DatabaseSync;
    /** An import proof alone does not establish process tree termination or release capacity. */
    completionAuthority?: CompletionAuthority;
    nodeAuthority?: NodeAuthority;
    verifyCompletion?: (decision: Readonly<DispatchDecision>, receipt: unknown) => boolean;
    perTenantLimit?: number;
    productDispatchEnabled?: boolean;
}

export class E19DispatchPool {
    private readonly executors: PoolExecutor[];
    private readonly db: DatabaseSync;
    private readonly completionAuthority?: CompletionAuthority;
    private readonly nodeAuthority?: NodeAuthority;
    private readonly verifyCompletion: PoolOptions["verifyCompletion"];
    private readonly perTenantLimit: number;
    private readonly productDispatchEnabled: boolean;

    constructor(executors: readonly PoolExecutor[], options: PoolOptions = {}) {
        this.executors = executors.map((executor) => ({ ...executor, capabilities: [...executor.capabilities] }));
        this.perTenantLimit = options.perTenantLimit ?? 2;
        this.productDispatchEnabled = options.productDispatchEnabled === true;
        this.verifyCompletion = options.verifyCompletion;
        const nodes = options.nodeAuthority;
        if (nodes) this.nodeAuthority = { publicKey: nodes.publicKey, observe: nodes.observe.bind(nodes),
            approvalFor: nodes.approvalFor.bind(nodes) };
        const authority = options.completionAuthority;
        if (authority) {
            if (authority.publicKey.type !== "public" || authority.publicKey.asymmetricKeyType !== "ed25519" ||
                typeof authority.proofFor !== "function") throw new Error("invalid completion authority");
            this.completionAuthority = { publicKey: authority.publicKey, proofFor: authority.proofFor.bind(authority),
                signedRunFor: authority.signedRunFor?.bind(authority) };
        }
        if (!Number.isInteger(this.perTenantLimit) || this.perTenantLimit < 1) {
            throw new Error("perTenantLimit must be a positive integer");
        }
        const ids = new Set<string>();
        for (const executor of this.executors) {
            if (!executor.id || ids.has(executor.id)) throw new Error("executor ids must be unique and non-empty");
            if (!Number.isInteger(executor.activeTasks) || executor.activeTasks < 0 ||
                !Number.isInteger(executor.maxTasks) || executor.maxTasks < 1 || executor.activeTasks > executor.maxTasks) {
                throw new Error(`executor ${executor.id} has invalid capacity`);
            }
            ids.add(executor.id);
        }
        this.db = options.database ?? new DatabaseSync(":memory:");
        const legacy = `CREATE TABLE e19_queue (
            sequence INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, tenantId TEXT NOT NULL,
            capability TEXT NOT NULL, inputSha256 TEXT NOT NULL, executorId TEXT, runId TEXT UNIQUE,
            state TEXT NOT NULL CHECK(state IN ('queued','dispatched','completed'))
        ) STRICT`;
        const tenantSchema = `CREATE TABLE e19_queue (
            sequence INTEGER PRIMARY KEY, id TEXT NOT NULL, tenantId TEXT NOT NULL,
            capability TEXT NOT NULL, inputSha256 TEXT NOT NULL, executorId TEXT, runId TEXT UNIQUE,
            state TEXT NOT NULL CHECK(state IN ('queued','dispatched','completed')), UNIQUE(tenantId,id)
        ) STRICT`;
        const schema = tenantSchema.replace("UNIQUE(tenantId,id)", "bindingSha256 TEXT, UNIQUE(tenantId,id)");
        const normalize = (sql: string) => sql.replace(/\s+/gu, " ").trim();
        const current = () => this.db.prepare("SELECT sql FROM sqlite_schema WHERE type='table' AND name='e19_queue'").get()?.sql;
        if (normalize(String(current())) === normalize(schema)) return;
        this.db.exec("BEGIN IMMEDIATE");
        try {
            const previous = current();
            if (previous === undefined) this.db.exec(schema);
            else if ([legacy, tenantSchema].some(sql => normalize(String(previous)) === normalize(sql))) {
                this.db.exec("ALTER TABLE e19_queue RENAME TO e19_queue_legacy");
                this.db.exec(schema);
                // An old run still occupies capacity. Recovery cannot supply its missing original binding.
                this.db.exec("INSERT INTO e19_queue SELECT *, NULL FROM e19_queue_legacy");
                this.db.exec("DROP TABLE e19_queue_legacy");
            } else if (normalize(String(previous)) !== normalize(schema)) throw new Error("unsupported E19 queue schema");
            this.db.exec("CREATE INDEX IF NOT EXISTS e19_state ON e19_queue(state,sequence)");
            this.db.exec("COMMIT");
        } catch (error) {
            this.db.exec("ROLLBACK");
            throw error;
        }
    }

    enqueue(task: Omit<PoolTask, "state" | "sequence">): PoolTask {
        const { id, tenantId, capability, inputSha256 } = task;
        if (![id, tenantId, capability].every(value => typeof value === "string" && value.trim() && !value.includes("\0"))
            || !/^[0-9a-f]{64}$/u.test(inputSha256)) throw new Error("invalid task identity or input digest");
        return this.db.prepare("INSERT INTO e19_queue(id,tenantId,capability,inputSha256,state) VALUES (?,?,?,?,'queued') RETURNING id,tenantId,capability,inputSha256,state,sequence")
            .get(id, tenantId, capability, inputSha256) as unknown as PoolTask;
    }

    dispatchNext(capabilities?: ReadonlySet<string>): DispatchDecision | undefined {
        if (!this.productDispatchEnabled) return undefined;
        this.db.exec("BEGIN IMMEDIATE");
        try {
            const decision = this.reserve(capabilities);
            this.db.exec("COMMIT");
            return decision;
        } catch (error) {
            this.db.exec("ROLLBACK");
            throw error;
        }
    }

    /** Only fresh reservations can start processes. Recovery uses assignment and status. */
    async runNext(resolve: (decision: Readonly<DispatchDecision>) => Promise<Parameters<typeof dispatchLinuxRun>>) {
        if (!this.completionAuthority || this.nodeAuthority) return undefined;
        const decision = this.dispatchNext(managedCapabilities);
        if (!decision) return undefined;
        return this.execute(decision, await resolve(decision), "start");
    }

    /** A Host reservation is immutable even if a different operation is submitted after a restart. */
    async submitHostTask(tenantId: string, taskId: string, content: ContentStore, control: BoundRootControl,
        input: ExecutorDispatchRequest, plan: VerifiedCompletionRun["plan"], admission: HostRunAdmission) {
        const request = structuredClone(validateContract("ExecutorDispatchRequest", input));
        const historical = admission.store.read().operations.some(record => record.request.operationId === request.binding.parentOperationId);
        const decision = this.lookupAssignment(tenantId, taskId, historical);
        const node = this.executors.find(item => item.id === decision?.executorId);
        const authority = this.nodeAuthority;
        if (!decision) {
            throw new ContractError("OperationConflict", "no admitted executor reservation");
        }
        if (plan.tenantId !== tenantId || plan.taskId !== taskId) throw new ContractError("OperationConflict");
        const { binding, executable, args } = request;
        const spec = { executable, args };
        const digest = createHash("sha256").update(canonicalize({ decision, binding, spec, plan })).digest("hex");
        const checkLaunch = () => {
            if (!this.productDispatchEnabled || !authority || !this.completionAuthority || !node?.available ||
                !node.productAdmitted || !managedCapabilities.has(decision.capability) || !node.capabilities.includes(decision.capability) ||
                this.assignment(tenantId, taskId)?.runId !== decision.runId) throw new ContractError("OperationConflict");
            requireNodeApproval(content, authority, decision, request, node.maxTasks, digest);
        };
        const frozen = () => this.db.prepare("SELECT bindingSha256 FROM e19_queue WHERE tenantId=? AND id=? AND runId=? AND state='dispatched'")
            .get(tenantId, taskId, decision.runId)?.bindingSha256;
        // Only the journal can replay a durable receipt. Never reauthorize an old launch for a read.
        if (historical) {
            const original = this.db.prepare("SELECT bindingSha256 FROM e19_queue WHERE tenantId=? AND id=? AND runId=?")
                .get(tenantId, taskId, decision.runId);
            if (original?.bindingSha256 !== digest) throw new ContractError("OperationConflict");
        } else checkLaunch();
        return dispatchHostRun(control, request, { ...admission,
            beforeDispatch: () => {
                checkLaunch();
                const written = this.db.prepare(`UPDATE e19_queue SET bindingSha256=? WHERE tenantId=? AND id=? AND runId=?
                    AND state='dispatched' AND bindingSha256 IS NULL`).run(digest, tenantId, taskId, decision.runId);
                if (written.changes !== 1) throw new ContractError("OperationConflict");
            },
            currentFencingToken: claim => {
                if (frozen() !== digest) throw new ContractError("OperationConflict");
                return admission.currentFencingToken(claim);
            },
            verifyTerminal: result => verifyHostCompletion(this.completionAuthority!, decision.runId, digest, result),
        });
    }

    async recover(tenantId: string, taskId: string,
        resolve: (decision: Readonly<DispatchDecision>) => Promise<Parameters<typeof dispatchLinuxRun>>) {
        const decision = this.assignment(tenantId, taskId);
        if (!decision || this.nodeAuthority || !this.productDispatchEnabled || !this.completionAuthority || !managedCapabilities.has(decision.capability)) return undefined;
        if (!this.executors.some(node => node.id === decision.executorId && node.available === true &&
            node.productAdmitted === true && node.capabilities.includes(decision.capability))) return undefined;
        return this.execute(decision, await resolve(decision), "recover");
    }

    private async execute(decision: DispatchDecision, [client, store, request, command, options]: Parameters<typeof dispatchLinuxRun>,
        mode: "start" | "recover") {
        const authority = this.completionAuthority!;
        const binding = structuredClone(validateExecutorRunBinding(request));
        const spec = structuredClone(command);
        const profile = loadSealedLinuxProfile(store, binding.executorProfileRef);
        const plan = options.erc?.plan ?? options.simulation?.plan ?? options.firmware?.plan;
        const kindMatches = [options.erc, options.simulation, options.firmware].filter(Boolean).length === 1 &&
            (decision.capability === "kicad-erc" ? !!options.erc : decision.capability === "ngspice" ? !!options.simulation : !!options.firmware);
        const active = () => this.assignment(decision.tenantId, decision.taskId)?.runId === decision.runId;
        if (!kindMatches || profile.id !== decision.executorId || binding.remoteRunId !== decision.runId ||
            binding.inputManifestRef.digest !== decision.inputSha256 || plan?.tenantId !== decision.tenantId ||
            plan.taskId !== decision.taskId || !active()) throw new Error("dispatch does not match pool reservation");
        const digest = createHash("sha256").update(canonicalize({ decision, binding, spec, plan })).digest("hex");
        const key = [decision.tenantId, decision.taskId, decision.runId];
        if (mode === "start") {
            const written = this.db.prepare(`UPDATE e19_queue SET bindingSha256=? WHERE tenantId=? AND id=? AND runId=?
                AND state='dispatched' AND bindingSha256 IS NULL`).run(digest, ...key);
            if (written.changes !== 1) throw new Error("cannot freeze run binding");
        } else {
            const stored = this.db.prepare("SELECT bindingSha256 FROM e19_queue WHERE tenantId=? AND id=? AND runId=? AND state='dispatched'").get(...key);
            if (stored?.bindingSha256 !== digest) throw new Error("recovery binding does not match original dispatch");
        }
        let proofExpiry: number | undefined;
        const verify = <T>(read: (run: ExecutorRunBinding) => Promise<T>) => async (run: ExecutorRunBinding) => {
            const receipt = structuredClone(await read(run));
            const proof = structuredClone(await authority.proofFor(decision.runId));
            if (!receipt || !proof || !checkCompletion(authority.publicKey, proof, decision, binding, spec, receipt)) {
                throw new ExecutorClientError("ProtocolMismatch", "missing or invalid signed completion");
            }
            proofExpiry = proof.expiresAt;
            return receipt;
        };
        const guard = (current: (claim: string) => string) => (claim: string) => {
            if (!active()) throw new Error("pool reservation expired");
            if (proofExpiry !== undefined && Date.now() >= proofExpiry) {
                throw new ExecutorClientError("ProtocolMismatch", "completion expired during import");
            }
            return current(claim);
        };
        const result = await dispatchLinuxRun(client, store, binding, spec, {
            ...options,
            erc: options.erc && { ...options.erc, currentFencingToken: guard(options.erc.currentFencingToken),
                verifiedCompletion: verify(options.erc.verifiedCompletion) },
            simulation: options.simulation && { ...options.simulation, currentFencingToken: guard(options.simulation.currentFencingToken),
                verifiedCompletion: verify(options.simulation.verifiedCompletion) },
            firmware: options.firmware && { ...options.firmware, currentFencingToken: guard(options.firmware.currentFencingToken),
                verifiedCompletion: verify(options.firmware.verifiedCompletion) },
        }, mode);
        return { decision, result };
    }

    private reserve(capabilities?: ReadonlySet<string>): DispatchDecision | undefined {
        const load = new Map<string, number>();
        const tenants = new Map<string, number>();
        for (const row of this.db.prepare("SELECT tenantId,executorId FROM e19_queue WHERE state='dispatched'").all()) {
            const tenant = String(row.tenantId);
            const node = String(row.executorId);
            tenants.set(tenant, (tenants.get(tenant) ?? 0) + 1);
            load.set(node, (load.get(node) ?? 0) + 1);
        }
        const used = (node: PoolExecutor) => node.activeTasks + (load.get(node.id) ?? 0);
        const available = this.executors.filter(node => node.available === true && node.productAdmitted === true && used(node) < node.maxTasks);
        for (const row of this.db.prepare("SELECT * FROM e19_queue WHERE state='queued' ORDER BY sequence").iterate()) {
            const task = row as unknown as PoolTask;
            if (capabilities && !capabilities.has(task.capability)) continue;
            if ((tenants.get(task.tenantId) ?? 0) >= this.perTenantLimit) continue;
            const order = preferredNodes.get(task.capability) ?? [];
            const rank = (node: PoolExecutor) => order.includes(node.id) ? order.indexOf(node.id) : order.length;
            const [selected] = available.filter(node => node.capabilities.includes(task.capability))
                .sort((a, b) => rank(a) - rank(b) || used(a) - used(b) || a.id.localeCompare(b.id));
            if (!selected) continue;
            this.db.prepare("UPDATE e19_queue SET state='dispatched',executorId=?,runId=? WHERE sequence=? AND state='queued'")
                .run(selected.id, randomUUID(), task.sequence);
            return this.assignment(task.tenantId, task.id);
        }
        return undefined;
    }

    assignment(tenantId: string, taskId: string): DispatchDecision | undefined {
        return this.lookupAssignment(tenantId, taskId, false);
    }

    private lookupAssignment(tenantId: string, taskId: string, historical: boolean): DispatchDecision | undefined {
        // Reconstruct the original dispatch bytes for receipt reads even after release of the reservation.
        const row = this.db.prepare("SELECT id AS taskId,tenantId,capability,executorId,inputSha256,runId,'dispatched' AS state FROM e19_queue WHERE id=? AND tenantId=? AND (state='dispatched' OR (? AND state='completed'))")
            .get(taskId, tenantId, Number(historical));
        return row ? Object.freeze({ ...row, userConfirmationRequired: false }) as unknown as DispatchDecision : undefined;
    }

    complete(tenantId: string, taskId: string, receipt: unknown): boolean {
        const decision = this.assignment(tenantId, taskId);
        if (!decision || this.verifyCompletion?.(decision, receipt) !== true) return false;
        return this.db.prepare("UPDATE e19_queue SET state='completed' WHERE id=? AND tenantId=? AND runId=? AND state='dispatched'")
            .run(taskId, tenantId, decision.runId).changes === 1;
    }

    snapshot(): PoolTask[] {
        return this.db.prepare("SELECT id,tenantId,capability,inputSha256,state,sequence FROM e19_queue ORDER BY sequence").all() as unknown as PoolTask[];
    }
}

const managedCapabilities = new Set(["kicad-erc", "ngspice", "firmware", "esp32", "stm32"]);

const preferredNodes = new Map<string, string[]>([
    ["firmware", ["jdcloud", "us"]], ["esp32", ["jdcloud", "us"]], ["stm32", ["jdcloud", "us"]],
    ["kicad-erc", ["tencent-hermes"]], ["ngspice", ["tencent-hermes"]],
    ["dependency-cache", ["us"]], ["query", ["lima"]],
]);
