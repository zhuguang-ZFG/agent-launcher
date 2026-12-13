// E19-A-1 read-only environment probe. It never opens SSH, installs packages,
// or reads environment variables, credentials, or user configuration.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';

const execFileAsync = promisify(execFile);

export const PROBE_SCHEMA_VERSION = 'e19-a1.environment-probe.v1';
// Upstream Yocto 5.0.11 cites 90 Gbytes free to build an example image
// (core-image-sato for qemux86-64). This decimal-GB threshold is only a
// conservative precheck for that default build, not a universal install or
// build requirement; project plans can budget validated configurations such
// as rm_work separately. The memory threshold below is a conservative project
// precheck; upstream states 8 Gbytes RAM for its 4-core older-system baseline.
export const FULL_YOCTO_MIN_MEMORY_BYTES = 8 * 1024 ** 3;
export const FULL_YOCTO_MIN_DISK_BYTES = 90 * 1000 ** 3;
export const SMALL_BUILD_MIN_MEMORY_BYTES = 2 * 1024 ** 3;
export const SMALL_BUILD_MIN_DISK_BYTES = 10 * 1024 ** 3;

const TOOL_DEFINITIONS = [
    { name: 'node', candidates: ['node'], args: ['--version'] },
    { name: 'npm', candidates: ['npm.cmd', 'npm'], args: ['--version'] },
    { name: 'git', candidates: ['git'], args: ['--version'] },
    { name: 'python3', candidates: ['python3', 'python'], args: ['--version'] },
    { name: 'gcc', candidates: ['gcc'], args: ['--version'] },
    { name: 'g++', candidates: ['g++', 'c++'], args: ['--version'] },
    { name: 'make', candidates: ['make'], args: ['--version'] },
    { name: 'cmake', candidates: ['cmake'], args: ['--version'] },
    { name: 'ninja', candidates: ['ninja', 'ninja-build'], args: ['--version'] },
    { name: 'pkg-config', candidates: ['pkg-config', 'pkgconf'], args: ['--version'] },
    { name: 'tar', candidates: ['tar'], args: ['--version'] },
    { name: 'xz', candidates: ['xz'], args: ['--version'] },
    { name: 'rsync', candidates: ['rsync'], args: ['--version'] },
    { name: 'jq', candidates: ['jq'], args: ['--version'] },
    { name: 'zstd', candidates: ['zstd'], args: ['--version'] },
    { name: 'curl', candidates: ['curl'], args: ['--version'] },
];

const REQUIRED_TOOLS = new Set(['node', 'npm', 'git', 'python3', 'gcc', 'g++', 'make', 'tar', 'xz', 'curl']);

function firstVersion(value) {
    const match = String(value ?? '').match(/\d+\.\d+(?:\.\d+)?(?:[-+._][0-9A-Za-z.-]+)?/);
    return match?.[0] ?? null;
}

function safeError(error) {
    if (!error) return 'unknown-error';
    if (error.code === 'ENOENT') return 'command-not-found';
    if (error.code === 'ETIMEDOUT') return 'command-timeout';
    return 'command-failed';
}

async function runVersionCommand(command, args, timeoutMs = 3000) {
    try {
        const executable = process.platform === 'win32' && command.toLowerCase().endsWith('.cmd') ? 'cmd.exe' : command;
        const executableArgs = executable === 'cmd.exe'
            ? ['/d', '/s', '/c', [command, ...args].map(value => /\s/.test(value) ? `"${value}"` : value).join(' ')]
            : args;
        const result = await execFileAsync(executable, executableArgs, {
            cwd: process.cwd(),
            shell: false,
            windowsHide: true,
            timeout: timeoutMs,
            maxBuffer: 16 * 1024,
        });
        return { ok: true, version: firstVersion(`${result.stdout}\n${result.stderr}`) };
    } catch (error) {
        return { ok: false, reason: safeError(error) };
    }
}

async function probeTool(definition, commandRunner) {
    const failures = [];
    for (const command of definition.candidates) {
        const result = await commandRunner(command, definition.args);
        if (result.ok) {
            return {
                name: definition.name,
                command,
                available: true,
                version: result.version,
                versionKnown: Boolean(result.version),
            };
        }
        failures.push(result.reason ?? 'command-failed');
    }
    return {
        name: definition.name,
        command: null,
        available: false,
        version: null,
        versionKnown: false,
        reason: failures.every(reason => reason === 'command-not-found') ? 'command-not-found' : 'command-failed',
    };
}

function readDiskCapacity(root, statfs = fs.statfsSync) {
    try {
        const stats = statfs(root);
        const blockSize = Number(stats.bsize ?? stats.frsize ?? 0);
        const availableBlocks = Number(stats.bavail ?? stats.bfree ?? 0);
        const totalBlocks = Number(stats.blocks ?? 0);
        if (!Number.isSafeInteger(blockSize) || blockSize <= 0 || !Number.isSafeInteger(availableBlocks)) {
            return { available: false, root, reason: 'disk-capacity-unavailable' };
        }
        return {
            available: true,
            root,
            freeBytes: blockSize * availableBlocks,
            totalBytes: totalBlocks > 0 ? blockSize * totalBlocks : null,
        };
    } catch {
        return { available: false, root, reason: 'disk-capacity-unavailable' };
    }
}

function capabilityDecision(memoryBytes, disk) {
    const reasons = [];
    if (!Number.isFinite(memoryBytes)) reasons.push('memory-capacity-unavailable');
    else if (memoryBytes < SMALL_BUILD_MIN_MEMORY_BYTES) reasons.push('small-build-memory-below-2GiB');
    if (!disk.available) reasons.push('disk-capacity-unavailable');
    else if (disk.freeBytes < SMALL_BUILD_MIN_DISK_BYTES) reasons.push('small-build-disk-below-10GiB');
    const smallBuild = { ready: reasons.length === 0, blockedReasons: reasons };

    const fullReasons = [];
    if (!Number.isFinite(memoryBytes)) fullReasons.push('memory-capacity-unavailable');
    else if (memoryBytes < FULL_YOCTO_MIN_MEMORY_BYTES) fullReasons.push('full-yocto-memory-below-8GiB');
    if (!disk.available) fullReasons.push('disk-capacity-unavailable');
    else if (disk.freeBytes < FULL_YOCTO_MIN_DISK_BYTES) fullReasons.push('full-yocto-disk-below-90GB');
    return {
        smallBuild,
        fullYocto: { ready: fullReasons.length === 0, blockedReasons: fullReasons },
    };
}

export async function probeEnvironment(options = {}) {
    const platform = options.platform ?? process.platform;
    const arch = options.arch ?? process.arch;
    const cwd = path.resolve(options.cwd ?? process.cwd());
    const commandRunner = options.commandRunner ?? runVersionCommand;
    const now = options.now ?? (() => new Date().toISOString());
    const tools = [];
    for (const definition of TOOL_DEFINITIONS) tools.push(await probeTool(definition, commandRunner));

    const memoryBytes = Number(options.totalMemoryBytes ?? os.totalmem());
    const disk = options.disk ?? readDiskCapacity(path.parse(cwd).root);
    const capabilities = capabilityDecision(memoryBytes, disk);
    const blockedReasons = [];
    for (const tool of tools) {
        if (REQUIRED_TOOLS.has(tool.name) && !tool.available) blockedReasons.push(`missing-tool:${tool.name}`);
    }
    blockedReasons.push(...capabilities.fullYocto.blockedReasons.map(reason => `full-yocto:${reason}`));
    // This first cut inventories local tools and capacity only. Keep these
    // unverified E19 gates explicit instead of implying they were measured.
    blockedReasons.push('filesystem-semantics:not-probed');
    blockedReasons.push('process-tree-containment:not-probed');

    return {
        schemaVersion: PROBE_SCHEMA_VERSION,
        generatedAt: now(),
        mode: 'local-read-only',
        host: {
            platform,
            arch,
            osType: options.osType ?? os.type(),
            osRelease: options.osRelease ?? os.release(),
        },
        tools,
        capacity: {
            totalMemoryBytes: Number.isFinite(memoryBytes) ? memoryBytes : null,
            disk,
            capabilities,
        },
        transport: {
            ssh: 'not-probed',
            reason: 'E19-A-1 probe is local-only; no network or credential access is permitted',
        },
        filesystem: { semantics: 'not-probed' },
        processControl: { containment: 'not-probed' },
        wsl: { state: 'not-probed' },
        actions: { network: false, install: false, ssh: false },
        blockedReasons: [...new Set(blockedReasons)],
    };
}

function printUsage() {
    process.stdout.write('Usage: node scripts/e19/probe.mjs\n');
}

if (process.argv[1] && path.resolve(fileURLToPath(import.meta.url)) === path.resolve(process.argv[1])) {
    if (process.argv.slice(2).some(argument => argument === '--help' || argument === '-h')) {
        printUsage();
        process.exit(0);
    }
    if (process.argv.length > 2) {
        process.stderr.write('Only --help is supported; the probe is local and read-only.\n');
        process.exit(2);
    }
    const report = await probeEnvironment();
    process.stdout.write(`${JSON.stringify(report, null, 2)}\n`);
}
