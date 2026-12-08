import { randomUUID } from "node:crypto";
import { ContractError } from "../../../contracts/src/index.ts";
import type { EventCursor } from "../../../contracts/src/index.ts";

const defaultLimitBytes = 256 * 1024;

/** 有界终端输出回放：游标是同一 target 的字节水位，过期返回可见缺口并由调用方重取屏幕。 */
export class TerminalOutputBuffer {
    readonly #streamId: string;
    readonly #streamEpoch: string;
    readonly #limitBytes: number;
    #chunks: Array<{ start: number; bytes: Buffer }> = [];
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
        const chunk = Buffer.from(bytes);
        this.#chunks.push({ start: this.#end, bytes: chunk });
        this.#end += chunk.length;
        let retained = this.#end - (this.#chunks[0]?.start ?? 0);
        while (retained > this.#limitBytes && this.#chunks.length > 1) {
            const first = this.#chunks.shift()!;
            retained -= first.bytes.length;
        }
        return this.cursor;
    }

    /** 只返回与游标连续的字节；缺口或跨代游标抛出，客户端必须重取屏幕快照。 */
    read(after: EventCursor, maxBytes = 64 * 1024): { bytes: Buffer; cursor: EventCursor; truncated: boolean } {
        if (after.streamId !== this.#streamId || after.streamEpoch !== this.#streamEpoch) throw new ContractError("StreamReset");
        if (!Number.isSafeInteger(after.sequence) || after.sequence < 0 || after.sequence > this.#end)
            throw new ContractError("InvalidContract");
        if (!Number.isSafeInteger(maxBytes) || maxBytes < 1) throw new RangeError("Invalid output read size");
        const retainedStart = this.#chunks[0]?.start ?? this.#end;
        if (after.sequence < retainedStart) return { bytes: Buffer.alloc(0), cursor: this.cursor, truncated: true };
        if (after.sequence === this.#end) return { bytes: Buffer.alloc(0), cursor: this.cursor, truncated: false };
        const parts: Buffer[] = [];
        let offset = after.sequence;
        let used = 0;
        for (const chunk of this.#chunks) {
            const chunkEnd = chunk.start + chunk.bytes.length;
            if (chunkEnd <= offset) continue;
            const from = offset - chunk.start;
            const take = Math.min(chunk.bytes.length - from, maxBytes - used);
            if (take <= 0) break;
            parts.push(chunk.bytes.subarray(from, from + take));
            offset += take;
            used += take;
            if (used === maxBytes) break;
        }
        return { bytes: Buffer.concat(parts), cursor: { ...this.cursor, sequence: offset }, truncated: false };
    }
}
