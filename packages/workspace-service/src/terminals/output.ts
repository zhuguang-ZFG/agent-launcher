import { randomUUID } from "node:crypto";
import { ContractError } from "../../../contracts/src/index.ts";
import type { EventCursor } from "../../../contracts/src/index.ts";

const defaultLimitBytes = 256 * 1024;

/** 有界终端输出回放：游标是同一 target 的字节水位，过期返回可见缺口并由调用方重取屏幕。 */
export class TerminalOutputBuffer {
    readonly #streamId: string;
    readonly #streamEpoch: string;
    readonly #limitBytes: number;
    #ring?: Buffer;
    #end = 0;

    constructor(streamId: string = randomUUID(), streamEpoch: string = randomUUID(), limitBytes = defaultLimitBytes) {
        if (!Number.isSafeInteger(limitBytes) || limitBytes < 1) throw new RangeError("Invalid output limit");
        this.#streamId = streamId;
        this.#streamEpoch = streamEpoch;
        this.#limitBytes = limitBytes;
    }

    get cursor(): EventCursor {
        return { streamId: this.#streamId, streamEpoch: this.#streamEpoch, sequence: this.#end };
    }

    append(bytes: Uint8Array): EventCursor {
        if (bytes.length === 0) return this.cursor;
        const end = this.#end + bytes.length;
        if (!Number.isSafeInteger(end)) throw new ContractError("InvalidContract");
        // 达到上限前数据始终从零连续存放，扩容时无需重排。
        const needed = Math.min(end, this.#limitBytes);
        if (!this.#ring || this.#ring.length < needed) {
            const capacity = Math.min(this.#limitBytes, Math.max(needed, (this.#ring?.length ?? 0) * 2));
            const next = Buffer.alloc(capacity);
            this.#ring?.copy(next, 0, 0, this.#end);
            this.#ring = next;
        }
        // 水位计入所有字节，环形缓存只复制最后一窗，保留边界与分块方式无关。
        const retained = bytes.subarray(-this.#ring.length);
        const offset = (end - retained.length) % this.#ring.length;
        const first = Math.min(retained.length, this.#ring.length - offset);
        this.#ring.set(retained.subarray(0, first), offset);
        if (first < retained.length) this.#ring.set(retained.subarray(first));
        this.#end = end;
        return this.cursor;
    }

    /** 只返回与游标连续的字节；缺口标记 truncated，跨代抛出 StreamReset。 */
    read(after: EventCursor, maxBytes = 64 * 1024): { bytes: Buffer; cursor: EventCursor; truncated: boolean } {
        if (after.streamId !== this.#streamId || after.streamEpoch !== this.#streamEpoch) throw new ContractError("StreamReset");
        if (!Number.isSafeInteger(after.sequence) || after.sequence < 0 || after.sequence > this.#end)
            throw new ContractError("InvalidContract");
        if (!Number.isSafeInteger(maxBytes) || maxBytes < 1) throw new RangeError("Invalid output read size");
        if (!this.#ring || after.sequence === this.#end) return { bytes: Buffer.alloc(0), cursor: this.cursor, truncated: false };
        const retainedStart = this.#end - this.#ring.length;
        if (after.sequence < retainedStart) return { bytes: Buffer.alloc(0), cursor: this.cursor, truncated: true };
        const length = Math.min(maxBytes, this.#end - after.sequence);
        const bytes = Buffer.alloc(length);
        const offset = after.sequence % this.#ring.length;
        const first = this.#ring.copy(bytes, 0, offset, offset + length);
        if (first < length) this.#ring.copy(bytes, first, 0, length - first);
        return { bytes, cursor: { ...this.cursor, sequence: after.sequence + length }, truncated: false };
    }
}
