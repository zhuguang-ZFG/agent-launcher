// Installs a built E19-A helper distribution into a NEW target root and
// writes the absolute startup manifest. No network, no privilege change, no
// overwrite of an existing target. Tool entries are operator-supplied:
//   --tool cmake=/usr/bin/cmake@<sha256>
import { parseArgs } from "node:util";
import { installHelperDistribution } from "../../packages/linux-executor/src/distribution.ts";

function usage() {
    return [
        "Usage: node scripts/e19/install-helper.mjs --distribution <dir> --target <absolute dir> --abi <abi> [--tool <id>=<absolute path>@<sha256>]... [--public-key <pem>] [--require-signature]",
        "The target must not exist. Writes files plus executor-manifest.json. With --public-key, the Ed25519 signature is verified; --require-signature also rejects unsigned distributions.",
    ].join("\n");
}

function parseTool(value) {
    const separator = value.indexOf("=");
    const at = value.lastIndexOf("@");
    if (separator <= 0 || at <= separator + 1) throw new Error(`invalid --tool value: ${value}`);
    return {
        toolId: value.slice(0, separator),
        path: value.slice(separator + 1, at),
        sha256: value.slice(at + 1),
    };
}

let values;
try {
    ({ values } = parseArgs({
        options: {
            distribution: { type: "string" },
            target: { type: "string" },
            abi: { type: "string" },
            tool: { type: "string", multiple: true },
            "public-key": { type: "string" },
            "require-signature": { type: "boolean" },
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
if (!values.distribution || !values.target || !values.abi) {
    process.stderr.write(`${usage()}\n`);
    process.exit(2);
}

let tools;
try {
    tools = (values.tool ?? []).map(parseTool);
} catch (error) {
    process.stderr.write(`${error.message}\n${usage()}\n`);
    process.exit(2);
}

try {
    const receipt = installHelperDistribution({
        distributionRoot: values.distribution,
        targetRoot: values.target,
        abi: values.abi,
        tools,
        ...(values["public-key"] ? { publicKeyPath: values["public-key"] } : {}),
        ...(values["require-signature"] ? { requireSignature: true } : {}),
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
