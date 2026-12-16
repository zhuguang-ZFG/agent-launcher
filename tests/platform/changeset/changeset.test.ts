// E02 ChangeSet 首切片：预览拒绝路径、字节保真多文件应用、过期冲突零写入、
// 注入失败确定性回滚、中断后 journal 续办与外部修改不覆盖。
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, statSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import {
    ChangeSetInjectedFailure, ChangeSetInterruption, applyChangeSet, freezeChangeSet,
    previewChangeSet, resumeChangeSet, sha256Hex,
    type ChangeSetDraft,
} from "../../../packages/workspace-service/src/changeset/index.ts";

function tempRoot(): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-E02-changeset-"));
}

function put(root: string, relative: string, bytes: Uint8Array | string): string {
    const absolute = join(root, ...relative.split("/"));
    mkdirSync(join(absolute, ".."), { recursive: true });
    writeFileSync(absolute, bytes);
    return sha256Hex(bytes instanceof Uint8Array ? bytes : new TextEncoder().encode(bytes));
}

function bytesOf(root: string, relative: string): Uint8Array {
    return new Uint8Array(readFileSync(join(root, ...relative.split("/"))));
}

function treeBytes(root: string, relative: string): string {
    const absolute = join(root, ...relative.split("/"));
    return existsSync(absolute) ? sha256Hex(readFileSync(absolute)) : "absent";
}

function draft(operations: ChangeSetDraft["operations"]): ChangeSetDraft {
    return { id: `cs-${randomUUID()}`, operations };
}

test("preview rejects traversal, absolute, duplicate and malformed operations without writes", () => {
    const root = tempRoot();
    const existingHash = put(root, "src/keep.ts", "keep\n");
    const before = treeBytes(root, "src/keep.ts");

    const bad = previewChangeSet(root, draft([
        { operationId: "op-traversal", kind: "add", path: "../escape.ts", expectedBeforeSha256: null, content: "x" },
        { operationId: "op-absolute", kind: "add", path: "/tmp/escape.ts", expectedBeforeSha256: null, content: "x" },
        { operationId: "op-backslash", kind: "add", path: "src\\evil.ts", expectedBeforeSha256: null, content: "x" },
        { operationId: "op-dup-a", kind: "add", path: "src/dup.ts", expectedBeforeSha256: null, content: "x" },
        { operationId: "op-dup-b", kind: "add", path: "SRC/DUP.ts", expectedBeforeSha256: null, content: "y" },
        { operationId: "op-journal", kind: "add", path: ".agent-changeset/evil", expectedBeforeSha256: null, content: "x" },
    ]));
    assert.equal(bad.ok, false);
    const codes = new Set(bad.errors.map(e => e.code));
    assert.ok(codes.has("PATH_TRAVERSAL"), [...codes].join(","));
    assert.ok(codes.has("PATH_ABSOLUTE"), [...codes].join(","));
    assert.ok(codes.has("PATH_INVALID"), [...codes].join(","));
    assert.ok(codes.has("PATH_DUPLICATE"), [...codes].join(","));
    assert.ok(codes.has("PATH_RESERVED"), [...codes].join(","));
    assert.equal(treeBytes(root, "src/keep.ts"), before);
    assert.equal(treeBytes(root, "src/dup.ts"), "absent");
    assert.equal(sha256Hex("keep\n"), existingHash);
});

test("preview rejects stale digest, missing update/delete target and non-empty add target", () => {
    const root = tempRoot();
    const actualHash = put(root, "a.ts", "actual\n");
    put(root, "present.ts", "here\n");

    const result = previewChangeSet(root, draft([
        { operationId: "op-stale", kind: "update", path: "a.ts", expectedBeforeSha256: sha256Hex("stale\n"), content: "new\n" },
        { operationId: "op-missing", kind: "update", path: "gone.ts", expectedBeforeSha256: sha256Hex("x"), content: "new\n" },
        { operationId: "op-add-existing", kind: "add", path: "present.ts", expectedBeforeSha256: null, content: "new\n" },
        { operationId: "op-delete-missing", kind: "delete", path: "gone2.ts", expectedBeforeSha256: sha256Hex("x") },
    ]));
    assert.equal(result.ok, false);
    const byOp = new Map(result.errors.map(e => [e.operationId, e]));
    assert.equal(byOp.get("op-stale")?.code, "STALE_BEFORE_DIGEST");
    assert.equal(byOp.get("op-stale")?.expected, sha256Hex("stale\n"));
    assert.equal(byOp.get("op-stale")?.observed, actualHash);
    assert.equal(byOp.get("op-missing")?.code, "MISSING_FILE");
    assert.equal(byOp.get("op-add-existing")?.code, "TARGET_EXISTS");
    assert.equal(byOp.get("op-delete-missing")?.code, "MISSING_FILE");
});

test("preview rejects symlink escape through a directory junction", t => {
    const root = tempRoot();
    const outside = tempRoot();
    put(outside, "secret.ts", "outside\n");
    try {
        symlinkSync(outside, join(root, "link"), "junction");
    } catch (error) {
        t.skip(`cannot create a junction in this environment: ${String(error)}`);
        return;
    }
    const result = previewChangeSet(root, draft([
        { operationId: "op-link", kind: "add", path: "link/new.ts", expectedBeforeSha256: null, content: "x" },
    ]));
    assert.equal(result.ok, false);
    assert.ok(result.errors.some(e => e.code === "SYMLINK_ESCAPE" || e.code === "SYMLINK_COMPONENT"),
        result.errors.map(e => e.code).join(","));
    assert.equal(existsSync(join(outside, "new.ts")), false);
});

test("successful multi-file apply preserves exact bytes (BOM/CRLF/binary), adds nested and deletes", () => {
    const root = tempRoot();
    const bomCrlf = new Uint8Array([0xef, 0xbb, 0xbf, ...new TextEncoder().encode("line1\r\n中文\r\n")]);
    const binaryBefore = new Uint8Array([0x00, 0xff, 0x10, 0x80]);
    const binaryAfter = new Uint8Array([0x00, 0xff, 0x11, 0x81, 0x7e]);
    const beforeHash = put(root, "src/text.ts", bomCrlf);
    const binBeforeHash = put(root, "assets/blob.bin", binaryBefore);
    const deleteHash = put(root, "old.ts", "delete me\n");

    const newText = new TextEncoder().encode("line1\r\n修改\r\n");
    const expectedTextBytes = new Uint8Array([0xef, 0xbb, 0xbf, ...newText]);
    const frozen = freezeChangeSet(draft([
        { operationId: "op-update-text", kind: "update", path: "src/text.ts", expectedBeforeSha256: beforeHash, content: expectedTextBytes },
        { operationId: "op-update-bin", kind: "update", path: "assets/blob.bin", expectedBeforeSha256: binBeforeHash, content: binaryAfter },
        { operationId: "op-add-nested", kind: "add", path: "src/deep/new.ts", expectedBeforeSha256: null, content: "新文件\n" },
        { operationId: "op-delete", kind: "delete", path: "old.ts", expectedBeforeSha256: deleteHash },
    ]));
    const preview = previewChangeSet(root, {
        id: frozen.id,
        operations: frozen.operations.map(op => ({
            operationId: op.operationId, kind: op.kind, path: op.path,
            expectedBeforeSha256: op.expectedBeforeSha256,
            ...(op.contentBytes ? { content: op.contentBytes } : {}),
        })),
    });
    assert.equal(preview.ok, true);
    assert.equal(preview.previewHash, frozen.previewHash);

    const receipt = applyChangeSet(root, frozen, { operationId: "apply-ok-1" });
    assert.equal(receipt.state, "applied");
    assert.equal(receipt.operationId, "apply-ok-1");
    assert.equal(receipt.rolledBack, false);
    assert.deepEqual(bytesOf(root, "src/text.ts"), expectedTextBytes);
    assert.deepEqual(bytesOf(root, "assets/blob.bin"), binaryAfter);
    assert.equal(new TextDecoder().decode(bytesOf(root, "src/deep/new.ts")), "新文件\n");
    assert.equal(existsSync(join(root, "old.ts")), false);
    assert.equal(receipt.byOperationId["op-update-text"]?.outcome, "applied");
    assert.equal(receipt.byOperationId["op-delete"]?.intendedAfterSha256, null);
    assert.equal(receipt.byOperationId["op-delete"]?.observedSha256, null);
    assert.equal(existsSync(join(root, ".agent-changeset")), false);
});

test("frozen changeset is isolated from later caller mutation of draft bytes", () => {
    const root = tempRoot();
    const mutable = new TextEncoder().encode("original\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-add", kind: "add", path: "frozen.ts", expectedBeforeSha256: null, content: mutable },
    ]));
    mutable.fill(0x58);
    assert.equal(Object.isFrozen(frozen), true);
    assert.equal(Object.isFrozen(frozen.operations), true);
    const receipt = applyChangeSet(root, frozen);
    assert.equal(receipt.state, "applied");
    assert.equal(new TextDecoder().decode(bytesOf(root, "frozen.ts")), "original\n");
});

test("stale conflict at apply time writes nothing", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a-old\n");
    put(root, "b.ts", "b-old\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-a", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a-new\n" },
        { operationId: "op-b-add", kind: "add", path: "c.ts", expectedBeforeSha256: null, content: "c\n" },
    ]));
    put(root, "a.ts", "a-externally-changed\n");
    const snapshots = [treeBytes(root, "a.ts"), treeBytes(root, "b.ts"), treeBytes(root, "c.ts")];
    const receipt = applyChangeSet(root, frozen);
    assert.equal(receipt.state, "conflict");
    assert.equal(receipt.byOperationId["op-a"]?.outcome, "rejected");
    assert.deepEqual([treeBytes(root, "a.ts"), treeBytes(root, "b.ts"), treeBytes(root, "c.ts")], snapshots);
});

test("injected mid-apply failure deterministically rolls back to original bytes", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a-before\n");
    const hashB = put(root, "b.ts", "b-before\n");
    const hashDel = put(root, "del.ts", "del-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-a", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a-after\n" },
        { operationId: "op-add", kind: "add", path: "added.ts", expectedBeforeSha256: null, content: "added\n" },
        { operationId: "op-del", kind: "delete", path: "del.ts", expectedBeforeSha256: hashDel },
        { operationId: "op-b", kind: "update", path: "b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const receipt = applyChangeSet(root, frozen, {
        hooks: {
            beforeCommitFile(operation) {
                if (operation.operationId === "op-b") throw new ChangeSetInjectedFailure("boom at op-b");
            },
        },
    });
    assert.equal(receipt.state, "rolledBack");
    assert.equal(receipt.rolledBack, true);
    assert.equal(new TextDecoder().decode(bytesOf(root, "a.ts")), "a-before\n");
    assert.equal(existsSync(join(root, "added.ts")), false);
    assert.equal(new TextDecoder().decode(bytesOf(root, "del.ts")), "del-before\n");
    assert.equal(new TextDecoder().decode(bytesOf(root, "b.ts")), "b-before\n");
    assert.equal(receipt.byOperationId["op-a"]?.outcome, "restored");
    assert.equal(receipt.byOperationId["op-del"]?.outcome, "restored");
    assert.equal(receipt.byOperationId["op-b"]?.outcome, "failed");
});

test("injected failure with rollback disabled reports explicit partial and keeps committed bytes", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a-before\n");
    const hashB = put(root, "b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-a", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a-after\n" },
        { operationId: "op-b", kind: "update", path: "b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const receipt = applyChangeSet(root, frozen, {
        rollbackOnFailure: false,
        hooks: {
            beforeCommitFile(operation) {
                if (operation.operationId === "op-b") throw new ChangeSetInjectedFailure("stop at b");
            },
        },
    });
    assert.equal(receipt.state, "partial");
    assert.equal(receipt.rolledBack, false);
    assert.equal(new TextDecoder().decode(bytesOf(root, "a.ts")), "a-after\n");
    assert.equal(new TextDecoder().decode(bytesOf(root, "b.ts")), "b-before\n");
    assert.equal(receipt.byOperationId["op-a"]?.outcome, "applied");
});

test("resume after interruption applies the remainder without rewriting already committed files", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a-before\n");
    const hashB = put(root, "b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-a", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a-after\n" },
        { operationId: "op-b", kind: "update", path: "b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const interrupted = applyChangeSet(root, frozen, {
        hooks: {
            afterCommitFile(operation) {
                if (operation.operationId === "op-a") throw new ChangeSetInterruption("crash after a");
            },
        },
    });
    assert.equal(interrupted.state, "interrupted");
    assert.equal(new TextDecoder().decode(bytesOf(root, "a.ts")), "a-after\n");
    assert.equal(new TextDecoder().decode(bytesOf(root, "b.ts")), "b-before\n");

    const aStatBefore = statSync(join(root, "a.ts"), { bigint: true });
    const resumed = resumeChangeSet(root, frozen.id);
    assert.equal(resumed.state, "applied");
    assert.equal(resumed.resumed, true);
    assert.equal(resumed.byOperationId["op-a"]?.outcome, "alreadyApplied");
    assert.equal(resumed.byOperationId["op-b"]?.outcome, "applied");
    const aStatAfter = statSync(join(root, "a.ts"), { bigint: true });
    assert.equal(aStatAfter.ino, aStatBefore.ino);
    assert.equal(aStatAfter.mtimeNs, aStatBefore.mtimeNs);
    assert.equal(new TextDecoder().decode(bytesOf(root, "b.ts")), "b-after\n");
    // Journal 已终结清理：再次 resume 必须明确失败而非重放。
    assert.throws(() => resumeChangeSet(root, frozen.id), /journal not found/);
});

test("resume refuses to overwrite an externally modified pending file", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a-before\n");
    const hashB = put(root, "b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-a", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a-after\n" },
        { operationId: "op-b", kind: "update", path: "b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const interrupted = applyChangeSet(root, frozen, {
        hooks: {
            afterCommitFile(operation) {
                if (operation.operationId === "op-a") throw new ChangeSetInterruption("crash after a");
            },
        },
    });
    assert.equal(interrupted.state, "interrupted");
    put(root, "b.ts", "b-user-edit\n");

    const resumed = resumeChangeSet(root, frozen.id);
    assert.equal(resumed.state, "conflict");
    assert.equal(resumed.byOperationId["op-a"]?.outcome, "alreadyApplied");
    assert.equal(resumed.byOperationId["op-b"]?.outcome, "conflict");
    assert.equal(new TextDecoder().decode(bytesOf(root, "a.ts")), "a-after\n");
    assert.equal(new TextDecoder().decode(bytesOf(root, "b.ts")), "b-user-edit\n");
    assert.ok(lstatSync(join(root, ".agent-changeset")).isDirectory());
});

test("apply result is keyed by per-file operationId and failure names the failing operation", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a0\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-only", kind: "update", path: "a.ts", expectedBeforeSha256: hashA, content: "a1\n" },
    ]));
    const receipt = applyChangeSet(root, frozen, {
        hooks: {
            beforeCommitFile() { throw new Error("plain hook failure"); },
        },
    });
    assert.equal(receipt.state, "rolledBack");
    assert.equal(receipt.byOperationId["op-only"]?.outcome, "failed");
    assert.match(receipt.byOperationId["op-only"]?.error ?? "", /plain hook failure/);
    assert.equal(createHash("sha256").update("a0\n").digest("hex"), hashA);
    assert.equal(new TextDecoder().decode(bytesOf(root, "a.ts")), "a0\n");
});
