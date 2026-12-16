// E02 hunk 子集：确定性生成、id 稳定性、多 hunk、选择排列、BOM/CRLF 保真、
// 陈旧/缺失/重复选择拒绝、二进制与非 UTF-8 拒绝，以及经 buildHunkUpdateOperation 接入引擎的端到端应用与回滚。
import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import {
    HunkError, buildHunkUpdateOperation, composeSelectedHunks, createHunks,
    freezeChangeSet, applyChangeSet, previewChangeSet, sha256Hex,
    ChangeSetInjectedFailure,
} from "../../../packages/workspace-service/src/changeset/index.ts";

function tempRoot(): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-E02-hunks-"));
}

function put(root: string, relative: string, bytes: Uint8Array): string {
    const absolute = join(root, ...relative.split("/"));
    mkdirSync(join(absolute, ".."), { recursive: true });
    writeFileSync(absolute, bytes);
    return sha256Hex(bytes);
}

function enc(text: string): Uint8Array {
    return new TextEncoder().encode(text);
}

function expectHunkError(fn: () => unknown, code: string): void {
    assert.throws(fn, (error: unknown) => {
        assert.ok(error instanceof HunkError, String(error));
        assert.equal(error.code, code);
        return true;
    });
}

const BEFORE = [
    "line01", "line02 alpha", "line03", "line04", "line05", "line06",
    "line07 beta", "line08", "line09", "line10", "line11 gamma", "line12",
].join("\n") + "\n";

const AFTER = [
    "line01", "line02 ALPHA", "line03", "line04", "line05", "line06",
    "line07 BETA", "line08", "line09", "line10", "line11 GAMMA", "line12",
].join("\n") + "\n";

test("hunk identity is deterministic and ranges/lines are stable", () => {
    const first = createHunks(BEFORE, AFTER, 1);
    const second = createHunks(BEFORE, AFTER, 1);
    assert.deepEqual(second.map(h => h.id), first.map(h => h.id));
    assert.equal(first.length, 3);
    for (const hunk of first) assert.match(hunk.id, /^[0-9a-f]{64}$/u);
    assert.equal(first[0]?.oldStart, 0);
    assert.equal(first[0]?.oldCount, 3);
    assert.equal(first[0]?.newStart, 0);
    assert.equal(first[0]?.newCount, 3);
    assert.deepEqual(first[0]?.lines.map(l => l.type), ["context", "delete", "add", "context"]);
    assert.deepEqual(createHunks(BEFORE, BEFORE), []);
    // 不同 context 产生不同分组与 id。
    const wider = createHunks(BEFORE, AFTER, 3);
    assert.notDeepEqual(wider.map(h => h.id), first.map(h => h.id));
});

test("multiple hunks compose select subsets (all selection permutations)", () => {
    const hunks = createHunks(BEFORE, AFTER, 1);
    assert.equal(hunks.length, 3);
    const ids = hunks.map(h => h.id);
    const idAlpha = ids[0] as string;
    const idBeta = ids[1] as string;
    const idGamma = ids[2] as string;

    assert.equal(composeSelectedHunks(BEFORE, hunks, []), BEFORE);
    assert.equal(composeSelectedHunks(BEFORE, hunks, ids), AFTER);
    assert.ok(composeSelectedHunks(BEFORE, hunks, [idAlpha]).includes("line02 ALPHA\n"));
    assert.ok(!composeSelectedHunks(BEFORE, hunks, [idAlpha]).includes("line07 BETA"));
    assert.ok(composeSelectedHunks(BEFORE, hunks, [idBeta, idGamma]).includes("line07 BETA\n"));
    assert.ok(composeSelectedHunks(BEFORE, hunks, [idBeta, idGamma]).includes("line11 GAMMA\n"));
    assert.ok(!composeSelectedHunks(BEFORE, hunks, [idBeta, idGamma]).includes("ALPHA"));
    // 未选区域逐字节等于 before。
    const onlyBeta = composeSelectedHunks(BEFORE, hunks, [idBeta]);
    assert.ok(onlyBeta.startsWith("line01\nline02 alpha\n"));
    assert.ok(onlyBeta.endsWith("line11 gamma\nline12\n"));
});

test("CRLF and BOM are preserved exactly; untouched lines keep before endings", () => {
    const beforeCrlf = "\uFEFFfirst\r\nsecond\r\nthird\r\nfourth\r\n";
    const afterCrlf = "\uFEFFfirst\r\nSECOND\r\nthird\r\nfourth\r\n";
    const hunks = createHunks(beforeCrlf, afterCrlf, 1);
    assert.equal(hunks.length, 1);
    const composed = composeSelectedHunks(beforeCrlf, hunks, hunks.map(h => h.id));
    assert.equal(composed, afterCrlf);
    assert.equal(Buffer.byteLength(composed, "utf8"), Buffer.byteLength(afterCrlf, "utf8"));

    // 混合换行：before 未触行保持原换行，新增行取 after 换行。
    const mixedBefore = "one\ntwo\r\nthree\nfour\r\n";
    const mixedAfter = "one\nTWO\nthree\nfour\r\n";
    const mixedHunks = createHunks(mixedBefore, mixedAfter, 1);
    const mixedComposed = composeSelectedHunks(mixedBefore, mixedHunks, mixedHunks.map(h => h.id));
    assert.equal(mixedComposed, "one\nTWO\nthree\nfour\r\n");

    // 无末尾换行：新增尾行不凭空补换行；删除尾行亦然。
    const tailBefore = "a\nb\nc";
    const tailAfter = "a\nb\nC";
    const tailHunks = createHunks(tailBefore, tailAfter, 1);
    assert.equal(composeSelectedHunks(tailBefore, tailHunks, tailHunks.map(h => h.id)), tailAfter);
    assert.equal(composeSelectedHunks(tailBefore, tailHunks, []), tailBefore);
});

test("stale, tampered, missing and duplicate hunk selections are rejected precisely", () => {
    const hunks = createHunks(BEFORE, AFTER, 1);
    const first = hunks[0] as (typeof hunks)[number];

    expectHunkError(() => composeSelectedHunks(BEFORE, hunks, ["0".repeat(64)]), "UNKNOWN_HUNK_ID");
    expectHunkError(() => composeSelectedHunks(BEFORE, hunks, [first.id, first.id]), "DUPLICATE_SELECTION");

    const staleBefore = BEFORE.replace("line02 alpha", "line02 changed");
    expectHunkError(() => composeSelectedHunks(staleBefore, hunks, [first.id]), "STALE_HUNK");

    const tampered = [{ ...first, id: "f".repeat(64) }];
    expectHunkError(() => composeSelectedHunks(BEFORE, tampered, [tampered[0]?.id as string]), "INVALID_HUNK_ID");

    const overlapping = [first, first];
    expectHunkError(() => composeSelectedHunks(BEFORE, overlapping, [first.id]), "OVERLAPPING_HUNKS");
});

test("binary and non-UTF8 inputs are refused on both diff sides and in composition", () => {
    const withNul = new Uint8Array([...enc("a\n"), 0x00, 0x62]);
    const invalidUtf8 = new Uint8Array([0x61, 0x0a, 0xff, 0xfe, 0x62]);
    expectHunkError(() => createHunks(withNul, "a\nb\n"), "BINARY_CONTENT");
    expectHunkError(() => createHunks("a\nb\n", withNul), "BINARY_CONTENT");
    expectHunkError(() => createHunks(invalidUtf8, "a\nb\n"), "NON_UTF8_CONTENT");
    expectHunkError(() => createHunks(enc("a\nb\n"), invalidUtf8), "NON_UTF8_CONTENT");
    expectHunkError(() => composeSelectedHunks(withNul, [], []), "BINARY_CONTENT");
    expectHunkError(() => createHunks(BEFORE, AFTER, -1), "INVALID_CONTEXT");
});

test("insert-only and delete-only hunks compose correctly", () => {
    const before = "a\nb\nc\n";
    const inserted = "a\nb\nx\ny\nc\n";
    const insertHunks = createHunks(before, inserted, 1);
    assert.equal(insertHunks.length, 1);
    assert.equal(composeSelectedHunks(before, insertHunks, insertHunks.map(h => h.id)), inserted);
    assert.equal(composeSelectedHunks(before, insertHunks, []), before);

    const deleted = createHunks(inserted, before, 1);
    assert.equal(composeSelectedHunks(inserted, deleted, deleted.map(h => h.id)), before);
});

test("buildHunkUpdateOperation drives preview/apply with composed subset and rolls back", () => {
    const root = tempRoot();
    const originalBytes = enc(BEFORE);
    put(root, "src/file.ts", originalBytes);
    const hunks = createHunks(BEFORE, AFTER, 1);
    const onlyBeta = hunks[1] as (typeof hunks)[number];

    const operation = buildHunkUpdateOperation(originalBytes, hunks, [onlyBeta.id], {
        operationId: "op-hunk-beta",
        path: "src/file.ts",
    });
    assert.equal(operation.kind, "update");
    assert.equal(operation.expectedBeforeSha256, sha256Hex(originalBytes));

    const frozen = freezeChangeSet({ id: `cs-${randomUUID()}`, operations: [operation] });
    const preview = previewChangeSet(root, { id: frozen.id, operations: [operation] });
    assert.equal(preview.ok, true, preview.errors.map(e => e.code).join(","));

    const receipt = applyChangeSet(root, frozen);
    assert.equal(receipt.state, "applied");
    const onDisk = new TextDecoder().decode(readFileSync(join(root, "src/file.ts")));
    assert.ok(onDisk.includes("line07 BETA\n"));
    assert.ok(onDisk.includes("line02 alpha\n"));
    assert.ok(onDisk.includes("line11 gamma\n"));
    assert.equal(existsSync(join(root, ".agent-changeset")), false);

    // 回滚：注入失败时原字节恢复。
    const hash2 = sha256Hex(readFileSync(join(root, "src/file.ts")));
    const revertOp = {
        operationId: "op-hunk-revert",
        kind: "update" as const,
        path: "src/file.ts",
        expectedBeforeSha256: hash2,
        content: BEFORE,
    };
    const frozen2 = freezeChangeSet({ id: `cs-${randomUUID()}`, operations: [revertOp] });
    const rolled = applyChangeSet(root, frozen2, {
        hooks: {
            beforeCommitFile() { throw new ChangeSetInjectedFailure("rollback probe"); },
        },
    });
    assert.equal(rolled.state, "rolledBack");
    assert.equal(sha256Hex(readFileSync(join(root, "src/file.ts"))), hash2);
});
