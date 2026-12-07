import assert from "node:assert/strict";
import test from "node:test";
import { inspectElf } from "../../../packages/embedded-tools/src/analysis/elf.ts";

function fixture(bitness: 32 | 64 = 32, little = true): Uint8Array {
    const bytes = new Uint8Array(0x184);
    const v = new DataView(bytes.buffer);
    bytes.set([0x7f, 69, 76, 70, bitness === 32 ? 1 : 2, little ? 1 : 2, 1]);
    v.setUint16(16, 2, little);
    v.setUint16(18, bitness === 32 ? 40 : 183, little);
    v.setUint32(20, 1, little);
    if (bitness === 32) {
        v.setUint32(24, 0x08000101, little);
        v.setUint32(28, 52, little);
        v.setUint16(40, 52, little);
        v.setUint16(42, 32, little);
        v.setUint16(44, 1, little);
        v.setUint32(52, 1, little);
        v.setUint32(56, 0x180, little);
        v.setUint32(60, 0x08000180, little);
        v.setUint32(64, 0x08000180, little);
        v.setUint32(68, 4, little);
        v.setUint32(72, 12, little);
        v.setUint32(76, 5, little);
        v.setUint32(80, 4, little);
    } else {
        v.setBigUint64(24, 0x100000181n, little);
        v.setBigUint64(32, 64n, little);
        v.setUint16(52, 64, little);
        v.setUint16(54, 56, little);
        v.setUint16(56, 1, little);
        v.setUint32(64, 1, little);
        v.setUint32(68, 5, little);
        v.setBigUint64(72, 0x180n, little);
        v.setBigUint64(80, 0x100000180n, little);
        v.setBigUint64(88, 0x80000180n, little);
        v.setBigUint64(96, 4n, little);
        v.setBigUint64(104, 12n, little);
        v.setBigUint64(112, 16n, little);
    }
    bytes.set([1, 2, 3, 4], 0x180);
    return bytes;
}

function change(bytes: Uint8Array, write: (v: DataView) => void): Uint8Array {
    write(new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength));
    return bytes;
}

function fails(bytes: Uint8Array, code = "InvalidFirmware"): void {
    assert.throws(() => inspectElf(bytes), (error: unknown) =>
        error instanceof Error && !(error instanceof RangeError) &&
        "code" in error && error.code === code);
}

test("E12 ELF32 LE ARM headers separate file bytes from BSS memory", () => {
    const result = inspectElf(fixture());
    assert.equal(result.format, "elf");
    assert.equal(result.bitness, 32);
    assert.equal(result.endianness, "little");
    assert.equal(result.machine, 40);
    assert.equal(result.elfType, 2);
    assert.equal(result.entryPoint, "0x8000101");
    assert.equal(result.sectionCount, 0);
    assert.deepEqual(result.loadSegments, [{ fileOffset: 0x180, fileSize: 4,
        memorySize: "0xc", virtualAddress: "0x8000180", physicalAddress: "0x8000180",
        flags: 5, alignment: "0x4" }]);
    assert.ok(result.limitations.length > 0);
    assert.equal("chipModel" in result, false);
    assert.equal("flashUsage" in result, false);
});

test("E12 ELF64 BE keeps addresses beyond 32 bits exact", () => {
    const result = inspectElf(fixture(64, false));
    assert.equal(result.bitness, 64);
    assert.equal(result.endianness, "big");
    assert.equal(result.machine, 183);
    assert.equal(result.entryPoint, "0x100000181");
    assert.equal(result.loadSegments[0].virtualAddress, "0x100000180");
});

test("E12 ELF accepts ELF32 BE and ELF64 LE", () => {
    assert.equal(inspectElf(fixture(32, false)).endianness, "big");
    assert.equal(inspectElf(fixture(64, true)).endianness, "little");
});

test("E12 ELF uses exact Uint8Array slice instead of backing buffer", () => {
    const backing = new Uint8Array(512 + fixture().length);
    backing.set(fixture(), 256);
    const input = backing.subarray(256, 256 + fixture().length);
    assert.equal(inspectElf(input).fileBytes, input.length);
    assert.equal(inspectElf(input).machine, 40);
    assert.equal(backing[0], 0);
});

test("E12 ELF rejects every truncation through header and program table", () => {
    for (let size = 0; size < 84; size++) fails(fixture().subarray(0, size));
    for (let size = 0; size < 120; size++) fails(fixture(64).subarray(0, size));
});

test("E12 ELF rejects bad magic class endian and both version fields", () => {
    for (const [offset, value] of [[0, 0], [4, 0], [4, 3], [5, 0], [5, 3], [6, 0]]) {
        const bytes = fixture(); bytes[offset] = value; fails(bytes);
    }
    fails(change(fixture(), v => v.setUint32(20, 2, true)));
});

test("E12 ELF rejects wrong header and table entry sizes", () => {
    for (const [offset, value] of [[40, 51], [42, 31], [42, 0]])
        fails(change(fixture(), v => v.setUint16(offset, value, true)));
    fails(change(fixture(64), v => v.setUint16(52, 52, true)));
    fails(change(fixture(64), v => v.setUint16(54, 32, true)));
});

test("E12 ELF rejects absent or out of bounds program tables and huge 64-bit offsets", () => {
    fails(change(fixture(), v => v.setUint32(28, 0, true)));
    fails(change(fixture(), v => v.setUint32(28, 0xfffffff0, true)));
    fails(change(fixture(64), v => v.setBigUint64(32, 0x20000000000000n, true)));
    fails(change(fixture(), v => v.setUint16(44, 0, true)));
});

test("E12 ELF rejects LOAD file overflow memory underflow and address overflow", () => {
    fails(change(fixture(), v => v.setUint32(68, 5, true)));
    fails(change(fixture(), v => v.setUint32(72, 3, true)));
    fails(change(fixture(), v => { v.setUint32(60, 0xfffffffc, true); v.setUint32(80, 0, true); }));
    fails(change(fixture(64), v => { v.setBigUint64(80, 0xfffffffffffffffcn, true); v.setBigUint64(112, 0n, true); }));
    fails(change(fixture(), v => v.setUint32(56, 0xfffffff0, true)));
});

test("E12 ELF checks LOAD alignment without rejecting align zero and one", () => {
    fails(change(fixture(), v => v.setUint32(80, 3, true)));
    fails(change(fixture(), v => v.setUint32(60, 0x08000181, true)));
    for (const alignment of [0, 1])
        assert.equal(inspectElf(change(fixture(), v => v.setUint32(80, alignment, true))).loadSegments.length, 1);
});

test("E12 ELF non-LOAD headers are not reported as load data", () => {
    const bytes = change(fixture(), v => v.setUint32(52, 4, true));
    assert.deepEqual(inspectElf(bytes).loadSegments, []);
});

test("E12 ELF NULL entries ignore their undefined fields", () => {
    const bytes = change(fixture(), v => {
        v.setUint32(52, 0, true); v.setUint32(56, 0xffffffff, true);
        v.setUint32(68, 0xffffffff, true);
        v.setUint32(32, 0x100, true); v.setUint16(46, 40, true); v.setUint16(48, 1, true);
        v.setUint32(0x100 + 32, 3, true);
    });
    assert.deepEqual(inspectElf(bytes).loadSegments, []);
});

test("E12 ELF file-backed section overflow is rejected but empty data range is allowed", () => {
    const withSection = () => change(fixture(), v => {
        v.setUint32(32, 0x100, true); v.setUint16(46, 40, true); v.setUint16(48, 2, true);
        v.setUint32(0x128 + 4, 1, true); v.setUint32(0x128 + 16, 0x180, true);
        v.setUint32(0x128 + 20, 5, true);
    });
    fails(withSection());
    assert.equal(inspectElf(change(withSection(), v => {
        v.setUint32(0x128 + 16, 0x184, true); v.setUint32(0x128 + 20, 0, true);
    })).sectionCount, 2);
});

test("E12 ELF valid section table allows NOBITS without file payload", () => {
    const bytes = change(fixture(), v => {
        v.setUint32(32, 0x100, true); v.setUint16(46, 40, true); v.setUint16(48, 2, true);
        v.setUint32(0x128 + 4, 8, true); v.setUint32(0x128 + 16, 0xfffffff0, true);
        v.setUint32(0x128 + 20, 1024, true);
    });
    assert.equal(inspectElf(bytes).sectionCount, 2);
});

test("E12 ELF checks section table entry size bounds and string index", () => {
    fails(change(fixture(), v => { v.setUint32(32, 0x100, true); v.setUint16(46, 39, true); v.setUint16(48, 1, true); }));
    fails(change(fixture(), v => { v.setUint32(32, 0x170, true); v.setUint16(46, 40, true); v.setUint16(48, 1, true); }));
    fails(change(fixture(), v => v.setUint16(50, 1, true)));
});

test("E12 ELF extended table counts fail explicitly unsupported", () => {
    fails(change(fixture(), v => v.setUint16(44, 0xffff, true)), "UnsupportedFirmware");
    fails(change(fixture(), v => v.setUint16(50, 0xffff, true)), "UnsupportedFirmware");
    fails(change(fixture(), v => v.setUint32(32, 0x100, true)), "UnsupportedFirmware");
});

test("E12 ELF permits no program table and keeps unknown architecture numeric", () => {
    const bytes = change(fixture(), v => {
        v.setUint32(28, 0, true); v.setUint16(42, 0, true); v.setUint16(44, 0, true);
        v.setUint16(18, 0xbeef, true);
    });
    assert.equal(inspectElf(bytes).machine, 0xbeef);
    assert.deepEqual(inspectElf(bytes).loadSegments, []);
});

test("E12 ELF size and table-count caps fail before allocation", () => {
    fails(new Uint8Array(16 * 1024 * 1024 + 1), "FirmwareTooLarge");
    fails(change(fixture(), v => v.setUint16(44, 4097, true)), "FirmwareTooLarge");
});

test("E12 ELF section addresses respect declared alignment for both classes and byte orders", () => {
    for (const bitness of [32, 64] as const) {
        for (const little of [true, false]) {
            const bytes = fixture(bitness, little);
            const v = new DataView(bytes.buffer);
            const section = 0xc0 + (bitness === 32 ? 40 : 64);
            if (bitness === 32) {
                v.setUint32(32, 0xc0, little);
                v.setUint16(46, 40, little);
                v.setUint16(48, 2, little);
                v.setUint32(section + 4, 1, little);
                v.setUint32(section + 8, 2, little);
                v.setUint32(section + 12, 3, little);
                v.setUint32(section + 16, 0x180, little);
                v.setUint32(section + 20, 4, little);
                v.setUint32(section + 32, 4, little);
            } else {
                v.setBigUint64(40, 0xc0n, little);
                v.setUint16(58, 64, little);
                v.setUint16(60, 2, little);
                v.setUint32(section + 4, 1, little);
                v.setBigUint64(section + 8, 2n, little);
                v.setBigUint64(section + 16, 3n, little);
                v.setBigUint64(section + 24, 0x180n, little);
                v.setBigUint64(section + 32, 4n, little);
                v.setBigUint64(section + 48, 4n, little);
            }
            fails(bytes);
            if (bitness === 32) v.setUint32(section + 12, 4, little);
            else v.setBigUint64(section + 16, 4n, little);
            assert.equal(inspectElf(bytes).sectionCount, 2);
        }
    }
});

test("E12 ELF malformed inputs consistently return safe errors without exposing content", () => {
    for (let seed = 0; seed < 128; seed++) {
        const bytes = fixture(seed % 2 ? 64 : 32, seed % 3 !== 0);
        for (let i = 0; i < 6; i++) bytes[(seed * 31 + i * 17) % 120] ^= (seed + i) & 255;
        try { inspectElf(bytes); } catch (error) {
            assert.ok(error instanceof Error && !(error instanceof RangeError));
            assert.ok("code" in error);
            assert.ok(["InvalidFirmware", "UnsupportedFirmware", "FirmwareTooLarge"].includes(String(error.code)));
        }
    }
    fails(null as unknown as Uint8Array);
    fails([] as unknown as Uint8Array);
});
