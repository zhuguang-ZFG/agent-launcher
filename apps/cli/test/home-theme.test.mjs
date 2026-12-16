import assert from "node:assert/strict";
import test from "node:test";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { renderHome } from "../src/home.mjs";

function fixture(t, { isTTY, env = {} } = {}) {
    const root = mkdtempSync(join(tmpdir(), "embit-cli-home-theme-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const chunks = [];
    const stdout = {
        isTTY,
        write(value) {
            chunks.push(String(value));
            return true;
        },
        get text() {
            return chunks.join("");
        },
    };
    const ctx = {
        env: {
            ...env,
            EMBIT_PI_BUNDLE: join(root, "missing", "pi.js"),
            EMBIT_CODING_AGENT_DIR: join(root, "agent"),
            EMBIT_SESSION_DIR: join(root, "sessions"),
        },
        cwd: root,
        stdout,
        stderr: { write() { return true; } },
        stdinIsTTY: Boolean(isTTY),
    };
    return { ctx, root, stdout };
}

test("AP25.02 human TTY home uses branded hierarchy and semantic state colors", (t) => {
    const { ctx, root, stdout } = fixture(t, { isTTY: true });
    assert.equal(renderHome(ctx, { json: false, root }), 0);
    assert.match(stdout.text, /\u001b\[1;36mEmbit .*嵌入式工作台首页\u001b\[0m/);
    assert.match(stdout.text, /\u001b\[1m首次使用/);
    assert.match(stdout.text, /\u001b\[1;32m\[就绪\]\u001b\[0m/);
    assert.match(stdout.text, /\u001b\[1;33m\[缺项\]\u001b\[0m/);
    assert.match(stdout.text, /embit project list/);
});

test("AP25.02 home stays plain when stdout is redirected", (t) => {
    const { ctx, root, stdout } = fixture(t, { isTTY: false });
    assert.equal(renderHome(ctx, { json: false, root }), 0);
    assert.match(stdout.text, /\[就绪\]/);
    assert.doesNotMatch(stdout.text, /\u001b\[/);
});

test("AP25.02 non-empty NO_COLOR disables home styling", (t) => {
    const { ctx, root, stdout } = fixture(t, { isTTY: true, env: { NO_COLOR: "1" } });
    assert.equal(renderHome(ctx, { json: false, root }), 0);
    assert.match(stdout.text, /Embit .*嵌入式工作台首页/);
    assert.doesNotMatch(stdout.text, /\u001b\[/);
});

test("AP25.02 TERM=dumb disables home styling", (t) => {
    const { ctx, root, stdout } = fixture(t, { isTTY: true, env: { TERM: "dumb" } });
    assert.equal(renderHome(ctx, { json: false, root }), 0);
    assert.doesNotMatch(stdout.text, /\u001b\[/);
});

test("AP22.02 JSON home is a single ANSI-free receipt even on a color-capable TTY", (t) => {
    const { ctx, root, stdout } = fixture(t, { isTTY: true });
    assert.equal(renderHome(ctx, { json: true, root }), 0);
    assert.doesNotMatch(stdout.text, /\u001b\[/);
    const receipt = JSON.parse(stdout.text);
    assert.equal(receipt.commandId, "home");
    assert.equal(receipt.kind, "QueryResult");
});
