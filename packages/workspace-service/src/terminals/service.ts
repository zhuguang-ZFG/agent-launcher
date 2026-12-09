import { ContractError, transferTerminalWriter, validateContract } from "../../../contracts/src/index.ts";
import type {
    DigestReference, EventCursor, TerminalSnapshot, TerminalTarget, TerminalWriterTransferRequest,
    WriterLease, Uuid,
} from "../../../contracts/src/index.ts";
import { TerminalOutputBuffer } from "./output.ts";
import { screenFormatVersion, TerminalScreen } from "./screen.ts";
import type { ScreenState } from "./screen.ts";

export interface TerminalAttach {
    target: TerminalTarget;
    cols: number;
    rows: number;
    writerLease?: WriterLease;
    lastInputSequence: number;
    resizeRevision: number;
    inputFrozen: boolean;
    output: AsyncIterable<Uint8Array>;
}

interface TerminalEntry {
    snapshot: TerminalSnapshot;
    screen: TerminalScreen;
    output: TerminalOutputBuffer;
    pump: Promise<void>;
    pumpFailed: boolean;
    pumpError?: unknown;
}

export type TerminalPhase = TerminalSnapshot["phase"];

/** 终端屏幕/输出唯一归并者：快照与控制水位同水位取得，断管不结束终端，缺口要求重取屏幕。 */
export class TerminalService {
    readonly #entries = new Map<string, TerminalEntry>();

    attach(input: TerminalAttach): TerminalSnapshot {
        validateContract("TerminalTarget", input.target);
        const key = TerminalService.key(input.target);
        if (this.#entries.has(key)) throw new ContractError("OperationConflict");
        if (!Number.isSafeInteger(input.cols) || !Number.isSafeInteger(input.rows) || input.cols < 1 || input.rows < 1 ||
            input.cols > 1000 || input.rows > 1000) throw new ContractError("InvalidContract");
        for (const value of [input.lastInputSequence, input.resizeRevision]) {
            if (!Number.isSafeInteger(value) || value < 0) throw new ContractError("InvalidContract");
        }
        if (typeof input.inputFrozen !== "boolean") throw new ContractError("InvalidContract");
        const screen = new TerminalScreen(input.cols, input.rows);
        const output = new TerminalOutputBuffer();
        const snapshot: TerminalSnapshot = {
            target: structuredClone(input.target), cols: input.cols, rows: input.rows, phase: "running",
            screenStateRef: screen.screenStateRef(input.target.terminalId), screenFormatVersion,
            outputCursor: output.cursor, lastInputSequence: input.lastInputSequence,
            resizeRevision: input.resizeRevision, inputFrozen: input.inputFrozen,
            ...(input.writerLease === undefined ? {} : { writerLease: validateContract("WriterLease", input.writerLease) }),
        };
        validateContract("TerminalSnapshot", snapshot);
        const entry: TerminalEntry = { snapshot, screen, output, pump: Promise.resolve(), pumpFailed: false };
        this.#entries.set(key, entry);
        entry.pump = this.#pump(key, entry, input.output);
        return structuredClone(entry.snapshot);
    }

    snapshot(target: TerminalTarget): TerminalSnapshot {
        return structuredClone(this.#entry(target).snapshot);
    }

    /** 从快照水位连续回放输出；缺口或跨代返回 truncated，调用方必须重取屏幕。 */
    output(target: TerminalTarget, after: EventCursor, maxBytes?: number): { bytes: Buffer; cursor: EventCursor; truncated: boolean } {
        return this.#entry(target).output.read(after, maxBytes);
    }

    /** 移交只推进 lease epoch 并返回同水位完整快照；inputFrozen、序号与未决回执不变。 */
    transfer(target: TerminalTarget, request: TerminalWriterTransferRequest): TerminalSnapshot {
        const entry = this.#entry(target);
        if (entry.snapshot.phase !== "running") throw new ContractError("TerminalTargetStale");
        entry.snapshot = transferTerminalWriter(entry.snapshot, structuredClone(request));
        return structuredClone(entry.snapshot);
    }

    /** 断管只解除视图，终端继续排空输出并在快照中保持 running。 */
    detach(target: TerminalTarget): TerminalSnapshot {
        return this.snapshot(target);
    }

    markExited(target: TerminalTarget): TerminalSnapshot {
        const entry = this.#entry(target);
        entry.snapshot = { ...entry.snapshot, phase: "exited" };
        return structuredClone(entry.snapshot);
    }

    markRecoveryRequired(target: TerminalTarget): TerminalSnapshot {
        const entry = this.#entry(target);
        entry.snapshot = { ...entry.snapshot, phase: "recovery-required", inputFrozen: true };
        return structuredClone(entry.snapshot);
    }

    /** 等待当前已附着的输出排空；干净 EOF 正常返回，输出源异常则拒绝而不伪造尾部。 */
    async drain(target: TerminalTarget): Promise<void> {
        const entry = this.#entry(target);
        await entry.pump;
        if (entry.pumpFailed) {
            if (entry.pumpError instanceof ContractError) throw entry.pumpError;
            throw new ContractError("ProviderInterrupted");
        }
    }

    screenStateRef(target: TerminalTarget): DigestReference {
        const entry = this.#entry(target);
        return entry.screen.screenStateRef(entry.snapshot.target.terminalId);
    }

    /**
     * 排空后的同一水位取得完整快照与屏幕；调用方必须先持久化它再投影 exited。
     * 快照摘要与当前屏幕不一致时拒绝，避免把不同水位的两部分写成一个尾部。
     */
    tailSnapshot(target: TerminalTarget): { snapshot: TerminalSnapshot; screen: ScreenState } {
        const entry = this.#entry(target);
        const screen = entry.screen.snapshot();
        const ref = entry.screen.screenStateRef(entry.snapshot.target.terminalId);
        if (entry.snapshot.screenStateRef.id !== ref.id || entry.snapshot.screenStateRef.digest !== ref.digest) {
            throw new ContractError("StateCorrupt");
        }
        return { snapshot: structuredClone(entry.snapshot), screen };
    }

    static key(target: TerminalTarget): string {
        const { rootId, restoreGeneration, terminalId, terminalGeneration, processClaimId } = target;
        return `${rootId}:${restoreGeneration}:${terminalId}:${terminalGeneration}:${processClaimId}`;
    }

    #entry(target: TerminalTarget): TerminalEntry {
        const entry = this.#entries.get(TerminalService.key(target));
        if (!entry) throw new ContractError("TerminalTargetStale");
        return entry;
    }

    async #pump(key: string, entry: TerminalEntry, output: AsyncIterable<Uint8Array>): Promise<void> {
        try {
            for await (const chunk of output) {
                if (this.#entries.get(key) !== entry || entry.snapshot.phase === "exited") return;
                // 屏幕与回放水位在同一同步块推进，快照只能看到两者一致的水位。
                entry.output.append(chunk);
                entry.screen.feed(chunk);
                entry.snapshot = { ...entry.snapshot, outputCursor: entry.output.cursor,
                    screenStateRef: entry.screen.screenStateRef(entry.snapshot.target.terminalId) };
            }
        } catch (error) {
            // 输出源异常不伪造屏内容；保留失败供 drain 拒绝尾部提交，相位由调用方按 Host 事实标记。
            entry.pumpFailed = true;
            entry.pumpError = error;
        }
    }
}

export type { Uuid };
