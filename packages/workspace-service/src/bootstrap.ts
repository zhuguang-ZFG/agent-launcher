import { createHash } from "node:crypto";
import { existsSync, mkdirSync, read, realpathSync, statSync, writeSync } from "node:fs";
import { promisify } from "node:util";
import { isAbsolute, join, relative } from "node:path";
import { ContractError, canonicalize, validateContract } from "../../contracts/src/index.ts";
import type { JsonValue } from "../../contracts/src/index.ts";
import { parseFrame } from "../../contracts/src/json.ts";
import { bindWorkspaceOwner } from "./lifecycle/owner.ts";
import { bindTerminal } from "./lifecycle/terminal.ts";
import type { BoundTerminal } from "./lifecycle/terminal.ts";
import { bindRootControl, type BoundRootControl, type RootDrainIntent } from "./lifecycle/root-drain.ts";
import type { DeploymentConfig, EgressPolicy, Sha256, StopRootAndExitRequest, SessionAttachRequest, SessionPromptRequest, SessionSnapshotRequest, SessionStateRequest, Uuid } from "../../contracts/src/index.ts";
import type { SessionAttributes } from "./events.ts";
import { SessionService, type PromptRuntime } from "./sessions.ts";
import type { WorkbenchWorkspace } from "../../agent-runtime/src/workbench-workspace.ts";
import { RootAdmissionGate } from "./lifecycle/shutdown.ts";
import { workspaceRootOperationLedger } from "./lifecycle/operation-ledger.ts";
import { capturePathIdentity } from "./backup/manifest.ts";
import { BudgetLedger } from "./budgets/ledger.ts";
import { EgressPolicyEngine } from "./policies/egress.ts";
import type { ModelEgressGate } from "../../agent-runtime/src/model-egress.ts";
import type { ModelBudgetGate } from "../../agent-runtime/src/model-budget.ts";
import type * as AgentRuntimeMain from "../../agent-runtime/src/main.ts";
import type { createWorkbenchResourceLoader } from "../../agent-runtime/src/resources.ts";
import { ContentStore } from "./content/store.ts";
import { FsVolumeProbe } from "./storage/capacity.ts";
import type { WorkbenchBackupOptions } from "../../agent-runtime/src/workbench-backup.ts";
import { ExecutorControlHost, type ExecutorConnectionSpec } from "./executors/control.ts";
import { ExecutorClientError, LocalExecutorTransport, SshExecutorTransport } from "./executors/client.ts";

const readAsync = promisify(read);

async function readExactly(bytes: Buffer, allowEof = false): Promise<boolean> {
    for (let offset = 0; offset < bytes.length;) {
        const { bytesRead: count } = await readAsync(0, bytes, offset, bytes.length - offset, null);
        if (count === 0) {
            if (allowEof && offset === 0) return false;
            throw new ContractError("HostAuthorityUnavailable");
        }
        offset += count;
    }
    return true;
}

/**
 * The fixed Pi transcript directory must resolve physically inside the data
 * root; a junction at <dataRoot>/sessions would otherwise redirect Pi writes
 * outside the root whenever backup binding is absent.
 */
function sessionsDirectoryInsideRoot(rootPath: string, sessionsDirectory: string): boolean {
    const root = capturePathIdentity(rootPath);
    if (root === undefined) return false;
    let physical: string;
    try {
        physical = realpathSync.native(sessionsDirectory);
    } catch {
        return false;
    }
    const rel = relative(root.canonicalPath, physical);
    return rel !== "" && !rel.startsWith("..") && !isAbsolute(rel);
}

/** A deployment project root is usable only when it resolves to a real directory. */
function isPhysicalDirectory(path: string): boolean {
    try {
        return statSync(realpathSync.native(path)).isDirectory();
    } catch {
        return false;
    }
}

/**
 * Compare canonical paths: a junctioned project root could otherwise alias into
 * the fixed transcript store after passing the lexical configure check.
 */
function physicallyDisjoint(left: string, right: string): boolean {
    let leftPhysical: string;
    let rightPhysical: string;
    try {
        leftPhysical = realpathSync.native(left);
        rightPhysical = realpathSync.native(right);
    } catch {
        return false;
    }
    const encloses = (rel: string) => rel === "" || (!rel.startsWith("..") && !isAbsolute(rel));
    return !encloses(relative(leftPhysical, rightPhysical)) && !encloses(relative(rightPhysical, leftPhysical));
}

/** Deterministic UUID-shaped identity for a text key (SHA-256 layout, version nibble 5). */
function uuidFromText(text: string): Uuid {
    const digest = createHash("sha256").update(text, "utf8").digest("hex");
    const variant = ((Number.parseInt(digest[16], 16) & 0x3) | 0x8).toString(16);
    return `${digest.slice(0, 8)}-${digest.slice(8, 12)}-5${digest.slice(13, 16)}-${variant}${digest.slice(17, 20)}-${digest.slice(20, 32)}` as Uuid;
}

async function readFrame(limit: number, allowEof = false): Promise<JsonValue | undefined> {
    const header = Buffer.alloc(4);
    if (!await readExactly(header, allowEof)) return undefined;
    const length = header.readUInt32LE();
    if (length === 0 || length > limit) throw new ContractError("FrameTooLarge");
    const bytes = Buffer.allocUnsafe(length);
    await readExactly(bytes);
    return parseFrame(bytes);
}

function respond(value: unknown): void {
    const header = Buffer.alloc(4);
    const bytes = Buffer.from(canonicalize(value));
    if (bytes.length > 1024 * 1024) throw new ContractError("FrameTooLarge");
    header.writeUInt32LE(bytes.length);
    for (const part of [header, bytes]) {
        for (let offset = 0; offset < part.length;) {
            const written = writeSync(1, part, offset, part.length - offset);
            if (written === 0) throw new ContractError("HostAuthorityUnavailable");
            offset += written;
        }
    }
}

try {
    const { binding, nonce, claimId, store, sessions, rootPath } = bindWorkspaceOwner(await readFrame(65_536));
    const ledger = workspaceRootOperationLedger(store);
    const gate = new RootAdmissionGate();
    const reservedIds = new Set<string>();
    let terminal: BoundTerminal | undefined;
    let root: BoundRootControl | undefined;
    let workspace: WorkbenchWorkspace | undefined;
    let sessionService: SessionService | undefined;
    const executorControl = new ExecutorControlHost({
        createTransport(connection: ExecutorConnectionSpec) {
            return connection.kind === "ssh"
                ? new SshExecutorTransport(connection)
                : new LocalExecutorTransport(connection);
        },
    });
    // Attach never starts a turn; a later runtime attachment replaces this fail-closed stub.
    const attachOnlyRuntime: PromptRuntime = {
        async start() { throw new ContractError("HostAuthorityUnavailable"); },
        async cancel() { throw new ContractError("HostAuthorityUnavailable"); },
    };
    // F10 stop-time backup binding: permission is derived from the unique
    // persisted PermissionScope naming this root's userSid as principal (epoch
    // and revokedSources come from that scope; the digest binds its canonical
    // form). The product version arrives on the authenticated root binding.
    // Any missing/ambiguous input leaves backup unbound: root stop must never
    // fail because backup cannot bind.
    const deriveStopBackup = (): { backup: WorkbenchBackupOptions; contentStore: ContentStore } | undefined => {
        if (!binding.productVersion) return undefined;
        const scopes = store.read().policies.filter(scope => scope.principals.includes(binding.userSid));
        if (scopes.length !== 1) return undefined;
        const scope = scopes[0]!;
        if (!existsSync(join(rootPath, "sessions"))) return undefined;
        const identity = capturePathIdentity(rootPath);
        if (!identity) return undefined;
        const contentDirectory = join(rootPath, "content");
        const contentStore = existsSync(join(contentDirectory, "blobs"))
            ? ContentStore.open(contentDirectory)
            : ContentStore.create(contentDirectory);
        const stateDirectory = join(rootPath, "backups", "state");
        mkdirSync(stateDirectory, { recursive: true });
        return {
            backup: {
                sourceRootIdentity: { schemaVersion: 1, rootId: binding.rootId, ...identity },
                stateDirectory,
                permission: {
                    permissionEpoch: scope.epoch,
                    policyDigest: createHash("sha256").update(canonicalize(scope)).digest("hex") as Sha256,
                    revokedSources: [...scope.revokedSources],
                },
                productVersion: binding.productVersion,
                runtimeVersion: process.version,
                workspaceStore: store,
                contentStore,
                probe: new FsVolumeProbe(),
            },
            contentStore,
        };
    };
    const constructStopWorkspace = async () => {
        const boundRoot = root;
        if (!boundRoot) throw new ContractError("HostAuthorityUnavailable");
        // Lazy import breaks the agent-runtime -> workspace-service cycle; a
        // static import cannot work here (see the root.stop comment below).
        const load = () => import("../../agent-runtime/src/workbench-workspace.ts");
        let derived: ReturnType<typeof deriveStopBackup>;
        try { derived = deriveStopBackup(); } catch { derived = undefined; }
        if (derived === undefined) {
            const { WorkbenchWorkspace } = await load();
            return new WorkbenchWorkspace({ store: sessions, control: boundRoot, ledger, gate, ownsStore: false });
        }
        try {
            const { WorkbenchWorkspace } = await load();
            return new WorkbenchWorkspace({
                store: sessions, control: boundRoot, ledger, gate, ownsStore: false, backup: derived.backup,
            });
        } catch {
            derived.contentStore.close();
            const { WorkbenchWorkspace } = await load();
            return new WorkbenchWorkspace({ store: sessions, control: boundRoot, ledger, gate, ownsStore: false });
        }
    };
    let productLedger: BudgetLedger | undefined;
    let productParts: {
        agent: {
            createProductModelRuntime: typeof AgentRuntimeMain.createProductModelRuntime;
            createHostCredentialStore: typeof AgentRuntimeMain.createHostCredentialStore;
            createWorkbenchSession: typeof AgentRuntimeMain.createWorkbenchSession;
            createModelEgressGate: typeof AgentRuntimeMain.createModelEgressGate;
            createModelBudgetGate: typeof AgentRuntimeMain.createModelBudgetGate;
            WorkbenchWorkspace: typeof AgentRuntimeMain.WorkbenchWorkspace;
        };
        deployment: DeploymentConfig;
        /** Resolved deployment project root: Pi runs here, transcripts do not. */
        projectRoot: string;
        /** Fixed <dataRoot>/sessions transcript directory shared with backup. */
        sessionsDirectory: string;
        modelRuntime: unknown;
        model: unknown;
        egress: ModelEgressGate;
        budget: ModelBudgetGate;
        loader: ReturnType<typeof createWorkbenchResourceLoader>;
        backupDirectory: string | undefined;
    } | undefined;
    // Product prompt-path assembly: available only when a persisted deployment
    // names a model whose provider matches a configured egress destination and
    // exactly one PermissionScope names this root's userSid. Any missing input
    // or assembly failure leaves the fail-closed stub attach path. Lazy
    // imports break the agent-runtime -> workspace-service cycle (see above).
    const ensureProductWorkspace = async () => {
        const deployment = store.read().deployment;
        const model = deployment?.model;
        // Half-specified credential bindings fail closed even when a runtime is
        // already assembled: never serve prompts from a stale ambient runtime.
        if ((model?.credentialRef === undefined) !== (model?.credentialBindingRevision === undefined)) return undefined;
        if (productParts !== undefined) return productParts;
        // The agent needs a real project root; transcripts stay in the fixed
        // <dataRoot>/sessions directory, so the two must never overlap. An
        // unusable root must fail before productParts is cached, or the frozen
        // deployment could never be corrected.
        if (!deployment || !model || !isAbsolute(deployment.projectRoot) ||
            !isPhysicalDirectory(deployment.projectRoot)) return undefined;
        const scopes = store.read().policies.filter(scope => scope.principals.includes(binding.userSid));
        if (scopes.length !== 1) return undefined;
        const scope = scopes[0]!;
        // A dispatch-denied scope must never assemble a model egress gate.
        if (!scope.canDispatch) return undefined;
        // The approved destination must be the model's actual endpoint: the
        // endpoint identity is bound to the configured baseUrl exactly.
        const destination = deployment.egressDestinations.find(
            d => d.providerId === model.providerId && d.endpointIdentity === model.baseUrl);
        if (!destination) return undefined;
        const boundRoot = root;
        if (!boundRoot) return undefined;
        // The expected store is expressed on the canonical root so the last-moment
        // identity check in the Pi adapter compares like with like.
        const rootIdentity = capturePathIdentity(rootPath);
        if (rootIdentity === undefined) return undefined;
        const sessionsDirectory = join(rootIdentity.canonicalPath, "sessions");
        try { mkdirSync(sessionsDirectory, { recursive: true }); } catch { return undefined; }
        if (!sessionsDirectoryInsideRoot(rootPath, sessionsDirectory) ||
            !physicallyDisjoint(deployment.projectRoot, sessionsDirectory)) return undefined;
        let derived: ReturnType<typeof deriveStopBackup> = undefined;
        try {
            const agent = await import("../../agent-runtime/src/main.ts");
            const resources = await import("../../agent-runtime/src/resources.ts");
            const credentials = model.credentialRef !== undefined && model.credentialBindingRevision !== undefined
                ? agent.createHostCredentialStore({
                    providerId: model.providerId,
                    credentialId: model.credentialRef,
                    resolve: (credentialId) => boundRoot.resolveCredential(
                        credentialId as typeof model.credentialRef,
                        model.providerId, model.credentialBindingRevision!),
                })
                : undefined;
            const { modelRuntime, model: resolvedModel } = await agent.createProductModelRuntime(deployment.agentDir, model, credentials);
            const policy: EgressPolicy = {
                id: uuidFromText(scope.scopeId),
                revision: scope.grantVersion,
                projectId: binding.rootId,
                mode: "allowed-destinations",
                destinations: deployment.egressDestinations.map(d => ({
                    providerId: d.providerId, endpointIdentity: d.endpointIdentity, purposes: ["chat"],
                })),
                allowedSourceScopes: [scope.scopeId],
                permissionEpoch: scope.epoch,
            };
            const engine = new EgressPolicyEngine(policy, [], deployment.egressDestinations);
            const egress = agent.createModelEgressGate({ engine, destination, sourceScopes: [scope.scopeId] });
            productLedger = new BudgetLedger({
                directory: join(rootPath, "budgets"),
                limitTokens: deployment.budgetLimitTokens,
                pricingVersion: deployment.pricingVersion,
            });
            const budget = agent.createModelBudgetGate({ ledger: productLedger });
            derived = deriveStopBackup();
            const constructed = new agent.WorkbenchWorkspace({
                store: sessions, control: boundRoot, ledger, gate, ownsStore: false,
                ...(derived !== undefined ? { backup: derived.backup } : {}),
            });
            workspace ??= constructed;
            productParts = {
                agent,
                deployment,
                projectRoot: deployment.projectRoot,
                sessionsDirectory,
                modelRuntime,
                model: resolvedModel,
                egress,
                budget,
                loader: resources.createWorkbenchResourceLoader({ systemPromptSections: [] }),
                backupDirectory: derived !== undefined ? sessionsDirectory : undefined,
            };
            return productParts;
        } catch {
            derived?.contentStore.close();
            productLedger?.close();
            productLedger = undefined;
            return undefined;
        }
    };
    try {
        respond({ protocolVersion: 1, nonce, owner: binding, claimId, pid: process.pid });
        const dispatch = async (request: JsonValue, controlId?: string) => {
            let result;
            try {
                const name = request && typeof request === "object" && !Array.isArray(request) ? request.name : undefined;
                if (typeof name === "string" && (name.startsWith("root.") || name.startsWith("executor."))) {
                    const limit = name.startsWith("executor.") ? 262_144 : 65_536;
                    if (Buffer.byteLength(canonicalize(request)) > limit) throw new ContractError("FrameTooLarge");
                }
                if (name === "root.attach") {
                    if (root) throw new ContractError("OperationConflict");
                    root = bindRootControl(request, binding, claimId);
                    result = { result: null };
                } else if (name === undefined) {
                    if (terminal) throw new ContractError("OperationConflict");
                    terminal = bindTerminal(request, binding, store, gate, id => reservedIds.has(id));
                    result = { result: null };
                } else if (name === "session.attach") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const attachRequest = validateContract("SessionAttachRequest",
                        (request as Record<string, unknown>).request) as SessionAttachRequest;
                    const attributes: SessionAttributes = {};
                    if (attachRequest.projectId !== undefined) attributes.projectId = attachRequest.projectId;
                    if (attachRequest.targetId !== undefined) attributes.targetId = attachRequest.targetId;
                    sessionService ??= new SessionService(sessions, attachOnlyRuntime, gate);
                    const product = await ensureProductWorkspace();
                    if (product !== undefined && workspace !== undefined) {
                        const created = !sessions.hasSession(attachRequest.sessionId);
                        if (created && attachRequest.create !== true)
                            throw new ContractError("InvalidInput", "session does not exist");
                        if (!workspace.sessionIds.includes(attachRequest.sessionId)) {
                            // Recheck before every attach: the directory frozen at
                            // assembly could have been swapped for a junction since.
                            if (!sessionsDirectoryInsideRoot(rootPath, product.sessionsDirectory) ||
                                !physicallyDisjoint(product.projectRoot, product.sessionsDirectory))
                                throw new ContractError("OwnerIdentityMismatch",
                                    "the Pi session storage is not physically disjoint inside the data root");
                            const piSession = await product.agent.createWorkbenchSession({
                                projectRoot: product.projectRoot,
                                sessionDirectory: product.sessionsDirectory,
                                agentDir: product.deployment.agentDir,
                                modelRuntime: product.modelRuntime,
                                model: product.model,
                                resourceLoader: product.loader,
                                sessionId: attachRequest.sessionId,
                                egress: product.egress,
                                budget: product.budget,
                            }, product.sessionsDirectory);
                            workspace.attach(piSession, attributes);
                        }
                        const snapshot = sessionService.snapshot(attachRequest.sessionId);
                        result = { result: validateContract("SessionAttachResult", {
                            sessionId: attachRequest.sessionId, created, snapshot,
                        }) };
                    } else {
                        const attached = sessionService.attach(attachRequest.sessionId, attachRequest.create === true, attributes);
                        result = { result: validateContract("SessionAttachResult", {
                            sessionId: attachRequest.sessionId, created: attached.created, snapshot: attached.snapshot,
                        }) };
                    }
                } else if (name === "session.state") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const query = validateContract("SessionStateRequest",
                        (request as Record<string, unknown>).request) as SessionStateRequest;
                    sessionService ??= new SessionService(sessions, attachOnlyRuntime, gate);
                    // Minimal projection: no paging write, no turn, no session creation.
                    result = { result: validateContract("SessionState", sessionService.state(query.sessionId)) };
                } else if (name === "deployment.configure") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    // Deployment is frozen at assembly: switching credential source
                    // afterwards would leave the assembled runtime serving prompts
                    // under the previous configuration.
                    if (productParts !== undefined)
                        throw new ContractError("OperationConflict", "deployment is frozen once the product workspace is assembled");
                    const deployment = validateContract("DeploymentConfig",
                        (request as Record<string, unknown>).request) as DeploymentConfig;
                    if (!isAbsolute(deployment.agentDir))
                        throw new ContractError("InvalidInput", "deployment agentDir must be an absolute path");
                    if (!isAbsolute(deployment.projectRoot))
                        throw new ContractError("InvalidInput", "deployment projectRoot must be an absolute path");
                    // Pi transcripts live in <dataRoot>/sessions; the project
                    // root may neither contain nor sit inside that directory.
                    const sessionsDirectory = join(rootPath, "sessions");
                    const insideSessions = relative(sessionsDirectory, deployment.projectRoot);
                    const containsSessions = relative(deployment.projectRoot, sessionsDirectory);
                    const encloses = (rel: string) => rel === "" || (!rel.startsWith("..") && !isAbsolute(rel));
                    if (encloses(insideSessions) || encloses(containsSessions))
                        throw new ContractError("InvalidInput", "deployment projectRoot must be disjoint from the Pi session directory");
                    store.transaction(draft => { draft.deployment = deployment; });
                    result = { result: validateContract("DeploymentConfig", deployment) };
                } else if (name === "session.list") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    validateContract("SessionListRequest", (request as Record<string, unknown>).request);
                    sessionService ??= new SessionService(sessions, attachOnlyRuntime, gate);
                    result = { result: validateContract("SessionListResult", sessionService.list()) };
                } else if (name === "session.prompt") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const promptRequest = validateContract("SessionPromptRequest",
                        (request as Record<string, unknown>).request) as SessionPromptRequest;
                    const product = await ensureProductWorkspace();
                    if (product === undefined || workspace === undefined)
                        throw new ContractError("HostAuthorityUnavailable");
                    const outcome = await workspace.prompt(promptRequest.sessionId, {
                        operationId: promptRequest.operationId,
                        prompt: promptRequest.prompt,
                        submission: promptRequest.submission,
                        ...(promptRequest.modeBindingRef === undefined ? {} : { modeBindingRef: promptRequest.modeBindingRef }),
                        ...(promptRequest.modeRevision === undefined ? {} : { modeRevision: promptRequest.modeRevision }),
                    });
                    result = { result: validateContract("SessionPromptResult", outcome) };
                } else if (name === "session.snapshot") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const query = validateContract("SessionSnapshotRequest",
                        (request as Record<string, unknown>).request) as SessionSnapshotRequest;
                    sessionService ??= new SessionService(sessions, attachOnlyRuntime, gate);
                    // Read-only: a missing session fails in the store and never becomes a new one.
                    result = { result: validateContract("SessionSnapshot",
                        sessionService.snapshot(query.sessionId, query.pageSize)) };
                } else if (name === "executor.internal") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const internalRequest = (request as Record<string, unknown>).request;
                    if (!internalRequest || typeof internalRequest !== "object" || Array.isArray(internalRequest) ||
                        !["executor.session.open", "executor.session.invoke", "executor.session.close"].includes(
                            (internalRequest as Record<string, unknown>).name as string))
                        throw new ContractError("InvalidContract");
                    result = { result: await executorControl.handle(internalRequest as Record<string, unknown>) };
                } else if (name === "root.beginDrain" || name === "root.queryDrain") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    // The Host cannot see the workspace journal; refuse a reused operation id before
                    // any Host exchange and without fencing a drain that never began.
                    if (name === "root.beginDrain") {
                        const operationId = validateContract("Uuid", (request as Record<string, unknown>).operationId);
                        if (ledger.holds(operationId) ||
                            sessions.submission(operationId) !== undefined || sessions.receipt(operationId) !== undefined) {
                            throw new ContractError("OperationConflict");
                        }
                    }
                    // A confirmed query is the ACK-loss reconciliation path: the Host barrier is
                    // durable, so latch the same local fence instead of re-beginning or admitting input.
                    const intent = await root.dispatch(request) as RootDrainIntent;
                    reservedIds.add(intent.operationId);
                    gate.close(intent.operationId);
                    result = { result: intent };
                } else if (name === "root.stop") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const operationId = validateContract("Uuid", (request as Record<string, unknown>).operationId);
                    const stopRequest: StopRootAndExitRequest = validateContract(
                        "StopRootAndExitRequest", (request as Record<string, unknown>).request);
                    // The workspace owns the same store/control/gate/ledger as this process. Import it
                    // lazily: agent-runtime depends on workspace-service, so a static import would cycle.
                    workspace ??= await constructStopWorkspace();
                    // A rejected stop (foreign owner, reused operation id) must not disturb live
                    // executor sessions; only an accepted stop tears them down.
                    workspace.validateStopRootAndExit(stopRequest, operationId);
                    await executorControl.closeAll();
                    result = { result: await workspace.stopRootAndExit(stopRequest, operationId) };
                } else if (name === "root.stopChildren" || name === "root.queryChildren" ||
                    name === "root.readyWriter" || name === "root.stopWriter" || name === "root.queryWriter") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    result = { result: await root.dispatch(request) };
                } else {
                    if (!terminal) throw new ContractError("HostAuthorityUnavailable");
                    result = { result: await terminal.dispatch(request) };
                }
            } catch (error) {
                result = { error: error instanceof ContractError || error instanceof ExecutorClientError
                    ? error.code
                    : "HostAuthorityUnavailable" };
            }
            respond(controlId ? { controlId, reply: result } : result);
        };
        // Keep reading the inherited pipe during a prompt. Only an authenticated
        // executor callback can run alongside it. All other commands stay serial.
        let prompt: Promise<void> | undefined;
        for (;;) {
            const frame = await readFrame(1024 * 1024, true);
            if (frame === undefined) break;
            if (frame && typeof frame === "object" && !Array.isArray(frame) && Object.hasOwn(frame, "controlId")) {
                const { controlId, command } = frame;
                if (typeof controlId !== "string" || !/^[0-9a-f]{32}$/u.test(controlId) || Object.keys(frame).length !== 2 ||
                    !command || typeof command !== "object" || Array.isArray(command) ||
                    (command.name !== "session.prompt" && command.name !== "executor.internal"))
                    throw new ContractError("InvalidContract");
                if (command.name === "executor.internal") await dispatch(command, controlId);
                else {
                    await prompt;
                    prompt = dispatch(command, controlId);
                }
            } else {
                await prompt;
                await dispatch(frame);
            }
        }
        await prompt;
    } finally {
        await executorControl.closeAll();
        workspace?.close();
        productLedger?.close();
        root?.dispose();
        terminal?.dispose();
        sessions.close();
        store.close();
    }
} catch (error) {
    process.stderr.write(error instanceof ContractError ? error.code : "HostAuthorityUnavailable");
    process.exitCode = 4;
}
