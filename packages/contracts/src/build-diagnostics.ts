// AP04.01 构建诊断来源定位：诊断只按显式 producer（operation/plan/step/cwd）与冻结的
// BuildSourceMapping 定位原 manifest 快照；缺生产者或映射时保留 raw/unmapped，不猜主目录、
// 不自动修错文件，也不把两个编译 cwd 的同名相对路径拼到一起。

import { createHash } from "node:crypto";
import { canonicalize, ContractError } from "./json.ts";
import type { ImmutableReference } from "./operations.ts";

export type DiagnosticSeverity = "error" | "warning" | "note";

export interface BuildProducerKey {
    readonly operationId: string;
    readonly planId: string;
    readonly planRevision: number;
    readonly stepId: string;
}

export interface BuildProducer extends BuildProducerKey {
    /** 实际执行该 step 的 cwd；诊断相对路径只在此 cwd 下解释。 */
    readonly cwd: string;
    readonly toolId: string;
    readonly toolVersion?: string;
    readonly inputSnapshotRef: ImmutableReference;
}

export interface BuildSourceEntry {
    /** 编译器/工具报告的相对执行路径，规范化后唯一。 */
    readonly executionPath: string;
    readonly sourceRef: ImmutableReference;
    readonly generatedByStepId?: string;
}

export interface BuildSourceMapping {
    readonly producer: BuildProducerKey;
    readonly cwd: string;
    readonly entryManifestRef: ImmutableReference;
    readonly entries: readonly BuildSourceEntry[];
    readonly digest: string;
}

export interface RawBuildDiagnostic {
    readonly text: string;
    readonly severity: DiagnosticSeverity;
    readonly file?: string;
    readonly line?: number;
    readonly column?: number;
    readonly code?: string;
    readonly producer?: BuildProducerKey;
}

export type DiagnosticUnmappedReason =
    | "missing-producer"
    | "producer-not-found"
    | "invalid-position"
    | "no-source-mapping";

export interface MappedBuildDiagnostic {
    readonly text: string;
    readonly severity: DiagnosticSeverity;
    readonly code?: string;
    readonly status: "mapped" | "unmapped";
    readonly reason?: DiagnosticUnmappedReason;
    readonly producer?: BuildProducerKey;
    readonly producerCwd?: string;
    readonly toolId?: string;
    readonly toolVersion?: string;
    readonly inputSnapshotRef?: ImmutableReference;
    readonly executionPath?: string;
    readonly line?: number;
    readonly column?: number;
    readonly sourceRef?: ImmutableReference;
    readonly mappingRef?: ImmutableReference;
}

const severities: readonly string[] = ["error", "warning", "note"];
const maxTextLength = 65536;
const maxSteps = 128;
const maxEntries = 10000;

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function text(value: unknown, label: string, limit = 4096): string {
    if (typeof value !== "string" || value.length === 0 || value.length > limit) invalid(`${label} must be a bounded non-empty string`);
    return value;
}

function count(value: unknown, label: string): number {
    if (!Number.isSafeInteger(value) || (value as number) < 0) invalid(`${label} must be a non-negative integer`);
    return value as number;
}

function reference(value: unknown, label: string): ImmutableReference {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be a reference`);
    const record = value as Record<string, unknown>;
    const keys = Object.keys(record).sort();
    if (keys.length !== 3 || keys[0] !== "digest" || keys[1] !== "id" || keys[2] !== "version") {
        invalid(`${label} must contain exactly id, version and digest`);
    }
    return Object.freeze({
        id: text(record.id, `${label}.id`),
        version: text(record.version, `${label}.version`),
        digest: text(record.digest, `${label}.digest`),
    });
}

function producerKey(value: unknown, label: string): BuildProducerKey {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be a producer key`);
    const record = value as Record<string, unknown>;
    const keys = Object.keys(record).sort();
    if (keys.length !== 4 || keys.join(",") !== "operationId,planId,planRevision,stepId") {
        invalid(`${label} must contain exactly operationId, planId, planRevision and stepId`);
    }
    return Object.freeze({
        operationId: text(record.operationId, `${label}.operationId`),
        planId: text(record.planId, `${label}.planId`),
        planRevision: count(record.planRevision, `${label}.planRevision`),
        stepId: text(record.stepId, `${label}.stepId`),
    });
}

function producerEntries(value: unknown, label: string): BuildProducer[] {
    if (!Array.isArray(value) || value.length === 0 || value.length > maxSteps) invalid(`${label} must list 1-${maxSteps} producers`);
    return value.map((item, index) => {
        if (item === null || typeof item !== "object" || Array.isArray(item)) invalid(`${label}[${index}] must be a producer`);
        const record = item as Record<string, unknown>;
        const key = producerKey({
            operationId: record.operationId, planId: record.planId, planRevision: record.planRevision, stepId: record.stepId,
        }, `${label}[${index}]`);
        return Object.freeze({
            ...key,
            cwd: text(record.cwd, `${label}[${index}].cwd`),
            toolId: text(record.toolId, `${label}[${index}].toolId`),
            ...(record.toolVersion === undefined ? {} : { toolVersion: text(record.toolVersion, `${label}[${index}].toolVersion`) }),
            inputSnapshotRef: reference(record.inputSnapshotRef, `${label}[${index}].inputSnapshotRef`),
        });
    });
}

function keyOf(value: BuildProducerKey): string {
    return JSON.stringify([value.operationId, value.planId, value.planRevision, value.stepId]);
}

function normalizePath(value: unknown, label: string): string {
    const raw = text(value, label);
    const unified = raw.replace(/\\/g, "/");
    if (unified.startsWith("/") || /^[A-Za-z]:\//.test(unified)) invalid(`${label} must be relative to the producer cwd`);
    const segments = unified.split("/").filter((segment) => segment !== "" && segment !== ".");
    if (segments.length === 0 || segments.some((segment) => segment === "..") || segments.includes("~")) {
        invalid(`${label} must stay inside the producer cwd`);
    }
    return segments.join("/");
}

function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function mappingRef(mapping: BuildSourceMapping): ImmutableReference {
    return Object.freeze({
        id: `${mapping.producer.operationId}/${mapping.producer.stepId}`,
        version: `plan-${mapping.producer.planRevision}`,
        digest: mapping.digest,
    });
}

/** 冻结一个 producer 的源映射。路径按规范化后的相对执行路径唯一，摘要与输入顺序无关。 */
export function publishBuildSourceMapping(input: {
    readonly producer: BuildProducerKey;
    readonly cwd: string;
    readonly entryManifestRef: ImmutableReference;
    readonly entries: readonly BuildSourceEntry[];
}): BuildSourceMapping {
    if (input === null || typeof input !== "object") invalid("build source mapping input is required");
    const producer = producerKey(input.producer, "mapping producer");
    const cwd = text(input.cwd, "mapping cwd");
    const entryManifestRef = reference(input.entryManifestRef, "mapping entryManifestRef");
    if (!Array.isArray(input.entries) || input.entries.length === 0 || input.entries.length > maxEntries) {
        invalid(`mapping entries must list 1-${maxEntries} entries`);
    }
    const paths = new Set<string>();
    const entries = input.entries.map((item, index) => {
        if (item === null || typeof item !== "object" || Array.isArray(item)) invalid(`mapping entries[${index}] must be an entry`);
        const record = item as Record<string, unknown>;
        const executionPath = normalizePath(record.executionPath, `mapping entries[${index}].executionPath`);
        if (paths.has(executionPath)) invalid(`mapping repeats executionPath ${executionPath}`);
        paths.add(executionPath);
        const sourceRef = reference(record.sourceRef, `mapping entries[${index}].sourceRef`);
        if (record.generatedByStepId === undefined) {
            return Object.freeze({ executionPath, sourceRef });
        }
        return Object.freeze({
            executionPath, sourceRef, generatedByStepId: text(record.generatedByStepId, `mapping entries[${index}].generatedByStepId`),
        });
    });
    entries.sort((left, right) => left.executionPath.localeCompare(right.executionPath));
    const base = { producer, cwd, entryManifestRef, entries };
    return Object.freeze({ ...base, digest: digestOf(base) });
}

function validateDiagnostic(value: unknown, index: number): RawBuildDiagnostic {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`diagnostics[${index}] must be an object`);
    const record = value as Record<string, unknown>;
    const textValue = text(record.text, `diagnostics[${index}].text`, maxTextLength);
    if (typeof record.severity !== "string" || !severities.includes(record.severity)) {
        invalid(`diagnostics[${index}].severity is not typed`);
    }
    for (const field of ["line", "column"] as const) {
        if (record[field] !== undefined && (!Number.isSafeInteger(record[field]) || (record[field] as number) < 1)) {
            invalid(`diagnostics[${index}].${field} must be a positive integer`);
        }
    }
    return {
        text: textValue,
        severity: record.severity as DiagnosticSeverity,
        ...(record.file === undefined ? {} : { file: text(record.file, `diagnostics[${index}].file`) }),
        ...(record.line === undefined ? {} : { line: record.line as number }),
        ...(record.column === undefined ? {} : { column: record.column as number }),
        ...(record.code === undefined ? {} : { code: text(record.code, `diagnostics[${index}].code`) }),
        ...(record.producer === undefined ? {} : { producer: producerKey(record.producer, `diagnostics[${index}].producer`) }),
    };
}

/** 只按显式 producer 解析诊断；任何缺口都保留 raw 文本并标记 unmapped。 */
export function mapBuildDiagnostics(input: {
    readonly producers: readonly BuildProducer[];
    readonly mappings: readonly BuildSourceMapping[];
    readonly diagnostics: readonly RawBuildDiagnostic[];
}): readonly MappedBuildDiagnostic[] {
    if (input === null || typeof input !== "object") invalid("build diagnostics input is required");
    const producers = producerEntries(input.producers, "producers");
    const producerByKey = new Map<string, BuildProducer>();
    for (const producer of producers) {
        if (producerByKey.has(keyOf(producer))) invalid(`producer ${keyOf(producer)} is duplicated`);
        producerByKey.set(keyOf(producer), producer);
    }
    if (!Array.isArray(input.mappings) || input.mappings.length > maxSteps) invalid(`mappings must list 0-${maxSteps} mappings`);
    const mappingByKey = new Map<string, BuildSourceMapping>();
    for (const [index, mapping] of input.mappings.entries()) {
        if (mapping === null || typeof mapping !== "object" || Array.isArray(mapping)) invalid(`mappings[${index}] must be a mapping`);
        const producer = producerKey(mapping.producer, `mappings[${index}].producer`);
        const key = keyOf(producer);
        const declared = producerByKey.get(key);
        if (declared === undefined) invalid(`mappings[] references an unknown producer`);
        if (mapping.cwd !== declared.cwd) invalid(`mappings[] cwd does not match its producer cwd`);
        const normalized = publishBuildSourceMapping({
            producer, cwd: mapping.cwd, entryManifestRef: mapping.entryManifestRef, entries: mapping.entries,
        });
        if (normalized.digest !== mapping.digest) invalid(`mappings[] digest does not match its content`);
        if (mappingByKey.has(key)) invalid(`mappings[] duplicates producer `);
        mappingByKey.set(key, normalized);
    }
    if (!Array.isArray(input.diagnostics)) invalid("diagnostics must be a list");
    return Object.freeze(input.diagnostics.map((raw, index) => {
        const diagnostic = validateDiagnostic(raw, index);
        const base = { text: diagnostic.text, severity: diagnostic.severity, ...(diagnostic.code === undefined ? {} : { code: diagnostic.code }) };
        if (diagnostic.producer === undefined) {
            return Object.freeze({ ...base, status: "unmapped" as const, reason: "missing-producer" as const });
        }
        const producer = producerByKey.get(keyOf(diagnostic.producer));
        if (producer === undefined) {
            return Object.freeze({ ...base, producer: diagnostic.producer, status: "unmapped" as const, reason: "producer-not-found" as const });
        }
        const evidence = {
            producer: diagnostic.producer,
            producerCwd: producer.cwd,
            toolId: producer.toolId,
            ...(producer.toolVersion === undefined ? {} : { toolVersion: producer.toolVersion }),
            inputSnapshotRef: producer.inputSnapshotRef,
        };
        if (diagnostic.file === undefined) {
            return Object.freeze({ ...base, ...evidence, status: "unmapped" as const, reason: "invalid-position" as const });
        }
        let executionPath: string;
        try {
            executionPath = normalizePath(diagnostic.file, "diagnostic file");
        } catch {
            return Object.freeze({ ...base, ...evidence, status: "unmapped" as const, reason: "invalid-position" as const });
        }
        const mapping = mappingByKey.get(keyOf(diagnostic.producer));
        const entry = mapping?.entries.find((item) => item.executionPath === executionPath);
        if (mapping === undefined || entry === undefined) {
            return Object.freeze({
                ...base, ...evidence, executionPath,
                ...(diagnostic.line === undefined ? {} : { line: diagnostic.line }),
                ...(diagnostic.column === undefined ? {} : { column: diagnostic.column }),
                status: "unmapped" as const, reason: "no-source-mapping" as const,
            });
        }
        return Object.freeze({
            ...base, ...evidence, executionPath,
            ...(diagnostic.line === undefined ? {} : { line: diagnostic.line }),
            ...(diagnostic.column === undefined ? {} : { column: diagnostic.column }),
            sourceRef: entry.sourceRef,
            mappingRef: mappingRef(mapping),
            status: "mapped" as const,
        });
    }));
}
