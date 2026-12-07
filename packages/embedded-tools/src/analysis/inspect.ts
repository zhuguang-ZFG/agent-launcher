import { inspectElf } from "./elf.ts";
import { inspectIntelHex } from "./intel-hex.ts";
import { FirmwareInspectionError, MAX_FIRMWARE_BYTES, type FirmwareFormat, type FirmwareInspection } from "./types.ts";

export function inspectFirmware(bytes: Uint8Array, format?: FirmwareFormat): FirmwareInspection {
    if (!(bytes instanceof Uint8Array) || bytes.byteLength === 0) {
        throw new FirmwareInspectionError("InvalidFirmware", "Expected nonempty firmware bytes.");
    }
    if (bytes.byteLength > MAX_FIRMWARE_BYTES) {
        throw new FirmwareInspectionError("FirmwareTooLarge", "Firmware exceeds the inspection byte limit.");
    }
    if (format !== undefined && format !== "elf" && format !== "intel-hex") {
        throw new FirmwareInspectionError("UnsupportedFirmware", "Unsupported firmware format.");
    }
    if (format === "elf") return inspectElf(bytes);
    if (format === "intel-hex") return inspectIntelHex(bytes);
    if (bytes[0] === 0x7f && bytes[1] === 0x45 && bytes[2] === 0x4c && bytes[3] === 0x46) {
        return inspectElf(bytes);
    }
    let offset = 0;
    while (offset < bytes.length && (bytes[offset] === 0x20 || (bytes[offset] >= 0x09 && bytes[offset] <= 0x0d))) offset++;
    if (bytes[offset] === 0x3a) return inspectIntelHex(bytes);
    throw new FirmwareInspectionError("UnsupportedFirmware", "Unrecognized firmware format.");
}
