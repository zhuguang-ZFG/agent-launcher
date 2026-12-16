// Minimal KiCad netlist (S-expression) reader for the E17 thin slice.
// It only understands export/components/nets and never claims full KiCad
// format support, ERC, simulation or hardware verification.

export interface KicadSourceRef {
    file: string;
    line: number;
    objectId: string;
    sheetPath?: string;
}

export type KicadStatus = "confirmed" | "partial" | "unknown";

export interface KicadComponent {
    ref: string;
    value?: string;
    footprint?: string;
    status: KicadStatus;
    source: KicadSourceRef;
}

export interface KicadNet {
    code: string;
    name?: string;
    status: KicadStatus;
    source: KicadSourceRef;
}

export interface KicadPinEdge {
    netCode: string;
    netName?: string;
    ref: string;
    pin: string;
    status: KicadStatus;
    source: KicadSourceRef;
}

export interface KicadDiagnostic {
    code: string;
    message: string;
    line?: number;
    severity: "error" | "warning";
}

export interface KicadContext {
    ok: boolean;
    components: KicadComponent[];
    nets: KicadNet[];
    edges: KicadPinEdge[];
    diagnostics: KicadDiagnostic[];
}

interface SExpr {
    readonly kind: "atom" | "list";
    readonly atom?: string;
    readonly line: number;
    readonly children?: SExpr[];
    readonly quoted?: boolean;
}

const COMPONENT_FIELDS = new Set(["ref", "value", "footprint", "libsource", "sheetpath", "tstamps", "property", "fields"]);
const NET_FIELDS = new Set(["code", "name", "node"]);

/** Declared parser capability; anything outside this remains unsupported. */
export interface KicadCapability {
    readonly format: "kicad-netlist";
    readonly parserVersion: string;
    readonly supportedVersions: readonly string[];
    readonly sections: readonly string[];
    readonly limits: Readonly<{ maxBytes: number; maxTokens: number; maxDepth: number }>;
}

export const KICAD_NETLIST_CAPABILITY: KicadCapability = Object.freeze({
    format: "kicad-netlist",
    parserVersion: "kicad-netlist/1",
    supportedVersions: Object.freeze(["D", "E"]),
    sections: Object.freeze(["components", "nets"]),
    limits: Object.freeze({ maxBytes: 4 * 1024 * 1024, maxTokens: 500_000, maxDepth: 128 }),
});

/** Content-based detection; the caller must still parse before trusting any field. */
export function detectKicadNetlist(text: string): boolean {
    if (Buffer.byteLength(text, "utf8") > KICAD_NETLIST_CAPABILITY.limits.maxBytes) return false;
    return /^\s*\(\s*export\b/u.test(text) && /\(\s*nets\b/u.test(text);
}

function diag(diagnostics: KicadDiagnostic[], code: string, message: string, line: number | undefined,
    severity: "error" | "warning" = "error"): void {
    diagnostics.push({ code, message, ...(line === undefined ? {} : { line }), severity });
}

function tokenize(text: string, diagnostics: KicadDiagnostic[]): Array<{ text: string; line: number; quoted: boolean }> {
    const tokens: Array<{ text: string; line: number; quoted: boolean }> = [];
    let line = 1;
    for (let index = 0; index < text.length;) {
        if (tokens.length >= KICAD_NETLIST_CAPABILITY.limits.maxTokens) {
            diag(diagnostics, "input-too-many-tokens", "netlist exceeds the token limit", line);
            break;
        }
        const char = text[index];
        if (char === "\n") {
            line += 1;
            index += 1;
            continue;
        }
        if (char === " " || char === "\t" || char === "\r") {
            index += 1;
            continue;
        }
        if (char === ";") {
            while (index < text.length && text[index] !== "\n") index += 1;
            continue;
        }
        if (char === "(" || char === ")") {
            tokens.push({ text: char, line, quoted: false });
            index += 1;
            continue;
        }
        if (char === "\"") {
            const startLine = line;
            let value = "";
            index += 1;
            let closed = false;
            while (index < text.length) {
                const next = text[index];
                if (next === "\\" && index + 1 < text.length) {
                    value += text[index + 1];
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
            if (!closed) diag(diagnostics, "unbalanced-string", "quoted string is not closed", startLine);
            tokens.push({ text: value, line: startLine, quoted: true });
            continue;
        }
        const start = index;
        while (index < text.length && !/[\s()"\r\n]/u.test(text[index])) index += 1;
        tokens.push({ text: text.slice(start, index), line, quoted: false });
    }
    return tokens;
}

function buildTree(tokens: Array<{ text: string; line: number; quoted: boolean }>, diagnostics: KicadDiagnostic[]): SExpr[] {
    const root: SExpr[] = [];
    const stack: Array<{ line: number; children: SExpr[] }> = [];
    for (const token of tokens) {
        if (token.text === "(") {
            if (stack.length >= KICAD_NETLIST_CAPABILITY.limits.maxDepth) {
                diag(diagnostics, "input-too-deep", "netlist exceeds the nesting limit", token.line);
                return root;
            }
            stack.push({ line: token.line, children: [] });
            continue;
        }
        if (token.text === ")") {
            const frame = stack.pop();
            if (!frame) {
                diag(diagnostics, "unexpected-close", "unexpected ')'", token.line);
                continue;
            }
            const list: SExpr = { kind: "list", line: frame.line, children: frame.children };
            (stack.length > 0 ? stack[stack.length - 1].children : root).push(list);
            continue;
        }
        const atom: SExpr = { kind: "atom", atom: token.text, line: token.line, quoted: token.quoted };
        (stack.length > 0 ? stack[stack.length - 1].children : root).push(atom);
    }
    for (const frame of stack) diag(diagnostics, "unbalanced-open", "unclosed '('", frame.line);
    return root;
}

function head(expr: SExpr): string | undefined {
    if (expr.kind !== "list" || !expr.children || expr.children.length === 0) return undefined;
    const first = expr.children[0];
    return first.kind === "atom" && first.atom !== undefined && !first.quoted ? first.atom : undefined;
}

function childrenNamed(expr: SExpr, name: string): SExpr[] {
    if (expr.kind !== "list" || !expr.children) return [];
    return expr.children.filter((child) => head(child) === name);
}

function field(expr: SExpr, name: string): string | undefined {
    const match = childrenNamed(expr, name)[0];
    if (!match?.children || match.children.length < 2) return undefined;
    const value = match.children[1];
    return value.kind === "atom" ? value.atom : undefined;
}

function source(file: string, line: number, objectId: string): KicadSourceRef {
    return { file, line, objectId };
}

/**
 * Parses a fixed KiCad netlist subset. Malformed input returns ok=false with
 * diagnostics; unknown fields mark the containing fact partial rather than
 * guessing a value. The parser is pure and does not read files or network.
 */
export function parseKicadNetlist(text: string, file = "<memory>"): KicadContext {
    const diagnostics: KicadDiagnostic[] = [];
    const context: KicadContext = { ok: false, components: [], nets: [], edges: [], diagnostics };
    if (Buffer.byteLength(text, "utf8") > KICAD_NETLIST_CAPABILITY.limits.maxBytes) {
        diag(diagnostics, "input-too-large", "netlist exceeds the byte limit", undefined);
        return context;
    }
    const tokens = tokenize(text, diagnostics);
    const roots = buildTree(tokens, diagnostics);
    if (diagnostics.some((entry) => entry.code === "input-too-deep" || entry.code === "input-too-many-tokens")) {
        return context;
    }
    if (roots.length !== 1 || head(roots[0]) !== "export") {
        diag(diagnostics, "invalid-root", "expected one (export ...) root", roots[0]?.line);
        return context;
    }
    const exportList = roots[0];
    const version = field(exportList, "version");
    if (version === undefined) {
        diag(diagnostics, "missing-version", "netlist export has no version", exportList.line);
        return context;
    }
    if (!KICAD_NETLIST_CAPABILITY.supportedVersions.includes(version)) {
        diag(diagnostics, "unsupported-version", `netlist version ${version} is not registered`, exportList.line);
        return context;
    }
    const componentsList = childrenNamed(exportList, "components")[0];
    const netsList = childrenNamed(exportList, "nets")[0];
    if (!componentsList || !netsList) {
        diag(diagnostics, "missing-section", "netlist requires components and nets sections", exportList.line);
        return context;
    }

    const refs = new Set<string>();
    for (const comp of childrenNamed(componentsList, "comp")) {
        const ref = field(comp, "ref");
        if (!ref) {
            diag(diagnostics, "missing-ref", "component has no ref", comp.line);
            continue;
        }
        const unknown = (comp.children ?? []).filter((child) => {
            const name = head(child);
            return name !== undefined && !COMPONENT_FIELDS.has(name) && !(version === "E" && name === "units");
        });
        for (const entry of unknown) {
            diag(diagnostics, "unknown-field", `unknown component field ${head(entry) ?? "?"}`, entry.line, "warning");
        }
        const value = field(comp, "value");
        const footprint = field(comp, "footprint");
        const duplicate = refs.has(ref);
        if (duplicate) diag(diagnostics, "duplicate-ref", `duplicate component ref ${ref}`, comp.line);
        refs.add(ref);
        const status: KicadStatus = duplicate || unknown.length > 0 ? "partial" : value && footprint ? "confirmed" : "partial";
        if (!value) diag(diagnostics, "missing-value", `component ${ref} has no value`, comp.line, "warning");
        if (!footprint) diag(diagnostics, "missing-footprint", `component ${ref} has no footprint`, comp.line, "warning");
        context.components.push({
            ref,
            ...(value === undefined ? {} : { value }),
            ...(footprint === undefined ? {} : { footprint }),
            status,
            source: source(file, comp.line, `component:${encodeURIComponent(ref)}`),
        });
    }

    const edgeKeys = new Set<string>();
    const netsByCode = new Map<string, KicadNet>();
    for (const net of childrenNamed(netsList, "net")) {
        const code = field(net, "code");
        if (!code) {
            diag(diagnostics, "missing-net-code", "net has no code", net.line);
            continue;
        }
        const name = field(net, "name");
        const unknown = (net.children ?? []).filter((child) => {
            const childHead = head(child);
            return childHead !== undefined && !NET_FIELDS.has(childHead) && !(version === "E" && childHead === "class");
        });
        for (const entry of unknown) {
            diag(diagnostics, "unknown-field", `unknown net field ${head(entry) ?? "?"}`, entry.line, "warning");
        }
        if (!name) diag(diagnostics, "missing-net-name", `net ${code} has no name`, net.line, "warning");
        let netStatus: KicadStatus = unknown.length === 0 && name !== undefined ? "confirmed" : "partial";
        const netSource = source(file, net.line, `net:${encodeURIComponent(code)}`);
        const nodes = childrenNamed(net, "node");
        const placeholder = version === "E" && nodes.length === 1 && name?.startsWith("unconnected-(");
        if (placeholder) {
            diag(diagnostics, "unconnected-placeholder", "single pin on a possible KiCad unconnected placeholder", net.line, "warning");
            netStatus = "partial";
        }
        if (nodes.length === 0) {
            diag(diagnostics, "empty-net", `net ${code} has no nodes`, net.line, "warning");
            netStatus = "partial";
        }
        for (const node of nodes) {
            const ref = field(node, "ref");
            const pin = field(node, "pin");
            if (!ref || !pin) {
                diag(diagnostics, "invalid-node", `net ${code} node needs ref and pin`, node.line);
                netStatus = "partial";
                continue;
            }
            const key = `${code}\0${ref}\0${pin}`;
            if (edgeKeys.has(key)) {
                diag(diagnostics, "duplicate-edge", `duplicate node ${ref}.${pin} on net ${code}`, node.line);
                netStatus = "partial";
                continue;
            }
            const declared = refs.has(ref);
            if (!declared) {
                diag(diagnostics, "unknown-component", `net ${code} references undeclared component ${ref}`, node.line, "warning");
                netStatus = "partial";
            }
            edgeKeys.add(key);
            context.edges.push({
                netCode: code,
                ...(name === undefined ? {} : { netName: name }),
                ref,
                pin,
                status: declared && !placeholder ? "confirmed" : "partial",
                source: source(file, node.line, `edge:${encodeURIComponent(code)}:${encodeURIComponent(ref)}:${encodeURIComponent(pin)}`),
            });
        }
        const netEntry: KicadNet = {
            code,
            ...(name === undefined ? {} : { name }),
            status: netStatus,
            source: netSource,
        };
        const duplicateNet = netsByCode.get(code);
        if (duplicateNet) {
            diag(diagnostics, "duplicate-net-code", `duplicate net code ${code}`, net.line);
            duplicateNet.status = "partial";
            netEntry.status = "partial";
        } else {
            netsByCode.set(code, netEntry);
        }
        context.nets.push(netEntry);
    }
    context.ok = !diagnostics.some((entry) => entry.severity === "error");
    return context;
}
