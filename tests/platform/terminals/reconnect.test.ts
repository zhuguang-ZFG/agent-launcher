// F07 终端屏幕与输出：同水位原子快照、分段 UTF-8/ANSI 连续性、备用屏幕与有界回放。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { TerminalOutputBuffer } from "../../../packages/workspace-service/src/terminals/output.ts";
import { screenFormatVersion, TerminalScreen } from "../../../packages/workspace-service/src/terminals/screen.ts";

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
