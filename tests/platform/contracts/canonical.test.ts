import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { canonicalJson, canonicalDigest } from "../../../packages/contracts/src/index.ts";

const vectors: { id: string; raw: string; canonical: string }[] = JSON.parse(
    readFileSync(new URL("./canonical-vectors.json", import.meta.url), "utf8"),
);
for (const { id, raw, canonical } of vectors) {
    test(id, () => {
        assert.equal(canonicalJson(Buffer.from(raw)), canonical);
        assert.equal(canonicalDigest(Buffer.from(raw)), createHash("sha256").update(canonical).digest("hex"));
    });
}
