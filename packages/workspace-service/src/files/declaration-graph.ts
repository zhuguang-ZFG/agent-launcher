import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";

export type DeclarationKind = "import" | "project-reference" | "unknown";
export type DeclarationCertainty = "declared" | "unknown";
export type DeclarationResolution = "resolved" | "missing" | "unsupported";

export interface DeclarationEdge {
  from: string;
  to: string;
  kind: DeclarationKind;
  certainty: DeclarationCertainty;
  resolution: DeclarationResolution;
  reason: string;
}

export interface DeclarationGraph {
  nodes: string[];
  edges: DeclarationEdge[];
  unknowns: string[];
  truncated: boolean;
  budget: { maxNodes: number; maxEdges: number; actualNodes: number; actualEdges: number };
}

function extOf(path: string): string {
  const i = path.lastIndexOf(".");
  return i >= 0 ? path.slice(i).toLowerCase() : "";
}

export function extractDeclarations(content: string, filePath: string): DeclarationEdge[] {
  const edges: DeclarationEdge[] = [];
  const ext = extOf(filePath);
  if (ext === ".csproj") {
    const re = /<ProjectReference\s+Include="([^"]+)"\s*\/>/g;
    let m: RegExpExecArray | null;
    while ((m = re.exec(content)) !== null) {
      edges.push({ from: filePath, to: m[1], kind: "project-reference", certainty: "declared", resolution: "resolved", reason: "csproj ProjectReference" });
    }
  }
  if (ext === ".ts" || ext === ".tsx" || ext === ".js" || ext === ".jsx" || ext === ".mjs") {
    const re = /(?:import|export)\s+(?:[^'"]*?\s+from\s+)?['"]([^'"]+)['"]/g;
    let m: RegExpExecArray | null;
    while ((m = re.exec(content)) !== null) {
      const spec = m[1];
      if (spec.startsWith(".")) {
        edges.push({ from: filePath, to: spec, kind: "import", certainty: "declared", resolution: "resolved", reason: "relative import" });
      } else {
        edges.push({ from: filePath, to: spec, kind: "import", certainty: "declared", resolution: "unsupported", reason: "non-relative import (external/unknown)" });
      }
    }
    const dyn = /import\(\s*['"]([^'"]+)['"]\s*\)/g;
    let d: RegExpExecArray | null;
    while ((d = dyn.exec(content)) !== null) {
      edges.push({ from: filePath, to: d[1], kind: "import", certainty: "unknown", resolution: "unsupported", reason: "dynamic import" });
    }
  }
  return edges;
}

export function buildDeclarationGraph(opts: {
  root: string;
  files: { path: string; content: string }[];
  maxNodes?: number;
  maxEdges?: number;
}): DeclarationGraph {
  const maxNodes = opts.maxNodes ?? 100;
  const maxEdges = opts.maxEdges ?? 100;
  const nodes = new Set<string>();
  const edges: DeclarationEdge[] = [];
  const unknowns: string[] = [];
  let truncated = false;
  for (const f of opts.files) {
    const norm = f.path.replace(/\\/g, "/");
    if (norm.includes("..")) { unknowns.push(norm + ": escaped path excluded"); continue; }
    if (nodes.size >= maxNodes) { truncated = true; continue; }
    nodes.add(norm);
    const decls = extractDeclarations(f.content, norm);
    for (const d of decls) {
      if (edges.length >= maxEdges) { truncated = true; continue; }
      edges.push(d);
    }
  }
  return {
    nodes: [...nodes],
    edges,
    unknowns,
    truncated,
    budget: { maxNodes, maxEdges, actualNodes: nodes.size, actualEdges: edges.length },
  };
}

export function scanRepoDeclarations(root: string): DeclarationGraph {
  const files: { path: string; content: string }[] = [];
  function walk(dir: string, depth = 0) {
    if (depth > 8) return;
    let entries: string[];
    try { entries = readdirSync(dir); } catch { return; }
    for (const e of entries) {
      const full = join(dir, e);
      let st;
      try { st = statSync(full); } catch { continue; }
      if (st.isDirectory()) {
        if (e === "bin" || e === "obj" || e === "node_modules" || e === ".git") continue;
        walk(full, depth + 1);
      } else if (e.endsWith(".csproj")) {
        try {
          const rel = full.replace(root.replace(/\\/g, "/"), "").replace(/^\/+/, "").replace(/\\/g, "/");
          files.push({ path: rel, content: readFileSync(full, "utf8") });
        } catch { /* skip */ }
      }
    }
  }
  walk(root);
  return buildDeclarationGraph({ root, files, maxNodes: 500, maxEdges: 500 });
}

export interface ImpactQueryOptions {
  direction: "dependencies" | "dependents";
  maxDepth?: number;
  maxNodes?: number;
  maxEdges?: number;
}

export interface ImpactQueryResult {
  start: string;
  direction: "dependencies" | "dependents";
  visitedNodes: string[];
  visitedEdges: DeclarationEdge[];
  unresolved: DeclarationEdge[];
  unknowns: string[];
  truncated: boolean;
  truncationReasons: string[];
  cycles: number;
}

export function queryImpact(
  graph: DeclarationGraph,
  nodeId: string,
  opts: ImpactQueryOptions,
): ImpactQueryResult {
  const maxDepth = Math.max(0, Math.min(8, opts.maxDepth ?? 2));
  const maxNodes = opts.maxNodes ?? 100;
  const maxEdges = opts.maxEdges ?? 100;
  const direction = opts.direction;
  const adjacency = new Map<string, DeclarationEdge[]>();
  for (const e of graph.edges) {
    const key = direction === "dependencies" ? e.from : e.to;
    if (!adjacency.has(key)) adjacency.set(key, []);
    adjacency.get(key)!.push(e);
  }
  const visitedNodes = new Set<string>([nodeId]);
  const visitedEdges: DeclarationEdge[] = [];
  const unresolved: DeclarationEdge[] = [];
  const unknowns: string[] = [...graph.unknowns];
  const truncationReasons: string[] = [];
  let truncated = false;
  let cycles = 0;
  // BFS by depth
  let frontier: string[] = [nodeId];
  const seenDepth = new Map<string, number>([[nodeId, 0]]);
  let depth = 0;
  while (depth < maxDepth && frontier.length) {
    const next: string[] = [];
    for (const n of frontier) {
      const outs = adjacency.get(n) ?? [];
      for (const e of outs) {
        if (visitedEdges.length >= maxEdges) { truncated = true; if (!truncationReasons.includes("maxEdges")) truncationReasons.push("maxEdges"); continue; }
        const target = direction === "dependencies" ? e.to : e.from;
        if (e.resolution !== "resolved" || e.certainty === "unknown") {
          if (!unresolved.includes(e)) unresolved.push(e);
        }
        if (!visitedEdges.includes(e)) visitedEdges.push(e);
        if (seenDepth.has(target)) {
          cycles++;
          continue;
        }
        if (visitedNodes.size >= maxNodes) { truncated = true; if (!truncationReasons.includes("maxNodes")) truncationReasons.push("maxNodes"); continue; }
        visitedNodes.add(target);
        seenDepth.set(target, depth + 1);
        next.push(target);
      }
    }
    frontier = next;
    depth++;
  }
  if (depth >= maxDepth && frontier.length) {
    for (const node of frontier) {
      const outs = adjacency.get(node) ?? [];
      if (outs.some((edge) => !visitedEdges.includes(edge))) {
        truncated = true;
        if (!truncationReasons.includes("maxDepth")) truncationReasons.push("maxDepth");
        break;
      }
    }
  }
  return {
    start: nodeId,
    direction,
    visitedNodes: [...visitedNodes],
    visitedEdges,
    unresolved,
    unknowns,
    truncated,
    truncationReasons,
    cycles,
  };
}
