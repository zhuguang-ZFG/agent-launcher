// E17 coverage closure: a manifest must account for every parsed object at
// the same source revision. Unresolved or omitted objects cannot be repaired
// by a review assertion; the downstream gate must reject them explicitly.

import { createHash } from "node:crypto";
import { canonicalize } from "../../../contracts/src/index.ts";
import { hardwareContextDigestMatches, type HardwareContext } from "./context.ts";
import type { HardwareSourceSnapshot } from "./sources.ts";

export type CoverageObjectKind = "component" | "net" | "edge" | "pin" | "sheet" | "sheet-pin";
export type CoverageObjectState = "included" | "excluded" | "unresolved";

export interface CoverageObject {
    objectId: string;
    kind: CoverageObjectKind;
    state: CoverageObjectState;
    reason?: string;
}

export interface HardwareCoverageManifest {
    schemaVersion: 1;
    sourceId: string;
    contentDigest: string;
    parserVersion: string;
    objects: CoverageObject[];
    digest: string;
}

export interface CoverageReceipt {
    manifestDigest: string;
    sourceId: string;
    includedObjects: number;
}

export type CoverageErrorCode = "CoverageInvalid" | "CoverageIncomplete";

export class CoverageError extends Error {
    readonly code: CoverageErrorCode;

    constructor(code: CoverageErrorCode, message: string) {
        super(message);
        this.name = "CoverageError";
        this.code = code;
    }
}

function invalid(message: string): never {
    throw new CoverageError("CoverageInvalid", message);
}

function incomplete(message: string): never {
    throw new CoverageError("CoverageIncomplete", message);
}

function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

/** Both ends refer to page-local nets. Keep a bounded, stable CAS key for each cross-page edge. */
export function projectEdgeIds(context: HardwareContext): string[] {
    return (context.schematicProject?.links ?? []).map(link => "sheet-edge:" + digestOf(link));
}

function body(manifest: Omit<HardwareCoverageManifest, "digest">): Omit<HardwareCoverageManifest, "digest"> {
    return {
        schemaVersion: 1,
        sourceId: manifest.sourceId,
        contentDigest: manifest.contentDigest,
        parserVersion: manifest.parserVersion,
        objects: manifest.objects.map((object) => ({
            objectId: object.objectId,
            kind: object.kind,
            state: object.state,
            ...(object.reason === undefined ? {} : { reason: object.reason }),
        })),
    };
}

function factObject(objectId: string, kind: CoverageObjectKind, status: "confirmed" | "partial" | "unknown"): CoverageObject {
    return status === "confirmed"
        ? { objectId, kind, state: "included" }
        : { objectId, kind, state: "unresolved", reason: `parser status ${status}` };
}

/** Build a complete manifest from one digest-bound context. */
export function buildCoverageManifest(
    source: HardwareSourceSnapshot,
    context: HardwareContext,
): HardwareCoverageManifest {
    if (source.status !== "active") invalid(`source ${source.sourceId} is ${source.status}`);
    if (context.schemaVersion !== 1) invalid("unsupported context schema");
    if (context.source.sourceId !== source.sourceId ||
        context.source.contentDigest !== source.contentDigest ||
        context.source.parserVersion !== source.parserVersion) {
        invalid("context source does not match the manifest source");
    }
    const manifest: Omit<HardwareCoverageManifest, "digest"> = {
        schemaVersion: 1,
        sourceId: source.sourceId,
        contentDigest: source.contentDigest,
        parserVersion: source.parserVersion,
        objects: [
            ...context.components.map((component) => factObject(component.source.objectId, "component", component.status)),
            ...context.nets.map((net) => factObject(net.source.objectId, "net", net.status)),
            ...context.edges.map((edge) => factObject(edge.source.objectId, "edge", edge.status)),
            ...projectEdgeIds(context).map(id => factObject(id, "edge", "confirmed")),
            ...(context.pins ?? []).map((pin) => factObject(pin.source.objectId, "pin", pin.status)),
            ...(context.childSheets ?? []).flatMap((sheet) => [
                factObject(sheet.source.objectId, "sheet", sheet.status),
                ...sheet.pins.map((pin) => factObject(pin.source.objectId, "sheet-pin", pin.status)),
            ]),
        ],
    };
    return { ...manifest, digest: digestOf(manifest) };
}

function validateObject(value: unknown): CoverageObject {
    if (typeof value !== "object" || value === null) invalid("coverage object must be an object");
    const object = value as Record<string, unknown>;
    if (typeof object.objectId !== "string" || object.objectId.trim() === "") invalid("coverage objectId is required");
    if (object.kind !== "component" && object.kind !== "net" && object.kind !== "edge" &&
        object.kind !== "pin" && object.kind !== "sheet" && object.kind !== "sheet-pin") {
        invalid("coverage kind is unsupported");
    }
    if (object.state !== "included" && object.state !== "excluded" && object.state !== "unresolved") {
        invalid("coverage state must be included, excluded or unresolved");
    }
    if (object.reason !== undefined && (typeof object.reason !== "string" || object.reason.trim() === "")) {
        invalid("coverage reason must be a non-empty string");
    }
    return {
        objectId: object.objectId,
        kind: object.kind,
        state: object.state,
        ...(object.reason === undefined ? {} : { reason: object.reason as string }),
    };
}

/**
 * Reject a manifest that omits a parsed object, marks any object unresolved,
 * or claims inclusion for a fact the parser marked partial/unknown. The
 * manifest digest and source identity are rechecked before the object walk.
 */
export function assertCoverageClosed(
    manifest: HardwareCoverageManifest,
    context: HardwareContext,
): CoverageReceipt {
    if (typeof manifest !== "object" || manifest === null) invalid("manifest must be an object");
    if (manifest.schemaVersion !== 1) invalid("unsupported coverage schema");
    if (typeof manifest.sourceId !== "string" || typeof manifest.contentDigest !== "string" ||
        typeof manifest.parserVersion !== "string" || !Array.isArray(manifest.objects)) {
        invalid("manifest fields are invalid");
    }
    const normalized = body({
        schemaVersion: 1,
        sourceId: manifest.sourceId,
        contentDigest: manifest.contentDigest,
        parserVersion: manifest.parserVersion,
        objects: manifest.objects.map(validateObject),
    });
    if (typeof manifest.digest !== "string" || digestOf(normalized) !== manifest.digest) {
        invalid("manifest digest does not match its contents");
    }
    if (context.source.sourceId !== normalized.sourceId ||
        context.source.contentDigest !== normalized.contentDigest ||
        context.source.parserVersion !== normalized.parserVersion) {
        invalid("manifest source does not match the context source");
    }
    if (!hardwareContextDigestMatches(context)) invalid("context digest does not match its contents");
    if (context.target !== context.source.target || context.boardRevision !== context.source.boardRevision) {
        invalid("context target or board revision does not match its source");
    }
    const entries = new Map<string, CoverageObject>();
    for (const object of normalized.objects) {
        if (entries.has(object.objectId)) incomplete(`coverage object ${object.objectId} is duplicated`);
        entries.set(object.objectId, object);
        if (object.state === "unresolved") incomplete(`coverage object ${object.objectId} is unresolved`);
    }
    const facts: Array<{ objectId: string; kind: CoverageObjectKind; status: "confirmed" | "partial" | "unknown"; sourceId: string }> = [
        ...context.components.map((component) => ({
            objectId: component.source.objectId, kind: "component" as const, status: component.status, sourceId: component.sourceId,
        })),
        ...context.nets.map((net) => ({
            objectId: net.source.objectId, kind: "net" as const, status: net.status, sourceId: net.sourceId,
        })),
        ...context.edges.map((edge) => ({
            objectId: edge.source.objectId, kind: "edge" as const, status: edge.status, sourceId: edge.sourceId,
        })),
        ...projectEdgeIds(context).map(objectId => ({
            objectId, kind: "edge" as const, status: "confirmed" as const, sourceId: context.source.sourceId,
        })),
        ...(context.pins ?? []).map((pin) => ({
            objectId: pin.source.objectId, kind: "pin" as const, status: pin.status, sourceId: pin.sourceId,
        })),
        ...(context.childSheets ?? []).flatMap((sheet) => [
            { objectId: sheet.source.objectId, kind: "sheet" as const, status: sheet.status, sourceId: sheet.sourceId },
            ...sheet.pins.map((pin) => ({
                objectId: pin.source.objectId, kind: "sheet-pin" as const, status: pin.status, sourceId: pin.sourceId,
            })),
        ]),
    ];
    if (facts.length === 0) incomplete("context has no covered objects");
    const seenFacts = new Set<string>();
    for (const fact of facts) {
        const { objectId, kind, status, sourceId } = fact;
        if (sourceId !== context.source.sourceId) invalid(`coverage fact ${objectId} belongs to another source`);
        if (seenFacts.has(objectId)) incomplete(`coverage fact ${objectId} is duplicated`);
        seenFacts.add(objectId);
        const entry = entries.get(objectId);
        if (entry === undefined) incomplete(`coverage object ${objectId} is missing`);
        if (entry.kind !== kind) invalid(`coverage object ${objectId} has the wrong kind`);
        if (entry.state !== "included") incomplete(`coverage object ${objectId} is ${entry.state}`);
        if (status !== "confirmed") incomplete(`coverage object ${objectId} is ${status}`);
    }
    const factIds = seenFacts;
    for (const entry of entries.values()) {
        if (entry.state === "excluded" && !entry.reason) incomplete(`excluded object ${entry.objectId} needs a reason`);
        if (entry.state === "included" && !factIds.has(entry.objectId)) {
            incomplete(`included object ${entry.objectId} is not present in the context`);
        }
    }
    return {
        manifestDigest: manifest.digest,
        sourceId: normalized.sourceId,
        includedObjects: facts.length,
    };
}
