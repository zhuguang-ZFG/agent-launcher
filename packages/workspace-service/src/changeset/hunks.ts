// E02 hunk 子集：确定性行级 diff 生成与选择性组合。
// 操作在归一行内容上进行（行内容不含换行符），但输出逐行复用原文精确换行：
// 未选/上下文行取 before 原字节（含 BOM 与 CRLF/LF/CR 混排），新增行取 after 的换行。
// 二进制与非 UTF-8 输入一律拒绝，不做替换字符式解码。

import { sha256Hex, type ChangeOperationInput } from "./model.ts";

export type HunkTextInput = string | Uint8Array;

export type HunkLineType = "context" | "delete" | "add";

export interface HunkLine {
    type: HunkLineType;
    /** 行内容（不含换行符）。 */
    text: string;
    /** 该行在来源文本中的换行：context/delete 取自 before，add 取自 after。 */
    ending: string;
}

export interface TextHunk {
    /** 由范围与逐行内容计算的不透明稳定标识（SHA-256）。篡改任一字段即校验失败。 */
    id: string;
    /** 0-based 起始行（before）。 */
    oldStart: number;
    oldCount: number;
    /** 0-based 起始行（after）。 */
    newStart: number;
    newCount: number;
    lines: readonly HunkLine[];
}

export type HunkErrorCode =
    | "BINARY_CONTENT" | "NON_UTF8_CONTENT" | "INVALID_CONTEXT" | "HUNK_TOO_LARGE"
    | "UNKNOWN_HUNK_ID" | "DUPLICATE_SELECTION" | "INVALID_HUNK_ID"
    | "STALE_HUNK" | "OVERLAPPING_HUNKS" | "INVALID_HUNK";

export class HunkError extends Error {
    readonly code: HunkErrorCode;
    constructor(code: HunkErrorCode, message: string) {
        super(message);
        this.name = "HunkError";
        this.code = code;
    }
}

interface LineRecord { text: string; ending: string }

interface DecodedText { bom: boolean; lines: LineRecord[] }

const maxDiffCells = 4_000_000;

function decodeText(input: HunkTextInput, role: string): DecodedText {
    let text: string;
    if (typeof input === "string") {
        text = input;
    } else if (input instanceof Uint8Array) {
        try {
            text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(input);
        } catch {
            throw new HunkError("NON_UTF8_CONTENT", `${role} is not valid UTF-8`);
        }
    } else {
        throw new HunkError("NON_UTF8_CONTENT", `${role} must be a string or Uint8Array`);
    }
    if (text.includes("\0")) {
        throw new HunkError("BINARY_CONTENT", `${role} contains a NUL byte and is not text`);
    }
    for (let i = 0; i < text.length; i++) {
        const code = text.charCodeAt(i);
        if (code >= 0xd800 && code <= 0xdbff) {
            const next = text.charCodeAt(i + 1);
            if (!(next >= 0xdc00 && next <= 0xdfff)) {
                throw new HunkError("NON_UTF8_CONTENT", `${role} contains unpaired surrogates`);
            }
            i++;
            continue;
        }
        if (code >= 0xdc00 && code <= 0xdfff) {
            throw new HunkError("NON_UTF8_CONTENT", `${role} contains unpaired surrogates`);
        }
        if ((code < 0x20 && code !== 0x09 && code !== 0x0a && code !== 0x0d) || code === 0x7f) {
            throw new HunkError("BINARY_CONTENT", `${role} contains control character U+${code.toString(16).toUpperCase().padStart(4, "0")}`);
        }
    }
    const bom = text.startsWith("\uFEFF");
    return { bom, lines: splitLines(bom ? text.slice(1) : text) };
}

function splitLines(text: string): LineRecord[] {
    const lines: LineRecord[] = [];
    let start = 0;
    for (let i = 0; i < text.length; i++) {
        const ch = text[i];
        if (ch === "\r" || ch === "\n") {
            let ending = ch;
            if (ch === "\r" && text[i + 1] === "\n") { ending = "\r\n"; i++; }
            lines.push({ text: text.slice(start, i - ending.length + 1), ending });
            start = i + 1;
        }
    }
    if (start < text.length) lines.push({ text: text.slice(start), ending: "" });
    else if (text.length === 0) { /* 空文本无行 */ }
    return lines;
}

function computeHunkId(hunk: Omit<TextHunk, "id">): string {
    return sha256Hex(JSON.stringify({
        oldStart: hunk.oldStart, oldCount: hunk.oldCount,
        newStart: hunk.newStart, newCount: hunk.newCount,
        lines: hunk.lines.map(line => [line.type, line.text, line.ending]),
    }));
}

type DiffOp =
    | { type: "equal"; beforeIndex: number; afterIndex: number }
    | { type: "delete"; beforeIndex: number }
    | { type: "insert"; afterIndex: number };

function diffLines(before: LineRecord[], after: LineRecord[]): DiffOp[] {
    const ops: DiffOp[] = [];
    let prefix = 0;
    while (prefix < before.length && prefix < after.length
        && (before[prefix] as LineRecord).text === (after[prefix] as LineRecord).text) {
        ops.push({ type: "equal", beforeIndex: prefix, afterIndex: prefix });
        prefix++;
    }
    let suffix = 0;
    while (suffix < before.length - prefix && suffix < after.length - prefix
        && (before[before.length - 1 - suffix] as LineRecord).text
            === (after[after.length - 1 - suffix] as LineRecord).text) {
        suffix++;
    }
    const midBefore = before.slice(prefix, before.length - suffix);
    const midAfter = after.slice(prefix, after.length - suffix);
    const n = midBefore.length;
    const m = midAfter.length;
    if ((n + 1) * (m + 1) > maxDiffCells) {
        throw new HunkError("HUNK_TOO_LARGE", `changed region ${n}x${m} exceeds the deterministic diff budget`);
    }
    // LCS 长度表；回溯时等长优先 delete，保证结果确定。
    const dp = new Uint32Array((n + 1) * (m + 1));
    for (let i = n - 1; i >= 0; i--) {
        for (let j = m - 1; j >= 0; j--) {
            const at = (a: number, b: number) => dp[a * (m + 1) + b] as number;
            dp[i * (m + 1) + j] = (midBefore[i] as LineRecord).text === (midAfter[j] as LineRecord).text
                ? at(i + 1, j + 1) + 1
                : Math.max(at(i + 1, j), at(i, j + 1));
        }
    }
    const at = (a: number, b: number) => dp[a * (m + 1) + b] as number;
    let i = 0;
    let j = 0;
    while (i < n && j < m) {
        if ((midBefore[i] as LineRecord).text === (midAfter[j] as LineRecord).text) {
            ops.push({ type: "equal", beforeIndex: prefix + i, afterIndex: prefix + j });
            i++; j++;
        } else if (at(i + 1, j) >= at(i, j + 1)) {
            ops.push({ type: "delete", beforeIndex: prefix + i });
            i++;
        } else {
            ops.push({ type: "insert", afterIndex: prefix + j });
            j++;
        }
    }
    while (i < n) { ops.push({ type: "delete", beforeIndex: prefix + i }); i++; }
    while (j < m) { ops.push({ type: "insert", afterIndex: prefix + j }); j++; }
    for (let s = suffix - 1; s >= 0; s--) {
        ops.push({
            type: "equal",
            beforeIndex: before.length - 1 - s,
            afterIndex: after.length - 1 - s,
        });
    }
    return ops;
}

/**
 * 由 before/after 文本生成确定性 hunks。相同输入与 contextLines 必然产生相同 id 与范围。
 * contextLines 为每个变更组两侧保留的上下文行数（默认 3）；间距不大于二倍上下文的变更组会合并。
 */
export function createHunks(beforeText: HunkTextInput, afterText: HunkTextInput, contextLines = 3): TextHunk[] {
    if (!Number.isInteger(contextLines) || contextLines < 0) {
        throw new HunkError("INVALID_CONTEXT", "contextLines must be a non-negative integer");
    }
    const before = decodeText(beforeText, "before text");
    const after = decodeText(afterText, "after text");
    const ops = diffLines(before.lines, after.lines);

    const changeIndexes: number[] = [];
    ops.forEach((op, index) => { if (op.type !== "equal") changeIndexes.push(index); });
    if (changeIndexes.length === 0) return [];

    const groups: Array<[number, number]> = [];
    let groupStart = changeIndexes[0] as number;
    let previous = groupStart;
    for (const index of changeIndexes.slice(1)) {
        if (index - previous - 1 > contextLines * 2) {
            groups.push([groupStart, previous]);
            groupStart = index;
        }
        previous = index;
    }
    groups.push([groupStart, previous]);

    // 每个 op 的 before/after 游标（op 之前已消耗的行数）；纯插入处的 oldStart 即插入间隙位置。
    const opOldCursor: number[] = [];
    const opNewCursor: number[] = [];
    {
        let beforeCursor = 0;
        let afterCursor = 0;
        for (const op of ops) {
            opOldCursor.push(beforeCursor);
            opNewCursor.push(afterCursor);
            if (op.type !== "insert") beforeCursor++;
            if (op.type !== "delete") afterCursor++;
        }
    }

    return groups.map(([first, last]) => {
        const from = Math.max(0, first - contextLines);
        const to = Math.min(ops.length - 1, last + contextLines);
        const lines: HunkLine[] = [];
        let oldCount = 0;
        let newCount = 0;
        for (let index = from; index <= to; index++) {
            const op = ops[index] as DiffOp;
            if (op.type === "equal") {
                const beforeLine = before.lines[op.beforeIndex] as LineRecord;
                lines.push({ type: "context", text: beforeLine.text, ending: beforeLine.ending });
                oldCount++; newCount++;
            } else if (op.type === "delete") {
                const beforeLine = before.lines[op.beforeIndex] as LineRecord;
                lines.push({ type: "delete", text: beforeLine.text, ending: beforeLine.ending });
                oldCount++;
            } else {
                const afterLine = after.lines[op.afterIndex] as LineRecord;
                lines.push({ type: "add", text: afterLine.text, ending: afterLine.ending });
                newCount++;
            }
        }
        const body = {
            oldStart: opOldCursor[from] as number,
            oldCount,
            newStart: opNewCursor[from] as number,
            newCount,
            lines,
        };
        const hunk: TextHunk = {
            ...body,
            id: computeHunkId(body),
            lines: Object.freeze(lines.map(line => Object.freeze({ ...line }))),
        };
        return Object.freeze(hunk);
    });
}

function validateHunkShape(hunk: TextHunk): void {
    if (!hunk || typeof hunk !== "object" || !Array.isArray(hunk.lines)
        || !Number.isInteger(hunk.oldStart) || !Number.isInteger(hunk.oldCount)
        || !Number.isInteger(hunk.newStart) || !Number.isInteger(hunk.newCount)
        || hunk.oldStart < 0 || hunk.oldCount < 0 || hunk.newStart < 0 || hunk.newCount < 0) {
        throw new HunkError("INVALID_HUNK", "hunk ranges must be non-negative integers with a lines array");
    }
    let oldCount = 0;
    let newCount = 0;
    for (const line of hunk.lines) {
        if (line.type !== "context" && line.type !== "delete" && line.type !== "add") {
            throw new HunkError("INVALID_HUNK", `unknown hunk line type ${String(line.type)}`);
        }
        if (typeof line.text !== "string" || typeof line.ending !== "string") {
            throw new HunkError("INVALID_HUNK", "hunk line text/ending must be strings");
        }
        if (line.type !== "add") oldCount++;
        if (line.type !== "delete") newCount++;
    }
    if (oldCount !== hunk.oldCount || newCount !== hunk.newCount) {
        throw new HunkError("INVALID_HUNK", "hunk counts do not match its lines");
    }
    if (computeHunkId(hunk) !== hunk.id) {
        throw new HunkError("INVALID_HUNK_ID", "hunk id does not match its ranges and lines");
    }
}

function verifyHunkAgainstBefore(hunk: TextHunk, beforeLines: LineRecord[]): void {
    if (hunk.oldStart + hunk.oldCount > beforeLines.length) {
        throw new HunkError("STALE_HUNK", `hunk ${hunk.id} extends past the end of the before text`);
    }
    let cursor = hunk.oldStart;
    for (const line of hunk.lines) {
        if (line.type === "add") continue;
        const actual = (beforeLines[cursor] as LineRecord).text;
        if (actual !== line.text) {
            throw new HunkError("STALE_HUNK", `hunk ${hunk.id} does not match before line ${cursor + 1}`);
        }
        cursor++;
    }
}

/**
 * 只组合被选中的 hunks 生成新文本。未选 hunks 区域与全部上下文行逐字节取自 beforeText
 * （BOM 与各行换行原样保留）；选中 hunk 的新增行使用其在 after 中记录的换行。
 * beforeText 与任一 hunk 不匹配、所选 id 未知/重复、hunks 重叠时拒绝并给出精确错误。
 */
export function composeSelectedHunks(
    beforeText: HunkTextInput,
    hunks: readonly TextHunk[],
    selectedIds: readonly string[],
): string {
    const before = decodeText(beforeText, "before text");
    if (!Array.isArray(hunks)) throw new HunkError("INVALID_HUNK", "hunks must be an array");
    for (const hunk of hunks) validateHunkShape(hunk);
    const sorted = [...hunks].sort((a, b) => a.oldStart - b.oldStart || a.newStart - b.newStart);
    for (let i = 1; i < sorted.length; i++) {
        const prev = sorted[i - 1] as TextHunk;
        const next = sorted[i] as TextHunk;
        if (next.oldStart < prev.oldStart + prev.oldCount) {
            throw new HunkError("OVERLAPPING_HUNKS", `hunks ${prev.id} and ${next.id} overlap in the before text`);
        }
    }
    const known = new Set(sorted.map(h => h.id));
    const selected = new Set<string>();
    for (const id of selectedIds) {
        if (selected.has(id)) throw new HunkError("DUPLICATE_SELECTION", `hunk ${id} selected more than once`);
        selected.add(id);
        if (!known.has(id)) throw new HunkError("UNKNOWN_HUNK_ID", `no hunk with id ${id}`);
    }
    for (const hunk of sorted) {
        if (selected.has(hunk.id)) verifyHunkAgainstBefore(hunk, before.lines);
    }

    const out: LineRecord[] = [];
    let cursor = 0;
    for (const hunk of sorted) {
        while (cursor < hunk.oldStart) out.push(before.lines[cursor++] as LineRecord);
        if (selected.has(hunk.id)) {
            let beforeCursor = hunk.oldStart;
            for (const line of hunk.lines) {
                if (line.type === "add") {
                    out.push({ text: line.text, ending: line.ending });
                } else if (line.type === "context") {
                    out.push(before.lines[beforeCursor++] as LineRecord);
                } else {
                    beforeCursor++;
                }
            }
            cursor = hunk.oldStart + hunk.oldCount;
        } else {
            while (cursor < hunk.oldStart + hunk.oldCount) out.push(before.lines[cursor++] as LineRecord);
        }
    }
    while (cursor < before.lines.length) out.push(before.lines[cursor++] as LineRecord);
    const body = out.map(line => line.text + line.ending).join("");
    return before.bom ? `\uFEFF${body}` : body;
}

/**
 * 由 hunks+选择集构建标准 update 操作：expectedBeforeSha256 为 before 原始字节摘要，
 * content 为组合文本。产出可直接进入 freezeChangeSet/preview/apply 的冻结前草稿。
 */
export function buildHunkUpdateOperation(
    beforeBytes: HunkTextInput,
    hunks: readonly TextHunk[],
    selectedIds: readonly string[],
    position: { operationId: string; path: string },
): ChangeOperationInput {
    const composed = composeSelectedHunks(beforeBytes, hunks, selectedIds);
    const originalBytes = typeof beforeBytes === "string"
        ? new TextEncoder().encode(beforeBytes)
        : Uint8Array.from(beforeBytes);
    return {
        operationId: position.operationId,
        kind: "update",
        path: position.path,
        expectedBeforeSha256: sha256Hex(originalBytes),
        content: composed,
    };
}
