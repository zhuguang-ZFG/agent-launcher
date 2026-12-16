import { createHash } from "node:crypto";
import { posix } from "node:path";
import { canonicalize, validateContract, type ImmutableReference, type SchematicProject } from "../../../contracts/src/index.ts";
import { validSourcePath, type ProjectSourceAuthority } from "../../../workspace-service/src/content/source-manifest.ts";
import { buildHardwareContext, HardwareContextError, type HardwareContext } from "./context.ts";
import { KICAD_NETLIST_CAPABILITY } from "./parsers/kicad.ts";
import { compareSchematicNetlistContexts } from "./schematic-netlist-comparison.ts";
import { KICAD_SCHEMATIC_CAPABILITY, parseKicadSchematic, schematicDependencies } from "./parsers/kicad-schematic.ts";
import type { FileHardwareSourceStore } from "./source-store.ts";
import { hardwareSourceVisible, type HardwareSourcePrincipal } from "./sources.ts";

export const projectParserVersion = "kicad-project/1";
export interface SchematicAuthority {
    workspace: ProjectSourceAuthority;
    sources: FileHardwareSourceStore;
    target: string;
    boardRevision: string;
}

function requireMatch(value: unknown): asserts value {
    if (!value) throw new HardwareContextError("ContextMismatch", "Schematic project identity or hierarchy mismatch");
}

function assemble(authority: SchematicAuthority, principal: HardwareSourcePrincipal, reference: ImmutableReference) {
    const snapshot = authority.workspace.resolve(reference);
    const { sourceManifestRef, scope, projectId, sourceRevision } = snapshot;
    requireMatch(hardwareSourceVisible(scope, principal) && sourceRevision > 0);
    const sourceId = sourceManifestRef.id;
    const source = { sourceId, contentDigest: sourceManifestRef.digest, format: "kicad-schematic" as const,
        parserVersion: projectParserVersion, project: projectId, scope, target: authority.target, boardRevision: authority.boardRevision };
    const schematicProject: SchematicProject = { sourceManifestRef, sheetParserVersion: KICAD_SCHEMATIC_CAPABILITY.parserVersion,
        sheets: [], links: [] };
    const pages = new Map<string, ReturnType<typeof parseKicadSchematic>>();
    const globals = new Map<string, string>();
    const objects = new Set<string>();
    const units = new Set<string>();
    const physicalPins = new Set<string>();
    const decoder = new TextDecoder("utf-8", { fatal: true });
    const rootUuid = snapshot.files.find(file => file.sheet?.path === "/")?.sheet?.uuid;
    requireMatch(rootUuid);
    for (const { file, bytes, digest, byteLength, sheet } of snapshot.files) {
        requireMatch(file.endsWith(".kicad_sch") === Boolean(sheet));
        if (!sheet) continue;
        const text = decoder.decode(bytes);
        const page = parseKicadSchematic(text, file, sheet.path, rootUuid);
        requireMatch(page.ok && page.sheet.uuid === sheet.uuid);
        for (const component of page.components) {
            const key = canonicalize([component.ref, component.unit]);
            requireMatch(!units.has(key));
            units.add(key);
        }
        for (const pin of page.pins) {
            const key = canonicalize([pin.ref, pin.number]);
            requireMatch(!physicalPins.has(key));
            physicalPins.add(key);
        }
        const dependencies = schematicDependencies(text);
        requireMatch(dependencies.length === page.childSheets.length && dependencies.every((name, i) =>
            validSourcePath(name) && !name.includes("$") && name === page.childSheets[i].file));
        pages.set(sheet.path, page);
        schematicProject.sheets.push({ file, digest, byteLength, ...sheet });
        // Global labels have one local fact per page. Preserve both locations on a cross-page link.
        const codes = new Map<string, string>();
        for (const net of page.nets) {
            if (net.scope !== "global") continue;
            const local = net.code + ":" + sheet.uuid;
            codes.set(net.code, local);
            net.code = local;
            net.source.objectId = "net:" + encodeURIComponent(local);
        }
        for (const item of [...page.edges, ...(page.portLinks ?? [])]) item.netCode = codes.get(item.netCode) ?? item.netCode;
        for (const fact of [...page.components, ...page.nets, ...page.edges, ...page.pins,
            ...page.childSheets.flatMap(child => [child, ...child.pins])]) {
            requireMatch(!objects.has(fact.source.objectId));
            objects.add(fact.source.objectId);
        }
    }
    const names = new Map(schematicProject.sheets.map(sheet => [sheet.path, sheet.file]));
    const visited = new Set<string>();
    function visit(path: string) {
        const page = pages.get(path);
        const file = names.get(path);
        requireMatch(page && file && !visited.has(path));
        visited.add(path);
        const ports = new Map(page.portLinks?.map(link => [link.portUuid, link.netCode]));
        const unresolved = new Set<string>();
        const bound = new Set<string>();
        const uncertain = page.diagnostics.some(d => ["unknown-schematic-object", "unsupported-wire-angle",
            "unmarked-interior-crossing", "no-connect-conflict"].includes(d.code));
        const ambiguous = page.diagnostics.some(d => ["conflicting-net-labels", "ambiguous-label-scope"].includes(d.code));
        page.diagnostics = page.diagnostics.filter(d => d.code !== "hierarchy-not-aggregated");
        for (const child of page.childSheets) {
            const instance = posix.join(path, child.uuid);
            requireMatch(instance === (path === "/" ? "/" : path + "/") + child.uuid &&
                names.get(instance) === posix.join(posix.dirname(file), child.file));
            const nested = visit(instance);
            const labels = nested.nets.filter(net => net.scope === "hierarchical");
            const matched = new Set<string>();
            for (const port of child.pins) {
                const from = ports.get(port.uuid);
                const candidates = labels.filter(net => net.name === port.name);
                if (uncertain || !from || child.pins.filter(pin => pin.name === port.name).length !== 1 ||
                    candidates.length !== 1 || candidates[0].status !== "confirmed") {
                    if (from) unresolved.add(from);
                    continue;
                }
                port.status = "confirmed";
                bound.add(from);
                matched.add(candidates[0].code);
                schematicProject.links.push({ kind: "hierarchical", from, to: candidates[0].code, portObjectId: port.source.objectId });
            }
            for (const net of labels) if (!matched.has(net.code)) net.status = "partial";
            if (child.pins.every(pin => pin.status === "confirmed") && matched.size === labels.length) child.status = "confirmed";
            else page.diagnostics.push({ code: "unresolved-sheet-port", message: "Incomplete hierarchical connection in " + file,
                severity: "warning", line: child.source.line });
        }
        for (const net of page.nets) {
            // A local label sharing a port's spelling does not itself touch that port.
            if (!uncertain && !ambiguous && !unresolved.has(net.code) && (bound.has(net.code) ||
                (net.name && page.childSheets.some(child => child.pins.some(port => port.name === net.name))))) {
                net.status = "confirmed";
            }
            if (net.scope === "global" && net.name && net.status === "confirmed") {
                const from = globals.get(net.name);
                if (from) schematicProject.links.push({ kind: "global", from, to: net.code });
                else globals.set(net.name, net.code);
            }
        }
        return page;
    }
    visit("/");
    requireMatch(visited.size === pages.size);
    const all = [...pages.values()];
    for (const page of all) {
        const nets = new Map(page.nets.map(net => [net.code, net]));
        const pins = new Map(page.pins.map(pin => [pin.source.objectId, pin]));
        for (const edge of page.edges) {
            const net = nets.get(edge.netCode);
            const pin = pins.get(edge.pinObjectId);
            requireMatch(net && pin);
            edge.status = pin.status === "confirmed" ? net.status : pin.status;
        }
    }
    const stamp = <T>(fact: T) => ({ ...fact, sourceId });
    const body: Omit<HardwareContext, "digest"> = {
        schemaVersion: 1, revision: sourceRevision, target: source.target, boardRevision: source.boardRevision,
        source, schematicProject, status: "parsed",
        components: all.flatMap(page => page.components.map(stamp)), pins: all.flatMap(page => page.pins.map(stamp)),
        nets: all.flatMap(page => page.nets.map(stamp)), edges: all.flatMap(page => page.edges.map(stamp)),
        childSheets: all.flatMap(page => page.childSheets.map(sheet => ({ ...stamp(sheet), pins: sheet.pins.map(stamp) }))),
        diagnostics: all.flatMap(page => page.diagnostics.map(stamp)),
    };
    const digest = createHash("sha256").update(canonicalize(body)).digest("hex");
    const context = { ...body, digest };
    validateContract("HardwareContext", context);
    return context;
}

// Only the Workspace owner can designate an export for comparison. A .net
// file elsewhere in the tree never changes the schematic or its admission.
function pairedExport(authority: SchematicAuthority, context: HardwareContext, principal: HardwareSourcePrincipal) {
    const ref = context.schematicProject?.sourceManifestRef;
    requireMatch(ref && ref.id === context.source.sourceId);
    const snapshot = authority.workspace.resolve(ref);
    requireMatch(hardwareSourceVisible(snapshot.scope, principal));
    const member = snapshot.files.find(entry => entry.comparison === "kicad-netlist");
    if (!member) return;
    const sourceId = "netlist-" + createHash("sha256").update(canonicalize([ref, member.file, member.digest])).digest("hex");
    const source = { ...context.source, sourceId, contentDigest: member.digest, format: KICAD_NETLIST_CAPABILITY.format,
        parserVersion: KICAD_NETLIST_CAPABILITY.parserVersion };
    return { source, member };
}

export function compareProjectExport(authority: SchematicAuthority, context: HardwareContext, principal: HardwareSourcePrincipal) {
    requireMatch(projectIsCurrent(context, authority, principal));
    const pair = pairedExport(authority, context, principal);
    if (!pair) return;
    return authority.sources.withSourceLock(pair.source.sourceId, record => {
        requireMatch(record?.status === "active");
        const { status, registeredAt, ...source } = record;
        requireMatch(canonicalize(source) === canonicalize(pair.source));
        const netlist = buildHardwareContext({ source: record, revision: context.revision,
            content: pair.member.bytes, fileName: pair.member.file });
        return compareSchematicNetlistContexts(context, netlist);
    });
}

export function registerSchematicProject(authority: SchematicAuthority, principal: HardwareSourcePrincipal, ref: ImmutableReference) {
    const context = assemble(authority, principal, ref);
    const pair = pairedExport(authority, context, principal);
    if (pair) authority.sources.register(pair.source, new Date().toISOString());
    authority.sources.register(context.source, new Date().toISOString());
    requireMatch(projectIsCurrent(context, authority, principal));
    return context;
}

/** Reconstruct the admitted view under the source lock before reuse. A caller-supplied digest cannot attest links. */
export function projectIsCurrent(context: HardwareContext, authority: SchematicAuthority | undefined, principal: HardwareSourcePrincipal) {
    const ref = context.schematicProject?.sourceManifestRef;
    if (!authority || !ref || ref.id !== context.source.sourceId) return false;
    try {
        return authority.sources.withSourceLock(ref.id, record => {
            if (record?.status !== "active") return false;
            const { status, registeredAt, ...source } = record;
            return canonicalize(source) === canonicalize(context.source) &&
                canonicalize(assemble(authority, principal, ref)) === canonicalize(context);
        });
    } catch { return false; }
}
