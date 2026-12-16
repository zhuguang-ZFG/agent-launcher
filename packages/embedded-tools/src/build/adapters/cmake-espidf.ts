import {
    DEFAULT_MAX_BYTES,
    PARSER_VERSION,
    asArray,
    asNonEmptyString,
    asString,
    checkSize,
    diag,
    fail,
    hasErrors,
    isRecord,
    ok,
    type ParseBase,
    type ParseDiagnostic,
} from "./common.ts";

export interface CMakeConfigurePreset {
    name: string;
    generator?: string;
    toolchainFile?: string;
    binaryDir?: string;
    cacheVariablesKeys: string[];
    inherits: string[];
    hidden: boolean;
}

export interface CMakeBuildPreset {
    name: string;
    configurePreset?: string;
    targets: string[];
    inherits: string[];
    hidden: boolean;
}

export interface CMakePresetsResult extends ParseBase {
    format: "cmake-presets";
    version?: number;
    cmakeMinimumRequired?: { major?: number; minor?: number; patch?: number };
    selectedConfigurations: CMakeConfigurePreset[];
    configurePresets: CMakeConfigurePreset[];
    buildPresets: CMakeBuildPreset[];
}

export interface ParseCMakePresetsOptions {
    maxBytes?: number;
}

const KNOWN_CACHE_TOOLCHAIN_KEYS = new Set([
    "CMAKE_TOOLCHAIN_FILE",
    "TOOLCHAIN_FILE",
]);

function readCacheToolchain(cacheVariables: unknown): string | undefined {
    if (!isRecord(cacheVariables)) return undefined;
    for (const [key, raw] of Object.entries(cacheVariables)) {
        if (!KNOWN_CACHE_TOOLCHAIN_KEYS.has(key)) continue;
        if (typeof raw === "string") return raw;
        if (isRecord(raw)) {
            const value = asString(raw.value);
            if (value !== undefined) return value;
        }
    }
    return undefined;
}

function collectInherits(value: unknown): string[] {
    if (typeof value === "string") return value.trim() ? [value] : [];
    if (Array.isArray(value)) return value.filter((v): v is string => typeof v === "string" && v.trim().length > 0);
    return [];
}

function normalizeConfigurePreset(raw: unknown, index: number, diagnostics: ParseDiagnostic[]): CMakeConfigurePreset | null {
    if (!isRecord(raw)) {
        diagnostics.push(diag("MalformedInput", "error", `configurePresets[${index}] must be an object.`));
        return null;
    }
    const name = asNonEmptyString(raw.name);
    if (!name) {
        diagnostics.push(diag("MissingRequiredField", "error", `configurePresets[${index}] is missing a non-empty name.`));
        return null;
    }
    const generator = asString(raw.generator);
    const cacheVariables = raw.cacheVariables;
    const toolchainFile = asString(raw.toolchainFile) ?? readCacheToolchain(cacheVariables);
    const binaryDir = asString(raw.binaryDir);
    const hidden = raw.hidden === true;
    const inherits = collectInherits(raw.inherits);
    const cacheVariablesKeys = isRecord(cacheVariables) ? Object.keys(cacheVariables).sort() : [];
    return { name, generator, toolchainFile, binaryDir, cacheVariablesKeys, inherits, hidden };
}

function normalizeBuildPreset(raw: unknown, index: number, diagnostics: ParseDiagnostic[]): CMakeBuildPreset | null {
    if (!isRecord(raw)) {
        diagnostics.push(diag("MalformedInput", "error", `buildPresets[${index}] must be an object.`));
        return null;
    }
    const name = asNonEmptyString(raw.name);
    if (!name) {
        diagnostics.push(diag("MissingRequiredField", "error", `buildPresets[${index}] is missing a non-empty name.`));
        return null;
    }
    const configurePreset = asString(raw.configurePreset);
    const targetsRaw = raw.targets;
    const targets = Array.isArray(targetsRaw)
        ? targetsRaw.filter((t): t is string => typeof t === "string")
        : typeof targetsRaw === "string" && targetsRaw.trim()
            ? [targetsRaw]
            : [];
    const hidden = raw.hidden === true;
    const inherits = collectInherits(raw.inherits);
    return { name, configurePreset, targets, inherits, hidden };
}

function detectCycles(
    names: string[],
    edges: Map<string, string[]>,
    kind: string,
    diagnostics: ParseDiagnostic[],
): void {
    const visiting = new Set<string>();
    const visited = new Set<string>();
    const stack: string[] = [];
    const dfs = (name: string) => {
        if (visited.has(name)) return;
        if (visiting.has(name)) {
            const idx = stack.indexOf(name);
            const cycle = [...stack.slice(idx >= 0 ? idx : 0), name];
            diagnostics.push(diag("CycleDetected", "error", `${kind} inheritance cycle detected: ${cycle.join(" -> ")}.`));
            return;
        }
        visiting.add(name);
        stack.push(name);
        for (const dep of edges.get(name) ?? []) {
            if (!names.includes(dep)) continue; // missing ref reported elsewhere
            dfs(dep);
        }
        stack.pop();
        visiting.delete(name);
        visited.add(name);
    };
    for (const name of names) dfs(name);
}

export function parseCMakePresets(input: string, options: ParseCMakePresetsOptions = {}): CMakePresetsResult {
    const maxBytes = options.maxBytes ?? DEFAULT_MAX_BYTES;
    const diagnostics: ParseDiagnostic[] = [];
    const sizeIssue = checkSize(input, "CMakePresets.json", maxBytes);
    if (sizeIssue) {
        return fail(input, [sizeIssue], {
            format: "cmake-presets" as const,
            selectedConfigurations: [],
            configurePresets: [],
            buildPresets: [],
        });
    }

    let parsed: unknown;
    try {
        parsed = JSON.parse(input) as unknown;
    } catch (err) {
        diagnostics.push(diag("MalformedInput", "error", `CMakePresets.json is not valid JSON: ${(err as Error).message}`));
        return fail(input, diagnostics, {
            format: "cmake-presets" as const,
            selectedConfigurations: [],
            configurePresets: [],
            buildPresets: [],
        });
    }

    if (!isRecord(parsed)) {
        return fail(input, [diag("MalformedInput", "error", "CMakePresets.json root must be an object.")], {
            format: "cmake-presets" as const,
            selectedConfigurations: [],
            configurePresets: [],
            buildPresets: [],
        });
    }

    const version = typeof parsed.version === "number" ? parsed.version : undefined;
    if (typeof parsed.version !== "number" || !Number.isInteger(parsed.version) || parsed.version < 1) {
        diagnostics.push(diag("MalformedInput", "error", "CMakePresets.json version must be a positive integer."));
    }

    const cmakeMinimumRequired = isRecord(parsed.cmakeMinimumRequired)
        ? {
            major: typeof parsed.cmakeMinimumRequired.major === "number" ? parsed.cmakeMinimumRequired.major : undefined,
            minor: typeof parsed.cmakeMinimumRequired.minor === "number" ? parsed.cmakeMinimumRequired.minor : undefined,
            patch: typeof parsed.cmakeMinimumRequired.patch === "number" ? parsed.cmakeMinimumRequired.patch : undefined,
        }
        : undefined;

    const configureRaw = asArray(parsed.configurePresets) ?? [];
    if (parsed.configurePresets !== undefined && !Array.isArray(parsed.configurePresets)) {
        diagnostics.push(diag("MalformedInput", "error", "configurePresets must be an array when present."));
    }
    const buildRaw = asArray(parsed.buildPresets) ?? [];
    if (parsed.buildPresets !== undefined && !Array.isArray(parsed.buildPresets)) {
        diagnostics.push(diag("MalformedInput", "error", "buildPresets must be an array when present."));
    }

    const configurePresets: CMakeConfigurePreset[] = [];
    const configureNames = new Set<string>();
    for (let i = 0; i < configureRaw.length; i++) {
        const p = normalizeConfigurePreset(configureRaw[i], i, diagnostics);
        if (!p) continue;
        if (configureNames.has(p.name)) {
            diagnostics.push(diag("MalformedInput", "error", `Duplicate configurePreset name "${p.name}".`));
        } else {
            configureNames.add(p.name);
            configurePresets.push(p);
        }
    }

    const buildPresets: CMakeBuildPreset[] = [];
    const buildNames = new Set<string>();
    for (let i = 0; i < buildRaw.length; i++) {
        const p = normalizeBuildPreset(buildRaw[i], i, diagnostics);
        if (!p) continue;
        if (buildNames.has(p.name)) {
            diagnostics.push(diag("MalformedInput", "error", `Duplicate buildPreset name "${p.name}".`));
        } else {
            buildNames.add(p.name);
            buildPresets.push(p);
        }
    }

    // Reference checks.
    const configureNameList = configurePresets.map((p) => p.name);
    for (const p of configurePresets) {
        for (const inh of p.inherits) {
            if (!configureNames.has(inh)) {
                diagnostics.push(diag("UnknownReference", "error", `configurePreset "${p.name}" inherits unknown preset "${inh}".`));
            }
        }
    }
    for (const p of buildPresets) {
        for (const inh of p.inherits) {
            if (!buildNames.has(inh)) {
                diagnostics.push(diag("UnknownReference", "error", `buildPreset "${p.name}" inherits unknown buildPreset "${inh}".`));
            }
        }
        if (p.configurePreset && !configureNames.has(p.configurePreset)) {
            diagnostics.push(diag("UnknownReference", "error", `buildPreset "${p.name}" references unknown configurePreset "${p.configurePreset}".`));
        }
    }

    detectCycles(configureNameList, new Map(configurePresets.map((p) => [p.name, p.inherits])), "configurePreset", diagnostics);
    detectCycles(buildPresets.map((p) => p.name), new Map(buildPresets.map((p) => [p.name, p.inherits])), "buildPreset", diagnostics);

    // Generator / toolchain pinning hints.
    for (const p of configurePresets) {
        if (p.hidden) continue;
        const hasGenerator = typeof p.generator === "string" && p.generator.trim().length > 0;
        const inheritsGenerator = p.inherits.length > 0; // may inherit; conservative: warn only if no generator and no inherits
        if (!hasGenerator && !inheritsGenerator) {
            diagnostics.push(diag(
                "UnpinnedVersion",
                "warning",
                `configurePreset "${p.name}" has no generator and no inherits; generator is not pinned.`,
                `configurePresets.${p.name}.generator`,
            ));
        }
        if (hasGenerator && /\$\{[^}]+\}/u.test(p.generator!)) {
            diagnostics.push(diag(
                "UnpinnedVersion",
                "warning",
                `configurePreset "${p.name}" generator contains a macro expansion; generator is not fully pinned.`,
                `configurePresets.${p.name}.generator`,
            ));
        }
    }

    const selectedConfigurations = configurePresets.filter((p) => !p.hidden);

    return ok(input, diagnostics, {
        format: "cmake-presets" as const,
        version,
        cmakeMinimumRequired,
        selectedConfigurations,
        configurePresets,
        buildPresets,
    });
}

// ---- ESP-IDF ----

export interface EspIdfComponentLockEntry {
    name: string;
    version?: string;
    source?: string;
    hash?: string;
}

export interface EspIdfResult extends ParseBase {
    format: "esp-idf";
    target?: string;
    sdkconfigPathHint: string;
    idfPyHint: string;
    sdkconfig: Record<string, string>;
    componentLock?: { entries: EspIdfComponentLockEntry[] };
    projectDescription?: { target?: string; projectName?: string; projectVersion?: string };
    selectedConfigurations: Array<{ name: string; target?: string; sdkconfigKeys: number }>;
}

export interface ParseEspIdfProjectInput {
    sdkconfig: string;
    projectDescription?: string;
    idfComponentLock?: string;
}

export interface ParseEspIdfOptions {
    maxBytes?: number;
}

function parseSdkconfig(text: string, diagnostics: ParseDiagnostic[]): Record<string, string> {
    const out: Record<string, string> = {};
    const lines = text.split(/\r?\n/u);
    for (let i = 0; i < lines.length; i++) {
        const line = lines[i]!;
        const trimmed = line.trim();
        if (!trimmed || trimmed.startsWith("#")) {
            // sdkconfig comment form: # CONFIG_FOO is not set
            const m = /^#\s+(CONFIG_[A-Za-z0-9_]+)\s+is not set\s*$/u.exec(trimmed);
            if (m) out[m[1]!] = "n";
            continue;
        }
        const m = /^(CONFIG_[A-Za-z0-9_]+)=(.*)$/u.exec(trimmed);
        if (m) {
            out[m[1]!] = m[2]!;
            continue;
        }
        // non-empty non-comment non-CONFIG lines are suspicious but keep as diagnostic
        if (trimmed.length > 0) {
            diagnostics.push(diag("MalformedInput", "warning", `sdkconfig line ${i + 1} is not a recognized CONFIG assignment.`));
        }
    }
    return out;
}

function parseIdfComponentLock(text: string, diagnostics: ParseDiagnostic[]): { entries: EspIdfComponentLockEntry[] } | undefined {
    let parsed: unknown;
    try {
        parsed = JSON.parse(text) as unknown;
    } catch (err) {
        diagnostics.push(diag("MalformedInput", "error", `idf_component.yml lock/dependencies JSON is invalid: ${(err as Error).message}`));
        return undefined;
    }
    if (!isRecord(parsed)) {
        diagnostics.push(diag("MalformedInput", "error", "idf component lock root must be an object."));
        return undefined;
    }
    // dependencies.lock style or dependencies map; accept both shapes.
    const deps = isRecord(parsed.dependencies) ? parsed.dependencies : parsed;
    const entries: EspIdfComponentLockEntry[] = [];
    for (const [name, value] of Object.entries(deps)) {
        if (name === "manifest_hash" || name === "target" || name === "version") continue;
        if (!isRecord(value)) {
            if (typeof value === "string") {
                entries.push({ name, version: value });
            }
            continue;
        }
        const version = asString(value.version);
        const source = asString(value.source) ?? asString(value.registry_url);
        const hash = asString(value.hash) ?? asString(value.component_hash);
        entries.push({ name, version, source, hash });
        if (!version) {
            diagnostics.push(diag("UnpinnedVersion", "warning", `Component "${name}" has no pinned version.`, `components.${name}.version`));
        }
        if (!hash && !version) {
            diagnostics.push(diag("DependencyUnknown", "warning", `Component "${name}" has neither version nor hash.`, `components.${name}`));
        }
    }
    entries.sort((a, b) => a.name.localeCompare(b.name));
    return { entries };
}

function parseProjectDescription(text: string, diagnostics: ParseDiagnostic[]): { target?: string; projectName?: string; projectVersion?: string } | undefined {
    let parsed: unknown;
    try {
        parsed = JSON.parse(text) as unknown;
    } catch (err) {
        diagnostics.push(diag("MalformedInput", "error", `project_description.json is invalid: ${(err as Error).message}`));
        return undefined;
    }
    if (!isRecord(parsed)) {
        diagnostics.push(diag("MalformedInput", "error", "project_description.json root must be an object."));
        return undefined;
    }
    return {
        target: asString(parsed.target),
        projectName: asString(parsed.project_name) ?? asString(parsed.projectName),
        projectVersion: asString(parsed.project_version) ?? asString(parsed.projectVersion),
    };
}

export function parseEspIdfProject(input: ParseEspIdfProjectInput, options: ParseEspIdfOptions = {}): EspIdfResult {
    const maxBytes = options.maxBytes ?? DEFAULT_MAX_BYTES;
    const diagnostics: ParseDiagnostic[] = [];

    for (const [label, value] of [
        ["sdkconfig", input.sdkconfig],
        ["project_description.json", input.projectDescription],
        ["idf component lock", input.idfComponentLock],
    ] as const) {
        if (typeof value !== "string") continue;
        const sizeIssue = checkSize(value, label, maxBytes);
        if (sizeIssue) diagnostics.push(sizeIssue);
    }
    if (hasErrors(diagnostics)) {
        return fail(input.sdkconfig ?? "", diagnostics, {
            format: "esp-idf" as const,
            sdkconfigPathHint: "sdkconfig",
            idfPyHint: "idf.py",
            sdkconfig: {},
            selectedConfigurations: [],
        });
    }

    const sdkconfig = parseSdkconfig(input.sdkconfig, diagnostics);
    const target = sdkconfig["CONFIG_IDF_TARGET"]
        ? sdkconfig["CONFIG_IDF_TARGET"]!.replace(/^"|"$/gu, "")
        : undefined;
    if (!target) {
        diagnostics.push(diag("MissingRequiredField", "warning", "sdkconfig does not declare CONFIG_IDF_TARGET; target hint is unavailable.", "CONFIG_IDF_TARGET"));
    }

    const projectDescription = input.projectDescription ? parseProjectDescription(input.projectDescription, diagnostics) : undefined;
    const componentLock = input.idfComponentLock ? parseIdfComponentLock(input.idfComponentLock, diagnostics) : undefined;

    if (projectDescription?.target && target && projectDescription.target !== target) {
        diagnostics.push(diag(
            "MalformedInput",
            "warning",
            `project_description target "${projectDescription.target}" differs from sdkconfig CONFIG_IDF_TARGET "${target}".`,
            "target",
        ));
    }

    if (!componentLock) {
        diagnostics.push(diag(
            "DependencyUnknown",
            "warning",
            "No idf component lock input provided; component versions are not pinned/verified.",
            "idf_component_lock",
        ));
    } else if (componentLock.entries.length === 0) {
        diagnostics.push(diag(
            "DependencyUnknown",
            "info",
            "idf component lock contains no dependency entries.",
            "idf_component_lock",
        ));
    }

    return ok(input.sdkconfig, diagnostics, {
        format: "esp-idf" as const,
        target,
        sdkconfigPathHint: "sdkconfig",
        idfPyHint: "idf.py",
        sdkconfig,
        componentLock,
        projectDescription,
        selectedConfigurations: [{ name: target ? `espidf-${target}` : "espidf-default", target, sdkconfigKeys: Object.keys(sdkconfig).length }],
    });
}
