import { createHash } from "node:crypto";

export type Esp32Chip =
	| "esp32"
	| "esp32s2"
	| "esp32s3"
	| "esp32c2"
	| "esp32c3"
	| "esp32c6"
	| "esp32h2"
	| "esp32p4";

export interface Esp32FlashSegmentInput {
	/** Inert label only (never a filesystem path). */
	path?: string;
	offset: number;
	sha256: string;
	byteLength: number;
	/** Optional bytes for local validation; never required for planning. */
	bytes?: Uint8Array;
}

export interface Esp32FlashPlanInput {
	chip: Esp32Chip | string;
	mac: string;
	/** Preflight-verified serial endpoint, e.g. COM8 or /dev/ttyUSB0 (never a MAC locator). */
	port: string;
	flashSizeBytes: number;
	flashMode?: string;
	flashFreq?: string;
	flashSizeLabel?: string;
	/** Byte alignment for segment offsets. Defaults to 0x1000. */
	alignment?: number;
	segments: Esp32FlashSegmentInput[];
	/** Required for non-dry-run write plans. */
	backupDigest?: string;
	dryRun?: boolean;
}

export interface Esp32PlannedSegment {
	path: string | null;
	offset: number;
	offsetHex: string;
	sha256: string;
	byteLength: number;
}

export interface Esp32FlashPlan {
	kind: "esp32-flash-plan";
	chip: Esp32Chip;
	mac: string;
	port: string;
	flashSizeBytes: number;
	flashMode: string;
	flashFreq: string;
	flashSizeLabel: string;
	alignment: number;
	dryRun: boolean;
	backupDigest: string | null;
	segments: Esp32PlannedSegment[];
	flashPlanDigest: string;
	argv: {
		writeFlash: string[];
		verifyFlash: string[];
		reset: string[];
	};
}

export interface Esp32ReadbackSegment {
	offset: number;
	bytes: Uint8Array;
}

export interface Esp32ReadbackInput {
	segments: Esp32ReadbackSegment[];
}

export type Esp32VerifyStatus = "matched" | "mismatch" | "missing" | "length-mismatch";

export interface Esp32VerifySegmentResult {
	offset: number;
	offsetHex: string;
	expectedSha256: string;
	expectedByteLength: number;
	actualSha256: string | null;
	actualByteLength: number | null;
	status: Esp32VerifyStatus;
}

export interface Esp32VerifyResult {
	kind: "esp32-verify-result";
	flashPlanDigest: string;
	ok: boolean;
	segments: Esp32VerifySegmentResult[];
	evidenceDigest: string;
}

export interface Esp32RestorePlanInput {
	chip: Esp32Chip | string;
	mac: string;
	/** Preflight-verified serial endpoint, e.g. COM8 or /dev/ttyUSB0. */
	port: string;
	flashSizeBytes: number;
	flashMode?: string;
	flashFreq?: string;
	flashSizeLabel?: string;
	backupDigest: string;
	/** Inert label only. */
	backupPathLabel: string;
	byteLength: number;
	dryRun?: boolean;
}

export interface Esp32RestorePlan {
	kind: "esp32-restore-plan";
	chip: Esp32Chip;
	mac: string;
	port: string;
	flashSizeBytes: number;
	flashMode: string;
	flashFreq: string;
	flashSizeLabel: string;
	dryRun: boolean;
	backupDigest: string;
	backupPathLabel: string;
	offset: 0;
	byteLength: number;
	flashPlanDigest: string;
	argv: {
		writeFlash: string[];
		verifyFlash: string[];
		reset: string[];
	};
}

export class Esp32FlashPlanError extends Error {
	readonly code: string;

	constructor(code: string, message: string) {
		super(message);
		this.name = "Esp32FlashPlanError";
		this.code = code;
	}
}

const KNOWN_CHIPS: readonly Esp32Chip[] = [
	"esp32",
	"esp32s2",
	"esp32s3",
	"esp32c2",
	"esp32c3",
	"esp32c6",
	"esp32h2",
	"esp32p4",
];

const MAC_RE = /^(?:[0-9a-fA-F]{2}([-:]))(?:[0-9a-fA-F]{2}\1){4}[0-9a-fA-F]{2}$/;
const DIGEST_RE = /^[a-f0-9]{64}$/;
const HEX_OFFSET_RE = /^0x[0-9a-f]+$/;
const SAFE_LABEL_RE = /^[A-Za-z0-9._+-]{1,128}$/;
const SECRETISH_RE = /(secret|token|password|passwd|api[_-]?key|bearer|private[_-]?key|authorization)/i;

function fail(code: string, message: string): never {
	throw new Esp32FlashPlanError(code, message);
}

function isObject(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function sha256Hex(bytes: Uint8Array): string {
	return createHash("sha256").update(bytes).digest("hex");
}

function stableDigest(value: unknown): string {
	return sha256Hex(new TextEncoder().encode(stableStringify(value)));
}

function stableStringify(value: unknown): string {
	if (value === null) return "null";
	if (typeof value === "boolean") return value ? "true" : "false";
	if (typeof value === "number") {
		if (!Number.isFinite(value)) fail("INVALID_NUMBER", "Non-finite number in digest payload");
		return Object.is(value, -0) ? "0" : JSON.stringify(value);
	}
	if (typeof value === "string") return JSON.stringify(value);
	if (Array.isArray(value)) return `[${value.map((item) => stableStringify(item)).join(",")}]`;
	if (isObject(value)) {
		const keys = Object.keys(value).sort();
		return `{${keys.map((key) => `${JSON.stringify(key)}:${stableStringify(value[key])}`).join(",")}}`;
	}
	fail("INVALID_DIGEST_VALUE", `Unsupported digest value type: ${typeof value}`);
}

function normalizeChip(value: unknown): Esp32Chip {
	if (typeof value !== "string" || value.trim() === "") {
		fail("INVALID_CHIP", "chip must be a non-empty string");
	}
	const normalized = value.trim().toLowerCase();
	if (!KNOWN_CHIPS.includes(normalized as Esp32Chip)) {
		fail("INVALID_CHIP", `Unsupported chip: ${value}`);
	}
	return normalized as Esp32Chip;
}

function normalizeMac(value: unknown): string {
	if (typeof value !== "string" || !MAC_RE.test(value)) {
		fail("INVALID_MAC", "mac must be a colon- or dash-separated hex MAC");
	}
	return value.toLowerCase().replace(/-/g, ":");
}

function normalizePort(value: unknown): string {
	if (typeof value !== "string" || !/^(?:com[0-9]{1,3}|\/dev\/tty[A-Za-z0-9_.-]{1,64})$/i.test(value)) {
		fail("INVALID_PORT", "port must be a verified serial endpoint such as COM8 or /dev/ttyUSB0");
	}
	return /^com/iu.test(value) ? value.toUpperCase() : value;
}

function normalizeFlashSizeBytes(value: unknown): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value <= 0) {
		fail("INVALID_FLASH_SIZE", "flashSizeBytes must be a positive integer");
	}
	if (value > 0x100000000) {
		fail("INVALID_FLASH_SIZE", "flashSizeBytes exceeds 4GiB limit");
	}
	return value;
}

function normalizeAlignment(value: unknown): number {
	if (value === undefined) return 0x1000;
	if (typeof value !== "number" || !Number.isInteger(value) || value <= 0) {
		fail("INVALID_ALIGNMENT", "alignment must be a positive integer");
	}
	if ((value & (value - 1)) !== 0) {
		fail("INVALID_ALIGNMENT", "alignment must be a power of two");
	}
	return value;
}

function normalizeDigest(value: unknown, field: string, code: string): string {
	if (typeof value !== "string" || !DIGEST_RE.test(value)) {
		fail(code, `${field} must be a lowercase hex sha256 digest`);
	}
	return value;
}

function normalizePathLabel(value: unknown): string | null {
	if (value === undefined || value === null) return null;
	if (typeof value !== "string" || value.trim() === "") {
		fail("INVALID_PATH_LABEL", "path label must be a non-empty string when provided");
	}
	const label = value.trim();
	if (label.includes("/") || label.includes("\\") || label.includes("..") || label.includes("\0")) {
		fail("INVALID_PATH_LABEL", "path must be an inert label, not a relative/absolute path");
	}
	if (!SAFE_LABEL_RE.test(label)) {
		fail("INVALID_PATH_LABEL", "path label contains unsupported characters");
	}
	if (SECRETISH_RE.test(label)) {
		fail("INVALID_PATH_LABEL", "path label looks secret-like");
	}
	return label;
}

function normalizeRequiredPathLabel(value: unknown, field: string): string {
	const label = normalizePathLabel(value);
	if (label === null) fail("INVALID_PATH_LABEL", `${field} is required`);
	return label;
}

function normalizeOffset(value: unknown): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value < 0) {
		fail("INVALID_OFFSET", "offset must be a non-negative integer");
	}
	return value;
}

function normalizeByteLength(value: unknown): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value <= 0) {
		fail("INVALID_BYTE_LENGTH", "byteLength must be a positive integer");
	}
	return value;
}

function normalizeFlashMode(value: unknown): string {
	if (value === undefined) return "keep";
	if (typeof value !== "string" || !/^[A-Za-z0-9_.-]{1,32}$/.test(value)) {
		fail("INVALID_FLASH_MODE", "flashMode must be a simple token");
	}
	return value;
}

function normalizeFlashFreq(value: unknown): string {
	if (value === undefined) return "keep";
	if (typeof value !== "string" || !/^[A-Za-z0-9_.-]{1,32}$/.test(value)) {
		fail("INVALID_FLASH_FREQ", "flashFreq must be a simple token");
	}
	return value;
}

function normalizeFlashSizeLabel(value: unknown, flashSizeBytes: number): string {
	if (value === undefined) return `${flashSizeBytes}`;
	if (typeof value !== "string" || !/^[A-Za-z0-9_.-]{1,32}$/.test(value)) {
		fail("INVALID_FLASH_SIZE_LABEL", "flashSizeLabel must be a simple token");
	}
	return value;
}

function toHexOffset(offset: number): string {
	return `0x${offset.toString(16)}`;
}

function normalizeSegment(input: unknown, index: number): Esp32PlannedSegment & { bytes?: Uint8Array } {
	if (!isObject(input)) fail("INVALID_SEGMENT", `segment ${index} must be an object`);
	const offset = normalizeOffset(input.offset);
	const byteLength = normalizeByteLength(input.byteLength);
	const digest = normalizeDigest(input.sha256, `segments[${index}].sha256`, "INVALID_SEGMENT_DIGEST");
	const path = normalizePathLabel(input.path);

	let bytes: Uint8Array | undefined;
	if (input.bytes !== undefined) {
		if (!(input.bytes instanceof Uint8Array)) {
			fail("INVALID_SEGMENT_BYTES", `segments[${index}].bytes must be a Uint8Array`);
		}
		bytes = input.bytes;
		if (bytes.byteLength !== byteLength) {
			fail("SEGMENT_LENGTH_MISMATCH", `segments[${index}].byteLength does not match bytes`);
		}
		const actual = sha256Hex(bytes);
		if (actual !== digest) {
			fail("SEGMENT_DIGEST_MISMATCH", `segments[${index}].sha256 does not match bytes`);
		}
	}

	return {
		path,
		offset,
		offsetHex: toHexOffset(offset),
		sha256: digest,
		byteLength,
		...(bytes ? { bytes } : {}),
	};
}

function validateSegmentBounds(
	segments: readonly Esp32PlannedSegment[],
	flashSizeBytes: number,
	alignment: number,
): void {
	const sorted = [...segments].sort((a, b) => a.offset - b.offset || a.byteLength - b.byteLength || a.sha256.localeCompare(b.sha256));
	for (const segment of sorted) {
		if (segment.offset % alignment !== 0) {
			fail("UNALIGNED_OFFSET", `offset ${segment.offsetHex} is not aligned to 0x${alignment.toString(16)}`);
		}
		const end = segment.offset + segment.byteLength;
		if (end > flashSizeBytes) {
			fail("SEGMENT_OUT_OF_RANGE", `segment ${segment.offsetHex} exceeds flash size`);
		}
	}
	for (let i = 1; i < sorted.length; i++) {
		const prev = sorted[i - 1];
		const cur = sorted[i];
		const prevEnd = prev.offset + prev.byteLength;
		if (cur.offset < prevEnd) {
			fail("SEGMENT_OVERLAP", `segment ${cur.offsetHex} overlaps ${prev.offsetHex}`);
		}
	}
}

function buildWriteArgv(plan: {
	chip: Esp32Chip;
	port: string;
	flashMode: string;
	flashFreq: string;
	flashSizeLabel: string;
	segments: readonly Esp32PlannedSegment[];
}): string[] {
	const argv = [
		"--chip",
		plan.chip,
		"--port",
		plan.port,
		"write_flash",
		"--flash_mode",
		plan.flashMode,
		"--flash_freq",
		plan.flashFreq,
		"--flash_size",
		plan.flashSizeLabel,
	];
	for (const segment of [...plan.segments].sort((a, b) => a.offset - b.offset)) {
		argv.push(segment.offsetHex, segment.path ?? "<image>");
	}
	return argv;
}

function buildVerifyArgv(plan: {
	chip: Esp32Chip;
	port: string;
	flashMode: string;
	flashFreq: string;
	flashSizeLabel: string;
	segments: readonly Esp32PlannedSegment[];
}): string[] {
	const argv = [
		"--chip",
		plan.chip,
		"--port",
		plan.port,
		"verify_flash",
		"--flash_mode",
		plan.flashMode,
		"--flash_freq",
		plan.flashFreq,
		"--flash_size",
		plan.flashSizeLabel,
	];
	for (const segment of [...plan.segments].sort((a, b) => a.offset - b.offset)) {
		argv.push(segment.offsetHex, segment.path ?? "<image>");
	}
	return argv;
}

function buildResetArgv(chip: Esp32Chip, port: string): string[] {
	return ["--chip", chip, "--port", port, "reset"];
}

function planDigestPayload(plan: {
	kind: string;
	chip: string;
	mac: string;
	port: string;
	flashSizeBytes: number;
	flashMode: string;
	flashFreq: string;
	flashSizeLabel: string;
	alignment?: number;
	dryRun: boolean;
	backupDigest: string | null;
	segments: readonly Esp32PlannedSegment[];
	argv: { writeFlash: readonly string[]; verifyFlash: readonly string[]; reset: readonly string[] };
}) {
	return {
		kind: plan.kind,
		chip: plan.chip,
		mac: plan.mac,
		port: plan.port,
		flashSizeBytes: plan.flashSizeBytes,
		flashMode: plan.flashMode,
		flashFreq: plan.flashFreq,
		flashSizeLabel: plan.flashSizeLabel,
		...(plan.alignment !== undefined ? { alignment: plan.alignment } : {}),
		dryRun: plan.dryRun,
		backupDigest: plan.backupDigest,
		segments: plan.segments.map((segment) => ({
			path: segment.path,
			offset: segment.offset,
			offsetHex: segment.offsetHex,
			sha256: segment.sha256,
			byteLength: segment.byteLength,
		})),
		argv: {
			writeFlash: [...plan.argv.writeFlash],
			verifyFlash: [...plan.argv.verifyFlash],
			reset: [...plan.argv.reset],
		},
	};
}

export function planEsp32Flash(input: Esp32FlashPlanInput): Esp32FlashPlan {
	if (!isObject(input)) fail("INVALID_INPUT", "input must be an object");
	const chip = normalizeChip(input.chip);
	const mac = normalizeMac(input.mac);
	const port = normalizePort(input.port);
	const flashSizeBytes = normalizeFlashSizeBytes(input.flashSizeBytes);
	const alignment = normalizeAlignment(input.alignment);
	const flashMode = normalizeFlashMode(input.flashMode);
	const flashFreq = normalizeFlashFreq(input.flashFreq);
	const flashSizeLabel = normalizeFlashSizeLabel(input.flashSizeLabel, flashSizeBytes);
	const dryRun = input.dryRun === true;
	const backupDigest = input.backupDigest === undefined
		? null
		: normalizeDigest(input.backupDigest, "backupDigest", "INVALID_BACKUP_DIGEST");

	if (!dryRun && backupDigest === null) {
		fail("BACKUP_DIGEST_REQUIRED", "backupDigest is required for non-dry-run flash plans");
	}
	if (!Array.isArray(input.segments) || input.segments.length === 0) {
		fail("INVALID_SEGMENTS", "segments must be a non-empty array");
	}

	const segments = input.segments
		.map((segment, index) => normalizeSegment(segment, index))
		.map(({ bytes: _bytes, ...segment }) => segment)
		.sort((a, b) => a.offset - b.offset || a.byteLength - b.byteLength || a.sha256.localeCompare(b.sha256) || (a.path ?? "").localeCompare(b.path ?? ""));

	validateSegmentBounds(segments, flashSizeBytes, alignment);

	const argv = {
		writeFlash: buildWriteArgv({ chip, port, flashMode, flashFreq, flashSizeLabel, segments }),
		verifyFlash: buildVerifyArgv({ chip, port, flashMode, flashFreq, flashSizeLabel, segments }),
		reset: buildResetArgv(chip, port),
	};

	const flashPlanDigest = stableDigest(planDigestPayload({
		kind: "esp32-flash-plan",
		chip,
		mac,
		port,
		flashSizeBytes,
		flashMode,
		flashFreq,
		flashSizeLabel,
		alignment,
		dryRun,
		backupDigest,
		segments,
		argv,
	}));

	return {
		kind: "esp32-flash-plan",
		chip,
		mac,
		port,
		flashSizeBytes,
		flashMode,
		flashFreq,
		flashSizeLabel,
		alignment,
		dryRun,
		backupDigest,
		segments,
		flashPlanDigest,
		argv,
	};
}

function normalizeReadbackSegments(input: unknown): Map<number, Uint8Array> {
	if (!isObject(input) || !Array.isArray(input.segments)) {
		fail("INVALID_READBACK", "readback must be an object with a segments array");
	}
	const out = new Map<number, Uint8Array>();
	for (let i = 0; i < input.segments.length; i++) {
		const entry = input.segments[i];
		if (!isObject(entry)) fail("INVALID_READBACK_SEGMENT", `readback segment ${i} must be an object`);
		const offset = normalizeOffset(entry.offset);
		if (!(entry.bytes instanceof Uint8Array)) {
			fail("INVALID_READBACK_SEGMENT", `readback segment ${i}.bytes must be a Uint8Array`);
		}
		if (out.has(offset)) fail("DUPLICATE_READBACK_SEGMENT", `duplicate readback offset ${toHexOffset(offset)}`);
		out.set(offset, entry.bytes);
	}
	return out;
}

export function verifyEsp32Readback(plan: Esp32FlashPlan, readback: Esp32ReadbackInput): Esp32VerifyResult {
	if (!isObject(plan) || plan.kind !== "esp32-flash-plan" || !Array.isArray(plan.segments)) {
		fail("INVALID_PLAN", "plan must be an esp32-flash-plan");
	}
	if (typeof plan.flashPlanDigest !== "string" || !DIGEST_RE.test(plan.flashPlanDigest)) {
		fail("INVALID_PLAN", "plan.flashPlanDigest must be a sha256 digest");
	}
	const actualByOffset = normalizeReadbackSegments(readback);
	const segments: Esp32VerifySegmentResult[] = [...plan.segments]
		.sort((a, b) => a.offset - b.offset)
		.map((segment) => {
			const actual = actualByOffset.get(segment.offset);
			if (!actual) {
				return {
					offset: segment.offset,
					offsetHex: segment.offsetHex,
					expectedSha256: segment.sha256,
					expectedByteLength: segment.byteLength,
					actualSha256: null,
					actualByteLength: null,
					status: "missing" as const,
				};
			}
			const actualSha256 = sha256Hex(actual);
			const actualByteLength = actual.byteLength;
			let status: Esp32VerifyStatus = "matched";
			if (actualByteLength !== segment.byteLength) {
				status = "length-mismatch";
			} else if (actualSha256 !== segment.sha256) {
				status = "mismatch";
			}
			return {
				offset: segment.offset,
				offsetHex: segment.offsetHex,
				expectedSha256: segment.sha256,
				expectedByteLength: segment.byteLength,
				actualSha256,
				actualByteLength,
				status,
			};
		});

	const ok = segments.length > 0 && segments.every((segment) => segment.status === "matched");
	const evidenceDigest = stableDigest({
		kind: "esp32-verify-result",
		flashPlanDigest: plan.flashPlanDigest,
		ok,
		segments: segments.map((segment) => ({
			offset: segment.offset,
			offsetHex: segment.offsetHex,
			expectedSha256: segment.expectedSha256,
			expectedByteLength: segment.expectedByteLength,
			actualSha256: segment.actualSha256,
			actualByteLength: segment.actualByteLength,
			status: segment.status,
		})),
	});

	return {
		kind: "esp32-verify-result",
		flashPlanDigest: plan.flashPlanDigest,
		ok,
		segments,
		evidenceDigest,
	};
}

export function planRestoreFromBackup(input: Esp32RestorePlanInput): Esp32RestorePlan {
	if (!isObject(input)) fail("INVALID_INPUT", "input must be an object");
	const chip = normalizeChip(input.chip);
	const mac = normalizeMac(input.mac);
	const port = normalizePort(input.port);
	const flashSizeBytes = normalizeFlashSizeBytes(input.flashSizeBytes);
	const flashMode = normalizeFlashMode(input.flashMode);
	const flashFreq = normalizeFlashFreq(input.flashFreq);
	const flashSizeLabel = normalizeFlashSizeLabel(input.flashSizeLabel, flashSizeBytes);
	const backupDigest = normalizeDigest(input.backupDigest, "backupDigest", "INVALID_BACKUP_DIGEST");
	const backupPathLabel = normalizeRequiredPathLabel(input.backupPathLabel, "backupPathLabel");
	const byteLength = normalizeByteLength(input.byteLength);
	const dryRun = input.dryRun === true;
	if (byteLength > flashSizeBytes) {
		fail("SEGMENT_OUT_OF_RANGE", "restore byteLength exceeds flash size");
	}

	const segment: Esp32PlannedSegment = {
		path: backupPathLabel,
		offset: 0,
		offsetHex: "0x0",
		sha256: backupDigest,
		byteLength,
	};
	const argv = {
		writeFlash: buildWriteArgv({ chip, port, flashMode, flashFreq, flashSizeLabel, segments: [segment] }),
		verifyFlash: buildVerifyArgv({ chip, port, flashMode, flashFreq, flashSizeLabel, segments: [segment] }),
		reset: buildResetArgv(chip, port),
	};
	const flashPlanDigest = stableDigest(planDigestPayload({
		kind: "esp32-restore-plan",
		chip,
		mac,
		port,
		flashSizeBytes,
		flashMode,
		flashFreq,
		flashSizeLabel,
		dryRun,
		backupDigest,
		segments: [segment],
		argv,
	}));

	return {
		kind: "esp32-restore-plan",
		chip,
		mac,
		port,
		flashSizeBytes,
		flashMode,
		flashFreq,
		flashSizeLabel,
		dryRun,
		backupDigest,
		backupPathLabel,
		offset: 0,
		byteLength,
		flashPlanDigest,
		argv,
	};
}
