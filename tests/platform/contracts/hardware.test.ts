import assert from "node:assert/strict";
import { test } from "node:test";
import { validateContract, validateHardwareCatalogResolution } from "../../../packages/contracts/src/index.ts";
import type { HardwareCatalogResolution, ImmutableReference } from "../../../packages/contracts/src/index.ts";

const id = "10000000-0000-4000-8000-000000000001";
const digest = "a".repeat(64);
const ref = { id, version: "1", digest };
const source = {
    id,
    revision: 1,
    digest,
    sourceId: "catalog-source-1",
    sourceVersion: "2026.1",
    sourceDigest: digest,
    scope: { kind: "public" },
    location: { kind: "public-uri", uri: "https://vendor.example/catalog" },
    retrievedAt: "2026-12-01T00:00:00.000Z",
};

function target(overrides: Record<string, unknown> = {}): Record<string, unknown> {
    return {
        schemaVersion: 1,
        id,
        revision: 1,
        domain: "mcu",
        identityState: "exact",
        catalogSnapshotRef: ref,
        catalogEntryRef: { ...ref, id: "20000000-0000-4000-8000-000000000002" },
        candidateEntryRefs: [],
        rawModelOrOrderCode: "MCU-A",
        aliases: [],
        mcu: { architecture: "arm" },
        unknownFields: [],
        fieldSources: [
            { fieldPath: "rawModelOrOrderCode", sourceRef: ref },
            { fieldPath: "mcu.architecture", sourceRef: ref },
        ],
        sourceRefs: [ref],
        ...overrides,
    };
}

function snapshot(overrides: Record<string, unknown> = {}): Record<string, unknown> {
    return {
        schemaVersion: 1,
        id,
        version: "1",
        digest,
        domain: "mcu",
        origin: "vendor",
        sources: [source],
        entriesManifestRef: ref,
        coverage: {
            scopeDescription: "MCU catalog fixture",
            includedProducts: ["family-a"],
            excludedProducts: [],
            unresolvedProducts: [],
            sourceCoverage: [{
                sourceId: source.sourceId,
                scope: "family-a",
                sourceRecordCount: 1,
                importedEntryCount: 1,
                rejectedRecordCount: 0,
                ambiguousRecordCount: 0,
                unresolvedRecordCount: 0,
                aliasConflictCount: 0,
            }],
            lastReviewedAt: "2026-12-01T00:00:00.000Z",
        },
        ...overrides,
    };
}

test("hardware catalog contracts accept a source-backed catalog and exact identity", () => {
    assert.doesNotThrow(() => validateContract("HardwareCatalogSnapshot", snapshot()));
    assert.doesNotThrow(() => validateContract("HardwareTargetIdentity", target()));
});

test("hardware catalog contracts reject unknown fields and missing user-local owner", () => {
    const localSource = { ...source, scope: { kind: "root-local", rootId: id, principalIdentity: "sid:S-1-5-21-100" } };
    assert.throws(() => validateContract("HardwareCatalogSnapshot", snapshot({ origin: "user-local", sources: [localSource] })), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogSnapshot", snapshot({ unrecognized: true })), { code: "InvalidContract" });
});

test("mixed catalogs containing root-local sources require a matching root and principal owner", () => {
    const localSource = {
        ...source,
        id: "40000000-0000-4000-8000-000000000004",
        sourceId: "local-source-1",
        scope: { kind: "root-local", rootId: id, principalIdentity: "sid:S-1-5-21-100" },
        location: { kind: "content", contentRef: {
            artifactId: id,
            digest,
            mimeType: "application/pdf",
            byteLength: 10,
            sourceId: "50000000-0000-4000-8000-000000000005",
            sourceRevision: "1",
        } },
    };
    assert.throws(() => validateContract("HardwareCatalogSnapshot", snapshot({ origin: "mixed", sources: [source, localSource] })), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogSnapshot", snapshot({ origin: "mixed", sources: [source, localSource],
        localOwner: { rootId: "60000000-0000-4000-8000-000000000006", principalIdentity: "sid:S-1-5-21-100" } })), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogSnapshot", snapshot({ origin: "mixed", sources: [source, localSource],
        localOwner: { rootId: id, principalIdentity: "sid:S-1-5-21-999" } })), { code: "InvalidContract" });
    assert.doesNotThrow(() => validateContract("HardwareCatalogSnapshot", snapshot({ origin: "mixed", sources: [source, localSource],
        localOwner: { rootId: id, principalIdentity: "sid:S-1-5-21-100" } })));
});

test("target identity domain must carry exactly its matching payload", () => {
    assert.throws(() => validateContract("HardwareTargetIdentity", target({ fpga: { programmableLogicKind: "fpga" } })), { code: "InvalidContract" });
    const wrongFpgaKind = target({ domain: "fpga", fpga: { programmableLogicKind: "cpld" } });
    delete wrongFpgaKind.mcu;
    assert.throws(() => validateContract("HardwareTargetIdentity", wrongFpgaKind), { code: "InvalidContract" });
    const customClaim = target({ domain: "custom", identityState: "custom-unverified", canonicalModel: "VendorModel" });
    delete customClaim.mcu;
    assert.throws(() => validateContract("HardwareTargetIdentity", customClaim), { code: "InvalidContract" });
});

test("exact, ambiguous, unresolved, and custom identity states preserve their evidence shape", () => {
    const missingExactEntry = target();
    delete missingExactEntry.catalogEntryRef;
    assert.throws(() => validateContract("HardwareTargetIdentity", missingExactEntry), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareTargetIdentity", target({ identityState: "ambiguous" })), { code: "InvalidContract" });
    const unresolvedWithoutSources = target({ identityState: "unresolved", sourceRefs: [] });
    delete unresolvedWithoutSources.catalogEntryRef;
    assert.throws(() => validateContract("HardwareTargetIdentity", unresolvedWithoutSources), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareTargetIdentity", target({ identityState: "custom-unverified", normalizedManufacturer: "claimed-vendor" })), { code: "InvalidContract" });
    const missingRawModel = target();
    delete missingRawModel.rawModelOrOrderCode;
    assert.throws(() => validateContract("HardwareTargetIdentity", missingRawModel), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareTargetIdentity", target({ canonicalModel: "MCU A" })), { code: "InvalidContract" });
    const aliasSource = { ...ref, id: "70000000-0000-4000-8000-000000000007" };
    assert.throws(() => validateContract("HardwareTargetIdentity", target({ aliases: [{ value: "marketing-A", kind: "marketing-name", sourceRef: aliasSource }] })), { code: "InvalidContract" });
});

test("board identity rejects self-reference and duplicate component identities", () => {
    const board = {
        schemaVersion: 1,
        id,
        revision: 1,
        catalogSnapshotRef: ref,
        catalogEntryRef: { ...ref, id: "20000000-0000-4000-8000-000000000002" },
        candidateEntryRefs: [],
        componentTargetIdentityRefs: [{ ...ref, id: "30000000-0000-4000-8000-000000000003" }],
        rawLabels: ["Board-A"],
        sourceRefs: [ref],
        fieldSources: [{ fieldPath: "rawLabels", sourceRef: ref }],
        identityState: "exact",
        unknownFields: [],
    };
    assert.doesNotThrow(() => validateContract("HardwareBoardIdentity", board));
    assert.throws(() => validateContract("HardwareBoardIdentity", { ...board, componentTargetIdentityRefs: [ref] }), { code: "InvalidContract" });
    const component = board.componentTargetIdentityRefs[0];
    assert.throws(() => validateContract("HardwareBoardIdentity", { ...board, componentTargetIdentityRefs: [component, component] }), { code: "InvalidContract" });
});

test("catalog entries require provenance and their domain-specific fields", () => {
    const entry = {
        schemaVersion: 1,
        id,
        digest,
        domain: "fpga",
        rawModelOrOrderCode: "FPGA-A",
        aliases: [],
        fields: { fpga: { programmableLogicKind: "fpga" } },
        lifecycle: "active",
        lifecycleSourceRef: ref,
        fieldSources: [
            { fieldPath: "rawModelOrOrderCode", sourceRef: ref },
            { fieldPath: "fields.fpga.programmableLogicKind", sourceRef: ref },
            { fieldPath: "lifecycle", sourceRef: ref },
        ],
        sourceRefs: [ref],
        unknownFields: [],
    };
    assert.doesNotThrow(() => validateContract("HardwareCatalogEntry", entry));
    assert.throws(() => validateContract("HardwareCatalogEntry", { ...entry, fields: { fpga: { programmableLogicKind: "cpld" } } }), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogEntry", { ...entry, sourceRefs: [] }), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogEntry", { ...entry, fields: { fpga: { programmableLogicKind: "fpga" }, plc: { modules: [], deviceDescriptionRefs: [] } } }), { code: "InvalidContract" });
    assert.throws(() => validateContract("HardwareCatalogEntry", { ...entry, fieldSources: entry.fieldSources.filter(source => source.fieldPath !== "rawModelOrOrderCode") }), { code: "InvalidContract" });
});

function materializedCatalog(): HardwareCatalogResolution {
    const snapshotRef = { ...ref, id: "11000000-0000-4000-8000-000000000011" };
    const manifestRef = { ...ref, id: "12000000-0000-4000-8000-000000000012" };
    const mcuRef = { ...ref, id: "21000000-0000-4000-8000-000000000021", digest: "b".repeat(64) };
    const boardEntryRef = { ...ref, id: "22000000-0000-4000-8000-000000000022", digest: "c".repeat(64) };
    const targetRef = { ...ref, id: "31000000-0000-4000-8000-000000000031", digest: "d".repeat(64) };
    const boardRef = { ...ref, id: "32000000-0000-4000-8000-000000000032", digest: "e".repeat(64) };
    const catalog = validateContract("HardwareCatalogSnapshot", snapshot({ id: snapshotRef.id, domain: "mixed", entriesManifestRef: manifestRef,
        sources: [structuredClone(source)] }));
    const mcuEntry = {
        schemaVersion: 1,
        id: mcuRef.id,
        digest: mcuRef.digest,
        domain: "mcu",
        rawModelOrOrderCode: "MCU-A",
        aliases: [],
        fields: { mcu: { architecture: "arm" } },
        lifecycle: "active",
        lifecycleSourceRef: ref,
        fieldSources: [
            { fieldPath: "rawModelOrOrderCode", sourceRef: ref },
            { fieldPath: "fields.mcu.architecture", sourceRef: ref },
            { fieldPath: "lifecycle", sourceRef: ref },
        ],
        sourceRefs: [ref],
        unknownFields: [],
    };
    const boardEntry = {
        schemaVersion: 1,
        id: boardEntryRef.id,
        digest: boardEntryRef.digest,
        domain: "board",
        rawModelOrOrderCode: "BOARD-A",
        aliases: [],
        fields: { board: { boardType: "development", componentOrderCodes: [] } },
        lifecycle: "active",
        lifecycleSourceRef: ref,
        fieldSources: [
            { fieldPath: "rawModelOrOrderCode", sourceRef: ref },
            { fieldPath: "fields.board.boardType", sourceRef: ref },
            { fieldPath: "lifecycle", sourceRef: ref },
        ],
        sourceRefs: [ref],
        unknownFields: [],
    };
    const targetIdentity = target({ id: targetRef.id, catalogSnapshotRef: snapshotRef, catalogEntryRef: mcuRef });
    const boardIdentity = {
        schemaVersion: 1,
        id: boardRef.id,
        revision: 1,
        catalogSnapshotRef: snapshotRef,
        catalogEntryRef: boardEntryRef,
        candidateEntryRefs: [],
        componentTargetIdentityRefs: [targetRef],
        rawLabels: ["BOARD-A"],
        sourceRefs: [ref],
        fieldSources: [{ fieldPath: "rawLabels", sourceRef: ref }],
        identityState: "exact",
        unknownFields: [],
    };
    return {
        catalogs: [{
            snapshot: catalog,
            manifest: { reference: manifestRef, entries: [mcuRef, boardEntryRef] },
            entries: [{ reference: mcuRef, value: validateContract("HardwareCatalogEntry", mcuEntry) },
                { reference: boardEntryRef, value: validateContract("HardwareCatalogEntry", boardEntry) }],
        }],
        targets: [{ reference: targetRef, value: validateContract("HardwareTargetIdentity", targetIdentity) }],
        boards: [{ reference: boardRef, value: validateContract("HardwareBoardIdentity", boardIdentity) }],
    };
}

test("materialized catalog references resolve within the snapshot manifest and matching domains", () => {
    const resolution = materializedCatalog();
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    const catalog = resolution.catalogs[0];
    assert.throws(() => validateHardwareCatalogResolution({ ...resolution,
        catalogs: [{ ...catalog, manifest: { ...catalog.manifest, entries: [catalog.entries[0].reference] } }] }), { code: "InvalidContract" });
    assert.throws(() => validateHardwareCatalogResolution({ ...resolution,
        catalogs: [{ ...catalog, snapshot: { ...catalog.snapshot, domain: "mcu" } }] }), { code: "InvalidContract" });
    assert.throws(() => validateHardwareCatalogResolution({ ...resolution,
        targets: [{ ...resolution.targets[0], value: { ...resolution.targets[0].value, catalogSnapshotRef: ref } }] }), { code: "InvalidContract" });
    assert.throws(() => validateHardwareCatalogResolution({ ...resolution,
        boards: [{ ...resolution.boards[0], value: { ...resolution.boards[0].value,
            componentTargetIdentityRefs: [{ ...resolution.targets[0].reference, digest: "f".repeat(64) }] } }] }), { code: "InvalidContract" });
});

test("mixed snapshots still require selected and candidate entries to match the identity domain", () => {
    const resolution = materializedCatalog();
    resolution.targets[0].value.catalogEntryRef = resolution.catalogs[0].entries[1].reference;
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });

    const ambiguous = materializedCatalog();
    delete ambiguous.targets[0].value.catalogEntryRef;
    ambiguous.targets[0].value.identityState = "ambiguous";
    ambiguous.targets[0].value.candidateEntryRefs = ambiguous.catalogs[0].entries.map(item => item.reference);
    assert.throws(() => validateHardwareCatalogResolution(ambiguous), { code: "InvalidContract" });
});

test("materialized provenance compares complete source references", () => {
    const resolution = materializedCatalog();
    resolution.targets[0].value.fieldSources[0].sourceRef = { ...ref, version: "2" };
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("custom-unverified identities require a user-local snapshot", () => {
    const resolution = materializedCatalog();
    resolution.targets[0].value.identityState = "custom-unverified";
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("identity canonical projections cannot contradict the selected catalog entry", () => {
    const resolution = materializedCatalog();
    resolution.targets[0].value.canonicalModel = "MCU-B";
    resolution.targets[0].value.fieldSources.push({ fieldPath: "canonicalModel", sourceRef: ref });
    resolution.catalogs[0].entries[0].value.canonicalModel = "MCU-A";
    resolution.catalogs[0].entries[0].value.fieldSources.push({ fieldPath: "canonicalModel", sourceRef: ref });
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

function splitCatalogs(): HardwareCatalogResolution {
    const resolution = materializedCatalog();
    const catalog = resolution.catalogs[0];
    const boardSnapshotRef = { ...ref, id: "13000000-0000-4000-8000-000000000013" };
    const boardManifestRef = { ...ref, id: "14000000-0000-4000-8000-000000000014" };
    const boardEntry = catalog.entries[1];
    catalog.snapshot.domain = "mcu";
    catalog.entries = [catalog.entries[0]];
    catalog.manifest.entries = [catalog.entries[0].reference];
    resolution.catalogs.push({
        snapshot: { ...structuredClone(catalog.snapshot), ...boardSnapshotRef, domain: "board", entriesManifestRef: boardManifestRef },
        manifest: { reference: boardManifestRef, entries: [boardEntry.reference] },
        entries: [boardEntry],
    });
    resolution.boards[0].value.catalogSnapshotRef = boardSnapshotRef;
    return resolution;
}

function makeUserLocal(resolution: HardwareCatalogResolution, index = 0): void {
    const catalog = resolution.catalogs[index];
    catalog.snapshot.origin = "user-local";
    catalog.snapshot.localOwner = { rootId: id, principalIdentity: "sid:S-1-5-21-100" };
    catalog.snapshot.sources[0].scope = { kind: "root-local", ...catalog.snapshot.localOwner };
}

test("boards resolve real component identities across independently pinned snapshots", () => {
    const resolution = splitCatalogs();
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    const missingCatalog = structuredClone(resolution);
    missingCatalog.catalogs.shift();
    assert.throws(() => validateHardwareCatalogResolution(missingCatalog), { code: "InvalidContract" });
    const missingTarget = structuredClone(resolution);
    missingTarget.targets = [];
    assert.throws(() => validateHardwareCatalogResolution(missingTarget), { code: "InvalidContract" });
    const entryAsTarget = structuredClone(resolution);
    entryAsTarget.boards[0].value.componentTargetIdentityRefs = [entryAsTarget.catalogs[0].entries[0].reference];
    assert.throws(() => validateHardwareCatalogResolution(entryAsTarget), { code: "InvalidContract" });
});

test("user-local custom components and board identities retain their actual domain", () => {
    const resolution = materializedCatalog();
    makeUserLocal(resolution);
    resolution.targets[0].value.identityState = "custom-unverified";
    resolution.boards[0].value.identityState = "custom-unverified";
    // A local snapshot can contain more than one entry. Custom MCU remains MCU.
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));

    resolution.targets[0].value.domain = "custom";
    delete resolution.targets[0].value.mcu;
    resolution.targets[0].value.fieldSources = resolution.targets[0].value.fieldSources.filter(field => field.fieldPath !== "mcu.architecture");
    resolution.catalogs[0].entries[0].value.domain = "custom";
    resolution.catalogs[0].entries[0].value.fields = {};
    resolution.catalogs[0].entries[0].value.fieldSources = resolution.catalogs[0].entries[0].value.fieldSources.filter(field => field.fieldPath !== "fields.mcu.architecture");
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));

    resolution.catalogs[0].snapshot.origin = "mixed";
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

function changedReference(reference: ImmutableReference, field: "id" | "version" | "digest"): ImmutableReference {
    return { ...reference, [field]: field === "id" ? "99000000-0000-4000-8000-000000000099" :
        field === "version" ? "99" : reference.digest === "f".repeat(64) ? "a".repeat(64) : "f".repeat(64) };
}

test("materialized immutable references bind IDs versions and digests at every join", () => {
    for (const field of ["id", "version", "digest"] as const) {
        for (const join of ["manifest", "manifest-entry", "selected", "snapshot", "component"] as const) {
            const resolution = materializedCatalog();
            const catalog = resolution.catalogs[0];
            if (join === "manifest") catalog.manifest.reference = changedReference(catalog.manifest.reference, field);
            if (join === "manifest-entry") catalog.manifest.entries[0] = changedReference(catalog.manifest.entries[0], field);
            if (join === "selected") resolution.targets[0].value.catalogEntryRef = changedReference(catalog.entries[0].reference, field);
            if (join === "snapshot") resolution.targets[0].value.catalogSnapshotRef = changedReference(resolution.targets[0].value.catalogSnapshotRef, field);
            if (join === "component") resolution.boards[0].value.componentTargetIdentityRefs[0] = changedReference(resolution.targets[0].reference, field);
            assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, `${join}.${field}`);
        }
    }
});

test("ambiguous and unresolved identities stay bound to their exact catalog", () => {
    const resolution = materializedCatalog();
    const catalog = resolution.catalogs[0];
    const second = structuredClone(catalog.entries[0]);
    second.reference = { ...second.reference, id: "23000000-0000-4000-8000-000000000023", version: "vendor-2026.2", digest: "f".repeat(64) };
    second.value.id = second.reference.id;
    second.value.digest = second.reference.digest;
    catalog.entries.push(second);
    catalog.manifest.entries.push(second.reference);
    const identity = resolution.targets[0].value;
    delete identity.catalogEntryRef;
    identity.identityState = "ambiguous";
    identity.candidateEntryRefs = [catalog.entries[0].reference, second.reference];
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    for (const field of ["id", "version", "digest"] as const) {
        const invalid = structuredClone(resolution);
        invalid.targets[0].value.candidateEntryRefs[1] = changedReference(second.reference, field);
        assert.throws(() => validateHardwareCatalogResolution(invalid), { code: "InvalidContract" }, `candidate.${field}`);
    }
    identity.identityState = "unresolved";
    identity.candidateEntryRefs = [];
    identity.unknownFields = ["canonicalModel"];
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    catalog.snapshot.domain = "board";
    catalog.entries = [catalog.entries[1]];
    catalog.manifest.entries = [catalog.entries[0].reference];
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("board selected and candidate entries only refer to board domain entries", () => {
    const resolution = materializedCatalog();
    resolution.boards[0].value.catalogEntryRef = resolution.catalogs[0].entries[0].reference;
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
    delete resolution.boards[0].value.catalogEntryRef;
    resolution.boards[0].value.identityState = "ambiguous";
    resolution.boards[0].value.candidateEntryRefs = resolution.catalogs[0].entries.map(item => item.reference);
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("entry sources must exist in the same snapshot while identities may use verified artifacts", () => {
    const resolution = materializedCatalog();
    const artifact = { ...ref, id: "81000000-0000-4000-8000-000000000081", version: "evidence-2", digest: "e".repeat(64) };
    const identity = resolution.targets[0].value;
    identity.sourceRefs.push(artifact);
    identity.rawModelOrOrderCode = "MCU-A observed on label";
    identity.fieldSources[0].sourceRef = artifact;
    identity.aliases = [{ value: "observed-label", kind: "vendor-alias", sourceRef: artifact }];
    identity.fieldSources.push({ fieldPath: "aliases", sourceRef: artifact });
    const board = resolution.boards[0].value;
    board.sourceRefs.push(artifact);
    board.fieldSources[0].sourceRef = artifact;
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));

    const entry = resolution.catalogs[0].entries[0].value;
    entry.sourceRefs.push(artifact);
    entry.fieldSources[0].sourceRef = artifact;
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("catalog and identity provenance cannot spoof source revisions or digests", () => {
    for (const field of ["version", "digest"] as const) {
        for (const object of ["entry", "target", "board"] as const) {
            const resolution = materializedCatalog();
            const value = object === "entry" ? resolution.catalogs[0].entries[0].value :
                object === "target" ? resolution.targets[0].value : resolution.boards[0].value;
            const fake = changedReference(ref, field);
            value.sourceRefs = [fake];
            value.fieldSources = value.fieldSources.map(source => ({ ...source, sourceRef: fake }));
            if ("lifecycleSourceRef" in value) value.lifecycleSourceRef = fake;
            assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, `${object}.source.${field}`);
        }
        for (const object of ["entry", "target", "board"] as const) {
            const resolution = materializedCatalog();
            const value = object === "entry" ? resolution.catalogs[0].entries[0].value :
                object === "target" ? resolution.targets[0].value : resolution.boards[0].value;
            value.fieldSources[0].sourceRef = changedReference(ref, field);
            assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, `${object}.field.${field}`);
        }
    }
});

test("alias lifecycle and PLC module provenance preserve complete source references", () => {
    for (const object of ["entry", "target"] as const) {
        const resolution = materializedCatalog();
        const value = object === "entry" ? resolution.catalogs[0].entries[0].value : resolution.targets[0].value;
        value.aliases = [{ value: "MCU-marketing", kind: "marketing-name", sourceRef: ref }];
        value.fieldSources.push({ fieldPath: "aliases", sourceRef: ref });
        assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
        value.aliases[0].sourceRef = changedReference(ref, "digest");
        assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, `${object}.alias`);
    }
    const lifecycle = materializedCatalog();
    lifecycle.catalogs[0].entries[0].value.lifecycleSourceRef = changedReference(ref, "version");
    assert.throws(() => validateHardwareCatalogResolution(lifecycle), { code: "InvalidContract" });

    const plc = materializedCatalog();
    const entry = plc.catalogs[0].entries[0].value;
    const identity = plc.targets[0].value;
    identity.domain = entry.domain = "plc";
    delete identity.mcu;
    const payload = { deviceDescriptionRefs: [], modules: [{ slotOrPosition: "0", modelOrOrderCode: "PLC-module", sourceRef: ref }] };
    identity.plc = structuredClone(payload);
    entry.fields = { plc: structuredClone(payload) };
    identity.fieldSources = identity.fieldSources.filter(field => field.fieldPath !== "mcu.architecture");
    entry.fieldSources = entry.fieldSources.filter(field => field.fieldPath !== "fields.mcu.architecture");
    for (const key of ["slotOrPosition", "modelOrOrderCode"]) {
        identity.fieldSources.push({ fieldPath: `plc.modules[0].${key}`, sourceRef: ref });
        entry.fieldSources.push({ fieldPath: `fields.plc.modules[0].${key}`, sourceRef: ref });
    }
    assert.doesNotThrow(() => validateHardwareCatalogResolution(plc));
    identity.plc.modules[0].sourceRef = changedReference(ref, "digest");
    assert.throws(() => validateHardwareCatalogResolution(plc), { code: "InvalidContract" });
});

test("canonical projections agree while raw observations and additional evidence stay independent", () => {
    for (const key of ["normalizedManufacturer", "canonicalModel", "canonicalPartNumber", "canonicalOrderCode"] as const) {
        const resolution = materializedCatalog();
        const entry = resolution.catalogs[0].entries[0].value;
        const identity = resolution.targets[0].value;
        entry[key] = "catalog-value";
        entry.fieldSources.push({ fieldPath: key, sourceRef: ref });
        identity[key] = "catalog-value";
        identity.fieldSources.push({ fieldPath: key, sourceRef: ref });
        identity.rawModelOrOrderCode = "observed unnormalized label";
        assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
        identity[key] = "contradiction";
        assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, key);
        delete identity[key];
        identity.fieldSources = identity.fieldSources.filter(field => field.fieldPath !== key);
        assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    }
    for (const key of ["package", "revision"] as const) {
        const resolution = materializedCatalog();
        const entry = resolution.catalogs[0].entries[0].value;
        const identity = resolution.targets[0].value;
        entry.fields.silicon = { [key]: "catalog-value", errataRefs: [] };
        identity.silicon = { [key]: "catalog-value", errataRefs: [] };
        entry.fieldSources.push({ fieldPath: `fields.silicon.${key}`, sourceRef: ref });
        identity.fieldSources.push({ fieldPath: `silicon.${key}`, sourceRef: ref });
        assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
        identity.silicon[key] = "contradiction";
        assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, `silicon.${key}`);
    }
    const resolution = materializedCatalog();
    const board = resolution.boards[0].value;
    const entry = resolution.catalogs[0].entries[1].value;
    board.revisionLabel = "B";
    entry.fields.board!.revisionLabel = "B";
    board.fieldSources.push({ fieldPath: "revisionLabel", sourceRef: ref });
    entry.fieldSources.push({ fieldPath: "fields.board.revisionLabel", sourceRef: ref });
    assert.doesNotThrow(() => validateHardwareCatalogResolution(resolution));
    board.revisionLabel = "A";
    assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" });
});

test("materialized objects and manifests reject inconsistent metadata duplicates and malformed references", () => {
    for (const change of ["entry-id", "entry-digest", "target-id", "target-revision", "board-revision", "duplicate-entry", "duplicate-target", "duplicate-board", "duplicate-catalog", "malformed-manifest"] as const) {
        const resolution = materializedCatalog();
        const catalog = resolution.catalogs[0];
        if (change === "entry-id") catalog.entries[0].value.id = "99000000-0000-4000-8000-000000000099";
        if (change === "entry-digest") catalog.entries[0].value.digest = "f".repeat(64);
        if (change === "target-id") resolution.targets[0].value.id = "99000000-0000-4000-8000-000000000099";
        if (change === "target-revision") resolution.targets[0].value.revision = 2;
        if (change === "board-revision") resolution.boards[0].value.revision = 2;
        if (change === "duplicate-entry") { catalog.entries.push(catalog.entries[0]); catalog.manifest.entries.push(catalog.entries[0].reference); }
        if (change === "duplicate-target") resolution.targets.push(resolution.targets[0]);
        if (change === "duplicate-board") resolution.boards.push(resolution.boards[0]);
        if (change === "duplicate-catalog") resolution.catalogs.push(catalog);
        if (change === "malformed-manifest") catalog.manifest.entries[0] = { ...catalog.manifest.entries[0], version: "" };
        assert.throws(() => validateHardwareCatalogResolution(resolution), { code: "InvalidContract" }, change);
    }
});
