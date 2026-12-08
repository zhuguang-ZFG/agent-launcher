// 受控终端 Host 夹具：按 AuthorityTerminalPipe 协议响应挑战/请求并把每次交换记入日志。
// 仅作为测试子进程启动；mode 决定 write 的结果：written | partial | unknown | close-once。

import { createHmac } from "node:crypto";
import { appendFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:net";
import type { Socket } from "node:net";

const [endpoint, keyHex, mode, logPath, readyPath] = process.argv.slice(2);
const key = Buffer.from(keyHex, "hex");

function send(socket: Socket, bytes: Buffer): void {
    const header = Buffer.alloc(4);
    header.writeInt32LE(bytes.length, 0);
    socket.write(header);
    socket.write(bytes);
}

class Reader {
    readonly #socket: Socket;
    readonly #chunks: AsyncIterator<unknown>;
    #buffered = Buffer.alloc(0);

    constructor(socket: Socket) {
        this.#socket = socket;
        this.#chunks = socket[Symbol.asyncIterator]();
    }

    async #read(length: number): Promise<Buffer> {
        while (this.#buffered.length < length) {
            const next = await this.#chunks.next();
            if (next.done || !Buffer.isBuffer(next.value)) throw new Error("peer closed");
            this.#buffered = Buffer.concat([this.#buffered, next.value]);
        }
        const bytes = this.#buffered.subarray(0, length);
        this.#buffered = this.#buffered.subarray(length);
        return bytes;
    }

    async frame(): Promise<Buffer> {
        const header = await this.#read(4);
        const length = header.readInt32LE(0);
        if (length <= 0 || length > 1_048_576) throw new Error("invalid frame");
        return this.#read(length);
    }
}

let exchanges = 0;

const server = createServer(async socket => {
    try {
        const reader = new Reader(socket);
        const challenge = await reader.frame();
        send(socket, createHmac("sha256", key).update(challenge).digest());
        const request = JSON.parse((await reader.frame()).toString("utf8"));
        const { name, reservation, nonce } = request;
        appendFileSync(logPath, `${JSON.stringify({ name, operationId: reservation.operationId,
            inputSequence: reservation.inputSequence, byteLength: reservation.byteLength,
            writerLeaseEpoch: reservation.writerLeaseEpoch, nonce })}\n`);
        if (name === "terminal.write" && mode === "close-once" && exchanges === 0) {
            exchanges++;
            socket.destroy();
            return;
        }
        exchanges++;
        let result: unknown;
        if (name === "terminal.queryWrite") result = { writeResult: "written", writtenBytes: reservation.byteLength };
        else if (mode === "partial") result = { writeResult: "partial", writtenBytes: reservation.byteLength - 1 };
        else if (mode === "unknown") result = { writeResult: "unknown" };
        else result = { writeResult: "written", writtenBytes: reservation.byteLength };
        send(socket, Buffer.from(JSON.stringify({ error: null, nonce, operationId: reservation.operationId,
            protocolVersion: 1, result }), "utf8"));
    } catch {
        socket.destroy();
    }
});

server.listen(`\\\\.\\pipe\\${endpoint}`);
server.on("listening", () => writeFileSync(readyPath, "ready"));
