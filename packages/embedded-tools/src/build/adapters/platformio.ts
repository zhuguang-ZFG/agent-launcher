import {
    DEFAULT_MAX_BYTES,
    checkSize,
    diag,
    fail,
    hasErrors,
    ok,
    type ParseBase,
    type ParseDiagnostic,
} from "./common.ts";

export interface PlatformIoEnv {
    name: string;
    platform?: string;
    board?: string;
    framework?: string[];
    buildType?: string;
    uploadPort?: string;
    uploadProtocol?: string;
    monitorPort?: string;
    libDeps: string[];
    raw: Record<string, string>;
}

export interface PlatformIoResult extends ParseBase {
    format: "platformio-ini";
    defaultEnvs: string[];
    envs: PlatformIoEnv[];
    selectedConfigurations: PlatformIoEnv[];
    globalSections: string[];
}

export interface ParsePlatformIoOptions {
    maxBytes?: number;
}

function parseIni(input: string): { sections: Map<string, Record<string, string>>; order: string[]; errors: string[] } {
    const sections = new Map<string, Record<string, string>>();
    const order: string[] = [];
    const errors: string[] = [];
    let current: string | null = null;
    const lines = input.split(/\r?\n/u);
    for (let i = 0; i < lines.length; i++) {
        const rawLine = lines[i]!;
        const line = rawLine.trim();
        if (!line || line.startsWith(";") || line.startsWith("#")) continue;
        const sectionMatch = /^\[([^\]]+)\]$/u.exec(line);
        if (sectionMatch) {
            const name = sectionMatch[1]!.trim();
            if (!name) {
                errors.push(`Line ${i + 1}: empty section name.`);
                current = null;
                continue;
            }
            if (sections.has(name)) {
                errors.push(`Line ${i + 1}: duplicate section [${name}].`);
                current = name;
                continue;
            }
            sections.set(name, {});
            order.push(name);
            current = name;
            continue;
        }
        const eq = line.indexOf("=");
        if (eq < 0) {
            errors.push(`Line ${i + 1}: malformed line (missing '=').`);
            continue;
        }
        if (!current) {
            errors.push(`Line ${i + 1}: key/value outside of a section.`);
            continue;
        }
        const key = line.slice(0, eq).trim();
        const value = line.slice(eq + 1).trim();
        if (!key) {
            errors.push(`Line ${i + 1}: empty key.`);
            continue;
        }
        const section = sections.get(current)!;
        if (Object.prototype.hasOwnProperty.call(section, key)) {
            // Keep last but warn at caller level? record as duplicate marker by appending newline
            section[key] = value;
            errors.push(`Line ${i + 1}: duplicate key "${key}" in [${current}] (last value wins).`);
        } else {
            section[key] = value;
        }
    }
    return { sections, order, errors };
}

function splitList(value: string | undefined): string[] {
    if (!value) return [];
    return value
        .split(/[\n,]/u)
        .map((s) => s.trim())
        .filter((s) => s.length > 0);
}

function parseEnv(name: string, raw: Record<string, string>): PlatformIoEnv {
    const framework = splitList(raw.framework);
    const libDeps = splitList(raw.lib_deps);
    return {
        name,
        platform: raw.platform?.trim() || undefined,
        board: raw.board?.trim() || undefined,
        framework: framework.length > 0 ? framework : undefined,
        buildType: raw.build_type?.trim() || undefined,
        uploadPort: raw.upload_port?.trim() || undefined,
        uploadProtocol: raw.upload_protocol?.trim() || undefined,
        monitorPort: raw.monitor_port?.trim() || undefined,
        libDeps,
        raw: { ...raw },
    };
}

function isPinned(value: string | undefined): boolean {
    if (!value) return false;
    const v = value.trim();
    if (!v) return false;
    // Heuristic: pinned if has an exact version-ish constraint or commit/hash.
    // Reject wildcard-only or unbounded latest.
    if (v === "*" || v.toLowerCase() === "latest") return false;
    // Common platformio forms: espressif32@6.5.0, ^6.5.0, ~6.5.0, =6.5.0, 6.5.0, file://, git+...#<sha>
    if (/@\d/u.test(v)) return true;
    if (/[=~^]\s*\d/u.test(v)) return true;
    if (/^\d+\.\d+/u.test(v)) return true;
    if (/#[0-9a-f]{7,40}\b/iu.test(v)) return true;
    if (/^file:\/\//iu.test(v) || /^symlink:\/\//iu.test(v)) return true;
    if (/^https?:\/\/.*@[0-9a-f]{7,40}/iu.test(v)) return true;
    // "owner/repo" without ref is unpinned
    if (/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/u.test(v)) return false;
    return false;
}

export function parsePlatformIoIni(input: string, options: ParsePlatformIoOptions = {}): PlatformIoResult {
    const maxBytes = options.maxBytes ?? DEFAULT_MAX_BYTES;
    const diagnostics: ParseDiagnostic[] = [];
    const sizeIssue = checkSize(input, "platformio.ini", maxBytes);
    if (sizeIssue) {
        return fail(input, [sizeIssue], {
            format: "platformio-ini" as const,
            defaultEnvs: [],
            envs: [],
            selectedConfigurations: [],
            globalSections: [],
        });
    }

    const { sections, order, errors } = parseIni(input);
    for (const err of errors) {
        const isDuplicateSection = err.includes("duplicate section");
        const isDup = err.includes("duplicate");
        diagnostics.push(diag("MalformedInput", isDuplicateSection || !isDup ? "error" : "warning", err));
    }

    const envSections = order.filter((n) => n.startsWith("env:"));
    const globalSections = order.filter((n) => !n.startsWith("env:"));

    const platformioSection = sections.get("platformio");
    const defaultEnvs = splitList(platformioSection?.default_envs ?? platformioSection?.default_env);

    const envs: PlatformIoEnv[] = envSections.map((name) => parseEnv(name.slice("env:".length), sections.get(name) ?? {}));

    if (envs.length === 0) {
        diagnostics.push(diag("MissingRequiredField", "warning", "No [env:*] sections found; no PlatformIO environments detected."));
    }

    for (const env of envs) {
        if (!env.platform) {
            diagnostics.push(diag("MissingRequiredField", "warning", `Environment "${env.name}" has no platform.`, `env:${env.name}.platform`));
        } else if (!isPinned(env.platform)) {
            diagnostics.push(diag(
                "UnpinnedVersion",
                "warning",
                `Environment "${env.name}" platform "${env.platform}" is not pinned to a specific version.`,
                `env:${env.name}.platform`,
            ));
        }
        if (!env.board) {
            diagnostics.push(diag("MissingRequiredField", "warning", `Environment "${env.name}" has no board.`, `env:${env.name}.board`));
        }
        if (!env.framework || env.framework.length === 0) {
            diagnostics.push(diag("MissingRequiredField", "info", `Environment "${env.name}" declares no framework.`, `env:${env.name}.framework`));
        }
        if (env.uploadPort || env.uploadProtocol) {
            diagnostics.push(diag(
                "DependencyUnknown",
                "info",
                `Environment "${env.name}" declares upload settings; upload actions are withheld by this parser (no execution).`,
                `env:${env.name}.upload`,
            ));
        }
        for (const dep of env.libDeps) {
            if (!isPinned(dep) && !dep.startsWith("file://") && !dep.startsWith("symlink://")) {
                diagnostics.push(diag(
                    "DependencyUnknown",
                    "warning",
                    `Environment "${env.name}" lib_dep "${dep}" is not version-pinned; dependency resolution is unavailable.`,
                    `env:${env.name}.lib_deps`,
                ));
            }
        }
    }

    for (const def of defaultEnvs) {
        if (!envs.some((e) => e.name === def)) {
            diagnostics.push(diag("UnknownReference", "error", `default_envs references unknown environment "${def}".`));
        }
    }

    const selectedConfigurations = defaultEnvs.length > 0
        ? envs.filter((e) => defaultEnvs.includes(e.name))
        : envs;

    return ok(input, diagnostics, {
        format: "platformio-ini" as const,
        defaultEnvs,
        envs,
        selectedConfigurations,
        globalSections,
    });
}
