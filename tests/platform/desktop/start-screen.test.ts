import assert from "node:assert/strict";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";

test("AP12.07 opens with a single Agent input, disabled send and no example workspace", async t => {
    const vite = await createServer({
        root: fileURLToPath(new URL("../../../apps/desktop/", import.meta.url)), configFile: false, envDir: false,
        server: { middlewareMode: true, hmr: false, ws: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    t.after(() => vite.close());
    const { default: App } = await vite.ssrLoadModule("/src/App.tsx");
    const page = renderToStaticMarkup(createElement(App)).replace(/<dialog\b(?![^>]*\sopen\b)[^>]*>[\s\S]*?<\/dialog>/g, "");
    const buttons = [...page.matchAll(/<button\b([^>]*)>([\s\S]*?)<\/button>/g)];
    const send = buttons.find(([, attrs, label]) =>
        /\saria-label="发送"/.test(attrs) || label.replace(/<[^>]+>/g, "").trim() === "发送");
    const choose = buttons.find(([, , label]) => label.replace(/<[^>]+>/g, "").includes("选择工程"));

    assert.equal(page.match(/\sid="agent-draft"/g)?.length, 1);
    assert.equal(page.match(/<textarea\b/g)?.length, 1);
    assert.match(page, /<textarea\b[^>]*\sid="agent-draft"/);
    assert.ok(choose, "The Agent input needs a 选择工程 button");
    assert.doesNotMatch(choose[1], /\shidden\b|\saria-hidden="true"/);
    assert.ok(send, "The Agent input needs a 发送 button");
    assert.match(send[1], /\sdisabled\b/);
    assert.doesNotMatch(page, /示例|模拟提交|模拟对话|记下任务|预编写(?:回[应复]|消息)/);
    assert.doesNotMatch(page, /aria-label="(?:工程内容|工程任务流程)"/);
});
