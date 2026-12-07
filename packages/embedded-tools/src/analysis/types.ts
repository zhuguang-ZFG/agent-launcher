/** Internal software inspection results; not an Artifact proof or an execution receipt. */
export const MAX_FIRMWARE_BYTES = 16 * 1024 * 1024;
export const MAX_SEGMENTS = 4096;
export const MAX_HEX_RECORDS = 262144;

export type FirmwareInspectionErrorCode = "InvalidFirmware" | "UnsupportedFirmware" | "FirmwareTooLarge";

export class FirmwareInspectionError extends Error {
    readonly code: FirmwareInspectionErrorCode;
    readonly offset?: number;

    constructor(code: FirmwareInspectionErrorCode, message: string, offset?: number) {
        super(message);
        this.name = "FirmwareInspectionError";
        this.code = code;
        this.offset = offset;
    }
}

export interface ElfInspection {
    format: "elf";
    fileBytes: number;
    bitness: 32 | 64;
    endianness: "little" | "big";
    elfType: number;
    machine: number;
    entryPoint: string;
    sectionCount: number;
    loadSegments: Array<{
        fileOffset: number;
        fileSize: number;
        memorySize: string;
        virtualAddress: string;
        physicalAddress: string;
        flags: number;
        alignment: string;
    }>;
    limitations: string[];
}

export interface IntelHexInspection {
    format: "intel-hex";
    fileBytes: number;
    recordCount: number;
    dataBytes: number;
    entryPoint: string | null;
    entryPointKind: "linear" | "segment" | null;
    segments: Array<{ address: string; bytes: number }>;
    limitations: string[];
}

export type FirmwareInspection = ElfInspection | IntelHexInspection;
export type FirmwareFormat = FirmwareInspection["format"];
