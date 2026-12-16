// E17 wire types for a digest-bound hardware context and its coverage
// manifest. These types mirror the embedded-tools projection; the schema file
// is the validation boundary, not a claim that the topology was reviewed.

export type HardwareFactStatus = "confirmed" | "partial" | "unknown";
export type HardwareContextStatus = "parsed" | "failed";
export type HardwareSourceFormat = "kicad-netlist" | "kicad-schematic";

export type HardwareSourceScope =
    | { kind: "public" }
    | { kind: "root-local"; rootId: string; principalIdentity: string };

export interface HardwareProvenanceRef {
    file: string;
    line: number;
    objectId: string;
    sheetPath?: string;
}

export interface HardwareContextSource {
    sourceId: string;
    contentDigest: string;
    format: HardwareSourceFormat;
    parserVersion: string;
    project: string;
    target: string;
    boardRevision: string;
    scope: HardwareSourceScope;
}

export interface HardwareComponentFact {
    ref: string;
    value?: string;
    footprint?: string;
    unit?: number;
    libId?: string;
    uuid?: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwareNetFact {
    code: string;
    name?: string;
    scope?: "sheet" | "global" | "hierarchical";
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwarePinEdgeFact {
    netCode: string;
    netName?: string;
    ref: string;
    pin: string;
    unit?: number;
    pinObjectId?: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwarePinMapping {
    version: "kicad-embedded/1";
    libraryDigest: string;
    unit: number;
    line: number;
}

export interface HardwarePinFact {
    ref: string;
    unit: number;
    number: string;
    name?: string;
    electricalType?: string;
    mapping?: HardwarePinMapping;
    connection: "connected" | "unconnected" | "no-connect" | "unknown";
    componentObjectId: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwareSchematicSheetPortFact {
    uuid: string;
    name: string;
    electricalType: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwareSchematicChildSheetFact {
    uuid: string;
    name: string;
    file: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
    pins: HardwareSchematicSheetPortFact[];
}

export interface HardwareDiagnostic {
    code: string;
    message: string;
    line?: number;
    severity: "error" | "warning";
    sourceId: string;
}

export interface SchematicProject {
    sourceManifestRef: import("./operations.ts").ImmutableReference;
    sheetParserVersion: string;
    sheets: Array<{ file: string; uuid: string; path: string; digest: string; byteLength: number }>;
    links: Array<{ from: string; to: string; portObjectId?: string; kind: "hierarchical" | "global" }>;
}

export interface HardwareContext {
    schematicProject?: SchematicProject;
    schemaVersion: 1;
    target: string;
    boardRevision: string;
    revision: number;
    status: HardwareContextStatus;
    digest: string;
    source: HardwareContextSource;
    components: HardwareComponentFact[];
    nets: HardwareNetFact[];
    edges: HardwarePinEdgeFact[];
    pins?: HardwarePinFact[];
    childSheets?: HardwareSchematicChildSheetFact[];
    diagnostics: HardwareDiagnostic[];
}

export type HardwareCoverageObjectKind = "component" | "net" | "edge" | "pin" | "sheet" | "sheet-pin";
export type HardwareCoverageObjectState = "included" | "excluded" | "unresolved";

export interface HardwareCoverageObject {
    objectId: string;
    kind: HardwareCoverageObjectKind;
    state: HardwareCoverageObjectState;
    reason?: string;
}

export interface HardwareCoverageManifest {
    schemaVersion: 1;
    sourceId: string;
    contentDigest: string;
    parserVersion: string;
    objects: HardwareCoverageObject[];
    digest: string;
}
