import { createHash } from 'node:crypto';
import { lstatSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

export const WEBVIEW2_PIN_PATH = 'runtime/webview2-fixed.json';

export function readWebView2Pin(root) {
    const pin = JSON.parse(readFileSync(join(root, WEBVIEW2_PIN_PATH)));
    if (pin?.schemaVersion !== 1 || typeof pin.directory !== 'string' || typeof pin.runtime !== 'object' || pin.runtime === null) {
        throw new Error('Invalid fixed WebView2 pin contract');
    }
    return pin;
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
