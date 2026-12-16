import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
	planEsp32Flash,
	verifyEsp32Readback,
	planRestoreFromBackup,
	Esp32FlashPlanError,
	type Esp32FlashPlanInput,
} from "../../../packages/embedded-tools/src/flash/esp32.ts";

function sha256Hex(bytes: Uint8Array): string {
	return createHash("sha256").update(bytes).digest("hex");
}

function bytes(text: string): Uint8Array {
	return new TextEncoder().encode(text);
}

function segment(offset: number, content: string, path?: string) {
	const b = bytes(content);
	return {
		offset,
		path,
		byteLength: b.byteLength,
		sha256: sha256Hex(b),
		bytes: b,
	};
}

function baseInput(overrides: Partial<Esp32FlashPlanInput> = {}): Esp32FlashPlanInput {
	const boot = segment(0x0, "bootloader-image", "boot.bin");
	const part = segment(0x8000, "partition-table", "part.bin");
	const app = segment(0x10000, "application-image", "app.bin");
	return {
		chip: "esp32s3",
		mac: "AA:BB:CC:DD:EE:FF",
		port: "com8",
		flashSizeBytes: 16 * 1024 * 1024,
		flashMode: "dio",
		flashFreq: "80m",
		flashSizeLabel: "16MB",
		backupDigest: "b".repeat(64),
		segments: [app, boot, part], // intentionally out of order
		...overrides,
	};
}

test("planEsp32Flash produces deterministic plan/argv/digest and orders segments by offset", () => {
	const input = baseInput();
	const a = planEsp32Flash(input);
	const b = planEsp32Flash(input);

	assert.equal(a.kind, "esp32-flash-plan");
	assert.equal(a.chip, "esp32s3");
	assert.equal(a.mac, "aa:bb:cc:dd:ee:ff");
	assert.equal(a.port, "COM8");
	assert.equal(a.dryRun, false);
	assert.equal(a.backupDigest, "b".repeat(64));
	assert.deepEqual(a.segments.map((s) => s.offsetHex), ["0x0", "0x8000", "0x10000"]);
	assert.deepEqual(a.segments.map((s) => s.path), ["boot.bin", "part.bin", "app.bin"]);

	assert.deepEqual(a.argv.writeFlash, [
		"--chip", "esp32s3",
		"--port", "COM8",
		"write_flash",
		"--flash_mode", "dio",
		"--flash_freq", "80m",
		"--flash_size", "16MB",
		"0x0", "boot.bin",
		"0x8000", "part.bin",
		"0x10000", "app.bin",
	]);
	assert.deepEqual(a.argv.verifyFlash, [
		"--chip", "esp32s3",
		"--port", "COM8",
		"verify_flash",
		"--flash_mode", "dio",
		"--flash_freq", "80m",
		"--flash_size", "16MB",
		"0x0", "boot.bin",
		"0x8000", "part.bin",
		"0x10000", "app.bin",
	]);
	assert.deepEqual(a.argv.reset, ["--chip", "esp32s3", "--port", "COM8", "reset"]);

	assert.equal(a.flashPlanDigest, b.flashPlanDigest);
	assert.deepEqual(a, b);
});

test("planEsp32Flash accepts dash-separated MAC and dry-run preview without backupDigest", () => {
	const input = baseInput({
		mac: "AA-BB-CC-DD-EE-01",
		dryRun: true,
		backupDigest: undefined,
		segments: [segment(0x10000, "app", "app.bin")],
	});
	const plan = planEsp32Flash(input);
	assert.equal(plan.mac, "aa:bb:cc:dd:ee:01");
	assert.equal(plan.dryRun, true);
	assert.equal(plan.backupDigest, null);
	assert.match(plan.flashPlanDigest, /^[a-f0-9]{64}$/);
});

test("planEsp32Flash rejects missing backupDigest for non-dry-run", () => {
	assert.throws(
		() => planEsp32Flash(baseInput({ backupDigest: undefined })),
		(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "BACKUP_DIGEST_REQUIRED",
	);
});

test("planEsp32Flash rejects bad chip / mac / backup digest / zero segments", () => {
	assert.throws(() => planEsp32Flash(baseInput({ chip: "esp8266" })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_CHIP");
	assert.throws(() => planEsp32Flash(baseInput({ mac: "not-a-mac" })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_MAC");
	assert.throws(() => planEsp32Flash(baseInput({ backupDigest: "ZZZ" })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_BACKUP_DIGEST");
	assert.throws(() => planEsp32Flash(baseInput({ segments: [] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_SEGMENTS");
	for (const port of ["", "mac:aa:bb:cc:dd:ee:ff", "COM8; rm -rf /", "COM9999", undefined as unknown as string]) {
		assert.throws(
			() => planEsp32Flash(baseInput({ port })),
			(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_PORT",
		);
	}
});

test("planEsp32Flash rejects overlap, out-of-range, unaligned, and byte/digest mismatch", () => {
	const a = segment(0x10000, "AAAA", "a.bin");
	const b = segment(0x10001, "BBBB", "b.bin"); // overlaps and unaligned
	assert.throws(() => planEsp32Flash(baseInput({ segments: [a, b] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "UNALIGNED_OFFSET");

	const alignedOverlapA = segment(0x1000, "1234", "a.bin");
	const alignedOverlapB = { ...segment(0x1001, "5678", "b.bin"), offset: 0x1000 };
	assert.throws(() => planEsp32Flash(baseInput({ segments: [alignedOverlapA, alignedOverlapB] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "SEGMENT_OVERLAP");

	const out = segment(16 * 1024 * 1024, "TOOBIG", "o.bin");
	assert.throws(() => planEsp32Flash(baseInput({ segments: [out] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "SEGMENT_OUT_OF_RANGE");

	const badLen = { ...segment(0x0, "abc", "x.bin"), byteLength: 99 };
	assert.throws(() => planEsp32Flash(baseInput({ segments: [badLen] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "SEGMENT_LENGTH_MISMATCH");

	const badDigest = { ...segment(0x0, "abc", "x.bin"), sha256: "0".repeat(64) };
	assert.throws(() => planEsp32Flash(baseInput({ segments: [badDigest] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "SEGMENT_DIGEST_MISMATCH");
});

test("planEsp32Flash rejects secret-looking or path-like labels", () => {
	const bads = ["../app.bin", "/tmp/app.bin", "C:\\app.bin", "api_key.bin", "token.bin"];
	for (const path of bads) {
		assert.throws(
			() => planEsp32Flash(baseInput({ segments: [segment(0x0, "abc", path)] })),
			(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_PATH_LABEL",
			path,
		);
	}
});

test("planEsp32Flash accepts 0x0/0x8000/0x10000 boot offsets and rejects negative offset", () => {
	const plan = planEsp32Flash(baseInput());
	assert.deepEqual(plan.segments.map((s) => s.offset), [0x0, 0x8000, 0x10000]);

	const bad = { ...segment(0, "x", "x.bin"), offset: -1 };
	assert.throws(() => planEsp32Flash(baseInput({ segments: [bad] })), (err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_OFFSET");
});

test("verifyEsp32Readback reports pass only when every segment matches exactly", () => {
	const plan = planEsp32Flash(baseInput());
	const boot = bytes("bootloader-image");
	const part = bytes("partition-table");
	const app = bytes("application-image");

	const ok = verifyEsp32Readback(plan, {
		segments: [
			{ offset: 0x10000, bytes: app },
			{ offset: 0x0, bytes: boot },
			{ offset: 0x8000, bytes: part },
		],
	});
	assert.equal(ok.ok, true);
	assert.deepEqual(ok.segments.map((s) => s.status), ["matched", "matched", "matched"]);
	assert.match(ok.evidenceDigest, /^[a-f0-9]{64}$/);
	const ok2 = verifyEsp32Readback(plan, { segments: [{ offset: 0x0, bytes: boot }, { offset: 0x8000, bytes: part }, { offset: 0x10000, bytes: app }] });
	assert.equal(ok.evidenceDigest, ok2.evidenceDigest);

	const bad = verifyEsp32Readback(plan, {
		segments: [
			{ offset: 0x0, bytes: boot },
			{ offset: 0x8000, bytes: bytes("partition-TABLE") }, // mismatch same length
			// 0x10000 missing
		],
	});
	assert.equal(bad.ok, false);
	assert.deepEqual(bad.segments.map((s) => s.status), ["matched", "mismatch", "missing"]);
	assert.equal(bad.segments[1].actualByteLength, part.byteLength);
	assert.equal(bad.segments[2].actualSha256, null);

	const lenBad = verifyEsp32Readback(plan, {
		segments: [
			{ offset: 0x0, bytes: boot },
			{ offset: 0x8000, bytes: bytes("short") },
			{ offset: 0x10000, bytes: app },
		],
	});
	assert.equal(lenBad.ok, false);
	assert.equal(lenBad.segments[1].status, "length-mismatch");
});

test("planRestoreFromBackup creates deterministic whole-flash restore plan at offset 0", () => {
	const input = {
		chip: "esp32c3",
		mac: "01:02:03:04:05:06",
		port: "COM8",
		flashSizeBytes: 4 * 1024 * 1024,
		backupDigest: "c".repeat(64),
		backupPathLabel: "full-backup.bin",
		byteLength: 4 * 1024 * 1024,
		flashMode: "qio",
		flashFreq: "40m",
		flashSizeLabel: "4MB",
	};
	const a = planRestoreFromBackup(input);
	const b = planRestoreFromBackup(input);
	assert.equal(a.kind, "esp32-restore-plan");
	assert.equal(a.port, "COM8");
	assert.equal(a.offset, 0);
	assert.equal(a.backupPathLabel, "full-backup.bin");
	assert.deepEqual(a.argv.writeFlash.slice(-2), ["0x0", "full-backup.bin"]);
	assert.deepEqual(a.argv.verifyFlash.slice(-2), ["0x0", "full-backup.bin"]);
	assert.equal(a.flashPlanDigest, b.flashPlanDigest);
	assert.deepEqual(a, b);

	assert.throws(
		() => planRestoreFromBackup({ ...input, backupDigest: undefined as unknown as string }),
		(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_BACKUP_DIGEST",
	);
	assert.throws(
		() => planRestoreFromBackup({ ...input, backupPathLabel: "../backup.bin" }),
		(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "INVALID_PATH_LABEL",
	);
	assert.throws(
		() => planRestoreFromBackup({ ...input, byteLength: 5 * 1024 * 1024 }),
		(err: unknown) => err instanceof Esp32FlashPlanError && err.code === "SEGMENT_OUT_OF_RANGE",
	);
});
