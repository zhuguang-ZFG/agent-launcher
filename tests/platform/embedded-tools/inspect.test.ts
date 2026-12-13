import assert from "node:assert/strict";
import test from "node:test";
import { inspectFirmware } from "../../../packages/embedded-tools/src/analysis/inspect.ts";
import { FirmwareInspectionError, MAX_FIRMWARE_BYTES } from "../../../packages/embedded-tools/src/analysis/types.ts";

function elfHeader(): Uint8Array {
    const bytes = new Uint8Array(52);
    bytes.set([0x7f, 0x45, 0x4c, 0x46, 1, 1, 1]);
    const view = new DataView(bytes.buffer);
    view.setUint16(16, 2, true);
    view.setUint16(18, 40, true);
    view.setUint32(20, 1, true);
    view.setUint32(24, 0x08000001, true);
    view.setUint16(40, 52, true);
    return bytes;
}

const text = (value: string) => new TextEncoder().encode(value);
const errorCode = (code: string) => (error: unknown) => error instanceof FirmwareInspectionError && error.code === code;

test("firmware inspection detects ELF and reports architecture without inventing a device", () => {
    const result = inspectFirmware(elfHeader());
    assert.equal(result.format, "elf");
    if (result.format !== "elf") return;
    assert.equal(result.machine, 40);
    assert.equal(result.entryPoint, "0x8000001");
    assert.equal(Object.hasOwn(result, "device"), false);
    assert.ok(result.limitations.length > 0);
});

test("firmware inspection detects Intel HEX and honors nonzero input view offsets", () => {
    const bytes = text("\r\n:0400000001020304F2\r\n:00000001FF\r\n");
    const backing = new Uint8Array(bytes.length + 8).fill(0xa5);
    backing.set(bytes, 3);
    const result = inspectFirmware(backing.subarray(3, 3 + bytes.length));
    assert.equal(result.format, "intel-hex");
    if (result.format !== "intel-hex") return;
    assert.equal(result.fileBytes, bytes.length);
    assert.deepEqual(result.segments, [{ address: "0x0", bytes: 4 }]);
});

test("firmware inspection rejects format mismatches instead of guessing or retrying parsers", () => {
    assert.throws(() => inspectFirmware(text(":00000001FF\n"), "elf"), errorCode("InvalidFirmware"));
    assert.throws(() => inspectFirmware(elfHeader(), "intel-hex"), errorCode("InvalidFirmware"));
    assert.throws(() => inspectFirmware(new Uint8Array([0x7f, 0x45, 0x4c, 0x46])), errorCode("InvalidFirmware"));
});

test("firmware inspection bounds inputs and rejects unsupported explicit format values", () => {
    assert.throws(() => inspectFirmware(new Uint8Array()), errorCode("InvalidFirmware"));
    assert.throws(() => inspectFirmware(new Uint8Array(MAX_FIRMWARE_BYTES + 1)), errorCode("FirmwareTooLarge"));
    assert.throws(() => inspectFirmware(text("TOKEN-DO-NOT-ECHO")), errorCode("UnsupportedFirmware"));
    assert.throws(() => inspectFirmware(elfHeader(), "bin" as "elf"), errorCode("UnsupportedFirmware"));
    assert.throws(() => inspectFirmware(null as unknown as Uint8Array), errorCode("InvalidFirmware"));
});

test("firmware inspection errors do not echo binary or text payloads", () => {
    try { inspectFirmware(text("TOKEN-DO-NOT-ECHO")); assert.fail("must reject"); }
    catch (error) {
        assert.ok(error instanceof FirmwareInspectionError);
        assert.equal(error.message.includes("TOKEN-DO-NOT-ECHO"), false);
    }
});

test("AP18.03 limits: oversized firmware is rejected with FirmwareTooLarge and no partial success", () => {
    const oversized = new Uint8Array(MAX_FIRMWARE_BYTES + 1);
    oversized[0] = 0x7f; oversized[1] = 0x45; oversized[2] = 0x4c; oversized[3] = 0x46;
    let caught: unknown;
    try {
        inspectFirmware(oversized);
    } catch (error) {
        caught = error;
    }
    assert.ok(caught instanceof FirmwareInspectionError);
    assert.equal((caught as FirmwareInspectionError).code, "FirmwareTooLarge");
});

test("AP18.03 recovery: after failed inspect, subsequent valid inspect succeeds cleanly (stateless)", () => {
    // Failed/invalid attempts must not poison later inspections (pure function, no cancel/state API).
    assert.throws(() => inspectFirmware(new Uint8Array(MAX_FIRMWARE_BYTES + 1)), errorCode("FirmwareTooLarge"));
    assert.throws(() => inspectFirmware(text("TOKEN-DO-NOT-ECHO")), errorCode("UnsupportedFirmware"));
    assert.throws(() => inspectFirmware(text(":00000001FF\n"), "elf"), errorCode("InvalidFirmware"));

    const elf = inspectFirmware(elfHeader());
    assert.equal(elf.format, "elf");
    if (elf.format !== "elf") return;
    assert.equal(elf.entryPoint, "0x8000001");

    const hex = inspectFirmware(text(":0400000001020304F2\r\n:00000001FF\r\n"));
    assert.equal(hex.format, "intel-hex");
    if (hex.format !== "intel-hex") return;
    assert.deepEqual(hex.segments, [{ address: "0x0", bytes: 4 }]);
});
