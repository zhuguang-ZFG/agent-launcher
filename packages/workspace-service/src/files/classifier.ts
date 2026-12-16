import { ContractError } from "../../../contracts/src/index.ts";
import { createHash } from "node:crypto";

export type FileCategory =
  | "source" | "config" | "generated" | "vendor" | "test"
  | "docs" | "asset" | "evidence" | "secret" | "unknown";

export interface ClassificationRule {
  id: string;
  revision: number;
  scope: "project" | "module" | "file";
  selector: { kind: "exact-path" | "glob-v1"; expression: string };
  priority: number;
  reason: string;
  category?: FileCategory;
  additionalRoles?: FileCategory[];
  contentIndexing?: "inherit" | "include" | "exclude";
  forceSensitive?: boolean;
  forceIgnore?: boolean;
}

export interface ClassificationEvidence {
  ruleId: string;
  ruleRevision: number;
  methodDigest: string;
  reason: string;
  certainty: "verified" | "declared" | "inferred" | "unknown";
}

export interface FileClassification {
  primaryCategory: FileCategory;
  roles: FileCategory[];
  origin: "user" | "vendor" | "generated" | "external" | "unknown";
  sensitivity: "ordinary" | "project-private" | "restricted";
  editPolicy: "normal-changeset" | "generated-input-only" | "vendor-patch" | "immutable" | "denied";
  reasonCode: string;
  evidence: ClassificationEvidence[];
  ruleSetDigest: string;
}

export interface FileInventoryItem {
  path: string;
  size?: number;
  mediaType?: string;
  contentSample?: string;
}

export interface NormalizedPath {
  normalized: string;
  segments: string[];
  isAbsolute: boolean;
  escaped: boolean;
}

const METHOD_DIGEST = "sha256:e21-classifier-v1";

function sha256(input: string): string {
  return "sha256:" + createHash("sha256").update(input).digest("hex");
}

export function normalizePath(input: string, root?: string): NormalizedPath {
  const raw = String(input ?? "");
  const isAbsolute = raw.startsWith("/") || /^[a-zA-Z]:[\\/]/.test(raw);
  const parts = raw.replace(/\\/g, "/").split("/");
  const segments: string[] = [];
  let escaped = false;
  for (const part of parts) {
    if (part === "" || part === ".") continue;
    if (part === "..") { escaped = true; if (segments.length) segments.pop(); continue; }
    segments.push(part);
  }
  const normalized = segments.join("/");
  if (root) {
    const rn = normalizePath(root).normalized;
    if (rn && normalized !== rn && !normalized.startsWith(rn + "/")) escaped = true;
  }
  return { normalized, segments, isAbsolute, escaped };
}

export function duplicateIdentity(paths: string[]): { duplicates: string[][]; unique: string[] } {
  const map = new Map<string, string[]>();
  for (const p of paths) {
    const key = normalizePath(p).normalized.toLowerCase();
    if (!map.has(key)) map.set(key, []);
    map.get(key)!.push(p);
  }
  const duplicates: string[][] = [];
  const unique: string[] = [];
  for (const group of map.values()) {
    if (group.length > 1) duplicates.push(group);
    else unique.push(group[0]);
  }
  return { duplicates, unique };
}

function matchGlob(pattern: string, path: string): boolean {
  if (pattern === "**") return true;
  const re = pattern
    .replace(/[.+^${}()|[\]]/g, "\$&")
    .replace(/\*\*/g, ".*")
    .replace(/\*/g, "[^/]*")
    .replace(/\?/g, "[^/]");
  try { return new RegExp("^" + re + "$").test(path); } catch { return false; }
}

function extOf(path: string): string {
  const i = path.lastIndexOf(".");
  return i >= 0 ? path.slice(i).toLowerCase() : "";
}

function isGeneratedPath(path: string): boolean {
  return /(^|\/)(bin|obj|dist|build|out|generated)(\/|$)/i.test(path) ||
    /\.(g\.cs|generated\.[a-z]+)$/i.test(path);
}
function isVendorPath(path: string): boolean {
  return /(^|\/)(vendor|vendors|node_modules)(\/|$)/i.test(path);
}
function isTestPath(path: string): boolean {
  return /(^|\/)(tests?|__tests__)(\/|$)/i.test(path) || /\.(test|spec)\.[a-z]+$/i.test(path);
}
function isEvidencePath(path: string): boolean {
  return /(^|\/)(artifacts?|evidence|reports?)(\/|$)/i.test(path) ||
    /\.(log|trx|coverage)$/i.test(path);
}
function isSecretPath(path: string, sample?: string): boolean {
  if (/(^|\/)\.env(\.|$)/i.test(path) || /\.(pem|key|p12|pfx)$/i.test(path)) return true;
  if (sample && /(password|secret|api[_-]?key|private[_-]?key)\s*[:=]/i.test(sample)) return true;
  return false;
}

export function classifyFile(item: FileInventoryItem, rules: ClassificationRule[] = []): FileClassification {
  const norm = normalizePath(item.path).normalized;
  // validate rules? basic
  if (!Array.isArray(rules)) throw new ContractError("InvalidInput");
  // find matching rule with highest priority
  let best: ClassificationRule | null = null;
  let bestPriority = -Infinity;
  const forced = { secret: false, ignore: false };
  for (const r of rules) {
    const expr = r.selector.expression;
    const matches = r.selector.kind === "exact-path" ? norm === expr : matchGlob(expr, norm);
    if (!matches) continue;
    if (r.forceSensitive) forced.secret = true;
    if (r.forceIgnore) forced.ignore = true;
    if (r.priority > bestPriority || (r.priority === bestPriority && best && r.id < best.id)) {
      bestPriority = r.priority;
      best = r;
    }
  }

  const evidence: ClassificationEvidence[] = [];
  let primary: FileCategory = "unknown";
  let reasonCode = "unknown-no-evidence";
  let origin: FileClassification["origin"] = "unknown";
  let sensitivity: FileClassification["sensitivity"] = "ordinary";
  let editPolicy: FileClassification["editPolicy"] = "normal-changeset";
  const roles = new Set<FileCategory>();

  if (forced.ignore) {
    primary = "unknown"; reasonCode = "ignored-explicit";
    sensitivity = "project-private"; editPolicy = "denied";
    evidence.push({ ruleId: "force-ignore", ruleRevision: 1, methodDigest: METHOD_DIGEST, reason: "explicit ignore", certainty: "verified" });
  } else if (forced.secret || isSecretPath(norm, item.contentSample)) {
    primary = "secret"; reasonCode = forced.secret ? "force-sensitive" : "secret-pattern";
    sensitivity = "restricted"; editPolicy = "denied";
    evidence.push({ ruleId: forced.secret ? "force-sensitive" : "secret-heuristic", ruleRevision: 1, methodDigest: METHOD_DIGEST, reason: "sensitive input excluded", certainty: forced.secret ? "verified" : "inferred" });
  } else if (best && best.category) {
    primary = best.category; reasonCode = "rule:" + best.id;
    if (best.additionalRoles) best.additionalRoles.forEach(r => roles.add(r));
    evidence.push({ ruleId: best.id, ruleRevision: best.revision, methodDigest: METHOD_DIGEST, reason: best.reason, certainty: "declared" });
  } else if (isGeneratedPath(norm)) {
    primary = "generated"; reasonCode = "generated-path"; origin = "generated"; editPolicy = "generated-input-only";
  } else if (isVendorPath(norm)) {
    primary = "vendor"; reasonCode = "vendor-path"; origin = "vendor"; editPolicy = "vendor-patch";
  } else if (isTestPath(norm)) {
    primary = "test"; reasonCode = "test-path";
  } else if (isEvidencePath(norm)) {
    primary = "evidence"; reasonCode = "evidence-path"; editPolicy = "immutable";
  } else {
    const ext = extOf(norm);
    if (ext === ".md" || ext === ".txt" || ext === ".rst" || ext === ".html") { primary = "docs"; reasonCode = "docs-ext"; }
    else if ([".png",".jpg",".jpeg",".gif",".svg",".woff",".ttf",".ico"].includes(ext)) { primary = "asset"; reasonCode = "asset-ext"; }
    else if ([".cs",".ts",".tsx",".js",".jsx",".py",".c",".cpp",".h",".hpp"].includes(ext)) { primary = "source"; reasonCode = "source-ext"; }
    else if ([".json",".xml",".yaml",".yml",".props",".csproj",".config",".toml",".ini"].includes(ext)) { primary = "config"; reasonCode = "config-ext"; }
    else { primary = "unknown"; reasonCode = "unknown-no-rule"; }
  }

  roles.add(primary);
  if (origin === "unknown" && primary !== "secret" && primary !== "unknown") origin = "user";

  const ruleSetDigest = sha256(JSON.stringify(rules.map(r => r.id + ":" + r.revision).sort()));
  return { primaryCategory: primary, roles: [...roles], origin, sensitivity, editPolicy, reasonCode, evidence, ruleSetDigest };
}


export interface RuleValidationResult {
  valid: boolean;
  digest: string;
  errors: string[];
}

export function validateClassificationRules(rules: ClassificationRule[]): RuleValidationResult {
  const errors: string[] = [];
  const ids = new Set<string>();
  for (const r of rules) {
    if (ids.has(r.id)) errors.push("duplicate id: " + r.id);
    ids.add(r.id);
    if (!Number.isInteger(r.priority)) errors.push("non-integer priority: " + r.id);
    if (r.priority < 0 || r.priority > 1000) errors.push("invalid priority range: " + r.id);
    if (r.forceIgnore && r.forceSensitive) errors.push("forceIgnore+forceSensitive conflict: " + r.id);
    // expression validation
    if (r.selector.kind === "glob-v1") {
      try { new RegExp(r.selector.expression.replace(/\*/g, "x")); } catch { errors.push("invalid expression: " + r.id); }
      if (/[()]/.test(r.selector.expression) === false && r.selector.expression.includes("(")) errors.push("unsupported expr: " + r.id);
    }
    if (r.selector.kind === "exact-path" && r.selector.expression.includes("..")) errors.push("escape in exact path: " + r.id);
    if (!r.reason || r.reason.trim().length === 0) errors.push("missing reason: " + r.id);
    if (r.revision < 1) errors.push("invalid revision: " + r.id);
  }
  const digest = sha256(rules.map(r=>r.id+":"+r.revision+":"+r.priority).sort().join("|"));
  return { valid: errors.length === 0, digest, errors };
}
