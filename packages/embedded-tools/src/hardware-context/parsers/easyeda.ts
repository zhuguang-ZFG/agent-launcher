// E17 EasyEDA BOM import: bounded CSV/JSON-style table parsing with exact row digests,
// source row/column references and explicit duplicate/malformed diagnostics. No guessing.
import { createHash } from "node:crypto";

export interface BomSourceMeta {
    readonly file?: string;
    readonly sourceId?: string;
}

export interface BomDiagnostic {
    readonly code: string;
    readonly severity: "info" | "warning" | "error";
    readonly message: string;
    readonly row?: number;
}

export interface EasyEdaComponent {
    readonly designator: string;
    readonly value: string;
    readonly footprint: string;
    readonly manufacturerPart: string;
    readonly quantity: number | null;
    readonly sourceFile: string;
    readonly row: number;
    readonly columns: Readonly<Record<string, number>>;
    readonly rawRowDigest: string;
}

export interface EasyEdaBomResult {
    readonly ok: boolean;
    readonly components: readonly EasyEdaComponent[];
    readonly diagnostics: readonly BomDiagnostic[];
    readonly warnings: readonly BomDiagnostic[];
    readonly errors: readonly BomDiagnostic[];
    readonly sourceDigest: string;
    readonly parserVersion: "easyeda-bom-v1";
    readonly executedCommands: 0;
}

const MAX_EASYEDA_BYTES = 1024 * 1024;

type Field = "designator" | "value" | "footprint" | "manufacturerPart" | "quantity";
const HEADER_ALIASES: Record<string, Field> = {
    designator: "designator", designators: "designator", ref: "designator", refs: "designator",
    reference: "designator", references: "designator", "位号": "designator",
    value: "value", comment: "value", "值": "value", "参数": "value",
    footprint: "footprint", package: "footprint", "封装": "footprint",
    manufacturerpart: "manufacturerPart", mpn: "manufacturerPart", manufacturer_part: "manufacturerPart",
    partnumber: "manufacturerPart", part_number: "manufacturerPart", "型号": "manufacturerPart",
    quantity: "quantity", qty: "quantity", count: "quantity", "数量": "quantity",
};

function normalizeHeader(value: string): string {
    return value.trim().toLowerCase().replace(/[\s_\-./()（）]+/gu, "");
}

function sha256(value: string | Uint8Array): string {
    return createHash("sha256").update(value).digest("hex");
}

interface ParsedCsvRow {
    readonly cells: string[];
    readonly raw: string;
    readonly row: number;
}

function parseCsvRows(text: string): ParsedCsvRow[] {
    const rows: ParsedCsvRow[] = [];
    let cells: string[] = [];
    let cell = "";
    let inQuotes = false;
    let rowStart = 0;
    let line = 1;
    let rowLine = 1;
    const pushRow = (end: number) => {
        cells.push(cell);
        const raw = text.slice(rowStart, end).replace(/\r$/u, "");
        if (cells.some((value) => value.trim().length > 0)) rows.push({ cells, raw, row: rowLine });
        cells = [];
        cell = "";
    };
    for (let i = 0; i < text.length; i++) {
        const ch = text[i];
        if (inQuotes) {
            if (ch === '"') {
                if (text[i + 1] === '"') { cell += '"'; i++; }
                else inQuotes = false;
            } else {
                if (ch === "\n") line++;
                cell += ch;
            }
            continue;
        }
        if (ch === '"' && cell.length === 0) { inQuotes = true; continue; }
        if (ch === "," || ch === ";") { cells.push(cell); cell = ""; continue; }
        if (ch === "\r" || ch === "\n") {
            pushRow(i);
            if (ch === "\r" && text[i + 1] === "\n") i++;
            rowStart = i + 1;
            rowLine = ++line;
            cell = "";
            continue;
        }
        cell += ch;
    }
    if (cell.length > 0 || cells.length > 0) {
        pushRow(text.length);
    }
    return rows;
}

function parseJsonRows(text: string): { rows: Record<string, unknown>[]; diagnostics: BomDiagnostic[] } {
    try {
        const parsed: unknown = JSON.parse(text);
        if (Array.isArray(parsed)) return { rows: parsed.filter((item): item is Record<string, unknown> => item !== null && typeof item === "object" && !Array.isArray(item)), diagnostics: [] };
        if (parsed && typeof parsed === "object") {
            const object = parsed as Record<string, unknown>;
            for (const key of ["components", "rows", "data", "bom"]) {
                if (Array.isArray(object[key])) {
                    return { rows: (object[key] as unknown[]).filter((item): item is Record<string, unknown> => item !== null && typeof item === "object" && !Array.isArray(item)), diagnostics: [] };
                }
            }
        }
        return { rows: [], diagnostics: [{ code: "BOM_JSON_SHAPE", severity: "error", message: "EasyEDA JSON BOM must be an array or object with components/rows/data array" }] };
    } catch {
        return { rows: [], diagnostics: [{ code: "BOM_JSON_INVALID", severity: "error", message: "EasyEDA JSON BOM is malformed" }] };
    }
}

function valueText(value: unknown): string {
    if (value === null || value === undefined) return "";
    if (typeof value === "string") return value.trim();
    if (typeof value === "number" || typeof value === "boolean") return String(value);
    return "";
}

function parseQuantity(raw: string): number | null {
    if (!/^\d+$/u.test(raw.trim())) return null;
    const parsed = Number(raw.trim());
    return Number.isSafeInteger(parsed) && parsed >= 0 ? parsed : null;
}

export function parseEasyEdaBom(text: string, sourceMeta: BomSourceMeta = {}): EasyEdaBomResult {
    const file = sourceMeta.file ?? sourceMeta.sourceId ?? "easyeda-bom";
    const diagnostics: BomDiagnostic[] = [];
    const sourceDigest = sha256(text);
    const bytes = Buffer.byteLength(text, "utf8");
    if (bytes > MAX_EASYEDA_BYTES) {
        diagnostics.push({ code: "BOM_TOO_LARGE", severity: "error", message: `EasyEDA BOM exceeds ${MAX_EASYEDA_BYTES} bytes` });
        return { ok: false, components: [], diagnostics, warnings: [], errors: diagnostics, sourceDigest, parserVersion: "easyeda-bom-v1", executedCommands: 0 };
    }
    if (text.trim().length === 0) {
        diagnostics.push({ code: "BOM_EMPTY", severity: "error", message: "EasyEDA BOM is empty" });
        return { ok: false, components: [], diagnostics, warnings: [], errors: diagnostics, sourceDigest, parserVersion: "easyeda-bom-v1", executedCommands: 0 };
    }
    const clean = text.replace(/^\uFEFF/u, "");
    let table: { row: number; rawDigest: string; values: Partial<Record<Field, string>>; columns: Record<string, number> }[] = [];
    if (clean.trimStart().startsWith("[") || clean.trimStart().startsWith("{")) {
        const parsed = parseJsonRows(clean);
        diagnostics.push(...parsed.diagnostics);
        if (parsed.diagnostics.some((entry) => entry.severity === "error")) {
            return { ok: false, components: [], diagnostics, warnings: [], errors: diagnostics, sourceDigest, parserVersion: "easyeda-bom-v1", executedCommands: 0 };
        }
        parsed.rows.forEach((row, index) => {
            const values: Partial<Record<Field, string>> = {};
            for (const [key, value] of Object.entries(row)) {
                const field = HEADER_ALIASES[normalizeHeader(key)];
                if (field) values[field] = valueText(value);
            }
            table.push({ row: index + 1, rawDigest: sha256(JSON.stringify(row)), values, columns: {} });
        });
    } else {
        const csv = parseCsvRows(clean);
        if (csv.length < 2) {
            diagnostics.push({ code: "BOM_NO_ROWS", severity: "error", message: "EasyEDA CSV BOM requires a header and at least one component row" });
            return { ok: false, components: [], diagnostics, warnings: [], errors: diagnostics, sourceDigest, parserVersion: "easyeda-bom-v1", executedCommands: 0 };
        }
        const header = csv[0];
        const fields: (Field | null)[] = [];
        const columns: Record<string, number> = {};
        let designatorColumn = -1;
        header.cells.forEach((name, index) => {
            const field = HEADER_ALIASES[normalizeHeader(name)] ?? null;
            fields.push(field);
            if (field) {
                columns[field] = index + 1;
                if (field === "designator") designatorColumn = index;
            }
        });
        if (designatorColumn < 0) {
            diagnostics.push({ code: "BOM_MISSING_DESIGNATOR_COLUMN", severity: "error", message: "EasyEDA BOM header lacks a designator column", row: header.row });
            return { ok: false, components: [], diagnostics, warnings: [], errors: diagnostics, sourceDigest, parserVersion: "easyeda-bom-v1", executedCommands: 0 };
        }
        table = csv.slice(1).map((row) => {
            const values: Partial<Record<Field, string>> = {};
            fields.forEach((field, index) => {
                if (field) values[field] = (row.cells[index] ?? "").trim();
            });
            return { row: row.row, rawDigest: sha256(row.raw), values, columns };
        });
    }

    const components: EasyEdaComponent[] = [];
    const seen = new Map<string, number>();
    for (const entry of table) {
        const designator = (entry.values.designator ?? "").trim();
        if (!designator) {
            diagnostics.push({ code: "BOM_ROW_MISSING_DESIGNATOR", severity: "warning", message: "component row has no designator and was skipped", row: entry.row });
            continue;
        }
        const key = designator.toUpperCase();
        const firstRow = seen.get(key);
        if (firstRow !== undefined) {
            diagnostics.push({ code: "BOM_DUPLICATE_DESIGNATOR", severity: "error", message: `duplicate designator ${designator} (first at row ${firstRow})`, row: entry.row });
            continue;
        }
        seen.set(key, entry.row);
        const quantityRaw = entry.values.quantity ?? "";
        const quantity = quantityRaw.length === 0 ? null : parseQuantity(quantityRaw);
        if (quantityRaw.length > 0 && quantity === null) {
            diagnostics.push({ code: "BOM_INVALID_QUANTITY", severity: "warning", message: `quantity is not a non-negative integer: ${quantityRaw}`, row: entry.row });
        }
        for (const field of ["value", "footprint", "manufacturerPart"] as const) {
            if (!entry.values[field]) {
                diagnostics.push({ code: "BOM_FIELD_UNKNOWN", severity: "info", message: `${field} is missing for ${designator}; recorded as unknown`, row: entry.row });
            }
        }
        components.push({
            designator,
            value: entry.values.value || "unknown",
            footprint: entry.values.footprint || "unknown",
            manufacturerPart: entry.values.manufacturerPart || "unknown",
            quantity,
            sourceFile: file,
            row: entry.row,
            columns: entry.columns,
            rawRowDigest: entry.rawDigest,
        });
    }
    if (components.length === 0) {
        diagnostics.push({ code: "BOM_NO_COMPONENTS", severity: "error", message: "EasyEDA BOM produced no components" });
    }
    const errors = diagnostics.filter((entry) => entry.severity === "error");
    const warnings = diagnostics.filter((entry) => entry.severity === "warning");
    const ordered = components.slice().sort((left, right) => left.row - right.row);
    return {
        ok: errors.length === 0,
        components: ordered,
        diagnostics,
        warnings,
        errors,
        sourceDigest,
        parserVersion: "easyeda-bom-v1",
        executedCommands: 0,
    };
}
