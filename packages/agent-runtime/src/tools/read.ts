// F09 根内只读读取：真实路径限定、凭据排除、编码识别、稳定读取与 64KiB 字符安全截断。
// 纯函数形态供 SDK custom tool 包装；SDK 错误映射由调用方负责。

import { closeSync, fstatSync, lstatSync, openSync, readFileSync, realpathSync, statSync } from "node:fs";
import { basename, isAbsolute, relative, resolve, sep } from "node:path";
import { ContractError } from "../../../contracts/src/index.ts";
import { parseErcReport } from "../../../embedded-tools/src/kicad-erc.ts";
import { parseOperatingPoint } from "../../../embedded-tools/src/ngspice.ts";
import { inspectKicadBytes, isKicadSource } from "../../../embedded-tools/src/hardware-context/inspection.ts";

export type ByteFormat = "utf-8" | "utf-16le" | "utf-16be" | "gbk";

export interface ReadToolInput {
    path: string;
    startLine?: number;
    endLine?: number;
}

export interface ReadToolResult {
    erc?: ReturnType<typeof parseErcReport>;
    simulation?: ReturnType<typeof parseOperatingPoint> & { provenance: "local-unverified" };
    path: string;
    byteFormat: ByteFormat;
    text: string;
    truncated: boolean;
    truncationNote?: string;
    byteLength: number;
    startLine?: number;
    endLine?: number;
    lineCount: number;
}

/** 测试注入点：只暴露读前时机，不改变生产行为的纯函数约定。 */
export interface ReadToolHooks {
    afterStat?: (realPath: string, attempt: number) => void;
}

export interface ConfinedPath {
    root: string;
    realPath: string;
    displayPath: string;
}

const outputByteLimit = 65536;
const maxSourceBytes = 64 * 1024 * 1024;
const maxPathLength = 4096;
const gbkReplacementRatio = 0.01;
const maxTextEventLength = 262144;
const utf8Bom = [0xef, 0xbb, 0xbf];
const utf16leBom = [0xff, 0xfe];
const utf16beBom = [0xfe, 0xff];
const encoder = new TextEncoder();

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function denied(message: string): never {
    throw new ContractError("PermissionDenied", message);
}

function changed(message: string): never {
    throw new ContractError("SourceChanged", message);
}

function errorCode(error: unknown): string | undefined {
    if (error === null || typeof error !== "object") return undefined;
    const code = (error as { code?: unknown }).code;
    return typeof code === "string" ? code : undefined;
}

function startsWithBytes(bytes: Buffer, marker: readonly number[]): boolean {
    if (bytes.length < marker.length) return false;
    for (let index = 0; index < marker.length; index++) {
        if (bytes[index] !== marker[index]) return false;
    }
    return true;
}

/** 项目根的物理目录校验，供只读工具与运行时装配共用。 */
export function realProjectRoot(projectRoot: unknown): string {
    if (typeof projectRoot !== "string" || projectRoot.length === 0 || projectRoot.length > maxPathLength) {
        return invalid("projectRoot must be a bounded non-empty directory path");
    }
    let root: string;
    try {
        root = realpathSync.native(resolve(projectRoot));
    } catch {
        return invalid("projectRoot does not exist");
    }
    let kind;
    try {
        kind = statSync(root);
    } catch {
        return invalid("projectRoot cannot be inspected");
    }
    if (!kind.isDirectory()) return invalid("projectRoot must be a directory");
    return root;
}

function isWithin(root: string, target: string): boolean {
    const rel = relative(root, target);
    if (rel.length === 0) return true;
    if (isAbsolute(rel) || rel === ".." || rel.startsWith(".." + sep)) return false;
    return rel !== "..";
}

function rejectTraversal(requested: string): void {
    if (requested.includes("\0")) denied("path contains a null byte");
    for (const part of requested.split(/[\\/]+/u)) {
        if (part === "..") denied("parent path segments are not allowed");
    }
}

function checkCredentialName(name: string): void {
    const lower = name.toLowerCase();
    if (lower === ".env" || lower.startsWith(".env.")) denied("credential files are excluded from workbench reads");
    if (lower.endsWith(".pem") || lower.endsWith(".key") || lower.endsWith(".pfx")) {
        denied("key material is excluded from workbench reads");
    }
    if (lower.startsWith("id_rsa")) denied("SSH private keys are excluded from workbench reads");
    if (lower === ".git-credentials") denied("stored git credentials are excluded from workbench reads");
    if (lower.startsWith("secrets.")) denied("secret files are excluded from workbench reads");
}

function checkLstatChain(root: string, candidate: string): void {
    const rel = relative(root, candidate);
    if (rel.length === 0 || isAbsolute(rel) || rel === ".." || rel.startsWith(".." + sep)) return;
    let current = root;
    for (const part of rel.split(sep)) {
        if (part.length === 0) continue;
        current = resolve(current, part);
        try {
            lstatSync(current);
        } catch (error) {
            const code = errorCode(error);
            if (code === "ENOENT") return;
            if (code === "EACCES" || code === "EPERM") denied("path component cannot be inspected");
            return;
        }
    }
}

/**
 * 解析并限定目标到项目根的真实路径：拒绝 ..、根外绝对路径、联接点逃逸和凭据文件。
 * `displayPath` 使用根内相对路径，供工具回执与模型使用，不泄露真实根外路径。
 */
export function resolveConfinedPath(projectRoot: unknown, requestedPath: unknown): ConfinedPath {
    if (typeof requestedPath !== "string" || requestedPath.length > maxPathLength) {
        return invalid("path must be a bounded string");
    }
    if (requestedPath.trim().length === 0) return invalid("path must not be empty");
    const root = realProjectRoot(projectRoot);
    rejectTraversal(requestedPath);
    // 先按请求名拒绝凭据，即使文件不存在也不进入解析/读取路径。
    checkCredentialName(basename(requestedPath));
    const candidate = isAbsolute(requestedPath) ? resolve(requestedPath) : resolve(root, requestedPath);
    if (isAbsolute(requestedPath) && !isWithin(root, candidate)) {
        denied("absolute paths outside the project root are not readable");
    }
    checkLstatChain(root, candidate);
    let target: string;
    try {
        target = realpathSync.native(candidate);
    } catch (error) {
        const code = errorCode(error);
        if (code === "ELOOP") denied("symbolic link loop is not readable");
        if (code === "EACCES" || code === "EPERM") denied("path cannot be resolved");
        return invalid("path does not exist");
    }
    if (!isWithin(root, target)) denied("path resolves outside the project root");
    checkCredentialName(basename(requestedPath));
    checkCredentialName(basename(target));
    const rel = relative(root, target);
    const displayPath = rel.length === 0 ? "." : rel.split(sep).join("/");
    return { root, realPath: target, displayPath };
}

function readStableBytes(realPath: string, hooks: ReadToolHooks | undefined): Buffer {
    for (let attempt = 1; attempt <= 2; attempt++) {
        let before;
        try {
            before = statSync(realPath);
        } catch {
            return invalid("path is no longer readable");
        }
        hooks?.afterStat?.(realPath, attempt);
        if (before.size > maxSourceBytes) invalid("file exceeds the bounded workbench read size");
        let fd: number;
        try {
            fd = openSync(realPath, "r");
        } catch (error) {
            const code = errorCode(error);
            if (code === "ENOENT") return changed("file disappeared while being opened");
            if (code === "EACCES" || code === "EPERM") denied("file cannot be opened");
            return invalid("file cannot be opened");
        }
        try {
            const opened = fstatSync(fd);
            if (opened.size !== before.size || opened.mtimeMs !== before.mtimeMs) continue;
            if (opened.size > maxSourceBytes) invalid("file exceeds the bounded workbench read size");
            const bytes = readFileSync(fd);
            const after = fstatSync(fd);
            const stable = bytes.length === opened.size && after.size === opened.size &&
                after.mtimeMs === opened.mtimeMs && after.ino === opened.ino;
            if (stable) return bytes;
        } finally {
            closeSync(fd);
        }
    }
    return changed("file changed while it was being read");
}

function countReplacementCharacters(text: string): number {
    let count = 0;
    for (const character of text) {
        if (character === "\uFFFD") count++;
    }
    return count;
}

function decode(bytes: Buffer): { byteFormat: ByteFormat; text: string } {
    if (startsWithBytes(bytes, utf8Bom)) {
        return { byteFormat: "utf-8", text: new TextDecoder("utf-8").decode(bytes.subarray(3)) };
    }
    if (startsWithBytes(bytes, utf16leBom)) {
        return { byteFormat: "utf-16le", text: new TextDecoder("utf-16le").decode(bytes.subarray(2)) };
    }
    if (startsWithBytes(bytes, utf16beBom)) {
        return { byteFormat: "utf-16be", text: new TextDecoder("utf-16be").decode(bytes.subarray(2)) };
    }
    const utf8 = new TextDecoder("utf-8").decode(bytes);
    const replacements = countReplacementCharacters(utf8);
    if (replacements > 0) {
        let characters = 0;
        for (const _ of utf8) characters++;
        const threshold = Math.max(1, Math.ceil(characters * gbkReplacementRatio));
        if (replacements >= threshold) {
            try {
                const gbk = new TextDecoder("gbk", { fatal: true }).decode(bytes);
                if (!gbk.includes("\uFFFD")) return { byteFormat: "gbk", text: gbk };
            } catch {
                // GBK is only a fallback; an unclean decode keeps the UTF-8 replacement result.
            }
        }
    }
    return { byteFormat: "utf-8", text: utf8 };
}

function boundedLine(value: unknown, label: string): number | undefined {
    if (value === undefined) return undefined;
    if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 1) {
        return invalid(`${label} must be a positive integer`);
    }
    return value;
}

function applyLineRange(text: string, startLine: number | undefined, endLine: number | undefined): {
    text: string;
    lineCount: number;
    startLine?: number;
    endLine?: number;
} {
    const lines = text.split(/\r\n|\n|\r/u);
    const lineCount = lines.length;
    if (startLine === undefined && endLine === undefined) return { text, lineCount };
    const start = startLine ?? 1;
    const end = endLine ?? lineCount;
    if (end < start) invalid("endLine must not precede startLine");
    if (start > lineCount) return { text: "", lineCount, startLine: start, endLine: start - 1 };
    const actualEnd = Math.min(end, lineCount);
    return {
        text: lines.slice(start - 1, actualEnd).join("\n"),
        lineCount,
        startLine: start,
        endLine: actualEnd,
    };
}

function truncateUtf8(text: string): { text: string; truncated: boolean; truncationNote?: string } {
    const encoded = encoder.encode(text);
    if (encoded.length <= outputByteLimit) return { text, truncated: false };
    const segmenter = new Intl.Segmenter("und", { granularity: "grapheme" });
    let kept = "";
    let keptBytes = 0;
    for (const { segment } of segmenter.segment(text)) {
        const size = encoder.encode(segment).length;
        if (keptBytes + size > outputByteLimit) break;
        kept += segment;
        keptBytes += size;
    }
    return {
        text: kept,
        truncated: true,
        truncationNote: `output truncated at ${outputByteLimit} UTF-8 bytes (${encoded.length} bytes before truncation)`,
    };
}

/** 读取项目根内文本文件；返回编码、完整字符截断结果和可选行范围。 */
export function readTool(projectRoot: unknown, input: ReadToolInput, hooks?: ReadToolHooks): ReadToolResult {
    if (input === null || typeof input !== "object") invalid("read input is required");
    const startLine = boundedLine(input.startLine, "startLine");
    const endLine = boundedLine(input.endLine, "endLine");
    if (startLine !== undefined && endLine !== undefined && endLine < startLine) {
        invalid("endLine must not precede startLine");
    }
    const confined = resolveConfinedPath(projectRoot, input.path);
    const bytes = readStableBytes(confined.realPath, hooks);
    const decoded = decode(bytes);
    if (startLine === undefined && endLine === undefined && isKicadSource(decoded.text, confined.realPath)) {
        // Keep the local path and original line count for explicit follow-up ranges.
        // A rejected source must never fall back to sending a slice of the whole sheet.
        let inspected;
        try { inspected = inspectKicadBytes(bytes, basename(confined.realPath)); }
        catch { return invalid("KiCad source could not be parsed"); }
        if (!inspected) return invalid("KiCad source is unsupported or exceeds inspection limits");
        const { summary } = inspected;
        return {
            path: confined.displayPath, byteFormat: "utf-8", text: JSON.stringify(summary),
            truncated: summary.functions.truncated,
            ...(summary.functions.truncated && { truncationNote: "Some function candidates and their evidence were omitted." }),
            byteLength: bytes.length, lineCount: applyLineRange(decoded.text, startLine, endLine).lineCount,
        };
    }
    const ranged = applyLineRange(decoded.text, startLine, endLine);
    const truncated = truncateUtf8(ranged.text);
    let erc: ReadToolResult["erc"];
    if (startLine === undefined && endLine === undefined && !truncated.truncated && decoded.text.includes('schemas.kicad.org/erc.v1.json')) {
        try { erc = parseErcReport(bytes); } catch { /* Preserve raw text without claiming a valid report. */ }
    }
    let simulation: ReadToolResult["simulation"];
    if (startLine === undefined && endLine === undefined && !truncated.truncated && /^Doing analysis at TEMP = /mu.test(decoded.text)) {
        try { simulation = { ...parseOperatingPoint(bytes), provenance: "local-unverified" }; }
        catch { /* Keep failed runs readable for diagnosis without asserting any values. */ }
    }
    return {
        ...(erc ? { erc } : {}),
        ...(simulation ? { simulation } : {}),
        path: confined.displayPath,
        byteFormat: decoded.byteFormat,
        text: truncated.text,
        truncated: truncated.truncated,
        ...(truncated.truncationNote === undefined ? {} : { truncationNote: truncated.truncationNote }),
        byteLength: bytes.length,
        ...(ranged.startLine === undefined ? {} : { startLine: ranged.startLine }),
        ...(ranged.endLine === undefined ? {} : { endLine: ranged.endLine }),
        lineCount: ranged.lineCount,
    };
}

/** 仅用于事件文本上限的字符安全裁剪。 */
export function boundAssistantText(text: string): string {
    if (text.length <= maxTextEventLength) return text;
    let kept = "";
    for (const character of text) {
        if (kept.length + character.length > maxTextEventLength) break;
        kept += character;
    }
    return kept;
}
