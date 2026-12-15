// Bounded, offline reader for the KiCad 9 schematic S-expression subset used
// by E17. It derives only wire-level connectivity supported by this parser;
// ERC, simulation and electrical correctness remain separate evidence.

import { createHash } from "node:crypto";
import type { HardwarePinMapping } from "../../../../contracts/src/hardware-context.ts";
import { indexEmbeddedPins, type EmbeddedPin } from "../symbol-mapping.ts";

export type KicadSchematicStatus = "confirmed" | "partial" | "unknown";
export type KicadSchematicConnection = "connected" | "unconnected" | "no-connect" | "unknown";
export type KicadSchematicLabelScope = "sheet" | "global" | "hierarchical";

export interface KicadSchematicSourceRef {
    file: string;
    line: number;
    objectId: string;
    sheetPath?: string;
}

export interface KicadSchematicComponent {
    ref: string;
    value?: string;
    footprint?: string;
    unit: number;
    libId: string;
    uuid: string;
    status: KicadSchematicStatus;
    source: KicadSchematicSourceRef;
}

export interface KicadSchematicPin {
    ref: string;
    unit: number;
    number: string;
    name?: string;
    electricalType?: string;
    mapping?: HardwarePinMapping;
    connection: KicadSchematicConnection;
    status: KicadSchematicStatus;
    componentObjectId: string;
    source: KicadSchematicSourceRef;
}

export interface KicadSchematicSheetPort {
    uuid: string;
    name: string;
    electricalType: string;
    status: KicadSchematicStatus;
    source: KicadSchematicSourceRef;
}

export interface KicadSchematicChildSheet {
    uuid: string;
    name: string;
    file: string;
    status: KicadSchematicStatus;
    source: KicadSchematicSourceRef;
    pins: KicadSchematicSheetPort[];
}

export interface KicadSchematicNet {
    code: string;
    name?: string;
    scope: KicadSchematicLabelScope;
    status: KicadSchematicStatus;
    source: KicadSchematicSourceRef;
}

export interface KicadSchematicEdge {
    netCode: string;
    netName?: string;
    ref: string;
    unit: number;
    pin: string;
    pinObjectId: string;
    status: KicadSchematicStatus;
    source: KicadSchematicSourceRef;
}

export type KicadSchematicPinEdge = KicadSchematicEdge;

export interface KicadSchematicDiagnostic {
    code: string;
    message: string;
    line?: number;
    severity: "error" | "warning";
}

export interface KicadSchematicContext {
    ok: boolean;
    format: "kicad-schematic";
    parserVersion: string;
    version?: string;
    sheet: { uuid: string; path: string };
    components: KicadSchematicComponent[];
    pins: KicadSchematicPin[];
    childSheets: KicadSchematicChildSheet[];
    /** Local geometric evidence only. Project authority resolves the child instance. */
    portLinks?: Array<{ portUuid: string; netCode: string }>;
    nets: KicadSchematicNet[];
    edges: KicadSchematicEdge[];
    diagnostics: KicadSchematicDiagnostic[];
}

export interface KicadSchematicCapability {
    readonly format: "kicad-schematic";
    readonly parserVersion: string;
    readonly supportedVersions: readonly string[];
    readonly sections: readonly string[];
    readonly limits: Readonly<{ maxBytes: number; maxTokens: number; maxDepth: number }>;
    readonly pinTransforms: readonly string[];
}

export const KICAD_SCHEMATIC_CAPABILITY: KicadSchematicCapability = Object.freeze({
    format: "kicad-schematic",
    parserVersion: "kicad-schematic/2",
    supportedVersions: Object.freeze(["20250114"]),
    sections: Object.freeze([
        "lib_symbols", "symbol", "wire", "junction", "no_connect", "label", "global_label",
        "hierarchical_label", "sheet",
    ]),
    // Match the existing netlist parser's bounded-input envelope.
    limits: Object.freeze({ maxBytes: 1024 * 1024, maxTokens: 500_000, maxDepth: 128 }),
    // Unknown rotations/mirrors are retained as unknown pins, never guessed.
    pinTransforms: Object.freeze(["rotation=0", "unmirrored"]),
});

interface Expr {
    readonly kind: "atom" | "list";
    readonly atom?: string;
    readonly line: number;
    readonly children?: Expr[];
    readonly quoted?: boolean;
    readonly start?: number;
    readonly end?: number;
}

interface Token { text: string; line: number; quoted: boolean; offset?: number }
interface Point { x: number; y: number }
interface Segment { a: Point; b: Point; uuid: string; line: number }
interface LabelNode { name: string; scope: KicadSchematicLabelScope; point: Point; uuid: string; line: number }
interface ChildSheetNode {
    uuid: string;
    name: string;
    file: string;
    line: number;
    pins: Array<{ name: string; electricalType: string; uuid: string; line: number; point: Point }>;
}
interface PinWork {
    fact: KicadSchematicPin;
    point?: Point;
    noConnect: boolean;
}
interface Group {
    points: Point[];
    segmentUuids: string[];
    labels: LabelNode[];
    pins: PinWork[];
    ports: ChildSheetNode["pins"];
    key: string;
}

const SUPPORTED_TOP_LEVEL = new Set([
    "version", "generator", "uuid", "paper", "title_block", "lib_symbols", "wire", "junction", "no_connect",
    "label", "global_label", "hierarchical_label", "symbol", "sheet", "sheet_instances", "embedded_fonts",
    // These are graphical-only objects; they do not change electrical topology.
    "polyline", "rectangle", "circle", "arc", "text", "text_box", "image", "bitmap", "bezier",
]);
const EPSILON = 1e-6;

function addDiagnostic(
    diagnostics: KicadSchematicDiagnostic[],
    code: string,
    message: string,
    line?: number,
    severity: "error" | "warning" = "error",
): void {
    diagnostics.push({ code, message, ...(line === undefined ? {} : { line }), severity });
}

function tokenize(text: string, diagnostics: KicadSchematicDiagnostic[]): Token[] {
    const tokens: Token[] = [];
    let line = 1;
    for (let index = 0; index < text.length;) {
        if (tokens.length >= KICAD_SCHEMATIC_CAPABILITY.limits.maxTokens) {
            addDiagnostic(diagnostics, "input-too-many-tokens", "schematic exceeds the token limit", line);
            break;
        }
        const current = text[index];
        if (current === "\n") {
            line += 1;
            index += 1;
            continue;
        }
        if (current === " " || current === "\t" || current === "\r") {
            index += 1;
            continue;
        }
        if (current === ";") {
            while (index < text.length && text[index] !== "\n") index += 1;
            continue;
        }
        if (current === "(" || current === ")") {
            tokens.push({ text: current, line, quoted: false, offset: index });
            index += 1;
            continue;
        }
        if (current === "\"") {
            const stringLine = line;
            let value = "";
            let closed = false;
            index += 1;
            while (index < text.length) {
                const next = text[index];
                if (next === "\\" && index + 1 < text.length) {
                    const escaped = text[index + 1];
                    value += escaped === "n" ? "\n" : escaped === "r" ? "\r" : escaped === "t" ? "\t" : escaped;
                    index += 2;
                    continue;
                }
                if (next === "\"") {
                    closed = true;
                    index += 1;
                    break;
                }
                if (next === "\n") line += 1;
                value += next;
                index += 1;
            }
            if (!closed) addDiagnostic(diagnostics, "unbalanced-string", "quoted string is not closed", stringLine);
            tokens.push({ text: value, line: stringLine, quoted: true });
            continue;
        }
        const start = index;
        while (index < text.length && !/[\s()"\r\n]/u.test(text[index] ?? "")) index += 1;
        if (start === index) {
            addDiagnostic(diagnostics, "invalid-token", "schematic contains an invalid token", line);
            index += 1;
            continue;
        }
        tokens.push({ text: text.slice(start, index), line, quoted: false });
    }
    return tokens;
}

function parseTree(tokens: readonly Token[], diagnostics: KicadSchematicDiagnostic[]): Expr[] {
    const roots: Expr[] = [];
    const stack: Array<{ line: number; start: number; children: Expr[] }> = [];
    for (const token of tokens) {
        if (!token.quoted && token.text === "(") {
            if (stack.length >= KICAD_SCHEMATIC_CAPABILITY.limits.maxDepth) {
                addDiagnostic(diagnostics, "input-too-deep", "schematic exceeds the nesting limit", token.line);
                break;
            }
            stack.push({ line: token.line, start: token.offset!, children: [] });
        } else if (!token.quoted && token.text === ")") {
            const frame = stack.pop();
            if (!frame) {
                addDiagnostic(diagnostics, "unexpected-close", "unexpected ')'", token.line);
                continue;
            }
            const list: Expr = { kind: "list", line: frame.line, children: frame.children,
                start: frame.start, end: token.offset! + 1 };
            (stack.length > 0 ? stack[stack.length - 1]!.children : roots).push(list);
        } else {
            const atom: Expr = { kind: "atom", atom: token.text, line: token.line, quoted: token.quoted };
            (stack.length > 0 ? stack[stack.length - 1]!.children : roots).push(atom);
        }
    }
    for (const frame of stack) addDiagnostic(diagnostics, "unbalanced-open", "unclosed '('", frame.line);
    return roots;
}

function head(expr: Expr | undefined): string | undefined {
    if (expr?.kind !== "list" || !expr.children?.length) return undefined;
    const first = expr.children[0];
    return first?.kind === "atom" && !first.quoted ? first.atom : undefined;
}

function atoms(expr: Expr | undefined): string[] {
    if (expr?.kind !== "list" || !expr.children) return [];
    return expr.children.flatMap((child) => child.kind === "atom" && child.atom !== undefined ? [child.atom] : []);
}

function childrenNamed(expr: Expr | undefined, name: string): Expr[] {
    if (expr?.kind !== "list" || !expr.children) return [];
    return expr.children.filter((child) => head(child) === name);
}

function child(expr: Expr | undefined, name: string): Expr | undefined {
    return childrenNamed(expr, name)[0];
}

function childValue(expr: Expr | undefined, name: string): string | undefined {
    const match = child(expr, name);
    return match?.children?.[1]?.kind === "atom" ? match.children[1].atom : undefined;
}

function uuidOf(expr: Expr | undefined): string | undefined {
    return childValue(expr, "uuid");
}

function source(file: string, line: number, objectId: string, sheetPath: string): KicadSchematicSourceRef {
    return { file, line, objectId, sheetPath };
}

function numberAt(expr: Expr | undefined, index: number): number | undefined {
    if (expr?.kind !== "list" || !expr.children) return undefined;
    const value = expr.children[index];
    if (value?.kind !== "atom" || value.atom === undefined || value.quoted) return undefined;
    const parsed = Number(value.atom);
    return Number.isFinite(parsed) ? parsed : undefined;
}

function pointOfAt(expr: Expr | undefined): Point | undefined {
    const values = child(expr, "at");
    const x = numberAt(values, 1);
    const y = numberAt(values, 2);
    return x === undefined || y === undefined ? undefined : { x, y };
}

function pointFromXY(expr: Expr): Point | undefined {
    if (head(expr) !== "xy") return undefined;
    const x = numberAt(expr, 1);
    const y = numberAt(expr, 2);
    return x === undefined || y === undefined ? undefined : { x, y };
}

function pointKey(point: Point): string {
    const normalize = (value: number) => Math.abs(value) < EPSILON ? "0" : value.toFixed(6).replace(/0+$/u, "").replace(/\.$/u, "");
    return `${normalize(point.x)},${normalize(point.y)}`;
}

function near(a: number, b: number): boolean { return Math.abs(a - b) <= EPSILON; }

function equalPoint(a: Point, b: Point): boolean { return near(a.x, b.x) && near(a.y, b.y); }

function onSegment(point: Point, segment: Segment): boolean {
    const cross = (point.x - segment.a.x) * (segment.b.y - segment.a.y) -
        (point.y - segment.a.y) * (segment.b.x - segment.a.x);
    if (Math.abs(cross) > EPSILON) return false;
    return point.x >= Math.min(segment.a.x, segment.b.x) - EPSILON &&
        point.x <= Math.max(segment.a.x, segment.b.x) + EPSILON &&
        point.y >= Math.min(segment.a.y, segment.b.y) - EPSILON &&
        point.y <= Math.max(segment.a.y, segment.b.y) + EPSILON;
}

function intersection(a: Segment, b: Segment): Point | undefined {
    // KiCad wire geometry is normally orthogonal. Only that deterministic
    // subset is joined; non-orthogonal segments are diagnosed by the caller.
    const aVertical = near(a.a.x, a.b.x);
    const bVertical = near(b.a.x, b.b.x);
    if (aVertical === bVertical) return undefined;
    const vertical = aVertical ? a : b;
    const horizontal = aVertical ? b : a;
    const candidate = { x: vertical.a.x, y: horizontal.a.y };
    return onSegment(candidate, vertical) && onSegment(candidate, horizontal) ? candidate : undefined;
}

function stableCode(scope: KicadSchematicLabelScope, sheetUuid: string, name: string | undefined, anchor: string): string {
    const encoded = name === undefined ? undefined : encodeURIComponent(name);
    if (scope === "global" && encoded !== undefined) return `global:${encoded}`;
    if (scope === "hierarchical" && encoded !== undefined) return `hierarchical:${sheetUuid}:${encoded}`;
    return `sheet:${sheetUuid}:${encoded ?? `wire:${encodeURIComponent(anchor)}`}`;
}

function getProperty(instance: Expr, propertyName: string): string | undefined {
    const property = childrenNamed(instance, "property").find((entry) => atoms(entry)[1] === propertyName);
    return property?.children?.[2]?.kind === "atom" ? property.children[2].atom : undefined;
}

function uniqueField(expr: Expr, name: string): string | undefined {
    const fields = childrenNamed(expr, name);
    return fields.length === 1 && fields[0]?.children?.length === 2 ? fields[0].children[1]?.atom : undefined;
}

function matchesProjectInstance(symbol: Expr, expectedPath: string, ref: string, unit: number): boolean {
    const references = childrenNamed(symbol, "property").filter(property => property.children?.[1]?.atom === "Reference");
    if (references.length !== 1 || !uniqueField(symbol, "uuid") || !uniqueField(symbol, "lib_id") ||
        uniqueField(symbol, "unit") !== String(unit) || childrenNamed(symbol, "at").length > 1) return false;
    const instances = childrenNamed(symbol, "instances");
    if (!instances.length) return true;
    if (instances.length !== 1) return false;
    // A shared symbol may carry annotations for other projects. Only one
    // annotation may describe this exact root and sheet instance path.
    const paths = childrenNamed(instances[0], "project").flatMap(project => childrenNamed(project, "path"))
        .filter(path => path.children?.[1]?.atom === expectedPath);
    const [path] = paths;
    return paths.length === 1 && atoms(path).length === 2 && uniqueField(path, "reference") === ref &&
        uniqueField(path, "unit") === String(unit);
}

function parsePinDefinitions(libSymbol: Expr, libId: string, libraryDigest: string) {
    const definitions: EmbeddedPin[] = [];
    const baseName = libId.slice(libId.lastIndexOf(":") + 1);
    if (child(libSymbol, "extends") || child(libSymbol, "pin")) return null;
    for (const subSymbol of childrenNamed(libSymbol, "symbol")) {
        const pins = childrenNamed(subSymbol, "pin");
        if (!pins.length) continue;
        const match = /^(.+)_(0|[1-9]\d*)_([01])$/u.exec(atoms(subSymbol)[1] ?? "");
        if (!match || match[1] !== baseName || Number(match[2]) > 2147483647) return null;
        for (const pin of pins) {
            const electricalType = pin.children?.[1];
            const number = childValue(pin, "number");
            const name = childValue(pin, "name");
            const point = pointOfAt(pin);
            if (!electricalType?.atom || electricalType.quoted || !number || !point ||
                childrenNamed(pin, "number").length !== 1 || childrenNamed(pin, "at").length !== 1 ||
                childrenNamed(pin, "name").length > 1) return null;
            definitions.push({
                unit: Number(match[2]), number, ...(name ? { name } : {}),
                electricalType: electricalType.atom, point, line: pin.line,
                hidden: atoms(pin).includes("hide") || child(pin, "hide") !== undefined ||
                    child(child(pin, "name"), "hide") !== undefined || child(child(pin, "number"), "hide") !== undefined,
            });
        }
    }
    return indexEmbeddedPins(definitions, libraryDigest);
}

function parseSymbolPosition(instance: Expr): { point?: Point; angle?: number; mirrored: boolean } {
    const at = child(instance, "at");
    const point = pointOfAt(instance);
    const angle = numberAt(at, 3);
    const mirror = child(instance, "mirror");
    // KiCad serializes mirror state separately. Any mirror form remains unknown
    // until its coordinate transform has a fixture backed by KiCad output.
    return { point, angle, mirrored: mirror !== undefined };
}

function makeFailure(
    diagnostics: KicadSchematicDiagnostic[],
    sheetUuid = "",
    sheetPath = "/",
    version?: string,
): KicadSchematicContext {
    return {
        ok: false,
        format: "kicad-schematic",
        parserVersion: KICAD_SCHEMATIC_CAPABILITY.parserVersion,
        ...(version === undefined ? {} : { version }),
        sheet: { uuid: sheetUuid, path: sheetPath },
        components: [], pins: [], nets: [], edges: [], diagnostics,
        childSheets: [],
    };
}

/**
 * Parse one KiCad schematic sheet. Multi-sheet project aggregation is a
 * separate source-manifest operation; this function never merges files.
 * Unsupported rotations, mirrors, bus constructs, missing library definitions
 * and malformed input remain diagnostics/unknown facts.
 */
export function schematicDependencies(text: string): string[] {
    const diagnostics: KicadSchematicDiagnostic[] = [];
    if (Buffer.byteLength(text) > KICAD_SCHEMATIC_CAPABILITY.limits.maxBytes) throw new Error("oversized schematic");
    const roots = parseTree(tokenize(text, diagnostics), diagnostics);
    if (diagnostics.length || roots.length !== 1 || head(roots[0]) !== "kicad_sch") throw new Error("invalid schematic");
    return childrenNamed(roots[0], "sheet").map(sheet => {
        const files = childrenNamed(sheet, "property").map(atoms).filter(parts => parts[1]?.toLowerCase() === "sheetfile");
        const file = files[0]?.[2];
        if (files.length !== 1 || !file || !file.endsWith(".kicad_sch")) throw new Error("invalid sheet file");
        return file;
    });
}

export function parseKicadSchematic(text: string, file = "<memory>", sheetPath = "/", rootUuid?: string): KicadSchematicContext {
    const diagnostics: KicadSchematicDiagnostic[] = [];
    const failed = (sheetUuid = "", version?: string) => makeFailure(diagnostics, sheetUuid, sheetPath, version);
    if (Buffer.byteLength(text, "utf8") > KICAD_SCHEMATIC_CAPABILITY.limits.maxBytes) {
        addDiagnostic(diagnostics, "input-too-large", "schematic exceeds the byte limit");
        return failed();
    }
    const roots = parseTree(tokenize(text, diagnostics), diagnostics);
    if (diagnostics.some((entry) => entry.severity === "error")) return failed();
    if (roots.length !== 1 || head(roots[0]) !== "kicad_sch") {
        addDiagnostic(diagnostics, "invalid-root", "expected one (kicad_sch ...) root", roots[0]?.line);
        return failed();
    }
    const root = roots[0]!;
    const version = childValue(root, "version");
    const sheetUuid = childValue(root, "uuid") ?? "";
    if (version === undefined) {
        addDiagnostic(diagnostics, "missing-version", "schematic has no format version", root.line);
        return failed(sheetUuid);
    }
    if (childrenNamed(root, "version").length !== 1 || child(root, "version")?.children?.length !== 2 ||
        !KICAD_SCHEMATIC_CAPABILITY.supportedVersions.includes(version)) {
        addDiagnostic(diagnostics, "unsupported-version", `schematic version ${version} is not registered`, root.line);
        return failed(sheetUuid, version);
    }
    if (!sheetUuid) {
        addDiagnostic(diagnostics, "missing-sheet-uuid", "schematic root has no UUID", root.line);
        return failed("", version);
    }
    if (rootUuid !== undefined && (!rootUuid || uniqueField(root, "uuid") !== sheetUuid ||
        (sheetPath === "/" && sheetUuid !== rootUuid))) {
        addDiagnostic(diagnostics, "invalid-project-sheet", "sheet UUID is ambiguous or inconsistent with the project root", root.line);
        return failed(sheetUuid, version);
    }
    const instancePath = rootUuid === undefined ? undefined : "/" + rootUuid + (sheetPath === "/" ? "" : sheetPath);

    for (const entry of root.children ?? []) {
        const entryHead = head(entry);
        if (entryHead && !SUPPORTED_TOP_LEVEL.has(entryHead)) {
            addDiagnostic(diagnostics, "unknown-schematic-object", `unsupported schematic object ${entryHead}`, entry.line, "warning");
        }
    }

    const libSymbols = new Map<string, ReturnType<typeof parsePinDefinitions>>();
    const libraries = childrenNamed(root, "lib_symbols");
    const libRoot = libraries.length === 1 ? libraries[0] : undefined;
    if (libraries.length > 1) addDiagnostic(diagnostics, "duplicate-library", "multiple embedded libraries", root.line, "warning");
    const libraryDigest = libRoot ? createHash("sha256").update(text.slice(libRoot.start, libRoot.end)).digest("hex") : "";
    for (const libSymbol of childrenNamed(libRoot, "symbol")) {
        const libId = atoms(libSymbol)[1];
        if (!libId) continue;
        if (libSymbols.has(libId)) {
            addDiagnostic(diagnostics, "duplicate-library-symbol", "duplicate embedded library symbol " + libId, libSymbol.line, "warning");
            libSymbols.set(libId, null);
            continue;
        }
        libSymbols.set(libId, parsePinDefinitions(libSymbol, libId, libraryDigest));
    }

    const wires: Segment[] = [];
    const junctions: Array<{ point: Point; uuid: string; line: number }> = [];
    const noConnects: Array<{ point: Point; uuid: string; line: number }> = [];
    const labels: LabelNode[] = [];
    const childSheetNodes: ChildSheetNode[] = [];
    const components: KicadSchematicComponent[] = [];
    const pinWorks: PinWork[] = [];
    const componentIds = new Set<string>();
    const childSheetIds = new Set<string>();
    const childSheetPinIds = new Set<string>();
    const refUnitPairs = new Set<string>();
    const wireIds = new Set<string>();

    for (const wire of childrenNamed(root, "wire")) {
        const points = childrenNamed(child(wire, "pts"), "xy").map(pointFromXY);
        const uuid = uuidOf(wire);
        if (!uuid || points.length < 2 || points.some((point) => point === undefined)) {
            addDiagnostic(diagnostics, "invalid-wire", "wire needs a UUID and at least two valid points", wire.line);
            continue;
        }
        if (wireIds.has(uuid)) {
            addDiagnostic(diagnostics, "duplicate-wire-uuid", `duplicate wire UUID ${uuid}`, wire.line);
            continue;
        }
        wireIds.add(uuid);
        for (let index = 1; index < points.length; index += 1) {
            const a = points[index - 1];
            const b = points[index];
            if (!a || !b) continue;
            if (!near(a.x, b.x) && !near(a.y, b.y)) {
                addDiagnostic(diagnostics, "unsupported-wire-angle", "non-orthogonal wire remains unresolved", wire.line, "warning");
                continue;
            }
            wires.push({ a, b, uuid, line: wire.line });
        }
    }
    for (const junction of childrenNamed(root, "junction")) {
        const point = pointOfAt(junction);
        const uuid = uuidOf(junction);
        if (!point || !uuid) addDiagnostic(diagnostics, "invalid-junction", "junction needs a UUID and coordinate", junction.line);
        else junctions.push({ point, uuid, line: junction.line });
    }
    for (const noConnect of childrenNamed(root, "no_connect")) {
        const point = pointOfAt(noConnect);
        const uuid = uuidOf(noConnect);
        if (!point || !uuid) addDiagnostic(diagnostics, "invalid-no-connect", "no-connect marker needs a UUID and coordinate", noConnect.line);
        else noConnects.push({ point, uuid, line: noConnect.line });
    }
    const labelSpecs: Array<[string, KicadSchematicLabelScope]> = [
        ["label", "sheet"], ["global_label", "global"], ["hierarchical_label", "hierarchical"],
    ];
    for (const [kind, scope] of labelSpecs) {
        for (const label of childrenNamed(root, kind)) {
            const name = label.children?.[1]?.kind === "atom" ? label.children[1].atom : undefined;
            const point = pointOfAt(label);
            const uuid = uuidOf(label);
            if (!name || !point || !uuid) {
                addDiagnostic(diagnostics, "invalid-label", `${kind} needs a name, UUID and coordinate`, label.line);
                continue;
            }
            labels.push({ name, scope, point, uuid, line: label.line });
        }
    }
    for (const sheet of childrenNamed(root, "sheet")) {
        const uuid = uuidOf(sheet);
        const name = getProperty(sheet, "Sheetname");
        const childFile = getProperty(sheet, "Sheetfile");
        if (!uuid || !name || !childFile) {
            addDiagnostic(diagnostics, "invalid-child-sheet", "child sheet needs UUID, Sheetname and Sheetfile", sheet.line);
            continue;
        }
        if (childSheetIds.has(uuid)) {
            addDiagnostic(diagnostics, "duplicate-child-sheet-uuid", "duplicate child sheet UUID " + uuid, sheet.line);
            continue;
        }
        childSheetIds.add(uuid);
        const childPins: ChildSheetNode["pins"] = [];
        for (const pin of childrenNamed(sheet, "pin")) {
            const name = pin.children?.[1]?.kind === "atom" ? pin.children[1].atom : undefined;
            const electricalType = pin.children?.[2]?.kind === "atom" ? pin.children[2].atom : undefined;
            const point = pointOfAt(pin);
            const uuid = uuidOf(pin);
            if (!name || !electricalType || !point || !uuid) {
                addDiagnostic(diagnostics, "invalid-sheet-pin", "sheet pin needs a name, electrical type, UUID and coordinate", pin.line);
                continue;
            }
            if (childSheetPinIds.has(uuid)) {
                addDiagnostic(diagnostics, "duplicate-sheet-pin-uuid", "duplicate sheet pin UUID " + uuid, pin.line);
                continue;
            }
            childSheetPinIds.add(uuid);
            childPins.push({ name, electricalType, uuid, line: pin.line, point });
        }
        childSheetNodes.push({ uuid, name, file: childFile, line: sheet.line, pins: childPins });
    }
    if (childSheetNodes.length > 0) {
        addDiagnostic(diagnostics, "hierarchy-not-aggregated",
            "child sheet references are recorded but are not resolved without the frozen project source manifest",
            undefined, "warning");
    }

    for (const instance of childrenNamed(root, "symbol")) {
        const libId = childValue(instance, "lib_id");
        const uuid = uuidOf(instance);
        const ref = getProperty(instance, "Reference");
        const value = getProperty(instance, "Value");
        const footprint = getProperty(instance, "Footprint");
        const unitText = childValue(instance, "unit");
        const unit = unitText === undefined ? undefined : Number(unitText);
        const position = parseSymbolPosition(instance);
        if (!libId || !uuid || !ref || !Number.isSafeInteger(unit) || (unit ?? 0) < 1) {
            addDiagnostic(diagnostics, "invalid-symbol-instance", "symbol instance needs lib_id, UUID, reference and unit", instance.line);
            continue;
        }
        if (instancePath !== undefined && !matchesProjectInstance(instance, instancePath, ref, unit!)) {
            addDiagnostic(diagnostics, "invalid-project-instance", "symbol identity does not match a unique project instance", instance.line);
            return failed(sheetUuid, version);
        }
        const duplicateIdentity = componentIds.has(uuid);
        const refUnit = `${ref}\0${unit}`;
        const duplicateRefUnit = refUnitPairs.has(refUnit);
        if (duplicateIdentity) addDiagnostic(diagnostics, "duplicate-symbol-uuid", `duplicate symbol UUID ${uuid}`, instance.line);
        if (duplicateRefUnit) addDiagnostic(diagnostics, "duplicate-ref-unit", `duplicate component ${ref} unit ${unit}`, instance.line, "warning");
        componentIds.add(uuid);
        refUnitPairs.add(refUnit);
        const library = libSymbols.get(libId);
        if (!library) addDiagnostic(diagnostics, library === null ? "unsupported-library-symbol" : "missing-library-symbol",
            "embedded symbol unavailable or ambiguous", instance.line, "warning");
        const transformSupported = position.angle === 0 && !position.mirrored && position.point !== undefined;
        if (!transformSupported && library) {
            addDiagnostic(diagnostics, "unsupported-symbol-transform", "pin transform is not supported", instance.line, "warning");
        }
        const instancePins = childrenNamed(instance, "pin");
        const supported = childrenNamed(instance, "lib_id").length === 1 && childrenNamed(instance, "unit").length === 1 &&
            !child(instance, "convert") && !child(instance, "lib_name") && unitText === String(unit);
        const componentStatus: KicadSchematicStatus = !library ? "unknown" :
            duplicateIdentity || duplicateRefUnit || !transformSupported || !supported ? "partial" : "confirmed";
        const componentObjectId = `symbol:${uuid}`;
        const component: KicadSchematicComponent = {
            ref,
            ...(value === undefined ? {} : { value }),
            ...(footprint === undefined ? {} : { footprint }),
            unit: unit!, libId, uuid, status: componentStatus,
            source: source(file, instance.line, componentObjectId, sheetPath),
        };
        components.push(component);
        let mappedCount = 0;
        const instanceNumbers = new Set<string>();
        for (const instancePin of instancePins) {
            const number = instancePin.children?.[1]?.atom;
            if (!number || instanceNumbers.has(number)) {
                addDiagnostic(diagnostics, "invalid-instance-pin", "missing or duplicate instance pin number", instancePin.line);
                continue;
            }
            instanceNumbers.add(number);
            const resolved = supported && !child(instancePin, "alternate") ? library?.resolve(unit!, number) : undefined;
            const definition = resolved?.pin;
            const pinUuid = uuidOf(instancePin);
            const pinObjectId = pinUuid ? "pin:" + pinUuid : "pin:" + uuid + ":" + unit + ":" + encodeURIComponent(number);
            if (!definition) {
                if (library) {
                    component.status = "partial";
                    addDiagnostic(diagnostics, resolved?.reason ?? "unsupported-pin-mapping",
                        "cannot establish a unique visible library pin", instancePin.line, "warning");
                }
            } else mappedCount++;
            const point = definition && transformSupported && position.point ? {
                x: position.point.x + definition.point.x, y: position.point.y - definition.point.y,
            } : undefined;
            const status = !definition ? "unknown" : point ? "confirmed" : "partial";
            const fact: KicadSchematicPin = {
                ref, unit: unit!, number,
                ...(resolved?.mapping ? { mapping: resolved.mapping } : {}),
                ...(definition?.name === undefined ? {} : { name: definition.name }),
                ...(definition === undefined ? {} : { electricalType: definition.electricalType }),
                connection: point ? "unconnected" : "unknown",
                status,
                componentObjectId,
                source: source(file, instancePin.line, pinObjectId, sheetPath),
            };
            pinWorks.push({ fact, ...(point === undefined ? {} : { point }), noConnect: false });
        }
        if (library && (!instancePins.length || mappedCount < library.count(unit!))) {
            component.status = "partial";
            if (!instancePins.length || instancePins.length < library.count(unit!)) {
                addDiagnostic(diagnostics, "missing-instance-pin", "instance lacks expected library pins", instance.line, "warning");
            }
        }
    }

    // Build coordinate-connected components. Endpoints, pin/label locations,
    // T-junctions and explicit junction markers split wires; a plain interior
    // crossing without a junction does not.
    const candidatePoints = new Map<string, Point>();
    const addPoint = (point: Point) => candidatePoints.set(pointKey(point), point);
    for (const segment of wires) { addPoint(segment.a); addPoint(segment.b); }
    for (const junction of junctions) addPoint(junction.point);
    for (const label of labels) addPoint(label.point);
    for (const pin of pinWorks) if (pin.point) addPoint(pin.point);
    const ports = childSheetNodes.flatMap(sheet => sheet.pins);
    for (const port of ports) addPoint(port.point);
    const ambiguousCrossings = new Set<string>();
    for (let left = 0; left < wires.length; left += 1) {
        for (let right = left + 1; right < wires.length; right += 1) {
            const a = wires[left]!;
            const b = wires[right]!;
            const cross = intersection(a, b);
            if (!cross) continue;
            const endpoint = [a.a, a.b, b.a, b.b].some((point) => equalPoint(point, cross));
            const explicitJunction = junctions.some((junction) => equalPoint(junction.point, cross));
            if (endpoint || explicitJunction) addPoint(cross);
            else {
                // Keep both wire runs electrically separate. A label or pin
                // placed at this coordinate cannot disambiguate which run it
                // belongs to without an explicit junction marker.
                ambiguousCrossings.add(pointKey(cross));
                addDiagnostic(diagnostics, "unmarked-interior-crossing",
                    "crossing wires without an endpoint or junction remain ambiguous", a.line, "warning");
            }
        }
    }

    const ambiguousBySegment = new Map<string, Set<string>>();
    const aliasJoins: Array<[string, string]> = [];
    for (const crossingKey of ambiguousCrossings) {
        const crossing = candidatePoints.get(crossingKey);
        if (!crossing) continue;
        const incident = wires.filter((segment) => onSegment(crossing, segment));
        for (const segment of incident) {
            const keys = ambiguousBySegment.get(segment.uuid) ?? new Set<string>();
            keys.add(crossingKey);
            ambiguousBySegment.set(segment.uuid, keys);
        }
        // A third endpoint that continues collinearly with one crossing run
        // belongs to that run, without bridging to the perpendicular run.
        for (let left = 0; left < incident.length; left += 1) {
            for (let right = left + 1; right < incident.length; right += 1) {
                const a = incident[left]!;
                const b = incident[right]!;
                const sameAxis = near(a.a.x, a.b.x) === near(b.a.x, b.b.x);
                const hasEndpoint = [a.a, a.b, b.a, b.b].some((point) => equalPoint(point, crossing));
                if (sameAxis && hasEndpoint) aliasJoins.push([`${a.uuid}\0${crossingKey}`, `${b.uuid}\0${crossingKey}`]);
            }
        }
    }
    const nodeKey = (segment: Segment, point: Point) => {
        const key = pointKey(point);
        return ambiguousBySegment.get(segment.uuid)?.has(key) ? `${segment.uuid}\0${key}` : key;
    };
    const pointKeys = [
        ...candidatePoints.keys(),
        ...[...ambiguousBySegment.entries()].flatMap(([uuid, keys]) => [...keys].map((key) => `${uuid}\0${key}`)),
    ];
    const parent = new Map(pointKeys.map((key) => [key, key]));
    const find = (key: string): string => {
        const current = parent.get(key);
        if (current === undefined) return key;
        if (current === key) return key;
        const rootKey = find(current);
        parent.set(key, rootKey);
        return rootKey;
    };
    const unionKeys = (aKey: string, bKey: string) => {
        if (!parent.has(aKey) || !parent.has(bKey)) return;
        const aRoot = find(aKey);
        const bRoot = find(bKey);
        if (aRoot !== bRoot) parent.set(aRoot < bRoot ? bRoot : aRoot, aRoot < bRoot ? aRoot : bRoot);
    };
    const union = (a: Point, b: Point, segment?: Segment) =>
        unionKeys(segment ? nodeKey(segment, a) : pointKey(a), segment ? nodeKey(segment, b) : pointKey(b));

    for (const segment of wires) {
        const points = [...candidatePoints.values()].filter((point) => onSegment(point, segment));
        const ordered = points.sort((a, b) => near(segment.a.x, segment.b.x)
            ? (segment.a.y <= segment.b.y ? a.y - b.y : b.y - a.y)
            : (segment.a.x <= segment.b.x ? a.x - b.x : b.x - a.x));
        for (let index = 1; index < ordered.length; index += 1) {
            union(ordered[index - 1]!, ordered[index]!, segment);
        }
    }
    for (const [a, b] of aliasJoins) unionKeys(a, b);
    // Labels with the same spelling join only within their declared scope and
    // this sheet. Cross-sheet matching is intentionally left to a project layer.
    const labelsByScope = new Map<string, LabelNode[]>();
    for (const label of labels) {
        const key = `${label.scope}\0${label.name}`;
        const matching = labelsByScope.get(key) ?? [];
        matching.push(label);
        labelsByScope.set(key, matching);
    }
    for (const group of labelsByScope.values()) {
        for (let index = 1; index < group.length; index += 1) union(group[0]!.point, group[index]!.point);
    }
    const groupsByRoot = new Map<string, Group>();
    for (const [key, point] of candidatePoints) {
        const rootKey = find(key);
        let group = groupsByRoot.get(rootKey);
        if (!group) {
            group = { points: [], segmentUuids: [], labels: [], pins: [], ports: [], key: rootKey };
            groupsByRoot.set(rootKey, group);
        }
        group.points.push(point);
    }
    for (const segment of wires) {
        const group = groupsByRoot.get(find(nodeKey(segment, segment.a)));
        if (group && !group.segmentUuids.includes(segment.uuid)) group.segmentUuids.push(segment.uuid);
    }
    for (const label of labels) groupsByRoot.get(find(pointKey(label.point)))?.labels.push(label);
    for (const port of ports) {
        const key = pointKey(port.point);
        if (ambiguousCrossings.has(key) || noConnects.some(marker => equalPoint(marker.point, port.point))) continue;
        groupsByRoot.get(find(key))?.ports.push(port);
    }
    for (const pin of pinWorks) {
        if (pin.point && !ambiguousCrossings.has(pointKey(pin.point))) {
            groupsByRoot.get(find(pointKey(pin.point)))?.pins.push(pin);
        }
    }
    for (const pin of pinWorks) {
        if (!pin.point || !noConnects.some((marker) => equalPoint(marker.point, pin.point!))) continue;
        pin.noConnect = true;
        const group = groupsByRoot.get(find(pointKey(pin.point)));
        if (group && (group.segmentUuids.length > 0 || group.labels.length > 0 || group.pins.length > 1)) {
            addDiagnostic(diagnostics, "no-connect-conflict",
                `no-connect marker overlaps a connected pin or net at ${pointKey(pin.point)}`, pin.fact.source.line);
        }
    }

    const nets: KicadSchematicNet[] = [];
    const edges: KicadSchematicEdge[] = [];
    const portLinks: NonNullable<KicadSchematicContext["portLinks"]> = [];
    const groupHasElectricalObject = (group: Group) => group.segmentUuids.length > 0 || group.labels.length > 0 ||
        group.pins.length > 1 || (group.ports.length > 0 && group.pins.length > 0);
    for (const group of [...groupsByRoot.values()].sort((a, b) => a.key.localeCompare(b.key))) {
        if (!groupHasElectricalObject(group)) continue;
        const scopes = new Set(group.labels.map((label) => label.scope));
        const labelNames = [...new Set([
            ...group.labels.map((label) => label.name),
        ])].sort();
        if (labelNames.length > 1) {
            addDiagnostic(diagnostics, "conflicting-net-labels", `connected objects have conflicting labels: ${labelNames.join(", ")}`,
                group.labels[0]?.line, "warning");
        }
        if (scopes.size > 1) {
            addDiagnostic(diagnostics, "ambiguous-label-scope", "a connected net contains labels from different scopes",
                group.labels[0]?.line, "warning");
        }
        const labelName = labelNames.length === 1 ? labelNames[0] : undefined;
        const scope: KicadSchematicLabelScope = scopes.has("global") ? "global" :
            scopes.has("hierarchical") ? "hierarchical" : "sheet";
        const anchor = [...group.segmentUuids].sort()[0] ?? group.labels[0]?.uuid ?? group.key;
        const code = stableCode(scope, sheetUuid, labelName, anchor);
        const line = group.labels[0]?.line ??
            wires.find((wire) => group.segmentUuids.includes(wire.uuid))?.line ?? group.ports[0]?.line ?? 1;
        const sourceObjectId = `net:${encodeURIComponent(code)}`;
        const hierarchyPortName = childSheetNodes.some((sheet) => sheet.pins.some((pin) => labelNames.includes(pin.name)));
        const net: KicadSchematicNet = {
            code,
            ...(labelName === undefined ? {} : { name: labelName }),
            scope,
            status: labelNames.length > 1 || scopes.size > 1 || hierarchyPortName || group.ports.length ? "partial" : "confirmed",
            source: source(file, line, sourceObjectId, sheetPath),
        };
        nets.push(net);
        if (labelNames.length <= 1 && scopes.size <= 1) {
            for (const port of group.ports) portLinks.push({ portUuid: port.uuid, netCode: code });
        }
        for (const pin of group.pins) {
            pin.fact.connection = "connected";
            edges.push({
                netCode: code,
                ...(labelName === undefined ? {} : { netName: labelName }),
                ref: pin.fact.ref,
                unit: pin.fact.unit,
                pin: pin.fact.number,
                pinObjectId: pin.fact.source.objectId,
                status: pin.fact.status === "confirmed" ? net.status : pin.fact.status,
                source: source(file, pin.fact.source.line, `edge:${encodeURIComponent(pin.fact.source.objectId)}`, sheetPath),
            });
        }
    }

    for (const pin of pinWorks) {
        if (pin.noConnect) {
            pin.fact.connection = "no-connect";
            pin.fact.status = pin.fact.status === "unknown" ? "unknown" : "confirmed";
        } else if (pin.point && ambiguousCrossings.has(pointKey(pin.point))) {
            pin.fact.connection = "unknown";
            if (pin.fact.status === "confirmed") pin.fact.status = "partial";
        } else if (pin.point && !edges.some((edge) => edge.pinObjectId === pin.fact.source.objectId)) {
            pin.fact.connection = "unconnected";
        }
    }

    // Objects with no mapped pin location remain visible as unknown, and are
    // never attached by reference or by matching a label string.
    const failedBySyntax = diagnostics.some((entry) => entry.severity === "error");
    if (failedBySyntax) return failed(sheetUuid, version);

    // The parser may retain facts from supported portions of a file, but an
    // unsupported topology construct can change connectivity elsewhere.
    // In that case the facts remain useful only as partial observations.
    const topologyIncomplete = diagnostics.some((entry) =>
        entry.code === "unknown-schematic-object" || entry.code === "unsupported-wire-angle" ||
        entry.code === "unmarked-interior-crossing");
    if (topologyIncomplete) {
        for (const net of nets) if (net.status === "confirmed") net.status = "partial";
        for (const edge of edges) if (edge.status === "confirmed") edge.status = "partial";
        for (const pin of pinWorks) if (pin.fact.status === "confirmed") pin.fact.status = "partial";
    }
    return {
        ok: true,
        format: "kicad-schematic",
        parserVersion: KICAD_SCHEMATIC_CAPABILITY.parserVersion,
        version,
        sheet: { uuid: sheetUuid, path: sheetPath },
        components,
        pins: pinWorks.map((pin) => pin.fact),
        portLinks,
        childSheets: childSheetNodes.map((sheet) => ({
            uuid: sheet.uuid, name: sheet.name, file: sheet.file, status: "partial",
            source: source(file, sheet.line, "sheet:" + sheet.uuid, sheetPath),
            pins: sheet.pins.map((pin) => ({
                uuid: pin.uuid, name: pin.name, electricalType: pin.electricalType, status: "partial",
                source: source(file, pin.line, "sheet-pin:" + pin.uuid, sheetPath),
            })),
        })),
        nets,
        edges,
        diagnostics,
    };
}
