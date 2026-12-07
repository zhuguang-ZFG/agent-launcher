import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";

interface Fixture {
    id: string;
    contract: string;
    input?: unknown;
    raw?: string;
    rawBase64?: string;
    valid: boolean;
    error?: string;
}

const directory = new URL("./fixtures/", import.meta.url);
for (const file of readdirSync(directory).sort().filter(file => file.endsWith(".json"))) {
    const fixtures: Fixture[] = JSON.parse(readFileSync(new URL(file, directory), "utf8"));
    assert.ok(fixtures.length);
    for (const fixture of fixtures) {
        test(fixture.id, () => {
            assert.equal(["input", "raw", "rawBase64"].filter(key => Object.hasOwn(fixture, key)).length, 1);
            assert.equal(typeof contracts.decodeContract, "function");
            const frame = fixture.rawBase64 !== undefined ? Buffer.from(fixture.rawBase64, "base64") :
                fixture.raw ?? contracts.canonicalize(fixture.input);
            if (fixture.valid) {
                assert.doesNotThrow(() => contracts.decodeContract(fixture.contract, frame));
            } else {
                assert.throws(() => contracts.decodeContract(fixture.contract, frame), { code: fixture.error ?? "InvalidContract" });
            }
        });
    }
}
