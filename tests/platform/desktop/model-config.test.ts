import assert from "node:assert/strict";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";
import { callCommand } from "../../../apps/desktop/src/bridge/client.ts";
import { modelConfigGet, modelConfigSave, modelConfigTest } from "../../../apps/desktop/src/bridge.ts";
import {
    EMPTY_MODEL_FORM, credentialLabel, formFromView, testResultText, validateModelForm,
} from "../../../apps/desktop/src/features/model/model-config.ts";

const ready = {
    state: "ready" as const,
    configured: true,
    provider: "openai",
    model: "gpt-5-mini",
    baseUrl: "https://api.openai.com/v1",
    protocol: "openai-completions" as const,
    credential: "host-protected" as const,
    models: ["gpt-5-mini"],
};
const request = {
    provider: "openai",
    baseUrl: "https://api.openai.com/v1",
    protocol: "openai-completions" as const,
    model: "gpt-5-mini",
};

test("F12 model form accepts a valid direct provider configuration", () => {
    const errors = validateModelForm({
        provider: "openai",
        baseUrl: "https://api.openai.com/v1",
        protocol: "openai-completions",
        model: "gpt-5-mini",
        apiKey: "sk-test",
    });
    assert.deepEqual(errors, {});
});

test("F12 model form rejects unsafe provider, URL, model and credential values", () => {
    const errors = validateModelForm({
        provider: "-provider",
        baseUrl: "https://user:secret@example.com/v1#fragment",
        protocol: "invalid" as never,
        model: "model name",
        apiKey: "line1\nline2",
    });
    assert.deepEqual(Object.keys(errors).sort(), ["apiKey", "baseUrl", "model", "protocol", "provider"]);
});

test("F12 model form keeps the credential blank when loading saved state", () => {
    const form = formFromView(ready);
    assert.deepEqual(form, {
        provider: "openai",
        baseUrl: "https://api.openai.com/v1",
        protocol: "openai-completions",
        model: "gpt-5-mini",
        apiKey: "",
    });
    assert.equal(EMPTY_MODEL_FORM.apiKey, "");
    assert.deepEqual(formFromView({ state: "unavailable", reason: "preview" }), { ...EMPTY_MODEL_FORM });
});

test("F12 model form validates length, protocol and blank credential boundaries", () => {
    assert.deepEqual(validateModelForm({
        ...EMPTY_MODEL_FORM, provider: " openai ", baseUrl: " http://127.0.0.1:8080/v1 ",
        model: "model", protocol: "openai-responses", apiKey: "   ",
    }), {});
    for (const [field, form] of [
        ["provider", { ...EMPTY_MODEL_FORM, provider: "a".repeat(65), baseUrl: "https://example.com", model: "m" }],
        ["baseUrl", { ...EMPTY_MODEL_FORM, baseUrl: "https://example.com/#x", model: "m" }],
        ["baseUrl", { ...EMPTY_MODEL_FORM, baseUrl: "https://[::1", model: "m" }],
        ["model", { ...EMPTY_MODEL_FORM, baseUrl: "https://example.com", model: "m".repeat(257) }],
        ["apiKey", { ...EMPTY_MODEL_FORM, baseUrl: "https://example.com", model: "m", apiKey: "x".repeat(4097) }],
    ] as const) {
        assert.ok(validateModelForm(form)[field], "expected an error for " + field);
    }
});

test("F12 model status text identifies stored credential and unknown test outcome", () => {
    assert.equal(credentialLabel("host-protected"), "已保存到本机凭据库");
    assert.equal(credentialLabel("configured"), "已在配置文件中设置");
    assert.equal(credentialLabel("missing"), "未设置");
    assert.equal(credentialLabel("unreadable"), "凭据无法读取，请重新输入密钥");
    assert.match(testResultText({ state: "unknown" }), /结果未知/);
    assert.match(testResultText({ state: "unconfigured" }), /配置不完整/);
    assert.match(testResultText({ state: "unavailable" }), /当前环境无法执行连接测试/);
    assert.match(testResultText({ state: "failed" }), /连接测试失败/);
    assert.match(testResultText({ state: "ok", text: "OK", elapsedMs: 12 }), /连接成功：「OK」（12 毫秒）/);
});

test("F12 model bridge preview and native-error fallbacks never throw", async () => {
    assert.deepEqual(await modelConfigGet(), { state: "unavailable", reason: "preview" });
    assert.deepEqual(await modelConfigSave(request), { state: "failed", reason: "preview" });
    assert.deepEqual(await modelConfigTest(), { state: "unavailable" });

    const throwing = async () => { throw new Error("native failure"); };
    assert.deepEqual(await modelConfigGet(throwing), { state: "unavailable", reason: "io" });
    assert.deepEqual(await modelConfigSave(request, throwing), { state: "failed", reason: "io" });
    assert.deepEqual(await modelConfigTest(throwing), { state: "unknown" });

    const invalid = async () => ({ state: "ready", extra: true });
    assert.deepEqual(await modelConfigGet(invalid), { state: "unavailable", reason: "io" });
    assert.deepEqual(await modelConfigSave(request, invalid), { state: "failed", reason: "io" });
    assert.deepEqual(await modelConfigTest(invalid), { state: "unknown" });
});

test("F12 model bridge sends exact frozen command payloads and validates results", async () => {
    const saved = { state: "saved" as const, config: ready, credentialUpdated: true };
    const tested = { state: "ok" as const, text: "OK", elapsedMs: 12 };
    assert.deepEqual(await modelConfigGet(async (name, args) => {
        assert.equal(name, "model_config_get");
        assert.equal(args, undefined);
        return ready;
    }), ready);
    assert.deepEqual(await modelConfigSave({ ...request, apiKey: "sk-test" }, async (name, args) => {
        assert.equal(name, "model_config_save");
        assert.deepEqual(args, { request: { ...request, apiKey: "sk-test" } });
        return saved;
    }), saved);
    assert.deepEqual(await modelConfigTest(async (name, args) => {
        assert.equal(name, "model_config_test");
        assert.equal(args, undefined);
        return tested;
    }), tested);
});

test("F12 model config schemas reject unknown keys, invalid arguments and malformed results", async () => {
    const invalidArgs: Array<[string, unknown]> = [
        ["model_config_get", { request }],
        ["model_config_test", null],
        ["model_config_save", undefined],
        ["model_config_save", {}],
        ["model_config_save", { request, extra: true }],
        ["model_config_save", { request: { ...request, extra: true } }],
        ["model_config_save", { request: { ...request, provider: "-bad" } }],
        ["model_config_save", { request: { ...request, provider: "a".repeat(65) } }],
        ["model_config_save", { request: { ...request, baseUrl: "ftp://example.com" } }],
        ["model_config_save", { request: { ...request, baseUrl: "https://user@example.com" } }],
        ["model_config_save", { request: { ...request, baseUrl: "https://example.com/#fragment" } }],
        ["model_config_save", { request: { ...request, protocol: "bogus" } }],
        ["model_config_save", { request: { ...request, model: "-model" } }],
        ["model_config_save", { request: { ...request, model: "model name" } }],
        ["model_config_save", { request: { ...request, apiKey: "line1\nline2" } }],
        ["model_config_save", { request: { ...request, apiKey: "x".repeat(4097) } }],
    ];
    for (const [name, args] of invalidArgs) {
        let calls = 0;
        await assert.rejects(callCommand(name, args, async () => { calls++; return ready; }), /Invalid arguments/);
        assert.equal(calls, 0);
    }
    assert.equal(await callCommand("model_config_get", undefined, async () => ready) !== undefined, true);
    assert.equal(await callCommand("model_config_test", undefined, async () => ({ state: "failed" })) !== undefined, true);
    // Empty optional key is allowed by the request schema; the UI omits it.
    assert.equal(await callCommand("model_config_save", { request: { ...request, apiKey: "" } }, async () => ({
        state: "saved", config: ready, credentialUpdated: false,
    })) !== undefined, true);

    const invalidViewResults: unknown[] = [
        null, {}, { state: "ready" }, { ...ready, extra: true },
        { ...ready, apiKey: "secret" }, { ...ready, secret: "secret" },
        { ...ready, protocol: "bogus" }, { ...ready, credential: "unknown" },
        { ...ready, models: ["a", "a"] }, { ...ready, models: [""] },
        { ...ready, models: Array.from({ length: 65 }, (_, index) => "m" + index) },
        { state: "unavailable" }, { state: "unavailable", reason: "bogus" },
        { state: "unavailable", reason: "preview", extra: true },
    ];
    for (const result of invalidViewResults) {
        let calls = 0;
        await assert.rejects(callCommand("model_config_get", undefined, async () => { calls++; return result; }),
            /Invalid result for model_config_get/);
        assert.equal(calls, 1);
    }
    for (const result of [
        { state: "unavailable", reason: "preview" },
        { state: "unavailable", reason: "agent-dir" },
        { state: "unavailable", reason: "invalid-settings" },
        { state: "unavailable", reason: "invalid-models" },
        { state: "unavailable", reason: "io" },
    ]) {
        assert.equal(await callCommand("model_config_get", undefined, async () => result) !== undefined, true);
    }

    const invalidSaveResults: unknown[] = [
        null, { state: "saved" }, { state: "saved", config: { ...ready, state: undefined }, credentialUpdated: true },
        { state: "saved", config: { ...ready, extra: 1 }, credentialUpdated: true },
        { state: "saved", config: ready, credentialUpdated: "yes" },
        { state: "saved", config: ready, credentialUpdated: true, extra: true },
        { state: "invalid" }, { state: "invalid", field: "bogus" }, { state: "invalid", field: "provider", extra: true },
        { state: "failed" }, { state: "failed", reason: "bogus" }, { state: "failed", reason: "preview", extra: true },
    ];
    for (const result of invalidSaveResults) {
        await assert.rejects(callCommand("model_config_save", { request }, async () => result),
            /Invalid result for model_config_save/);
    }
    for (const result of [
        { state: "saved", config: ready, credentialUpdated: true },
        { state: "invalid", field: "baseUrl" },
        { state: "failed", reason: "invalid-config" },
        { state: "failed", reason: "preview" },
    ]) {
        assert.equal(await callCommand("model_config_save", { request }, async () => result) !== undefined, true);
    }

    const invalidTestResults: unknown[] = [
        null, {}, { state: "ok" }, { state: "ok", text: "", elapsedMs: 1 },
        { state: "ok", text: "   ", elapsedMs: 1 }, { state: "ok", text: "x".repeat(201), elapsedMs: 1 },
        { state: "ok", text: "OK", elapsedMs: -1 }, { state: "ok", text: "OK", elapsedMs: 1.5 },
        { state: "ok", text: "OK", elapsedMs: Number.MAX_SAFE_INTEGER + 1 },
        { state: "ok", text: "OK", elapsedMs: 1, sessionId: "private" },
        { state: "unconfigured", extra: true }, { state: "bogus" },
    ];
    for (const result of invalidTestResults) {
        await assert.rejects(callCommand("model_config_test", undefined, async () => result),
            /Invalid result for model_config_test/);
    }
    for (const result of [
        { state: "ok", text: "x".repeat(200), elapsedMs: 0 },
        { state: "ok", text: "🙂".repeat(200), elapsedMs: 12 },
        { state: "unconfigured" }, { state: "unavailable" }, { state: "failed" }, { state: "unknown" },
    ]) {
        assert.equal(await callCommand("model_config_test", undefined, async () => result) !== undefined, true);
    }
});

test("F12 desktop exposes model config trigger and renders its loading dialog in SSR", async t => {
    const vite = await createServer({
        root: fileURLToPath(new URL("../../../apps/desktop/", import.meta.url)), configFile: false, envDir: false,
        server: { middlewareMode: true, hmr: false, ws: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    t.after(() => vite.close());
    const { default: App } = await vite.ssrLoadModule("/src/App.tsx");
    const app = renderToStaticMarkup(createElement(App));
    assert.match(app, /<button[^>]*aria-label="模型配置"[^>]*type="button"|<button[^>]*type="button"[^>]*aria-label="模型配置"/);
    assert.doesNotMatch(app, /role="dialog"/);
    const { default: ModelConfig } = await vite.ssrLoadModule("/src/ModelConfig.tsx");
    const dialog = renderToStaticMarkup(createElement(ModelConfig, { onClose: () => {} }));
    assert.match(dialog, /<section class="model-config" role="dialog" aria-modal="true" aria-labelledby="model-title"/);
    assert.match(dialog, /id="model-title">模型配置</);
    assert.match(dialog, /aria-label="关闭"/);
    assert.match(dialog, /正在读取模型配置…/);
});
