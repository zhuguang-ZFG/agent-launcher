import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));
const core = join(root, 'src', 'AgentLauncher.Core');

function sourceFiles(directory) {
    return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
        const full = join(directory, entry.name);
        if (entry.isDirectory()) return entry.name === 'bin' || entry.name === 'obj' ? [] : sourceFiles(full);
        return entry.isFile() && entry.name.endsWith('.cs') ? [full] : [];
    });
}

test('Core keeps the BCL-only boundary without UI, disk, or process access', () => {
    const project = readFileSync(join(core, 'AgentLauncher.Core.csproj'), 'utf8');
    assert.doesNotMatch(project, /<ProjectReference\b|<PackageReference\b/u,
        'Core must not reference UI, disk, or process packages');
    const forbidden = /\b(?:System\.Windows|PresentationFramework|System\.IO|System\.Diagnostics\.Process|Microsoft\.Win32)\b/u;
    for (const file of sourceFiles(core)) {
        assert.doesNotMatch(readFileSync(file, 'utf8'), forbidden,
            `${file} reaches outside the BCL-only Core boundary`);
    }
});
