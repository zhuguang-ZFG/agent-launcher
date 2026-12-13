// F09 只读工具：根限定、凭据排除、编码/截断/行范围、读取中变更与 inspect 上限。

import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import { createProjectTools } from "../../../packages/agent-runtime/src/main.ts";
import { inspectTool } from "../../../packages/agent-runtime/src/tools/inspect.ts";
import { readTool } from "../../../packages/agent-runtime/src/tools/read.ts";

function tempDir(t: TestContext): { root: string; project: string; outside: string } {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-read-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const project = join(root, "project");
    const outside = join(root, "outside");
    mkdirSync(project);
    mkdirSync(outside);
    return { root, project, outside };
}

function errorCodeOf(action: () => unknown, code: string): void {
    assert.throws(action, (error: unknown) => error instanceof ContractError && error.code === code);
}

function write(project: string, relativePath: string, data: string | Buffer): string {
    const target = join(project, relativePath);
    mkdirSync(join(target, ".."), { recursive: true });
    writeFileSync(target, data);
    return target;
}

test("read-tool confinement rejects traversal and absolute outside paths", (t) => {
    const { project, outside } = tempDir(t);
    write(project, "hello.txt", "hello\n");
    write(outside, "secret.txt", "outside secret\n");
    errorCodeOf(() => readTool(project, { path: "../outside/secret.txt" }), "PermissionDenied");
    errorCodeOf(() => readTool(project, { path: "nested/../../outside/secret.txt" }), "PermissionDenied");
    errorCodeOf(() => readTool(project, { path: join(outside, "secret.txt") }), "PermissionDenied");
    errorCodeOf(() => readTool(project, { path: join(outside, "missing.txt") }), "PermissionDenied");
    assert.equal(readTool(project, { path: join(project, "hello.txt") }).text, "hello\n");
    assert.equal(readTool(project, { path: "hello.txt" }).text, "hello\n");
});

test("read-tool symlink escape is denied when symlinks are creatable", (t) => {
    const { project, outside } = tempDir(t);
    write(project, "hello.txt", "hello\n");
    write(outside, "secret.txt", "outside secret\n");
    try {
        symlinkSync(join(outside, "secret.txt"), join(project, "escape.txt"), "file");
    } catch (error) {
        const code = (error as { code?: string }).code;
        if (code === "EPERM" || code === "EACCES" || code === "ENOTSUP") {
            t.skip(`file symlinks unavailable: ${code}`);
            return;
        }
        throw error;
    }
    errorCodeOf(() => readTool(project, { path: "escape.txt" }), "PermissionDenied");
    write(project, ".env", "secret\n");
    symlinkSync(join(project, ".env"), join(project, "env-link.txt"), "file");
    errorCodeOf(() => readTool(project, { path: "env-link.txt" }), "PermissionDenied");
});

test("read-tool junction escape is denied when junctions are creatable", (t) => {
    const { project, outside } = tempDir(t);
    write(outside, "secret.txt", "outside secret\n");
    try {
        symlinkSync(outside, join(project, "escape-dir"), "junction");
    } catch (error) {
        const code = (error as { code?: string }).code;
        if (code === "EPERM" || code === "EACCES" || code === "ENOTSUP") {
            t.skip(`junctions unavailable: ${code}`);
            return;
        }
        throw error;
    }
    errorCodeOf(() => readTool(project, { path: "escape-dir/secret.txt" }), "PermissionDenied");
    errorCodeOf(() => inspectTool(project, { path: "escape-dir" }), "PermissionDenied");
});

test("read-tool and inspect exclude credential names", (t) => {
    const { project } = tempDir(t);
    const names = [
        ".env", ".env.local", "nested/.env.production", "key.pem", "server.key", "cert.pfx",
        "id_rsa", "id_rsa.pub", ".git-credentials", "secrets.json", "nested/secrets.yaml",
    ];
    for (const name of names) {
        write(project, name, "credential\n");
        errorCodeOf(() => readTool(project, { path: name }), "PermissionDenied");
        errorCodeOf(() => inspectTool(project, { path: name }), "PermissionDenied");
    }
});

test("read-tool decodes BOM formats and GBK fallback", (t) => {
    const { project } = tempDir(t);
    write(project, "utf8-bom.txt", Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from("bom text", "utf8")]));
    const utf8 = readTool(project, { path: "utf8-bom.txt" });
    assert.equal(utf8.byteFormat, "utf-8");
    assert.equal(utf8.text, "bom text");

    const utf16Text = "你好\r\nsecond";
    const utf16le = Buffer.from(utf16Text, "utf16le");
    write(project, "utf16le.txt", Buffer.concat([Buffer.from([0xff, 0xfe]), utf16le]));
    const le = readTool(project, { path: "utf16le.txt" });
    assert.equal(le.byteFormat, "utf-16le");
    assert.equal(le.text, utf16Text);

    const beBody = Buffer.alloc(utf16le.length);
    for (let index = 0; index + 1 < utf16le.length; index += 2) {
        beBody[index] = utf16le[index + 1];
        beBody[index + 1] = utf16le[index];
    }
    write(project, "utf16be.txt", Buffer.concat([Buffer.from([0xfe, 0xff]), beBody]));
    const be = readTool(project, { path: "utf16be.txt" });
    assert.equal(be.byteFormat, "utf-16be");
    assert.equal(be.text, utf16Text);

    write(project, "gbk.txt", Buffer.from([0xc4, 0xe3, 0xba, 0xc3]));
    const gbk = readTool(project, { path: "gbk.txt" });
    assert.equal(gbk.byteFormat, "gbk");
    assert.equal(gbk.text, "你好");

    write(project, "plain.txt", "plain ascii\n");
    assert.equal(readTool(project, { path: "plain.txt" }).byteFormat, "utf-8");
});

function assertWellFormed(text: string): void {
    for (let index = 0; index < text.length; index++) {
        const code = text.charCodeAt(index);
        if (code >= 0xd800 && code <= 0xdbff) {
            const next = text.charCodeAt(index + 1);
            assert.ok(next >= 0xdc00 && next <= 0xdfff, "a high surrogate must be followed by a low surrogate");
            index++;
        } else {
            assert.ok(code < 0xdc00 || code > 0xdfff, "a lone low surrogate is not allowed");
        }
    }
}

test("read-tool truncates at 64KiB without splitting code points or combining marks", (t) => {
    const { project } = tempDir(t);
    write(project, "emoji.txt", "A" + "😀".repeat(20000));
    const emoji = readTool(project, { path: "emoji.txt" });
    assert.equal(emoji.truncated, true);
    assert.equal(emoji.byteLength, 80001);
    assert.equal(emoji.text, "A" + "😀".repeat(16383));
    assertWellFormed(emoji.text);
    assert.ok(Buffer.byteLength(emoji.text, "utf8") <= 65536);
    assert.match(emoji.truncationNote ?? "", /65536/u);

    write(project, "combining.txt", "e\u0301".repeat(30000));
    const combining = readTool(project, { path: "combining.txt" });
    assert.equal(combining.truncated, true);
    assert.equal(combining.text, "e\u0301".repeat(21845));
    assert.equal(combining.text.endsWith("\u0301"), true);

    write(project, "exact.txt", "x".repeat(65536));
    const exact = readTool(project, { path: "exact.txt" });
    assert.equal(exact.truncated, false);
    write(project, "over.txt", "x".repeat(65537));
    const over = readTool(project, { path: "over.txt" });
    assert.equal(over.truncated, true);
    assert.equal(over.text.length, 65536);
});

test("read-tool applies line ranges and validates bounds", (t) => {
    const { project } = tempDir(t);
    write(project, "lines.txt", "one\ntwo\nthree\nfour\n");
    const range = readTool(project, { path: "lines.txt", startLine: 2, endLine: 3 });
    assert.equal(range.text, "two\nthree");
    assert.equal(range.startLine, 2);
    assert.equal(range.endLine, 3);
    assert.equal(range.lineCount, 5);
    const tail = readTool(project, { path: "lines.txt", startLine: 4 });
    assert.equal(tail.text, "four\n");
    const clamped = readTool(project, { path: "lines.txt", startLine: 10, endLine: 20 });
    assert.equal(clamped.text, "");
    errorCodeOf(() => readTool(project, { path: "lines.txt", startLine: 3, endLine: 2 }), "InvalidInput");
    errorCodeOf(() => readTool(project, { path: "lines.txt", startLine: 0 }), "InvalidInput");
});

test("read-tool retries a changed file once and fails when it stays unstable", (t) => {
    const { project } = tempDir(t);
    const target = write(project, "changing.txt", "original\n");
    const attempts: number[] = [];
    const result = readTool(project, { path: "changing.txt" }, {
        afterStat: (_realPath, attempt) => {
            attempts.push(attempt);
            if (attempt === 1) writeFileSync(target, "changed content\n");
        },
    });
    assert.deepEqual(attempts, [1, 2]);
    assert.equal(result.text, "changed content\n");

    const unstableAttempts: number[] = [];
    errorCodeOf(() => readTool(project, { path: "changing.txt" }, {
        afterStat: (_realPath, attempt) => {
            unstableAttempts.push(attempt);
            writeFileSync(target, "growing content ".repeat(attempt + 1));
        },
    }), "SourceChanged");
    assert.deepEqual(unstableAttempts, [1, 2]);
});

test("inspect-tool returns metadata and caps directory entries at 200", (t) => {
    const { project, outside } = tempDir(t);
    for (let index = 0; index < 250; index++) {
        write(project, `many/file-${String(index).padStart(3, "0")}.txt`, `entry ${index}`);
    }
    const listing = inspectTool(project, { path: "many" });
    assert.equal(listing.kind, "directory");
    assert.equal(listing.entries?.length, 200);
    assert.equal(listing.entriesTruncated, true);
    assert.deepEqual(
        listing.entries?.slice(0, 3).map(entry => entry.name),
        ["file-000.txt", "file-001.txt", "file-002.txt"],
    );
    const file = inspectTool(project, { path: "many/file-000.txt" });
    assert.equal(file.kind, "file");
    assert.equal(file.size, "entry 0".length);
    assert.equal(file.entries, undefined);
    errorCodeOf(() => inspectTool(project, { path: "../outside" }), "PermissionDenied");
    errorCodeOf(() => inspectTool(project, { path: outside }), "PermissionDenied");
});

test("SDK tool wrappers pass through toolCallId and map errors", async (t) => {
    const { project } = tempDir(t);
    write(project, "hello.txt", "hello world\n");
    const tools = createProjectTools(project);
    assert.deepEqual(tools.map(tool => tool.name), ["project_inspect", "project_read", "firmware_inspect"]);
    assert.ok(tools.every(tool => /^[A-Za-z0-9_-]+$/u.test(tool.name)),
        "provider tool names must only use [A-Za-z0-9_-]");
    const read = tools.find(tool => tool.name === "project_read");
    const inspect = tools.find(tool => tool.name === "project_inspect");
    assert.ok(read);
    assert.ok(inspect);

    const readResult = await read.execute("call-read-1", { path: "hello.txt" }, undefined, undefined, {}) as {
        content: Array<{ text: string }>;
        details: { toolCallId: string; byteFormat: string; truncated: boolean };
    };
    assert.equal(readResult.details.toolCallId, "call-read-1");
    assert.equal(readResult.details.byteFormat, "utf-8");
    assert.equal(readResult.details.truncated, false);
    assert.match(readResult.content[0].text, /hello world/u);
    assert.match(readResult.content[0].text, /call-read-1/u);

    const inspectResult = await inspect.execute("call-inspect-1", { path: "." }, undefined, undefined, {}) as {
        details: { toolCallId: string; kind: string };
    };
    assert.equal(inspectResult.details.toolCallId, "call-inspect-1");
    assert.equal(inspectResult.details.kind, "directory");

    const denied = await read.execute("call-read-2", { path: "../outside.txt" }, undefined, undefined, {}) as {
        isError: boolean;
        details: { toolCallId: string; code: string };
    };
    assert.equal(denied.isError, true);
    assert.equal(denied.details.toolCallId, "call-read-2");
    assert.equal(denied.details.code, "PermissionDenied");
});
