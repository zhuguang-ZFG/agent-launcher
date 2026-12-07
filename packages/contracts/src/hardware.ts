import type { ImmutableReference, Uuid } from "./operations.ts";
import type { ContentRef } from "./context.ts";

export type HardwareDomain = "mcu" | "fpga" | "cpld" | "plc" | "custom";
export type HardwareCatalogDomain = HardwareDomain | "board";
export type HardwareIdentityState = "exact" | "ambiguous" | "unresolved" | "custom-unverified";
export type CatalogSourceScope = { kind: "public" } | { kind: "root-local"; rootId: Uuid; principalIdentity: string };

export interface CatalogSourceRef {
    id: Uuid;
    revision: number;
    digest: string;
    sourceId: string;
    sourceVersion: string;
    sourceDigest: string;
    scope: CatalogSourceScope;
    location: { kind: "public-uri"; uri: string } | { kind: "content"; contentRef: ContentRef };
    editionOrRevision?: string;
    retrievedAt: string;
    licenseRef?: ImmutableReference;
}

export interface HardwareCatalogSnapshot {
    schemaVersion: 1;
    id: Uuid;
    version: string;
    digest: string;
    domain: HardwareCatalogDomain | "mixed";
    origin: "vendor" | "community" | "user-local" | "mixed";
    localOwner?: { rootId: Uuid; principalIdentity: string };
    sources: CatalogSourceRef[];
    entriesManifestRef: ImmutableReference;
    coverage: {
        scopeDescription: string;
        includedProducts: string[];
        excludedProducts: string[];
        unresolvedProducts: string[];
        sourceCoverage: Array<{
            sourceId: string;
            scope: string;
            sourceRecordCount: number;
            importedEntryCount: number;
            rejectedRecordCount: number;
            ambiguousRecordCount: number;
            unresolvedRecordCount: number;
            aliasConflictCount: number;
        }>;
        lastReviewedAt: string;
    };
}

export interface HardwareTargetIdentity {
    schemaVersion: 1;
    id: Uuid;
    revision: number;
    domain: HardwareDomain;
    identityState: HardwareIdentityState;
    catalogSnapshotRef: ImmutableReference;
    catalogEntryRef?: ImmutableReference;
    candidateEntryRefs: ImmutableReference[];
    rawManufacturer?: string;
    rawModelOrOrderCode?: string;
    normalizedManufacturer?: string;
    normalizedFamily?: string;
    canonicalModel?: string;
    canonicalPartNumber?: string;
    canonicalOrderCode?: string;
    aliases: Array<{ value: string; kind: "marketing-name" | "legacy-name" | "order-code" | "vendor-alias"; sourceRef: ImmutableReference }>;
    silicon?: {
        deviceOrDie?: string;
        stepping?: string;
        revision?: string;
        temperatureGrade?: string;
        speedGrade?: string;
        package?: string;
        pinoutRef?: ImmutableReference;
        errataRefs: ImmutableReference[];
    };
    mcu?: { architecture?: string; core?: string; memoryVariant?: string };
    fpga?: { programmableLogicKind: "fpga" | "cpld"; configurationKind?: string; deviceSupportPackageRef?: ImmutableReference };
    plc?: {
        cpuModel?: string;
        hardwareRevision?: string;
        firmware?: string;
        runtime?: string;
        runtimeHostOs?: string;
        runtimeHostArchitecture?: string;
        deviceDescriptionRefs: ImmutableReference[];
        modules: Array<{
            slotOrPosition: string;
            manufacturer?: string;
            modelOrOrderCode: string;
            hardwareRevision?: string;
            firmware?: string;
            deviceDescriptionRef?: ImmutableReference;
            sourceRef: ImmutableReference;
        }>;
    };
    unknownFields: string[];
    fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
    sourceRefs: ImmutableReference[];
}

export interface HardwareBoardIdentity {
    schemaVersion: 1;
    id: Uuid;
    revision: number;
    catalogSnapshotRef: ImmutableReference;
    catalogEntryRef?: ImmutableReference;
    candidateEntryRefs: ImmutableReference[];
    manufacturer?: string;
    modelOrOrderCode?: string;
    revisionLabel?: string;
    bomRef?: ImmutableReference;
    schematicRef?: ImmutableReference;
    componentTargetIdentityRefs: ImmutableReference[];
    rawLabels: string[];
    sourceRefs: ImmutableReference[];
    fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
    identityState: HardwareIdentityState;
    unknownFields: string[];
}

export interface HardwareCatalogEntryFields {
    silicon?: HardwareTargetIdentity["silicon"];
    mcu?: HardwareTargetIdentity["mcu"];
    fpga?: HardwareTargetIdentity["fpga"];
    plc?: HardwareTargetIdentity["plc"];
    board?: { revisionLabel?: string; boardType?: string; componentOrderCodes: string[] };
}

export interface HardwareCatalogEntry {
    schemaVersion: 1;
    id: Uuid;
    digest: string;
    domain: HardwareCatalogDomain;
    rawManufacturer?: string;
    rawModelOrOrderCode: string;
    normalizedManufacturer?: string;
    canonicalModel?: string;
    canonicalPartNumber?: string;
    canonicalOrderCode?: string;
    aliases: Array<{ value: string; kind: "marketing-name" | "legacy-name" | "order-code" | "vendor-alias"; sourceRef: ImmutableReference }>;
    fields: HardwareCatalogEntryFields;
    lifecycle: "active" | "not-recommended" | "obsolete" | "unknown";
    lifecycleSourceRef?: ImmutableReference;
    fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
    sourceRefs: ImmutableReference[];
    unknownFields: string[];
}
