// 组装与发行目录同构的 runtime/：源码包、提示词包、随包技能与扩展。
// 供 CLI 夹具（只验证分发）和真实 bundle 测试（验证扩展加载）共用；每个进程只组装一次。

import { cpSync, mkdirSync, mkdtempSync, realpathSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { runtimeExtensionPath } from "../../../apps/cli/src/runtime-profile.mjs";

export const repository = fileURLToPath(new URL("../../../", import.meta.url));

/** 把运行所需源码与资产复制到目标 runtime 目录，保持与发行包相同的相对路径。 */
export function materializeRuntime(target: string): string {
    mkdirSync(target, { recursive: true });
    const copy = (source: string, relative: string) => {
        cpSync(join(repository, source), join(target, relative), { recursive: true });
    };
    copy(join("packages", "embedded-tools", "src"), join("packages", "embedded-tools", "src"));
    const sourceManifest = join("packages", "workspace-service", "src", "content", "source-manifest.ts");
    copy(sourceManifest, sourceManifest);
    copy(join("packages", "contracts", "src"), join("packages", "contracts", "src"));
    copy(join("packages", "contracts", "schemas"), join("packages", "contracts", "schemas"));
    copy(join("packages", "prompt-system", "src"), join("packages", "prompt-system", "src"));
    copy(join("packages", "agent-runtime", "src", "tools"), join("packages", "agent-runtime", "src", "tools"));
    copy(join("packages", "cli-runtime", "src"), join("packages", "cli-runtime", "src"));
    copy(join("packages", "prompt-system", "resources", "modes-v2"), join("prompts", "modes-v2"));
    copy(join("docs", "assets", "chipdeck", "skills"), "skills");
    return target;
}

let shared: string | undefined;

/** 进程级共享运行时目录；资产只读，测试不得写入。 */
export function sharedRuntime(): string {
    if (shared === undefined) {
        const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-tests-runtime-"));
        materializeRuntime(directory);
        shared = directory;
    }
    return shared;
}

export function sharedExtensionPath(): string {
    // 测试运行时只复制 TypeScript 源码；产品发行目录是 build-cli-runtime 预编译的 extension.js。
    return runtimeExtensionPath(sharedRuntime());
}
