// Run with node tests/AgentLauncher.Host.Tests/run-local-executor.mjs <Host.Tests.dll>.
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { buildWorkspaceRuntime } from "../../scripts/lib/workspace-runtime.mjs";
import { buildHelperDistribution, installHelperDistribution } from "../../packages/linux-executor/src/index.ts";

if (process.argv.length !== 3) throw new Error("Pass the compiled AgentLauncher.Host.Tests.dll path");
const root = fileURLToPath(new URL("../../", import.meta.url));
const sha256 = path => createHash("sha256").update(readFileSync(path)).digest("hex");
const pin = JSON.parse(readFileSync(join(root, "runtime/dotnet-host.json"), "utf8"));
const sdk = join(root, "artifacts/toolchains/dotnet-" + pin.sdkVersion, "dotnet.exe");
if (sha256(sdk) !== pin.executableSha256) throw new Error("Pinned .NET SDK digest mismatch");
const scratch = mkdtempSync(join(root, "artifacts/e19-local-"));
const runtime = join(scratch, "workspace");
const node = process.execPath;
const nodeDigest = sha256(node);
const { manifestSha256: runtimeDigest } = buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: runtime });
const { distributionRoot } = buildHelperDistribution({ sourceRoot: join(root, "packages/linux-executor"),
    outputRoot: join(scratch, "distribution") });
const { entry: helper, manifestPath: manifest } = installHelperDistribution({ distributionRoot,
    targetRoot: join(scratch, "installed"), abi: "glibc-test", tools: [{ toolId: "node", path: node, sha256: nodeDigest }] });
const appData = join(scratch, "appdata");
mkdirSync(appData);
const run = spawnSync(sdk, [resolve(process.argv[2]), "--linux-executor-bridge-checks", "--schemas",
    join(runtime, "packages/contracts/schemas")], { cwd: scratch, encoding: "utf8", windowsHide: true,
    env: { ...process.env, TEMP: scratch, TMP: scratch, APPDATA: appData, LOCALAPPDATA: appData, DOTNET_CLI_HOME: scratch,
        EMBIT_TEST_EXECUTOR_FIXTURE: JSON.stringify({ node, nodeDigest, runtime, runtimeDigest, helper, manifest }) } });
if (run.error) throw run.error;
if (run.stderr) process.stderr.write(run.stderr);
const report = join(scratch, "report.json");
writeFileSync(report, run.stdout);
const { total, passed, failed, checks } = JSON.parse(run.stdout);
const transfer = checks.find(check => check.name.startsWith("E19 local Host workspace"));
console.log(JSON.stringify({ report, total, passed, failed, transfer, errors: checks.filter(check => !check.passed) }));
if (run.status !== 0 || !transfer?.passed || failed !== 0) process.exitCode = 1;
