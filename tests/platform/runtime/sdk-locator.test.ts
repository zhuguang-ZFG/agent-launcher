// The packaged workspace runtime cannot rely on the repository vendor tree: the
// launch surface must name the Pi SDK entry explicitly, or Pi's own package dir.
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { piSdkEntryPath } from "../../../packages/agent-runtime/src/sdk.ts";

function scratch(t: TestContext): string {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-pi-sdk-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

function setEnv(t: TestContext, key: string, value: string | undefined): void {
    const previous = process.env[key];
    if (value === undefined) delete process.env[key];
    else process.env[key] = value;
    t.after(() => {
        if (previous === undefined) delete process.env[key];
        else process.env[key] = previous;
    });
}

test("F09 SDK locator honours an explicit packaged entry", t => {
    const directory = scratch(t);
    const entry = join(directory, "index.js");
    writeFileSync(entry, "export {};\n");
    setEnv(t, "EMBIT_PI_SDK_ENTRY", entry);
    setEnv(t, "PI_PACKAGE_DIR", undefined);
    assert.equal(piSdkEntryPath(), entry);
});

test("F09 SDK locator rejects missing or relative explicit entries", t => {
    const directory = scratch(t);
    setEnv(t, "EMBIT_PI_SDK_ENTRY", join(directory, "missing.js"));
    setEnv(t, "PI_PACKAGE_DIR", undefined);
    assert.throws(() => piSdkEntryPath(), { code: "RuntimeUnavailable" });
    setEnv(t, "EMBIT_PI_SDK_ENTRY", "dist/index.js");
    assert.throws(() => piSdkEntryPath(), { code: "RuntimeUnavailable" });
});

test("F09 SDK locator resolves PI_PACKAGE_DIR/dist/bundle/index.js", t => {
    const directory = scratch(t);
    mkdirSync(join(directory, "dist", "bundle"), { recursive: true });
    const entry = join(directory, "dist", "bundle", "index.js");
    writeFileSync(entry, "export {};\n");
    setEnv(t, "EMBIT_PI_SDK_ENTRY", undefined);
    setEnv(t, "PI_PACKAGE_DIR", directory);
    assert.equal(piSdkEntryPath(), entry);
    writeFileSync(join(directory, "dist", "bundle", "index.js"), "// replace still present\n");
    setEnv(t, "PI_PACKAGE_DIR", join(directory, "absent"));
    assert.throws(() => piSdkEntryPath(), { code: "RuntimeUnavailable" });
});
