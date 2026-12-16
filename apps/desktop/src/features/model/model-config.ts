import {
    MODEL_PROTOCOLS,
    type ModelConfigTestResult,
    type ModelConfigView,
    type ModelCredentialState,
    type ModelProtocol,
} from "../../bridge/schemas.ts";

export type ModelFormField = "provider" | "baseUrl" | "protocol" | "model" | "apiKey";

export interface ModelForm {
    provider: string;
    baseUrl: string;
    protocol: ModelProtocol;
    model: string;
    apiKey: string;
}

export const EMPTY_MODEL_FORM: ModelForm = {
    provider: "embit",
    baseUrl: "",
    protocol: "openai-completions",
    model: "",
    apiKey: "",
};

const CONTROL_CHARS = /[\u0000-\u001f\u007f-\u009f]/;
const WHITESPACE_OR_CONTROL = /[\s\u0000-\u001f\u007f-\u009f]/u;

function characterCount(text: string): number {
    return Array.from(text).length;
}

function isValidBaseUrl(value: string): boolean {
    const trimmed = value.trim();
    const length = characterCount(trimmed);
    if (length < 1 || length > 2048) return false;
    if (WHITESPACE_OR_CONTROL.test(trimmed) || trimmed.includes("#") || trimmed.includes("@")) return false;
    let rest: string;
    if (trimmed.startsWith("http://")) rest = trimmed.slice("http://".length);
    else if (trimmed.startsWith("https://")) rest = trimmed.slice("https://".length);
    else return false;
    const authorityEnd = rest.search(/[/?]/);
    const authority = authorityEnd === -1 ? rest : rest.slice(0, authorityEnd);
    if (!authority) return false;
    if (authority.startsWith("[")) return authority.indexOf("]") > 1;
    return authority.split(":", 1)[0].length > 0;
}

export function formFromView(view: ModelConfigView): ModelForm {
    if (view.state !== "ready") return { ...EMPTY_MODEL_FORM };
    return {
        provider: view.provider,
        baseUrl: view.baseUrl,
        protocol: view.protocol === "" ? "openai-completions" : view.protocol,
        model: view.model,
        apiKey: "",
    };
}

export function validateModelForm(form: ModelForm): Partial<Record<ModelFormField, string>> {
    const errors: Partial<Record<ModelFormField, string>> = {};

    const provider = form.provider.trim();
    if (!provider) {
        errors.provider = "供应商标识不能为空。";
    } else if (characterCount(provider) > 64) {
        errors.provider = "供应商标识不能超过 64 个字符。";
    } else if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(provider)) {
        errors.provider = "供应商标识需以字母或数字开头，仅可包含字母、数字、点、下划线和连字符。";
    }

    const baseUrl = form.baseUrl.trim();
    if (!baseUrl) {
        errors.baseUrl = "API 地址不能为空。";
    } else if (characterCount(baseUrl) > 2048) {
        errors.baseUrl = "API 地址不能超过 2048 个字符。";
    } else if (!isValidBaseUrl(baseUrl)) {
        errors.baseUrl = "API 地址仅支持 http:// 或 https://，需包含主机名，且不能包含用户名、空白或 # 片段。";
    }

    if (!(MODEL_PROTOCOLS as readonly string[]).includes(form.protocol)) {
        errors.protocol = "请选择受支持的协议。";
    }

    const model = form.model.trim();
    if (!model) {
        errors.model = "模型 ID 不能为空。";
    } else if (characterCount(model) > 256) {
        errors.model = "模型 ID 不能超过 256 个字符。";
    } else if (model.startsWith("-")) {
        errors.model = "模型 ID 不能以 - 开头。";
    } else if (WHITESPACE_OR_CONTROL.test(model)) {
        errors.model = "模型 ID 不能包含空白或控制字符。";
    }

    const apiKey = form.apiKey.trim();
    if (apiKey) {
        if (characterCount(apiKey) > 4096) {
            errors.apiKey = "API 密钥不能超过 4096 个字符。";
        } else if (CONTROL_CHARS.test(apiKey)) {
            errors.apiKey = "API 密钥不能包含换行或控制字符。";
        }
    }

    return errors;
}

export function credentialLabel(credential: ModelCredentialState): string {
    switch (credential) {
        case "host-protected": return "已保存到本机凭据库";
        case "configured": return "已在配置文件中设置";
        case "missing": return "未设置";
        case "unreadable": return "凭据无法读取，请重新输入密钥";
    }
}

export function testResultText(result: ModelConfigTestResult): string {
    switch (result.state) {
        case "ok": return `连接成功：「${result.text}」（${result.elapsedMs} 毫秒）`;
        case "unconfigured": return "模型配置不完整或缺少 API 密钥，请先保存配置。";
        case "unavailable": return "当前环境无法执行连接测试，请检查安装包或配置目录。";
        case "failed": return "连接测试失败，请检查服务地址、协议、模型和 API 密钥。";
        case "unknown": return "测试结果未知：请求可能已发出，请先核对模型用量后再重试。";
    }
}
