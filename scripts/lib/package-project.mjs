import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { verifyProductPackage } from './product-package.mjs';
import { workspaceRuntimeManifestDigest } from './workspace-runtime.mjs';

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const fixtures = 'tests/platform/embedded-tools/fixtures/hardware-context/schematic';
const rootUuid = '00000000-0000-4000-8000-000000000000';
const instance = '/10000000-0000-4000-8000-000000000005';
const members = [
    { file: 'root.kicad_sch', sheet: { uuid: rootUuid, path: '/' } },
    { file: 'child.kicad_sch', sheet: { uuid: '20000000-0000-4000-8000-000000000000', path: instance } },
    { file: 'pair.net', comparison: 'kicad-netlist' },
];

// Put one unit of U1 on each sheet. Only the hierarchical port joins the two
// physical pins, so a missing link reverses the expected comparison results.
function projectInputs(root) {
    const [parent, child] = members.slice(0, 2).map(({ file }) => readFileSync(join(root, fixtures, file), 'utf8'));
    const library = parent.slice(parent.indexOf('(lib_symbols'), parent.indexOf('(wire'));
    const second = parent.indexOf('(symbol (lib_id "Fixture:Pair") (at 70 60');
    const ghost = parent.indexOf('(symbol (lib_id "Missing:Ghost"');
    assert.ok(second > 0 && ghost > second && library.startsWith('(lib_symbols'), 'cross-sheet fixture changed');
    const unit = parent.slice(second, ghost).replace('/' + rootUuid, '/' + rootUuid + instance);
    const sheets = [parent.slice(0, second).replace('(label "CHILD_SIG"', '(label "CTRL"') + ')',
        child.replace('(lib_symbols)', () => library + unit).replace('(at 10 10 0)', '(at 75.08 60 0)')];
    const exports = ['', ') (net (code "2") (name "B")'].map(separator =>
        '(export (version "E") (components (comp (ref "U1") (value "Pair"))) (nets (net (code "1") (name "A") ' +
        '(node (ref "U1") (pin "1"))' + separator + ' (node (ref "U1") (pin "2")))))');
    return { sheets, exports };
}

// Sent to the packaged Node on stdin. Its only product imports are absolute
// URLs under the verified candidate, and all state stays in the scratch root.
async function probe(members) {
    const { copyFileSync, renameSync } = await import('node:fs');
    const { resolve } = await import('node:path');
    const load = name => import(process.argv[2] + name + '.ts');
    const { WorkspaceStore } = await load('workspace-service/src/store');
    const { ContentStore } = await load('workspace-service/src/content/store');
    const { ProjectSourceAuthority } = await load('workspace-service/src/content/source-manifest');
    const hardware = name => load('embedded-tools/src/hardware-context/' + name);
    const { FileHardwareSourceStore } = await hardware('source-store');
    const { runParseWorker } = await hardware('parse-worker');
    const { compareProjectExport } = await hardware('project-schematic');
    const owner = { rootId: '33333333-3333-4333-8333-333333333333', restoreGeneration: '44444444-4444-4444-8444-444444444444' };
    const principal = { rootId: owner.rootId, principalIdentity: 'fixture-owner' };
    const binding = { ...principal, projectId: '11111111-1111-4111-8111-111111111111', worktreeId: 'fixture',
        sourceRevision: 1, rootRevision: 1, directory: resolve('project'), members };
    let allowed = true;
    const current = () => allowed ? binding : undefined;
    const db = resolve('workspace.sqlite');
    const blobs = resolve('content');
    const writer = WorkspaceStore.create(db, owner);
    const store = ContentStore.create(blobs);
    let published;
    try { published = ProjectSourceAuthority.forWorkspace(store, writer, current).publish(); }
    finally { writer.close(); store.close(); }

    const reopened = WorkspaceStore.open(db, owner);
    const content = ContentStore.open(blobs);
    try {
        const workspace = ProjectSourceAuthority.forWorkspace(content, reopened, current);
        const schematic = { workspace, sources: new FileHardwareSourceStore(resolve('registry')), target: 'pair', boardRevision: 'A' };
        const auth = { principal, sourceScope: { kind: 'root-local', ...principal }, schematic };
        const parse = sourceManifestRef => runParseWorker({ sourceManifestRef }, auth);
        function rejection(ref) {
            const result = parse(ref);
            if (result.ok !== false) throw new Error('Unexpected project admission');
            return result.code;
        }
        function inspect(manifest) {
            const result = parse(manifest);
            if (!result.ok || !result.registered) throw new Error('Project registration failed');
            const { context } = result;
            const { sheets, links } = context.schematicProject;
            const comparison = compareProjectExport(schematic, context, principal);
            return { manifest, sheets, links, edges: context.edges, contextDigest: context.digest, comparison };
        }
        const first = inspect(workspace.publishedReference());
        renameSync('split.net', 'project/pair.net');
        const rejections = { exportDrift: rejection(published) };
        binding.sourceRevision++;
        const second = inspect(workspace.publish());
        rejections.oldManifest = rejection(published);
        allowed = false;
        rejections.withdrawn = rejection(second.manifest);
        allowed = true;
        workspace.publishedReference();
        // Keep the old inode alive while replacing the child with identical bytes.
        renameSync('project/child.kicad_sch', 'old.kicad_sch');
        copyFileSync('old.kicad_sch', 'project/child.kicad_sch');
        rejections.replacedSheet = rejection(second.manifest);
        console.log(JSON.stringify({ published, revisions: [first, second], rejections }));
    } finally { reopened.close(); content.close(); }
}

function validate({ published, revisions, rejections }, inputs) {
    assert.equal(revisions.length, 2);
    assert.deepEqual(revisions[0].manifest, published);
    assert.notEqual(revisions[0].manifest.digest, revisions[1].manifest.digest);
    for (const [i, { manifest, sheets, links, edges, contextDigest, comparison }] of revisions.entries()) {
        assert.equal(manifest.version, String(i + 1));
        assert.match(manifest.digest, /^[a-f0-9]{64}$/);
        assert.equal(sheets.length, 2);
        assert.equal(links.length, 1, 'cross-sheet port missing or ambiguous');
        const [link] = links;
        assert.equal(link.kind, 'hierarchical');
        assert.equal(link.portObjectId, 'sheet-pin:12000000-0000-4000-8000-000000000004');
        assert.equal(edges.length, 2);
        for (const [j, bytes] of inputs.sheets.entries()) {
            const { file, sheet } = members[j];
            assert.deepEqual(sheets.find(s => s.file === file), { file, ...sheet, digest: sha256(bytes), byteLength: Buffer.byteLength(bytes) });
            const edge = edges.find(e => e.source.file === file && e.source.sheetPath === sheet.path);
            assert.ok(edge?.ref === 'U1' && edge.unit === j + 1 && edge.pin === String(j + 1) &&
                edge.status === 'confirmed' && edge.netCode === (j ? link.to : link.from), 'cross-sheet pin mismatch');
        }
        assert.equal(comparison.schematic.sourceId, manifest.id);
        assert.equal(comparison.schematic.contentDigest, manifest.digest);
        assert.match(contextDigest, /^[a-f0-9]{64}$/);
        assert.equal(comparison.schematic.contextDigest, contextDigest);
        assert.match(comparison.netlist.contextDigest, /^[a-f0-9]{64}$/);
        assert.notEqual(comparison.netlist.sourceId, manifest.id);
        assert.equal(comparison.netlist.contentDigest, sha256(inputs.exports[i]));
        assert.equal(comparison.status, i ? 'conflict' : 'agree');
        const [finding] = comparison.findings;
        assert.equal(finding.status, 'confirmed');
        assert.equal(finding.code, i ? 'net-split-conflict' : 'confirmed-connectivity-agreement');
        assert.ok(edges.every(edge => finding.schematicRefs.some(ref => ref.objectId === edge.source.objectId && ref.file === edge.source.file)));
        assert.equal(finding.netlistRefs.length, 2);
        assert.ok(finding.netlistRefs.every(ref => ref.file === 'pair.net'));
    }
    assert.deepEqual(rejections, { exportDrift: 'ContextMismatch', oldManifest: 'ContextMismatch',
        withdrawn: 'ContextMismatch', replacedSheet: 'ContextMismatch' });
}

function executeProject({ directory, digest }, root) {
    const pkg = verifyProductPackage(directory, digest);
    const runtime = join(pkg.directory, 'runtime/workspace-runtime');
    const workspaceRuntimeSha256 = workspaceRuntimeManifestDigest(runtime);
    const inputs = projectInputs(root);
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 跨页 '));
    try {
        mkdirSync(join(cwd, 'project'));
        [...inputs.sheets, inputs.exports[0]].forEach((bytes, i) => writeFileSync(join(cwd, 'project', members[i].file), bytes));
        writeFileSync(join(cwd, 'split.net'), inputs.exports[1]);
        const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd,
            TEMP: cwd, TMP: cwd, USERPROFILE: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming') };
        const child = spawnSync(join(pkg.directory, 'runtime/node.exe'), ['--input-type=module', '-',
            pathToFileURL(join(runtime, 'packages')).href + '/'], { cwd, env, encoding: 'utf8', windowsHide: true,
            input: 'await (' + probe.toString() + ')(' + JSON.stringify(members) + ');', timeout: 20_000, maxBuffer: 1024 * 1024 });
        if (child.error || child.status !== 0) throw new Error('cross-sheet workspace failed (' + (child.error?.code ?? child.status) + ')');
        const result = JSON.parse(child.stdout);
        validate(result, inputs);
        return { fixtures, workspaceRuntimeSha256, exitCode: child.status, stdoutSha256: sha256(child.stdout),
            revisions: result.revisions.map(({ manifest, sheets, links, comparison }) => ({ manifest, sheets, link: links[0], comparison })),
            rejections: result.rejections };
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

export const projectExecutors = { 'cross-sheet-project-source-identity': executeProject };
