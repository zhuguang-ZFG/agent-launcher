// F07 终端屏幕与输出：同水位原子快照、分段 UTF-8/ANSI 连续性、备用屏幕与有界回放。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { TerminalOutputBuffer } from "../../../packages/workspace-service/src/terminals/output.ts";
import { screenFormatVersion, TerminalScreen } from "../../../packages/workspace-service/src/terminals/screen.ts";
import { TerminalService } from "../../../packages/workspace-service/src/terminals/service.ts";

const encoder = new TextEncoder();

function text(grid: string[][]): string {
    return grid.map(row => row.join("").trimEnd()).join("\n");
}

test("AP12.04 a snapshot captures half UTF-8 and ANSI sequences that continue after reconnect", () => {
    const screen = new TerminalScreen(10, 4);
    const bytes = encoder.encode("串口");
    screen.feed(bytes.subarray(0, 2));
    const partial = screen.snapshot();
    assert.equal(partial.pendingBytes.length, 2);
    assert.equal(text(partial.main), "\n\n\n");
    screen.feed(bytes.subarray(2));
    assert.equal(text(screen.snapshot().main).split("\n")[0], "串口");

    screen.feed(encoder.encode("\u001b[3"));
    assert.equal(screen.snapshot().pending, "\u001b[3");
    screen.feed(encoder.encode("C"));
    assert.equal(screen.snapshot().pending, "");
    screen.feed(encoder.encode("X"));
    const moved = screen.snapshot();
    assert.equal(moved.main[0].slice(0, 2).join(""), "串口");
    assert.equal(moved.main[0][5], "X");
    assert.equal(moved.cursor.col, 6);
    assert.equal(moved.formatVersion, screenFormatVersion);
});

test("AP12.04 alternate screen, scroll region and cursor modes stay part of the screen snapshot", () => {
    const screen = new TerminalScreen(8, 4);
    screen.feed(encoder.encode("MAIN"));
    screen.feed(encoder.encode("\u001b[?1049h"));
    assert.equal(screen.snapshot().buffer, "alt");
    screen.feed(encoder.encode("ALT"));
    assert.equal(screen.snapshot().alt[0].slice(4, 7).join(""), "ALT");
    assert.equal(text(screen.snapshot().main).split("\n")[0], "MAIN");
    screen.feed(encoder.encode("\u001b[?1049l"));
    assert.equal(screen.snapshot().buffer, "main");
    assert.equal(text(screen.snapshot().main).split("\n")[0], "MAIN");

    screen.feed(encoder.encode("\u001b[2;3r"));
    const scrolled = screen.snapshot();
    assert.deepEqual(scrolled.scroll, { top: 1, bottom: 2 });
    screen.feed(encoder.encode("\u001b[3;1Hbottom\u001b[3;1Hnext\nmore"));
    const after = screen.snapshot();
    assert.equal(after.main[0].join("").trimEnd(), "MAIN");
    assert.equal(after.buffer, "main");
});

test("AP02.06 output replay is contiguous, byte-bounded and a scrollback gap is visible", () => {
    const buffer = new TerminalOutputBuffer(undefined, undefined, 8);
    const start = buffer.cursor;
    assert.equal(start.sequence, 0);
    buffer.append(encoder.encode("abc"));
    buffer.append(encoder.encode("def"));
    const first = buffer.read(start, 4);
    assert.equal(first.bytes.toString("utf8"), "abcd");
    assert.equal(first.cursor.sequence, 4);
    assert.equal(first.truncated, false);
    const second = buffer.read(first.cursor, 4);
    assert.equal(second.bytes.toString("utf8"), "ef");
    assert.equal(second.cursor.sequence, 6);

    buffer.append(encoder.encode("gh"));
    buffer.append(encoder.encode("ij"));
    assert.equal(buffer.read(start, 64).truncated, true);
    assert.equal(buffer.read(start, 64).bytes.length, 0);
    const retained = buffer.read({ ...start, sequence: 3 }, 2);
    assert.equal(retained.bytes.toString("utf8"), "de");
    assert.equal(retained.cursor.sequence, 5);
    assert.throws(() => buffer.read({ ...start, streamEpoch: randomUUID() }), { code: "StreamReset" });
});

test("AP12.04 idle and short terminal histories do not reserve the full replay window", () => {
    const before = process.memoryUsage().arrayBuffers;
    const buffers = Array.from({ length: 128 }, () => new TerminalOutputBuffer());
    for (const buffer of buffers) {
        const start = buffer.append(Buffer.alloc(0));
        assert.deepEqual(buffer.read(start), { bytes: Buffer.alloc(0), cursor: start, truncated: false });
        buffer.append(encoder.encode("ok"));
    }
    // 允许测试运行器自身的少量分配，整窗预分配会占用 32 MiB。
    assert.ok(process.memoryUsage().arrayBuffers - before < 1024 * 1024);
    for (const buffer of buffers) {
        const page = buffer.read({ ...buffer.cursor, sequence: 0 });
        assert.equal(page.bytes.toString(), "ok");
    }
});

test("AP12.04 the same byte window replays across different output chunk boundaries", () => {
    for (const chunks of [["abc", "def", "gh", "ij"], ["abcdefghij"], ["ab", "cdefghij"]]) {
        const buffer = new TerminalOutputBuffer(undefined, undefined, 8);
        const start = buffer.cursor;
        for (const chunk of chunks) buffer.append(encoder.encode(chunk));
        const expired = buffer.read({ ...start, sequence: 1 });
        assert.equal(expired.truncated, true);
        assert.equal(expired.bytes.length, 0);
        assert.equal(expired.cursor.sequence, 10);
        const page = buffer.read({ ...start, sequence: 2 }, 5);
        assert.equal(page.truncated, false);
        assert.equal(page.bytes.toString(), "cdefg");
        buffer.append(encoder.encode("klmn"));
        assert.equal(buffer.read(page.cursor).bytes.toString(), "hijklmn");
        assert.equal(page.bytes.toString(), "cdefg");
    }
});

test("AP12.04 a detached view recovers a split character from the screen after an oversized output burst", async () => {
    const service = new TerminalService();
    const target = { rootId: randomUUID(), restoreGeneration: randomUUID(), terminalId: randomUUID(),
        terminalGeneration: 1, processClaimId: randomUUID() };
    const character = Buffer.from("中");
    const burst = Buffer.concat([Buffer.from("MAIN\x1b[?1049h\x1b[H"), Buffer.alloc(256 * 1024), character.subarray(0, 1)]);
    const suffix = Buffer.concat([character.subarray(1), Buffer.from(" ok")]);
    let gap!: ReturnType<TerminalService["output"]>;
    let recovered!: ReturnType<TerminalService["tailSnapshot"]>;
    async function* output() {
        const detached = service.detach(target);
        yield burst;
        gap = service.output(target, detached.outputCursor);
        recovered = service.tailSnapshot(target);
        yield suffix;
    }
    service.attach({ target, cols: 16, rows: 3, lastInputSequence: 8, resizeRevision: 4, inputFrozen: true, output: output() });
    await service.drain(target);
    assert.equal(gap.truncated, true);
    assert.equal(gap.bytes.length, 0);
    assert.deepEqual(gap.cursor, recovered.snapshot.outputCursor);
    assert.equal(gap.cursor.sequence, burst.length);
    assert.equal(recovered.snapshot.phase, "running");
    assert.equal(recovered.snapshot.inputFrozen, true);
    assert.equal(recovered.screen.buffer, "alt");
    assert.equal(recovered.screen.main[0].join("").trimEnd(), "MAIN");
    const replay = service.output(target, recovered.snapshot.outputCursor);
    assert.equal(replay.truncated, false);
    assert.deepEqual(replay.bytes, suffix);
    assert.equal(Buffer.concat([Buffer.from(recovered.screen.pendingBytes), replay.bytes]).toString(), "中 ok");
    const current = service.tailSnapshot(target);
    assert.deepEqual(replay.cursor, current.snapshot.outputCursor);
    assert.equal(current.screen.alt[0].join("").trimEnd(), "中 ok");
    assert.deepEqual(current.screen.pendingBytes, []);
});

test("AP12.04 the screen digest binds content while identical states keep the same reference", () => {
    const id = randomUUID();
    const left = new TerminalScreen(6, 2);
    const right = new TerminalScreen(6, 2);
    left.feed(encoder.encode("hello"));
    right.feed(encoder.encode("hello"));
    assert.deepEqual(left.screenStateRef(id), right.screenStateRef(id));
    right.feed(encoder.encode("!"));
    assert.notEqual(left.screenStateRef(id).digest, right.screenStateRef(id).digest);
    assert.equal(left.screenStateRef(id).id, id);
});
