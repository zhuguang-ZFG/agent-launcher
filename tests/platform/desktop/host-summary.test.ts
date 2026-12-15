import assert from "node:assert/strict";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";
import { hostStatus, type HostStatus } from "../../../apps/desktop/src/bridge.ts";

test("F12 session summary displays authenticated phase counts and clears details when rechecking or disconnected", async t => {
    const vite = await createServer({
        root: fileURLToPath(new URL("../../../apps/desktop/", import.meta.url)), configFile: false, envDir: false,
        server: { middlewareMode: true, hmr: false, ws: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    t.after(() => vite.close());
    const { default: Summary } = await vite.ssrLoadModule("/src/HostSummary.tsx");
    const render = (host: HostStatus) => renderToStaticMarkup(createElement(Summary, { host }));
    const phases = { starting: 1, idle: 2, running: 3, "awaiting-approval": 4,
        cancelling: 5, interrupted: 6, faulted: 7, closed: 8 };
    const receipt = { state: "authenticated", sessions: 36, phases };
    const result = render(await hostStatus(async () => receipt));
    assert.match(result, /待批准 4/);
    assert.match(result, /异常 13/);
    for (const [i, phase] of ["启动中", "空闲", "运行中", "待批准", "取消中", "已中断", "出错", "已关闭"].entries()) {
        assert.ok(result.includes("<dt>" + phase + "</dt><dd>" + (i + 1) + "</dd>"));
    }
    for (const next of [render({state: "checking"}), render(await hostStatus(async () => ({ ...receipt, sessions: 35 }))),
        render(await hostStatus(async () => ({ state: "offline" })))]) {
        assert.doesNotMatch(next, /会话明细|待批准|异常|36 个会话/);
    }
});
