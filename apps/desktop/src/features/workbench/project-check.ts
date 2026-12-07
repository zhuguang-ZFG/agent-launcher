export type TargetFormat = "cmake" | "keil" | "iar" | "make" | "unknown";

export interface ProfileTarget {
    readonly id: string;
    readonly format: TargetFormat;
    readonly adapter: string | null;
}

export interface ProfileSnapshot {
    readonly formatVersion: number;
    readonly targets: readonly ProfileTarget[];
}

export interface ProjectCheckFinding {
    readonly targetId: string;
    readonly state: "checked" | "format-unknown" | "adapter-missing";
    readonly detail: string;
}

export type ProjectCheckResult =
    | {
        readonly state: "checked";
        readonly scope: readonly string[];
        readonly findings: readonly ProjectCheckFinding[];
    }
    | { readonly state: "skipped" }
    | { readonly state: "unavailable"; readonly reason: string };

// 测试注入的禁触端口：只读检查不得调用其中任何一个；生产接线不传。
export interface ForbiddenPorts {
    readonly runHook: () => void;
    readonly vendorTool: () => void;
    readonly install: () => void;
    readonly model: () => void;
    readonly device: () => void;
    readonly egress: () => void;
    readonly writeFile: () => void;
}

// 只读工程检查边界：画像来自已就绪服务；未接入时解释未实现，绝不输出空的通过报告。
// 检查过程不触达工程 hook、厂商工具、安装、模型、设备或外发网络，也不写工程文件。
export class ProjectCheck {
    #skipped = false;
    readonly #serviceAvailable: boolean;
    readonly #forbidden: ForbiddenPorts | null;

    constructor(options: { serviceAvailable: boolean; forbidden?: ForbiddenPorts }) {
        this.#serviceAvailable = options.serviceAvailable;
        this.#forbidden = options.forbidden ?? null;
    }

    get forbiddenPorts(): ForbiddenPorts | null {
        return this.#forbidden;
    }

    get skipped(): boolean {
        return this.#skipped;
    }

    skip(): ProjectCheckResult {
        this.#skipped = true;
        return { state: "skipped" };
    }

    // 重新进入就是再跑一次只读检查；skip 不会伪造结果。
    check(profile: ProfileSnapshot | null): ProjectCheckResult {
        this.#skipped = false;
        if (!this.#serviceAvailable) {
            return { state: "unavailable", reason: "工程画像服务未接入；无法给出检查结果，不以空的通过报告代替。" };
        }
        if (!profile || !Number.isInteger(profile.formatVersion) || !Array.isArray(profile.targets)) {
            return { state: "unavailable", reason: "工程画像不可读；请重新生成画像后再检查。" };
        }
        const findings = profile.targets.map((target): ProjectCheckFinding => {
            if (target.format === "unknown") {
                return { targetId: target.id, state: "format-unknown", detail: `目标 ${target.id} 的工程格式无法识别；仅列出未识别，不猜测构建方式。` };
            }
            if (target.adapter === null) {
                return { targetId: target.id, state: "adapter-missing", detail: `目标 ${target.id} 缺少 ${target.format} 适配器；本包不安装工具或替代适配器。` };
            }
            return { targetId: target.id, state: "checked", detail: `目标 ${target.id}（${target.format}）完成只读格式核对。` };
        });
        return {
            state: "checked",
            scope: Object.freeze([
                "只读：解析画像与目标格式",
                "未运行工程脚本或 hook",
                "未调用厂商工具、未安装依赖",
                "未请求模型、未访问设备、未外发数据",
                "未写入工程文件",
            ]),
            findings: Object.freeze(findings.map((finding) => Object.freeze(finding))),
        };
    }
}
