// S10-A 最小任务树服务：在会话账本里持久登记 TaskRunTree 的根与子节点，按同一水位分页读取，
// 并对子树取消（关闭准入、递增取消水位）。本切片只维护公共契约 §18.6 的树身份与准入；
// 委派权限、预算与 runtime 认领仍由 S10 在同一棵树上继续扩展。

import { createHash, randomUUID } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    EventCursor, ImmutableReference, JsonValue, SnapshotPageReference, TaskRunNode, TaskRunTree, Uuid,
} from "../../../contracts/src/index.ts";
import { sessionArtifactKind } from "../events.ts";
import type { SessionEventStore } from "../events.ts";

const maxNodesPerTree = 256;
const maxPageItems = 64;

export interface TaskRunRegistration {
    taskId: Uuid;
    runId: Uuid;
    spawnOperationId: Uuid;
    sessionId?: Uuid;
    attemptId?: Uuid;
    runtimeClaimId?: Uuid;
    operationIds?: Uuid[];
    checkpointRefs?: ImmutableReference[];
    permissionScopeRefs?: ImmutableReference[];
    budgetScopeRefs?: ImmutableReference[];
}

export interface TaskRunRootRegistration extends TaskRunRegistration {
    /** 稳定树身份；省略时生成新树。 */
    treeId?: Uuid;
}

export interface TaskRunChildRegistration extends TaskRunRegistration {
    parentRunId: Uuid;
}

/** 账本中的完整树：epoch 是流身份，cursor.sequence 与 revision 同水位。 */
interface StoredTaskRunTree {
    treeId: Uuid;
    epoch: Uuid;
    revision: number;
    rootTaskId: Uuid;
    rootRunId: Uuid;
    rootOperationId: Uuid;
    nodes: TaskRunNode[];
}

function sha256(text: string): string {
    return createHash("sha256").update(text).digest("hex");
}

function uuidOf(value: unknown): Uuid {
    return validateContract("Uuid", value) as Uuid;
}

function uuidList(value: unknown): Uuid[] {
    if (value === undefined) return [];
    if (!Array.isArray(value) || value.length > maxPageItems) throw new ContractError("InvalidContract");
    return value.map(uuidOf);
}

function refList(value: unknown): ImmutableReference[] {
    if (value === undefined) return [];
    if (!Array.isArray(value) || value.length > maxPageItems) throw new ContractError("InvalidContract");
    return value.map(item => validateContract("ImmutableReference", item) as ImmutableReference);
}

function nodeOf(input: TaskRunRegistration, parentRunId: Uuid | null): TaskRunNode {
    return {
        taskId: uuidOf(input.taskId),
        runId: uuidOf(input.runId),
        parentRunId,
        spawnOperationId: uuidOf(input.spawnOperationId),
        ...(input.sessionId === undefined ? {} : { sessionId: uuidOf(input.sessionId) }),
        ...(input.attemptId === undefined ? {} : { attemptId: uuidOf(input.attemptId) }),
        ...(input.runtimeClaimId === undefined ? {} : { runtimeClaimId: uuidOf(input.runtimeClaimId) }),
        childRunIds: [],
        operationIds: uuidList(input.operationIds),
        checkpointRefs: refList(input.checkpointRefs),
        permissionScopeRefs: refList(input.permissionScopeRefs),
        budgetScopeRefs: refList(input.budgetScopeRefs),
        admissionState: "open",
        cancelEpoch: 0,
    };
}

/** 账本写入的 JSON 形态；契约结构无索引签名，边界处一次性断言。 */
function storedValue(tree: StoredTaskRunTree): JsonValue {
    return {
        treeId: tree.treeId,
        epoch: tree.epoch,
        revision: tree.revision,
        rootTaskId: tree.rootTaskId,
        rootRunId: tree.rootRunId,
        rootOperationId: tree.rootOperationId,
        nodes: structuredClone(tree.nodes),
    } as unknown as JsonValue;
}

/** 严格解码：形状、节点契约、父子双向一致与无环缺一即 StateCorrupt。 */
function storedTree(value: JsonValue | undefined): StoredTaskRunTree {
    if (value === null || typeof value !== "object" || Array.isArray(value)) throw new ContractError("StateCorrupt");
    const record = value as Record<string, unknown>;
    const keys = Object.keys(record).sort().join(",");
    if (keys !== "epoch,nodes,revision,rootOperationId,rootRunId,rootTaskId,treeId") throw new ContractError("StateCorrupt");
    try {
        const revision = record.revision;
        if (!Number.isSafeInteger(revision) || (revision as number) < 1) throw new ContractError("StateCorrupt");
        if (!Array.isArray(record.nodes) || record.nodes.length < 1 || record.nodes.length > maxNodesPerTree) {
            throw new ContractError("StateCorrupt");
        }
        const tree: StoredTaskRunTree = {
            treeId: uuidOf(record.treeId),
            epoch: uuidOf(record.epoch),
            revision: revision as number,
            rootTaskId: uuidOf(record.rootTaskId),
            rootRunId: uuidOf(record.rootRunId),
            rootOperationId: uuidOf(record.rootOperationId),
            nodes: record.nodes.map(node => validateContract("TaskRunNode", node) as TaskRunNode),
        };
        verifyTree(tree);
        return tree;
    } catch (error) {
        if (error instanceof ContractError && error.code === "StateCorrupt") throw error;
        throw new ContractError("StateCorrupt");
    }
}

function verifyTree(tree: StoredTaskRunTree): void {
    const root = tree.nodes[0];
    if (root.parentRunId !== null || root.taskId !== tree.rootTaskId || root.runId !== tree.rootRunId ||
        root.spawnOperationId !== tree.rootOperationId) throw new ContractError("StateCorrupt");
    const byRun = new Map<string, TaskRunNode>();
    for (const node of tree.nodes) {
        if (byRun.has(node.runId)) throw new ContractError("StateCorrupt");
        byRun.set(node.runId, node);
    }
    for (const node of tree.nodes) {
        const children = tree.nodes.filter(candidate => candidate.parentRunId === node.runId).map(candidate => candidate.runId);
        if (canonicalize(node.childRunIds) !== canonicalize(children)) throw new ContractError("StateCorrupt");
        for (const childId of node.childRunIds) {
            const child = byRun.get(childId);
            if (child === undefined || child.parentRunId !== node.runId) throw new ContractError("StateCorrupt");
        }
    }
    for (const node of tree.nodes) {
        if (node === root) continue;
        const seen = new Set<string>();
        let cursor: TaskRunNode | undefined = node;
        while (cursor !== undefined && cursor !== root) {
            if (seen.has(cursor.runId)) throw new ContractError("StateCorrupt");
            seen.add(cursor.runId);
            cursor = cursor.parentRunId === null ? undefined : byRun.get(cursor.parentRunId);
        }
        if (cursor === undefined) throw new ContractError("StateCorrupt");
    }
}

/** 新子节点要求整条祖先链仍开放；任一祖先已关闭即 ResourceBusy。 */
function requireOpenChain(tree: StoredTaskRunTree, start: TaskRunNode): void {
    const byRun = new Map(tree.nodes.map(node => [node.runId, node] as const));
    let cursor: TaskRunNode | undefined = start;
    while (cursor !== undefined) {
        if (cursor.admissionState !== "open") throw new ContractError("ResourceBusy");
        cursor = cursor.parentRunId === null ? undefined : byRun.get(cursor.parentRunId);
    }
}

export class TaskRunService {
    readonly #store: SessionEventStore;

    constructor(store: SessionEventStore) {
        if (store === null || typeof store !== "object") throw new ContractError("InvalidContract");
        this.#store = store;
    }

    /** 登记树根；treeId 已存在时以 OperationConflict 拒绝，绝不覆盖既有树。 */
    registerRoot(input: TaskRunRootRegistration): TaskRunTree {
        const treeId = input.treeId === undefined ? randomUUID() : uuidOf(input.treeId);
        const node = nodeOf(input, null);
        const tree: StoredTaskRunTree = {
            treeId, epoch: randomUUID(), revision: 1,
            rootTaskId: node.taskId, rootRunId: node.runId, rootOperationId: node.spawnOperationId,
            nodes: [node],
        };
        const written = this.#store.updateTaskTree(treeId, current => {
            if (current !== undefined) throw new ContractError("OperationConflict");
            return storedValue(tree);
        });
        if (written === undefined) throw new ContractError("StorageWriteFailed");
        return this.#project(storedTree(written));
    }

    /** 在开放父节点下登记子节点；重复 runId/spawnOperationId 以 OperationConflict 拒绝。 */
    registerChild(treeId: Uuid, input: TaskRunChildRegistration): TaskRunTree {
        const id = uuidOf(treeId);
        const parentRunId = uuidOf(input.parentRunId);
        const node = nodeOf(input, parentRunId);
        const written = this.#store.updateTaskTree(id, current => {
            if (current === undefined) throw new ContractError("OperationConflict");
            const tree = storedTree(current);
            const parent = tree.nodes.find(candidate => candidate.runId === parentRunId);
            if (parent === undefined) throw new ContractError("OperationConflict");
            if (tree.nodes.length >= maxNodesPerTree || parent.childRunIds.length >= maxPageItems) {
                throw new ContractError("ResourceBusy");
            }
            if (tree.nodes.some(candidate => candidate.runId === node.runId ||
                candidate.spawnOperationId === node.spawnOperationId)) throw new ContractError("OperationConflict");
            requireOpenChain(tree, parent);
            parent.childRunIds.push(node.runId);
            tree.nodes.push(node);
            tree.revision += 1;
            return storedValue(tree);
        });
        if (written === undefined) throw new ContractError("StorageWriteFailed");
        return this.#project(storedTree(written));
    }

    /** 读取树的一页；整棵树超过一页时冻结后续页并返回 nextPage。 */
    tree(treeId: Uuid, pageSize = maxPageItems): TaskRunTree {
        return this.#project(this.#load(treeId), pageSize);
    }

    /**
     * 取消 runId 及其全部后代：关闭准入并递增每个开放节点的取消水位。
     * 已全部关闭的子树重放取消是幂等的，不推进 revision。
     */
    cancelRun(treeId: Uuid, runId: Uuid): TaskRunTree {
        const id = uuidOf(treeId);
        const run = uuidOf(runId);
        const written = this.#store.updateTaskTree(id, current => {
            if (current === undefined) throw new ContractError("OperationConflict");
            const tree = storedTree(current);
            const target = tree.nodes.find(candidate => candidate.runId === run);
            if (target === undefined) throw new ContractError("OperationConflict");
            const byRun = new Map(tree.nodes.map(node => [node.runId, node] as const));
            const pending: TaskRunNode[] = [target];
            const subtree = new Set<TaskRunNode>();
            while (pending.length > 0) {
                const node = pending.pop()!;
                if (subtree.has(node)) continue;
                subtree.add(node);
                for (const childId of node.childRunIds) {
                    const child = byRun.get(childId);
                    if (child === undefined) throw new ContractError("StateCorrupt");
                    pending.push(child);
                }
            }
            let changed = false;
            for (const node of subtree) {
                if (node.admissionState === "open") {
                    node.admissionState = "closed";
                    node.cancelEpoch += 1;
                    changed = true;
                }
            }
            if (!changed) return undefined;
            tree.revision += 1;
            return storedValue(tree);
        });
        return this.#project(written === undefined ? this.#load(id) : storedTree(written));
    }

    #load(treeId: Uuid): StoredTaskRunTree {
        const value = this.#store.readTaskTree(treeId);
        if (value === undefined) throw new ContractError("OperationConflict");
        return storedTree(value);
    }

    #project(tree: StoredTaskRunTree, pageSize = maxPageItems): TaskRunTree {
        if (!Number.isSafeInteger(pageSize) || pageSize < 1 || pageSize > maxPageItems) {
            throw new RangeError("Invalid task tree page size");
        }
        const cursor: EventCursor = { streamId: tree.treeId, streamEpoch: tree.epoch, sequence: tree.revision };
        const served: TaskRunTree = {
            treeId: tree.treeId,
            rootTaskId: tree.rootTaskId,
            rootRunId: tree.rootRunId,
            rootOperationId: tree.rootOperationId,
            revision: tree.revision,
            cursor,
            nodes: { items: structuredClone(tree.nodes.slice(0, pageSize)) },
        };
        if (tree.nodes.length > pageSize) {
            const chunks: TaskRunNode[][] = [];
            for (let start = pageSize; start < tree.nodes.length; start += pageSize) {
                chunks.push(tree.nodes.slice(start, start + pageSize));
            }
            let nextPage: SnapshotPageReference | undefined;
            for (let index = chunks.length - 1; index >= 0; index--) {
                const payload = canonicalize({
                    kind: sessionArtifactKind, atCursor: cursor, items: chunks[index],
                    ...(nextPage === undefined ? {} : { nextPage }),
                });
                const ref = randomUUID();
                const digest = sha256(payload);
                this.#store.freezeTaskPage(ref, digest, payload);
                nextPage = { ref, digest, atCursor: cursor };
            }
            served.nodes.nextPage = nextPage;
        }
        validateContract("TaskRunTree", served);
        return served;
    }
}
