import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import {
    decodeCommand, decodeContract, decodeFirmwareInspectReceipt, MAX_FRAME_BYTES, negotiateContracts, schemaDigest,
    validateContract, verifyNegotiation,
} from "../../../packages/contracts/src/index.ts";
import type {
    ApiContractRef, BootstrapHello, FirmwareInspection, FirmwareInspectReport, FirmwareInspectRequest, FirmwareInspectResult,
} from "../../../packages/contracts/src/index.ts";
import { MAX_FIRMWARE_BYTES, MAX_HEX_RECORDS, MAX_SEGMENTS } from "../../../packages/embedded-tools/src/analysis/types.ts";
import type { FirmwareInspection as AnalysisOutput } from "../../../packages/embedded-tools/src/analysis/types.ts";

const digest = "a".repeat(64);
const id = (n: number) => "abcd0000-0000-0000-0000-00000000000" + n;
const references = {
    artifactRef: { id: id(1), digest }, artifactManifestRef: { id: id(2), digest }, buildResultRef: { id: id(3), digest },
};
const request: FirmwareInspectRequest = { ...references, projectId: id(4), worktreeId: id(5), format: "auto" };
const ref = (schemaId: string): ApiContractRef => ({
    id: "firmware.inspect", apiVersion: "1.0.0", schemaId, schemaDigest: schemaDigest(schemaId),
});
const elf: FirmwareInspection = {
    format: "elf", fileBytes: 256, bitness: 64, endianness: "big", elfType: 2, machine: 40, sectionCount: 0,
    entryPoint: "0xffffffffffffffff", limitations: ["static"], loadSegments: [{
        fileOffset: 0, fileSize: 128, memorySize: "0x80", virtualAddress: "0x1000",
        physicalAddress: "0x2000", flags: 5, alignment: "0x1000",
    }],
};
const hex: FirmwareInspection = {
    format: "intel-hex", fileBytes: 26, recordCount: 2, dataBytes: 1, entryPoint: null, entryPointKind: null,
    segments: [{ address: "0x1000", bytes: 1 }], limitations: ["static"],
};
const analysis = () => ({ sourceDigest: digest, environmentDigest: "b".repeat(64), analysisContract: ref("FirmwareInspection") });
const report = (inspection: FirmwareInspection): FirmwareInspectReport => ({ schemaVersion: 1, request, ...analysis(), inspection });
const invalid = (name: string, value: unknown) =>
    assert.throws(() => decodeContract(name, JSON.stringify(value)), { code: "InvalidContract" });

test("firmware.inspect requires sealed references", () => {
    const command = { protocolVersion: 1, negotiationDigest: digest, operationId: id(6), workspaceId: id(7),
        name: "firmware.inspect", payload: request };
    assert.deepEqual(structuredClone(decodeCommand(JSON.stringify(command), command.name, "FirmwareInspectRequest")), command);
    for (const field of ["path", "url", "device", "bytes", "operationId", "workspaceId", "sourceDigest"]) {
        assert.throws(() => decodeCommand(JSON.stringify({ ...command, payload: { ...request, [field]: digest } }),
            command.name, "FirmwareInspectRequest"), { code: "InvalidContract" });
    }
    for (const key of Object.keys(request)) invalid("FirmwareInspectRequest", { ...request, [key]: undefined });
    for (const key of Object.keys(references)) {
        for (const change of [{ digest: digest.toUpperCase() }, { id: "path" }, { path: "main.elf" }]) {
            invalid("FirmwareInspectRequest", { ...request, [key]: { ...references.artifactRef, ...change } });
        }
    }
    for (const change of [{ projectId: id(4).toUpperCase() }, { worktreeId: "" }, { format: "bin" }]) {
        invalid("FirmwareInspectRequest", { ...request, ...change });
    }
});

test("firmware.inspect constrains static results", () => {
    const result: FirmwareInspectResult = { ...references, ...analysis(), format: "elf", fileBytes: elf.fileBytes,
        reportRef: { id: id(6), digest }, evidenceKind: "static-analysis" };
    assert.deepEqual(structuredClone(decodeContract("FirmwareInspectResult", JSON.stringify(result))), result);
    const receipt = { operationId: id(7), state: "succeeded", result };
    const wire = JSON.stringify(receipt).padEnd(65536);
    assert.deepEqual(structuredClone(decodeFirmwareInspectReceipt(wire)), receipt);
    assert.throws(() => decodeFirmwareInspectReceipt(wire + " "), { code: "FrameTooLarge" });
    const error = { code: "ToolFailed", message: "Failed", retryable: false, diagnosticId: id(8) };
    const failure = { operationId: id(7), state: "failed", error };
    assert.deepEqual(structuredClone(decodeFirmwareInspectReceipt(JSON.stringify(failure))), failure);
    for (const value of [{ ...receipt, error }, { ...receipt, result: undefined }, { ...receipt, state: "cancelled" },
        { ...receipt, result: { ...result, format: "auto" } }, { ...failure, error: { ...error, retryable: true } }]) {
        assert.throws(() => decodeFirmwareInspectReceipt(JSON.stringify(value)), { code: "InvalidContract" });
    }
    for (const key of Object.keys(result)) invalid("FirmwareInspectResult", { ...result, [key]: undefined });
    for (const change of [{ evidenceKind: "hardware" }, { format: "auto" }, { inspection: elf }, { reportRef: { digest } },
        { fileBytes: 0 }, { fileBytes: 1.5 }, { fileBytes: MAX_FIRMWARE_BYTES + 1 }]) {
        invalid("FirmwareInspectResult", { ...result, ...change });
    }
    for (const change of [{ sourceDigest: digest.slice(1) }, { environmentDigest: digest.toUpperCase() },
        ...[{ id: "other.tool" }, { apiVersion: "2.0.0" }, { schemaId: "Other" }, { schemaDigest: digest }, { extra: 0 }]
            .map(fields => ({ analysisContract: { ...result.analysisContract, ...fields } }))]) {
        invalid("FirmwareInspectResult", { ...result, ...change });
        invalid("FirmwareInspectReport", { ...report(elf), ...change });
    }
});

test("firmware.inspect separates ELF and Intel HEX reports", () => {
    const examples: AnalysisOutput[] = [elf, hex, { ...hex, entryPoint: "0xffffffff", entryPointKind: "linear" }];
    for (const inspection of examples) {
        const value = report(inspection);
        assert.deepEqual(structuredClone(decodeContract("FirmwareInspectReport", JSON.stringify(value))), value);
        validateContract("FirmwareInspectReport", { ...value, request: { ...request, format: inspection.format } });
        for (const key of Object.keys(inspection)) invalid("FirmwareInspection", { ...inspection, [key]: undefined });
        for (const change of [{ schemaVersion: 2 }, { bytes: "inline" }, { request: { ...request, path: "file" } },
            { request: { ...request, format: inspection.format === "elf" ? "intel-hex" : "elf" } }]) {
            invalid("FirmwareInspectReport", { ...value, ...change });
        }
    }
    for (const change of [{ recordCount: 1 }, { entryPoint: 42 }, { entryPoint: "0x10000000000000000" },
        { bitness: 16 }, { sectionCount: MAX_SEGMENTS + 1 }, { fileBytes: 0 }, { fileBytes: MAX_FIRMWARE_BYTES + 1 },
        { loadSegments: Array(MAX_SEGMENTS + 1).fill(elf.loadSegments[0]) },
        ...[{ memorySize: 128 }, { alignment: "128" }, { flags: -1 }, { extra: 0 }]
            .map(fields => ({ loadSegments: [{ ...elf.loadSegments[0], ...fields }] }))]) {
        invalid("FirmwareInspectReport", { ...report(elf), inspection: { ...elf, ...change } });
    }
    for (const change of [{ machine: 40 }, { entryPointKind: "segment" }, { entryPoint: "0x10" },
        { entryPoint: "0x100000000", entryPointKind: "linear" }, { recordCount: MAX_HEX_RECORDS + 1 },
        { segments: Array(MAX_SEGMENTS + 1).fill(hex.segments[0]) }, { segments: [{ ...hex.segments[0], data: [1] }] }]) {
        invalid("FirmwareInspection", { ...hex, ...change });
    }
});

test("firmware.inspect enforces artifact and control limits", () => {
    const large = report({ ...hex, limitations: ["检".repeat(400_000)] });
    const wire = JSON.stringify(large);
    assert.ok(Buffer.byteLength(wire) > MAX_FRAME_BYTES);
    const padded = wire + " ".repeat(4 * 1024 * 1024 - Buffer.byteLength(wire));
    assert.deepEqual(structuredClone(decodeContract("FirmwareInspectReport", padded)), large);
    validateContract("FirmwareInspectReport", large);
    assert.throws(() => decodeContract("FirmwareInspectReport", padded + " "), { code: "FrameTooLarge" });
    assert.throws(() => decodeContract("OperationReceipt", wire), { code: "FrameTooLarge" });
    assert.throws(() => decodeContract("FirmwareInspectResult", " ".repeat(65537)), { code: "FrameTooLarge" });
});

test("firmware.inspect negotiates exact v1 schemas", () => {
    const [legacy]: { client: BootstrapHello; host: BootstrapHello }[] = JSON.parse(
        readFileSync(new URL("./scenarios/compatibility.json", import.meta.url), "utf8"));
    const original = negotiateContracts(legacy.client, legacy.host);
    const frozen = {
        FirmwareInspectRequest: "6ad37d23ecde320a9b51b5e67ed6779fea56e9a325192f6a2e9e2cc3a9836dc0",
        FirmwareInspectResult: "f60c2e124d89853ec80715758d7ebb81368c0eb12e42146bf0527e2805f4df5a",
        FirmwareInspectReport: "ff4899d5f8959d30c728426fb0a05c246c51ed42306cf36336cff3c6487f93cb",
        FirmwareInspection: "a65680f300f999bf8bb379a64348ad116e62e58990b5d2865bdd6fcd11a13bde",
    };
    for (const [name, expected] of Object.entries(frozen)) {
        const required = ref(name);
        assert.equal(required.schemaDigest, expected);
        const client = { ...legacy.client, requiredContracts: [...legacy.client.requiredContracts, required] };
        const host = { ...legacy.host, optionalContracts: [...legacy.host.optionalContracts, required] };
        const agreement = negotiateContracts(client, host);
        verifyNegotiation(client, host, agreement);
        assert.deepEqual(agreement.contracts, [...original.contracts, required]);
        assert.deepEqual(negotiateContracts(legacy.client, host).contracts, original.contracts);
        assert.throws(() => negotiateContracts(client, legacy.host), { code: "CapabilityNegotiationFailed" });
        for (const change of [{ apiVersion: "1.0.1" }, { schemaId: "Other" }, { schemaDigest: digest }]) {
            const altered = { ...host, optionalContracts: [...legacy.host.optionalContracts, { ...required, ...change }] };
            assert.throws(() => negotiateContracts(client, altered), { code: "CapabilityNegotiationFailed" });
            assert.throws(() => verifyNegotiation(client, altered, agreement), { code: "CapabilityNegotiationFailed" });
        }
    }
});
