// F07/F09 产品组装：一个事件账本、一个根准入栅栏、逐会话 Pi 代理、终端尾部与根停止编排。
// 本类只组合已交付的真实服务；模型执行仍由 WorkbenchAgentSession 具体实现承担。

import { ContractError, validateContract } from "../../contracts/src/index.ts";
import type {
    BackupPreviewRequest, ImmutableReference, OperationReceipt, SessionSnapshot, Sha256, StopRootAndExitRequest, SubmissionAssociation, Uuid,
} from "../../contracts/src/index.ts";
import { SessionEventStore } from "../../workspace-service/src/events.ts";
import type { SessionAttributes } from "../../workspace-service/src/events.ts";
import type { BackupPlan, BackupReceipt } from "../../workspace-service/src/backup/manifest.ts";
import { SessionService, requireCurrentMode } from "../../workspace-service/src/sessions.ts";
import type { PromptCancelInput, PromptRuntime, PromptStartInput, SessionModeResolver } from "../../workspace-service/src/sessions.ts";
import { RootAdmissionGate, ShutdownCoordinator, workspaceTerminalTails } from "../../workspace-service/src/lifecycle/shutdown.ts";
import type {
    RootOperationLedger, ShutdownObservation, ShutdownOutcome, StopRootInput,
} from "../../workspace-service/src/lifecycle/shutdown.ts";
import { workspaceRootOperationLedger } from "../../workspace-service/src/lifecycle/operation-ledger.ts";
import type { BoundRootControl } from "../../workspace-service/src/lifecycle/root-drain.ts";
import type { TerminalService } from "../../workspace-service/src/terminals/service.ts";
import { assertWorkbenchSessionBackupStorage } from "./pi-session.ts";
import type { WorkbenchAgentSession } from "./pi-session.ts";
import { createWorkbenchPromptRuntime } from "./prompt-runtime.ts";
import { bindWorkbenchBackup } from "./workbench-backup.ts";
import type { WorkbenchBackupOptions } from "./workbench-backup.ts";

export interface WorkbenchWorkspaceOptions {
    store: SessionEventStore;
    /** Authenticated F06 root control for this workspace writer. */
    control: BoundRootControl;
    /** Terminal owner for tail settlement; absent leaves stopped terminals unresolved. */
    terminals?: TerminalService;
    /** Durable F05 projection when backup is not configured; otherwise backup supplies the same writer. */
    ledger?: RootOperationLedger;
    gate?: RootAdmissionGate;
    /** 可选当前模式投影；带模式绑定的 prompt 在准入前比较。 */
    mode?: SessionModeResolver;
    /** Close the event store with this workspace; the caller usually owns it. */
    ownsStore?: boolean;
    backup?: WorkbenchBackupOptions;
}

export interface WorkbenchSessionPrompt {
    operationId: Uuid;
    prompt: string;
    submission: SubmissionAssociation;
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

/** Routes SessionService's per-session runtime calls to the attached Pi agent. */
class SessionRuntimeRouter implements PromptRuntime {
    readonly #runtimes = new Map<Uuid, PromptRuntime>();

    register(session: WorkbenchAgentSession): void {
        if (this.#runtimes.has(session.sessionId)) throw new ContractError("OperationConflict");
        this.#runtimes.set(session.sessionId, createWorkbenchPromptRuntime(session));
    }

    remove(sessionId: Uuid): void {
        this.#runtimes.delete(sessionId);
    }

    start(input: PromptStartInput): Promise<OperationReceipt> {
        const runtime = this.#runtimes.get(input.sessionId);
        if (!runtime) throw new ContractError("OperationConflict");
        return runtime.start(input);
    }

    cancel(input: PromptCancelInput): Promise<OperationReceipt | undefined> {
        const runtime = this.#runtimes.get(input.sessionId);
        return runtime === undefined ? Promise.resolve(undefined) : runtime.cancel(input);
    }
}

/**
 * Multi-session product owner for one root. It owns the shared admission fence and session
 * service, so a root stop can cancel every attached session and settle terminal tails before
 * the Host is asked to stop the writer. It never fabricates a receipt for an unattached session.
 */
export class WorkbenchWorkspace {
    readonly #store: SessionEventStore;
    readonly #gate: RootAdmissionGate;
    readonly #ownsStore: boolean;
    readonly #router = new SessionRuntimeRouter();
    readonly #service: SessionService;
    readonly #mode?: SessionModeResolver;
    readonly #sessions = new Map<Uuid, WorkbenchAgentSession>();
    readonly #coordinator: ShutdownCoordinator;
    readonly #backup?: ReturnType<typeof bindWorkbenchBackup>;
    #closed = false;

    constructor(options: WorkbenchWorkspaceOptions) {
        if (options === null || typeof options !== "object" || Array.isArray(options)) {
            throw new ContractError("InvalidContract");
        }
        // The workspace writes one root's ledger and stops that same root. A control from another
        // owner would fence one Host root while committing another root's sessions.
        if (!options.store.belongsTo(options.control.owner)) {
            throw new ContractError("OwnerIdentityMismatch", "the session ledger and root control belong to different roots");
        }
        this.#store = options.store;
        this.#gate = options.gate ?? new RootAdmissionGate();
        this.#ownsStore = options.ownsStore ?? false;
        this.#mode = options.mode;
        let ledger = options.ledger;
        if (options.backup !== undefined) {
            if (ledger !== undefined) throw new ContractError("InvalidContract", "backup and shutdown must share one workspace ledger");
            this.#backup = bindWorkbenchBackup(options.backup, options.control.owner, this.#store);
            ledger = workspaceRootOperationLedger(options.backup.workspaceStore);
        }
        this.#service = new SessionService(this.#store, this.#router, this.#gate, options.mode);
        this.#coordinator = new ShutdownCoordinator({
            control: options.control,
            gate: this.#gate,
            sessions: this.#store,
            service: this.#service,
            ...(options.terminals === undefined ? {} : { tail: workspaceTerminalTails(options.terminals, this.#store) }),
            ...(ledger === undefined ? {} : { ledger }),
        });
    }

    get gate(): RootAdmissionGate {
        return this.#gate;
    }

    get backupSessionDirectory(): string | undefined {
        return this.#backup?.sessionDirectory;
    }

    get sessionIds(): Uuid[] {
        return [...this.#sessions.keys()].sort();
    }

    /** Attach one Pi agent under its own session id; existing durable sessions reopen read-only. */
    attach(session: WorkbenchAgentSession, attributes?: SessionAttributes): SessionSnapshot {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        if (session === null || typeof session !== "object" || this.#sessions.has(session.sessionId)) {
            throw new ContractError("OperationConflict");
        }
        if (this.#backup !== undefined) {
            this.#backup.verifySources();
            assertWorkbenchSessionBackupStorage(session, this.#backup.sessionDirectory);
        }
        this.#router.register(session);
        try {
            const snapshot = this.#service.open(session.sessionId, attributes);
            this.#sessions.set(session.sessionId, session);
            if (this.#mode !== undefined) {
                const mode = this.#mode;
                session.setModeGuard?.(binding => requireCurrentMode(
                    mode, session.sessionId, binding.bindingRef, binding.revision,
                ));
            }
            return snapshot;
        } catch (error) {
            this.#sessions.delete(session.sessionId);
            this.#router.remove(session.sessionId);
            throw error;
        }
    }

    /** Single in-flight admission is enforced by the shared SessionService, not per view. */
    prompt(sessionId: Uuid, input: WorkbenchSessionPrompt): Promise<{ receipt: OperationReceipt; resumed: boolean }> {
        this.#requireSession(sessionId);
        return this.#service.submit({
            sessionId,
            operationId: input.operationId,
            prompt: input.prompt,
            submission: input.submission,
            ...(input.modeBindingRef === undefined ? {} : { modeBindingRef: input.modeBindingRef }),
            ...(input.modeRevision === undefined ? {} : { modeRevision: input.modeRevision }),
        });
    }

    cancel(sessionId: Uuid, operationId: Uuid): Promise<OperationReceipt | undefined> {
        this.#requireSession(sessionId);
        return this.#service.cancel(sessionId, operationId);
    }

    snapshot(sessionId: Uuid, pageSize?: number): SessionSnapshot {
        this.#requireSession(sessionId);
        return this.#service.snapshot(sessionId, pageSize);
    }

    /** Close the durable session service timeline and dispose the Pi agent; the store stays shared. */
    closeSession(sessionId: Uuid): void {
        const session = this.#sessions.get(sessionId);
        if (session === undefined) throw new ContractError("OperationConflict");
        this.#sessions.delete(sessionId);
        this.#router.remove(sessionId);
        session.dispose();
    }

    previewBackup(request: BackupPreviewRequest): BackupPlan {
        return this.#requireBackup().preview(validateContract("BackupPreviewRequest", request));
    }

    createBackup(command: { planId: Uuid; planHash: Sha256 }): BackupReceipt {
        const service = this.#requireBackup();
        return service.create({
            planId: validateContract("Uuid", command?.planId),
            planHash: validateContract("Sha256", command?.planHash),
        });
    }

    stopRoot(input: StopRootInput): Promise<ShutdownOutcome> {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        return this.#coordinator.stop(input);
    }

    /** Public command boundary: root/restoreGeneration come from the request, operationId from the envelope. */
    stopRootAndExit(request: StopRootAndExitRequest, operationId: Uuid): Promise<ShutdownOutcome> {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        return this.#coordinator.stopAndExit(request, operationId);
    }

    validateStopRootAndExit(request: StopRootAndExitRequest, operationId: Uuid): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        this.#coordinator.validateStopAndExit(request, operationId);
    }

    inspectStop(input: StopRootInput): Promise<ShutdownObservation> {
        return this.#coordinator.inspect(input);
    }

    close(): void {
        if (this.#closed) return;
        this.#closed = true;
        const errors: unknown[] = [];
        for (const [sessionId, session] of [...this.#sessions].reverse()) {
            this.#sessions.delete(sessionId);
            this.#router.remove(sessionId);
            try {
                session.dispose();
            } catch (error) {
                errors.push(error);
            }
        }
        if (this.#ownsStore) this.#store.close();
        if (errors.length > 0) throw errors[0];
    }

    #requireBackup() {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        if (this.#gate.closed) throw new ContractError("ResourceBusy");
        if (this.#backup === undefined) throw new ContractError("CapabilityUnavailable", "workspace backup is not configured");
        this.#backup.verifySources();
        return this.#backup.service;
    }

    #requireSession(sessionId: Uuid): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        if (!this.#sessions.has(sessionId)) throw new ContractError("OperationConflict");
    }
}
