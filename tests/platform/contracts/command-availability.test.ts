import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";
import type { CommandAvailability, CommandAvailabilityRequest } from "../../../packages/contracts/src/index.ts";

const fixtures = JSON.parse(readFileSync(new URL("./fixtures/commands.json", import.meta.url), "utf8"));
const request: CommandAvailabilityRequest = fixtures.find((entry: { id: string }) => entry.id === "draft-request").input;
const response: CommandAvailability = fixtures.find((entry: { id: string }) => entry.id === "needs-input-reply").input;

test("availability binds the exact view and input digests", () => {
    const { contextDigest, parametersDigest } = contracts.commandQueryDigests(request);
    const reply = { ...response, contextDigest, parametersDigest };
    assert.equal(contracts.matchesCommandAvailability(request, reply), true);
    assert.equal(contracts.matchesCommandAvailability({ ...request, action: "apply" }, reply), false);
    assert.equal(contracts.matchesCommandAvailability({ ...request, parametersDraft: {} }, reply), false);
    assert.equal(contracts.matchesCommandAvailability({ ...request, query: { ...request.query, viewId: request.query.queryId } }, reply), false);
    assert.equal(contracts.matchesCommandAvailability({ ...request, query: { ...request.query, inputRevision: 100 } }, reply), false);
    assert.equal(contracts.matchesCommandAvailability({ ...request, context: { ...request.context, permissionEpoch: 100 } }, reply), false);
});
