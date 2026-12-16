// E17 bounded import boundary: text BOM formats are parsed in-process; PDF/image
// and other binary containers require an explicit external adapter and are never guessed.
import { createHash } from "node:crypto";

export type ImportBoundaryStatus = "supported" | "unsupported" | "needs-external-adapter";

export interface ImportBoundaryDiagnostic {
    readonly code: string;
    readonly severity: "info" | "warning" | "error";
    readonly message: string;
}

export interface ImportBoundaryResult {
    readonly status: ImportBoundaryStatus;
    readonly format: "csv" | "json" | "xml" | "text" | "pdf" | "image" | "binary" | "unknown";
    readonly mediaType: string;
    readonly byteLength: number;
    readonly sourceDigest: string;
    readonly diagnostics: readonly ImportBoundaryDiagnostic[];
    readonly executedCommands: 0;
}

export interface ImportBoundaryHint {
    readonly mediaType?: string;
    readonly fileName?: string;
}

const MAX_TEXT_BYTES = 4 * 1024 * 1024;

function sha256(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function startsWith(bytes: Uint8Array, prefix: readonly number[]): boolean {
    return bytes.byteLength >= prefix.length && prefix.every((value, index) => bytes[index] === value);
}

function sniffBinary(bytes: Uint8Array): { format: "pdf" | "image" | "binary"; mediaType: string } | null {
    if (startsWith(bytes, [0x25, 0x50, 0x44, 0x46, 0x2d])) return { format: "pdf", mediaType: "application/pdf" };
    if (startsWith(bytes, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return { format: "image", mediaType: "image/png" };
    if (startsWith(bytes, [0xff, 0xd8, 0xff])) return { format: "image", mediaType: "image/jpeg" };
    if (startsWith(bytes, [0x47, 0x49, 0x46, 0x38])) return { format: "image", mediaType: "image/gif" };
    if (startsWith(bytes, [0x42, 0x4d])) return { format: "image", mediaType: "image/bmp" };
    if (startsWith(bytes, [0x52, 0x49, 0x46, 0x46]) && bytes.byteLength >= 12
        && bytes[8] === 0x57 && bytes[9] === 0x45 && bytes[10] === 0x42 && bytes[11] === 0x50) {
        return { format: "image", mediaType: "image/webp" };
    }
    return null;
}

function textFormat(text: string): "csv" | "json" | "xml" | "text" {
    const trimmed = text.trimStart();
    if (trimmed.startsWith("{") || trimmed.startsWith("[")) return "json";
    if (trimmed.startsWith("<")) return "xml";
    if (trimmed.includes(",") && (trimmed.includes("\n") || trimmed.includes(";"))) return "csv";
    return "text";
}

export function classifyImportBoundary(bytes: Uint8Array, hint: ImportBoundaryHint | string = {}): ImportBoundaryResult {
    const options: ImportBoundaryHint = typeof hint === "string" ? { mediaType: hint } : hint ?? {};
    const mediaTypeHint = (options.mediaType ?? "").toLowerCase();
    const nameHint = (options.fileName ?? "").toLowerCase();
    const sourceDigest = sha256(bytes);
    const diagnostics: ImportBoundaryDiagnostic[] = [];
    const base = { byteLength: bytes.byteLength, sourceDigest, diagnostics, executedCommands: 0 as const };

    if (bytes.byteLength > MAX_TEXT_BYTES) {
        diagnostics.push({ code: "INPUT_TOO_LARGE", severity: "error", message: `input exceeds ${MAX_TEXT_BYTES} bytes` });
        return { ...base, status: "unsupported", format: "unknown", mediaType: mediaTypeHint || "application/octet-stream" };
    }
    if (mediaTypeHint.includes("pdf") || nameHint.endsWith(".pdf")) {
        diagnostics.push({ code: "PDF_REQUIRES_EXTERNAL_ADAPTER", severity: "error", message: "PDF pages require an explicit external parser adapter" });
        return { ...base, status: "needs-external-adapter", format: "pdf", mediaType: "application/pdf" };
    }
    if (mediaTypeHint.startsWith("image/") || /\.(png|jpe?g|gif|bmp|webp)$/u.test(nameHint)) {
        diagnostics.push({ code: "IMAGE_REQUIRES_EXTERNAL_ADAPTER", severity: "error", message: "image content requires an explicit external vision/OCR adapter" });
        return { ...base, status: "needs-external-adapter", format: "image", mediaType: mediaTypeHint || "image/*" };
    }
    const sniffed = sniffBinary(bytes);
    if (sniffed) {
        diagnostics.push({
            code: sniffed.format === "pdf" ? "PDF_REQUIRES_EXTERNAL_ADAPTER" : "IMAGE_REQUIRES_EXTERNAL_ADAPTER",
            severity: "error",
            message: sniffed.format === "pdf" ? "PDF bytes require an explicit external parser adapter" : "image bytes require an explicit external adapter",
        });
        return { ...base, status: "needs-external-adapter", format: sniffed.format, mediaType: sniffed.mediaType };
    }

    let decoded: string;
    try {
        decoded = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    } catch {
        diagnostics.push({ code: "BINARY_UNSUPPORTED", severity: "error", message: "non-UTF-8 binary content is outside the text BOM boundary" });
        return { ...base, status: "unsupported", format: "binary", mediaType: mediaTypeHint || "application/octet-stream" };
    }
    if (decoded.includes("\u0000")) {
        diagnostics.push({ code: "BINARY_UNSUPPORTED", severity: "error", message: "NUL-containing content is outside the text BOM boundary" });
        return { ...base, status: "unsupported", format: "binary", mediaType: mediaTypeHint || "application/octet-stream" };
    }
    const format = textFormat(decoded);
    const mediaType = format === "json" ? "application/json" : format === "xml" ? "application/xml" : format === "csv" ? "text/csv" : "text/plain";
    diagnostics.push({ code: "TEXT_BOUNDARY_ALLOWED", severity: "info", message: `UTF-8 ${format} content is eligible for in-process bounded parsing` });
    return { ...base, status: "supported", format, mediaType: mediaTypeHint || mediaType };
}
