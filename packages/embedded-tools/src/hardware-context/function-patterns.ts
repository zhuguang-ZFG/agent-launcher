// Conservative, deterministic E17 pattern candidates over one verified
// HardwareContext. These are ephemeral structural hints, never reviewed
// KnowledgeClaims or evidence of electrical behavior.

import type { HardwareContext } from "./context.ts";
import { hardwareContextDigestMatches } from "./context.ts";

export const CIRCUIT_FUNCTION_RULE_VERSION = "e17-function-patterns/2";

const SHA256 = /^[0-9a-f]{64}$/u;
const MAX_CONTEXT_FACTS = 20_000;
const MAX_CANDIDATES = 64;
const MAX_REFERENCES_PER_CANDIDATE = 128;

export type CircuitFunctionKind =
    | "i2c-label-hint"
    | "uart-label-hint"
    | "spi-label-hint"
    | "rail-label-resistor-link"
    | "series-resistor-chain"
    | "rc-shared-net-hint";

/** Every reference is a stable HardwareContext source objectId. */
export interface CircuitFunctionCandidate {
    kind: CircuitFunctionKind;
    status: "candidate";
    ruleVersion: string;
    sourceId: string;
    sourceDigest: string;
    contextDigest: string;
    componentRefs: string[];
    pinRefs: string[];
    netRefs: string[];
    conditions: string[];
    unknowns: string[];
}

type ComponentFact = HardwareContext["components"][number];
type EdgeFact = HardwareContext["edges"][number];
type NetFact = HardwareContext["nets"][number];
type PinFact = NonNullable<HardwareContext["pins"]>[number];
type SchematicComponent = ComponentFact & { unit: number; libId: string; uuid: string };
type SchematicEdge = EdgeFact & { unit: number; pinObjectId: string };

interface ResolvedEdge {
    component: SchematicComponent;
    edge: SchematicEdge;
    pin: PinFact;
    net: NetFact;
}

interface TwoTerminalComponent {
    component: SchematicComponent;
    edges: [ResolvedEdge, ResolvedEdge];
}

const R_LIB_IDS = new Set(["Device:R", "Device:R_Small"]);
const C_LIB_IDS = new Set(["Device:C", "Device:C_Small", "Device:C_Polarized"]);
const RAIL_LABELS = new Set(["3V3", "5V", "VCC", "VDD"]);
const SIGNAL_LABELS = new Set(["SDA", "SCL", "RESET", "RST"]);

function object(value: unknown): value is Record<string, unknown> {
    return typeof value === "object" && value !== null && !Array.isArray(value);
}

function hasObjectId(value: { source: { objectId: string } }): boolean {
    return typeof value.source?.objectId === "string" && value.source.objectId.length > 0;
}

function isSchematicComponent(component: ComponentFact): component is SchematicComponent {
    return Number.isSafeInteger((component as SchematicComponent).unit) &&
        typeof (component as SchematicComponent).libId === "string" &&
        typeof (component as SchematicComponent).uuid === "string" &&
        hasObjectId(component);
}

function isSchematicEdge(edge: EdgeFact): edge is SchematicEdge {
    return Number.isSafeInteger((edge as SchematicEdge).unit) &&
        typeof (edge as SchematicEdge).pinObjectId === "string" &&
        (edge as SchematicEdge).pinObjectId.length > 0 && hasObjectId(edge);
}

function validContext(context: HardwareContext): boolean {
    try {
        if (!object(context) || context.schemaVersion !== 1 || context.status !== "parsed" ||
            context.source?.format !== "kicad-schematic" ||
            typeof context.source.sourceId !== "string" || context.source.sourceId.length === 0 ||
            typeof context.source.contentDigest !== "string" || !SHA256.test(context.source.contentDigest) ||
            typeof context.digest !== "string" || !SHA256.test(context.digest) ||
            !Array.isArray(context.components) || !Array.isArray(context.nets) ||
            !Array.isArray(context.edges) || !Array.isArray(context.pins) || !Array.isArray(context.diagnostics)) {
            return false;
        }
        // `parsed` describes parser execution, while individual facts can still
        // be partial/ambiguous. Do not infer function patterns from such a context.
        if (context.components.some((fact) => fact.status !== "confirmed") ||
            context.nets.some((fact) => fact.status !== "confirmed") ||
            context.edges.some((fact) => fact.status !== "confirmed") ||
            context.pins.some((fact) => fact.status !== "confirmed")) return false;
        const expectedSourceId = context.source.sourceId;
        if (context.components.some((fact) => fact.sourceId !== expectedSourceId) ||
            context.nets.some((fact) => fact.sourceId !== expectedSourceId) ||
            context.edges.some((fact) => fact.sourceId !== expectedSourceId) ||
            context.pins.some((fact) => fact.sourceId !== expectedSourceId)) return false;
        const componentsById = new Map<string, SchematicComponent[]>();
        for (const component of context.components) {
            if (!isSchematicComponent(component)) return false;
            const schematicComponent = component as SchematicComponent;
            if (schematicComponent.unit < 1 || schematicComponent.source.objectId !== `symbol:${schematicComponent.uuid}`) return false;
            const group = componentsById.get(schematicComponent.source.objectId) ?? [];
            group.push(schematicComponent);
            componentsById.set(schematicComponent.source.objectId, group);
        }
        for (const pin of context.pins) {
            const owners = componentsById.get(pin.componentObjectId);
            if (!owners || owners.length !== 1 || owners[0]!.ref !== pin.ref || owners[0]!.unit !== pin.unit) return false;
        }
        // Emitted references are bare objectIds, so an identity shared across
        // different source domains cannot be safely attributed to this source.
        const objectIdSources = new Map<string, Set<string>>();
        for (const fact of [...context.components, ...context.nets, ...context.edges, ...context.pins]) {
            const objectId = fact.source?.objectId;
            if (typeof objectId !== "string" || objectId.length === 0) continue;
            const sources = objectIdSources.get(objectId) ?? new Set<string>();
            sources.add(fact.sourceId);
            objectIdSources.set(objectId, sources);
        }
        if ([...objectIdSources.values()].some((sources) => sources.size > 1)) return false;
        if (context.components.length + context.nets.length + context.edges.length + context.pins.length > MAX_CONTEXT_FACTS) {
            return false;
        }
        return hardwareContextDigestMatches(context);
    } catch {
        return false;
    }
}

function sortedUnique(values: readonly string[]): string[] {
    return [...new Set(values.filter((value) => typeof value === "string" && value.length > 0))].sort();
}

function buildCandidate(
    context: HardwareContext,
    input: Omit<CircuitFunctionCandidate, "status" | "ruleVersion" | "sourceId" | "sourceDigest" | "contextDigest">,
): CircuitFunctionCandidate | undefined {
    const componentRefs = sortedUnique(input.componentRefs);
    const pinRefs = sortedUnique(input.pinRefs);
    const netRefs = sortedUnique(input.netRefs);
    if (componentRefs.length === 0 || pinRefs.length === 0 || netRefs.length === 0 ||
        componentRefs.length + pinRefs.length + netRefs.length > MAX_REFERENCES_PER_CANDIDATE) return undefined;
    const uniquelyOwned = <T extends { sourceId: string; source: { objectId: string } }>(facts: readonly T[], refs: readonly string[]) =>
        refs.every((ref) => facts.filter((fact) => fact.sourceId === context.source.sourceId && fact.source.objectId === ref).length === 1);
    if (!uniquelyOwned(context.components, componentRefs) || !uniquelyOwned(context.pins ?? [], pinRefs) ||
        !uniquelyOwned(context.nets, netRefs)) return undefined;
    return {
        ...input,
        status: "candidate",
        ruleVersion: CIRCUIT_FUNCTION_RULE_VERSION,
        sourceId: context.source.sourceId,
        sourceDigest: context.source.contentDigest,
        contextDigest: context.digest,
        componentRefs,
        pinRefs,
        netRefs,
        conditions: sortedUnique(input.conditions),
        unknowns: sortedUnique(input.unknowns),
    };
}

function netName(net: NetFact): string {
    return typeof net.name === "string" ? net.name.trim().toUpperCase() : "";
}

function resolvedEdges(context: HardwareContext): ResolvedEdge[] {
    const components = new Map<string, SchematicComponent>();
    const ambiguousComponents = new Set<string>();
    for (const component of context.components) {
        if (!isSchematicComponent(component) || component.status !== "confirmed" ||
            component.sourceId !== context.source.sourceId) continue;
        const id = component.source.objectId;
        if (components.has(id)) {
            components.delete(id);
            ambiguousComponents.add(id);
        } else if (!ambiguousComponents.has(id)) components.set(id, component);
    }

    const pins = new Map<string, PinFact>();
    const ambiguousPins = new Set<string>();
    for (const pin of context.pins ?? []) {
        if (pin.status !== "confirmed" || pin.connection !== "connected" ||
            pin.sourceId !== context.source.sourceId || !hasObjectId(pin)) continue;
        const id = pin.source.objectId;
        if (pins.has(id)) {
            pins.delete(id);
            ambiguousPins.add(id);
        } else if (!ambiguousPins.has(id)) {
            pins.set(id, pin);
        }
    }

    const netsByCode = new Map<string, NetFact[]>();
    for (const net of context.nets) {
        if (net.status !== "confirmed" || net.sourceId !== context.source.sourceId || !hasObjectId(net)) continue;
        const group = netsByCode.get(net.code) ?? [];
        group.push(net);
        netsByCode.set(net.code, group);
    }

    const result: ResolvedEdge[] = [];
    for (const edge of context.edges) {
        if (edge.status !== "confirmed" || edge.sourceId !== context.source.sourceId || !isSchematicEdge(edge)) continue;
        const pin = pins.get(edge.pinObjectId);
        const netMatches = netsByCode.get(edge.netCode);
        if (!pin || !netMatches || netMatches.length !== 1 || pin.ref !== edge.ref ||
            pin.unit !== edge.unit || pin.number !== edge.pin) continue;
        const component = components.get(pin.componentObjectId);
        const net = netMatches[0];
        if (!component || !net || component.ref !== pin.ref || component.unit !== pin.unit ||
            net.code !== edge.netCode) continue;
        result.push({ component, edge, pin, net });
    }
    return result.sort((left, right) => left.edge.pinObjectId.localeCompare(right.edge.pinObjectId));
}

function twoTerminalComponents(context: HardwareContext, edges: readonly ResolvedEdge[], libraryIds: ReadonlySet<string>): TwoTerminalComponent[] {
    const grouped = new Map<string, ResolvedEdge[]>();
    for (const resolved of edges) {
        if (!libraryIds.has(resolved.component.libId)) continue;
        const key = resolved.component.source.objectId;
        const group = grouped.get(key) ?? [];
        group.push(resolved);
        grouped.set(key, group);
    }
    const result: TwoTerminalComponent[] = [];
    for (const [objectId, group] of [...grouped.entries()].sort(([a], [b]) => a.localeCompare(b))) {
        if (group.length !== 2 || group[0]?.edge.pinObjectId === group[1]?.edge.pinObjectId ||
            group[0]?.net.source.objectId === group[1]?.net.source.objectId) continue;
        const component = group[0]?.component;
        if (!component || context.components.filter((candidate) => candidate.sourceId === context.source.sourceId && candidate.source.objectId === objectId).length !== 1) continue;
        result.push({ component, edges: [group[0]!, group[1]!] });
    }
    return result;
}

function edgeReferences(edges: readonly ResolvedEdge[]) {
    return {
        componentRefs: edges.map((edge) => edge.component.source.objectId),
        pinRefs: edges.map((edge) => edge.edge.pinObjectId),
        netRefs: edges.map((edge) => edge.net.source.objectId),
    };
}

const serialInterfaces = [
    { kind: "uart-label-hint", labels: ["TX", "RX"], unknown: "baud rate and frame format are unknown" },
    { kind: "spi-label-hint", labels: ["SCK", "MOSI", "MISO"], unknown: "chip select, clock mode and frequency are unknown" },
] as const;

function serialLabelHints(context: HardwareContext, edges: readonly ResolvedEdge[]): CircuitFunctionCandidate[] {
    const results: CircuitFunctionCandidate[] = [];
    const edgeCount = new Map<string, number>();
    for (const edge of context.edges) {
        if (isSchematicEdge(edge)) edgeCount.set(edge.pinObjectId, (edgeCount.get(edge.pinObjectId) ?? 0) + 1);
    }
    for (const { kind, labels, unknown } of serialInterfaces) {
        const nets = labels.map(label => context.nets.filter(net => netName(net) === label));
        if (nets.some(matches => matches.length !== 1)) continue;
        const selected = new Set(nets.map(matches => matches[0]!));
        const connected = edges.filter(item => selected.has(item.net));
        const sheet = connected[0]?.component.source.sheetPath;
        if (!sheet || connected.some(({ component, edge, pin, net }) => edgeCount.get(edge.pinObjectId) !== 1 ||
            edge.netName !== net.name || [component, pin, net, edge].some(fact => fact.source.sheetPath !== sheet))) continue;

        // Independent labels on unrelated devices cannot establish a shared interface.
        const bySymbol = new Map<SchematicComponent, ResolvedEdge[]>();
        for (const item of connected) {
            const group = bySymbol.get(item.component) ?? [];
            group.push(item);
            bySymbol.set(item.component, group);
        }
        const participants = [...bySymbol.values()].filter(group => group.length === labels.length &&
            new Set(group.map(item => item.net)).size === labels.length &&
            new Set(group.map(item => item.pin.number)).size === labels.length).flat();
        const candidate = buildCandidate(context, {
            kind,
            ...edgeReferences(participants),
            conditions: ["unique " + labels.join("/") + " labels connect to distinct pins of the same symbol on one sheet"],
            unknowns: [unknown, "labels alone do not establish protocol, pin direction, voltage levels, review state or electrical correctness"],
        });
        if (candidate) results.push(candidate);
    }
    return results;
}

/**
 * Derive a small set of source-addressed topology candidates from one verified
 * schematic context. Invalid, failed, incomplete or non-schematic contexts
 * return no candidate. No values or names are treated as electrical proof.
 */
export function deriveCircuitFunctionCandidates(context: HardwareContext): CircuitFunctionCandidate[] {
    if (!validContext(context)) return [];
    const edges = resolvedEdges(context);
    const resistors = twoTerminalComponents(context, edges, R_LIB_IDS);
    const capacitors = twoTerminalComponents(context, edges, C_LIB_IDS);
    const candidates: CircuitFunctionCandidate[] = [];
    const add = (candidate: CircuitFunctionCandidate | undefined): boolean => {
        if (candidates.length >= MAX_CANDIDATES) return false;
        if (candidate) candidates.push(candidate);
        return candidates.length < MAX_CANDIDATES;
    };

    for (const hint of serialLabelHints(context, edges)) add(hint);

    // Interface labels are only hints. Require unique, confirmed net identities
    // and at least one independently source-addressed pin on each named net.
    const namedNets = new Map<string, NetFact[]>();
    for (const net of context.nets) {
        if (net.status !== "confirmed" || !hasObjectId(net)) continue;
        const name = netName(net);
        if (name !== "SDA" && name !== "SCL") continue;
        if (net.sourceId !== context.source.sourceId) {
            namedNets.set(name, [...(namedNets.get(name) ?? []), net]);
            continue;
        }
        const group = namedNets.get(name) ?? [];
        group.push(net);
        namedNets.set(name, group);
    }
    const sda = namedNets.get("SDA");
    const scl = namedNets.get("SCL");
    if (sda?.length === 1 && scl?.length === 1) {
        const pairEdges = edges.filter((edge) =>
            (edge.net.code === sda[0]!.code && edge.net.source.objectId === sda[0]!.source.objectId) ||
            (edge.net.code === scl[0]!.code && edge.net.source.objectId === scl[0]!.source.objectId));
        if (sda[0]!.sourceId === context.source.sourceId && scl[0]!.sourceId === context.source.sourceId &&
            pairEdges.some((edge) => edge.net.code === sda[0]!.code) &&
            pairEdges.some((edge) => edge.net.code === scl[0]!.code)) {
            const refs = edgeReferences(pairEdges);
            add(buildCandidate(context, {
                kind: "i2c-label-hint",
                ...refs,
                netRefs: refs.netRefs,
                conditions: ["unique confirmed net labels SDA and SCL each have at least one confirmed pin edge"],
                unknowns: [
                    "net labels are clues only and do not establish that the circuit implements I2C",
                    "device roles, voltage levels, pull-ups, timing, review state, and electrical correctness are unknown",
                ],
            }));
        }
    }

    // A rail-looking label paired through a resistor with a signal-looking label
    // is reported as a label relationship only; polarity and actual voltage are unknown.
    for (const resistor of resistors) {
        const [left, right] = resistor.edges;
        const leftName = netName(left.net);
        const rightName = netName(right.net);
        const rail = RAIL_LABELS.has(leftName) ? left : RAIL_LABELS.has(rightName) ? right : undefined;
        const signal = rail === left ? right : rail === right ? left : undefined;
        if (!rail || !signal || !SIGNAL_LABELS.has(netName(signal.net))) continue;
        if (!add(buildCandidate(context, {
            kind: "rail-label-resistor-link",
            ...edgeReferences(resistor.edges),
            conditions: ["a confirmed Device:R symbol connects one net labelled 3V3, 5V, VCC, or VDD to a net labelled SDA, SCL, RESET, or RST"],
            unknowns: [
                "net names do not prove voltage, polarity, or electrical direction",
                "resistor value, component identity beyond its library identifier, review state, and functional correctness are not verified",
            ],
        }))) break;
    }

    // Two confirmed 2-pin resistor symbols sharing exactly one net form a
    // series-chain topology candidate; this does not imply divider behavior.
    const byNet = new Map<string, ResolvedEdge[]>();
    for (const resistor of resistors) {
        for (const edge of resistor.edges) {
            const group = byNet.get(edge.net.source.objectId) ?? [];
            group.push(edge);
            byNet.set(edge.net.source.objectId, group);
        }
    }
    const seenChains = new Set<string>();
    for (const [middleNetId, connected] of [...byNet.entries()].sort(([a], [b]) => a.localeCompare(b))) {
        const distinct = [...new Map(connected.map((edge) => [edge.component.source.objectId, edge])).values()]
            .sort((a, b) => a.component.source.objectId.localeCompare(b.component.source.objectId));
        for (let leftIndex = 0; leftIndex < distinct.length; leftIndex += 1) {
            for (let rightIndex = leftIndex + 1; rightIndex < distinct.length; rightIndex += 1) {
                const left = distinct[leftIndex]!;
                const right = distinct[rightIndex]!;
                const leftPart = resistors.find((part) => part.component.source.objectId === left.component.source.objectId);
                const rightPart = resistors.find((part) => part.component.source.objectId === right.component.source.objectId);
                if (!leftPart || !rightPart) continue;
                const sharedNetIds = leftPart.edges.map((edge) => edge.net.source.objectId)
                    .filter((netId) => rightPart.edges.some((edge) => edge.net.source.objectId === netId));
                if (sharedNetIds.length !== 1 || sharedNetIds[0] !== middleNetId) continue;
                const pairKey = [leftPart.component.source.objectId, rightPart.component.source.objectId].sort().join("\0");
                if (seenChains.has(pairKey)) continue;
                seenChains.add(pairKey);
                const partEdges = [...leftPart.edges, ...rightPart.edges];
                if (!add(buildCandidate(context, {
                    kind: "series-resistor-chain",
                    ...edgeReferences(partEdges),
                    conditions: ["two confirmed Device:R symbols have exactly one shared net and two distinct outer nets"],
                    unknowns: [
                        "input/output roles and supply references are not established",
                        "resistor values, divider ratio, node voltages, review state, and electrical correctness are unknown",
                    ],
                }))) return candidates;
            }
        }
    }

    // Any R/C pair sharing confirmed connectivity is a limited topology hint,
    // not a filter, time-constant, or response claim.
    const rcPairs = new Map<string, ResolvedEdge[]>();
    for (const resistor of resistors) {
        for (const capacitor of capacitors) {
            const shared = resistor.edges.flatMap((rEdge) => capacitor.edges
                .filter((cEdge) => cEdge.net.source.objectId === rEdge.net.source.objectId)
                .map((cEdge) => [rEdge, cEdge] as const));
            if (shared.length === 0) continue;
            const key = `${resistor.component.source.objectId}\0${capacitor.component.source.objectId}`;
            const pairEdges = shared.flatMap(([rEdge, cEdge]) => [rEdge, cEdge]);
            rcPairs.set(key, [...(rcPairs.get(key) ?? []), ...pairEdges]);
        }
    }
    for (const [key, pairEdges] of [...rcPairs.entries()].sort(([a], [b]) => a.localeCompare(b))) {
        const [resistorId, capacitorId] = key.split("\0");
        const resistor = resistors.find((part) => part.component.source.objectId === resistorId);
        const capacitor = capacitors.find((part) => part.component.source.objectId === capacitorId);
        if (!resistor || !capacitor) continue;
        if (!add(buildCandidate(context, {
            kind: "rc-shared-net-hint",
            ...edgeReferences(pairEdges),
            conditions: ["confirmed Device:R and Device:C symbols have at least one shared confirmed net"],
            unknowns: [
                "series or parallel topology beyond the shared net, frequency response, and time constant are unknown",
                "component values, operating conditions, review state, and electrical correctness are not established",
            ],
        }))) break;
    }

    return candidates.sort((left, right) =>
        left.kind.localeCompare(right.kind) || left.componentRefs.join("\0").localeCompare(right.componentRefs.join("\0")) ||
        left.netRefs.join("\0").localeCompare(right.netRefs.join("\0")));
}
