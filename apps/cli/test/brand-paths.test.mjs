import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, existsSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { stateRoot } from "../src/state.mjs";
import { agentDir } from "../src/backends/skills.mjs";
import { sessionsRoot } from "../src/backends/sessions.mjs";
import { piBundlePath, runPiJson, productRoot } from "../src/backends/pi.mjs";
import { listPlugins } from "../src/backends/plugins.mjs";

test("Embit fresh state and legacy fallback select directories without moving data", t => {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-embit-paths-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const env = { LOCALAPPDATA: root, USERPROFILE: root };
    assert.equal(stateRoot(env), join(root, "Embit"));
    assert.equal(agentDir(env), join(root, ".embit", "agent"));
    assert.equal(existsSync(join(root, "Embit")), false);
    const oldState = join(root, "ChipDeck");
    const oldAgent = join(root, ".chipdeck", "agent");
    mkdirSync(oldState); mkdirSync(oldAgent, { recursive: true });
    assert.equal(stateRoot(env), oldState);
    assert.equal(agentDir(env), oldAgent);
    assert.equal(sessionsRoot(env), join(oldAgent, "sessions"));
    mkdirSync(join(root, "Embit")); mkdirSync(join(root, ".embit", "agent"), { recursive: true });
    assert.equal(stateRoot(env), join(root, "Embit"));
    assert.equal(agentDir(env), join(root, ".embit", "agent"));
    assert.equal(existsSync(oldState), true); assert.equal(existsSync(oldAgent), true);
});

test("EMBIT environment overrides take precedence while CHIPDECK overrides remain accepted", () => {
    for (const [fn, suffix] of [[stateRoot, "CLI_STATE_DIR"], [agentDir, "CODING_AGENT_DIR"], [sessionsRoot, "SESSION_DIR"], [piBundlePath, "PI_BUNDLE"]]) {
        assert.equal(fn({ ["CHIPDECK_" + suffix]: "old" }), "old");
        assert.equal(fn({ ["CHIPDECK_" + suffix]: "old", ["EMBIT_" + suffix]: "new" }), "new");
    }
});

test("Embit project plugin settings prefer the new location with legacy fallback", t => {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-embit-project-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const env = { EMBIT_CODING_AGENT_DIR: join(root, "agent") };
    mkdirSync(join(root, ".chipdeck"));
    writeFileSync(join(root, ".chipdeck", "settings.json"), JSON.stringify({packages:["old-package"]}));
    assert.equal(listPlugins(env, root).packages[0].source, "old-package");
    mkdirSync(join(root, ".embit"));
    assert.deepEqual(listPlugins(env, root).packages, [], "new project namespace must not inherit legacy plugins when its settings file is absent");
    writeFileSync(join(root, ".embit", "settings.json"), JSON.stringify({packages:["new-package"]}));
    assert.equal(listPlugins(env, root).packages[0].source, "new-package");
});


test("legacy-only per-project config blocks Pi dispatch without copying or ignoring it", t => {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-embit-pi-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    mkdirSync(join(root, ".chipdeck"));
    const oldFile = join(root, ".chipdeck", "settings.json");
    writeFileSync(oldFile, "{\"packages\":[]}");
    const bundle = join(root, "fake-pi.mjs");
    const sentinel = join(root, "dispatched");
    writeFileSync(bundle, `import {writeFileSync} from 'node:fs'; writeFileSync(${JSON.stringify(sentinel)},'yes'); console.log('{}');`);
    const ctx = { cwd: root, env: { EMBIT_PI_BUNDLE: bundle, EMBIT_CODING_AGENT_DIR: join(root, "agent") } };
    assert.throws(() => runPiJson(ctx, []), /显式迁移/);
    assert.equal(existsSync(sentinel), false);
    assert.equal(existsSync(join(root, ".embit")), false);
    mkdirSync(join(root, ".embit"));
    assert.deepEqual(runPiJson(ctx, []), {});
    assert.equal(existsSync(sentinel), true);
    assert.equal(existsSync(oldFile), true);
});


test("assembled product discovery skips app manifest to find the actual bundled runtime", t => {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-embit-layout-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const app = join(root, "app");
    const backend = join(app, "src", "backends");
    mkdirSync(backend, { recursive: true });
    writeFileSync(join(app, "package.json"), JSON.stringify({name:"embit", piConfig:{name:"embit"}}));
    assert.equal(productRoot(backend), app);
    writeFileSync(join(root, "package.json"), JSON.stringify({name:"embit", piConfig:{name:"embit"}}));
    mkdirSync(join(root, "dist", "bundle"), { recursive: true });
    writeFileSync(join(root, "dist", "bundle", "cli.js"), "");
    assert.equal(productRoot(backend), root);
});
