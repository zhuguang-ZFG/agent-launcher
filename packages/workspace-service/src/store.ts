import { createHash } from "node:crypto";
import { closeSync, lstatSync, openSync, realpathSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { pathToFileURL } from "node:url";
import { canonicalize, ContractError, MAX_FRAME_BYTES, validateContract } from "../../contracts/src/index.ts";
import { parseFrame } from "../../contracts/src/json.ts";
import { freezeOperationRequest } from "./operations/digests.ts";
import { requireOperationCapacity } from "./operations/capacity.ts";
import { checkedTerminalResult, isPartialTerminalWrite, terminalTargetFromKey, terminalWriteOperation } from "./operations/terminal.ts";
import type { OperationRecord, StoreBinding, StoreState } from "./operations/types.ts";

const applicationId = 0x43444f50;
const schemaVersion = 1;
const schema = `CREATE TABLE workspace_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    payload TEXT NOT NULL,
    checksum TEXT NOT NULL
) STRICT`;

export type StoreFaultPoint = "before-write" | "before-commit" | "after-commit";
export interface StoreOptions {
    /** In-process fixture fault injection supplied by the store owner. */
    fault?: (point: StoreFaultPoint) => void;
}

type StoreErrorCode = "StateCorrupt" | "RestoreSchemaUnsupported" | "StorageUnavailable" | "StorageCapacityExceeded" |
    "StorageWriteFailed" | "WriterLeaseStale";

function requireStore(condition: unknown, code: StoreErrorCode = "StateCorrupt"): asserts condition {
    if (!condition) throw new ContractError(code);
}

function object(value: unknown, required: string[], optional: string[] = []): Record<string, unknown> {
    requireStore(value && typeof value === "object" && !Array.isArray(value));
    const entries = value as Record<string, unknown>;
    requireStore(required.every(key => Object.hasOwn(entries, key)) &&
        Object.keys(entries).every(key => required.includes(key) || optional.includes(key)));
    return entries;
}

function identifier(value: unknown): value is string {
    return typeof value === "string" && value.length > 0 && value.length <= 1024 && value.trim() === value;
}

function revision(value: unknown): value is number {
    return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function entries(value: unknown): unknown[] {
    requireStore(Array.isArray(value));
    return value;
}

function identifiers(value: unknown): value is string[] {
    const list = entries(value);
    return list.every(identifier) && new Set(list).size === list.length;
}

function matching(left: unknown, right: unknown): boolean {
    return canonicalize(left) === canonicalize(right);
}

function validateBinding(value: unknown): asserts value is StoreBinding {
    const binding = object(value, ["rootId", "restoreGeneration"], ["userSid"]);
    validateContract("Uuid", binding.rootId);
    validateContract("Uuid", binding.restoreGeneration);
    if (binding.userSid !== undefined &&
        !(typeof binding.userSid === "string" && binding.userSid.length >= 1 && binding.userSid.length <= 256)) {
        throw new ContractError("InvalidContract");
    }
}

function validateOperation(value: unknown): asserts value is OperationRecord {
    const record = object(value, ["request", "scopeId", "actor", "phase", "history", "receipt"],
        ["dispatchDecision", "source", "capability", "terminalClientId"]);
    const request = freezeOperationRequest(record.request);
    requireStore(matching(record.request, request) && identifier(record.scopeId) && identifier(record.actor));
    if (Object.hasOwn(record, "source")) requireStore(identifier(record.source));
    if (Object.hasOwn(record, "capability")) requireStore(identifier(record.capability));
    const receipt = validateContract("OperationReceipt", record.receipt);
    requireStore(receipt.operationId === request.operationId);

    const phases: string[] = [];
    let cancellation = 0;
    let cancelledBeforeDispatch = false;
    let verified = false;
    for (const value of entries(record.history)) {
        const entry = object(value, ["kind", "at"], ["state", "outcome", "actor", "evidence", "terminalResult"]);
        validateContract("UtcTimestamp", entry.at);
        const phase = phases.at(-1);
        if (entry.kind === "cancellation") {
            object(value, ["kind", "at", "state"]);
            if (cancellation === 0 && (phase === "prepared" || phase === "authorized")) cancelledBeforeDispatch = true;
            requireStore(["requested", "acknowledged", "settled"][cancellation] === entry.state &&
                (cancellation !== 0 || phase === "dispatching" || cancelledBeforeDispatch) &&
                (cancellation !== 2 || phase === "result" || verified));
            cancellation++;
        } else if (entry.kind === "verified") {
            object(value, ["kind", "at", "outcome", "actor", "evidence"], ["terminalResult"]);
            const partial = phase === "result" && isPartialTerminalWrite({ phase, request, receipt });
            requireStore((phase === "effect-unknown" || (partial && entry.outcome === "completed")) && !verified && identifier(entry.evidence) && identifier(entry.actor) &&
                (entry.outcome === "unexecuted" || entry.outcome === "completed"));
            if (Object.hasOwn(entry, "terminalResult")) {
                requireStore(phase === "effect-unknown" && entry.outcome === "completed" &&
                    request.intent.name === terminalWriteOperation && Object.hasOwn(record, "terminalClientId"));
                validateContract("Sha256", entry.evidence);
                const { byteLength } = object(request.intent.parameters, ["writerLeaseId", "byteLength"]);
                requireStore(typeof byteLength === "number");
                const proof = checkedTerminalResult(entry.terminalResult, byteLength);
                requireStore(proof.writeResult === "written" || proof.writeResult === "rejected");
                const earlier = checkedTerminalResult(receipt.result, byteLength);
                requireStore(proof.writeResult !== "rejected" || !earlier.writtenBytes);
            }
            verified = true;
        } else {
            object(value, ["kind", "at"]);
            requireStore(typeof entry.kind === "string" && ["prepared", "authorized", "dispatching", "result", "effect-unknown"].includes(entry.kind));
            phases.push(entry.kind);
        }
    }
    requireStore(phases.at(-1) === record.phase);
    if (Object.hasOwn(record, "terminalClientId")) {
        requireStore(request.intent.name === terminalWriteOperation && phases[2] === "dispatching");
        validateContract("Uuid", record.terminalClientId);
    }
    const phasePath = phases.join("/");
    if (cancelledBeforeDispatch) {
        requireStore((phasePath === "prepared/result" || phasePath === "prepared/authorized/result") && cancellation === 1 &&
            receipt.state === "cancelled" && !Object.hasOwn(record, "dispatchDecision"));
        return;
    }
    switch (phasePath) {
        case "prepared":
        case "prepared/authorized":
            requireStore(receipt.state === "accepted" && !Object.hasOwn(record, "dispatchDecision"));
            break;
        case "prepared/authorized/result":
            requireStore(receipt.state === "failed");
            break;
        case "prepared/authorized/dispatching":
            requireStore(receipt.state === "running");
            break;
        case "prepared/authorized/dispatching/result":
            requireStore(["succeeded", "failed", "cancelled"].includes(receipt.state));
            break;
        case "prepared/authorized/dispatching/effect-unknown":
            requireStore(receipt.state === "interrupted");
            break;
        default:
            throw new ContractError("StateCorrupt");
    }
    if (request.intent.name === terminalWriteOperation && phases[2] === "dispatching") {
        const { resourceKeys, contentDigest, preconditions } = request.intent;
        const parameters = object(request.intent.parameters, ["writerLeaseId", "byteLength"]);
        validateContract("Uuid", parameters.writerLeaseId);
        validateContract("Sha256", contentDigest);
        requireStore(resourceKeys.length === 1 && resourceKeys[0].startsWith("terminal:") && revision(preconditions.writerLeaseEpoch) &&
            revision(preconditions.inputSequence) && preconditions.inputSequence > 0 && revision(parameters.byteLength) &&
            parameters.byteLength > 0 && parameters.byteLength <= 256 * 1024);
        if (record.phase !== "dispatching") {
            const result = checkedTerminalResult(receipt.result, parameters.byteLength);
            requireStore(receipt.state === (result.writeResult === "written" ? "succeeded" :
                result.writeResult === "unknown" ? "interrupted" : "failed"));
        }
    }
    if (phases.length >= 3) {
        const decision = object(record.dispatchDecision, ["operationId", "requestDigest", "currentPolicyEpochs", "allow", "reason", "checkedAt"],
            ["principalIdentity", "bindingRevision", "usedSecretVersion"]);
        requireStore(decision.operationId === request.operationId && decision.requestDigest === request.requestDigest &&
            decision.allow === (phases[2] === "dispatching") && identifier(decision.reason));
        validateContract("UtcTimestamp", decision.checkedAt);
        requireStore(decision.currentPolicyEpochs && typeof decision.currentPolicyEpochs === "object" && !Array.isArray(decision.currentPolicyEpochs));
        requireStore(Object.entries(decision.currentPolicyEpochs).every(([key, value]) => identifier(key) && revision(value)));
        if (Object.hasOwn(decision, "principalIdentity")) requireStore(identifier(decision.principalIdentity));
        if (Object.hasOwn(decision, "bindingRevision")) requireStore(revision(decision.bindingRevision));
        if (Object.hasOwn(decision, "usedSecretVersion")) requireStore(revision(decision.usedSecretVersion));
    }
}

function validateState(value: unknown, binding: StoreBinding): asserts value is StoreState {
    const state = object(value, ["schemaVersion", "binding", "operations", "approvals", "policies", "credentials", "holds"],
        ["deployment", "sourceManifests"]);
    if (Object.hasOwn(state, "deployment")) validateContract("DeploymentConfig", state.deployment);
    if (Object.hasOwn(state, "sourceManifests")) {
        const refs = state.sourceManifests;
        requireStore(refs && typeof refs === "object" && !Array.isArray(refs));
        for (const [key, value] of Object.entries(refs)) {
            validateContract("Sha256", key);
            const ref = validateContract("ImmutableReference", value);
            requireStore(revision(Number(ref.version)) && String(Number(ref.version)) === ref.version);
        }
    }
    if (typeof state.schemaVersion === "number" && state.schemaVersion > schemaVersion) throw new ContractError("RestoreSchemaUnsupported");
    requireStore(state.schemaVersion === schemaVersion);
    validateBinding(state.binding);
    requireStore(state.binding.rootId === binding.rootId && state.binding.restoreGeneration === binding.restoreGeneration);
    if (state.binding.userSid !== undefined) requireStore(state.binding.userSid === binding.userSid);

    const operations = new Map<string, OperationRecord>();
    for (const operation of entries(state.operations)) {
        validateOperation(operation);
        if (operation.terminalClientId !== undefined) {
            const target = terminalTargetFromKey(operation.request.intent.resourceKeys[0]);
            requireStore(target.rootId === binding.rootId && target.restoreGeneration === binding.restoreGeneration);
        }
        const id = operation.request.operationId;
        requireStore(!operations.has(id));
        operations.set(id, operation);
    }

    const policies = new Set<string>();
    for (const value of entries(state.policies)) {
        const policy = object(value, ["scopeId", "epoch", "grantVersion", "principals", "allowedCapabilities", "allowedResourceKeys",
            "revokedSources", "revokedCapabilities", "canRead", "canDispatch"]);
        requireStore(identifier(policy.scopeId) && !policies.has(policy.scopeId) && revision(policy.epoch) && revision(policy.grantVersion) &&
            identifiers(policy.principals) && identifiers(policy.allowedCapabilities) && identifiers(policy.allowedResourceKeys) &&
            identifiers(policy.revokedSources) && identifiers(policy.revokedCapabilities) &&
            typeof policy.canRead === "boolean" && typeof policy.canDispatch === "boolean");
        policies.add(policy.scopeId);
    }

    const credentials = new Set<string>();
    for (const value of entries(state.credentials)) {
        const credential = object(value, ["id", "provider", "principalIdentity", "bindingRevision", "scope", "storeKind", "secretVersion", "valid"]);
        requireStore(identifier(credential.id) && !credentials.has(credential.id) && identifier(credential.provider) &&
            identifier(credential.principalIdentity) && revision(credential.bindingRevision) && identifiers(credential.scope) &&
            identifier(credential.storeKind) && revision(credential.secretVersion) && typeof credential.valid === "boolean");
        credentials.add(credential.id);
    }

    const consumed = new Set<string>();
    const approvalIds = new Set<string>();
    for (const value of entries(state.approvals)) {
        const approval = object(value, ["approvalId", "operationId", "intentDigest", "resourceKeys", "permissionSnapshot", "expiresAtUtc", "actor", "state"]);
        const approvalId = validateContract("Uuid", approval.approvalId);
        const operationId = validateContract("Uuid", approval.operationId);
        validateContract("Sha256", approval.intentDigest);
        validateContract("UtcTimestamp", approval.expiresAtUtc);
        requireStore(!approvalIds.has(approvalId) && identifiers(approval.resourceKeys) && identifier(approval.actor) &&
            typeof approval.state === "string" && ["pending", "approved", "consumed", "cancelled", "expired", "rejected", "revoked"].includes(approval.state));
        const snapshot = object(approval.permissionSnapshot, ["scopeId", "epoch"]);
        requireStore(identifier(snapshot.scopeId) && revision(snapshot.epoch));
        approvalIds.add(approvalId);
        if (approval.state === "consumed") {
            const operation = operations.get(operationId);
            requireStore(operation?.dispatchDecision?.allow && operation.request.authorizationBinding.kind === "approval" &&
                operation.request.authorizationBinding.approvalId === approvalId && operation.request.intentDigest === approval.intentDigest &&
                operation.scopeId === snapshot.scopeId && matching([...approval.resourceKeys].sort(), operation.request.intent.resourceKeys));
            consumed.add(approvalId);
        }
    }

    const expectedHolds = new Map<string, string>();
    for (const operation of operations.values()) {
        const { operationId, authorizationBinding, intent: { resourceKeys } } = operation.request;
        if (operation.dispatchDecision?.allow && authorizationBinding.kind === "approval") {
            requireStore(consumed.has(authorizationBinding.approvalId));
        }
        if (operation.phase !== "dispatching" && (operation.phase !== "effect-unknown" ||
            operation.history.some(entry => entry.kind === "verified"))) continue;
        for (const key of resourceKeys) {
            requireStore(!expectedHolds.has(key));
            expectedHolds.set(key, operationId);
        }
    }
    for (const value of entries(state.holds)) {
        const hold = object(value, ["resourceKey", "operationId"]);
        requireStore(identifier(hold.resourceKey) && typeof hold.operationId === "string" &&
            expectedHolds.get(hold.resourceKey) === hold.operationId);
        expectedHolds.delete(hold.resourceKey);
    }
    requireStore(expectedHolds.size === 0);
}

function validateHistory(previous: StoreState, candidate: StoreState): void {
    for (const [key, prior] of Object.entries(previous.sourceManifests ?? {})) {
        const next = candidate.sourceManifests?.[key];
        requireStore(next && (matching(prior, next) || Number(next.version) > Number(prior.version)));
    }
    for (let index = 0; index < previous.operations.length; index++) {
        const original = previous.operations[index];
        const next = candidate.operations[index];
        requireStore(next && matching(next.request, original.request) && next.actor === original.actor && next.scopeId === original.scopeId &&
            next.source === original.source && next.capability === original.capability && next.terminalClientId === original.terminalClientId &&
            matching(next.history.slice(0, original.history.length), original.history));
        if (original.dispatchDecision) requireStore(next.dispatchDecision && matching(next.dispatchDecision, original.dispatchDecision));
        if (next.phase === original.phase) requireStore(matching(next.receipt, original.receipt));
        // Historical projections may contain the earlier bounded evidence label.
        // New proofs follow the dispatcher's SHA256 contract and reserved budget.
        for (const entry of next.history.slice(original.history.length)) {
            if (entry.kind === "verified") validateContract("Sha256", entry.evidence);
        }
    }
    for (const approval of previous.approvals.filter(approval => approval.state === "consumed")) {
        requireStore(candidate.approvals.some(next => next.approvalId === approval.approvalId && matching(next, approval)));
    }
}

function projection(payload: string, binding: StoreBinding): StoreState {
    try {
        const parsed = parseFrame(payload);
        requireStore(canonicalize(parsed) === payload);
        validateState(parsed, binding);
        return parsed;
    } catch (error) {
        if (error instanceof ContractError && error.code === "RestoreSchemaUnsupported") throw error;
        throw new ContractError("StateCorrupt");
    }
}

function digest(payload: string): string {
    return createHash("sha256").update(payload).digest("hex");
}

function fileIdentity(path: string): { dev: bigint; ino: bigint } {
    const stat = lstatSync(path, { bigint: true });
    requireStore(stat.isFile() && stat.nlink === 1n && stat.ino !== 0n, "StorageUnavailable");
    return { dev: stat.dev, ino: stat.ino };
}

function sqlError(error: unknown, fallback: StoreErrorCode): ContractError {
    if (error instanceof ContractError) return error;
    const errcode = typeof error === "object" && error && "errcode" in error ? error.errcode : undefined;
    if (typeof errcode === "number") {
        switch (errcode & 0xff) {
            case 5: case 6: return new ContractError("WriterLeaseStale");
            case 11: case 26: return new ContractError("StateCorrupt");
            case 3: case 8: case 14: return new ContractError("StorageUnavailable");
        }
    }
    return new ContractError(fallback);
}

export class WorkspaceStore {
    #active = false;
    #closed = false;
    readonly #db: DatabaseSync;
    readonly #path: string;
    readonly #identity: ReturnType<typeof fileIdentity>;
    readonly #binding: StoreBinding;
    readonly #fault?: StoreOptions["fault"];

    get isClosed(): boolean { return this.#closed; }

    /** The database file this writer actually opened; owner-scope checks cannot be answered by a lexical path alone. */
    get path(): string { return this.#path; }

    private constructor(db: DatabaseSync, path: string, identity: ReturnType<typeof fileIdentity>, binding: StoreBinding, options: StoreOptions) {
        this.#db = db;
        this.#path = path;
        this.#identity = identity;
        this.#binding = binding;
        this.#fault = options.fault;
    }

    static create(path: string, binding: StoreBinding, options: StoreOptions = {}): WorkspaceStore {
        return this.#start(path, binding, options, true);
    }

    static open(path: string, binding: StoreBinding, options: StoreOptions = {}): WorkspaceStore {
        return this.#start(path, binding, options, false);
    }

    static #start(path: string, binding: StoreBinding, options: StoreOptions, create: boolean): WorkspaceStore {
        let database: DatabaseSync | undefined;
        validateBinding(binding);
        binding = structuredClone(binding);
        try {
            const absolute = resolve(path);
            const file = join(realpathSync.native(dirname(absolute)), basename(absolute));
            if (create) closeSync(openSync(file, "wx", 0o600));
            const identity = fileIdentity(file);
            // SQLite's URI mode=rw never creates a second database during open or a path race.
            const databaseOptions = { timeout: 0, defensive: true };
            database = new DatabaseSync(pathToFileURL(file).href + "?mode=rw", databaseOptions);
            database.exec("PRAGMA trusted_schema = OFF; PRAGMA locking_mode = EXCLUSIVE; PRAGMA synchronous = EXTRA; BEGIN EXCLUSIVE");
            const store = new this(database, file, identity, binding, options);
            store.#checkIdentity();
            requireStore(database.prepare("PRAGMA journal_mode").get()?.journal_mode === "delete");
            requireStore(database.prepare("PRAGMA locking_mode").get()?.locking_mode === "exclusive" &&
                database.prepare("PRAGMA synchronous").get()?.synchronous === 3, "StorageUnavailable");
            if (create) {
                database.exec(`${schema}; PRAGMA application_id = ${applicationId}; PRAGMA user_version = ${schemaVersion}`);
                const payload = canonicalize({ schemaVersion, binding, operations: [], approvals: [], policies: [], credentials: [], holds: [] });
                database.prepare("INSERT INTO workspace_state VALUES (1, ?, ?)").run(payload, digest(payload));
            }
            requireStore(database.prepare("PRAGMA application_id").get()?.application_id === applicationId);
            const version = database.prepare("PRAGMA user_version").get()?.user_version;
            if (typeof version === "number" && version > schemaVersion) throw new ContractError("RestoreSchemaUnsupported");
            requireStore(version === schemaVersion);
            const definitions = database.prepare("SELECT type, name, sql FROM sqlite_schema LIMIT 2").all();
            requireStore(definitions.length === 1 && definitions[0].type === "table" && definitions[0].name === "workspace_state" &&
                definitions[0].sql === schema);
            store.#payload();
            store.#checkIdentity();
            database.exec("COMMIT");
            return store;
        } catch (error) {
            database?.close();
            throw sqlError(error, "StorageUnavailable");
        }
    }

    #checkIdentity(): void {
        try {
            const current = fileIdentity(this.#path);
            requireStore(current.dev === this.#identity.dev && current.ino === this.#identity.ino, "WriterLeaseStale");
        } catch {
            throw new ContractError("WriterLeaseStale");
        }
    }

    #payload(): { text: string; state: StoreState } {
        const rows = this.#db.prepare(`SELECT id, CASE WHEN length(CAST(payload AS BLOB)) <= ${MAX_FRAME_BYTES}
            THEN payload END AS payload, CASE WHEN length(checksum) = 64 THEN checksum END AS checksum FROM workspace_state LIMIT 2`).all();
        const row = rows[0];
        requireStore(rows.length === 1 && row.id === 1 && typeof row.payload === "string" && typeof row.checksum === "string" &&
            digest(row.payload) === row.checksum);
        return { text: row.payload, state: projection(row.payload, this.#binding) };
    }

    read(): StoreState {
        requireStore(!this.#closed, "StorageUnavailable");
        if (this.#active) throw new TypeError("Read the current transaction draft.");
        this.#checkIdentity();
        try { return structuredClone(this.#payload().state); } catch (error) { throw sqlError(error, "StateCorrupt"); }
    }

    transaction<T>(mutate: (draft: StoreState) => T): T {
        requireStore(!this.#closed, "StorageUnavailable");
        if (this.#active) throw new TypeError("Store transactions cannot nest.");
        this.#checkIdentity();
        this.#active = true;
        let stage: "read" | "mutate" | "write" | "commit" = "read";
        try {
            this.#db.exec("BEGIN EXCLUSIVE");
            const previous = this.#payload();
            const draft = structuredClone(previous.state);
            stage = "mutate";
            const result = mutate(draft);
            if (result && (typeof result === "object" || typeof result === "function") && "then" in result) {
                if (result instanceof Promise) void result.catch(() => undefined);
                throw new TypeError("Store transactions must finish synchronously.");
            }
            const detached = structuredClone(result);
            stage = "write";
            let next: string;
            try { next = canonicalize(draft); } catch { throw new ContractError("StateCorrupt"); }
            requireStore(Buffer.byteLength(next, "utf8") <= MAX_FRAME_BYTES, "StorageCapacityExceeded");
            if (next !== previous.text) {
                const candidate = projection(next, this.#binding);
                validateHistory(previous.state, candidate);
                requireOperationCapacity(candidate, Buffer.byteLength(next, "utf8"));
                this.#fault?.("before-write");
                this.#checkIdentity();
                this.#db.prepare("UPDATE workspace_state SET payload = ?, checksum = ? WHERE id = 1").run(next, digest(next));
                this.#fault?.("before-commit");
            }
            this.#checkIdentity();
            stage = "commit";
            this.#db.exec("COMMIT");
            if (next !== previous.text) this.#fault?.("after-commit");
            this.#checkIdentity();
            return detached;
        } catch (error) {
            let uncertain = stage === "commit";
            try {
                if (this.#db.isTransaction) this.#db.exec("ROLLBACK");
            } catch {
                uncertain = true;
            }
            // A mutation may reject a stale terminal writer without losing the database writer.
            const lostStoreWriter = stage !== "mutate" && error instanceof ContractError && error.code === "WriterLeaseStale";
            if (uncertain || lostStoreWriter) {
                this.#db.close();
                this.#closed = true;
            }
            if (stage === "mutate" && !uncertain) throw error;
            // A capacity-labelled failure after COMMIT is not a safe refusal:
            // callers must reopen/query rather than attempt another settlement.
            if (uncertain && !lostStoreWriter) {
                throw new ContractError("StorageWriteFailed");
            }
            throw sqlError(error, stage === "read" ? "StateCorrupt" : "StorageWriteFailed");
        } finally {
            this.#active = false;
        }
    }

    close(): void {
        if (this.#active) throw new TypeError("Store transactions must finish before closing.");
        if (this.#closed) return;
        this.#db.close();
        this.#closed = true;
    }
}
