import { posix } from "node:path";
import type { HardwareContext, HardwareProvenanceRef } from "../../../contracts/src/hardware-context.ts";
import { hardwareContextDigestMatches } from "./context.ts";

// This comparator can verify the canonical context digest and validate the source digest's shape,
// but it has no source bytes with which to recompute source.contentDigest. Callers must provide
// admitted Context values whose source bytes and contentDigest were verified during ingestion.

export type HardwareContextComparisonStatus = "agree" | "conflict" | "partial" | "blocked";
export interface HardwareContextComparisonSource {
    sourceId: string;
    contentDigest: string;
    contextDigest: string;
}
export interface HardwareContextComparisonFinding {
    code: string;
    status: "confirmed" | "partial";
    message: string;
    schematicRefs: HardwareProvenanceRef[];
    netlistRefs: HardwareProvenanceRef[];
}
export interface HardwareContextComparison {
    status: HardwareContextComparisonStatus;
    schematic: HardwareContextComparisonSource;
    netlist: HardwareContextComparisonSource;
    findings: HardwareContextComparisonFinding[];
}

// Exported nodes identify a physical pin by reference and pin number. Unit
// information is taken only from a unique, independently checked schematic pin.
const pinKey = (ref: string, pin: string): string => JSON.stringify([ref, pin]);
const ref = (value: HardwareProvenanceRef): HardwareProvenanceRef => ({ ...value });

const maxPartialFindings = 32;
const maxWitnessPins = 8;

function indexBy<T>(rows: T[], keyOf: (row: T) => string): Map<string, T[]> {
    const index = new Map<string, T[]>();
    for (const row of rows) {
        const key = keyOf(row);
        const group = index.get(key);
        if (group) group.push(row);
        else index.set(key, [row]);
    }
    return index;
}

function contextDigestMatches(context: HardwareContext): boolean {
    try { return hardwareContextDigestMatches(context); } catch { return false; }
}

function blockedReason(schematic: HardwareContext, netlist: HardwareContext): string | undefined {
    if (!contextDigestMatches(schematic) || !contextDigestMatches(netlist)) return "context-digest-mismatch";
    if (schematic.status !== "parsed" || netlist.status !== "parsed") return "failed-context";
    if (schematic.schemaVersion !== 1 || netlist.schemaVersion !== 1) return "unsupported-context-schema";
    const digestPattern = /^[0-9a-f]{64}$/u;
    if (![schematic.source.contentDigest, netlist.source.contentDigest].every(value => digestPattern.test(value))) return "source-digest-invalid";
    for (const context of [schematic, netlist]) {
        const facts = [...context.components, ...context.nets, ...context.edges, ...(context.pins ?? []),
            ...(context.childSheets ?? []).flatMap(sheet => [sheet, ...sheet.pins])];
        if (facts.some(fact => fact.sourceId !== context.source.sourceId)) return "fact-source-id-mismatch";
    }
    if (schematic.source.format !== "kicad-schematic" || netlist.source.format !== "kicad-netlist") return "source-format-mismatch";
    if (schematic.source.sourceId === netlist.source.sourceId) return "source-identity-not-independent";
    if (schematic.target !== schematic.source.target || netlist.target !== netlist.source.target ||
        schematic.boardRevision !== schematic.source.boardRevision || netlist.boardRevision !== netlist.source.boardRevision ||
        schematic.target !== netlist.target || schematic.boardRevision !== netlist.boardRevision ||
        schematic.revision !== netlist.revision || schematic.source.target !== netlist.source.target ||
        schematic.source.boardRevision !== netlist.source.boardRevision || schematic.source.project !== netlist.source.project ||
        schematic.source.scope.kind !== netlist.source.scope.kind ||
        (schematic.source.scope.kind === "root-local" && netlist.source.scope.kind === "root-local" &&
            (schematic.source.scope.rootId !== netlist.source.scope.rootId ||
                schematic.source.scope.principalIdentity !== netlist.source.scope.principalIdentity))) return "context-metadata-mismatch";
    return undefined;
}

// Only an admitted project can attest the geometry behind a port link. Check its
// internal relationships here before comparing the resulting pin partitions.
function projectConnectivity(context: HardwareContext): Map<string, string> | undefined {
    const project = context.schematicProject;
    if (!project) return context.source.parserVersion.startsWith("kicad-project/") ? undefined : new Map();
    const { sourceManifestRef: manifest, sheets, links } = project;
    if (manifest?.id !== context.source.sourceId || manifest.digest !== context.source.contentDigest ||
        manifest.version !== String(context.revision) || !Array.isArray(sheets) || !Array.isArray(links)) return;
    const pages = new Map(sheets.map(sheet => [sheet.path, sheet.file]));
    if (!pages.has("/") || pages.size !== sheets.length || new Set(pages.values()).size !== sheets.length ||
        new Set(sheets.map(sheet => sheet.uuid)).size !== sheets.length) return;
    const children = context.childSheets ?? [];
    const objects = new Map<string, string>();
    for (const { source } of [...context.nets, ...context.edges, ...context.components, ...(context.pins ?? []),
        ...children.flatMap(child => [child, ...child.pins])]) {
        if (!source.sheetPath || pages.get(source.sheetPath) !== source.file || objects.has(source.objectId)) return;
        objects.set(source.objectId, source.sheetPath);
    }
    const nets = new Map(context.nets.map(net => [net.code, net]));
    if (nets.size !== context.nets.length || context.edges.some(edge =>
        nets.get(edge.netCode)?.source.sheetPath !== edge.source.sheetPath ||
        objects.get(edge.pinObjectId!) !== edge.source.sheetPath) ||
        context.pins?.some(pin => objects.get(pin.componentObjectId) !== pin.source.sheetPath)) return;

    const instances = new Set(["/"]);
    const ports = new Map<string, { parent: string; instance: string; name: string }>();
    for (const child of children) {
        const parent = child.source.sheetPath!;
        const instance = (parent === "/" ? "/" : parent + "/") + child.uuid;
        if (instances.has(instance) || pages.get(instance) !== posix.join(posix.dirname(child.source.file), child.file)) return;
        instances.add(instance);
        const names = new Map<string, number>();
        for (const port of child.pins) names.set(port.name, (names.get(port.name) ?? 0) + 1);
        for (const port of child.pins) {
            if (port.source.sheetPath !== parent) return;
            if (port.status !== "confirmed") continue;
            if (names.get(port.name) !== 1) return;
            ports.set(port.source.objectId, { parent, instance, name: port.name });
        }
    }
    if (instances.size !== sheets.length) return;

    // Use an iterative union-find so a long chain of links cannot exhaust the stack.
    const parents = new Map<string, string>();
    function root(code: string): string {
        let current = code;
        while (parents.has(current)) {
            const parent = parents.get(current)!;
            const next = parents.get(parent) ?? parent;
            parents.set(current, next);
            current = next;
        }
        return current;
    }
    const labelCounts = new Map<string, number>();
    const labelKey = (net: HardwareContext["nets"][number]) => JSON.stringify([net.source.sheetPath, net.scope, net.name]);
    for (const net of context.nets) {
        if (!net.name || net.scope === "sheet") continue;
        const label = labelKey(net);
        labelCounts.set(label, (labelCounts.get(label) ?? 0) + 1);
    }
    const targets = new Set<string>();
    for (const link of links) {
        const from = nets.get(link?.from), to = nets.get(link?.to);
        if (!from || !to || from.source.sheetPath === to.source.sheetPath || to.status !== "confirmed" ||
            labelCounts.get(labelKey(to)) !== 1) return;
        if (link.kind === "global") {
            if (link.portObjectId !== undefined || from.status !== "confirmed" || from.scope !== "global" ||
                to.scope !== "global" || !from.name || from.name !== to.name || labelCounts.get(labelKey(from)) !== 1) return;
        } else if (link.kind === "hierarchical" && link.portObjectId) {
            const port = ports.get(link.portObjectId);
            if (!port || port.parent !== from.source.sheetPath || port.instance !== to.source.sheetPath ||
                to.scope !== "hierarchical" || port.name !== to.name || targets.has(to.code)) return;
            ports.delete(link.portObjectId);
            targets.add(to.code);
        } else return;
        const left = root(from.code), right = root(to.code);
        if (left === right) return;
        parents.set(right, left);
    }
    if (ports.size) return;
    // A confirmed child can terminate at an intermediate parent net with an
    // unresolved upstream port. That route cannot prove a split or a merge.
    const unresolved = new Set(context.nets.filter(net => net.status !== "confirmed").map(net => root(net.code)));
    const globals = new Map<string, string>();
    const connected = new Map<string, string>();
    for (const net of context.nets) {
        const code = root(net.code);
        if (!unresolved.has(code)) connected.set(net.code, code);
        if (net.status !== "confirmed") continue;
        if (net.scope === "hierarchical" && net.source.sheetPath !== "/" && !targets.has(net.code)) return;
        if (net.scope === "global" && net.name) {
            if (globals.has(net.name) && globals.get(net.name) !== code) return;
            globals.set(net.name, code);
        }
    }
    return connected;
}

function compare(schematic: HardwareContext, netlist: HardwareContext): HardwareContextComparison {
    const output: HardwareContextComparison = {
        status: "partial",
        schematic: { sourceId: schematic.source.sourceId, contentDigest: schematic.source.contentDigest, contextDigest: schematic.digest },
        netlist: { sourceId: netlist.source.sourceId, contentDigest: netlist.source.contentDigest, contextDigest: netlist.digest },
        findings: [],
    };
    const reason = blockedReason(schematic, netlist);
    const connected = reason || netlist.schematicProject ? undefined : projectConnectivity(schematic);
    if (!connected) {
        output.status = "blocked";
        output.findings.push({ code: reason ?? "invalid-schematic-project", status: "partial", message: "Contexts cannot be safely compared.", schematicRefs: [], netlistRefs: [] });
        return output;
    }

    let uncertain = false;
    let truncated = false;
    const sampleRefs = (facts: { source: HardwareProvenanceRef }[]) => {
        if (facts.length > maxWitnessPins) truncated = true;
        return facts.slice(0, maxWitnessPins).map(fact => ref(fact.source));
    };
    const addPartial = (code: string, message: string, schematicRefs: HardwareProvenanceRef[] = [], netlistRefs: HardwareProvenanceRef[] = []) => {
        uncertain = true;
        if (output.findings.length >= maxPartialFindings) { truncated = true; return; }
        output.findings.push({ code, status: "partial", message, schematicRefs, netlistRefs });
    };

    const unresolved = [...schematic.components, ...schematic.nets,
        ...(schematic.childSheets ?? []).flatMap(sheet => [sheet, ...sheet.pins])]
        .filter(fact => fact.status !== "confirmed");
    if (unresolved.length) addPartial("unresolved-schematic-object", "Schematic coverage is incomplete.",
        sampleRefs(unresolved));

    const schematicPins = new Map<string, { edge: HardwareContext["edges"][number]; pin: NonNullable<HardwareContext["pins"]>[number] }>();
    const schematicDuplicates = new Set<string>();
    const edgeKey = (edge: HardwareContext["edges"][number]) => pinKey(edge.ref, edge.pin);
    const schematicEdges = indexBy(schematic.edges, edgeKey);
    const exportedEdges = indexBy(netlist.edges, edgeKey);
    const components = indexBy(schematic.components, component => component.source.objectId);
    const schematicFacts = indexBy(schematic.nets, net => net.code);
    const netlistFacts = indexBy(netlist.nets, net => net.code);
    const pinsByKey = new Map<string, NonNullable<HardwareContext["pins"]>>();
    const pinIds = new Set<string>();
    const duplicateIds = new Set<string>();
    for (const pin of schematic.pins ?? []) {
        const key = pinKey(pin.ref, pin.number);
        const pins = pinsByKey.get(key) ?? [];
        pins.push(pin);
        pinsByKey.set(key, pins);
        if (pinIds.has(pin.source.objectId)) duplicateIds.add(pin.source.objectId);
        pinIds.add(pin.source.objectId);
    }
    const netEdges = new Map<string, HardwareContext["edges"][number]>();
    for (const edge of netlist.edges) {
        const key = edgeKey(edge);
        const matches = pinsByKey.get(key) ?? [];
        if (matches.length !== 1 || (edge.unit !== undefined && edge.unit !== matches[0]!.unit)) {
            addPartial("ambiguous-netlist-pin", "Exported pin has no unique matching schematic unit.",
                sampleRefs(matches), [ref(edge.source)]);
            continue;
        }
        const matchingNets = netlistFacts.get(edge.netCode) ?? [];
        if (matchingNets.length !== 1 || matchingNets[0]?.status !== "confirmed") {
            addPartial("ambiguous-netlist-net", `Netlist edge ${edge.ref}.${edge.pin} references an ambiguous or incomplete net.`, [], [ref(edge.source), ...sampleRefs(matchingNets)]);
            continue;
        }
        if (exportedEdges.get(key)!.length > 1) {
            schematicDuplicates.add(key);
            addPartial("duplicate-pin-identity", `Netlist pin ${edge.ref}.${edge.pin} has ambiguous membership.`, [], [ref(edge.source)]);
        } else if (edge.status === "confirmed") netEdges.set(key, edge);
        else addPartial("partial-netlist-edge", `Netlist membership for ${edge.ref}.${edge.pin} is not confirmed.`, [], [ref(edge.source)]);
    }
    for (const edge of schematic.edges) {
        const key = edgeKey(edge);
        const matches = pinsByKey.get(key) ?? [];
        if (matches.length !== 1) {
            schematicDuplicates.add(key);
            addPartial("duplicate-pin-identity", "Schematic pin identity is not unique.",
                [ref(edge.source), ...sampleRefs(matches)]);
            continue;
        }
        const pin = matches[0]!;
        const owners = components.get(pin.componentObjectId) ?? [];
        if (pin.unit !== edge.unit || edge.pinObjectId !== pin.source.objectId || duplicateIds.has(pin.source.objectId) ||
            owners.length !== 1 || owners[0]!.ref !== pin.ref || owners[0]!.unit !== pin.unit || owners[0]!.status !== "confirmed") {
            addPartial("inconsistent-schematic-pin", "Schematic edge, pin and component do not share a confirmed identity.",
                [ref(edge.source), ref(pin.source), ...sampleRefs(owners)]);
            continue;
        }
        if (schematicEdges.get(key)!.length !== 1) {
            schematicDuplicates.add(key);
            addPartial("duplicate-schematic-edge-identity", `Schematic pin ${edge.ref}.${edge.pin} has duplicate edges.`, sampleRefs(schematicEdges.get(key)!));
            continue;
        }
        const matchingNets = schematicFacts.get(edge.netCode) ?? [];
        if (matchingNets.length !== 1 || matchingNets[0]?.status !== "confirmed" ||
            (schematic.schematicProject && !connected.has(edge.netCode))) {
            addPartial("ambiguous-schematic-net", `Schematic edge ${edge.ref}.${edge.pin} references an ambiguous or incomplete net.`, [ref(edge.source), ...sampleRefs(matchingNets)]);
            continue;
        }
        if (edge.status === "confirmed" && pin.status === "confirmed" && pin.connection === "connected") schematicPins.set(key, { edge, pin });
        else addPartial("partial-schematic-edge", `Schematic membership for ${edge.ref}.${edge.pin} is not uniquely confirmed.`, [ref(edge.source), ref(pin.source)]);
    }
    for (const pin of schematic.pins ?? []) {
        if (pin.status !== "confirmed" || pin.connection === "unknown") {
            addPartial("partial-schematic-pin", `Schematic pin ${pin.ref}.${pin.number} is incomplete.`, [ref(pin.source)]);
        }
    }

    // Coverage is anchored in the schematic's confirmed connected pins, so matching omissions
    // from both edge lists cannot disappear from the comparison's universe.
    for (const pin of schematic.pins ?? []) {
        if (pin.status !== "confirmed" || pin.connection !== "connected") continue;
        const key = pinKey(pin.ref, pin.number);
        if (pinsByKey.get(key)?.length !== 1) {
            addPartial("duplicate-pin-identity", "Connected pin has no unique physical identity.", [ref(pin.source)]);
            continue;
        }
        if (schematicEdges.get(key)?.length !== 1 || exportedEdges.get(key)?.length !== 1 ||
            !schematicPins.has(key) || !netEdges.has(key)) {
            schematicDuplicates.add(key);
            addPartial("connected-pin-edge-coverage-missing", `Confirmed connected schematic pin ${pin.ref}.${pin.number} lacks exactly one confirmed edge on each side.`,
                [ref(pin.source), ...sampleRefs(schematicEdges.get(key) ?? [])], sampleRefs(exportedEdges.get(key) ?? []));
        }
    }

    const allKeys = new Set([...schematicPins.keys(), ...netEdges.keys()]);
    for (const key of allKeys) {
        if (schematicDuplicates.has(key)) continue;
        const s = schematicPins.get(key);
        const n = netEdges.get(key);
        if (!s || !n) {
            addPartial("membership-unavailable", "A pin has no confirmed membership on both sides.", s ? [ref(s.edge.source), ref(s.pin.source)] : [], n ? [ref(n.source)] : []);
        }
    }
    if (truncated) output.findings.push({ code: "comparison-findings-truncated", status: "partial",
        message: "Only a sample of incomplete findings and their source references is shown.", schematicRefs: [], netlistRefs: [] });

    // Two partitions agree iff every group on each side maps to one group on
    // the other. The first pin of a group witnesses any later disagreement.
    const bySchematic = new Map<string, string>();
    const byNetlist = new Map<string, string>();
    const sample: string[] = [];
    let checked = 0;
    let split = false, merge = false;
    const schematicCode = (key: string) => {
        const code = schematicPins.get(key)!.edge.netCode;
        return connected.get(code) ?? code;
    };
    const witness = (code: string, first: string, other: string) => {
        output.findings.push({ code, status: "confirmed",
            message: "These two pins witness a confirmed split or merge between the schematic and the export.",
            schematicRefs: [first, other].map(key => ref(schematicPins.get(key)!.edge.source)),
            netlistRefs: [first, other].map(key => ref(netEdges.get(key)!.source)) });
    };
    for (const key of schematicPins.keys()) {
        if (schematicDuplicates.has(key) || !netEdges.has(key)) continue;
        if (sample.length < maxWitnessPins) sample.push(key);
        checked++;
        const s = schematicCode(key), n = netEdges.get(key)!.netCode;
        const firstS = bySchematic.get(s), firstN = byNetlist.get(n);
        if (firstS === undefined) bySchematic.set(s, key);
        else if (!split && netEdges.get(firstS)!.netCode !== n) {
            witness("net-split-conflict", firstS, key);
            split = true;
        }
        if (firstN === undefined) byNetlist.set(n, key);
        else if (!merge && schematicCode(firstN) !== s) {
            witness("net-merge-conflict", firstN, key);
            merge = true;
        }
        if (split && merge) break;
    }
    if (split || merge) output.status = "conflict";
    else if (uncertain || !checked) output.status = "partial";
    else {
        output.status = "agree";
        output.findings.push({ code: "confirmed-connectivity-agreement", status: "confirmed",
            message: `All ${checked} confirmed pins agree on connectivity. References show ${sample.length} pins.`,
            schematicRefs: sample.flatMap(k => [ref(schematicPins.get(k)!.edge.source), ref(schematicPins.get(k)!.pin.source)]),
            netlistRefs: sample.map(k => ref(netEdges.get(k)!.source)) });
    }
    return output;
}

export function compareSchematicNetlistContexts(schematic: HardwareContext, netlist: HardwareContext): HardwareContextComparison {
    return compare(schematic, netlist);
}
