// Read-only KiCad source inspection. This reports byte-level provenance and
// parser coverage; it does not register a project source or claim a reviewed,
// multi-sheet HardwareContext.

import { createHash } from "node:crypto";
import { closeSync, existsSync, fstatSync, openSync, readSync, realpathSync, statSync } from "node:fs";
import { basename, dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { ChipdeckError } from "../errors.mjs";
import { inspectEasyEda } from "./easyeda-pro.mjs";
import { inspectOtherFormat } from "./hardware-formats.mjs";

const here = dirname(fileURLToPath(import.meta.url));
let corePromise;

function corePath(relativeSource, relativePackage) {
    const source = join(here, "..", "..", "..", "..", ...relativeSource.split("/"));
    if (existsSync(source)) return source;
    const packaged = join(here, "..", "..", "..", ...relativePackage.split("/"));
    if (existsSync(packaged)) return packaged;
    throw new ChipdeckError("CapabilityUnavailable", "KiCad 解析核心未随本 CLI 发行提供；重新运行 scripts/build-cli-runtime.mjs");
}

function loadCore() {
    corePromise ??= import(pathToFileURL(corePath(
        "packages/embedded-tools/src/hardware-context/inspection.ts",
        "runtime/packages/embedded-tools/src/hardware-context/inspection.js",
    )).href);
    return corePromise;
}

function readBoundedFile(path, maxBytes) {
    let descriptor;
    try {
        descriptor = openSync(path, "r");
        if (fstatSync(descriptor).size > maxBytes) {
            throw new ChipdeckError("InvalidInput", `硬件文件超过解析上限 ${maxBytes} 字节`);
        }
        const buffer = Buffer.alloc(maxBytes + 1);
        let total = 0;
        while (total < buffer.length) {
            const count = readSync(descriptor, buffer, total, buffer.length - total, total);
            if (count === 0) break;
            total += count;
            if (total > maxBytes) {
                throw new ChipdeckError("InvalidInput", `硬件文件超过解析上限 ${maxBytes} 字节`);
            }
        }
        return buffer.subarray(0, total);
    } finally {
        if (descriptor !== undefined) closeSync(descriptor);
    }
}

function lookupReference(context, ref, byteLimit) {
    const hits = context.components.filter((item) => item.ref === ref);
    const limit = 128;
    const rows = (context.pins ?? context.edges).filter((row) => row.ref === ref);
    const nets = new Map(context.nets.map((net) => [net.code, net]));
    const byPin = new Map();
    for (const edge of context.edges) {
        if (edge.ref !== ref) continue;
        const key = edge.pinObjectId ?? edge.pin;
        byPin.set(key, byPin.has(key) ? null : edge);
    }
    const netlistComponent = !context.pins && hits.length === 1 && (hits[0].status === "confirmed"
        || (hits[0].status === "partial" && context.diagnostics.every(d =>
            ["missing-footprint", "missing-value", "unconnected-placeholder"].includes(d.code))));
    const pins = rows.slice(0, limit).map((row) => {
        const edge = byPin.get(context.pins ? row.source.objectId : row.pin);
        const net = edge && nets.get(edge.netCode);
        const linked = context.ok && row.status === "confirmed" && edge?.status === "confirmed"
            && net?.status === "confirmed" && net.name === edge.netName
            && (context.pins ? row.connection === "connected" && edge.unit === row.unit
                && edge.pin === row.number && hits.some((item) => item.source.objectId === row.componentObjectId
                    && item.status === "confirmed") : netlistComponent);
        return { unit: row.unit, number: row.number ?? row.pin, name: row.name, line: row.source.line,
            mapping: row.mapping, electricalType: row.electricalType,
            net: linked ? net.name : null, connection: linked ? "connected"
                : context.ok && row.status === "confirmed" && row.connection === "no-connect" ? "no-connect" : "unknown" };
    });
    const lookup = { ref, status: !context.ok ? "unknown" : hits.length === 0 ? "not-found"
        : hits.length > 1 ? "multiple" : hits[0].status,
        symbols: [], pins: [], truncated: hits.length > limit || rows.length > limit };
    let remaining = byteLimit - Buffer.byteLength(JSON.stringify(lookup));
    function append(target, row) {
        const size = Buffer.byteLength(JSON.stringify(row)) + (target.length ? 1 : 0);
        if (size > remaining) { lookup.truncated = true; return; }
        remaining -= size;
        target.push(row);
    }
    for (const { unit, value, source, status } of hits.slice(0, limit)) {
        append(lookup.symbols, { unit, value, line: source.line, status });
    }
    for (const row of pins) append(lookup.pins, row);
    return lookup;
}

/** Inspect one local KiCad source file. The result is ephemeral and read-only. */
export async function hardwareReportLines(data) {
    const name = data.format === 'kicad-erc' ? 'kicad-erc' : 'ngspice';
    const formatter = await import(pathToFileURL(corePath('packages/embedded-tools/src/' + name + '.ts',
        'runtime/packages/embedded-tools/src/' + name + '.js')).href);
    return name === 'kicad-erc' ? formatter.ercLines(data) : formatter.localSimulationLines(data);
}

export async function inspectHardwareFile(rawPath, ref) {
    if (ref !== undefined && !/^[A-Za-z][A-Za-z0-9_.-]{0,63}$/u.test(ref)) {
        throw new ChipdeckError("InvalidInput", "--ref 请填写板上位号，例如 U1 或 R3");
    }
    const requested = String(rawPath ?? "").trim();
    if (!requested) throw new ChipdeckError("InvalidInput", "--path 不能为空");
    let canonical;
    try {
        canonical = realpathSync(requested);
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `硬件文件不存在或不可访问（${error.code ?? "unknown"}）：${requested}`);
    }
    if (!statSync(canonical).isFile()) throw new ChipdeckError("InvalidInput", `--path 必须是文件：${requested}`);

    const { inspectKicadBytes, INSPECTION_INPUT_LIMIT, INSPECTION_SUMMARY_LIMIT } = await loadCore();
    const bytes = readBoundedFile(canonical, INSPECTION_INPUT_LIMIT);
    let text;
    try {
        text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    } catch {
        throw new ChipdeckError("InvalidInput", "硬件文件必须是有效 UTF-8");
    }

    if (text.trimStart().startsWith('{') && text.includes('schemas.kicad.org/erc.v1.json')) {
        if (ref !== undefined) throw new ChipdeckError('InvalidInput', 'ERC 报告不支持按位号查询');
        const { parseErcReport } = await import(pathToFileURL(corePath(
            'packages/embedded-tools/src/kicad-erc.ts', 'runtime/packages/embedded-tools/src/kicad-erc.js')).href);
        try { return parseErcReport(bytes); }
        catch { throw new ChipdeckError('InvalidInput', 'KiCad ERC 报告格式不完整或缺少错误、警告检查'); }
    }
    if (/^Doing analysis at TEMP = /mu.test(text) && !/^\s*\(\s*(?:kicad_sch|export)\b/u.test(text)) {
        if (ref !== undefined) throw new ChipdeckError("InvalidInput", "仿真日志不支持按位号查询");
        const { parseOperatingPoint } = await import(pathToFileURL(corePath(
            "packages/embedded-tools/src/ngspice.ts", "runtime/packages/embedded-tools/src/ngspice.js")).href);
        try { return { ...parseOperatingPoint(bytes), provenance: "local-unverified" }; }
        catch { throw new ChipdeckError("InvalidInput", "ngspice 工作点日志不完整、含诊断或格式不支持"); }
    }
    if (/^\s*\[\s*"DOCTYPE"/u.test(text)) return inspectEasyEda(text, canonical, createHash("sha256").update(bytes).digest("hex"), ref);
    const inspected = inspectKicadBytes(bytes, basename(canonical));
    if (!inspected && !/^\s*\(\s*(?:kicad_sch|export)\b/u.test(text)) {
        const additional = inspectOtherFormat(text, ref, INSPECTION_SUMMARY_LIMIT);
        if (additional) return { path: canonical, sourceDigest: createHash("sha256").update(bytes).digest("hex"),
            sizeBytes: bytes.length, ...additional };
    }
    if (!inspected) throw new ChipdeckError("InvalidInput", "不是可识别的 KiCad 网表或原理图（需要 .net export 或 .kicad_sch 结构）");
    const { summary, context } = inspected;
    return { path: canonical, ...summary,
        ...(ref ? { lookup: lookupReference({ ...context, ok: summary.ok }, ref, INSPECTION_SUMMARY_LIMIT) } : {}) };
}

/** Backward-compatible entry point for callers that explicitly require a netlist. */
export async function inspectHardwareNetlist(rawPath) {
    const result = await inspectHardwareFile(rawPath);
    if (result.format !== "kicad-netlist") {
        throw new ChipdeckError("InvalidInput", "指定文件不是 KiCad 网表（需要 export/components/nets 结构）");
    }
    return result;
}
