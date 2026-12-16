import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, writeFileSync, rmSync, realpathSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import {
  classifyFile, normalizePath, duplicateIdentity,
  extractDeclarations, buildDeclarationGraph, scanRepoDeclarations,
  prepareContextPack, queryImpact, validateClassificationRules,
} from "../../../packages/workspace-service/src/files/index.ts";

test("classification precedence: ignore vs secret", () => {
  const r1 = classifyFile({ path: "src/secret.env", contentSample: "password: x" }, [{ id: "ig", revision: 1, scope: "project", selector: { kind: "glob-v1", expression: "**" }, priority: 10, reason: "ignore all", forceIgnore: true }]);
  assert.equal(r1.primaryCategory, "unknown");
  assert.equal(r1.reasonCode, "ignored-explicit");
  const r2 = classifyFile({ path: "src/a.ts", contentSample: "api_key = 123" });
  assert.equal(r2.primaryCategory, "secret");
});

test("classification categories", () => {
  assert.equal(classifyFile({ path: "src/x.cs" }).primaryCategory, "source");
  assert.equal(classifyFile({ path: "bin/out.dll" }).primaryCategory, "generated");
  assert.equal(classifyFile({ path: "vendor/lib/x.c" }).primaryCategory, "vendor");
  assert.equal(classifyFile({ path: "tests/x.test.ts" }).primaryCategory, "test");
  assert.equal(classifyFile({ path: "docs/readme.md" }).primaryCategory, "docs");
  assert.equal(classifyFile({ path: "assets/logo.png" }).primaryCategory, "asset");
  assert.equal(classifyFile({ path: "artifacts/run.log" }).primaryCategory, "evidence");
  assert.equal(classifyFile({ path: "weird.xyz" }).primaryCategory, "unknown");
});

test("path escape and duplicate identity", () => {
  const n = normalizePath("../etc/passwd", "/root");
  assert.equal(n.escaped, true);
  const dup = duplicateIdentity(["A/b.ts", "a/B.ts"]);
  assert.equal(dup.duplicates.length, 1);
});

test("static declaration graph edges", () => {
  const g = buildDeclarationGraph({ root: "/r", files: [
    { path: "a.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Core/Core.csproj" /></ItemGroup></Project>' },
    { path: "b.ts", content: 'import { x } from "./x"; import y from "lodash"; const z = await import("./z");' },
  ]});
  const pr = g.edges.filter((e: any) => e.kind === "project-reference");
  assert.equal(pr.length, 1);
  assert.ok(g.edges.some((e: any) => e.resolution === "unsupported"));
  assert.ok(g.edges.some((e: any) => e.certainty === "unknown"));
});

test("context pack truncation and required", () => {
  const cp = prepareContextPack({ seedNodeIds: ["a","b"], requiredNodeIds: ["c"], edges: [{ from: "a", to: "b" }], nodeBytes: { a: 100, b: 100, c: 1000000 }, maxBytes: 250, maxItems: 2 });
  assert.equal(cp.readOnly, true);
  assert.equal(cp.executedCommands, 0);
  assert.ok(cp.truncated || cp.exclusions.length > 0);
});

test("read-only scan of repo csproj structure", () => {
  const root = realpathSync.native(process.cwd());
  const g = scanRepoDeclarations(root);
  assert.ok(g.nodes.length >= 3, "expected csproj nodes");
  const coreEdges = g.edges.filter((e: any) => String(e.to).includes("AgentLauncher.Core.csproj"));
  assert.ok(coreEdges.length > 0, "expected Core reference edge");
  assert.ok(g.edges.every((e: any) => e.kind === "project-reference"));
});

test("queryImpact traversal and truncation", () => {
  const g = buildDeclarationGraph({ root: "/r", files: [
    { path: "a.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="b.csproj" /></ItemGroup></Project>' },
    { path: "b.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="c.csproj" /></ItemGroup></Project>' },
    { path: "c.csproj", content: '<Project Sdk="Microsoft.NET.Sdk" />' },
  ]});
  const res = queryImpact(g, "a.csproj", { direction: "dependencies", maxDepth: 2, maxNodes: 2, maxEdges: 10 });
  assert.equal(res.direction, "dependencies");
  assert.ok(res.visitedNodes.includes("a.csproj"));
  assert.ok(res.truncated);
  assert.ok(res.truncationReasons.includes("maxNodes"));

  const chain = buildDeclarationGraph({ root: "/r", files: [
    { path: "a.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="b.csproj" /></ItemGroup></Project>' },
    { path: "b.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="c.csproj" /></ItemGroup></Project>' },
    { path: "c.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="d.csproj" /></ItemGroup></Project>' },
    { path: "d.csproj", content: '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="e.csproj" /></ItemGroup></Project>' },
    { path: "e.csproj", content: '<Project Sdk="Microsoft.NET.Sdk" />' },
  ]});
  const capped = queryImpact(chain, "a.csproj", { direction: "dependencies", maxDepth: 2, maxNodes: 100, maxEdges: 100 });
  assert.equal(capped.truncated, true);
  assert.ok(capped.truncationReasons.includes("maxDepth"));
  assert.ok(!capped.visitedNodes.includes("d.csproj"));
  const full = queryImpact(chain, "a.csproj", { direction: "dependencies", maxDepth: 4, maxNodes: 100, maxEdges: 100 });
  assert.equal(full.truncated, false);
  assert.ok(full.visitedNodes.includes("e.csproj"));
});

test("validateClassificationRules", () => {
  const ok = validateClassificationRules([{ id: "r1", revision: 1, scope: "project", selector: { kind: "glob-v1", expression: "**/*.ts" }, priority: 5, reason: "x" }]);
  assert.equal(ok.valid, true);
  const bad = validateClassificationRules([
    { id: "r1", revision: 1, scope: "project", selector: { kind: "glob-v1", expression: "**" }, priority: 1.5, reason: "x", forceIgnore: true, forceSensitive: true },
    { id: "r1", revision: 0, scope: "project", selector: { kind: "glob-v1", expression: "**" }, priority: 5, reason: "" },
  ]);
  assert.equal(bad.valid, false);
  assert.ok(bad.errors.length >= 3);
});
