import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import {
    EspIdfPlanError,
    planEspIdfBuild,
    runEspIdfBuild,
    type ArtifactReader,
    type EspIdfBuildInput,
    type ProcessRunner,
    type ProcessRunResult,
} from "../../../packages/embedded-tools/src/build/adapters/esp-idf-build.ts";

const PROJECT = "C:/work/blinky";
const BUILD = "C:/work/blinky/build";

function sha(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function enc(s: string): Uint8Array {
    return new TextEncoder().encode(s);
}

function readerFrom(files: Record<string, string>): ArtifactReader {
    const map = new Map(Object.entries(files).map(([k, v]) => [k, enc(v)]));
    return {
        read(path: string) {
            return map.get(path) ?? null;
        },
        list(dir: string) {
            const prefix = `${dir.replace(/[\\/]+$/u, "")}/`;
            const names = new Set<string>();
            for (const key of map.keys()) {
                if (key.startsWith(prefix)) names.add(key.slice(prefix.length).split("/")[0] ?? key);
            }
            return [...names];
        },
    };
}

function fullArtifacts(): Record<string, string> {
    return {
        [`${BUILD}/bootloader/bootloader.bin`]: "BOOTLOADER",
        [`${BUILD}/partition_table/partition-table.bin`]: "PARTITION",
        [`${BUILD}/blinky.bin`]: "APPBIN",
        [`${BUILD}/blinky.elf`]: "APPELF",
    };
}

function fakeRunner(result: ProcessRunResult, calls: unknown[] = []): ProcessRunner {
    return {
        run(command, args, options) {
            calls.push({ command, args: [...args], options });
            return result;
        },
    };
}

function planWith(overrides: Partial<EspIdfBuildInput> = {}) {
    return planEspIdfBuild({
        projectDir: PROJECT,
        buildDir: BUILD,
        target: "esp32s3",
        projectName: "blinky",
        timeoutMs: 1234,
        ...overrides,
    });
}

test("happy path verifies ELF/BIN/bootloader/partition digests and runs once with inert argv", async () => {
    const calls: unknown[] = [];
    const plan = planWith({
        envAllowlist: { IDF_CCACHE_ENABLE: "1" },
        inputProof: { status: "provided", ref: "proof-1", digest: "a".repeat(64) },
    });
    const result = await runEspIdfBuild(
        plan,
        fakeRunner({ exitCode: 0, stdout: "build ok", stderr: "" }, calls),
        readerFrom(fullArtifacts()),
    );

    assert.equal(result.status, "succeeded");
    assert.equal(result.exitCode, 0);
    assert.equal(result.cancelled, false);
    assert.equal(result.timedOut, false);
    assert.deepEqual([...result.argv], ["-B", BUILD, "-DIDF_TARGET=esp32s3", "build"]);
    assert.equal(calls.length, 1);
    const call = calls[0] as { command: string; args: string[]; options: { cwd: string; timeoutMs: number; env: Record<string, string> } };
    assert.equal(call.command, "idf.py");
    assert.deepEqual(call.args, ["-B", BUILD, "-DIDF_TARGET=esp32s3", "build"]);
    assert.equal(call.options.cwd, PROJECT);
    assert.equal(call.options.timeoutMs, 1234);
    assert.deepEqual(call.options.env, { IDF_CCACHE_ENABLE: "1" });

    assert.equal(result.inputProof.status, "provided");
    assert.deepEqual(result.missingArtifacts, []);
    const byRole = new Map(result.artifacts.map((a) => [a.role, a]));
    assert.equal(byRole.get("bootloader")?.sha256, sha(enc("BOOTLOADER")));
    assert.equal(byRole.get("partition-table")?.sha256, sha(enc("PARTITION")));
    assert.equal(byRole.get("application-bin")?.sha256, sha(enc("APPBIN")));
    assert.equal(byRole.get("application-bin")?.size, 6);
    assert.equal(byRole.get("application-elf")?.sha256, sha(enc("APPELF")));
    assert.equal(byRole.get("application-elf")?.size, 6);
    assert.ok(result.artifacts.every((a) => a.exists && a.valid));
});

test("compile and CMake diagnostics parse into structured source refs", async () => {
    const stderr = [
        "C:/work/blinky/main/blink.c:18:9: error: undeclared identifier 'x'",
        "C:/work/blinky/main/blink.c:20: warning: unused variable 'y'",
        "CMake Error at C:/work/blinky/CMakeLists.txt:42: broken component",
        "some ordinary build noise",
    ].join("\n");
    const result = await runEspIdfBuild(
        planWith(),
        fakeRunner({ exitCode: 2, stdout: "", stderr }),
        readerFrom(fullArtifacts()),
    );

    assert.equal(result.status, "failed");
    assert.equal(result.exitCode, 2);
    assert.equal(result.diagnostics.length, 3);
    assert.deepEqual(
        result.diagnostics.map((d) => [d.severity, d.path, d.line, d.column]),
        [
            ["error", "C:/work/blinky/main/blink.c", 18, 9],
            ["warning", "C:/work/blinky/main/blink.c", 20, undefined],
            ["error", "C:/work/blinky/CMakeLists.txt", 42, undefined],
        ],
    );
    assert.match(result.diagnostics[0]?.message ?? "", /undeclared identifier/);
    assert.equal(result.diagnostics[2]?.source, "cmake");
    assert.deepEqual(result.artifacts, []);
});

test("timeout maps to timeout status and does not verify artifacts", async () => {
    const result = await runEspIdfBuild(
        planWith(),
        fakeRunner({ exitCode: null, stdout: "", stderr: "", timedOut: true }),
        readerFrom(fullArtifacts()),
    );
    assert.equal(result.status, "timeout");
    assert.equal(result.timedOut, true);
    assert.equal(result.exitCode, null);
    assert.deepEqual(result.artifacts, []);
});

test("nonzero exit without diagnostics maps to failed with honest exit code", async () => {
    const result = await runEspIdfBuild(
        planWith(),
        fakeRunner({ exitCode: 1, stdout: "FAILED", stderr: "ninja: build stopped" }),
        readerFrom(fullArtifacts()),
    );
    assert.equal(result.status, "failed");
    assert.equal(result.exitCode, 1);
    assert.equal(result.cancelled, false);
    assert.deepEqual(result.diagnostics, []);
    assert.match(result.message, /code 1/);
});

test("missing artifact after exit 0 is an explicit failure, never success", async () => {
    const files = fullArtifacts();
    delete files[`${BUILD}/blinky.elf`];
    const result = await runEspIdfBuild(
        planWith(),
        fakeRunner({ exitCode: 0, stdout: "build ok", stderr: "" }),
        readerFrom(files),
    );
    assert.equal(result.status, "failed");
    assert.deepEqual(result.missingArtifacts, ["blinky.elf"]);
    const elf = result.artifacts.find((a) => a.role === "application-elf");
    assert.equal(elf?.exists, false);
    assert.equal(elf?.valid, false);
    assert.equal(elf?.sha256, undefined);
});

test("secret-like env keys are rejected at plan time", () => {
    assert.throws(
        () => planWith({ envAllowlist: { MY_SECRET_TOKEN: "x" } }),
        (err: unknown) => err instanceof EspIdfPlanError && /secret-like/.test(err.message),
    );
    assert.throws(
        () => planWith({ envAllowlist: ["API_KEY"], env: { API_KEY: "x" } }),
        EspIdfPlanError,
    );
    const ok = planWith({ envAllowlist: { IDF_CCACHE_ENABLE: "1" } });
    assert.equal(ok.env["IDF_CCACHE_ENABLE"], "1");
});

test("invalid target and relative/escaping paths are rejected", () => {
    assert.throws(() => planWith({ target: "esp999" }), EspIdfPlanError);
    assert.throws(() => planWith({ target: "ESP32" }), EspIdfPlanError);
    assert.throws(() => planWith({ projectDir: "relative/app" }), /absolute/);
    assert.throws(() => planWith({ buildDir: "build" }), /absolute/);
    assert.throws(() => planWith({ projectDir: "C:/work/../escape" }), /\.\./);
    assert.throws(() => planWith({ toolchain: "idf.py; rm -rf /" }), EspIdfPlanError);
});

test("pre-aborted signal is blocked/cancelled and the runner is never invoked", async () => {
    const calls: unknown[] = [];
    const controller = new AbortController();
    controller.abort();
    const result = await runEspIdfBuild(
        planWith(),
        fakeRunner({ exitCode: 0, stdout: "", stderr: "" }, calls),
        readerFrom(fullArtifacts()),
        { signal: controller.signal },
    );
    assert.equal(result.status, "blocked");
    assert.equal(result.cancelled, true);
    assert.equal(result.exitCode, null);
    assert.equal(result.inputProof.status, "missing");
    assert.equal(calls.length, 0);
});
