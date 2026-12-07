import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";
import type { ApiContractRef, BootstrapHello } from "../../../packages/contracts/src/index.ts";

const fixtures: { id: string; client: BootstrapHello; host: BootstrapHello; contracts?: ApiContractRef[]; error?: string }[] =
    JSON.parse(readFileSync(new URL("./scenarios/compatibility.json", import.meta.url), "utf8"));
for (const fixture of fixtures) {
    test(fixture.id, () => {
        const negotiate = () => contracts.negotiateContracts(fixture.client, fixture.host);
        if (fixture.error) {
            assert.throws(negotiate, { code: fixture.error });
        } else {
            const agreement = negotiate();
            assert.deepEqual(agreement.contracts, fixture.contracts);
            contracts.verifyNegotiation(fixture.client, fixture.host, agreement);
            assert.throws(() => contracts.verifyNegotiation(fixture.client, fixture.host, {
                ...agreement, negotiationDigest: "f".repeat(64),
            }), { code: "CapabilityNegotiationFailed" });
        }
    });
}

test("upgrade preserves exact status and cancel for in-flight operations", () => {
    const original = [
        { ...fixtures[0].client.requiredContracts[0], id: "chipdeck.status" },
        { ...fixtures[0].client.requiredContracts[0], id: "chipdeck.cancel" },
    ];
    assert.doesNotThrow(() => contracts.verifyUpgradeContracts(original, original));
    assert.throws(() => contracts.verifyUpgradeContracts(original, [original[0]]), { code: "CapabilityNegotiationFailed" });
});
