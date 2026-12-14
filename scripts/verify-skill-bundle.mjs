// Package gate for bundled skills. Exits non-zero on any provenance failure so
// build-cli.ps1 cannot copy an unreviewed, empty, or unpinned skill directory.
// `--bundle` and `--repository` point at an installed package layout; the
// defaults verify the repository source bundle.
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { verifySkillBundle } from './lib/skill-bundle.mjs';

const root = fileURLToPath(new URL('../', import.meta.url));
let values;
try {
    ({ values } = parseArgs({ options: {
        bundle: { type: 'string' },
        repository: { type: 'string' },
    } }));
} catch (error) {
    process.stderr.write(`SKILL_BUNDLE_ARGUMENT: ${error.message}\n`);
    process.exit(2);
}
const bundle = resolve(values.bundle ?? join(root, 'docs/assets/chipdeck/skills'));
const repository = resolve(values.repository ?? root);
try {
    const receipt = verifySkillBundle({ sourceRoot: bundle, repositoryRoot: repository });
    process.stdout.write(`${JSON.stringify(receipt)}\n`);
} catch (error) {
    const code = typeof error?.code === 'string' ? error.code : 'SKILL_BUNDLE_FAILED';
    const message = error instanceof Error ? error.message : String(error);
    process.stderr.write(`${code}: ${message}\n`);
    process.exitCode = 1;
}
