// CLI 产品运行时扩展：强制 Embit 组合系统提示，只注册根内只读工具，显式加载随包技能。
// 由 Pi 的 --extension 以 jiti 加载；参数全部来自 CLI 进程注入的环境，不发现任何用户资源。

import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { dirname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { ContractError } from "../../contracts/src/index.ts";
import { buildCliPromptProfile } from "../../prompt-system/src/profile.ts";
import type { CliPromptProfile, CliSkillSelection } from "../../prompt-system/src/profile.ts";
import { inspectFirmwareTool } from "../../agent-runtime/src/tools/firmware-inspect.ts";
import { inspectTool } from "../../agent-runtime/src/tools/inspect.ts";
import { readTool, realProjectRoot } from "../../agent-runtime/src/tools/read.ts";
import { ercLines } from "../../embedded-tools/src/kicad-erc.ts";
import { localSimulationLines } from "../../embedded-tools/src/ngspice.ts";

const profileEnv = "EMBIT_CLI_PROFILE";
const runtimeRootEnv = "EMBIT_CLI_RUNTIME_ROOT";
// 模型 API 只接受 [A-Za-z0-9_-] 的函数名，点号会被真实 provider 以 400 拒绝；
// 线上名用下划线，产品契约里的逻辑 ID 仍是 project.inspect / project.read / firmware.inspect。
const toolNames = ["project_inspect", "project_read", "firmware_inspect"] as const;
const skillTextLimit = 256 * 1024;
const maxEnvLength = 16 * 1024;

interface CliRuntimeConfig {
    readonly workMode: string;
    readonly domain?: string | null;
    readonly projectRoot?: string;
    readonly skills?: readonly string[];
    readonly inputTokenLimit?: number;
}

interface SkillManifestEntry {
    readonly id: string;
    readonly name: string;
    readonly version: string;
    readonly path: string;
    readonly sha256: string;
    readonly bytes: number;
}

interface SkillManifest {
    readonly schemaVersion: number;
    readonly skills: readonly SkillManifestEntry[];
}

interface PiToolDefinition {
    readonly name: string;
    readonly label: string;
    readonly description: string;
    readonly promptSnippet?: string;
    readonly parameters: Record<string, unknown>;
    execute(toolCallId: string, params: Record<string, unknown>, signal?: AbortSignal): Promise<unknown>;
}

interface PiExtensionApi {
    registerTool(definition: PiToolDefinition): void;
    getActiveTools(): string[];
    setActiveTools(names: string[]): void;
    on(event: "session_start" | "before_agent_start", handler: (event: unknown, ctx: unknown) => unknown): void;
}

const domainTemplates: Record<string, string> = {
    mcu: "chipdeck.domains.mcu",
    linux: "chipdeck.domains.linux",
    plc: "chipdeck.domains.plc",
    fpga: "chipdeck.domains.programmable-logic",
    "programmable-logic": "chipdeck.domains.programmable-logic",
};

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function denied(message: string): never {
    throw new ContractError("PermissionDenied", message);
}

function aborted(signal: AbortSignal | undefined): void {
    if (signal?.aborted === true) throw new ContractError("OperationConflict", "tool execution was cancelled");
}

function toolError(toolCallId: string, error: unknown): unknown {
    const code = error instanceof ContractError ? error.code : "ToolFailed";
    const message = error instanceof ContractError ? error.message : "the tool failed";
    const bounded = message.slice(0, 512);
    return {
        content: [{ type: "text", text: JSON.stringify({ toolCallId, error: { code, message: bounded } }) }],
        details: { toolCallId, code, message: bounded },
        structuredContent: { toolCallId, error: { code, message: bounded } },
        isError: true,
    };
}

/** 运行时根目录：产品内为 runtime/（本文件位于 runtime/packages/cli-runtime/src）。 */
function runtimeRoot(): string {
    const override = process.env[runtimeRootEnv];
    if (override !== undefined && override.length > 0) {
        if (override.length > 4096) invalid(`${runtimeRootEnv} is too long`);
        return resolve(override);
    }
    return resolve(dirname(fileURLToPath(import.meta.url)), "../../..");
}

function readConfig(): CliRuntimeConfig {
    const raw = process.env[profileEnv];
    if (raw === undefined || raw.trim().length === 0) invalid(`${profileEnv} is required`);
    if (raw.length > maxEnvLength) invalid(`${profileEnv} is too long`);
    let parsed: unknown;
    try {
        parsed = JSON.parse(raw);
    } catch {
        return invalid(`${profileEnv} is not valid JSON`);
    }
    if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) invalid(`${profileEnv} must be an object`);
    const record = parsed as Record<string, unknown>;
    if (typeof record.workMode !== "string" || record.workMode.length === 0 || record.workMode.length > 32) {
        invalid(`${profileEnv}.workMode must be a bounded string`);
    }
    if (record.domain !== undefined && record.domain !== null && (typeof record.domain !== "string" || record.domain.length > 64)) {
        invalid(`${profileEnv}.domain must be a bounded string or null`);
    }
    if (record.projectRoot !== undefined && (typeof record.projectRoot !== "string" || record.projectRoot.length > 4096)) {
        invalid(`${profileEnv}.projectRoot must be a bounded string`);
    }
    if (record.inputTokenLimit !== undefined && (!Number.isInteger(record.inputTokenLimit) || (record.inputTokenLimit as number) < 1024 || (record.inputTokenLimit as number) > 2_000_000)) {
        invalid(`${profileEnv}.inputTokenLimit must be an integer within bounds`);
    }
    const skills = record.skills ?? [];
    if (!Array.isArray(skills) || skills.length > 5) invalid(`${profileEnv}.skills must be a bounded array`);
    for (const skill of skills) {
        if (typeof skill !== "string" || !/^[a-z0-9][a-z0-9._-]{0,127}$/u.test(skill)) invalid(`${profileEnv}.skills has an invalid entry`);
    }
    return {
        workMode: record.workMode,
        domain: record.domain as string | null | undefined,
        projectRoot: record.projectRoot as string | undefined,
        skills: skills as string[],
        inputTokenLimit: record.inputTokenLimit as number | undefined,
    };
}

function loadSkillManifest(skillsRoot: string): SkillManifest {
    const manifestPath = join(skillsRoot, "manifest.json");
    const manifest = JSON.parse(readFileSync(manifestPath, "utf8")) as SkillManifest;
    if (manifest === null || typeof manifest !== "object" || !Array.isArray(manifest.skills)) {
        invalid("the bundled skill manifest is malformed");
    }
    return manifest;
}

/** 只读取产品随包技能：目录由扩展自身位置决定，名称由清单匹配，摘要与字节数必须一致。 */
function loadSkills(skillsRoot: string, selected: readonly string[]): CliSkillSelection[] {
    if (selected.length === 0) return [];
    const manifest = loadSkillManifest(skillsRoot);
    const root = resolve(skillsRoot);
    return selected.map(name => {
        const entry = manifest.skills.find(candidate => candidate.name === name || candidate.id === name);
        if (entry === undefined) invalid(`skill ${name} is not bundled`);
        const file = resolve(root, entry.path);
        if (!file.startsWith(root + sep)) denied(`skill ${name} escapes the bundled skills directory`);
        const bytes = readFileSync(file);
        if (bytes.byteLength > skillTextLimit) denied(`skill ${name} exceeds the supported size`);
        if (bytes.byteLength !== entry.bytes) denied(`skill ${name} does not match the bundled manifest`);
        const digest = createHash("sha256").update(bytes).digest("hex");
        if (digest !== entry.sha256) denied(`skill ${name} does not match the bundled manifest`);
        return { id: entry.id, version: entry.version, text: bytes.toString("utf8") };
    });
}

function buildProfile(config: CliRuntimeConfig, root: string, projectRoot: string): CliPromptProfile {
    const domainTemplateId = config.domain === undefined || config.domain === null || config.domain.length === 0
        ? undefined
        : domainTemplates[config.domain] ?? config.domain;
    return buildCliPromptProfile({
        bundleDirectory: join(root, "prompts", "modes-v2"),
        workMode: config.workMode as never,
        domainTemplateId,
        projectRoot,
        skills: loadSkills(join(root, "skills"), config.skills ?? []),
        inputTokenLimit: config.inputTokenLimit,
        toolNames: [...toolNames],
    });
}

function createTools(projectRoot: string): PiToolDefinition[] {
    const inspect: PiToolDefinition = {
        name: "project_inspect",
        label: "Inspect project path",
        description: "Inspect metadata for a path inside the project root and list at most 200 direct directory entries.",
        promptSnippet: "project_inspect {path} - show project path metadata and a shallow directory listing",
        parameters: {
            type: "object",
            properties: {
                path: { type: "string", minLength: 1, maxLength: 4096, description: "Path relative to the project root." },
            },
            required: ["path"],
            additionalProperties: false,
        },
        async execute(toolCallId, params, signal) {
            try {
                aborted(signal);
                const result = inspectTool(projectRoot, { path: params.path as string });
                const structuredContent = { toolCallId, ...result };
                return {
                    content: [{ type: "text", text: JSON.stringify(structuredContent) }],
                    details: structuredContent,
                    structuredContent,
                };
            } catch (error) {
                return toolError(toolCallId, error);
            }
        },
    };
    const read: PiToolDefinition = {
        name: "project_read",
        label: "Read project file",
        description: "Read a UTF-8/UTF-16/GBK text file inside the project root, optionally limited to a line range. Read a complete ngspice operating point log to obtain simulation values. Show the user temperature, voltages and currents with units and source lines. Label these as simulated, never measured.",
        promptSnippet: "project_read {path, startLine?, endLine?} - read a text file inside the project root",
        parameters: {
            type: "object",
            properties: {
                path: { type: "string", minLength: 1, maxLength: 4096, description: "Path relative to the project root." },
                startLine: { type: "integer", minimum: 1, description: "First line to return (1-based)." },
                endLine: { type: "integer", minimum: 1, description: "Last line to return (inclusive)." },
            },
            required: ["path"],
            additionalProperties: false,
        },
        async execute(toolCallId, params, signal) {
            try {
                aborted(signal);
                const result = readTool(projectRoot, {
                    path: params.path as string,
                    startLine: params.startLine as number | undefined,
                    endLine: params.endLine as number | undefined,
                });
                if (result.erc) process.stderr.write(ercLines(result.erc).join("\n") + "\n");
                if (result.simulation) {
                    aborted(signal);
                    process.stderr.write(localSimulationLines(result.simulation).join("\n") + "\n");
                }
                const structuredContent = { toolCallId, ...result };
                return {
                    content: [{ type: "text", text: JSON.stringify(structuredContent) }],
                    details: structuredContent,
                    structuredContent,
                };
            } catch (error) {
                return toolError(toolCallId, error);
            }
        },
    };
    const firmwareInspect: PiToolDefinition = {
        name: "firmware_inspect",
        label: "Inspect firmware",
        description: "Inspect a firmware file inside the project root and return parsed facts with byte-level provenance (sha256, sizeBytes, project-relative path).",
        promptSnippet: "firmware_inspect {path} - inspect firmware bytes inside the project root",
        parameters: {
            type: "object",
            properties: {
                path: { type: "string", minLength: 1, maxLength: 4096, description: "Firmware file path relative to the project root." },
            },
            required: ["path"],
            additionalProperties: false,
        },
        async execute(toolCallId, params, signal) {
            try {
                aborted(signal);
                const result = await inspectFirmwareTool(projectRoot, { path: params.path as string }, signal);
                const structuredContent = { toolCallId, ...result };
                const isError = "error" in result;
                return {
                    content: [{ type: "text", text: JSON.stringify(structuredContent) }],
                    details: structuredContent,
                    structuredContent,
                    ...(isError ? { isError: true } : {}),
                };
            } catch (error) {
                return toolError(toolCallId, error);
            }
        },
    };
    return [inspect, read, firmwareInspect];
}

/** 工具集是权限边界：显式收窄到三个只读工具，再核对运行时确认生效。 */
function enforceToolBoundary(pi: PiExtensionApi): void {
    const expected = [...toolNames];
    pi.setActiveTools(expected);
    const sorted = [...pi.getActiveTools()].sort();
    const wanted = [...expected].sort();
    if (sorted.length !== wanted.length || sorted.some((name, index) => name !== wanted[index])) {
        denied(`the CLI runtime expected only ${wanted.join(", ")}, found ${sorted.join(", ") || "none"}`);
    }
}

export default function embitExtension(pi: PiExtensionApi): void {
    const root = runtimeRoot();
    const config = readConfig();
    const projectRoot = realProjectRoot(config.projectRoot ?? process.cwd());
    const profile = buildProfile(config, root, projectRoot);
    for (const tool of createTools(projectRoot)) pi.registerTool(tool);
    pi.on("session_start", () => enforceToolBoundary(pi));
    pi.on("before_agent_start", () => {
        enforceToolBoundary(pi);
        return { systemPrompt: profile.systemPrompt };
    });
}
