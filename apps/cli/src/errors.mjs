// 错误码 → 退出码与中文恢复建议（手册 §5/§6 的单一定义）。

export const EXIT = {
    OK: 0,
    FAILED: 1,
    INVALID: 2,
    APPROVAL: 3,
    UNAVAILABLE: 4,
    UNKNOWN: 5,
    CANCELLED: 130,
};

const CATALOG = {
    InvalidInput: { exit: EXIT.INVALID, hint: "看字段错误和同版帮助，修正输入；保留原输入重新编辑" },
    UnknownCommand: { exit: EXIT.INVALID, hint: "打开帮助确认规范 ID 或唯一别名；未知命令不回退 shell" },
    InvalidCommandDefinition: { exit: EXIT.INVALID, hint: "该命令缺少中文释义或结构不合法，未进入可执行注册表" },
    PreviewStale: { exit: EXIT.INVALID, hint: "目标或配置已变化，生成新预览，不沿用旧批准" },
    PreviewMissing: { exit: EXIT.INVALID, hint: "未找到该预览；重新用 --preview 生成" },
    OperationConflict: { exit: EXIT.INVALID, hint: "同一操作 ID 对应不同冻结提交；保留原文件，不拿当前输入重建旧摘要" },
    PermissionDenied: { exit: EXIT.APPROVAL, hint: "查看预览/授权依据；帮助与只读查询不扩大权限" },
    CapabilityUnavailable: { exit: EXIT.UNAVAILABLE, hint: "打开依赖/支持矩阵确认缺项；不能把替代模拟说成实机" },
    CapabilityUnsupported: { exit: EXIT.UNAVAILABLE, hint: "后端不支持该动作；查看帮助中的可用性" },
    HostAuthorityUnavailable: { exit: EXIT.UNAVAILABLE, hint: "确认 Host 已启动且当前目录属于已绑定根；不要绕过 Host 直接启动 workspace" },
    OwnerIdentityMismatch: { exit: EXIT.UNAVAILABLE, hint: "确认 owner 描述与当前用户/登录会话一致；不要复用其他用户的根记录" },
    InvalidContract: { exit: EXIT.FAILED, hint: "Host 与 CLI 的协议不一致；使用同版本客户端与服务，不重试破坏性操作" },
    OperationFailed: { exit: EXIT.FAILED, hint: "查看 error.code 与原始证据；修正后建立新操作" },
    ResultUnknown: { exit: EXIT.UNKNOWN, hint: "查询权威状态恢复原操作；不能换 ID 绕过重复执行保护" },
    SessionAttachUncertain: { exit: EXIT.UNKNOWN, hint: "先以 session state 核对原操作状态；不要换操作 ID 重放" },
    Cancelled: { exit: EXIT.CANCELLED, hint: "查看已发生的副作用/部分产物，不把取消当回滚" },
};

export class ChipdeckError extends Error {
    constructor(code, message, details) {
        super(message);
        this.name = "ChipdeckError";
        this.code = CATALOG[code] ? code : "OperationFailed";
        this.exitCode = CATALOG[this.code].exit;
        this.hint = CATALOG[this.code].hint;
        this.details = details;
    }

    toJSON() {
        const error = { code: this.code, message: this.message, hint: this.hint };
        if (this.details !== undefined) error.details = this.details;
        return error;
    }
}

export function exitCodeFor(code) {
    return CATALOG[code]?.exit ?? EXIT.FAILED;
}
