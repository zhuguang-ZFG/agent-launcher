import { createHash } from "node:crypto";
import { ContractError } from "../../../contracts/src/index.ts";
import type { DocumentByteFormat, DocumentEncoding } from "./types.ts";
import { DocumentServiceError } from "./types.ts";

const UTF8_BOM = Uint8Array.of(0xef, 0xbb, 0xbf);
const UTF16LE_BOM = Uint8Array.of(0xff, 0xfe);
const UTF16BE_BOM = Uint8Array.of(0xfe, 0xff);

export const CODEC_VERSION = "embit-doc-codec-v1";

export function sha256(value: string | Uint8Array): string {
    return createHash("sha256").update(value).digest("hex");
}

function startsWith(bytes: Uint8Array, prefix: Uint8Array): boolean {
    if (bytes.byteLength < prefix.byteLength) return false;
    for (let i = 0; i < prefix.byteLength; i += 1) if (bytes[i] !== prefix[i]) return false;
    return true;
}

function hasUtf16BeBom(bytes: Uint8Array): boolean {
    return startsWith(bytes, UTF16BE_BOM);
}

function hasUtf16LeBom(bytes: Uint8Array): boolean {
    // FF FE also appears at start of UTF-32LE BOM (FF FE 00 00); exclude that.
    return startsWith(bytes, UTF16LE_BOM) && !(bytes.byteLength >= 4 && bytes[2] === 0x00 && bytes[3] === 0x00);
}

function decodeUtf8(bytes: Uint8Array, fatal: boolean): string {
    return new TextDecoder("utf-8", { fatal }).decode(bytes);
}

function isStrictUtf8(bytes: Uint8Array): boolean {
    try {
        decodeUtf8(bytes, true);
        return true;
    } catch {
        return false;
    }
}

function decodeUtf16(bytes: Uint8Array, littleEndian: boolean): string {
    const offset = 2; // BOM already stripped by caller
    const view = bytes.subarray(offset);
    if (view.byteLength % 2 !== 0) {
        // Tolerate odd trailing byte by decoding even prefix and rejecting as not clean? Better reject.
        throw new DocumentServiceError("DecodeError", "UTF-16 byte length is invalid");
    }
    const codeUnits: number[] = [];
    for (let i = 0; i < view.byteLength; i += 2) {
        const lo = view[i] ?? 0;
        const hi = view[i + 1] ?? 0;
        codeUnits.push(littleEndian ? (lo | (hi << 8)) : ((lo << 8) | hi));
    }
    // Validate surrogate pairs.
    for (let i = 0; i < codeUnits.length; i += 1) {
        const cu = codeUnits[i]!;
        if (cu >= 0xd800 && cu <= 0xdbff) {
            const next = codeUnits[i + 1];
            if (next === undefined || next < 0xdc00 || next > 0xdfff) {
                throw new DocumentServiceError("DecodeError", "Invalid UTF-16 surrogate pair");
            }
            i += 1;
        } else if (cu >= 0xdc00 && cu <= 0xdfff) {
            throw new DocumentServiceError("DecodeError", "Invalid UTF-16 surrogate pair");
        }
    }
    return String.fromCharCode(...codeUnits);
}

function countControl(bytes: Uint8Array): number {
    let controls = 0;
    for (const b of bytes) {
        if (b === 0) return Number.POSITIVE_INFINITY;
        if (b < 0x07 || (b > 0x0d && b < 0x20)) controls += 1;
    }
    return controls;
}

function isLikelyBinary(bytes: Uint8Array): boolean {
    if (bytes.byteLength === 0) return false;
    if (bytes.includes(0)) return true;
    // Heuristic: many control chars and not valid utf-8/utf-16 bom text.
    const sample = bytes.subarray(0, Math.min(bytes.byteLength, 8192));
    const controls = countControl(sample);
    return controls / sample.byteLength > 0.10;
}

export interface DecodedText {
    readonly text: string;
    readonly encoding: DocumentEncoding;
    readonly bom: DocumentByteFormat["bom"];
    readonly encodingSource: DocumentByteFormat["encodingSource"];
    readonly binary: false;
}

export interface DecodedBinary {
    readonly binary: true;
    readonly encoding: "utf-8";
    readonly bom: "none";
    readonly encodingSource: "strict-utf8";
}

export type DecodeResult = DecodedText | DecodedBinary;

export function detectAndDecode(bytes: Uint8Array, preferred?: DocumentEncoding): DecodeResult {
    const source: DocumentByteFormat["encodingSource"] = preferred ? "user" : (startsWith(bytes, UTF8_BOM) || hasUtf16LeBom(bytes) || hasUtf16BeBom(bytes) ? "bom" : "strict-utf8");

    if (preferred === "utf-8" || (!preferred && startsWith(bytes, UTF8_BOM))) {
        const bom = startsWith(bytes, UTF8_BOM);
        const payload = bom ? bytes.subarray(UTF8_BOM.byteLength) : bytes;
        if (!isStrictUtf8(payload)) {
            if (preferred) throw new DocumentServiceError("DecodeError", "Selected encoding cannot decode bytes");
            // fall through to binary/heuristic
        } else {
            return { binary: false, text: decodeUtf8(payload, true), encoding: "utf-8", bom: bom ? "utf8" : "none", encodingSource: source };
        }
    }

    if (preferred === "utf-16le" || (!preferred && hasUtf16LeBom(bytes))) {
        if (!hasUtf16LeBom(bytes)) throw new DocumentServiceError("DecodeError", "UTF-16LE requires a BOM in v1");
        return { binary: false, text: decodeUtf16(bytes, true), encoding: "utf-16le", bom: "utf16le", encodingSource: source };
    }

    if (preferred === "utf-16be" || (!preferred && hasUtf16BeBom(bytes))) {
        if (!hasUtf16BeBom(bytes)) throw new DocumentServiceError("DecodeError", "UTF-16BE requires a BOM in v1");
        return { binary: false, text: decodeUtf16(bytes, false), encoding: "utf-16be", bom: "utf16be", encodingSource: source };
    }

    if (preferred === "gbk") {
        try {
            // Node's TextDecoder supports gbk.
            const text = new TextDecoder("gbk", { fatal: true }).decode(bytes);
            return { binary: false, text, encoding: "gbk", bom: "none", encodingSource: "user" };
        } catch {
            throw new DocumentServiceError("DecodeError", "Selected encoding cannot decode bytes");
        }
    }

    // No BOM, no explicit preference: strict UTF-8 if possible.
    if (isStrictUtf8(bytes)) {
        return { binary: false, text: decodeUtf8(bytes, true), encoding: "utf-8", bom: "none", encodingSource: "strict-utf8" };
    }

    if (isLikelyBinary(bytes)) {
        return { binary: true, encoding: "utf-8", bom: "none", encodingSource: "strict-utf8" };
    }

    // Ambiguous non-UTF8 text (e.g. GBK) without explicit selection.
    throw new DocumentServiceError("DecodeError", "File encoding is ambiguous or unsupported; explicit encoding selection required", {
        candidates: ["gbk", "utf-8"],
    });
}

function detectNewline(text: string): DocumentByteFormat["newline"] {
    let crlf = 0;
    let lf = 0;
    let cr = 0;
    for (let i = 0; i < text.length; i += 1) {
        const ch = text[i];
        if (ch === "\r") {
            if (text[i + 1] === "\n") { crlf += 1; i += 1; }
            else cr += 1;
        } else if (ch === "\n") {
            lf += 1;
        }
    }
    const kinds = [crlf > 0, lf > 0, cr > 0].filter(Boolean).length;
    if (kinds === 0) return "none";
    if (kinds > 1) return "mixed";
    if (crlf > 0) return "crlf";
    if (lf > 0) return "lf";
    return "cr";
}

export function analyzeText(text: string): Pick<DocumentByteFormat, "newline" | "finalNewline"> {
    const newline = detectNewline(text);
    const finalNewline = text.endsWith("\n") || text.endsWith("\r");
    return { newline, finalNewline };
}

export function encodeText(text: string, format: Pick<DocumentByteFormat, "encoding" | "bom">): Uint8Array {
    if (format.encoding === "utf-8") {
        const payload = new TextEncoder().encode(text);
        if (format.bom === "utf8") {
            const out = new Uint8Array(UTF8_BOM.byteLength + payload.byteLength);
            out.set(UTF8_BOM, 0);
            out.set(payload, UTF8_BOM.byteLength);
            return out;
        }
        if (format.bom !== "none") throw new DocumentServiceError("InvalidInput", "BOM does not match UTF-8 encoding");
        return payload;
    }

    if (format.encoding === "utf-16le" || format.encoding === "utf-16be") {
        const bom = format.encoding === "utf-16le" ? "utf16le" : "utf16be";
        if (format.bom !== bom) throw new DocumentServiceError("InvalidInput", "BOM does not match UTF-16 encoding");
        const littleEndian = format.encoding === "utf-16le";
        const out = new Uint8Array(2 + text.length * 2);
        out[0] = littleEndian ? 0xff : 0xfe;
        out[1] = littleEndian ? 0xfe : 0xff;
        let offset = 2;
        for (let i = 0; i < text.length; i += 1) {
            const code = text.charCodeAt(i);
            if (littleEndian) { out[offset++] = code & 0xff; out[offset++] = (code >> 8) & 0xff; }
            else { out[offset++] = (code >> 8) & 0xff; out[offset++] = code & 0xff; }
        }
        return out;
    }

    if (format.encoding === "gbk") {
        if (format.bom !== "none") throw new DocumentServiceError("InvalidInput", "GBK does not use a BOM");
        // Node supports TextEncoder for utf-8 only; use Buffer transcoding via iconv-lite? Not available.
        // Use a conservative manual check: encode via TextDecoder round-trip is not possible.
        // Implement GBK encode using Node's Buffer.
        try {
            // eslint-disable-next-line n/no-deprecated-api
            const buf = Buffer.from(text, "gbk" as BufferEncoding);
            // Verify representable by round-tripping.
            const roundTrip = new TextDecoder("gbk", { fatal: true }).decode(buf);
            // Also ensure no replacement by checking re-encode of decoded equals and decoded equals original.
            if (roundTrip !== text) {
                throw new DocumentServiceError("EncodingUnrepresentable", "Text cannot be represented in GBK without loss");
            }
            return new Uint8Array(buf);
        } catch (err) {
            if (err instanceof DocumentServiceError) throw err;
            throw new DocumentServiceError("EncodingUnrepresentable", "Text cannot be represented in GBK");
        }
    }

    throw new DocumentServiceError("InvalidInput", `Unsupported encoding: ${String(format.encoding)}`);
}

export function normalizeNewlines(text: string, newline: DocumentByteFormat["newline"]): string {
    // Normalize to LF internally then to target.
    const lf = text.replace(/\r\n/gu, "\n").replace(/\r/gu, "\n");
    if (newline === "lf" || newline === "none" || newline === "mixed") return lf;
    if (newline === "crlf") return lf.replace(/\n/gu, "\r\n");
    if (newline === "cr") return lf.replace(/\n/gu, "\r");
    return lf;
}

export function applyTextEdit(original: DecodedText & { format: DocumentByteFormat }, nextText: string): { text: string; bytes: Uint8Array; format: DocumentByteFormat } {
    const targetNewline = original.format.newline === "mixed" ? "mixed" : original.format.newline;
    // Preserve original newline convention: convert edited text (which may contain any newlines) to target.
    // For mixed originals, keep as-authored in edited text? Spec says "mixed newline can't be normalized by default editor behavior".
    // We preserve by not normalizing when original is mixed and caller provided explicit text; but we must still keep untouched areas.
    // Since this function receives full nextText, for mixed we only normalize if caller already normalized; safest is to keep nextText as-is for mixed.
    let text = nextText;
    if (targetNewline !== "mixed") {
        text = normalizeNewlines(nextText, targetNewline);
    }
    // Preserve final-newline behavior of original when caller didn't intentionally change?
    // Spec: "preserve original encoding, BOM and existing line endings per line; mixed newline can't be normalized by default editor behavior. New inserted lines use explicit document/project newline setting..."
    // For full-text replacement we keep final newline as provided by nextText (editor decides). But "unchanged save must not write file" handled earlier.
    // Also preserve "finalNewline" if original had none and nextText added one? That's an edit.
    const bytes = encodeText(text, original.format);
    const info = analyzeText(text);
    const format: DocumentByteFormat = {
        ...original.format,
        newline: info.newline === "none" ? original.format.newline : info.newline,
        finalNewline: info.finalNewline,
        rawByteHash: sha256(bytes),
    };
    return { text, bytes, format };
}

export function byteFormatFor(bytes: Uint8Array, decoded: DecodeResult, text?: string): DocumentByteFormat {
    if (decoded.binary) {
        return {
            encoding: "utf-8",
            bom: "none",
            newline: "none",
            finalNewline: false,
            encodingSource: "strict-utf8",
            rawByteHash: sha256(bytes),
            codecVersion: CODEC_VERSION,
        };
    }
    const info = analyzeText(text ?? decoded.text);
    return {
        encoding: decoded.encoding,
        bom: decoded.bom,
        newline: info.newline,
        finalNewline: info.finalNewline,
        encodingSource: decoded.encodingSource,
        rawByteHash: sha256(bytes),
        codecVersion: CODEC_VERSION,
    };
}

export function isBinaryDecode(decoded: DecodeResult): decoded is DecodedBinary {
    return decoded.binary === true;
}
