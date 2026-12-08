// F09 根内只读探查：真实路径限定、元数据和最多 200 项浅层目录列表。

import { lstatSync, readdirSync, statSync } from "node:fs";
import { join } from "node:path";
import { ContractError } from "../../../contracts/src/index.ts";
import { resolveConfinedPath } from "./read.ts";

export interface InspectToolInput {
    path: string;
}

export type InspectEntryKind = "file" | "directory" | "symlink" | "other";

export interface InspectEntry {
    name: string;
    kind: InspectEntryKind;
    size?: number;
    mtimeMs?: number;
}

export interface InspectToolResult {
    path: string;
    kind: InspectEntryKind;
    symlink: boolean;
    size?: number;
    mtimeMs?: number;
    mode?: number;
    entries?: InspectEntry[];
    entriesTruncated?: boolean;
}

const maxEntries = 200;

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function kindOf(entry: { isFile(): boolean; isDirectory(): boolean; isSymbolicLink(): boolean }): InspectEntryKind {
    if (entry.isSymbolicLink()) return "symlink";
    if (entry.isDirectory()) return "directory";
    if (entry.isFile()) return "file";
    return "other";
}

/** 探查项目根内路径，目录只列直接子项并最多返回 200 项。 */
export function inspectTool(projectRoot: unknown, input: InspectToolInput): InspectToolResult {
    if (input === null || typeof input !== "object") invalid("inspect input is required");
    const confined = resolveConfinedPath(projectRoot, input.path);
    const link = lstatSync(confined.realPath);
    const stats = statSync(confined.realPath);
    const kind = kindOf(stats);
    const result: InspectToolResult = {
        path: confined.displayPath,
        kind,
        symlink: link.isSymbolicLink(),
        size: stats.size,
        mtimeMs: stats.mtimeMs,
        mode: stats.mode,
    };
    if (kind !== "directory") return result;
    const entries = readdirSync(confined.realPath, { withFileTypes: true })
        .map(entry => entry.name)
        .sort((left, right) => left.localeCompare(right));
    result.entries = entries.slice(0, maxEntries).map(name => {
        const entryPath = join(confined.realPath, name);
        let linkKind: InspectEntryKind = "other";
        let size: number | undefined;
        let mtimeMs: number | undefined;
        try {
            const entryLink = lstatSync(entryPath);
            linkKind = kindOf(entryLink);
            // 只对普通文件跟进 stat；联接项不暴露根外目标的大小/时间元数据。
            if (linkKind === "file") {
                const entryStats = statSync(entryPath);
                size = entryStats.size;
                mtimeMs = entryStats.mtimeMs;
            }
        } catch {
            // 读取期间消失的子项保留名字，不把整次探查变成失败。
        }
        return { name, kind: linkKind, ...(size === undefined ? {} : { size }), ...(mtimeMs === undefined ? {} : { mtimeMs }) };
    });
    result.entriesTruncated = entries.length > maxEntries;
    return result;
}
