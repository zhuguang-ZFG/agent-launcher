import { FirmwareInspectionError, MAX_FIRMWARE_BYTES, MAX_HEX_RECORDS, MAX_SEGMENTS } from "./types.ts";
import type { IntelHexInspection } from "./types.ts";

function invalid(message: string, offset?: number): never {
    throw new FirmwareInspectionError("InvalidFirmware", message, offset);
}

function nibble(code: number): number {
    if (code >= 48 && code <= 57) return code - 48;
    if (code >= 65 && code <= 70) return code - 55;
    if (code >= 97 && code <= 102) return code - 87;
    return -1;
}

/** Inspect record metadata and sparse ranges only; this is not a device or flash proof. */
export function inspectIntelHex(bytes: Uint8Array): IntelHexInspection {
    if (!(bytes instanceof Uint8Array)) invalid("Firmware input must be bytes.");
    if (bytes.byteLength > MAX_FIRMWARE_BYTES) {
        throw new FirmwareInspectionError("FirmwareTooLarge", "Firmware exceeds the inspection byte limit.");
    }
    const ranges: Array<{ address: number; end: number }> = [];
    let base = 0;
    let segmentBase = false;
    let recordCount = 0;
    let dataBytes = 0;
    let ended = false;
    let entryPoint: string | null = null;
    let entryPointKind: "linear" | "segment" | null = null;

    function line(start: number, end: number): void {
        if (end > start && bytes[end - 1] === 13) end--;
        let empty = true;
        for (let i = start; i < end; i++) {
            if (bytes[i] !== 32 && bytes[i] !== 9) { empty = false; break; }
        }
        if (empty) return;
        if (ended) invalid("A record follows the end-of-file record.", start);
        if (bytes[start] !== 58 || end - start < 11 || (end - start) % 2 !== 1) {
            invalid("Invalid Intel HEX record framing.", start);
        }
        // A record has at most 255 data bytes and five metadata/checksum bytes.
        if (end - start > 521) invalid("Intel HEX record exceeds its length field.", start);
        const record: number[] = [];
        let sum = 0;
        for (let i = start + 1; i < end; i += 2) {
            const high = nibble(bytes[i]);
            const low = nibble(bytes[i + 1]);
            if (high < 0 || low < 0) invalid("Non-hexadecimal record byte.", i);
            const value = high * 16 + low;
            record.push(value);
            sum += value;
        }
        const count = record[0];
        if (record.length !== count + 5) invalid("Intel HEX record length mismatch.", start);
        if ((sum & 255) !== 0) invalid("Intel HEX checksum mismatch.", start);
        recordCount++;
        if (recordCount > MAX_HEX_RECORDS) {
            throw new FirmwareInspectionError("FirmwareTooLarge", "Intel HEX record limit exceeded.", start);
        }
        const address = record[1] * 256 + record[2];
        const type = record[3];
        const data = record.slice(4, 4 + count);
        if (type === 0) {
            dataBytes += count;
            if (count === 0) return;
            if (segmentBase && address + count > 0x10000) {
                // A type 02 base addresses one 64 KiB window, so the 16-bit offset wraps inside it.
                ranges.push({ address: base + address, end: base + 0x10000 });
                ranges.push({ address: base, end: base + (address + count - 0x10000) });
                return;
            }
            const absolute = base + address;
            const endAddress = absolute + count;
            if (absolute > 0xffffffff || endAddress > 0x100000000) invalid("Intel HEX data address overflows 32 bits.", start);
            ranges.push({ address: absolute, end: endAddress });
            return;
        }
        const expectedCount = type === 1 ? 0 : type === 2 || type === 4 ? 2 : type === 3 || type === 5 ? 4 : undefined;
        if (expectedCount === undefined) {
            throw new FirmwareInspectionError("UnsupportedFirmware", "Unsupported Intel HEX record type.", start);
        }
        if (address !== 0 || count !== expectedCount) invalid("Invalid Intel HEX metadata record layout.", start);
        if (type === 1) { ended = true; return; }
        if (type === 2 || type === 4) {
            base = (data[0] * 256 + data[1]) * (type === 2 ? 16 : 65536);
            segmentBase = type === 2;
            return;
        }
        if (entryPoint !== null) invalid("Repeated Intel HEX entry-point record.", start);
        const value = type === 3
            ? (data[0] * 256 + data[1]) * 16 + data[2] * 256 + data[3]
            : data[0] * 0x1000000 + data[1] * 65536 + data[2] * 256 + data[3];
        entryPoint = "0x" + value.toString(16);
        entryPointKind = type === 3 ? "segment" : "linear";
    }

    // Scan by byte so many blank lines cannot allocate a huge split array.
    let start = 0;
    for (let end = 0; end <= bytes.length; end++) {
        if (end < bytes.length && bytes[end] > 127) invalid("Intel HEX requires ASCII bytes.", end);
        if (end === bytes.length || bytes[end] === 10) {
            line(start, end);
            start = end + 1;
        }
    }
    if (!ended) invalid("Intel HEX end-of-file record is missing.");

    ranges.sort((a, b) => a.address - b.address || a.end - b.end);
    const merged: Array<{ address: number; end: number }> = [];
    for (const range of ranges) {
        const previous = merged.at(-1);
        if (previous && range.address < previous.end) invalid("Intel HEX data records overlap.");
        if (previous && range.address === previous.end) previous.end = range.end;
        else {
            if (merged.length === MAX_SEGMENTS) {
                throw new FirmwareInspectionError("FirmwareTooLarge", "Intel HEX segment limit exceeded.");
            }
            merged.push({ ...range });
        }
    }
    return {
        format: "intel-hex", fileBytes: bytes.byteLength, recordCount, dataBytes, entryPoint, entryPointKind,
        segments: merged.map(range => ({ address: "0x" + range.address.toString(16), bytes: range.end - range.address })),
        limitations: [
            "Record checksums and address ranges do not authenticate firmware or prove device compatibility.",
            "Sparse gaps are not allocated or assigned a default fill value; no default flash offset is inferred.",
        ],
    };
}
