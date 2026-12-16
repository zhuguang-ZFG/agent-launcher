// E17 Eagle XML import: bounded scan without DTD/entity expansion, network access or
// executable content. Missing fields stay explicitly unknown; duplicates are diagnostic errors.
import { createHash } from "node:crypto";
import type { BomDiagnostic, BomSourceMeta } from "./easyeda.ts";

export interface EagleComponent {
    readonly designator: string;
    readonly value: string;
    readonly footprint: string;
    readonly manufacturerPart: string;
    readonly quantity: number | null;
    readonly sourceFile: string;
    readonly line: number;
    readonly element: "part";
    readonly rawElementDigest: string;
}

export interface EagleConnect {
    readonly gate: string;
    readonly pin: string;
    readonly pad: string;
    readonly route: string;
    readonly line: number;
}

export interface EagleDeviceSet {
    readonly name: string;
    readonly connects: readonly EagleConnect[];
}

export interface EagleMetadata {
    readonly root: string;
    readonly version: string | null;
    readonly libraries: readonly string[];
    readonly deviceSets: readonly EagleDeviceSet[];
}

export interface EagleBomResult {
    readonly ok: boolean;
    readonly components: readonly EagleComponent[];
    readonly metadata: EagleMetadata;
    readonly diagnostics: readonly BomDiagnostic[];
    readonly warnings: readonly BomDiagnostic[];
    readonly errors: readonly BomDiagnostic[];
    readonly sourceDigest: string;
    readonly parserVersion: "eagle-bom-v1";
    readonly executedCommands: 0;
}

const MAX_EAGLE_BYTES = 2 * 1024 * 1024;

function sha256(value: string | Uint8Array): string {
    return createHash("sha256").update(value).digest("hex");
}

function lineStartsFor(text: string): number[] {
    const starts = [0];
    for (let i = 0; i < text.length; i++) if (text.charCodeAt(i) === 10) starts.push(i + 1);
    return starts;
}

function lineNumberAt(starts: readonly number[], index: number): number {
    let low = 0;
    let high = starts.length;
    while (low < high) {
        const mid = (low + high) >>> 1;
        if (starts[mid] <= index) low = mid + 1;
        else high = mid;
    }
    return low;
}

function decodeEntities(value: string): string {
    return value
        .replace(/&lt;/gu, "<")
        .replace(/&gt;/gu, ">")
        .replace(/&quot;/gu, '"')
        .replace(/&apos;/gu, "'")
        .replace(/&amp;/gu, "&");
}

function attributes(tag: string): Record<string, string> {
    const result: Record<string, string> = {};
    const pattern = /([A-Za-z_:][A-Za-z0-9_.:-]*)\s*=\s*(?:"([^"]*)"|'([^']*)')/gu;
    let match: RegExpExecArray | null;
    while ((match = pattern.exec(tag)) !== null) {
        result[match[1]] = decodeEntities(match[2] ?? match[3] ?? "");
    }
    return result;
}

function parseAttributesErrorFree(raw: string): { attrs: Record<string, string>; bad: boolean } {
    const attrs: Record<string, string> = {};
    const attrPattern = /([A-Za-z_:][A-Za-z0-9_.:-]*)\s*=\s*(?:"([^"]*)"|'([^']*)')/gu;
    let rest = raw;
    let match: RegExpExecArray | null;
    while ((match = attrPattern.exec(raw)) !== null) {
        attrs[match[1]] = decodeEntities(match[2] ?? match[3] ?? "");
        rest = rest.replace(match[0], "");
    }
    const leftover = rest.replace(/\/?\s*$/u, "").trim();
    return { attrs, bad: leftover.length > 0 };
}

function xmlStructureError(text: string): string | null {
    const stack: string[] = [];
    let index = 0;
    while (index < text.length) {
        const open = text.indexOf("<", index);
        if (open < 0) break;
        if (text.startsWith("<!--", open)) {
            const end = text.indexOf("-->", open + 4);
            if (end < 0) return "unterminated XML comment";
            index = end + 3;
            continue;
        }
        if (text.startsWith("<?", open)) {
            const end = text.indexOf("?>", open + 2);
            if (end < 0) return "unterminated processing instruction";
            index = end + 2;
            continue;
        }
        let quote = "";
        let close = -1;
        for (let i = open + 1; i < text.length; i++) {
            const ch = text[i];
            if (quote) {
                if (ch === quote) quote = "";
            } else if (ch === '"' || ch === "'") {
                quote = ch;
            } else if (ch === ">") {
                close = i;
                break;
            }
        }
        if (close < 0) return "unterminated XML tag";
        const raw = text.slice(open + 1, close).trim();
        if (raw.length === 0) return "empty XML tag";
        if (raw.startsWith("/")) {
            const name = raw.slice(1).trim();
            if (stack.length === 0 || stack.pop() !== name) return `mismatched closing tag </${name}>`;
        } else {
            const name = /^([A-Za-z_][A-Za-z0-9_.:-]*)/u.exec(raw)?.[1];
            if (!name) return "invalid XML tag name";
            if (!raw.endsWith("/")) stack.push(name);
        }
        index = close + 1;
    }
    return stack.length > 0 ? `unclosed tag <${stack[stack.length - 1]}>` : null;
}

function baseResult(ok: boolean, components: EagleComponent[], metadata: EagleMetadata, diagnostics: BomDiagnostic[], sourceDigest: string): EagleBomResult {
    const errors = diagnostics.filter((entry) => entry.severity === "error");
    const warnings = diagnostics.filter((entry) => entry.severity === "warning");
    return { ok: ok && errors.length === 0, components, metadata, diagnostics, warnings, errors, sourceDigest, parserVersion: "eagle-bom-v1", executedCommands: 0 };
}

export function parseEagleBom(text: string, sourceMeta: BomSourceMeta = {}): EagleBomResult {
    const file = sourceMeta.file ?? sourceMeta.sourceId ?? "eagle.xml";
    const diagnostics: BomDiagnostic[] = [];
    const sourceDigest = sha256(text);
    const emptyMetadata: EagleMetadata = { root: "", version: null, libraries: [], deviceSets: [] };
    if (Buffer.byteLength(text, "utf8") > MAX_EAGLE_BYTES) {
        diagnostics.push({ code: "EAGLE_TOO_LARGE", severity: "error", message: `Eagle XML exceeds ${MAX_EAGLE_BYTES} bytes` });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    const clean = text.replace(/^\uFEFF/u, "");
    if (clean.trim().length === 0) {
        diagnostics.push({ code: "EAGLE_EMPTY", severity: "error", message: "Eagle XML is empty" });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    if (/<!DOCTYPE/iu.test(clean) || /<!ENTITY/iu.test(clean)) {
        diagnostics.push({ code: "EAGLE_DTD_FORBIDDEN", severity: "error", message: "DOCTYPE and ENTITY declarations are rejected to prevent DTD/XXE expansion" });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    if (/<!\[CDATA\[/u.test(clean) || /<xi:include\b/iu.test(clean)) {
        diagnostics.push({ code: "EAGLE_UNSUPPORTED_XML_CONSTRUCT", severity: "error", message: "CDATA or XInclude constructs are outside the bounded Eagle XML parser" });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    const rootMatch = /^\s*<([A-Za-z_][A-Za-z0-9_.:-]*)\b([^>]*)>/u.exec(clean);
    if (!rootMatch) {
        diagnostics.push({ code: "EAGLE_MALFORMED_XML", severity: "error", message: "Eagle XML has no root element" });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    const rootName = rootMatch[1];
    const rootOpen = rootMatch[0];
    const selfClosingRoot = /\/\s*>$/u.test(rootOpen);
    if (!selfClosingRoot && !new RegExp(`</${rootName}\\s*>`, "u").test(clean)) {
        diagnostics.push({ code: "EAGLE_MALFORMED_XML", severity: "error", message: `Eagle XML root <${rootName}> is not closed` });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    const structureError = xmlStructureError(clean);
    if (structureError) {
        diagnostics.push({ code: "EAGLE_MALFORMED_XML", severity: "error", message: `Eagle XML is not well-formed: ${structureError}` });
        return baseResult(false, [], emptyMetadata, diagnostics, sourceDigest);
    }
    const rootAttrs = attributes(rootMatch[2] ?? "");
    const lineStarts = lineStartsFor(clean);

    const libraries: string[] = [];
    const libPattern = /<library\b([^>]*?)\/?>/gu;
    let libMatch: RegExpExecArray | null;
    while ((libMatch = libPattern.exec(clean)) !== null) {
        const attrs = attributes(libMatch[1]);
        if (attrs.name) libraries.push(attrs.name);
    }

    const deviceSets: EagleDeviceSet[] = [];
    const devicePattern = /<deviceset\b([^>]*?)>([\s\S]*?)<\/deviceset>/gu;
    let deviceMatch: RegExpExecArray | null;
    while ((deviceMatch = devicePattern.exec(clean)) !== null) {
        const attrs = attributes(deviceMatch[1]);
        if (!attrs.name) continue;
        const connects: EagleConnect[] = [];
        const bodyStart = deviceMatch.index + deviceMatch[0].indexOf(deviceMatch[2]);
        const connectPattern = /<connect\b([^>]*?)\/?>/gu;
        let connectMatch: RegExpExecArray | null;
        while ((connectMatch = connectPattern.exec(deviceMatch[2])) !== null) {
            const connect = attributes(connectMatch[1]);
            connects.push({
                gate: connect.gate ?? "unknown",
                pin: connect.pin ?? "unknown",
                pad: connect.pad ?? "unknown",
                route: connect.route ?? "any",
                line: lineNumberAt(lineStarts, bodyStart + connectMatch.index),
            });
        }
        const existingDeviceSet = deviceSets.find((deviceSet) => deviceSet.name === attrs.name);
        if (existingDeviceSet) {
            (existingDeviceSet.connects as EagleConnect[]).push(...connects);
        } else {
            deviceSets.push({ name: attrs.name, connects });
        }
    }

    const components: EagleComponent[] = [];
    const seen = new Map<string, number>();
    const partPattern = /<part\b([^>]*?)\/?>/gu;
    let partMatch: RegExpExecArray | null;
    while ((partMatch = partPattern.exec(clean)) !== null) {
        const parsed = parseAttributesErrorFree(partMatch[1]);
        const line = lineNumberAt(lineStarts, partMatch.index);
        if (parsed.bad) {
            diagnostics.push({ code: "EAGLE_MALFORMED_PART", severity: "error", message: "part element contains malformed attributes", row: line });
            continue;
        }
        const attrs = parsed.attrs;
        const designator = (attrs.name ?? "").trim();
        if (!designator) {
            diagnostics.push({ code: "EAGLE_PART_MISSING_NAME", severity: "error", message: "part element lacks a name attribute", row: line });
            continue;
        }
        const key = designator.toUpperCase();
        const firstLine = seen.get(key);
        if (firstLine !== undefined) {
            diagnostics.push({ code: "EAGLE_DUPLICATE_DESIGNATOR", severity: "error", message: `duplicate part name ${designator} (first at line ${firstLine})`, row: line });
            continue;
        }
        seen.set(key, line);
        const quantityRaw = attrs.quantity ?? attrs.qty;
        let quantity: number | null = null;
        if (quantityRaw !== undefined) {
            if (/^\d+$/u.test(quantityRaw.trim())) quantity = Number(quantityRaw.trim());
            else diagnostics.push({ code: "EAGLE_INVALID_QUANTITY", severity: "warning", message: `quantity is not a non-negative integer: ${quantityRaw}`, row: line });
        }
        for (const field of ["value", "package", "mpn"]) {
            if (!attrs[field]) diagnostics.push({ code: "EAGLE_FIELD_UNKNOWN", severity: "info", message: `${field} is missing for ${designator}; recorded as unknown`, row: line });
        }
        components.push({
            designator,
            value: attrs.value || "unknown",
            footprint: attrs.package || "unknown",
            manufacturerPart: attrs.mpn || attrs.manufacturerPart || "unknown",
            quantity,
            sourceFile: file,
            line,
            element: "part",
            rawElementDigest: sha256(partMatch[0]),
        });
    }
    if (components.length === 0) {
        diagnostics.push({ code: "EAGLE_NO_PARTS", severity: "warning", message: "Eagle XML contains no part elements" });
    }
    const metadata: EagleMetadata = {
        root: rootName,
        version: rootAttrs.version ?? null,
        libraries,
        deviceSets,
    };
    return baseResult(true, components, metadata, diagnostics, sourceDigest);
}
