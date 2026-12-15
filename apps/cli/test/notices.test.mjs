import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { cpSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../../../", import.meta.url));
const cli = join(root, "apps/cli");
const paths = ["LICENSE", "NOTICE", "PI-LICENSE.txt"];

function sandbox(t) {
    const cwd = mkdtempSync(join(tmpdir(), "Embit-notices-"));
    t.after(() => rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }));
    return cwd;
}

function run(cwd, app, args, exit = 0, nodeOptions = []) {
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: "",
        TEMP: cwd, TMP: cwd, HOME: cwd, USERPROFILE: cwd, LOCALAPPDATA: cwd, APPDATA: cwd,
        CHIPDECK_PRODUCT_ROOT: cwd, EMBIT_CLI_STATE_DIR: join(cwd, "state") };
    const before = readdirSync(cwd, { recursive: true }).sort();
    const result = spawnSync(process.execPath, [...nodeOptions, join(app, "bin/embit.mjs"), ...args],
        { cwd, env, windowsHide: true, encoding: "utf8", timeout: 15_000 });
    assert.equal(result.error?.code ?? result.status, exit, result.stderr);
    assert.deepEqual(readdirSync(cwd, { recursive: true }).sort(), before);
    return args.includes("--json") ? JSON.parse(result.stdout) : result.stdout;
}

test("AP20.01 offline help shows all three source notices in order, including the original Pi license", t => {
    const cwd = sandbox(t);
    writeFileSync(join(cwd, "LICENSE"), "wrong checkout");
    const notices = paths.map(path => {
        const bytes = readFileSync(join(root, path === "PI-LICENSE.txt" ? "vendor/pi/LICENSE" : path));
        return { path, sha256: createHash("sha256").update(bytes).digest("hex"), text: bytes.toString("utf8") };
    });
    const { version } = JSON.parse(readFileSync(join(cli, "package.json")));
    const receipt = { schemaVersion: 1, kind: "QueryResult", commandId: "command.help",
        action: "notices", state: "completed", data: { version, notices } };
    assert.match(run(cwd, cli, ["help"]), /embit help --notices/);
    assert.match(run(cwd, cli, ["help", "--command", "help"]), /--notices/);
    assert.equal(run(cwd, cli, ["help", "--notices"]), notices.map(n => `=== ${n.path} ===\n${n.text}\n`).join(""));
    assert.deepEqual(run(cwd, cli, ["help", "--notices", "--json"]), receipt);
    assert.deepEqual(run(cwd, cli, ["command", "command.help", "--json", "--notices"]), receipt);
});

test("AP20.01 rejects mixed help modes, repeated flags and user-supplied notice paths", t => {
    const cwd = sandbox(t);
    for (const extra of [["--command", "mcp"], ["--notices"], ["LICENSE"], ["--wait-timeout", "1"]]) {
        const result = run(cwd, cli, ["help", "--notices", ...extra, "--json"], 2);
        assert.equal(result.commandId, "command.help");
        assert.equal(result.error.code, "InvalidInput");
        assert.equal(result.data, undefined);
    }
});

test("AP20.01 packaged help uses only its own legal files and fails without partial output", t => {
    const cwd = sandbox(t);
    const product = join(cwd, "product");
    const app = join(product, "app");
    mkdirSync(app, { recursive: true });
    for (const item of ["src", "bin", "package.json"]) cpSync(join(cli, item), join(app, item), { recursive: true });
    for (const path of paths) writeFileSync(join(product, path), "同版 " + path);
    const args = ["help", "--notices", "--json"];
    assert.deepEqual(run(cwd, app, args).data.notices.map(n => n.text), paths.map(path => "同版 " + path));
    const alias = join(cwd, "安装目录");
    symlinkSync(product, alias, "junction");
    assert.deepEqual(run(cwd, join(alias, "app"), args, 0, ["--preserve-symlinks", "--preserve-symlinks-main"])
        .data.notices.map(n => n.text), paths.map(path => "同版 " + path));
    rmSync(join(product, "PI-LICENSE.txt"));
    writeFileSync(join(cwd, "PI-LICENSE.txt"), "wrong package");
    assert.equal(run(cwd, app, ["help", "--notices"], 4), "");
    const missing = run(cwd, app, args, 4);
    assert.equal(missing.error.code, "CapabilityUnavailable");
    assert.match(missing.error.message, /PI-LICENSE\.txt/);
    assert.equal(missing.data, undefined);
    writeFileSync(join(product, "PI-LICENSE.txt"), Buffer.from([0xff]));
    assert.equal(run(cwd, app, args, 4).error.code, "CapabilityUnavailable");
    writeFileSync(join(product, "NOTICE"), "   ");
    assert.match(run(cwd, app, args, 4).error.message, /NOTICE/);
});
