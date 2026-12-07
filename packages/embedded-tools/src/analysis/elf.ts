import { FirmwareInspectionError, MAX_FIRMWARE_BYTES, MAX_SEGMENTS } from "./types.ts";
import type { ElfInspection } from "./types.ts";

const PT_LOAD = 1;
const SHT_NULL = 0;
const SHT_NOBITS = 8;
const SHN_LORESERVE = 0xff00;
const SHN_XINDEX = 0xffff;
const PN_XNUM = 0xffff;

/** Inspect file structure only. Architecture fields do not establish a chip or board identity. */
export function inspectElf(bytes: Uint8Array): ElfInspection {
    const invalid = (message: string, offset?: number): never => {
        throw new FirmwareInspectionError("InvalidFirmware", message, offset);
    };
    if (!(bytes instanceof Uint8Array)) invalid("Expected firmware bytes");
    if (bytes.byteLength > MAX_FIRMWARE_BYTES)
        throw new FirmwareInspectionError("FirmwareTooLarge", "ELF exceeds the inspection size limit");
    if (bytes.byteLength < 16) invalid("Truncated ELF identification", bytes.byteLength);
    if (bytes[0] !== 0x7f || bytes[1] !== 69 || bytes[2] !== 76 || bytes[3] !== 70)
        invalid("Invalid ELF signature", 0);
    if (bytes[4] !== 1 && bytes[4] !== 2) invalid("Invalid ELF class", 4);
    if (bytes[5] !== 1 && bytes[5] !== 2) invalid("Invalid ELF byte order", 5);
    if (bytes[6] !== 1) invalid("Invalid ELF identification version", 6);

    const bitness = bytes[4] === 1 ? 32 : 64;
    const little = bytes[5] === 1;
    const headerSize = bitness === 32 ? 52 : 64;
    const programSize = bitness === 32 ? 32 : 56;
    const sectionSize = bitness === 32 ? 40 : 64;
    if (bytes.byteLength < headerSize) invalid("Truncated ELF header", bytes.byteLength);
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const u16 = (offset: number): number => view.getUint16(offset, little);
    const u32 = (offset: number): number => view.getUint32(offset, little);
    const word = (offset: number): bigint => bitness === 32 ? BigInt(u32(offset)) : view.getBigUint64(offset, little);
    const hex = (value: bigint): string => "0x" + value.toString(16);
    const length = BigInt(bytes.byteLength);
    const addressLimit = 1n << BigInt(bitness);
    const range = (offset: bigint, size: bigint, field: number): void => {
        if (offset > length || size > length - offset) invalid("ELF file range exceeds input", field);
    };
    const addressRange = (address: bigint, size: bigint, field: number): void => {
        if (size > addressLimit - address) invalid("ELF address range overflows its class", field);
    };
    const alignmentValid = (alignment: bigint): boolean => alignment <= 1n || (alignment & (alignment - 1n)) === 0n;

    if (u32(20) !== 1) invalid("Invalid ELF header version", 20);
    const entryPoint = word(24);
    const phOffset = word(bitness === 32 ? 28 : 32);
    const shOffset = word(bitness === 32 ? 32 : 40);
    const sizesOffset = bitness === 32 ? 40 : 52;
    const phEntrySize = u16(sizesOffset + 2);
    const phCount = u16(sizesOffset + 4);
    const shEntrySize = u16(sizesOffset + 6);
    const shCount = u16(sizesOffset + 8);
    const shStringIndex = u16(sizesOffset + 10);
    if (u16(sizesOffset) !== headerSize) invalid("Invalid ELF header size", sizesOffset);
    if (phCount === PN_XNUM || shStringIndex === SHN_XINDEX ||
        shCount >= SHN_LORESERVE || (shCount === 0 && shOffset !== 0n)) {
        throw new FirmwareInspectionError("UnsupportedFirmware", "ELF extended table numbering is not supported", sizesOffset + 4);
    }
    if (phCount > MAX_SEGMENTS || shCount > MAX_SEGMENTS)
        throw new FirmwareInspectionError("FirmwareTooLarge", "ELF table count exceeds the inspection limit", sizesOffset + 4);
    if (shStringIndex !== 0 && shStringIndex >= shCount) invalid("ELF section-name index is out of range", sizesOffset + 10);

    const table = (offset: bigint, count: number, entrySize: number, expected: number, field: number): void => {
        if (count === 0) {
            if (offset !== 0n || (entrySize !== 0 && entrySize !== expected))
                invalid("Inconsistent empty ELF table", field);
            return;
        }
        if (entrySize !== expected) invalid("Invalid ELF table entry size", field);
        if (offset < BigInt(headerSize)) invalid("ELF table overlaps its header", field);
        range(offset, BigInt(count) * BigInt(entrySize), field);
    };
    table(phOffset, phCount, phEntrySize, programSize, sizesOffset + 2);
    table(shOffset, shCount, shEntrySize, sectionSize, sizesOffset + 6);

    const loadSegments: ElfInspection["loadSegments"] = [];
    for (let index = 0; index < phCount; index++) {
        // The entire table was bounded by file length before conversion to number.
        const start = Number(phOffset) + index * programSize;
        const type = u32(start);
        if (type === 0) continue; // PT_NULL: all remaining members are undefined.
        const fileOffset = word(start + (bitness === 32 ? 4 : 8));
        const virtualAddress = word(start + (bitness === 32 ? 8 : 16));
        const physicalAddress = word(start + (bitness === 32 ? 12 : 24));
        const fileSize = word(start + (bitness === 32 ? 16 : 32));
        const memorySize = word(start + (bitness === 32 ? 20 : 40));
        const flags = u32(start + (bitness === 32 ? 24 : 4));
        const alignment = word(start + (bitness === 32 ? 28 : 48));
        range(fileOffset, fileSize, start);
        if (type !== PT_LOAD) continue;
        if (fileSize > memorySize) invalid("ELF LOAD file size exceeds memory size", start);
        addressRange(virtualAddress, memorySize, start);
        addressRange(physicalAddress, memorySize, start);
        if (!alignmentValid(alignment) || (alignment > 1n && virtualAddress % alignment !== fileOffset % alignment))
            invalid("Invalid ELF LOAD alignment", start);
        loadSegments.push({ fileOffset: Number(fileOffset), fileSize: Number(fileSize),
            memorySize: hex(memorySize), virtualAddress: hex(virtualAddress),
            physicalAddress: hex(physicalAddress), flags, alignment: hex(alignment) });
    }

    for (let index = 0; index < shCount; index++) {
        const start = Number(shOffset) + index * sectionSize;
        const type = u32(start + 4);
        if (type === SHT_NULL) continue;
        const flags = word(start + 8);
        const address = word(start + (bitness === 32 ? 12 : 16));
        const offset = word(start + (bitness === 32 ? 16 : 24));
        const size = word(start + (bitness === 32 ? 20 : 32));
        const alignment = word(start + (bitness === 32 ? 32 : 48));
        if (type !== SHT_NOBITS) range(offset, size, start);
        if ((flags & 2n) !== 0n) addressRange(address, size, start);
        if (!alignmentValid(alignment) || (alignment > 1n && address % alignment !== 0n))
            invalid("Invalid ELF section alignment", start);
    }

    return { format: "elf", fileBytes: bytes.byteLength, bitness,
        endianness: little ? "little" : "big", elfType: u16(16), machine: u16(18),
        entryPoint: hex(entryPoint), sectionCount: shCount, loadSegments,
        limitations: ["File structure only; architecture does not identify a chip, board, or deployment target.",
            "LOAD file and memory ranges are not device Flash/RAM utilization or proof of safe flashing.",
            "No symbols, relocations, DWARF, signatures, or executable behavior are evaluated."] };
}
