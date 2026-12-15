import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { copyFileSync, linkSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { ProjectSourceAuthority, type ProjectBinding } from "../../../packages/workspace-service/src/content/source-manifest.ts";
import { buildHardwareContext, hardwareContextDigestMatches } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { compareSchematicNetlistContexts } from "../../../packages/embedded-tools/src/hardware-context/schematic-netlist-comparison.ts";
import { KICAD_NETLIST_CAPABILITY } from "../../../packages/embedded-tools/src/hardware-context/parsers/kicad.ts";
import { buildCoverageManifest } from "../../../packages/embedded-tools/src/hardware-context/coverage.ts";
import { assertContextReviewed } from "../../../packages/embedded-tools/src/hardware-context/gate.ts";
import { runParseWorker } from "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts";
import { projectVisibleHardwareContexts } from "../../../packages/embedded-tools/src/hardware-context/projection.ts";
import { compareProjectExport, registerSchematicProject } from "../../../packages/embedded-tools/src/hardware-context/project-schematic.ts";
import { FileHardwareSourceStore } from "../../../packages/embedded-tools/src/hardware-context/source-store.ts";
import { FileEdgeReviewStore } from "../../../packages/embedded-tools/src/hardware-context/review-store.ts";

const root = "root.kicad_sch";
const child = "child.kicad_sch";
const instance = "/10000000-0000-4000-8000-000000000005";
const principal = { rootId: "test", principalIdentity: "owner" };
function setup(t: TestContext) {
    const temp = realpathSync.native(mkdtempSync(join(tmpdir(), "e17-project-")));
    const directory = join(temp, "project");
    mkdirSync(directory);
    const store = ContentStore.create(join(temp, "content"));
    t.after(() => { if (!store.isClosed) store.close(); rmSync(temp, { recursive: true, force: true }); });
    for (const file of [root, child]) copyFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/" + file, import.meta.url), join(directory, file));
    const binding: ProjectBinding = { ...principal, projectId: "11111111-1111-4111-8111-111111111111", directory,
        worktreeId: "work", sourceRevision: 3, rootRevision: 1, members: [
            { file: root, sheet: { uuid: "00000000-0000-4000-8000-000000000000", path: "/" } },
            { file: child, sheet: { uuid: "20000000-0000-4000-8000-000000000000", path: instance } },
        ] };
    const workspace = new ProjectSourceAuthority(store, () => binding);
    const sources = new FileHardwareSourceStore(join(temp, "registry"));
    const schematic = { workspace, sources, boardRevision: "A", target: "test-board" };
    const auth = { principal, sourceScope: { kind: "root-local" as const, ...principal }, schematic };
    const freeze = () => binding.sourceManifestRef = workspace.freeze();
    const edit = (file: string, transform: (text: string) => string) => {
        const path = join(directory, file);
        writeFileSync(path, transform(readFileSync(path, "utf8")));
    };
    return { temp, directory, store, binding, workspace, sources, schematic, auth, freeze, edit };
}

test("E17 a published workspace project reopens as the same reviewed topology until its live grant is withdrawn", t => {
    const { temp, edit, binding, store, sources, schematic } = setup(t);
    edit(root, text => text.slice(0, text.indexOf('(symbol (lib_id "Missing:Ghost"')) + ")");
    const owner = { rootId: "33333333-3333-4333-8333-333333333333", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
    const actor = { ...principal, rootId: owner.rootId };
    const project = { ...binding, ...actor };
    let allowed = true;
    const current = () => allowed ? project : undefined;
    const database = join(temp, "workspace.sqlite");
    const first = WorkspaceStore.create(database, owner);
    const writer = ProjectSourceAuthority.forWorkspace(store, first, current);
    const ref = (() => { try { return writer.publish(); } finally { first.close(); } })();
    store.close();
    const reopened = WorkspaceStore.open(database, owner);
    const content = ContentStore.open(join(temp, "content"));
    const reviews = new FileEdgeReviewStore(join(temp, "registry"), sources, 1);
    try {
        const workspace = ProjectSourceAuthority.forWorkspace(content, reopened, current);
        const authority = { ...schematic, workspace };
        const auth = { principal: actor, sourceScope: { kind: "root-local" as const, ...actor }, schematic: authority };
        assert.deepEqual(workspace.publishedReference(), ref);
        const request = { sourceManifestRef: ref };
        const result = runParseWorker(request, auth);
        assert.ok(result.ok, JSON.stringify(result));
        const { context } = result;
        const coverage = buildCoverageManifest(sources.readCurrent(ref.id)!, context);
        for (const edge of coverage.objects.filter(item => item.kind === "edge")) {
            reviews.decide({ sourceId: ref.id, contextRevision: context.revision, contextDigest: context.digest,
                reviewer: actor, authorityEpoch: 1, decidedAt: "2026-12-15T00:00:00Z", edgeObjectId: edge.objectId,
                state: "confirmed", expectedAssertionRevision: 0 });
        }
        assert.equal(assertContextReviewed(context, reviews, actor, coverage, authority).reviewedEdges, context.edges.length + 1);
        allowed = false;
        assert.equal(runParseWorker(request, auth).ok, false);
        assert.deepEqual(projectVisibleHardwareContexts([context], actor, new Set(), authority), []);
        assert.throws(() => assertContextReviewed(context, reviews, actor, coverage, authority), /unavailable or stale/);
    } finally {
        reviews.close();
        content.close();
        reopened.close();
    }
});

test("E17 owner-designated export blocks a conflicting review and cannot be omitted or reused after revocation", t => {
    const { directory, binding, edit, sources, schematic, freeze } = setup(t);
    edit(root, text => text.slice(0, text.indexOf('(symbol (lib_id "Missing:Ghost"')) +
        '(wire (pts (xy 75.08 60) (xy 80 60)) (uuid "11000000-0000-4000-8000-000000000009")))');
    const file = "pair.net";
    const node1 = '(node (ref "U1") (pin "1"))';
    const node2 = '(node (ref "U1") (pin "2"))';
    const exportFile = (merged: boolean) => writeFileSync(join(directory, file),
        '(export (version "E") (components (comp (ref "U1") (value "Pair"))) (nets (net (code "1") (name "A") ' +
        node1 + (merged ? " " : ') (net (code "2") (name "B") ') + node2 + ')))');
    exportFile(true);
    binding.members = [...binding.members, { file, comparison: "kicad-netlist" }];
    const review = (context: ReturnType<typeof registerSchematicProject>) => {
        const coverage = buildCoverageManifest(sources.readCurrent(context.source.sourceId)!, context);
        return assertContextReviewed(context, { history: () => [], current: (sourceId, edgeObjectId) => ({ sourceId, edgeObjectId,
            contextRevision: context.revision, contextDigest: context.digest, assertionRevision: 1, state: "confirmed" as const,
            reviewer: principal, authorityEpoch: 1, decidedAt: "2026-12-15" }) }, principal, coverage, schematic);
    };
    const before = registerSchematicProject(schematic, principal, freeze());
    const conflict = compareProjectExport(schematic, before, principal);
    assert.equal(conflict?.status, "conflict", JSON.stringify(conflict));
    assert.throws(() => review(before), /paired export: conflict/);
    exportFile(false);
    assert.throws(() => review(before), /stale/);
    binding.sourceRevision++;
    const after = registerSchematicProject(schematic, principal, freeze());
    const comparison = compareProjectExport(schematic, after, principal);
    assert.equal(comparison?.status, "agree", JSON.stringify(comparison));
    assert.equal(review(after).netlistContextDigest, comparison!.netlist.contextDigest);
    sources.revoke(comparison!.netlist.sourceId, "2026-12-15");
    assert.throws(() => review(after), /paired export changed/);
});

test("E17 project and KiCad export independently retain missing symbol uncertainty", t => {
    const { freeze, schematic } = setup(t);
    const context = registerSchematicProject(schematic, principal, freeze());
    const content = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.net", import.meta.url));
    const netlist = buildHardwareContext({ content, fileName: "root.net", revision: context.revision,
        source: { ...context.source, sourceId: "exported-netlist", format: "kicad-netlist",
            parserVersion: KICAD_NETLIST_CAPABILITY.parserVersion, status: "active", registeredAt: "2026-12-15",
            contentDigest: createHash("sha256").update(content).digest("hex") } });
    const result = compareSchematicNetlistContexts(context, netlist);
    assert.equal(result.status, "partial", JSON.stringify(result));
    assert.ok(hardwareContextDigestMatches(context));
    assert.ok(hardwareContextDigestMatches(netlist));
});

test("E17 admitted two-sheet project keeps local and global SHARED distinct and binds a physical port", t => {
    const { freeze, auth, schematic, sources, edit } = setup(t);
    edit(root, text => text.replace('(label "CHILD_SIG"', '(label "PARENT"').replace('(label "CTRL"', '(label "CHILD_SIG"'));
    const sourceManifestRef = freeze();
    const result = runParseWorker({ sourceManifestRef }, auth);
    assert.ok(result.ok, JSON.stringify(result));
    const { context } = result;
    assert.ok(hardwareContextDigestMatches(context));
    assert.deepEqual(context.schematicProject!.sourceManifestRef, sourceManifestRef);
    assert.equal(context.schematicProject!.sheets.length, 2);
    assert.equal(context.nets.filter(net => net.name === "SHARED").length, 2);
    const [link] = context.schematicProject!.links;
    assert.equal(context.schematicProject!.links.length, 1);
    assert.equal(link.portObjectId, context.childSheets![0].pins[0].source.objectId);
    assert.equal(context.nets.find(n => n.code === link.from)?.name, "PARENT");
    assert.equal(context.nets.find(n => n.name === "CHILD_SIG" && n.source.sheetPath === "/")?.status, "confirmed");
    assert.equal(context.nets.find(n => n.code === link.to)?.source.sheetPath, instance);
    assert.equal(context.childSheets![0].status, "confirmed");
    assert.ok(context.diagnostics.some(d => d.code === "missing-library-symbol"));
    assert.equal(projectVisibleHardwareContexts([context], principal).length, 0);
    assert.deepEqual(projectVisibleHardwareContexts([context], principal, new Set(), schematic), [context]);
    sources.revoke(sourceManifestRef.id, "2026-12-15");
    assert.equal(projectVisibleHardwareContexts([context], principal, new Set(), schematic).length, 0);
    assert.equal(runParseWorker({ sourceManifestRef }, auth).ok, false);
});

test("E17 global facts link across sheets but isolated equal-name ports remain unresolved", t => {
    const { edit, schematic, freeze } = setup(t);
    edit(child, text => text.replace('(label "SHARED"', '(global_label "SHARED"'));
    edit(root, text => text.replace('input (at 110 52', 'input (at 110 54'));
    const context = registerSchematicProject(schematic, principal, freeze());
    assert.deepEqual(context.schematicProject!.links.map(link => link.kind), ["global"]);
    assert.equal(context.childSheets![0].status, "partial");
    assert.equal(context.nets.find(n => n.source.sheetPath === instance && n.name === "CHILD_SIG")?.status, "partial");
});

test("E17 only published, current, sealed project references survive reopen", t => {
    const { store, workspace, binding, auth, freeze } = setup(t);
    const unpublished = workspace.freeze();
    assert.throws(() => workspace.resolve(unpublished));
    const ref = freeze();
    const request = { sourceManifestRef: ref };
    assert.equal(runParseWorker(request).ok, false);
    assert.equal(runParseWorker({ ...request, directory: binding.directory }, auth).ok, false);
    assert.equal(runParseWorker(request, { ...auth, principal: { ...principal, rootId: "different" } }).ok, false);
    assert.throws(() => workspace.resolve({ ...ref, digest: "0".repeat(64) }));
    for (const change of [{ principalIdentity: "other" }, { rootId: "other" }, { worktreeId: "other" },
        { sourceRevision: 4 }, { rootRevision: 2 }, { members: binding.members.slice(0, 1) }]) {
        assert.throws(() => new ProjectSourceAuthority(store, () => ({ ...binding, ...change })).resolve(ref));
    }
    store.close();
    const reopened = ContentStore.open(store.directory);
    try {
        const reader = new ProjectSourceAuthority(reopened, () => binding);
        assert.equal(reader.resolve(ref).files.length, 2);
        reopened.remove(ref.id);
        assert.throws(() => reader.resolve(ref));
    } finally { reopened.close(); }
});

test("E17 rejects invalid, duplicate, linked and re-bound physical sources", t => {
    const { binding, workspace, freeze, directory, temp } = setup(t);
    const members = binding.members;
    for (const file of ["../outside", "C:/root", "a//b", "aux.txt", "root.kicad_sch ", "root.kicad_sch:stream", root]) {
        binding.members = [...members, { file }];
        assert.throws(() => workspace.freeze());
    }
    binding.members = members.slice(1);
    assert.throws(() => workspace.freeze());
    binding.members = members;
    const ref = freeze();
    const path = join(directory, child);
    linkSync(path, join(temp, "alias"));
    assert.throws(() => workspace.resolve(ref));
    rmSync(join(temp, "alias"));
    renameSync(path, join(temp, "old"));
    copyFileSync(join(temp, "old"), path);
    assert.throws(() => workspace.resolve(ref));
    symlinkSync(directory, join(temp, "linked"), "junction");
    binding.directory = join(temp, "linked");
    assert.throws(() => workspace.freeze());
});

test("E17 rejects missing members, orphan instances, incorrect sheet UUID and same-size drift before registration", t => {
    const { auth, binding, freeze, edit, sources } = setup(t);
    const members = binding.members;
    for (const selection of [members.slice(0, 1), [members[0], { file: child, sheet: { ...members[1].sheet!, path: instance + instance } }],
        [members[0], { file: child, sheet: { ...members[1].sheet!, uuid: instance.slice(1) } }]]) {
        binding.members = selection;
        assert.equal(runParseWorker({ sourceManifestRef: freeze() }, auth).ok, false);
    }
    binding.members = members;
    const sourceManifestRef = freeze();
    edit(child, text => text.replace("CHILD_SIG", "CHILD_BAD"));
    assert.equal(runParseWorker({ sourceManifestRef }, auth).ok, false);
    assert.deepEqual(sources.list(), []);
});

test("E17 admitted project review requires live authority and complete per-edge review", t => {
    const { edit, freeze, schematic, sources, store } = setup(t);
    edit(root, text => text.slice(0, text.indexOf('(symbol (lib_id "Missing:Ghost"')) + ")");
    const ref = freeze();
    const context = registerSchematicProject(schematic, principal, ref);
    const coverage = buildCoverageManifest(sources.readCurrent(ref.id)!, context);
    const reviews = { history: () => [], current: (sourceId: string, edgeObjectId: string) => ({ sourceId, edgeObjectId,
        contextRevision: context.revision, contextDigest: context.digest, assertionRevision: 1, state: "confirmed" as const,
        reviewer: principal, authorityEpoch: 1, decidedAt: "2026-12-15" }) };
    assert.throws(() => assertContextReviewed(context, reviews, principal, coverage));
    assert.equal(assertContextReviewed(context, reviews, principal, coverage, schematic).reviewedEdges, context.edges.length + 1);
    assert.throws(() => assertContextReviewed(context, { ...reviews, current: (id, edge) =>
        edge.startsWith("sheet-edge:") ? undefined : reviews.current(id, edge) }, principal, coverage, schematic), /no matching/);
    assert.throws(() => assertContextReviewed(context, { ...reviews, current: (id, edge) => {
        if (store.record(ref.id)?.state === "sealed") store.remove(ref.id);
        return reviews.current(id, edge);
    } }, principal, coverage, schematic), /changed during review/);
    assert.throws(() => assertContextReviewed(context, reviews, principal, coverage, schematic));
});

test("E17 duplicate physical unit across sheets is ambiguous even with distinct object UUIDs", t => {
    const { edit, freeze, schematic } = setup(t);
    const mapping = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/mapping.kicad_sch", import.meta.url), "utf8");
    edit(child, () => mapping.replace('"sheet"', '"20000000-0000-4000-8000-000000000000"'));
    assert.throws(() => registerSchematicProject(schematic, principal, freeze()), /hierarchy mismatch/);
});

test("E17 instance mismatch and unsupported empty child cannot pass project review", t => {
    const { edit, freeze, schematic, sources } = setup(t);
    edit(root, text => text.replace('(reference "U1")', '(reference "U8")'));
    assert.throws(() => registerSchematicProject(schematic, principal, freeze()), /hierarchy mismatch/);
    edit(root, text => text.replace('(reference "U8")', '(reference "U1")'));
    edit(child, text => text.slice(0, text.indexOf("(hierarchical_label")) + '(bus (uuid "unsupported")))');
    const context = registerSchematicProject(schematic, principal, freeze());
    const coverage = buildCoverageManifest(sources.readCurrent(context.source.sourceId)!, context);
    assert.throws(() => assertContextReviewed(context, { history: () => [], current: () => undefined }, principal,
        coverage, schematic), /unresolved topology/);
});

test("E17 cross-page edges use durable CAS reviews and withdrawal invalidates the receipt", t => {
    const { temp, edit, freeze, schematic, sources } = setup(t);
    edit(root, text => text.slice(0, text.indexOf('(symbol (lib_id "Missing:Ghost"')) + ")");
    const ref = freeze();
    const context = registerSchematicProject(schematic, principal, ref);
    const coverage = buildCoverageManifest(sources.readCurrent(ref.id)!, context);
    const reviews = new FileEdgeReviewStore(join(temp, "registry"), sources, 1);
    try {
        const input = { sourceId: ref.id, contextRevision: context.revision, contextDigest: context.digest,
            reviewer: principal, authorityEpoch: 1, decidedAt: "2026-12-15T00:00:00Z" };
        for (const item of coverage.objects.filter(item => item.kind === "edge")) {
            reviews.decide({ ...input, edgeObjectId: item.objectId, state: "confirmed", expectedAssertionRevision: 0 });
        }
        const edgeObjectId = coverage.objects.find(item => item.objectId.startsWith("sheet-edge:"))!.objectId;
        assert.equal(assertContextReviewed(context, reviews, principal, coverage, schematic).reviewedEdges, context.edges.length + 1);
        reviews.withdraw({ ...input, edgeObjectId, expectedAssertionRevision: 1, reason: "check pin" });
        assert.throws(() => assertContextReviewed(context, reviews, principal, coverage, schematic), /no matching/);
    } finally {
        reviews.close();
    }
});
