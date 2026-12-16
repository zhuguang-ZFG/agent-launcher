import type { ApiContractRef } from "./capabilities.ts";
import type { DigestReference, Sha256, Uuid } from "./operations.ts";

// Freeze the wire projection independently of future changes to the analysis module.
export type FirmwareInspection = {
    format: "elf";
    fileBytes: number;
    bitness: 32 | 64;
    endianness: "little" | "big";
    elfType: number;
    machine: number;
    entryPoint: FirmwareHexWord;
    sectionCount: number;
    loadSegments: Array<{
        fileOffset: number;
        fileSize: number;
        memorySize: FirmwareHexWord;
        virtualAddress: FirmwareHexWord;
        physicalAddress: FirmwareHexWord;
        flags: number;
        alignment: FirmwareHexWord;
    }>;
    limitations: string[];
} | {
    format: "intel-hex";
    fileBytes: number;
    recordCount: number;
    dataBytes: number;
    entryPoint: FirmwareHexAddress | null;
    entryPointKind: "linear" | "segment" | null;
    segments: Array<{ address: FirmwareHexAddress; bytes: number }>;
    limitations: string[];
};

export type FirmwareHexWord = string;
export type FirmwareHexAddress = string;
export type FirmwareAnalysisContract = ApiContractRef;

interface FirmwareReferences {
    artifactRef: DigestReference;
    artifactManifestRef: DigestReference;
    buildResultRef: DigestReference;
}

interface FirmwareAnalysis {
    sourceDigest: Sha256;
    environmentDigest: Sha256;
    analysisContract: FirmwareAnalysisContract;
}

export interface FirmwareInspectRequest extends FirmwareReferences {
    projectId: Uuid;
    worktreeId: Uuid;
    format: "auto" | FirmwareInspection["format"];
}

export interface FirmwareInspectResult extends FirmwareReferences, FirmwareAnalysis {
    format: FirmwareInspection["format"];
    fileBytes: number;
    reportRef: DigestReference;
    evidenceKind: "static-analysis";
}

export interface FirmwareInspectReport extends FirmwareAnalysis {
    schemaVersion: 1;
    request: FirmwareInspectRequest;
    inspection: FirmwareInspection;
}
