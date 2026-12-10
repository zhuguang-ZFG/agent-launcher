// F08 封存模型上下文：内容库封存/恢复、附件实媒体校验、预算准入、child 快照与撤权拒绝。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { existsSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, ContractError, validateContract } from "../../../packages/contracts/src/index.ts";
import type { ContentRef, ContextSnapshot } from "../../../packages/contracts/src/index.ts";
import { ContextService } from "../../../packages/agent-runtime/src/context/prepare.ts";
import { persistContextSnapshot, restoreContextSnapshotHead } from "../../../packages/agent-runtime/src/model-context.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";
import type { ContentRecord, ContentStoreOptions } from "../../../packages/workspace-service/src/content/store.ts";

function pngBytes(width = 4, height = 3): Uint8Array {
    const bytes = Buffer.alloc(33);
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(bytes, 0);
    bytes.writeUInt32BE(13, 8);
    bytes.write("IHDR", 12, "latin1");
    bytes.writeUInt32BE(width, 16);
    bytes.writeUInt32BE(height, 20);
    bytes[24] = 8;
    bytes[25] = 6;
    return new Uint8Array(bytes);
}

function jpegBytes(width = 6, height = 4): Uint8Array {
    const app0 = [0xff, 0xe0, 0x00, 0x10, ...new Array<number>(14).fill(0)];
    const sof0 = [
        0xff, 0xc0, 0x00, 0x11, 0x08, height >> 8, height & 0xff, width >> 8, width & 0xff, 0x03,
        0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
    ];
    return new Uint8Array([0xff, 0xd8, ...app0, ...sof0, 0xff, 0xd9]);
}

function listFiles(directory: string): string[] {
    const files: string[] = [];
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
        const path = join(directory, entry.name);
        if (entry.isDirectory()) files.push(...listFiles(path));
        else if (entry.isFile()) files.push(path);
    }
    return files;
}

function refOfRecord(record: ContentRecord): ContentRef {
    return {
        artifactId: record.artifactId,
        digest: record.digest,
        mimeType: record.mimeType,
        byteLength: record.byteLength,
        sourceId: record.sourceId,
        sourceRevision: record.sourceRevision,
        ...(record.range === undefined ? {} : { range: record.range }),
        ...(record.derivedFrom === undefined ? {} : { derivedFrom: record.derivedFrom }),
    };
}

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f08-context-"));
    const stores: ContentStore[] = [];
    const track = (store: ContentStore): ContentStore => {
        stores.push(store);
        return store;
    };
    const create = (name: string, options: ContentStoreOptions = {}) => track(ContentStore.create(join(directory, name), options));
    const open = (name: string, options: ContentStoreOptions = {}) => track(ContentStore.open(join(directory, name), options));
    t.after(() => {
        for (const store of stores) {
            try { store.close(); } catch { /* 已关闭的崩溃现场无需再关 */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    return { directory, create, open };
}

const visionCapability = {
    supportedImageMimeTypes: ["image/png"],
    supportsTools: true,
    contextLimit: 128000,
};

test("AP02.08 prepare seals message text into the content store and returns a valid snapshot with stable digests", (t) => {
    const { directory, create } = setup(t);
    const store = create("content");
    const service = new ContextService(store);
    const sourceId = randomUUID();
    const image = store.put(pngBytes(), { mimeType: "image/png", sourceId, sourceRevision: "1" });
    const marker = "内部设计稿：主板供电回路与浪涌保护";
    const messages = [
        { role: "system" as const, text: "你是嵌入式工程助手。" },
        { role: "user" as const, text: marker, attachmentRefs: [image] },
    ];
    const request = (snapshotId: string, piCheckpointRef: string) => ({
        snapshotId,
        sessionId: randomUUID(),
        sessionRevision: 3,
        piCheckpointRef,
        modelCapability: visionCapability,
        messages,
        egressDecisionId: randomUUID(),
        toolSchemas: [{ name: "project.read", digest: createHash("sha256").update("project.read").digest("hex") }],
    });
    const first = service.prepare(request(randomUUID(), randomUUID()));
    validateContract("ContextSnapshot", first);
    assert.equal(first.sourceRefs.length, 3);
    assert.equal(first.tokenBudget.exact, false);
    assert.equal(first.tokenBudget.contextLimit, 128000);
    assert.ok(first.tokenBudget.inputEstimate > 0);
    const { digest, ...unsigned } = first;
    assert.equal(digest, createHash("sha256").update(canonicalize(unsigned), "utf8").digest("hex"));

    // 快照身份不同但输入一致时，四个声明摘要必须稳定。
    const second = service.prepare(request(randomUUID(), randomUUID()));
    assert.equal(second.messageManifestDigest, first.messageManifestDigest);
    assert.equal(second.promptSnapshotDigest, first.promptSnapshotDigest);
    assert.equal(second.modelCapabilityDigest, first.modelCapabilityDigest);
    assert.equal(second.toolSchemaDigest, first.toolSchemaDigest);

    // 正文只在内容库中；快照与普通证据只有摘要/引用。
    const markerBytes = Buffer.from(marker, "utf8");
    const containing = listFiles(join(directory, "content")).filter(file => readFileSync(file).includes(markerBytes));
    assert.equal(containing.length, 1);
    assert.match(containing[0], /[\\/]blobs[\\/]/u);
    assert.ok(!canonicalize(first).includes(marker));
    const textRef = first.sourceRefs.find(ref => ref.mimeType === "text/plain" &&
        ref.digest === createHash("sha256").update(markerBytes).digest("hex"));
    assert.ok(textRef);
    assert.equal(Buffer.from(store.get(textRef)).toString("utf8"), marker);
});

test("AP02.08 invalid attachment hash, size and mime plus oversized context are rejected while the draft survives", (t) => {
    const { create } = setup(t);
    const store = create("content");
    const service = new ContextService(store);
    const sourceId = randomUUID();
    const image = store.put(pngBytes(), { mimeType: "image/png", sourceId, sourceRevision: "1" });
    const draft = { text: "分析这张供电波形图", attachmentRefs: [image] };
    const frozenDraft = structuredClone(draft);
    const request = (attachmentRefs: ContentRef[], capability = visionCapability) => ({
        snapshotId: randomUUID(),
        sessionId: randomUUID(),
        sessionRevision: 2,
        piCheckpointRef: randomUUID(),
        modelCapability: capability,
        messages: [{ role: "user" as const, text: draft.text, attachmentRefs }],
        egressDecisionId: randomUUID(),
    });
    const disguised = store.put(Buffer.from("plain text pretending to be a screenshot", "utf8"),
        { mimeType: "image/png", sourceId, sourceRevision: "2" });
    const baseline = store.records().length;
    const invalid: ContentRef[] = [
        { ...image, digest: "0".repeat(64) },
        { ...image, byteLength: image.byteLength + 1 },
        { ...image, mimeType: "text/plain" },
        disguised,
    ];
    for (const ref of invalid) {
        assert.throws(() => service.prepare(request([ref])), { code: "AttachmentInvalid" });
    }
    // 拒绝发生在任何封存之前：仅多出为伪装内容显式建立的记录，prepare 未添加任何内容。
    assert.equal(store.records().length, baseline);
    assert.deepEqual(draft, frozenDraft);

    const smallModel = { supportedImageMimeTypes: [], supportsTools: false, contextLimit: 1000 };
    assert.throws(() => service.prepare({
        ...request([]),
        modelCapability: smallModel,
        messages: [{ role: "user" as const, text: "x".repeat(8000) }],
    }), { code: "ContextTooLarge" });
    assert.deepEqual(draft, frozenDraft);

    // 草稿仍可原样提交成功。
    const recovered = service.prepare(request([image]));
    validateContract("ContextSnapshot", recovered);
});

test("AP02.08 image input on a text-only model is CapabilityUnsupported with an OCR/text downgrade path", (t) => {
    const { create } = setup(t);
    const store = create("content");
    const service = new ContextService(store);
    const image = store.put(jpegBytes(), { mimeType: "image/jpeg", sourceId: randomUUID(), sourceRevision: "1" });
    const textOnly = { supportedImageMimeTypes: [] as string[], supportsTools: false, contextLimit: 128000 };
    const request = (capability = textOnly) => ({
        snapshotId: randomUUID(),
        sessionId: randomUUID(),
        sessionRevision: 1,
        piCheckpointRef: randomUUID(),
        modelCapability: capability,
        messages: [{ role: "user" as const, text: "看看这个电路截图", attachmentRefs: [image] }],
        egressDecisionId: randomUUID(),
    });
    assert.throws(() => service.prepare(request()), (error: unknown) => {
        assert.ok(error instanceof ContractError, "expected a ContractError");
        assert.equal(error.code, "CapabilityUnsupported");
        assert.match(error.message, /OCR/u);
        assert.match(error.message, /text/iu);
        return true;
    });

    // 工具历史同样不能静默降级成纯文本。
    assert.throws(() => service.prepare({
        ...request(),
        messages: [
            { role: "assistant" as const, toolCallIds: ["call-1"] },
            { role: "tool" as const, toolResultForId: "call-1", text: "0x80" },
        ],
    }), { code: "CapabilityUnsupported" });

    // 明确降级（不带图）或换视觉模型后可以继续。
    const textOnlySnapshot = service.prepare({
        ...request(),
        messages: [{ role: "user" as const, text: "只发送文本说明" }],
    });
    validateContract("ContextSnapshot", textOnlySnapshot);
    const visionSnapshot = service.prepare(request({ ...textOnly, supportedImageMimeTypes: ["image/jpeg"] }));
    validateContract("ContextSnapshot", visionSnapshot);
});

test("AP02.08 child snapshots inherit sources; compaction failure keeps the old context; revoked load-bearing sources are denied", (t) => {
    const { directory, create, open } = setup(t);
    const store = create("content");
    const service = new ContextService(store);
    const image = store.put(pngBytes(), { mimeType: "image/png", sourceId: randomUUID(), sourceRevision: "1" });
    const parent = service.prepare({
        snapshotId: randomUUID(),
        sessionId: randomUUID(),
        sessionRevision: 4,
        piCheckpointRef: randomUUID(),
        modelCapability: visionCapability,
        messages: [
            { role: "system" as const, text: "系统约束" },
            { role: "user" as const, text: "读出这个位置的电压", attachmentRefs: [image] },
        ],
        egressDecisionId: randomUUID(),
    });
    const frozenParent = structuredClone(parent);

    // 工具结果 child：继承来源与血缘，获得新身份。
    const resultRef = store.put(Buffer.from("voltage 3.31V", "utf8"),
        { mimeType: "text/plain", sourceId: randomUUID(), sourceRevision: "7" });
    const toolChild = service.createChildSnapshot(parent, {
        kind: "tool-result",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        toolCallId: "call-1",
        resultRef,
    });
    validateContract("ContextSnapshot", toolChild);
    assert.equal(toolChild.parentContextId, parent.id);
    assert.notEqual(toolChild.id, parent.id);
    assert.notEqual(toolChild.piCheckpointRef, parent.piCheckpointRef);
    for (const ref of parent.sourceRefs) {
        assert.ok(toolChild.sourceRefs.some(candidate => candidate.artifactId === ref.artifactId));
    }
    assert.ok(toolChild.sourceRefs.some(ref => ref.artifactId === resultRef.artifactId));
    assert.notEqual(toolChild.messageManifestDigest, parent.messageManifestDigest);

    // 压缩成功产生 compaction 血缘 child。
    const compacted = service.createChildSnapshot(toolChild, {
        kind: "compaction",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        summaryText: "供电检查摘要：3.31V 正常",
        methodVersion: "compaction-v1",
    });
    validateContract("ContextSnapshot", compacted);
    assert.equal(compacted.compaction?.parentContextId, toolChild.id);
    const summaryRef = compacted.sourceRefs.find(ref => ref.digest === compacted.compaction?.summaryDigest);
    assert.ok(summaryRef);
    assert.equal(Buffer.from(store.get(summaryRef)).toString("utf8"), "供电检查摘要：3.31V 正常");

    // 压缩失败保留旧上下文：关闭存储即无法封存摘要。
    store.close();
    assert.throws(() => service.createChildSnapshot(parent, {
        kind: "compaction",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        summaryText: "失败的压缩",
        methodVersion: "compaction-v1",
    }), { code: "StorageUnavailable" });
    validateContract("ContextSnapshot", parent);
    assert.deepEqual(parent, frozenParent);

    // 重开内容库后同一旧上下文仍可压缩、读取。
    const reopened = open("content");
    const service2 = new ContextService(reopened);
    const retried = service2.createChildSnapshot(parent, {
        kind: "compaction",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        summaryText: "重试压缩成功",
        methodVersion: "compaction-v1",
    });
    validateContract("ContextSnapshot", retried);
    assert.ok(existsSync(join(directory, "content", "blobs", retried.compaction?.summaryDigest ?? "")));

    // 撤权：可剥离的非关键来源产生干净 child。
    const clean = service2.createChildSnapshot(parent, {
        kind: "revocation",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        revokedDigests: [image.digest],
    });
    validateContract("ContextSnapshot", clean);
    assert.equal(clean.sourceRefs.length, parent.sourceRefs.length - 1);
    assert.ok(clean.sourceRefs.every(ref => ref.digest !== image.digest));
    assert.equal(clean.parentContextId, parent.id);

    // 撤权来源被继续中的工具回合依赖时拒绝剥离。
    assert.throws(() => service2.createChildSnapshot(parent, {
        kind: "revocation",
        snapshotId: randomUUID(),
        piCheckpointRef: randomUUID(),
        revokedDigests: [image.digest],
        loadBearingRefs: [image],
    }), { code: "PermissionDenied" });

    // 干净会话替代：不含撤权来源的新快照可以正常组装。
    const cleanSession = service2.prepare({
        snapshotId: randomUUID(),
        sessionId: randomUUID(),
        sessionRevision: 0,
        piCheckpointRef: randomUUID(),
        modelCapability: visionCapability,
        messages: [{ role: "user" as const, text: "在新的会话里只发送文本" }],
        egressDecisionId: randomUUID(),
    });
    validateContract("ContextSnapshot", cleanSession);
    assert.ok(cleanSession.sourceRefs.every(ref => ref.digest !== image.digest));
});

test("AP02.08 restoring a context head refuses a branched snapshot history", (t) => {
    const { directory, create } = setup(t);
    const store = create("content");
    const service = new ContextService(store);
    const sessionId = randomUUID();
    const parent = service.prepare({
        snapshotId: randomUUID(),
        sessionId,
        sessionRevision: 2,
        piCheckpointRef: randomUUID(),
        modelCapability: visionCapability,
        messages: [{ role: "user" as const, text: "root context" }],
        egressDecisionId: randomUUID(),
    });
    const resultRef = store.put(Buffer.from("tool result", "utf8"),
        { mimeType: "text/plain", sourceId: randomUUID(), sourceRevision: "1" });
    const left = service.createChildSnapshot(parent, {
        kind: "tool-result", snapshotId: randomUUID(), piCheckpointRef: randomUUID(),
        toolCallId: "left", resultRef,
    });
    const right = service.createChildSnapshot(parent, {
        kind: "tool-result", snapshotId: randomUUID(), piCheckpointRef: randomUUID(),
        toolCallId: "right", resultRef,
    });
    const snapshots = join(directory, "snapshots");
    for (const snapshot of [parent, left, right]) persistContextSnapshot(snapshots, snapshot);

    assert.throws(() => restoreContextSnapshotHead(snapshots, sessionId, store), { code: "StateCorrupt" });

    rmSync(join(snapshots, `${right.id}.context.json`));
    const restored = restoreContextSnapshotHead(snapshots, sessionId, store);
    assert.equal(restored?.id, left.id);
    assert.equal(restored?.parentContextId, parent.id);
});

test("AP02.08 a crash mid-import retains bytes and never exposes a sendable reference", (t) => {
    const { directory, create, open } = setup(t);
    const metadata = () => ({ mimeType: "image/png", sourceId: randomUUID(), sourceRevision: "1" });
    const bytes = pngBytes();

    // 崩溃发生在字节发布之前：恢复后标记 failed，字节不存在但记录保留。
    const early = create("early", {
        fault: (point) => {
            if (point === "after-begin") throw new Error("simulated power loss");
        },
    });
    assert.throws(() => early.put(bytes, metadata()), /simulated power loss/u);
    const importing = early.records();
    assert.equal(importing.length, 1);
    assert.equal(importing[0].state, "importing");
    assert.throws(() => early.get(refOfRecord(importing[0])), { code: "AttachmentInvalid" });
    assert.equal(existsSync(join(directory, "early", "blobs", importing[0].digest)), false);

    const earlyRecovered = open("early");
    assert.deepEqual(earlyRecovered.records().map(record => record.state), ["failed"]);
    assert.throws(() => earlyRecovered.get(refOfRecord(earlyRecovered.records()[0])), { code: "AttachmentInvalid" });
    // 相同字节重新导入后按同一摘要封存并可发送。
    const sealed = earlyRecovered.put(bytes, metadata());
    assert.equal(sealed.digest, importing[0].digest);
    assert.equal(Buffer.from(earlyRecovered.get(sealed)).toString("hex"), Buffer.from(bytes).toString("hex"));

    // 崩溃发生在字节发布之后、封存之前：字节保留，但仍不可发送。
    const late = create("late", {
        fault: (point) => {
            if (point === "before-seal") throw new Error("simulated power loss");
        },
    });
    assert.throws(() => late.put(bytes, metadata()), /simulated power loss/u);
    const publishing = late.records()[0];
    assert.equal(publishing.state, "importing");
    const blobPath = join(directory, "late", "blobs", publishing.digest);
    assert.equal(existsSync(blobPath), true);
    const lateRecovered = open("late");
    assert.deepEqual(lateRecovered.records().map(record => record.state), ["failed"]);
    assert.throws(() => lateRecovered.get(refOfRecord(lateRecovered.records()[0])), { code: "AttachmentInvalid" });
    assert.equal(existsSync(blobPath), true);

    // removed 来源保留字节但拒绝发送，重启后状态不变。
    const removal = create("removal");
    const readable = removal.put(bytes, metadata());
    removal.remove(readable.artifactId);
    assert.throws(() => removal.get(readable), { code: "AttachmentInvalid" });
    assert.equal(existsSync(join(directory, "removal", "blobs", readable.digest)), true);
    const removalReopened = open("removal");
    assert.deepEqual(removalReopened.records().map(record => record.state), ["removed"]);
    assert.throws(() => removalReopened.get(readable), { code: "AttachmentInvalid" });
});
