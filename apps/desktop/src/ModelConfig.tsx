import { useEffect, useRef, useState, type FormEvent } from "react";
import {
    modelConfigGet, modelConfigSave, modelConfigTest,
    type ModelConfigSaveRequest, type ModelConfigSaveResult, type ModelProtocol, type ModelConfigView,
} from "./bridge";
import { MODEL_PROTOCOLS } from "./bridge/schemas.ts";
import {
    credentialLabel, EMPTY_MODEL_FORM, formFromView, testResultText, validateModelForm,
    type ModelForm, type ModelFormField,
} from "./features/model/model-config.ts";
import "./model-config.css";

const FIELD_ORDER: readonly ModelFormField[] = ["provider", "baseUrl", "protocol", "model", "apiKey"];

const PROTOCOL_LABELS: Record<ModelProtocol, string> = {
    "openai-completions": "OpenAI Chat Completions",
    "openai-responses": "OpenAI Responses",
    "anthropic-messages": "Anthropic Messages",
    "google-generative-ai": "Google Generative AI",
};

const UNAVAILABLE_MESSAGES = {
    preview: "当前为浏览器预览模式，无法读写本机模型配置；请在桌面应用中进行配置。",
    "agent-dir": "无法确定 Agent 配置目录，请检查环境变量或用户目录配置。",
    "invalid-settings": "settings.json 配置文件损坏或格式无效；为避免覆盖现有内容，未做任何修改。损坏的配置文件不会被覆盖，请先修复或备份。",
    "invalid-models": "models.json 配置文件损坏或格式无效；为避免覆盖现有内容，未做任何修改。损坏的配置文件不会被覆盖，请先修复或备份。",
    io: "读取模型配置失败，请检查文件权限或磁盘状态后重试。",
} satisfies Record<Extract<ModelConfigView, { state: "unavailable" }>["reason"], string>;

const INVALID_FIELD_MESSAGES: Record<ModelFormField, string> = {
    provider: "供应商标识无效：需以字母或数字开头，仅包含字母、数字、点、下划线和连字符，且不超过 64 个字符。",
    baseUrl: "API 地址无效：仅支持 http:// 或 https://，需包含主机名，且不能包含用户名、空白或 # 片段。",
    protocol: "协议无效，请选择受支持的协议。",
    model: "模型 ID 无效：不能为空、不能以 - 开头、不能包含空白或控制字符，且不超过 256 个字符。",
    apiKey: "API 密钥无效：不能包含换行或控制字符，且不超过 4096 个字符。",
};

const SAVE_FAILED_MESSAGES = {
    "agent-dir": "无法确定 Agent 配置目录，请检查环境变量或用户目录配置。",
    "invalid-config": "配置文件损坏或格式无效，已取消保存，损坏的配置文件不会被覆盖。",
    credential: "凭据保存失败，请检查系统凭据服务后再试。",
    io: "保存配置失败，请检查文件权限或磁盘状态后再试。",
    preview: "浏览器预览模式无法保存本机模型配置，请在桌面应用中操作。",
} satisfies Record<Extract<ModelConfigSaveResult, { state: "failed" }>["reason"], string>;

type Notice = { kind: "status" | "error"; text: string };

export default function ModelConfig({ onClose }: { onClose: () => void }) {
    const [view, setView] = useState<ModelConfigView | null>(null);
    const [form, setForm] = useState<ModelForm>(() => ({ ...EMPTY_MODEL_FORM }));
    const [fieldErrors, setFieldErrors] = useState<Partial<Record<ModelFormField, string>>>({});
    const [notice, setNotice] = useState<Notice | null>(null);
    const [testFeedback, setTestFeedback] = useState<Notice | null>(null);
    const [busy, setBusy] = useState<"idle" | "saving" | "testing">("idle");
    const [focusRequest, setFocusRequest] = useState<{ field: ModelFormField; token: number } | null>(null);

    const alive = useRef(true);
    const operationLock = useRef(false);
    const focusToken = useRef(0);
    const initialFocusDone = useRef(false);
    const dialogRef = useRef<HTMLElement>(null);
    const providerRef = useRef<HTMLInputElement>(null);
    const baseUrlRef = useRef<HTMLInputElement>(null);
    const protocolRef = useRef<HTMLSelectElement>(null);
    const modelRef = useRef<HTMLInputElement>(null);
    const apiKeyRef = useRef<HTMLInputElement>(null);

    const saving = busy === "saving";
    const testing = busy === "testing";
    const isBusy = busy !== "idle";
    const ready = view?.state === "ready" ? view : null;
    const savedForm = ready ? formFromView(ready) : null;
    const dirty = Boolean(savedForm && (
        form.provider.trim() !== savedForm.provider ||
        form.baseUrl.trim() !== savedForm.baseUrl ||
        form.protocol !== savedForm.protocol ||
        form.model.trim() !== savedForm.model ||
        form.apiKey.trim().length > 0
    ));

    useEffect(() => {
        alive.current = true;
        return () => { alive.current = false; };
    }, []);

    useEffect(() => {
        dialogRef.current?.focus();
    }, []);

    useEffect(() => {
        let active = true;
        void modelConfigGet().then(result => {
            if (!active || !alive.current) return;
            setView(result);
            setForm(formFromView(result));
        }).catch(() => {
            if (!active || !alive.current) return;
            setView({ state: "unavailable", reason: "io" });
            setForm({ ...EMPTY_MODEL_FORM });
        });
        return () => { active = false; };
    }, []);

    useEffect(() => {
        if (ready && !initialFocusDone.current) {
            initialFocusDone.current = true;
            providerRef.current?.focus();
        }
    }, [ready]);

    useEffect(() => {
        if (!focusRequest || isBusy) return;
        const target = focusRequest.field === "provider" ? providerRef.current :
            focusRequest.field === "baseUrl" ? baseUrlRef.current :
            focusRequest.field === "protocol" ? protocolRef.current :
            focusRequest.field === "model" ? modelRef.current : apiKeyRef.current;
        target?.focus();
        setFocusRequest(null);
    }, [focusRequest, isBusy]);

    useEffect(() => {
        const onKeyDown = (event: KeyboardEvent) => {
            if (event.key !== "Escape" || event.defaultPrevented) return;
            if (isBusy || operationLock.current) return;
            event.preventDefault();
            alive.current = false;
            onClose();
        };
        document.addEventListener("keydown", onKeyDown);
        return () => document.removeEventListener("keydown", onKeyDown);
    }, [isBusy, onClose]);

    const close = () => {
        alive.current = false;
        onClose();
    };

    const requestFocus = (field: ModelFormField) => {
        focusToken.current += 1;
        setFocusRequest({ field, token: focusToken.current });
    };

    const change = (field: ModelFormField, value: string) => {
        setForm(current => ({ ...current, [field]: value } as ModelForm));
        setTestFeedback(null);
        setFieldErrors(current => {
            if (!Object.hasOwn(current, field)) return current;
            const next = { ...current };
            delete next[field];
            return next;
        });
    };

    const save = async (event: FormEvent<HTMLFormElement>) => {
        event.preventDefault();
        if (operationLock.current || !ready) return;
        const errors = validateModelForm(form);
        if (Object.keys(errors).length > 0) {
            setFieldErrors(errors);
            setNotice(null);
            const first = FIELD_ORDER.find(field => errors[field]);
            if (first) requestFocus(first);
            return;
        }

        operationLock.current = true;
        setBusy("saving");
        setFieldErrors({});
        setNotice(null);
        const apiKey = form.apiKey.trim();
        const request: ModelConfigSaveRequest = {
            provider: form.provider.trim(),
            baseUrl: form.baseUrl.trim(),
            protocol: form.protocol,
            model: form.model.trim(),
        };
        if (apiKey) request.apiKey = apiKey;

        try {
            const result = await modelConfigSave(request);
            if (!alive.current) return;
            if (result.state === "saved") {
                setView(result.config);
                setForm(formFromView(result.config));
                setFieldErrors({});
                setTestFeedback(null);
                setNotice({
                    kind: "status",
                    text: "配置已保存。如已选择工程，请重新选择工程以使用新模型。",
                });
            } else if (result.state === "invalid") {
                setFieldErrors({ [result.field]: INVALID_FIELD_MESSAGES[result.field] });
                requestFocus(result.field);
            } else {
                setNotice({ kind: "error", text: SAVE_FAILED_MESSAGES[result.reason] });
            }
        } catch {
            if (alive.current) setNotice({ kind: "error", text: SAVE_FAILED_MESSAGES.io });
        } finally {
            operationLock.current = false;
            if (alive.current) setBusy("idle");
        }
    };

    const runTest = async () => {
        if (operationLock.current || !ready || dirty) {
            if (dirty) {
                setTestFeedback({ kind: "error", text: "请先保存当前修改，再测试已保存的模型配置。" });
            }
            return;
        }
        operationLock.current = true;
        setBusy("testing");
        setTestFeedback(null);
        try {
            const result = await modelConfigTest();
            if (!alive.current) return;
            setTestFeedback({
                kind: result.state === "ok" ? "status" : "error",
                text: testResultText(result),
            });
        } catch {
            if (alive.current) {
                setTestFeedback({ kind: "error", text: testResultText({ state: "unknown" }) });
            }
        } finally {
            operationLock.current = false;
            if (alive.current) setBusy("idle");
        }
    };

    const hasStoredCredential = ready?.credential === "host-protected" || ready?.credential === "configured";

    return (
        <div className="model-backdrop">
            <section className="model-config" role="dialog" aria-modal="true" aria-labelledby="model-title"
                ref={dialogRef} tabIndex={-1} aria-busy={isBusy ? true : undefined}
                onKeyDown={event => {
                    if (event.key !== "Tab") return;
                    const focusable = Array.from(event.currentTarget.querySelectorAll<HTMLElement>(
                        'button:not([disabled]), input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])',
                    ));
                    if (focusable.length === 0) return;
                    const first = focusable[0];
                    const last = focusable[focusable.length - 1];
                    if (event.shiftKey && document.activeElement === first) {
                        event.preventDefault();
                        last.focus();
                    } else if (!event.shiftKey && document.activeElement === last) {
                        event.preventDefault();
                        first.focus();
                    }
                }}>
                <header className="model-header">
                    <h2 id="model-title">模型配置</h2>
                    <button className="model-close" type="button" aria-label="关闭" title="关闭" onClick={close}>
                        关闭
                    </button>
                </header>
                <div className="model-body">
                    {view === null && <p className="model-message" role="status">正在读取模型配置…</p>}
                    {view?.state === "unavailable" && (
                        <p className="model-message error" role="alert">{UNAVAILABLE_MESSAGES[view.reason]}</p>
                    )}
                    {ready && (
                        <form className="model-form" noValidate onSubmit={event => { void save(event); }}>
                            <div className="model-field">
                                <label htmlFor="model-provider">供应商标识</label>
                                <input id="model-provider" ref={providerRef} value={form.provider}
                                    disabled={isBusy} spellCheck={false}
                                    aria-invalid={fieldErrors.provider ? true : undefined}
                                    aria-describedby={fieldErrors.provider ? "model-provider-error" : undefined}
                                    onChange={event => change("provider", event.currentTarget.value)} />
                                {fieldErrors.provider && (
                                    <p id="model-provider-error" className="model-field-error" role="alert">
                                        {fieldErrors.provider}
                                    </p>
                                )}
                            </div>
                            <div className="model-field">
                                <label htmlFor="model-base-url">API 地址</label>
                                <input id="model-base-url" ref={baseUrlRef} value={form.baseUrl}
                                    placeholder="https://api.openai.com/v1" disabled={isBusy} spellCheck={false}
                                    aria-invalid={fieldErrors.baseUrl ? true : undefined}
                                    aria-describedby={fieldErrors.baseUrl ? "model-base-url-error" : undefined}
                                    onChange={event => change("baseUrl", event.currentTarget.value)} />
                                {fieldErrors.baseUrl && (
                                    <p id="model-base-url-error" className="model-field-error" role="alert">
                                        {fieldErrors.baseUrl}
                                    </p>
                                )}
                            </div>
                            <div className="model-field">
                                <label htmlFor="model-protocol">协议</label>
                                <select id="model-protocol" ref={protocolRef} value={form.protocol}
                                    disabled={isBusy}
                                    aria-invalid={fieldErrors.protocol ? true : undefined}
                                    aria-describedby={fieldErrors.protocol ? "model-protocol-error" : undefined}
                                    onChange={event => change("protocol", event.currentTarget.value)}>
                                    {MODEL_PROTOCOLS.map(protocol => (
                                        <option key={protocol} value={protocol}>{PROTOCOL_LABELS[protocol]}</option>
                                    ))}
                                </select>
                                {fieldErrors.protocol && (
                                    <p id="model-protocol-error" className="model-field-error" role="alert">
                                        {fieldErrors.protocol}
                                    </p>
                                )}
                            </div>
                            <div className="model-field">
                                <label htmlFor="model-model">模型 ID</label>
                                <input id="model-model" ref={modelRef} list="model-options" value={form.model}
                                    disabled={isBusy} spellCheck={false}
                                    aria-invalid={fieldErrors.model ? true : undefined}
                                    aria-describedby={fieldErrors.model ? "model-model-error" : undefined}
                                    onChange={event => change("model", event.currentTarget.value)} />
                                {ready.models.length > 0 && (
                                    <datalist id="model-options">
                                        {ready.models.map(model => <option key={model} value={model} />)}
                                    </datalist>
                                )}
                                {fieldErrors.model && (
                                    <p id="model-model-error" className="model-field-error" role="alert">
                                        {fieldErrors.model}
                                    </p>
                                )}
                            </div>
                            <div className="model-field">
                                <label htmlFor="model-api-key">API 密钥</label>
                                <input id="model-api-key" ref={apiKeyRef} type="password" autoComplete="off"
                                    value={form.apiKey}
                                    placeholder={hasStoredCredential ? "已保存（留空保持不变）" : "输入 API 密钥"}
                                    disabled={isBusy} spellCheck={false}
                                    aria-invalid={fieldErrors.apiKey ? true : undefined}
                                    aria-describedby={fieldErrors.apiKey ? "model-api-key-error" : undefined}
                                    onChange={event => change("apiKey", event.currentTarget.value)} />
                                <p className="model-credential">凭据状态：{credentialLabel(ready.credential)}</p>
                                {fieldErrors.apiKey && (
                                    <p id="model-api-key-error" className="model-field-error" role="alert">
                                        {fieldErrors.apiKey}
                                    </p>
                                )}
                            </div>
                            <div className="model-actions">
                                <button className="model-button primary" type="submit" disabled={isBusy}>
                                    保存配置
                                </button>
                                <button className="model-button" type="button" disabled={isBusy}
                                    onClick={() => { void runTest(); }}>
                                    测试连接
                                </button>
                            </div>
                            {saving && <p className="model-message" role="status">正在保存配置…</p>}
                            {notice && (
                                <p className={"model-message " + (notice.kind === "error" ? "error" : "success")}
                                    role={notice.kind === "error" ? "alert" : "status"}>
                                    {notice.text}
                                </p>
                            )}
                            {testing && <p className="model-message" role="status">正在测试连接…</p>}
                            {!testing && testFeedback && (
                                <p className={"model-message " + (testFeedback.kind === "error" ? "error" : "success")}
                                    role={testFeedback.kind === "error" ? "alert" : "status"}>
                                    {testFeedback.text}
                                </p>
                            )}
                        </form>
                    )}
                </div>
            </section>
        </div>
    );
}
