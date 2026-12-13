// Build the F11① workspace runtime supply: fixed TS tree + manifest for the Host lease.
import { parseArgs } from "node:util";
import { fileURLToPath } from "node:url";
import { resolve } from "node:path";
import { buildWorkspaceRuntime } from "./lib/workspace-runtime.mjs";

const root = fileURLToPath(new URL("../", import.meta.url));
const { values } = parseArgs({ options: {
    source: { type: "string" }, target: { type: "string" },
} });
if (values.target === undefined || values.target.length === 0) {
    console.error("--target <empty directory> is required");
    process.exitCode = 2;
} else {
    try {
        const built = buildWorkspaceRuntime({
            sourceRoot: resolve(values.source ?? root), targetDirectory: resolve(values.target),
        });
        console.log(JSON.stringify({ schemaVersion: 1, ...built }));
    } catch (error) {
        console.error(error instanceof Error ? error.message : String(error));
        process.exitCode = 1;
    }
}
