import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { test, type TestContext } from "node:test";
import { canonicalize, type ImmutableReference } from "../../../packages/contracts/src/index.ts";
import { ProjectSourceAuthority, type ProjectBinding } from "../../../packages/workspace-service/src/content/source-manifest.ts";
import { ContentStore, type ContentStoreOptions } from "../../../packages/workspace-service/src/content/store.ts";
import { WorkspaceStore, type StoreOptions } from "../../../packages/workspace-service/src/store.ts";

function ownerFixture(t: TestContext, options?: StoreOptions) {
    const temp = realpathSync.native(mkdtempSync(join(tmpdir(), "owner-manifest-")));
    const directory = join(temp, "project");
    mkdirSync(directory);
    writeFileSync(join(directory, "file.txt"), "fixture");
    const owner = { rootId: "33333333-3333-4333-8333-333333333333", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
    const binding: ProjectBinding = { projectId: "22222222-2222-4222-8222-222222222222", directory,
        rootId: owner.rootId, principalIdentity: "owner", sourceRevision: 3, worktreeId: "main", rootRevision: 1,
        members: [{ file: "file.txt" }] };
    let current: ProjectBinding | undefined = binding;
    const dbPath = join(temp, "workspace.sqlite");
    const contentPath = join(temp, "content");
    let workspace = WorkspaceStore.create(dbPath, owner, options);
    let store = ContentStore.create(contentPath);
    t.after(() => { workspace.close(); store.close(); rmSync(temp, { recursive: true, force: true }); });
    const authority = () => ProjectSourceAuthority.forWorkspace(store, workspace, () => current);
    const restart = () => {
        workspace.close();
        store.close();
        workspace = WorkspaceStore.open(dbPath, owner);
        store = ContentStore.open(contentPath);
        return authority();
    };
    return { binding, authority, restart, authorize: (next?: ProjectBinding) => { current = next; },
        get workspace() { return workspace; }, get store() { return store; } };
}

test("E17 WorkspaceStore opens old state unchanged and requires live project authority after restart", t => {
    const f = ownerFixture(t);
    const old = f.workspace.read();
    assert.ok(!Object.hasOwn(old, "sourceManifests"));
    const writer = f.restart();
    assert.deepEqual(f.workspace.read(), old);
    f.authorize();
    assert.throws(() => writer.publish());
    f.authorize({ ...f.binding, rootId: "foreign" });
    assert.throws(() => writer.publish());
    assert.equal(f.store.records().length, 0);
    f.authorize(f.binding);
    const ref = writer.publish();
    assert.equal(canonicalize(f.workspace.read()).includes(f.binding.directory), false);
    assert.throws(() => WorkspaceStore.open(f.workspace.path, old.binding), { code: "WriterLeaseStale" });
    const reader = f.restart();
    assert.deepEqual(reader.publishedReference(), ref);
    assert.deepEqual(reader.publish(), ref);
    assert.equal(f.store.records().length, 1);
    for (const change of [{ principalIdentity: "other" }, { worktreeId: "other" }, { rootRevision: 2 }]) {
        f.authorize({ ...f.binding, ...change });
        assert.throws(() => reader.resolve(ref));
    }
    f.authorize();
    assert.throws(() => reader.resolve(ref));
    assert.throws(() => f.restart().publishedReference());
    f.authorize({ ...f.binding, sourceRevision: 4 });
    const next = f.authority().publish();
    assert.deepEqual(f.restart().publishedReference(), next);
    assert.equal(Object.keys(f.workspace.read().sourceManifests!).length, 1);
    f.authorize(f.binding);
    assert.throws(() => f.authority().publish());
    assert.throws(() => f.authority().resolve(ref));
});

test("E17 WorkspaceStore validates source publication records and rolls back rejected writes", t => {
    const f = ownerFixture(t);
    const ref = f.authority().publish();
    const key = Object.keys(f.workspace.read().sourceManifests!)[0]!;
    for (const invalid of [{ wrong: ref }, { [key]: { ...ref, version: "x" } }, { [key]: { ...ref, extra: true } },
        { [key]: { ...ref, version: "1" } }, { [key]: { ...ref, digest: "f".repeat(64) } }]) {
        assert.throws(() => f.workspace.transaction(state => { state.sourceManifests = invalid; }), { code: "StateCorrupt" });
    }
    assert.deepEqual(f.restart().publishedReference(), ref);
});

test("E17 WorkspaceStore compares the live grant and previous pointer inside the writer transaction", t => {
    const f = ownerFixture(t);
    // Withdraw the binding exactly when the writer draft is active.
    const revoked = ProjectSourceAuthority.forWorkspace(f.store, f.workspace, () => {
        try { f.workspace.read(); } catch (error) {
            assert.ok(error instanceof TypeError);
            return undefined;
        }
        return f.binding;
    });
    assert.throws(() => revoked.publish());
    assert.equal(f.workspace.read().sourceManifests, undefined);
    const candidate = f.store.records()[0]!;
    assert.equal(candidate.state, "sealed");
    const injected = { id: candidate.artifactId, digest: candidate.digest, version: candidate.sourceRevision };
    f.authorize({ ...f.binding, sourceManifestRef: injected });
    assert.throws(() => f.authority().resolve(injected));
    f.authorize(f.binding);
    const winner = f.authority();
    let published: ImmutableReference | undefined;
    const rival = ProjectSourceAuthority.forWorkspace(f.store, f.workspace, () => {
        if (!published && f.store.records().length === 2) published = winner.publish();
        return f.binding;
    });
    assert.throws(() => rival.publish());
    assert.ok(published);
    assert.deepEqual(f.restart().publishedReference(), published);
});

test("E17 WorkspaceStore recovers the committed manifest after a lost acknowledgement", t => {
    const f = ownerFixture(t, { fault: stage => { if (stage === "after-commit") throw new Error("interrupted"); } });
    assert.throws(() => f.authority().publish(), { code: "StorageWriteFailed" });
    assert.ok(f.workspace.isClosed);
    const reader = f.restart();
    const ref = reader.publishedReference();
    assert.deepEqual(reader.publish(), ref);
    assert.equal(f.store.records().length, 1);
});

// The test owner's existing project row is the only durable publication pointer.
function fixture(t: TestContext, options?: ContentStoreOptions) {
    const temp = realpathSync.native(mkdtempSync(join(tmpdir(), "source-manifest-")));
    const directory = join(temp, "project");
    mkdirSync(directory);
    const file = "root.kicad_sch";
    const edit = (text: string) => writeFileSync(join(directory, file), text);
    edit("fixture");
    const binding: ProjectBinding = { projectId: "22222222-2222-4222-8222-222222222222", directory,
        rootId: "test", principalIdentity: "owner", sourceRevision: 3, worktreeId: "main", rootRevision: 1,
        members: [{ file, sheet: { path: "/", uuid: "11111111-1111-4111-8111-111111111111" } }] };
    const dbPath = join(temp, "workspace.sqlite");
    let db = new DatabaseSync(dbPath);
    let store = ContentStore.create(join(temp, "content"), options);
    t.after(() => { db.close(); store.close(); rmSync(temp, { recursive: true, force: true }); });
    db.exec("CREATE TABLE project (binding TEXT NOT NULL)");
    db.prepare("INSERT INTO project VALUES (?)").run(canonicalize(binding));
    const current = (): ProjectBinding => JSON.parse(String(db.prepare("SELECT binding FROM project").get()!.binding));
    const replace = (value: ProjectBinding) => db.prepare("UPDATE project SET binding = ?").run(canonicalize(value));
    const commit = (expected: ProjectBinding, next: ImmutableReference) =>
        db.prepare("UPDATE project SET binding = ? WHERE binding = ?")
            .run(canonicalize({ ...expected, sourceManifestRef: next }), canonicalize(expected)).changes === 1;
    const restart = () => {
        db.close();
        store.close();
        db = new DatabaseSync(dbPath);
        store = ContentStore.open(join(temp, "content"));
        return new ProjectSourceAuthority(store, current, commit);
    };
    return { get store() { return store; }, current, replace, commit, restart, edit, binding };
}

test("E17 publication survives restart and reuses only a current, verified project reference", t => {
    const f = fixture(t);
    const writer = new ProjectSourceAuthority(f.store, f.current, f.commit);
    const ref = writer.publish();
    assert.deepEqual(f.current().sourceManifestRef, ref);
    const reopened = f.restart();
    assert.deepEqual(reopened.publishedReference(), ref);
    assert.deepEqual(reopened.publish(), ref);
    assert.equal(f.store.records().length, 1);
    assert.equal(reopened.resolve(ref).files[0]!.bytes.toString(), "fixture");
    f.edit("changed");
    assert.throws(() => reopened.publishedReference());
    assert.throws(() => reopened.publish());
    f.replace({ ...f.current(), sourceRevision: 4 });
    const newer = reopened.publish();
    assert.equal(newer.version, "4");
    assert.throws(() => reopened.resolve(ref));
    const refreshed = f.restart();
    assert.deepEqual(refreshed.publishedReference(), newer);
    const published = f.current();
    for (const change of [{ sourceRevision: 3 }, { rootRevision: 2 }, { principalIdentity: "another" }]) {
        f.replace({ ...published, ...change });
        assert.throws(() => refreshed.publishedReference());
        assert.throws(() => refreshed.publish());
    }
    f.replace(published);
    f.store.remove(newer.id);
    const revoked = f.restart();
    assert.throws(() => revoked.publishedReference());
    assert.throws(() => revoked.publish());
});

test("E17 publication requires a trusted current binding and a durable owner transaction", t => {
    const f = fixture(t);
    const reader = new ProjectSourceAuthority(f.store, f.current);
    assert.throws(() => reader.publish());
    assert.throws(() => new ProjectSourceAuthority(f.store, () => undefined, f.commit).publish());
    assert.equal(f.store.records().length, 0);
    const sealed = reader.freeze();
    assert.throws(() => reader.resolve(sealed));
    assert.throws(() => new ProjectSourceAuthority(f.store, f.current, () => true).publish());
    assert.throws(() => f.restart().publishedReference());
    const interrupted = new ProjectSourceAuthority(f.store, f.current, (expected, next) => {
        if (!f.commit(expected, next)) return false;
        f.edit("changed");
        return true;
    });
    assert.throws(() => interrupted.publish());
    assert.throws(() => f.restart().publishedReference());
});

test("E17 competing publisher wins the project CAS and a stale candidate stays inaccessible", t => {
    const f = fixture(t);
    const winner = new ProjectSourceAuthority(f.store, f.current, f.commit);
    let losingRef: ImmutableReference | undefined;
    const loser = new ProjectSourceAuthority(f.store, f.current, (expected, next) => {
        losingRef = next;
        winner.publish();
        return f.commit(expected, next);
    });
    assert.throws(() => loser.publish());
    const reopened = f.restart();
    assert.notEqual(reopened.publishedReference().id, losingRef!.id);
    assert.throws(() => reopened.resolve(losingRef!));
});

test("E17 interrupted publication cannot expose a candidate and committed retries survive lost acknowledgement", t => {
    const f = fixture(t);
    const publish = (committed: boolean) => new ProjectSourceAuthority(f.store, f.current, (expected, next) => {
        if (committed) assert.equal(f.commit(expected, next), true);
        throw new Error("interrupted");
    }).publish();
    assert.throws(() => publish(false), /interrupted/u);
    assert.throws(() => f.restart().publishedReference());
    assert.throws(() => publish(true), /interrupted/u);
    const expected = f.current().sourceManifestRef;
    assert.ok(expected);
    assert.deepEqual(f.restart().publish(), expected);
});

test("E17 file drift while sealing is detected before the owner transaction", t => {
    const f = fixture(t, { fault: stage => { if (stage === "before-seal") f.edit("changed"); } });
    let called = false;
    const writer = new ProjectSourceAuthority(f.store, f.current, (expected, next) => {
        called = true;
        return f.commit(expected, next);
    });
    assert.throws(() => writer.publish());
    assert.equal(called, false);
    assert.equal(f.current().sourceManifestRef, undefined);
});
