// 参数解析与身份摘要的边界：CLI23 重复参数、未知参数、位置参数与 UUID 校验。

import test from "node:test";
import assert from "node:assert/strict";
import { parseFlags, contextIdentity, assertUuid, canonicalJson, sha256Hex } from "../src/args.mjs";
import { ChipdeckError } from "../src/errors.mjs";
import { findCommand } from "../src/registry.mjs";

const command = findCommand("embedded.build");
const flagsOf = (argv) => parseFlags(argv, command);

test("CLI23 --flag value and --flag=value are equivalent", () => {
    const a = flagsOf(["--profile", "arm-gcc-debug", "--configuration", "Debug", "--intent", "incremental"]);
    const b = flagsOf(["--profile=arm-gcc-debug", "--configuration=Debug", "--intent=incremental"]);
    assert.deepEqual([...a.values.entries()], [...b.values.entries()]);
});

test("CLI23 duplicate parameters are rejected", () => {
    assert.throws(() => flagsOf(["--profile", "a", "--profile", "b"]), (error) => error instanceof ChipdeckError && error.code === "InvalidInput");
});

test("CLI23 unknown parameters are rejected with guidance", () => {
    assert.throws(() => flagsOf(["--nope", "x"]), /未知参数 --nope/);
});

test("CLI23 positional arguments are rejected", () => {
    assert.throws(() => flagsOf(["build"]), /不接受未声明位置参数/);
});

test("CLI23 boolean flags reject values", () => {
    assert.throws(() => flagsOf(["--preview=yes"]), /开关/);
});

test("context identity is stable and rootless without context flags", () => {
    const values = new Map([["workspace", "w1"], ["project", "p1"]]);
    assert.equal(contextIdentity(values), contextIdentity(new Map([["workspace", "w1"], ["project", "p1"]])));
    assert.notEqual(contextIdentity(values), contextIdentity(new Map([["workspace", "w1"], ["project", "p2"]])));
    assert.equal(contextIdentity(new Map()), "rootless");
});

test("operation ids must be UUIDs", () => {
    assert.equal(assertUuid("123e4567-e89b-42d3-a456-426614174000", "--operation-id"), "123e4567-e89b-42d3-a456-426614174000");
    assert.throws(() => assertUuid("not-a-uuid", "--operation-id"), /UUID/);
});

test("canonical JSON sorts keys so digests ignore property order", () => {
    assert.equal(canonicalJson({ b: 1, a: [2, 3] }), canonicalJson({ a: [2, 3], b: 1 }));
    assert.equal(sha256Hex("x").length, 64);
});
