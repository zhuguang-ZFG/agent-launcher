// One local inspection of an immutable byte snapshot. The caller owns file
// access and never needs to expose a physical path in the summary.
import { createHash } from "node:crypto";
import { inspectHardwareSource, type HardwareContext } from "./context.ts";
import { CIRCUIT_FUNCTION_RULE_VERSION, deriveCircuitFunctionCandidates } from "./function-patterns.ts";
import { KICAD_NETLIST_CAPABILITY, detectKicadNetlist } from "./parsers/kicad.ts";
import { KICAD_SCHEMATIC_CAPABILITY } from "./parsers/kicad-schematic.ts";
import { HardwareSourceRegistry } from "./sources.ts";

export const INSPECTION_INPUT_LIMIT = Math.max(KICAD_NETLIST_CAPABILITY.limits.maxBytes,
    KICAD_SCHEMATIC_CAPABILITY.limits.maxBytes);
// Leave room for escaping the JSON string and for the project_read envelope.
export const INSPECTION_SUMMARY_LIMIT = 24 * 1024;

export function isKicadSource(text: string, fileName: string): boolean {
    return /\.(?:kicad_sch|net)$/iu.test(fileName) || /^\s*\(\s*(?:kicad_sch|export)\b/u.test(text);
}

function counts(context: HardwareContext) {
    const errors = context.diagnostics.filter((entry) => entry.severity === "error").length;
    const warnings = context.diagnostics.length - errors;
    const unresolvedSheets = (context.childSheets ?? []).filter((sheet) => sheet.status !== "confirmed").length;
    const unknownComponents = context.components.filter((component) => component.status === "unknown").length;
    const partialComponents = context.components.filter((component) => component.status === "partial").length;
    const unknownPins = (context.pins ?? []).filter((pin) => pin.status === "unknown").length;
    const partialPins = (context.pins ?? []).filter((pin) => pin.status === "partial").length;
    const incomplete = errors > 0 || warnings > 0 || unresolvedSheets > 0 ||
        unknownComponents > 0 || partialComponents > 0 || unknownPins > 0 || partialPins > 0;
    return {
        ok: context.status === "parsed",
        completeness: context.status === "failed" ? "failed" : incomplete ? "partial" : "complete",
        components: context.components.length,
        pins: context.pins?.length ?? null,
        nets: context.nets.length,
        edges: context.edges.length,
        childSheets: context.childSheets?.length ?? 0,
        unresolvedChildSheets: unresolvedSheets,
        unknownComponents, partialComponents, unknownPins, partialPins,
        diagnostics: context.diagnostics.length,
        errors, warnings,
        diagnosticCodes: [...new Set(context.diagnostics.map((entry) => entry.code))].sort(),
    };
}

function projectEvidence(context: HardwareContext, ids: Set<string>) {
    return [...context.components, ...context.pins ?? [], ...context.nets]
        .filter(row => ids.has(row.source.objectId))
        .map(row => ({ file: row.source.file, line: row.source.line, objectId: row.source.objectId,
            ...("sheetPath" in row.source && { sheetPath: row.source.sheetPath }),
            ...("ref" in row && { ref: row.ref }), ...("number" in row && { pin: row.number }),
            ...("name" in row && { name: row.name }) }));
}

export function inspectKicadBytes(content: Uint8Array, fileName: string) {
    if (content.length > INSPECTION_INPUT_LIMIT) return;
    const text = new TextDecoder("utf-8", { fatal: true }).decode(content);
    const capability = /^\s*\(\s*kicad_sch\b/u.test(text) ? KICAD_SCHEMATIC_CAPABILITY
        : detectKicadNetlist(text) ? KICAD_NETLIST_CAPABILITY : undefined;
    if (!capability) return;
    const { format, parserVersion } = capability;
    const sourceDigest = createHash("sha256").update(content).digest("hex");
    const source = new HardwareSourceRegistry().register({
        sourceId: "inspection-" + sourceDigest, contentDigest: sourceDigest, format, parserVersion,
        project: "ephemeral", target: "unknown", boardRevision: "unknown",
        scope: { kind: "root-local", rootId: "ephemeral", principalIdentity: "local-inspection" },
    }, new Date().toISOString());
    const { context, sheet } = inspectHardwareSource({ source, content, fileName, revision: 1 });
    const candidates = deriveCircuitFunctionCandidates(context);
    const summary = {
        sourceDigest, sizeBytes: content.length, format, parserVersion, sheet,
        contextDigest: context.digest, revision: context.revision, ...counts(context),
        functions: { scope: "ephemeral", ruleVersion: CIRCUIT_FUNCTION_RULE_VERSION,
            status: context.status === "failed" ? "parse-failed" : !context.pins ? "unsupported" : "unknown",
            candidates: [] as typeof candidates, evidence: [] as ReturnType<typeof projectEvidence>, truncated: false },
    };
    if (Buffer.byteLength(JSON.stringify(summary)) > INSPECTION_SUMMARY_LIMIT) return;
    // Only accept a prefix with complete provenance. Never split UTF-8 or
    // leave a reference pointing to evidence that did not fit the budget.
    const ids = new Set<string>();
    for (const candidate of candidates) {
        for (const id of [...candidate.componentRefs, ...candidate.pinRefs, ...candidate.netRefs]) ids.add(id);
        const functions = { ...summary.functions, status: "candidates",
            candidates: [...summary.functions.candidates, candidate], evidence: projectEvidence(context, ids) };
        if (functions.evidence.length !== ids.size ||
            Buffer.byteLength(JSON.stringify({ ...summary, functions })) > INSPECTION_SUMMARY_LIMIT) {
            summary.functions.truncated = true;
            break;
        }
        summary.functions = functions;
    }
    return { summary, context };
}
