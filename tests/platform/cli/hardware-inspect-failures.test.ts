import assert from "node:assert/strict";
import { join } from "node:path";
import test from "node:test";
import { fixture } from "./harness.ts";

type Receipt = {
    kind: string;
    commandId: string;
    state: string;
    data?: Record<string, unknown>;
    error?: { code: string; message: string };
};

function receipt(stdout: string): Receipt {
    const value = JSON.parse(stdout) as Receipt;
    assert.equal(value.commandId, "hardware.inspect");
    return value;
}

function inspect(run: ReturnType<typeof fixture>["run"], path: string) {
    return run(["command", "hardware.inspect", "--path", path, "--json"]);
}

function assertInvalidInput(result: ReturnType<ReturnType<typeof fixture>["run"]>) {
    assert.equal(result.status, 2, `${result.stdout}\n${result.stderr}`);
    const value = receipt(result.stdout);
    assert.equal(value.kind, "OperationReceipt");
    assert.equal(value.state, "failed");
    assert.equal(value.error?.code, "InvalidInput");
    assert.equal("sourceId" in value, false, "rejected input must not claim a registered source");
    assert.doesNotMatch(result.stderr, /\bat\s+.*\(/u, "expected input errors must not leak a stack trace");
}

test("hardware.inspect returns structured errors for inaccessible and invalid source files", async (t) => {
    const { root, run, write } = fixture(t);

    await t.test("missing path", () => {
        const result = inspect(run, join(root, "missing.kicad_sch"));
        assertInvalidInput(result);
        assert.match(receipt(result.stdout).error!.message, /不存在或不可访问/u);
    });

    await t.test("invalid UTF-8", () => {
        const path = write("invalid-utf8.kicad_sch", Buffer.from([0xc3, 0x28, 0x0a]));
        const result = inspect(run, path);
        assertInvalidInput(result);
        assert.match(receipt(result.stdout).error!.message, /有效 UTF-8/u);
    });

    await t.test("over-limit file", () => {
        const path = write("oversize.net", Buffer.alloc(4 * 1024 * 1024 + 1, 0x61));
        const result = inspect(run, path);
        assertInvalidInput(result);
        assert.match(receipt(result.stdout).error!.message, /超过解析上限/u);
    });

    await t.test("unrecognized file format", () => {
        const path = write("unknown.txt", "not a KiCad netlist or schematic\n");
        const result = inspect(run, path);
        assertInvalidInput(result);
        assert.match(receipt(result.stdout).error!.message, /不是可识别的 KiCad/u);
    });
});

test("hardware.inspect preserves parser failures as explicit failed analysis results", async (t) => {
    const { write, run } = fixture(t);
    const cases = [
        {
            name: "malformed S-expression",
            path: write("malformed.kicad_sch", "(kicad_sch (version 20250114)\n"),
            code: "unbalanced-open",
        },
        {
            name: "unsupported format version",
            path: write("unsupported-version.kicad_sch", "(kicad_sch (version 20250115) (uuid \"unsupported-root\"))\n"),
            code: "unsupported-version",
        },
    ];

    for (const item of cases) {
        await t.test(item.name, () => {
            const result = inspect(run, item.path);
            assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
            const value = receipt(result.stdout);
            assert.equal(value.kind, "QueryResult");
            assert.equal(value.state, "completed");
            assert.equal(value.data?.ok, false);
            assert.equal(value.data?.completeness, "failed");
            assert.ok(Number(value.data?.errors) > 0);
            assert.ok((value.data?.diagnosticCodes as string[]).includes(item.code));
            assert.equal("sourceId" in value.data!, false,
                "analysis of a malformed source must not persist or claim source registration");
        });
    }
});
