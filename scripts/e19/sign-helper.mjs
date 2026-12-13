// Signs an E19-A helper distribution with an operator Ed25519 key. No
// network, no key generation, no trust-root publication.
//   node scripts/e19/sign-helper.mjs --distribution <dir> --private-key <pkcs8.pem>
import { parseArgs } from "node:util";
import { signHelperDistribution } from "../../packages/linux-executor/src/distribution.ts";

function usage() {
    return [
        "Usage: node scripts/e19/sign-helper.mjs --distribution <dir> --private-key <pkcs8 pem>",
        "Signs canonical metadata plus bundleDigest and writes signature into distribution.json.",
    ].join("\n");
}

let values;
try {
    ({ values } = parseArgs({
        options: {
            distribution: { type: "string" },
            "private-key": { type: "string" },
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
if (!values.distribution || !values["private-key"]) {
    process.stderr.write(`${usage()}\n`);
    process.exit(2);
}

try {
    const receipt = signHelperDistribution({
        distributionRoot: values.distribution,
        privateKeyPath: values["private-key"],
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
