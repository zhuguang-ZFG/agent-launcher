import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {fileURLToPath} from 'node:url';
import {join} from 'node:path';

const root=fileURLToPath(new URL('../',import.meta.url));
const source=relativePath=>readFileSync(join(root,relativePath),'utf8');

test('full gate accepts an isolated artifact root and derives its default runtime there',()=>{
 const gate=source('scripts/test.ps1');
 assert.match(gate,/\[string\]\$ArtifactDirectory/);
 assert.match(gate,/if\(-not\$RuntimeDirectory\)\s*\{\s*\$RuntimeDirectory=Join-Path \$artifactDirectory 'test-runtime'/);
});

test('all gate report producers receive the selected artifact root',()=>{
 const gate=source('scripts/test.ps1');
 const preflight=source('scripts/test-soak-preflight.ps1');
 const browser=source('scripts/test-browser.mjs');
 assert.match(gate,/test-soak-preflight\.ps1'\) -RuntimeDirectory \$runtime -ArtifactDirectory \$artifactDirectory/);
 assert.match(gate,/test-browser\.mjs'\) \$artifactDirectory/);
 assert.match(preflight,/\[string\]\$ArtifactDirectory/);
 assert.match(browser,/process\.argv\[2\]/);
 assert.match(browser,/writeFile\(path\.join\(report,'prototype-browser\.png'\)/);
 const chromeAt=browser.indexOf('Google/Chrome/Application/chrome.exe');
 const edgeAt=browser.indexOf('Microsoft/Edge/Application/msedge.exe');
 assert.ok(chromeAt>=0&&edgeAt>chromeAt);
});
