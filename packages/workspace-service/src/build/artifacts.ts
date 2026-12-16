import {
    deepFreeze,
    expectPinnedString,
    expectRecord,
    expectSha256,
    fail,
    isRecord,
    sha256Hex,
} from "./common.ts";

export interface ArtifactExpectation {
    readonly relativePath: string;
    readonly sha256: string;
    readonly byteLength: number;
    readonly producingStep: string;
}

export interface ObservedArtifact {
    readonly relativePath: string;
    /** When present=false, sha256/byteLength may be omitted. */
    readonly present: boolean;
    readonly sha256?: string;
    readonly byteLength?: number;
    readonly producingStep?: string;
    /** Optional raw bytes for digest verification; when provided, sha256 is computed. */
    readonly bytes?: Uint8Array;
}

export type ArtifactIssueKind = "missing" | "extra" | "stale" | "escape" | "invalid";

export interface ArtifactIssue {
    readonly kind: ArtifactIssueKind;
    readonly relativePath: string;
    readonly message: string;
    readonly expected?: {
        readonly sha256: string;
        readonly byteLength: number;
        readonly producingStep: string;
    };
    readonly observed?: {
        readonly sha256?: string;
        readonly byteLength?: number;
        readonly producingStep?: string;
    };
}

export interface ArtifactAttestationReport {
    readonly ok: boolean;
    readonly ownedOutputDir: string;
    readonly issues: readonly ArtifactIssue[];
    readonly checked: readonly string[];
    readonly missing: readonly string[];
    readonly extra: readonly string[];
    readonly stale: readonly string[];
    readonly escaped: readonly string[];
}

function normalizeRelativePath(value: unknown, field: string): string {
    if (typeof value !== "string") fail("invalid_type", field, `${field} must be a string`);
    if (value.length === 0) fail("invalid_path", field, `${field} must not be empty`);
    if (value.length > 4096) fail("too_long", field, `${field} is too long`);
    if (value.trim() !== value) fail("invalid_path", field, `${field} must not have surrounding whitespace`);
    if (/[\u0000-\u001f\u007f]/u.test(value)) fail("control_chars", field, `${field} must not contain control characters`);
    if (value.startsWith("/") || value.startsWith("\\") || /^[A-Za-z]:/u.test(value) || value.startsWith("//")) {
        fail("path_escape", field, `${field} must be a relative path inside the owned output dir`);
    }
    const normalized = value.replace(/\\/gu, "/");
    const segments = normalized.split("/");
    if (segments.some((seg) => seg.length === 0 || seg === "." || seg === "..")) {
        fail("path_escape", field, `${field} must not contain empty, dot, or dotdot segments`);
    }
    // disallow NTFS alternate data streams / trailing dots-spaces on windows-hostile names
    if (segments.some((seg) => /[:*?"<>|]/u.test(seg) || seg.endsWith(".") || seg.endsWith(" "))) {
        fail("invalid_path", field, `${field} contains an invalid path segment`);
    }
    return segments.join("/");
}

function validateExpectation(input: unknown, index: number): ArtifactExpectation {
    const field = `expectedArtifacts[${index}]`;
    const record = expectRecord(input, field);
    return deepFreeze({
        relativePath: normalizeRelativePath(record.relativePath, `${field}.relativePath`),
        sha256: expectSha256(record.sha256, `${field}.sha256`),
        byteLength: expectByteLength(record.byteLength, `${field}.byteLength`),
        producingStep: expectPinnedString(record.producingStep, `${field}.producingStep`, { maxLength: 128 }),
    });
}

function expectByteLength(value: unknown, field: string): number {
    if (typeof value !== "number" || !Number.isInteger(value) || value < 0 || value > Number.MAX_SAFE_INTEGER) {
        fail("invalid_byte_length", field, `${field} must be a non-negative integer`);
    }
    return value;
}

function normalizeObserved(input: unknown, index: number): ObservedArtifact | { escape: ArtifactIssue } {
    const field = `observedArtifacts[${index}]`;
    if (!isRecord(input)) fail("invalid_type", field, `${field} must be an object`);
    let relativePath: string;
    try {
        relativePath = normalizeRelativePath(input.relativePath, `${field}.relativePath`);
    } catch (error) {
        const raw = typeof input.relativePath === "string" ? input.relativePath : "<invalid>";
        const message = error instanceof Error ? error.message : "invalid path";
        return {
            escape: {
                kind: "escape",
                relativePath: raw,
                message,
            },
        };
    }
    const present = input.present;
    if (typeof present !== "boolean") fail("invalid_type", `${field}.present`, `${field}.present must be a boolean`);
    const bytes = input.bytes instanceof Uint8Array ? input.bytes : undefined;
    const sha256 = input.sha256 === undefined ? undefined : expectSha256(input.sha256, `${field}.sha256`);
    const byteLength = input.byteLength === undefined ? undefined : expectByteLength(input.byteLength, `${field}.byteLength`);
    const producingStep = input.producingStep === undefined
        ? undefined
        : expectPinnedString(input.producingStep, `${field}.producingStep`, { maxLength: 128 });
    return { relativePath, present, ...(sha256 ? { sha256 } : {}), ...(byteLength !== undefined ? { byteLength } : {}),
        ...(producingStep ? { producingStep } : {}), ...(bytes ? { bytes } : {}) };
}

export function attestArtifacts(
    ownedOutputDir: string,
    expectedArtifacts: readonly unknown[],
    observedArtifacts: readonly unknown[],
): ArtifactAttestationReport {
    const outDir = expectPinnedString(ownedOutputDir, "ownedOutputDir", { maxLength: 4096 });
    if (!Array.isArray(expectedArtifacts)) fail("invalid_type", "expectedArtifacts", "expectedArtifacts must be an array");
    if (!Array.isArray(observedArtifacts)) fail("invalid_type", "observedArtifacts", "observedArtifacts must be an array");

    const expected = expectedArtifacts.map((item, index) => validateExpectation(item, index));
    const expectedByPath = new Map<string, ArtifactExpectation>();
    for (const item of expected) {
        if (expectedByPath.has(item.relativePath)) {
            fail("duplicate_expected", "expectedArtifacts", `duplicate expected artifact path: ${item.relativePath}`);
        }
        expectedByPath.set(item.relativePath, item);
    }

    const issues: ArtifactIssue[] = [];
    const seenObserved = new Set<string>();
    const extra: string[] = [];
    const stale: string[] = [];
    const escaped: string[] = [];
    const checked: string[] = [];

    for (let i = 0; i < observedArtifacts.length; i++) {
        const normalized = normalizeObserved(observedArtifacts[i], i);
        if ("escape" in normalized) {
            issues.push(normalized.escape);
            escaped.push(normalized.escape.relativePath);
            continue;
        }
        const obs = normalized;
        if (seenObserved.has(obs.relativePath)) {
            issues.push({ kind: "invalid", relativePath: obs.relativePath, message: "duplicate observed artifact path" });
            continue;
        }
        seenObserved.add(obs.relativePath);

        const exp = expectedByPath.get(obs.relativePath);
        if (!exp) {
            extra.push(obs.relativePath);
            issues.push({ kind: "extra", relativePath: obs.relativePath, message: "artifact is not part of the expected manifest" });
            continue;
        }
        if (!obs.present) {
            // Missing reported in the missing pass below? No: it was observed as not present.
            issues.push({
                kind: "missing",
                relativePath: obs.relativePath,
                message: "artifact was expected but is not present",
                expected: { sha256: exp.sha256, byteLength: exp.byteLength, producingStep: exp.producingStep },
            });
            continue;
        }

        const actualDigest = obs.bytes ? sha256Hex(obs.bytes) : obs.sha256;
        const actualLength = obs.bytes ? obs.bytes.byteLength : obs.byteLength;
        if (actualDigest === undefined || actualLength === undefined) {
            issues.push({
                kind: "invalid",
                relativePath: obs.relativePath,
                message: "present artifact must include sha256+byteLength or bytes",
                expected: { sha256: exp.sha256, byteLength: exp.byteLength, producingStep: exp.producingStep },
            });
            continue;
        }
        checked.push(obs.relativePath);
        const staleReasons: string[] = [];
        if (actualDigest !== exp.sha256) staleReasons.push("sha256 mismatch");
        if (actualLength !== exp.byteLength) staleReasons.push("byteLength mismatch");
        if (obs.producingStep !== undefined && obs.producingStep !== exp.producingStep) {
            staleReasons.push("producingStep mismatch");
        }
        if (staleReasons.length > 0) {
            stale.push(obs.relativePath);
            issues.push({
                kind: "stale",
                relativePath: obs.relativePath,
                message: `artifact provenance mismatch: ${staleReasons.join(", ")}`,
                expected: { sha256: exp.sha256, byteLength: exp.byteLength, producingStep: exp.producingStep },
                observed: { sha256: actualDigest, byteLength: actualLength, ...(obs.producingStep ? { producingStep: obs.producingStep } : {}) },
            });
        }
    }

    const missing: string[] = [];
    for (const item of expected) {
        if (!seenObserved.has(item.relativePath)) {
            missing.push(item.relativePath);
            issues.push({
                kind: "missing",
                relativePath: item.relativePath,
                message: "artifact was expected but is missing",
                expected: { sha256: item.sha256, byteLength: item.byteLength, producingStep: item.producingStep },
            });
        }
    }

    const sort = (arr: string[]) => [...arr].sort((a, b) => a < b ? -1 : a > b ? 1 : 0);
    const report: ArtifactAttestationReport = {
        ok: issues.length === 0,
        ownedOutputDir: outDir,
        issues: deepFreeze(issues),
        checked: deepFreeze(sort(checked)),
        missing: deepFreeze(sort(missing)),
        extra: deepFreeze(sort(extra)),
        stale: deepFreeze(sort(stale)),
        escaped: deepFreeze(sort(escaped)),
    };
    return deepFreeze(report);
}
