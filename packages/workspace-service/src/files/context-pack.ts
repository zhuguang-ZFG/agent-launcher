import { createHash } from "node:crypto";
export interface ContextPackEntry {
  nodeId: string;
  reasonEdgeIds: string[];
  required: boolean;
}

export interface ContextPack {
  id: string;
  entries: ContextPackEntry[];
  budget: { maxItems: number; maxBytes: number; maxTokens: number; actualBytes: number; estimatedTokens: number; exact: boolean; tokenizerIdentity: string };
  truncated: boolean;
  truncationReasons: string[];
  exclusions: string[];
  readOnly: true;
  executedCommands: 0;
}

function sha256(input: string): string {
  return "sha256:" + createHash("sha256").update(input).digest("hex");
}

export function prepareContextPack(opts: {
  seedNodeIds: string[];
  requiredNodeIds?: string[];
  edges: { from: string; to: string }[];
  nodeBytes: Record<string, number>;
  maxItems?: number;
  maxBytes?: number;
  maxTokens?: number;
  tokenizerIdentity?: string;
}): ContextPack {
  const maxItems = opts.maxItems ?? 32;
  const maxBytes = opts.maxBytes ?? 128 * 1024;
  const maxTokens = opts.maxTokens ?? 8192;
  const tokenizerIdentity = opts.tokenizerIdentity ?? "approx-chars/4";
  const required = new Set(opts.requiredNodeIds ?? []);
  const adjacency = new Map<string, string[]>();
  for (const e of opts.edges) {
    if (!adjacency.has(e.from)) adjacency.set(e.from, []);
    adjacency.get(e.from)!.push(e.to);
  }
  const selected = new Set<string>();
  const reasons = new Map<string, string[]>();
  for (const s of opts.seedNodeIds) { selected.add(s); reasons.set(s, ["seed"]); }
  let frontier = [...opts.seedNodeIds];
  let depth = 0;
  while (depth < 2 && frontier.length) {
    const next: string[] = [];
    for (const n of frontier) {
      for (const t of adjacency.get(n) ?? []) {
        if (!selected.has(t)) {
          selected.add(t);
          reasons.set(t, [n + "->" + t]);
          next.push(t);
        }
      }
    }
    frontier = next;
    depth++;
  }
  for (const r of required) { if (!selected.has(r)) { selected.add(r); reasons.set(r, ["required"]); } }

  const ordered = [...selected].sort();
  const entries: ContextPackEntry[] = [];
  let bytes = 0;
  let tokens = 0;
  const truncationReasons: string[] = [];
  const exclusions: string[] = [];
  let truncated = false;
  for (const id of ordered) {
    if (entries.length >= maxItems) { truncated = true; truncationReasons.push("maxItems"); break; }
    const b = opts.nodeBytes[id] ?? 0;
    if (bytes + b > maxBytes) { truncated = true; truncationReasons.push("maxBytes"); exclusions.push(id); continue; }
    const t = Math.ceil(b / 4);
    if (tokens + t > maxTokens) { truncated = true; truncationReasons.push("maxTokens"); exclusions.push(id); continue; }
    bytes += b;
    tokens += t;
    entries.push({ nodeId: id, reasonEdgeIds: reasons.get(id) ?? [], required: required.has(id) });
  }
  for (const r of required) {
    if (!entries.find(e => e.nodeId === r) && !exclusions.includes(r)) exclusions.push(r);
  }
  return {
    id: "cp-" + sha256(ordered.join(",")),
    entries,
    budget: { maxItems, maxBytes, maxTokens, actualBytes: bytes, estimatedTokens: tokens, exact: false, tokenizerIdentity },
    truncated,
    truncationReasons: [...new Set(truncationReasons)],
    exclusions,
    readOnly: true,
    executedCommands: 0,
  };
}
