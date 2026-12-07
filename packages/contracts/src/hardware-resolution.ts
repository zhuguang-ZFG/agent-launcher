import { ContractError } from "./json.ts";
import { loadContractRegistry } from "./schema.ts";
import type { ImmutableReference } from "./operations.ts";
import type {
    HardwareBoardIdentity,
    HardwareCatalogEntry,
    HardwareCatalogSnapshot,
    HardwareTargetIdentity,
} from "./hardware.ts";

/** An object and its immutable reference, verified by the materializing ArtifactStore. */
export interface ResolvedHardwareReference<Value> {
    reference: ImmutableReference;
    value: Value;
}

/**
 * Read projection of the complete, verified manifest traversal, including all segments.
 * This is not an ArtifactStore manifest wire format. The caller verifies the manifest
 * reference and bytes before projecting the exact entry references here.
 */
export interface HardwareCatalogManifest {
    reference: ImmutableReference;
    entries: ImmutableReference[];
}

export interface HardwareCatalogMaterialization {
    snapshot: HardwareCatalogSnapshot;
    manifest: HardwareCatalogManifest;
    entries: Array<ResolvedHardwareReference<HardwareCatalogEntry>>;
}

export interface HardwareCatalogResolution {
    catalogs: HardwareCatalogMaterialization[];
    targets: Array<ResolvedHardwareReference<HardwareTargetIdentity>>;
    boards: Array<ResolvedHardwareReference<HardwareBoardIdentity>>;
}

const registry = loadContractRegistry();
type Identity = HardwareTargetIdentity | HardwareBoardIdentity;
type Sourced = Identity | HardwareCatalogEntry;

function requireContract(condition: unknown): asserts condition {
    if (!condition) throw new ContractError("InvalidContract");
}

function referenceKey(reference: ImmutableReference): string {
    return JSON.stringify([reference.id, reference.version, reference.digest]);
}

function sameReference(left: ImmutableReference, right: ImmutableReference): boolean {
    return referenceKey(left) === referenceKey(right);
}

function containsReference(references: ImmutableReference[], reference: ImmutableReference): boolean {
    return references.some(candidate => sameReference(candidate, reference));
}

function snapshotReference(snapshot: HardwareCatalogSnapshot): ImmutableReference {
    return { id: snapshot.id, version: snapshot.version, digest: snapshot.digest };
}

function validateReferences(references: ImmutableReference[]): void {
    requireContract(Array.isArray(references));
    for (const reference of references) registry.validateSchema("ImmutableReference", reference);
    requireContract(new Set(references.map(referenceKey)).size === references.length);
    // A single immutable ID/version cannot designate different content.
    requireContract(new Set(references.map(reference => JSON.stringify([reference.id, reference.version]))).size === references.length);
}

function validateResolved<Value extends { id: string }>(
    name: string,
    item: ResolvedHardwareReference<Value>,
): void {
    requireContract(item !== null && typeof item === "object");
    registry.validateSchema("ImmutableReference", item.reference);
    registry.validateSchema(name, item.value);
    requireContract(item.reference.id === item.value.id);
}

/** Schema semantics check source IDs; materialization also checks versions and digests. */
function validateProvenance(value: Sourced, snapshot: HardwareCatalogSnapshot, entry: boolean): void {
    for (const reference of value.sourceRefs) {
        const source = snapshot.sources.find(candidate => candidate.id === reference.id);
        requireContract(!entry || source !== undefined);
        if (source) requireContract(sameReference(reference, { id: source.id, version: String(source.revision), digest: source.digest }));
    }
    for (const field of value.fieldSources) requireContract(containsReference(value.sourceRefs, field.sourceRef));
    if ("aliases" in value) {
        for (const alias of value.aliases) {
            requireContract(containsReference(value.sourceRefs, alias.sourceRef));
            requireContract(value.fieldSources.some(field => field.fieldPath === "aliases" && sameReference(field.sourceRef, alias.sourceRef)));
        }
    }
    if ("lifecycleSourceRef" in value && value.lifecycleSourceRef) {
        requireContract(containsReference(value.sourceRefs, value.lifecycleSourceRef));
        if (value.lifecycle !== "unknown") requireContract(value.fieldSources.some(field =>
            field.fieldPath === "lifecycle" && sameReference(field.sourceRef, value.lifecycleSourceRef!)));
    }
    const plc = "fields" in value ? value.fields.plc : "plc" in value ? value.plc : undefined;
    for (const module of plc?.modules ?? []) requireContract(containsReference(value.sourceRefs, module.sourceRef));
}

function validateCatalog(catalog: HardwareCatalogMaterialization): void {
    requireContract(catalog !== null && typeof catalog === "object");
    const { snapshot, manifest, entries } = catalog;
    registry.validateSchema("HardwareCatalogSnapshot", snapshot);
    requireContract(manifest !== null && typeof manifest === "object" && Array.isArray(entries));
    registry.validateSchema("ImmutableReference", manifest.reference);
    requireContract(sameReference(snapshot.entriesManifestRef, manifest.reference));
    validateReferences(manifest.entries);
    for (const item of entries) {
        validateResolved("HardwareCatalogEntry", item);
        // Entry has no version field: reference.version comes from verified ArtifactStore
        // metadata, while the entry's own ID and digest must agree with that reference.
        requireContract(item.reference.digest === item.value.digest);
        requireContract(snapshot.domain === "mixed" || snapshot.domain === item.value.domain);
        validateProvenance(item.value, snapshot, true);
    }
    validateReferences(entries.map(item => item.reference));
    requireContract(entries.length === manifest.entries.length && entries.every(item => containsReference(manifest.entries, item.reference)));
}

function validateIdentity(identity: Identity, catalog: HardwareCatalogMaterialization, domain: HardwareCatalogEntry["domain"]): HardwareCatalogEntry | undefined {
    requireContract(catalog.snapshot.domain === "mixed" || catalog.snapshot.domain === domain);
    requireContract(identity.identityState !== "custom-unverified" || catalog.snapshot.origin === "user-local");
    validateProvenance(identity, catalog.snapshot, false);
    const references = identity.catalogEntryRef ? [identity.catalogEntryRef, ...identity.candidateEntryRefs] : identity.candidateEntryRefs;
    for (const reference of references) {
        const entry = catalog.entries.find(item => sameReference(item.reference, reference));
        requireContract(entry !== undefined && entry.value.domain === domain);
    }
    return identity.catalogEntryRef ? catalog.entries.find(item => sameReference(item.reference, identity.catalogEntryRef!))!.value : undefined;
}

function compatibleProjection(identityValue: unknown, entryValue: unknown): void {
    requireContract(identityValue === undefined || entryValue === undefined || identityValue === entryValue);
}

function validateTargetProjection(identity: HardwareTargetIdentity, entry: HardwareCatalogEntry): void {
    for (const key of ["normalizedManufacturer", "canonicalModel", "canonicalPartNumber", "canonicalOrderCode"] as const) {
        compatibleProjection(identity[key], entry[key]);
    }
    compatibleProjection(identity.silicon?.package, entry.fields.silicon?.package);
    compatibleProjection(identity.silicon?.revision, entry.fields.silicon?.revision);
}

/**
 * Check cross-object contracts after ArtifactStore has verified every object's immutable
 * bytes/reference, authorized independent source artifacts, and traversed each complete
 * manifest. This pure check performs no storage access, digest calculation, import, or
 * coverage recount. Snapshot/entry embedded digests are not proof of their own bytes.
 * Identities may use independent source artifacts; catalog source IDs in their snapshot
 * must still match the exact source version/digest. Boards may bind targets from any of
 * the supplied snapshots, including custom targets.
 */
export function validateHardwareCatalogResolution(resolution: HardwareCatalogResolution): void {
    requireContract(resolution !== null && typeof resolution === "object" && Array.isArray(resolution.catalogs) &&
        Array.isArray(resolution.targets) && Array.isArray(resolution.boards));
    const { catalogs, targets, boards } = resolution;
    for (const catalog of catalogs) validateCatalog(catalog);
    validateReferences(catalogs.map(catalog => snapshotReference(catalog.snapshot)));
    const catalogFor = (identity: Identity): HardwareCatalogMaterialization => {
        const catalog = catalogs.find(candidate => sameReference(snapshotReference(candidate.snapshot), identity.catalogSnapshotRef));
        requireContract(catalog !== undefined);
        return catalog;
    };

    for (const item of targets) {
        validateResolved("HardwareTargetIdentity", item);
        requireContract(item.reference.version === String(item.value.revision));
        const entry = validateIdentity(item.value, catalogFor(item.value), item.value.domain);
        if (entry) validateTargetProjection(item.value, entry);
    }
    validateReferences(targets.map(item => item.reference));
    for (const item of boards) {
        validateResolved("HardwareBoardIdentity", item);
        requireContract(item.reference.version === String(item.value.revision));
        const entry = validateIdentity(item.value, catalogFor(item.value), "board");
        if (entry) compatibleProjection(item.value.revisionLabel, entry.fields.board?.revisionLabel);
        for (const reference of item.value.componentTargetIdentityRefs) {
            requireContract(targets.some(target => sameReference(target.reference, reference)));
        }
    }
    validateReferences(boards.map(item => item.reference));
}
