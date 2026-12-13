// 预编译 CLI 产品运行时：把扩展依赖的四个源码树编译为 ESM JavaScript，保持 packages/** 相对布局。
// 产物由 Pi 的 jiti 加载（Pi 始终用 jiti 装载扩展），但运行期不再解释 TypeScript 源码。
// 用法：node scripts/build-cli-runtime.mjs --target <runtime 目录>

import { existsSync, mkdirSync, rmSync, writeFileSync } from "node:fs";
import { spawnSync } from "node:child_process";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const repository = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const targetIndex = process.argv.indexOf("--target");
const target = targetIndex >= 0 ? resolve(process.argv[targetIndex + 1] ?? "") : undefined;
if (!target || process.argv[targetIndex + 1] === undefined) {
    console.error("用法：node scripts/build-cli-runtime.mjs --target <runtime 目录>");
    process.exit(2);
}

const tsc = join(repository, "node_modules", "typescript", "bin", "tsc");
if (!existsSync(tsc)) {
    console.error("缺少本地 TypeScript：先在仓库根运行 npm install，再组装 CLI 运行时");
    process.exit(2);
}

const packages = join(target, "packages");
rmSync(packages, { recursive: true, force: true });
mkdirSync(join(repository, "artifacts"), { recursive: true });
const configPath = join(repository, "artifacts", `runtime-tsconfig-${process.pid}.json`);
const config = {
    compilerOptions: {
        target: "ES2022",
        module: "ESNext",
        moduleResolution: "Bundler",
        rootDir: repository,
        outDir: target,
        allowImportingTsExtensions: true,
        rewriteRelativeImportExtensions: true,
        skipLibCheck: true,
        noCheck: true,
        declaration: false,
        sourceMap: false,
        types: ["node"],
        moduleDetection: "force",
    },
    include: ["contracts", "model-router/src", "embedded-tools/src", "prompt-system", "agent-runtime/src/tools", "cli-runtime/src"].map((tree) =>
        join(repository, "packages", tree, "**", "*.ts").replaceAll("\\", "/"),
    ),
};
writeFileSync(configPath, JSON.stringify(config, null, 2));
let status;
try {
    const result = spawnSync(process.execPath, [tsc, "-p", configPath], { cwd: repository, encoding: "utf8" });
    status = result.status;
    if (status !== 0) process.stderr.write(`${result.stdout ?? ""}${result.stderr ?? ""}`);
} finally {
    rmSync(configPath, { force: true });
}
if (status !== 0) process.exit(status ?? 1);
// 运行时 packages 树位于 ESM 作用域；Pi 的 jiti 用它决定 .js 的模块语义。
writeFileSync(join(packages, "package.json"), JSON.stringify({ type: "module" }, null, 2) + "\n");
const extension = join(packages, "cli-runtime", "src", "extension.js");
if (!existsSync(extension)) {
    console.error(`编译后缺少扩展入口：${extension}`);
    process.exit(1);
}
console.log(`runtime compiled: ${target}`);
