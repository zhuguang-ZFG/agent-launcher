import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { DocumentService, DocumentServiceError } from "../../../packages/workspace-service/src/documents/index.ts";

function sha(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function tempDir(prefix: string): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), prefix));
}

function bytes(...values: number[]): Uint8Array {
    return Uint8Array.from(values);
}

const IDS = {
    projectId: "11111111-1111-4111-8111-111111111111",
    worktreeId: "22222222-2222-4222-8222-222222222222",
};

test("BOM + CRLF text is preserved on unchanged save and line-ending convention preserved on edit", async (t) => {
    const dir = tempDir("embit-doc-bom-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const path = join(dir, "main.c");
    const original = Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from("int main(void) {\r\n    return 0;\r\n}\r\n", "utf8")]);
    writeFileSync(path, original);

    const svc = new DocumentService();
    const opened = svc.open({ ...IDS, rootRevision: 1, path });
    assert.equal(opened.byteFormat.encoding, "utf-8");
    assert.equal(opened.byteFormat.bom, "utf8");
    assert.equal(opened.byteFormat.newline, "crlf");
    assert.equal(opened.byteFormat.finalNewline, true);
    assert.equal(opened.text, "int main(void) {\r\n    return 0;\r\n}\r\n");

    const unchanged = await svc.save({ snapshot: opened });
    assert.deepEqual(readFileSync(path), original);
    assert.equal(unchanged.diskHash, sha(original));
    assert.equal(unchanged.dirty, false);

    const edited = svc.applyTextEdit(unchanged, "int main(void) {\r\n    return 42;\r\n}\r\n");
    assert.equal(edited.dirty, true);
    const saved = await svc.save({ snapshot: edited, text: edited.text });
    const savedBytes = readFileSync(path);
    assert.deepEqual(savedBytes.subarray(0, 3), Buffer.from([0xef, 0xbb, 0xbf]));
    assert.equal(savedBytes.includes(Buffer.from("\r\n")), true);
    assert.equal(savedBytes.includes(Buffer.from([0x0d, 0x0d, 0x0a])), false);
    assert.equal(Buffer.from(savedBytes).toString("utf8").includes("return 42;"), true);
    assert.equal(saved.byteFormat.bom, "utf8");
    assert.equal(saved.byteFormat.newline, "crlf");
    assert.equal(saved.bufferRevision, unchanged.bufferRevision + 1);
});

test("UTF-16LE BOM round-trips bytes and binary files round-trip without text edit", async (t) => {
    const dir = tempDir("embit-doc-utf16-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));

    const utf16Path = join(dir, "text.txt");
    const text = "Hello 世界\r\n";
    const utf16Bytes = Buffer.alloc(2 + text.length * 2);
    utf16Bytes[0] = 0xff; utf16Bytes[1] = 0xfe;
    for (let i = 0; i < text.length; i += 1) {
        const c = text.charCodeAt(i);
        utf16Bytes[2 + i * 2] = c & 0xff;
        utf16Bytes[2 + i * 2 + 1] = (c >> 8) & 0xff;
    }
    writeFileSync(utf16Path, utf16Bytes);

    const svc = new DocumentService();
    const openedUtf16 = svc.open({ ...IDS, rootRevision: 1, path: utf16Path });
    assert.equal(openedUtf16.byteFormat.encoding, "utf-16le");
    assert.equal(openedUtf16.byteFormat.bom, "utf16le");
    assert.equal(openedUtf16.text, text);
    const savedUtf16 = await svc.save({ snapshot: openedUtf16 });
    assert.deepEqual(readFileSync(utf16Path), utf16Bytes);
    assert.equal(savedUtf16.diskHash, sha(utf16Bytes));

    const editedUtf16 = svc.applyTextEdit(savedUtf16, "Hello 世界!\r\n");
    const savedEdited = await svc.save({ snapshot: editedUtf16, text: editedUtf16.text });
    const out = readFileSync(utf16Path);
    assert.equal(out[0], 0xff);
    assert.equal(out[1], 0xfe);
    // decode back
    const chars: string[] = [];
    for (let i = 2; i < out.length; i += 2) chars.push(String.fromCharCode(out[i]! | (out[i + 1]! << 8)));
    assert.equal(chars.join(""), "Hello 世界!\r\n");

    const binPath = join(dir, "blob.bin");
    const bin = bytes(0x00, 0x01, 0x02, 0xff, 0x10, 0x80, 0x81);
    writeFileSync(binPath, bin);
    const openedBin = svc.open({ ...IDS, rootRevision: 1, path: binPath });
    assert.equal(openedBin.text, undefined);
    await assert.rejects(async () => svc.applyTextEdit(openedBin, "nope"), (err: unknown) => err instanceof DocumentServiceError && err.code === "BinaryTextEdit");
    await assert.rejects(async () => svc.save({ snapshot: openedBin, text: "nope" }), (err: unknown) => err instanceof DocumentServiceError && err.code === "BinaryTextEdit");
    const binSaved = await svc.save({ snapshot: openedBin });
    assert.deepEqual(readFileSync(binPath), Buffer.from(bin));
    assert.equal(binSaved.diskHash, sha(bin));
});

test("stale external edit causes conflict and does not overwrite disk", async (t) => {
    const dir = tempDir("embit-doc-stale-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const path = join(dir, "notes.txt");
    writeFileSync(path, "one\n", "utf8");

    const svc = new DocumentService();
    const opened = svc.open({ ...IDS, rootRevision: 1, path });
    const edited = svc.applyTextEdit(opened, "two\n");

    // External change after open.
    writeFileSync(path, "external\n", "utf8");
    await assert.rejects(
        () => svc.save({ snapshot: edited, text: edited.text }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "StaleConflict",
    );
    assert.equal(readFileSync(path, "utf8"), "external\n");

    // Explicit force allows caller-resolved save.
    const forced = await svc.save({ snapshot: edited, text: edited.text, force: true });
    assert.equal(readFileSync(path, "utf8"), "two\n");
    assert.equal(forced.dirty, false);
});

test("case-only rename keeps document lineage and reopen from persisted state is safe", async (t) => {
    const dir = tempDir("embit-doc-rename-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const path = join(dir, "Readme.md");
    writeFileSync(path, "hello\n", "utf8");

    const svc = new DocumentService();
    const opened = svc.open({ ...IDS, rootRevision: 1, path });
    const renamedPath = join(dir, "README.md");

    // Simulate external case-only rename on disk.
    // On case-insensitive FS this may be same file; do a two-step to be safe.
    const temp = join(dir, "__tmp_rename__");
    writeFileSync(temp, readFileSync(path));
    rmSync(path, { force: true });
    writeFileSync(renamedPath, readFileSync(temp));
    rmSync(temp, { force: true });

    const rebound = svc.rebindRename({ snapshot: opened, nextPath: renamedPath });
    assert.equal(rebound.bufferId, opened.bufferId);
    assert.equal(rebound.bindingRevision, opened.bindingRevision + 1);
    assert.equal(rebound.bufferRevision, opened.bufferRevision);
    assert.equal(rebound.path, realpathSync.native(renamedPath));
    assert.equal(rebound.bindingState, "bound");

    const edited = svc.applyTextEdit(rebound, "hello world\n");
    const saved = await svc.save({ snapshot: edited, text: edited.text });
    assert.equal(readFileSync(renamedPath, "utf8"), "hello world\n");
    assert.equal(saved.bufferId, opened.bufferId);

    // Persisted reopen keeps lineage and bytes.
    const state = svc.exportState(saved);
    const svc2 = new DocumentService();
    const reopened = svc2.reopenPersisted(state);
    assert.equal(reopened.bufferId, saved.bufferId);
    assert.equal(reopened.bindingRevision, saved.bindingRevision);
    assert.equal(reopened.path, saved.path);
    assert.equal(reopened.text, "hello world\n");
    assert.equal(reopened.byteFormat.rawByteHash, saved.byteFormat.rawByteHash);
});

test("saveAs/rename refuses target conflicts and no silent overwrite", async (t) => {
    const dir = tempDir("embit-doc-conflict-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const aPath = join(dir, "a.txt");
    const bPath = join(dir, "b.txt");
    writeFileSync(aPath, "A\n", "utf8");
    writeFileSync(bPath, "B\n", "utf8");

    const svc = new DocumentService();
    const a = svc.open({ ...IDS, rootRevision: 1, path: aPath });
    const b = svc.open({ ...IDS, rootRevision: 1, path: bPath });

    // saveAs to existing file without explicit allow => refused.
    await assert.rejects(
        () => svc.saveAs({ snapshot: a, targetPath: bPath, text: "A2\n" }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetExists",
    );
    assert.equal(readFileSync(bPath, "utf8"), "B\n");

    const bExpected = { sha256: sha("B\n"), byteLength: Buffer.byteLength("B\n") };
    // Valid expected digest but target owned by other open document => ownership conflict.
    await assert.rejects(
        () => svc.saveAs({ snapshot: a, targetPath: bPath, text: "A2\n", expectedExistingTarget: bExpected }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "PathOwnershipConflict",
    );
    assert.equal(readFileSync(bPath, "utf8"), "B\n");

    // Existing unopened file: boolean-free explicit replacement requires exact digest and size.
    const ePath = join(dir, "e.txt");
    writeFileSync(ePath, "E\n", "utf8");
    const eExpected = { sha256: sha("E\n"), byteLength: Buffer.byteLength("E\n") };
    await assert.rejects(
        () => svc.saveAs({ snapshot: a, targetPath: ePath, text: "A4\n" }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetExists",
    );
    await assert.rejects(
        () => svc.saveAs({
            snapshot: a, targetPath: ePath, text: "A4\n",
            expectedExistingTarget: { sha256: sha("changed\n"), byteLength: eExpected.byteLength },
        }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetIdentityConflict",
    );
    await assert.rejects(
        () => svc.saveAs({
            snapshot: a, targetPath: ePath, text: "A4\n",
            expectedExistingTarget: { sha256: eExpected.sha256, byteLength: eExpected.byteLength + 1 },
        }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetIdentityConflict",
    );
    assert.equal(readFileSync(ePath, "utf8"), "E\n");
    const replaced = await svc.saveAs({
        snapshot: a, targetPath: ePath, text: "A4\n", expectedExistingTarget: eExpected,
    });
    assert.equal(replaced.bufferId, a.bufferId);
    assert.equal(readFileSync(ePath, "utf8"), "A4\n");
    assert.equal(readFileSync(aPath, "utf8"), "A\n");

    // Rebinding to a path owned by different doc is refused.
    const cPath = join(dir, "c.txt");
    writeFileSync(cPath, "C\n", "utf8");
    const c = svc.open({ ...IDS, rootRevision: 1, path: cPath });
    await assert.rejects(
        async () => svc.rebindRename({ snapshot: c, nextPath: b.path }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "PathOwnershipConflict",
    );

    // saveAs to absent target works and keeps lineage; stale expected token is rejected first.
    const dPath = join(dir, "d.txt");
    await assert.rejects(
        () => svc.saveAs({
            snapshot: replaced, targetPath: dPath, text: "A3\n",
            expectedExistingTarget: { sha256: sha("D\n"), byteLength: 2 },
        }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetIdentityConflict",
    );
    assert.equal(existsSync(dPath), false);
    const savedAs = await svc.saveAs({ snapshot: replaced, targetPath: dPath, text: "A3\n" });
    assert.equal(savedAs.bufferId, a.bufferId);
    assert.equal(readFileSync(dPath, "utf8"), "A3\n");
    assert.equal(existsSync(aPath), true, "original file remains untouched by saveAs");
});

test("saveAs rejects target changes between validation and commit", async (t) => {
    const dir = tempDir("embit-doc-toctou-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const basePath = join(dir, "base.txt");
    const existingPath = join(dir, "existing.txt");
    const newPath = join(dir, "new.txt");
    writeFileSync(basePath, "B\n", "utf8");
    writeFileSync(existingPath, "E\n", "utf8");
    const svc = new DocumentService();
    const doc = svc.open({ ...IDS, rootRevision: 1, path: basePath });

    await assert.rejects(
        () => svc.saveAs({
            snapshot: doc, targetPath: existingPath, text: "REPLACED\n",
            expectedExistingTarget: { sha256: sha("E\n"), byteLength: Buffer.byteLength("E\n") },
            beforeCommit: () => { writeFileSync(existingPath, "TAMPERED\n", "utf8"); },
        }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetIdentityConflict",
    );
    assert.equal(readFileSync(existingPath, "utf8"), "TAMPERED\n");

    await assert.rejects(
        () => svc.saveAs({
            snapshot: doc, targetPath: newPath, text: "REPLACED\n",
            beforeCommit: () => { writeFileSync(newPath, "APPEARED\n", "utf8"); },
        }),
        (err: unknown) => err instanceof DocumentServiceError && err.code === "TargetIdentityConflict",
    );
    assert.equal(readFileSync(newPath, "utf8"), "APPEARED\n");
    assert.equal(readFileSync(basePath, "utf8"), "B\n");
    assert.deepEqual(readdirSync(dir).filter((name) => name.includes(".tmp-")), []);
});

test("atomic write failure via injected hook leaves original bytes intact", async (t) => {
    const dir = tempDir("embit-doc-atomic-");
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const path = join(dir, "atomic.txt");
    const original = "original\n";
    writeFileSync(path, original, "utf8");

    const svc = new DocumentService();
    const opened = svc.open({ ...IDS, rootRevision: 1, path });
    const edited = svc.applyTextEdit(opened, "changed\n");

    await assert.rejects(
        () => svc.save({
            snapshot: edited,
            text: edited.text,
            beforeCommit: (tempPath) => {
                // Simulate failure after temp file is written but before rename.
                assert.equal(existsSync(tempPath), true);
                throw new Error("injected commit failure");
            },
        }),
        /injected commit failure/,
    );

    assert.equal(readFileSync(path, "utf8"), original);
    // No temp files left behind.
    const leftovers = (await import("node:fs")).readdirSync(dir).filter((name: string) => name.includes(".tmp-"));
    assert.deepEqual(leftovers, []);
});
