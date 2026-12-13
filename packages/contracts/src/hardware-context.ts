// E17 wire types for a digest-bound hardware context and its coverage
// manifest. These types mirror the embedded-tools projection; the schema file
// is the validation boundary, not a claim that the topology was reviewed.

export type HardwareFactStatus = "confirmed" | "partial" | "unknown";
export type HardwareContextStatus = "parsed" | "failed";

export type HardwareSourceScope =
    | { kind: "public" }
    | { kind: "root-local"; rootId: string; principalIdentity: string };

export interface HardwareProvenanceRef {
    file: string;
    line: number;
    objectId: string;
}

export interface HardwareContextSource {
    sourceId: string;
    contentDigest: string;
    format: "kicad-netlist";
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
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwareNetFact {
    code: string;
    name?: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwarePinEdgeFact {
    netCode: string;
    netName?: string;
    ref: string;
    pin: string;
    status: HardwareFactStatus;
    source: HardwareProvenanceRef;
    sourceId: string;
}

export interface HardwareDiagnostic {
    code: string;
    message: string;
    line?: number;
    severity: "error" | "warning";
    sourceId: string;
}

export interface HardwareContext {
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
    diagnostics: HardwareDiagnostic[];
}

export type HardwareCoverageObjectKind = "component" | "net" | "edge";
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
