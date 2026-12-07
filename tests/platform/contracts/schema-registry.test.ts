import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { loadContractRegistry } from "../../../packages/contracts/src/index.ts";

const rootSchema = { $defs: { Root: { $ref: "#/$defs/Target" } } };
const target = { $defs: { Target: { type: "string" } } };
const unrelated = { $defs: { Unrelated: { type: "string" } } };

test("schema digest binds the exact transitive raw files with stable UTF-16 ordering", () => {
    const directory = mkdtempSync(join(tmpdir(), "ChipDeck-contract-"));
    const write = (name: string, text: string) => writeFileSync(join(directory, name), text);
    const sha256 = (text: string) => createHash("sha256").update(text).digest("hex");
    try {
        const rootBytes = JSON.stringify(rootSchema);
        const targetBytes = JSON.stringify(target);
        write("z-root.json", rootBytes);
        write("a-target.json", targetBytes);
        write("other.json", JSON.stringify(unrelated));
        const original = loadContractRegistry(directory);
        const manifest = '{"files":[{"path":"a-target.json","sha256":"' + sha256(targetBytes) +
            '"},{"path":"z-root.json","sha256":"' + sha256(rootBytes) + '"}],"rootContract":"Root"}';
        assert.equal(original.schemaDigest("Root"), sha256(manifest));

        write("other.json", JSON.stringify(unrelated) + " ");
        assert.equal(loadContractRegistry(directory).schemaDigest("Root"), original.schemaDigest("Root"));

        write("a-target.json", targetBytes + " ");
        const withWhitespace = loadContractRegistry(directory);
        assert.notEqual(withWhitespace.schemaDigest("Root"), original.schemaDigest("Root"));
        assert.doesNotThrow(() => withWhitespace.validateSchema("Root", "payload"));

        write("a-target.json", '{"$defs":{"Target":{"type":"number"}}}');
        const changed = loadContractRegistry(directory);
        assert.notEqual(changed.schemaDigest("Root"), withWhitespace.schemaDigest("Root"));
        assert.throws(() => changed.validateSchema("Root", "payload"), { code: "InvalidContract" });
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("schema registration rejects unsupported keywords and cyclic references", () => {
    const directory = mkdtempSync(join(tmpdir(), "ChipDeck-contract-"));
    try {
        const file = join(directory, "schema.json");
        writeFileSync(file, '{"$defs":{"Root":{"type":"string","maxLenght":3}}}');
        assert.throws(() => loadContractRegistry(directory), { code: "InvalidSchema" });
        writeFileSync(file, '{"$defs":{"Root":{"$ref":"#/$defs/Loop"},"Loop":{"$ref":"#/$defs/Root"}}}');
        assert.throws(() => loadContractRegistry(directory), { code: "InvalidSchema" });
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});
