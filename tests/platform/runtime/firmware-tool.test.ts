// F09 firmware.inspect：根内固件探查返回结构化事实+字节级 provenance；超限/逃逸/未知格式为结构化错误。

import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { createProjectTools } from "../../../packages/agent-runtime/src/main.ts";
import { FIRMWARE_INSPECT_TIMEOUT_MS, inspectFirmwareTool } from "../../../packages/agent-runtime/src/tools/firmware-inspect.ts";
import { MAX_FIRMWARE_BYTES } from "../../../packages/embedded-tools/src/index.ts";

function tempDir(t: TestContext): { root: string; project: string; outside: string } {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-fw-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const project = join(root, "project");
    const outside = join(root, "outside");
    mkdirSync(project);
    mkdirSync(outside);
    return { root, project, outside };
}

function write(project: string, relativePath: string, data: string | Buffer | Uint8Array): string {
    const target = join(project, relativePath);
    mkdirSync(join(target, ".."), { recursive: true });
    writeFileSync(target, data);
    return target;
}

function sha256Hex(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

/** Minimal ELF32 LE, ARM, ET_EXEC, one PT_LOAD segment covering the whole file. */
function minimalElf32(): Buffer {
    const buf = Buffer.alloc(84, 0);
    // ident
    Buffer.from([0x7f, 0x45, 0x4c, 0x46, 0x01, 0x01, 0x01, 0x00]).copy(buf, 0);
    // type ET_EXEC=2, machine ARM=40
    buf.writeUInt16LE(2, 16);
    buf.writeUInt16LE(40, 18);
    // version
    buf.writeUInt32LE(1, 20);
    // entry
    buf.writeUInt32LE(0x1000, 24);
    // phoff
    buf.writeUInt32LE(52, 28);
    // shoff
    buf.writeUInt32LE(0, 32);
    // flags
    buf.writeUInt32LE(0, 36);
    // ehsize, phentsize, phnum, shentsize, shnum, shstrndx
    buf.writeUInt16LE(52, 40);
    buf.writeUInt16LE(32, 42);
    buf.writeUInt16LE(1, 44);
    buf.writeUInt16LE(40, 46);
    buf.writeUInt16LE(0, 48);
    buf.writeUInt16LE(0, 50);
    // program header (PT_LOAD)
    buf.writeUInt32LE(1, 52);      // type
    buf.writeUInt32LE(0, 56);      // offset
    buf.writeUInt32LE(0, 60);      // vaddr
    buf.writeUInt32LE(0, 64);      // paddr
    buf.writeUInt32LE(84, 68);     // filesz
    buf.writeUInt32LE(84, 72);     // memsz
    buf.writeUInt32LE(5, 76);      // flags PF_R|PF_X
    buf.writeUInt32LE(0x1000, 80); // align
    return buf;
}

test("firmware_inspect returns ELF facts and byte provenance", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);

    const raw = await inspectFirmwareTool(project, { path: "fw/app.elf" });
    if ("error" in raw) {
        assert.fail(`unexpected error: ${raw.error.code}: ${raw.error.message}`);
    }
    const result = raw as import("../../../packages/agent-runtime/src/tools/firmware-inspect.ts").FirmwareInspectToolResult;
    assert.equal(result.format, "elf");
    if (result.format !== "elf") {
        assert.fail(`expected elf, got ${String((result as { format?: unknown }).format)}`);
    }
    assert.equal(result.fileBytes, bytes.byteLength);
    assert.equal(result.bitness, 32);
    assert.equal(result.endianness, "little");
    assert.equal(result.machine, 40);
    assert.equal(result.entryPoint, "0x1000");
    assert.equal(result.sectionCount, 0);
    assert.equal(result.loadSegments.length, 1);
    assert.equal(result.loadSegments[0].fileSize, 84);
    assert.equal(result.loadSegments[0].memorySize, "0x54");
    assert.deepEqual(result.provenance, {
        sha256: sha256Hex(bytes),
        sizeBytes: bytes.byteLength,
        path: "fw/app.elf",
    });
});

test("firmware_inspect tool wrapper returns structured facts with toolCallId", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "app.elf", bytes);
    const tools = createProjectTools(project);
    const tool = tools.find(entry => entry.name === "firmware_inspect");
    assert.ok(tool, "firmware_inspect tool registered");
    assert.deepEqual(tools.map(entry => entry.name), ["project_inspect", "project_read", "firmware_inspect"]);

    const out = await tool.execute("call-fw-1", { path: "app.elf" }, undefined, undefined, {}) as {
        isError?: boolean;
        details: { toolCallId: string; format: string; provenance: { sha256: string; sizeBytes: number; path: string } };
        structuredContent: { toolCallId: string; provenance: { sha256: string } };
    };
    assert.notEqual(out.isError, true);
    assert.equal(out.details.toolCallId, "call-fw-1");
    assert.equal(out.details.format, "elf");
    assert.equal(out.details.provenance.sha256, sha256Hex(bytes));
    assert.equal(out.details.provenance.sizeBytes, bytes.byteLength);
    assert.equal(out.details.provenance.path, "app.elf");
    assert.equal(out.structuredContent.toolCallId, "call-fw-1");
});

test("firmware_inspect rejects oversize with FirmwareTooLarge", async (t) => {
    const { project } = tempDir(t);
    // Create a sparse-ish large buffer marker by writing a file just over limit is expensive;
    // instead test the boundary via direct call with a crafted oversized buffer written to disk.
    // 16MiB+1 is 16,777,217 bytes - write once.
    const big = Buffer.alloc(MAX_FIRMWARE_BYTES + 1, 0);
    // Make it look like ELF so format detection wouldn't be the reason.
    big[0] = 0x7f; big[1] = 0x45; big[2] = 0x4c; big[3] = 0x46;
    write(project, "big.elf", big);

    const result = await inspectFirmwareTool(project, { path: "big.elf" });
    assert.ok("error" in result);
    assert.equal(result.error.code, "FirmwareTooLarge");
});

test("firmware_inspect rejects path escape", async (t) => {
    const { project, outside } = tempDir(t);
    write(outside, "secret.bin", minimalElf32());
    const result = await inspectFirmwareTool(project, { path: "../outside/secret.bin" });
    assert.ok("error" in result);
    assert.equal(result.error.code, "PermissionDenied");
});

test("firmware_inspect returns structured error for unknown format", async (t) => {
    const { project } = tempDir(t);
    write(project, "random.bin", Buffer.from([0x00, 0x01, 0x02, 0x03, 0x04]));
    const result = await inspectFirmwareTool(project, { path: "random.bin" });
    assert.ok("error" in result);
    assert.equal(result.error.code, "UnsupportedFirmware");
    // provenance present when bytes were read
    assert.ok(result.provenance);
    assert.equal(result.provenance?.path, "random.bin");
    assert.equal(result.provenance?.sizeBytes, 5);
});

test("firmware_inspect missing file returns structured error", async (t) => {
    const { project } = tempDir(t);
    const result = await inspectFirmwareTool(project, { path: "nope.elf" });
    assert.ok("error" in result);
    assert.equal(result.error.code, "InvalidInput");
});

test("firmware_inspect malformed input returns structured error instead of throwing", async (t) => {
    const { project } = tempDir(t);
    const result = await inspectFirmwareTool(project, null as never);
    assert.ok("error" in result);
    assert.equal(result.error.code, "InvalidInput");
});

test("firmware_inspect pre-aborted signal returns structured OperationConflict (entry boundary, no read)", async (t) => {
    const { project } = tempDir(t);
    // Valid firmware exists, but pre-aborted signal must short-circuit before read/parse.
    write(project, "fw/app.elf", minimalElf32());
    const controller = new AbortController();
    controller.abort();

    const result = await inspectFirmwareTool(project, { path: "fw/app.elf" }, controller.signal);
    assert.ok("error" in result);
    assert.equal(result.error.code, "OperationConflict");
    assert.equal(result.error.message, "tool execution was cancelled");
    // Entry-abort happens before readFirmwareBytes, so no provenance is produced.
    assert.equal(result.provenance, undefined);
});

test("firmware_inspect non-aborted signal behaves normally", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);
    const controller = new AbortController();

    const raw = await inspectFirmwareTool(project, { path: "fw/app.elf" }, controller.signal);
    if ("error" in raw) {
        assert.fail(`unexpected error: ${raw.error.code}: ${raw.error.message}`);
    }
    assert.equal(raw.format, "elf");
    assert.equal(raw.provenance.sha256, sha256Hex(bytes));
});

test("firmware_inspect wrapper maps pre-aborted signal to structured tool error", async (t) => {
    const { project } = tempDir(t);
    write(project, "app.elf", minimalElf32());
    const tools = createProjectTools(project);
    const tool = tools.find(entry => entry.name === "firmware_inspect");
    assert.ok(tool, "firmware_inspect tool registered");
    const controller = new AbortController();
    controller.abort();

    const out = await tool.execute("call-fw-abort", { path: "app.elf" }, controller.signal, undefined, {}) as {
        isError?: boolean;
        details: { toolCallId: string; code?: string; message?: string; error?: { code: string; message: string } };
        structuredContent: { toolCallId: string; error: { code: string; message: string } };
    };
    assert.equal(out.isError, true);
    assert.equal(out.details.toolCallId, "call-fw-abort");
    // Precedent: main.ts aborted() throws ContractError(OperationConflict) and toolError() maps it.
    assert.equal(out.structuredContent.error.code, "OperationConflict");
    assert.equal(out.structuredContent.error.message, "tool execution was cancelled");
});

test("AP18.03 firmware_inspect mid-parse abort returns structured OperationConflict quickly (worker terminated)", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);
    const controller = new AbortController();
    const started = Date.now();
    // workerDelayMs is a test seam honored only by firmware-inspect-worker.ts; it busy-waits before parse.
    const pending = inspectFirmwareTool(project, { path: "fw/app.elf" }, controller.signal, {
        timeoutMs: 5_000,
        workerDelayMs: 1_500,
    });
    // INTEGRATION exception (timers): the busy-wait runs in a real worker_thread; fake timers cannot drive worker delay/termination events.
    setTimeout(() => controller.abort(), 50);
    const result = await pending;
    const elapsed = Date.now() - started;
    assert.ok("error" in result);
    assert.equal(result.error.code, "OperationConflict");
    assert.equal(result.error.message, "tool execution was cancelled");
    // Provenance is present because bytes were read/hashed on main thread before worker parse.
    assert.deepEqual(result.provenance, {
        sha256: sha256Hex(bytes),
        sizeBytes: bytes.byteLength,
        path: "fw/app.elf",
    });
    assert.ok(elapsed < 1000, `abort should terminate mid-parse quickly, took ${elapsed}ms`);
});

test("AP18.03 firmware_inspect timeout returns structured OperationTimeout and terminates worker", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);
    const started = Date.now();
    const result = await inspectFirmwareTool(project, { path: "fw/app.elf" }, undefined, {
        timeoutMs: 10,
        workerDelayMs: 1_500,
    });
    const elapsed = Date.now() - started;
    assert.ok("error" in result);
    // Precedent: no tool-level timeout code existed in repo (grep showed none in agent-runtime/tools|runtime|contracts);
    // we use ContractError("OperationTimeout") so toolError/main wrapper preserves the code structurally.
    assert.equal(result.error.code, "OperationTimeout");
    assert.equal(result.error.message, "firmware inspection timed out");
    assert.deepEqual(result.provenance, {
        sha256: sha256Hex(bytes),
        sizeBytes: bytes.byteLength,
        path: "fw/app.elf",
    });
    assert.ok(elapsed < 1000, `timeout should terminate mid-parse quickly, took ${elapsed}ms`);
});

test("AP18.03 firmware_inspect after confirmed abort a fresh call succeeds with correct provenance", async (t) => {
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);
    const controller = new AbortController();
    const pending = inspectFirmwareTool(project, { path: "fw/app.elf" }, controller.signal, {
        timeoutMs: 5_000,
        workerDelayMs: 1_500,
    });
    // INTEGRATION exception (timers): real worker_thread busy-delay; see mid-parse abort test above.
    setTimeout(() => controller.abort(), 50);
    const aborted = await pending;
    assert.ok("error" in aborted);
    assert.equal(aborted.error.code, "OperationConflict");
    // Confirmed stop is terminal: the aborted worker's late result must not poison a fresh call.
    const raw = await inspectFirmwareTool(project, { path: "fw/app.elf" });
    if ("error" in raw) {
        assert.fail(`unexpected error after abort: ${raw.error.code}: ${raw.error.message}`);
    }
    assert.equal(raw.format, "elf");
    assert.deepEqual(raw.provenance, {
        sha256: sha256Hex(bytes),
        sizeBytes: bytes.byteLength,
        path: "fw/app.elf",
    });
});

test("firmware_inspect default timeout constant is 30s and normal path keeps provenance", async (t) => {
    assert.equal(FIRMWARE_INSPECT_TIMEOUT_MS, 30_000);
    const { project } = tempDir(t);
    const bytes = minimalElf32();
    write(project, "fw/app.elf", bytes);
    const raw = await inspectFirmwareTool(project, { path: "fw/app.elf" });
    if ("error" in raw) {
        assert.fail(`unexpected error: ${raw.error.code}: ${raw.error.message}`);
    }
    assert.equal(raw.format, "elf");
    assert.deepEqual(raw.provenance, {
        sha256: sha256Hex(bytes),
        sizeBytes: bytes.byteLength,
        path: "fw/app.elf",
    });
});
