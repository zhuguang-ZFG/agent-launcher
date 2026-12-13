// Builds a deterministic E19-A helper distribution under artifacts/. No
// network, no install, no target paths. Run from the repository root:
//   node scripts/e19/build-helper.mjs --output artifacts/e19-helper/<version>
import { parseArgs } from "node:util";
import { fileURLToPath } from "node:url";
import { buildHelperDistribution } from "../../packages/linux-executor/src/distribution.ts";

function usage() {
    return [
        "Usage: node scripts/e19/build-helper.mjs --output <dir> [--platform linux-x64] [--node-version 24.14.0] [--helper-version <version>]",
        "Builds <dir>/bundle and <dir>/distribution.json; refuses an existing output directory.",
    ].join("\n");
}

let values;
try {
    ({ values } = parseArgs({
        options: {
            output: { type: "string", short: "o" },
            platform: { type: "string" },
            "node-version": { type: "string" },
            "helper-version": { type: "string" },
            help: { type: "boolean", short: "h" },
        },
        strict: true,
    }));
} catch (error) {
    process.stderr.write(`${error.message}\n${usage()}\n`);
    process.exit(2);
}

if (values.help) {
    process.stdout.write(`${usage()}\n`);
    process.exit(0);
}
if (!values.output) {
    process.stderr.write(`${usage()}\n`);
    process.exit(2);
}

try {
    const receipt = buildHelperDistribution({
        sourceRoot: fileURLToPath(new URL("../../packages/linux-executor/", import.meta.url)),
        outputRoot: values.output,
        ...(values.platform ? { platform: values.platform } : {}),
        ...(values["node-version"] ? { nodeVersion: values["node-version"] } : {}),
        ...(values["helper-version"] ? { helperVersion: values["helper-version"] } : {}),
    });
    process.stdout.write(`${JSON.stringify(receipt, null, 2)}\n`);
} catch (error) {
    process.stderr.write(`${JSON.stringify({
        ok: false,
        code: error?.code ?? "DistributionWriteFailed",
        message: error?.message ?? String(error),
    })}\n`);
    process.exitCode = 1;
}
