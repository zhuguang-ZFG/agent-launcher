import { parseArgs } from 'node:util';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { preparePiModelData } from './prepare-pi-model-data.mjs';

const repository = fileURLToPath(new URL('../', import.meta.url));
const digest = (bytes) => createHash('sha256').update(bytes).digest('hex');
const patches = [
    ['packages/coding-agent/src/cli/args.ts', [
        ['\tprint?: boolean;\n', '\tprint?: boolean;\n\t/** Keep piped stdin text verbatim instead of trimming it. */\n\tstdinRaw?: boolean;\n'],
        ['\t\t} else if (arg === "--export" && i + 1 < args.length) {',
            '\t\t} else if (arg === "--stdin-raw") {\n\t\t\tresult.stdinRaw = true;\n\t\t} else if (arg === "--export" && i + 1 < args.length) {'],
        ['  --print, -p                    Non-interactive mode: process prompt and exit\n',
            '  --print, -p                    Non-interactive mode: process prompt and exit\n  --stdin-raw                    Use piped stdin bytes verbatim as the prompt (no trim)\n'],
    ]],
    ['packages/coding-agent/src/main.ts', [
        ['async function readPipedStdin(): Promise<string | undefined> {', 'async function readPipedStdin(raw = false): Promise<string | undefined> {'],
        ['resolve(data.trim() || undefined);', 'resolve(raw ? (data || undefined) : (data.trim() || undefined));'],
        ['stdinContent = await readPipedStdin();', 'stdinContent = await readPipedStdin(parsed.stdinRaw);'],
    ]],
];

// preparePiModelData verifies the original source tree and returns a fresh physical copy.
// Compute every replacement before writing either file; a different upstream input fails closed.
export async function preparePiRuntime(root, lockPath, destination) {
    const generated = await preparePiModelData(root, lockPath, destination);
    const files = patches.map(([path, replacements]) => {
        const original = readFileSync(join(generated.piRoot, path), 'utf8');
        let content = original;
        for (const [before, after] of replacements) {
            const index = content.indexOf(before);
            if (index < 0 || content.indexOf(before, index + before.length) !== -1) {
                throw new Error(`Pinned Pi raw-stdin adapter no longer matches: ${path}`);
            }
            content = content.replace(before, after);
        }
        return { path, content, inputSha256: digest(original), outputSha256: digest(content) };
    });
    for (const file of files) writeFileSync(join(generated.piRoot, file.path), file.content);
    const runtimeAdapter = {
        id: 'raw-stdin-v1',
        sha256: digest(readFileSync(fileURLToPath(import.meta.url))),
        files: files.map(({ content, ...file }) => file),
    };
    writeFileSync(join(generated.piRoot, 'pi-runtime-patches.json'), JSON.stringify({
        schemaVersion: 1, commit: generated.commit, catalogLockSha256: generated.catalogLockSha256, runtimeAdapter,
    }, null, 2) + '\n', { flag: 'wx' });
    return { ...generated, runtimeAdapter };
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    try {
        const { values } = parseArgs({ options: {
            'input-manifest': { type: 'string' }, 'output-directory': { type: 'string' },
        } });
        if (!values['input-manifest'] || !values['output-directory']) {
            throw new Error('Usage: node scripts/prepare-pi-runtime.mjs --input-manifest <lock.json> --output-directory <new staging path>');
        }
        const result = await preparePiRuntime(repository, resolve(values['input-manifest']), resolve(values['output-directory']));
        console.log(JSON.stringify(result));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
