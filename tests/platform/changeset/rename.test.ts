// E02 rename 增量：成功改名（跨目录、字节不变）、仅大小写改名、碰撞/重复/穿越拒绝、
// 批次回滚与中断续办；改名绝不覆盖既有文件。
import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { existsSync, mkdtempSync, mkdirSync, readFileSync, readdirSync, realpathSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import {
    ChangeSetInjectedFailure, ChangeSetInterruption, applyChangeSet, freezeChangeSet,
    previewChangeSet, resumeChangeSet, sha256Hex,
    type ChangeSetDraft,
} from "../../../packages/workspace-service/src/changeset/index.ts";

function tempRoot(): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-E02-rename-"));
}

function put(root: string, relative: string, bytes: Uint8Array | string): string {
    const absolute = join(root, ...relative.split("/"));
    mkdirSync(join(absolute, ".."), { recursive: true });
    writeFileSync(absolute, bytes);
    return sha256Hex(bytes instanceof Uint8Array ? bytes : new TextEncoder().encode(bytes));
}

function text(root: string, relative: string): string {
    return new TextDecoder().decode(readFileSync(join(root, ...relative.split("/"))));
}

function draft(operations: ChangeSetDraft["operations"]): ChangeSetDraft {
    return { id: `cs-${randomUUID()}`, operations };
}

function listing(root: string, relativeDir: string): string[] {
    return readdirSync(join(root, ...relativeDir.split("/")));
}

test("successful rename across directories preserves exact bytes and removes the source", () => {
    const root = tempRoot();
    const binary = new Uint8Array([0xef, 0xbb, 0xbf, 0x00, 0xff, 0x61]);
    const hash = put(root, "src/old-name.bin", binary);
    const frozen = freezeChangeSet(draft([
        { operationId: "op-rename", kind: "rename", path: "src/old-name.bin", destination: "lib/deep/new-name.bin", expectedBeforeSha256: hash },
    ]));
    const preview = previewChangeSet(root, {
        id: frozen.id,
        operations: [{ operationId: "op-rename", kind: "rename", path: "src/old-name.bin", destination: "lib/deep/new-name.bin", expectedBeforeSha256: hash }],
    });
    assert.equal(preview.ok, true, preview.errors.map(e => e.code).join(","));

    const receipt = applyChangeSet(root, frozen, { operationId: "apply-rename-1" });
    assert.equal(receipt.state, "applied");
    assert.equal(receipt.byOperationId["op-rename"]?.outcome, "applied");
    assert.equal(receipt.byOperationId["op-rename"]?.destination, "lib/deep/new-name.bin");
    assert.equal(receipt.byOperationId["op-rename"]?.intendedAfterSha256, hash);
    assert.deepEqual(new Uint8Array(readFileSync(join(root, "lib/deep/new-name.bin"))), binary);
    assert.equal(existsSync(join(root, "src/old-name.bin")), false);
});

test("case-only rename lands with the exact new casing and identical bytes", () => {
    const root = tempRoot();
    const hash = put(root, "src/Thing.ts", "case content\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-case", kind: "rename", path: "src/Thing.ts", destination: "src/thing.ts", renameMode: "case-only", expectedBeforeSha256: hash },
    ]));
    const receipt = applyChangeSet(root, frozen);
    assert.equal(receipt.state, "applied", JSON.stringify(receipt.byOperationId));
    assert.deepEqual(listing(root, "src"), ["thing.ts"]);
    assert.equal(text(root, "src/thing.ts"), "case content\n");
});

test("rename preview rejects collisions, duplicate source/destination claims and traversal destinations", () => {
    const root = tempRoot();
    const hashA = put(root, "a.ts", "a\n");
    const hashB = put(root, "b.ts", "b\n");
    put(root, "taken.ts", "taken\n");

    const collisions = previewChangeSet(root, draft([
        { operationId: "op-collide", kind: "rename", path: "a.ts", destination: "taken.ts", expectedBeforeSha256: hashA },
        { operationId: "op-missing-src", kind: "rename", path: "nope.ts", destination: "free.ts", expectedBeforeSha256: sha256Hex("x") },
        { operationId: "op-stale-src", kind: "rename", path: "b.ts", destination: "b2.ts", expectedBeforeSha256: sha256Hex("stale") },
    ]));
    assert.equal(collisions.ok, false);
    const byOp = new Map(collisions.errors.map(e => [e.operationId, e]));
    assert.equal(byOp.get("op-collide")?.code, "DESTINATION_EXISTS");
    assert.equal(byOp.get("op-collide")?.path, "taken.ts");
    assert.equal(byOp.get("op-missing-src")?.code, "MISSING_FILE");
    assert.equal(byOp.get("op-stale-src")?.code, "STALE_BEFORE_DIGEST");

    const duplicates = previewChangeSet(root, draft([
        { operationId: "op-one", kind: "rename", path: "a.ts", destination: "shared.ts", expectedBeforeSha256: hashA },
        { operationId: "op-two", kind: "rename", path: "b.ts", destination: "shared.ts", expectedBeforeSha256: hashB },
        { operationId: "op-three", kind: "rename", path: "taken.ts", destination: "a.ts", expectedBeforeSha256: sha256Hex("taken\n") },
        { operationId: "op-four", kind: "rename", path: "b.ts", destination: "../escape.ts", expectedBeforeSha256: hashB },
    ]));
    assert.equal(duplicates.ok, false);
    const dupCodes = duplicates.errors.map(e => `${e.operationId}:${e.code}`);
    assert.ok(dupCodes.some(entry => entry.startsWith("op-two:") && entry.endsWith("PATH_DUPLICATE")), dupCodes.join(","));
    assert.ok(dupCodes.some(entry => entry.startsWith("op-three:") && entry.endsWith("PATH_DUPLICATE")), dupCodes.join(","));
    assert.ok(duplicates.errors.some(e => e.operationId === "op-four" && e.code === "PATH_TRAVERSAL"), dupCodes.join(","));

    // 预览零写入：既有文件与目标状态不变。
    assert.equal(text(root, "a.ts"), "a\n");
    assert.equal(text(root, "b.ts"), "b\n");
    assert.equal(text(root, "taken.ts"), "taken\n");
    assert.equal(existsSync(join(root, "shared.ts")), false);
});

test("case-only rename must be declared and content-carrying rename is rejected structurally", () => {
    const root = tempRoot();
    const hash = put(root, "Foo.ts", "x\n");
    const undeclared = previewChangeSet(root, draft([
        { operationId: "op-undeclared", kind: "rename", path: "Foo.ts", destination: "foo.ts", expectedBeforeSha256: hash },
    ]));
    assert.equal(undeclared.ok, false);
    assert.ok(undeclared.errors.some(e => e.code === "RENAME_MODE_REQUIRED"));

    assert.throws(() => freezeChangeSet(draft([
        { operationId: "op-content", kind: "rename", path: "Foo.ts", destination: "bar.ts", expectedBeforeSha256: hash, content: "new\n" },
    ])), /CONTENT_FORBIDDEN/);
    assert.throws(() => freezeChangeSet(draft([
        { operationId: "op-same", kind: "rename", path: "Foo.ts", destination: "Foo.ts", expectedBeforeSha256: hash },
    ])), /DESTINATION_SAME_AS_SOURCE/);
});

test("injected failure rolls a rename batch back to the original paths and bytes", () => {
    const root = tempRoot();
    const hashA = put(root, "src/a.ts", "a-before\n");
    const hashB = put(root, "src/b.ts", "b-before\n");
    const hashC = put(root, "src/c.ts", "c-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-rename-a", kind: "rename", path: "src/a.ts", destination: "src/a-renamed.ts", expectedBeforeSha256: hashA },
        { operationId: "op-case-b", kind: "rename", path: "src/b.ts", destination: "src/B.ts", renameMode: "case-only", expectedBeforeSha256: hashB },
        { operationId: "op-update-c", kind: "update", path: "src/c.ts", expectedBeforeSha256: hashC, content: "c-after\n" },
    ]));
    const receipt = applyChangeSet(root, frozen, {
        hooks: {
            beforeCommitFile(operation) {
                if (operation.operationId === "op-update-c") throw new ChangeSetInjectedFailure("fail at c");
            },
        },
    });
    assert.equal(receipt.state, "rolledBack");
    assert.equal(receipt.byOperationId["op-rename-a"]?.outcome, "restored");
    assert.equal(receipt.byOperationId["op-case-b"]?.outcome, "restored");
    assert.equal(text(root, "src/a.ts"), "a-before\n");
    assert.equal(text(root, "src/c.ts"), "c-before\n");
    // 大小写回滚后精确 casing 恢复，且无中间名残留。
    assert.deepEqual(listing(root, "src").sort(), ["a.ts", "b.ts", "c.ts"]);
});

test("resume after interruption completes a rename batch without redoing the committed rename", () => {
    const root = tempRoot();
    const hashA = put(root, "src/a.ts", "a-before\n");
    const hashB = put(root, "src/b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-rename-a", kind: "rename", path: "src/a.ts", destination: "lib/a-renamed.ts", expectedBeforeSha256: hashA },
        { operationId: "op-update-b", kind: "update", path: "src/b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const interrupted = applyChangeSet(root, frozen, {
        hooks: {
            afterCommitFile(operation) {
                if (operation.operationId === "op-rename-a") throw new ChangeSetInterruption("crash after rename");
            },
        },
    });
    assert.equal(interrupted.state, "interrupted");
    assert.equal(existsSync(join(root, "src/a.ts")), false);
    assert.equal(text(root, "lib/a-renamed.ts"), "a-before\n");
    assert.equal(text(root, "src/b.ts"), "b-before\n");

    const destStat = statSync(join(root, "lib/a-renamed.ts"), { bigint: true });
    const resumed = resumeChangeSet(root, frozen.id);
    assert.equal(resumed.state, "applied");
    assert.equal(resumed.byOperationId["op-rename-a"]?.outcome, "alreadyApplied");
    assert.equal(resumed.byOperationId["op-update-b"]?.outcome, "applied");
    const destStatAfter = statSync(join(root, "lib/a-renamed.ts"), { bigint: true });
    assert.equal(destStatAfter.ino, destStat.ino);
    assert.equal(destStatAfter.mtimeNs, destStat.mtimeNs);
    assert.equal(text(root, "src/b.ts"), "b-after\n");
});

test("resume reports conflict instead of overwriting an externally modified rename source", () => {
    const root = tempRoot();
    const hashA = put(root, "src/a.ts", "a-before\n");
    const hashB = put(root, "src/b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-update-b", kind: "update", path: "src/b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
        { operationId: "op-rename-a", kind: "rename", path: "src/a.ts", destination: "src/a-renamed.ts", expectedBeforeSha256: hashA },
    ]));
    const interrupted = applyChangeSet(root, frozen, {
        hooks: {
            afterCommitFile(operation) {
                if (operation.operationId === "op-update-b") throw new ChangeSetInterruption("crash before rename");
            },
        },
    });
    assert.equal(interrupted.state, "interrupted");
    put(root, "src/a.ts", "a-user-edit\n");

    const resumed = resumeChangeSet(root, frozen.id);
    assert.equal(resumed.state, "conflict");
    assert.equal(resumed.byOperationId["op-update-b"]?.outcome, "alreadyApplied");
    assert.equal(resumed.byOperationId["op-rename-a"]?.outcome, "conflict");
    assert.equal(text(root, "src/a.ts"), "a-user-edit\n");
    assert.equal(existsSync(join(root, "src/a-renamed.ts")), false);
});

test("resume reports conflict instead of overwriting an externally modified rename destination", () => {
    const root = tempRoot();
    const hashA = put(root, "src/a.ts", "a-before\n");
    const hashB = put(root, "src/b.ts", "b-before\n");
    const frozen = freezeChangeSet(draft([
        { operationId: "op-rename-a", kind: "rename", path: "src/a.ts", destination: "src/a-renamed.ts", expectedBeforeSha256: hashA },
        { operationId: "op-update-b", kind: "update", path: "src/b.ts", expectedBeforeSha256: hashB, content: "b-after\n" },
    ]));
    const interrupted = applyChangeSet(root, frozen, {
        hooks: {
            afterCommitFile(operation) {
                if (operation.operationId === "op-rename-a") throw new ChangeSetInterruption("crash after rename");
            },
        },
    });
    assert.equal(interrupted.state, "interrupted");
    put(root, "src/a-renamed.ts", "dest-user-edit\n");

    const resumed = resumeChangeSet(root, frozen.id);
    assert.equal(resumed.state, "conflict");
    assert.equal(resumed.byOperationId["op-rename-a"]?.outcome, "conflict");
    assert.equal(text(root, "src/a-renamed.ts"), "dest-user-edit\n");
    assert.equal(existsSync(join(root, "src/a.ts")), false);
    assert.equal(text(root, "src/b.ts"), "b-before\n");
});
