import assert from "node:assert/strict";
import test from "node:test";
import { inspectIntelHex } from "../../../packages/embedded-tools/src/analysis/intel-hex.ts";
import { FirmwareInspectionError, MAX_FIRMWARE_BYTES, MAX_HEX_RECORDS, MAX_SEGMENTS } from "../../../packages/embedded-tools/src/analysis/types.ts";

function record(type: number, address: number, data: number[] = []): string {
    const bytes = [data.length, address >>> 8, address & 255, type, ...data];
    const checksum = (-bytes.reduce((sum, byte) => sum + byte, 0)) & 255;
    return ":" + [...bytes, checksum].map(byte => byte.toString(16).padStart(2, "0")).join("").toUpperCase();
}
const eof = record(1, 0);
const input = (...lines: string[]) => new TextEncoder().encode(lines.join("\n") + "\n");
function invalid(bytes: Uint8Array, code = "InvalidFirmware") {
    assert.throws(() => inspectIntelHex(bytes), error => error instanceof FirmwareInspectionError && error.code === code);
}

test("E12 HEX inspects data and merges adjacent ranges without assuming a device", () => {
    const bytes = input(record(0, 0x10, [1, 2]), record(0, 0x12, [3]), eof);
    const result = inspectIntelHex(bytes);
    assert.equal(result.format, "intel-hex");
    assert.equal(result.fileBytes, bytes.length);
    assert.equal(result.recordCount, 3);
    assert.equal(result.dataBytes, 3);
    assert.deepEqual(result.segments, [{ address: "0x10", bytes: 3 }]);
    assert.equal(result.entryPoint, null);
    assert.equal(result.entryPointKind, null);
    assert.ok(result.limitations.length > 0);
    assert.equal("device" in result, false);
});

test("E12 HEX respects sliced input and CRLF, blank lines and lowercase records", () => {
    const text = "\r\n" + record(0, 0x42, [7]).toLowerCase() + "\r\n" + eof + "\r\n \t\r\n";
    const content = new TextEncoder().encode(text);
    const storage = new Uint8Array(content.length + 6).fill(0xff);
    storage.set(content, 3);
    const result = inspectIntelHex(storage.subarray(3, content.length + 3));
    assert.deepEqual(result.segments, [{ address: "0x42", bytes: 1 }]);
    assert.equal(result.fileBytes, content.length);
});

test("E12 HEX linear base, segment base switching and out-of-order records preserve sparse ranges", () => {
    const result = inspectIntelHex(input(
        record(4, 0, [0x08, 0]), record(0, 0, [1, 2]),
        record(2, 0, [0x12, 0x34]), record(0, 0x10, [3]), eof,
    ));
    assert.deepEqual(result.segments, [{ address: "0x12350", bytes: 1 }, { address: "0x8000000", bytes: 2 }]);
    assert.equal(result.dataBytes, 3);
});

test("E12 HEX start segment and start linear addresses are decoded precisely", () => {
    const segment = inspectIntelHex(input(record(3, 0, [0x12, 0x34, 0xab, 0xcd]), eof));
    assert.equal(segment.entryPointKind, "segment");
    assert.equal(segment.entryPoint, "0x1cf0d");
    const linear = inspectIntelHex(input(record(5, 0, [0xff, 0xff, 0xff, 0xfe]), eof));
    assert.equal(linear.entryPointKind, "linear");
    assert.equal(linear.entryPoint, "0xfffffffe");
});

test("E12 HEX permits the last 32-bit byte but refuses an overflowing data range", () => {
    const base = record(4, 0, [0xff, 0xff]);
    assert.deepEqual(inspectIntelHex(input(base, record(0, 0xffff, [7]), eof)).segments,
        [{ address: "0xffffffff", bytes: 1 }]);
    invalid(input(base, record(0, 0xffff, [7, 8]), eof));
});

test("E12 HEX refuses conflicting or repeated start-address records", () => {
    for (const second of [record(5, 0, [0, 0, 0, 1]), record(3, 0, [0, 0, 0, 2])]) {
        invalid(input(record(5, 0, [0, 0, 0, 1]), second, eof));
    }
});

test("E12 HEX refuses overlaps including identical data and merges sorted adjacency", () => {
    invalid(input(record(0, 0x10, [1, 2]), record(0, 0x11, [2]), eof));
    invalid(input(record(0, 0x10, [1]), record(0, 0x10, [1]), eof));
    assert.deepEqual(inspectIntelHex(input(record(0, 0x12, [3]), record(0, 0x10, [1, 2]), eof)).segments,
        [{ address: "0x10", bytes: 3 }]);
});

test("E12 HEX requires exactly one EOF and no subsequent records", () => {
    invalid(input(record(0, 0, [1])));
    invalid(input(eof, eof));
    invalid(input(eof, record(0, 0, [1])));
    invalid(new Uint8Array());
    invalid(input(" ", "\t"));
});

test("E12 HEX rejects bad checksum, lengths, non-hex, truncation and record whitespace", () => {
    for (const line of [":0100000001FF", ":0200000001FE", ":01000000GGFE", ":0100000001F", " " + eof, eof + " ", ":0100000001FE0", "00000001FF"]) {
        invalid(input(line, eof));
    }
});

test("E12 HEX requires metadata record length and zero record address", () => {
    for (const [type, count] of [[1, 0], [2, 2], [3, 4], [4, 2], [5, 4]]) {
        invalid(input(record(type, 1, new Array(count).fill(0)), eof));
        invalid(input(record(type, 0, new Array(count + 1).fill(0)), eof));
    }
});

test("E12 HEX unsupported type has an explicit format diagnostic", () => {
    invalid(input(record(6, 0), eof), "UnsupportedFirmware");
});

test("E12 HEX rejects non-ASCII and BOM without leaking payload in error messages", () => {
    invalid(new Uint8Array([0xff, 10]));
    invalid(new Uint8Array([0xef, 0xbb, 0xbf, ...input(eof)]));
    const secret = "private-example-data-not-an-error-message";
    assert.throws(() => inspectIntelHex(input(secret)), error => error instanceof FirmwareInspectionError && !error.message.includes(secret));
});

test("E12 HEX supports empty data records without inventing allocated memory", () => {
    const result = inspectIntelHex(input(record(0, 0xffff), eof));
    assert.equal(result.dataBytes, 0);
    assert.deepEqual(result.segments, []);
});

test("E12 HEX imposes byte, record and resulting-segment bounds", () => {
    invalid(new Uint8Array(MAX_FIRMWARE_BYTES + 1), "FirmwareTooLarge");
    const emptyRecord = record(0, 0);
    invalid(new TextEncoder().encode(new Array(MAX_HEX_RECORDS).fill(emptyRecord).concat(eof).join("\n")), "FirmwareTooLarge");
    const lines: string[] = [];
    for (let i = 0; i <= MAX_SEGMENTS; i++) lines.push(record(0, i * 2, [i & 255]));
    lines.push(eof);
    invalid(input(...lines), "FirmwareTooLarge");
});

test("E12 HEX segment base wraps a data record that crosses the 64 KiB offset boundary", () => {
    const base = record(2, 0, [0x10, 0x00]);
    const wrapped = inspectIntelHex(input(base, record(0, 0xffff, [7, 8]), eof));
    assert.deepEqual(wrapped.segments, [{ address: "0x10000", bytes: 1 }, { address: "0x1ffff", bytes: 1 }]);
    assert.equal(wrapped.dataBytes, 2);
    assert.equal(wrapped.recordCount, 3);
    const longer = inspectIntelHex(input(base, record(0, 0xfffe, [1, 2, 3, 4]), eof));
    assert.deepEqual(longer.segments, [{ address: "0x10000", bytes: 2 }, { address: "0x1fffe", bytes: 2 }]);
    assert.equal(longer.dataBytes, 4);
});

test("E12 HEX segment wrap merges with adjacent records and still refuses overlaps", () => {
    const base = record(2, 0, [0x10, 0x00]);
    assert.deepEqual(inspectIntelHex(input(base, record(0, 0xffff, [7, 8]), record(0, 0x0001, [9]), eof)).segments,
        [{ address: "0x10000", bytes: 2 }, { address: "0x1ffff", bytes: 1 }]);
    invalid(input(base, record(0, 0x0000, [1]), record(0, 0xffff, [7, 8]), eof));
    invalid(input(base, record(0, 0xffff, [7, 8]), record(0, 0x0000, [1]), eof));
});

test("E12 HEX linear base keeps a boundary-crossing record contiguous", () => {
    const base = record(4, 0, [0x00, 0x01]);
    assert.deepEqual(inspectIntelHex(input(base, record(0, 0xffff, [7, 8]), eof)).segments,
        [{ address: "0x1ffff", bytes: 2 }]);
});

