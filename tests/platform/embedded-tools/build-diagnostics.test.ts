import assert from "node:assert/strict";
import { test } from "node:test";
import {
    mapBuildDiagnostics, publishBuildSourceMapping,
} from "../../../packages/contracts/src/build-diagnostics.ts";
import type {
    BuildProducer, BuildProducerKey, BuildSourceMapping, RawBuildDiagnostic,
} from "../../../packages/contracts/src/build-diagnostics.ts";

function ref(n: number) {
    return { id: `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`, version: "1.0.0", digest: `sha-${n}` };
}

function key(stepId: string): BuildProducerKey {
    return { operationId: "op-1", planId: "plan-1", planRevision: 2, stepId };
}

function producer(stepId: string, cwd: string, n: number): BuildProducer {
    return { ...key(stepId), cwd, toolId: n === 1 ? "gcc" : "clang", toolVersion: n === 1 ? "16.1.0" : "20.1.1", inputSnapshotRef: ref(n) };
}

function mapping(stepId: string, cwd: string, path: string, source: number): BuildSourceMapping {
    return publishBuildSourceMapping({
        producer: key(stepId), cwd, entryManifestRef: ref(300 + source),
        entries: [{ executionPath: path, sourceRef: ref(source) }],
    });
}

test("AP04.01 diagnostics resolve same relative path by producer cwd and original manifest snapshot", () => {
    const a = producer("compile-a", "C:/work/proj-a/build", 1);
    const b = producer("compile-b", "C:/work/proj-b/build", 2);
    const diagnostics: RawBuildDiagnostic[] = [
        { text: "src/main.c:10:5: error: unknown type", severity: "error", file: "src\\main.c", line: 10, column: 5, producer: key("compile-a") },
        { text: "unattributed compiler banner", severity: "note" },
        { text: "./src/main.c:3:1: warning: unused", severity: "warning", file: "./src/main.c", line: 3, column: 1, producer: key("compile-b") },
    ];
    const mapped = mapBuildDiagnostics({
        producers: [a, b],
        mappings: [mapping("compile-a", a.cwd, "src/main.c", 10), mapping("compile-b", b.cwd, "src/main.c", 20)],
        diagnostics,
    });
    assert.equal(mapped.length, 3);
    assert.equal(mapped[0].status, "mapped");
    assert.deepEqual(mapped[0].sourceRef, ref(10));
    assert.equal(mapped[0].producerCwd, "C:/work/proj-a/build");
    assert.equal(mapped[0].toolId, "gcc");
    assert.equal(mapped[0].toolVersion, "16.1.0");
    assert.deepEqual(mapped[0].inputSnapshotRef, ref(1));
    assert.equal(mapped[1].status, "unmapped");
    assert.equal(mapped[1].reason, "missing-producer");
    assert.equal(mapped[1].text, "unattributed compiler banner");
    assert.equal(mapped[2].status, "mapped");
    assert.deepEqual(mapped[2].sourceRef, ref(20));
    assert.notEqual(mapped[0].mappingRef?.digest, mapped[2].mappingRef?.digest);
});

test("AP04.01 gaps stay raw and unmapped instead of guessing a main cwd or fixing files", () => {
    const a = producer("compile-a", "C:/work/proj-a/build", 1);
    const mapped = mapBuildDiagnostics({
        producers: [a],
        mappings: [mapping("compile-a", a.cwd, "src/main.c", 10)],
        diagnostics: [
            { text: "no producer", severity: "error", file: "src/main.c" },
            { text: "unknown producer", severity: "error", file: "src/main.c", producer: key("compile-x") },
            { text: "unmapped source", severity: "error", file: "src/other.c", line: 2, producer: key("compile-a") },
            { text: "missing file", severity: "error", producer: key("compile-a") },
            { text: "absolute path", severity: "error", file: "C:/elsewhere/main.c", producer: key("compile-a") },
            { text: "escape path", severity: "error", file: "../../main.c", producer: key("compile-a") },
        ],
    });
    assert.deepEqual(mapped.map((item) => item.status), ["unmapped", "unmapped", "unmapped", "unmapped", "unmapped", "unmapped"]);
    assert.deepEqual(mapped.map((item) => item.reason), [
        "missing-producer", "producer-not-found", "no-source-mapping", "invalid-position", "invalid-position", "invalid-position",
    ]);
    assert.deepEqual(mapped.map((item) => item.text), [
        "no producer", "unknown producer", "unmapped source", "missing file", "absolute path", "escape path",
    ]);
    assert.equal(mapped[2].executionPath, "src/other.c");
    assert.equal(mapped[2].line, 2);
});

test("AP04.01 source mappings reject duplicate or escaping paths and digest content deterministically", () => {
    const cwd = "C:/work/proj-a/build";
    assert.throws(() => publishBuildSourceMapping({
        producer: key("compile-a"), cwd, entryManifestRef: ref(301),
        entries: [{ executionPath: "src/main.c", sourceRef: ref(10) }, { executionPath: "src\\main.c", sourceRef: ref(11) }],
    }), /repeats executionPath/);
    assert.throws(() => publishBuildSourceMapping({
        producer: key("compile-a"), cwd, entryManifestRef: ref(301),
        entries: [{ executionPath: "../main.c", sourceRef: ref(10) }],
    }), /inside the producer cwd/);
    const forward = publishBuildSourceMapping({
        producer: key("compile-a"), cwd, entryManifestRef: ref(301),
        entries: [{ executionPath: "src/a.c", sourceRef: ref(10) }, { executionPath: "src/b.c", sourceRef: ref(11) }],
    });
    const reversed = publishBuildSourceMapping({
        producer: key("compile-a"), cwd, entryManifestRef: ref(301),
        entries: [{ executionPath: "src/b.c", sourceRef: ref(11) }, { executionPath: "src/a.c", sourceRef: ref(10) }],
    });
    assert.equal(forward.digest, reversed.digest);
    assert.deepEqual(forward.entries.map((item) => item.executionPath), ["src/a.c", "src/b.c"]);
    const generated = publishBuildSourceMapping({
        producer: key("compile-a"), cwd, entryManifestRef: ref(301),
        entries: [{ executionPath: "src/a.c", sourceRef: ref(10), generatedByStepId: "gen" }],
    });
    assert.notEqual(generated.digest, forward.digest);
});

test("AP04.01 mapping evidence must match its producer and content digest", () => {
    const a = producer("compile-a", "C:/work/proj-a/build", 1);
    const frozen = mapping("compile-a", a.cwd, "src/main.c", 10);
    const tampered = { ...frozen, digest: "sha-tampered" };
    assert.throws(() => mapBuildDiagnostics({
        producers: [a], mappings: [tampered],
        diagnostics: [{ text: "x", severity: "error", file: "src/main.c", producer: key("compile-a") }],
    }), /digest does not match/);
    assert.throws(() => mapBuildDiagnostics({
        producers: [a], mappings: [{ ...frozen, cwd: "C:/work/proj-b/build" }],
        diagnostics: [],
    }), /cwd does not match/);
    assert.throws(() => mapBuildDiagnostics({
        producers: [a], mappings: [frozen],
        diagnostics: [{ text: "x", severity: "fatal" as never, producer: key("compile-a") }],
    }), /severity is not typed/);
});
