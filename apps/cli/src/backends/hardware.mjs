// Hardware netlist inspection (read-only): parses a KiCad netlist with the
// embedded-tools parser and returns count summaries. It writes no project
// association and persists nothing; registration/persistence stays with the
// source store behind its own surfaces.
//
// Runtime loading mirrors model-config.mjs: source tree loads TS directly
// (Node type stripping); packaged CLI loads the precompiled runtime copy.

import { existsSync, readFileSync, realpathSync, statSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { ChipdeckError } from "../errors.mjs";

const here = dirname(fileURLToPath(import.meta.url));
let corePromise;

function corePath() {
    const source = join(here, "..", "..", "..", "..", "packages", "embedded-tools", "src", "hardware-context", "parsers", "kicad.ts");
    if (existsSync(source)) return source;
    const packaged = join(here, "..", "..", "..", "runtime", "packages", "embedded-tools", "src", "hardware-context", "parsers", "kicad.js");
    if (existsSync(packaged)) return packaged;
    throw new ChipdeckError("CapabilityUnavailable", "KiCad 网表解析核心未随本 CLI 发行提供；重新运行 scripts/build-cli-runtime.mjs");
}

function loadCore() {
    corePromise ??= import(pathToFileURL(corePath()).href);
    return corePromise;
}

export async function inspectHardwareNetlist(rawPath) {
    const requested = String(rawPath ?? "").trim();
    if (!requested) throw new ChipdeckError("InvalidInput", "--path 不能为空");
    let canonical;
    try {
        canonical = realpathSync(requested);
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `网表文件不存在或不可访问（${error.code ?? "unknown"}）：${requested}`);
    }
    if (!statSync(canonical).isFile()) throw new ChipdeckError("InvalidInput", `--path 必须是文件：${requested}`);
    const { detectKicadNetlist, parseKicadNetlist, KICAD_NETLIST_CAPABILITY } = await loadCore();
    if (statSync(canonical).size > KICAD_NETLIST_CAPABILITY.limits.maxBytes) {
        throw new ChipdeckError("InvalidInput", `网表超过解析上限 ${KICAD_NETLIST_CAPABILITY.limits.maxBytes} 字节`);
    }
    const text = readFileSync(canonical, "utf8");
    if (!detectKicadNetlist(text)) {
        throw new ChipdeckError("InvalidInput", "不是可识别的 KiCad 网表（需要 export/components/nets 结构）");
    }
    const context = parseKicadNetlist(text, canonical);
    const errors = context.diagnostics.filter((entry) => entry.severity === "error").length;
    return {
        path: canonical,
        format: KICAD_NETLIST_CAPABILITY.format,
        parserVersion: KICAD_NETLIST_CAPABILITY.parserVersion,
        ok: context.ok,
        components: context.components.length,
        nets: context.nets.length,
        edges: context.edges.length,
        diagnostics: context.diagnostics.length,
        errors,
        warnings: context.diagnostics.length - errors,
    };
}
