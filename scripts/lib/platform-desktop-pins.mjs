import { createHash } from 'node:crypto';
import { closeSync, lstatSync, openSync, readdirSync, readFileSync, readSync } from 'node:fs';
import { join } from 'node:path';

export const WEBVIEW2_PIN_PATH = 'runtime/webview2-fixed.json';

export function readWebView2Pin(root) {
    const pin = JSON.parse(readFileSync(join(root, WEBVIEW2_PIN_PATH)));
    if (pin?.schemaVersion !== 1 || typeof pin.directory !== 'string' || typeof pin.runtime !== 'object' || pin.runtime === null) {
        throw new Error('Invalid fixed WebView2 pin contract');
    }
    return pin;
}

function fileDigest(path, buffer) {
    const hash = createHash('sha256');
    const fd = openSync(path, 'r');
    try {
        let count;
        while ((count = readSync(fd, buffer)) > 0) hash.update(buffer.subarray(0, count));
        return hash.digest('hex');
    } finally {
        closeSync(fd);
    }
}

// Builds verify local bytes independently of the checkout's provisioning declaration.
export function verifyWebView2Payload(root) {
    if (!lstatSync(root).isDirectory() || !lstatSync(join(root, 'runtime')).isDirectory()) {
        throw new Error('WebView2 pin directories must not be links');
    }
    const pinStat = lstatSync(join(root, WEBVIEW2_PIN_PATH));
    if (!pinStat.isFile() || pinStat.nlink !== 1) throw new Error('WebView2 pin must be a regular, unlinked file');
    const { directory, runtime } = readWebView2Pin(root);
    const isDigest = value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value);
    if (directory !== 'apps/desktop/resources/webview2-fixed' || runtime.kind !== 'webview2-fixed-version' ||
        runtime.architecture !== 'x64' || !['provisioned', 'unprovisioned'].includes(runtime.state) ||
        typeof runtime.version !== 'string' || !/^\d+\.\d+\.\d+\.\d+$/.test(runtime.version) ||
        !isDigest(runtime.sha256) || !Array.isArray(runtime.files) || !runtime.files.length) {
        throw new Error('Invalid WebView2 build pin');
    }
    const expected = new Map();
    const names = new Set();
    for (const file of runtime.files) {
        if (typeof file?.path !== 'string' || /[\\:\x00-\x1f]/.test(file.path) ||
            file.path.split('/').some(part => !part || /[. ]$/.test(part)) ||
            names.has(file.path.toLowerCase()) || !isDigest(file.sha256)) {
            throw new Error('Invalid or duplicate WebView2 file pin');
        }
        names.add(file.path.toLowerCase());
        expected.set(file.path, file.sha256);
    }
    const inventory = createHash('sha256');
    for (const path of [...expected.keys()].sort()) inventory.update(path + ':' + expected.get(path) + '\n');
    if (inventory.digest('hex') !== runtime.sha256) throw new Error('WebView2 inventory digest mismatch');

    let base = root;
    for (const part of directory.split('/')) {
        base = join(base, part);
        const stat = lstatSync(base, { throwIfNoEntry: false });
        if (!stat?.isDirectory()) throw new Error('WebView2 directory missing or linked: ' + base);
    }
    const buffer = Buffer.allocUnsafe(1024 * 1024);
    function visit(folder, prefix) {
        for (const name of readdirSync(folder)) {
            const path = join(folder, name);
            const relative = prefix + name;
            const stat = lstatSync(path);
            if (stat.isDirectory()) {
                visit(path, relative + '/');
                continue;
            }
            if (!stat.isFile() || stat.nlink !== 1) throw new Error('WebView2 link or special file: ' + relative);
            if (!expected.has(relative)) throw new Error('WebView2 unexpected file: ' + relative);
            if (fileDigest(path, buffer) !== expected.get(relative)) throw new Error('WebView2 file digest mismatch: ' + relative);
            expected.delete(relative);
        }
    }
    visit(base, '');
    if (expected.size) throw new Error('WebView2 file missing: ' + expected.keys().next().value);
    return { ...runtime, state: 'provisioned' };
}

export function evaluateWebView2(root) {
    let pin;
    try { pin = readWebView2Pin(root); } catch (error) { return { state: 'invalid', version: null, reason: error.message }; }
    const { runtime, directory } = pin;
    if (runtime.state !== 'provisioned') {
        return { state: 'blocked', version: runtime.version ?? null, reason: 'fixed WebView2 runtime not provisioned (F13 packaging input)' };
    }
    if (typeof runtime.version !== 'string' || !/^\d+\.\d+\.\d+\.\d+$/.test(runtime.version) ||
        !/^[a-f0-9]{64}$/i.test(runtime.sha256 ?? '') || !Array.isArray(runtime.files) || runtime.files.length === 0) {
        return { state: 'invalid', version: runtime.version ?? null, reason: 'provisioned pin lacks a version, payload digest and file list' };
    }
    const base = join(root, directory);
    const directoryStat = lstatSync(base, { throwIfNoEntry: false });
    if (!directoryStat?.isDirectory()) {
        return { state: 'invalid', version: runtime.version, reason: `runtime directory missing: ${directory}` };
    }
    for (const file of runtime.files) {
        if (typeof file?.path !== 'string' || !/^[a-f0-9]{64}$/i.test(file.sha256 ?? '')) {
            return { state: 'invalid', version: runtime.version, reason: 'runtime file entry lacks path or digest' };
        }
        const path = join(base, file.path);
        if (!lstatSync(path, { throwIfNoEntry: false })?.isFile()) {
            return { state: 'invalid', version: runtime.version, reason: `runtime file missing: ${file.path}` };
        }
        const digest = createHash('sha256').update(readFileSync(path)).digest('hex');
        if (digest !== file.sha256.toLowerCase()) {
            return { state: 'invalid', version: runtime.version, reason: `runtime file digest mismatch: ${file.path}` };
        }
    }
    return { state: 'ready', version: runtime.version, reason: null };
}
