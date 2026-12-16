import { createHash } from "node:crypto";

export const PARSER_VERSION = "1";

export type DiagnosticSeverity = "error" | "warning" | "info";
export type DiagnosticCode =
    | "MalformedInput"
    | "OversizedInput"
    | "UnsafeXml"
    | "MissingRequiredField"
    | "UnknownReference"
    | "CycleDetected"
    | "UnpinnedVersion"
    | "DependencyUnknown"
    | "DependencyUnavailable"
    | "UnsupportedFormat";

export interface ParseDiagnostic {
    code: DiagnosticCode;
    severity: DiagnosticSeverity;
    message: string;
    path?: string;
}

export interface ParseBase {
    ok: boolean;
    sourceDigest: string;
    parserVersion: string;
    diagnostics: ParseDiagnostic[];
    executedCommands: 0;
}

export const DEFAULT_MAX_BYTES = 1024 * 1024; // 1 MiB

export function sourceDigest(input: string): string {
    return createHash("sha256").update(input, "utf8").digest("hex");
}

export function byteLength(input: string): number {
    return Buffer.byteLength(input, "utf8");
}

export function checkSize(input: string, label: string, maxBytes = DEFAULT_MAX_BYTES): ParseDiagnostic | null {
    const n = byteLength(input);
    if (n > maxBytes) {
        return {
            code: "OversizedInput",
            severity: "error",
            message: `${label} is ${n} bytes; maximum is ${maxBytes} bytes.`,
        };
    }
    return null;
}

export function diag(
    code: DiagnosticCode,
    severity: DiagnosticSeverity,
    message: string,
    path?: string,
): ParseDiagnostic {
    return path ? { code, severity, message, path } : { code, severity, message };
}

export function hasErrors(diagnostics: ParseDiagnostic[]): boolean {
    return diagnostics.some((d) => d.severity === "error");
}

export function fail<T extends object>(
    input: string,
    diagnostics: ParseDiagnostic[],
    extra: T,
): ParseBase & T {
    return {
        ok: false,
        sourceDigest: sourceDigest(input),
        parserVersion: PARSER_VERSION,
        diagnostics,
        executedCommands: 0,
        ...extra,
    };
}

export function ok<T extends object>(
    input: string,
    diagnostics: ParseDiagnostic[],
    extra: T,
): ParseBase & T {
    return {
        ok: !hasErrors(diagnostics),
        sourceDigest: sourceDigest(input),
        parserVersion: PARSER_VERSION,
        diagnostics,
        executedCommands: 0,
        ...extra,
    };
}

// XML safety: reject DOCTYPE, ENTITY, and overly exotic constructs that can expand.
// Also reject malformed XML-ish input by requiring a single root-like structure.
const DOCTYPE_RE = /<!DOCTYPE\b/iu;
const ENTITY_RE = /<!ENTITY\b/iu;
const PI_DTD_RE = /<!(?:ELEMENT|ATTLIST|NOTATION)\b/iu;

export function checkXmlSafety(input: string, label: string): ParseDiagnostic | null {
    if (DOCTYPE_RE.test(input)) {
        return diag("UnsafeXml", "error", `${label} contains a DOCTYPE declaration, which is rejected.`);
    }
    if (ENTITY_RE.test(input)) {
        return diag("UnsafeXml", "error", `${label} contains an ENTITY declaration, which is rejected.`);
    }
    if (PI_DTD_RE.test(input)) {
        return diag("UnsafeXml", "error", `${label} contains a DTD construct, which is rejected.`);
    }
    return null;
}

export function isRecord(value: unknown): value is Record<string, unknown> {
    return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function asString(value: unknown): string | undefined {
    return typeof value === "string" ? value : undefined;
}

export function asNonEmptyString(value: unknown): string | undefined {
    return typeof value === "string" && value.trim().length > 0 ? value : undefined;
}

export function asArray(value: unknown): unknown[] | undefined {
    return Array.isArray(value) ? value : undefined;
}

/** Minimal XML tag/attribute extraction for deterministic parsing without external deps.
 *  Not a full XML parser; validates basic well-formedness signals and rejects obvious malformation.
 */
export interface XmlElement {
    name: string;
    attrs: Record<string, string>;
    children: XmlElement[];
    text: string;
}

export interface XmlParseResult {
    root: XmlElement | null;
    error: string | null;
}

export function parseXmlMinimal(input: string): XmlParseResult {
    // Very small parser: handles elements, attributes, self-closing, text, comments, CDATA, XML decl.
    // Rejects on obvious malformation.
    let i = 0;
    const len = input.length;
    const skipWs = () => { while (i < len && /\s/u.test(input[i]!)) i++; };
    const readName = (): string | null => {
        const start = i;
        if (i >= len || !/[A-Za-z_:]/u.test(input[i]!)) return null;
        i++;
        while (i < len && /[A-Za-z0-9_.:\-]/u.test(input[i]!)) i++;
        return input.slice(start, i);
    };
    const decodeEntities = (s: string): string =>
        s
            .replace(/&lt;/g, "<")
            .replace(/&gt;/g, ">")
            .replace(/&quot;/g, '"')
            .replace(/&apos;/g, "'")
            .replace(/&amp;/g, "&");

    const parseAttrValue = (): string | null => {
        const q = input[i];
        if (q !== '"' && q !== "'") return null;
        i++;
        const start = i;
        while (i < len && input[i] !== q) {
            if (input[i] === "<") return null;
            i++;
        }
        if (i >= len) return null;
        const value = input.slice(start, i);
        i++; // closing quote
        // Reject unresolved numeric/ named entity refs that look suspicious? Keep standard ones.
        if (/&(?!(?:lt|gt|quot|apos|amp|#\d+|#x[0-9A-Fa-f]+);)/u.test(value)) return null;
        return decodeEntities(value);
    };

    const parseElement = (): XmlElement | null | "error" => {
        if (input[i] !== "<") return "error";
        i++; // <
        const name = readName();
        if (!name) return "error";
        const attrs: Record<string, string> = {};
        while (true) {
            skipWs();
            if (i >= len) return "error";
            if (input.startsWith("/>", i)) {
                i += 2;
                return { name, attrs, children: [], text: "" };
            }
            if (input[i] === ">") {
                i++;
                break;
            }
            const attrName = readName();
            if (!attrName) return "error";
            skipWs();
            if (input[i] !== "=") return "error";
            i++;
            skipWs();
            const value = parseAttrValue();
            if (value === null) return "error";
            // last wins is not ideal; treat duplicates as malformed
            if (Object.prototype.hasOwnProperty.call(attrs, attrName)) return "error";
            attrs[attrName] = value;
        }
        const children: XmlElement[] = [];
        let text = "";
        while (i < len) {
            if (input.startsWith("</", i)) {
                i += 2;
                const closeName = readName();
                if (closeName !== name) return "error";
                skipWs();
                if (input[i] !== ">") return "error";
                i++;
                return { name, attrs, children, text: decodeEntities(text) };
            }
            if (input.startsWith("<!--", i)) {
                const end = input.indexOf("-->", i + 4);
                if (end < 0) return "error";
                i = end + 3;
                continue;
            }
            if (input.startsWith("<![CDATA[", i)) {
                const end = input.indexOf("]]>", i + 9);
                if (end < 0) return "error";
                text += input.slice(i + 9, end);
                i = end + 3;
                continue;
            }
            if (input.startsWith("<?", i)) {
                const end = input.indexOf("?>", i + 2);
                if (end < 0) return "error";
                i = end + 2;
                continue;
            }
            if (input[i] === "<") {
                // nested element or stray
                if (input.startsWith("<!", i)) return "error"; // DTD/ENTITY etc, should be caught earlier
                const child = parseElement();
                if (child === "error" || child === null) return "error";
                children.push(child);
                continue;
            }
            if (input[i] === "&") {
                // keep entity as raw for decode later; but validate basic form
                const semi = input.indexOf(";", i + 1);
                if (semi < 0) return "error";
                const ent = input.slice(i, semi + 1);
                if (!/^&(?:lt|gt|quot|apos|amp|#\d+|#x[0-9A-Fa-f]+);$/u.test(ent)) return "error";
                text += ent;
                i = semi + 1;
                continue;
            }
            if (input[i] === ">") return "error"; // stray
            text += input[i];
            i++;
        }
        return "error"; // unclosed
    };

    skipWs();
    // XML declaration / BOM-like whitespace already skipped as ws
    if (input.charCodeAt(0) === 0xfeff) i = 1;
    skipWs();
    // skip xml decl / processing instructions / comments before root
    while (i < len) {
        skipWs();
        if (input.startsWith("<?", i)) {
            const end = input.indexOf("?>", i + 2);
            if (end < 0) return { root: null, error: "Malformed XML declaration." };
            i = end + 2;
            continue;
        }
        if (input.startsWith("<!--", i)) {
            const end = input.indexOf("-->", i + 4);
            if (end < 0) return { root: null, error: "Unterminated XML comment." };
            i = end + 3;
            continue;
        }
        if (input.startsWith("<!", i)) {
            return { root: null, error: "Unexpected DTD/DOCTYPE construct." };
        }
        break;
    }
    skipWs();
    if (i >= len || input[i] !== "<") return { root: null, error: "Missing root XML element." };
    const root = parseElement();
    if (root === "error" || root === null) return { root: null, error: "Malformed XML." };
    skipWs();
    // allow trailing comments/PI
    while (i < len) {
        skipWs();
        if (i >= len) break;
        if (input.startsWith("<!--", i)) {
            const end = input.indexOf("-->", i + 4);
            if (end < 0) return { root: null, error: "Unterminated trailing comment." };
            i = end + 3;
            continue;
        }
        if (input.startsWith("<?", i)) {
            const end = input.indexOf("?>", i + 2);
            if (end < 0) return { root: null, error: "Unterminated trailing processing instruction." };
            i = end + 2;
            continue;
        }
        if (/\s/u.test(input[i]!)) { i++; continue; }
        return { root: null, error: "Unexpected trailing content after root element." };
    }
    return { root, error: null };
}

export function getChildren(el: XmlElement, name: string): XmlElement[] {
    return el.children.filter((c) => c.name === name);
}

export function getChild(el: XmlElement, name: string): XmlElement | undefined {
    return el.children.find((c) => c.name === name);
}

export function getDescendants(el: XmlElement, name: string): XmlElement[] {
    const out: XmlElement[] = [];
    const walk = (n: XmlElement) => {
        for (const c of n.children) {
            if (c.name === name) out.push(c);
            walk(c);
        }
    };
    walk(el);
    return out;
}

export function textOf(el: XmlElement | undefined): string {
    if (!el) return "";
    if (el.children.length === 0) return el.text.trim();
    // mixed content: concat text nodes (we only stored direct text) + child texts? keep simple
    const parts: string[] = [];
    if (el.text.trim()) parts.push(el.text.trim());
    for (const c of el.children) {
        const t = textOf(c);
        if (t) parts.push(t);
    }
    return parts.join(" ").trim();
}

export function directText(el: XmlElement): string {
    return el.text.trim();
}
