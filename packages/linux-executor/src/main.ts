import { createInterface } from "node:readline";
import { loadExecutorCapabilities } from "./capabilities.ts";
import { HelperError, realSystemFactsProvider } from "./inspect.ts";
import { realProcessRunner } from "./processes.ts";
import { handleRequestLine } from "./protocol.ts";

import type { ExecutorCapabilityRegistry } from "./capabilities.ts";

function fail(code: string, message: string): void {
    process.stderr.write(JSON.stringify({ ok: false, error: { code, message } }) + "\n");
    process.exitCode = 1;
}

function loadRegistry(manifestPath: string): ExecutorCapabilityRegistry | undefined {
    try {
        return loadExecutorCapabilities(manifestPath).registry;
    } catch (error) {
        const helperError = error instanceof HelperError;
        fail(helperError ? error.code : "ManifestInvalid",
            helperError ? error.message : "cannot load executor capability manifest");
        return undefined;
    }
}

// The startup manifest is the execution capability boundary. Without it the
// helper refuses to launch anything; an empty tool list allows inspect only.
const manifestPath = process.env.EMBIT_EXECUTOR_MANIFEST;
if (!manifestPath) {
    fail("ManifestInvalid", "EMBIT_EXECUTOR_MANIFEST must point at the helper startup manifest");
} else {
    const registry = loadRegistry(manifestPath);
    if (registry) {
        // Stdio JSON-line server: one request per line, one response per line.
        // Blank lines are ignored; malformed lines get a structured error
        // response and never terminate the loop. Requests are handled
        // sequentially.
        const deps = { facts: realSystemFactsProvider, runner: realProcessRunner, registry };
        const lines = createInterface({ input: process.stdin });
        for await (const line of lines) {
            const trimmed = line.trim();
            if (trimmed === "") continue;
            process.stdout.write(await handleRequestLine(trimmed, deps) + "\n");
        }
    }
}
