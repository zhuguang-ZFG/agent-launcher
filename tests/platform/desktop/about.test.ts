import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";

const root = fileURLToPath(new URL("../../../", import.meta.url));

test("AP20.01 About Embit includes the three offline notices in distribution order", async t => {
    const vite = await createServer({
        root: join(root, "apps/desktop"), configFile: false, envDir: false,
        server: { middlewareMode: true, hmr: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    t.after(() => vite.close());
    const { default: App } = await vite.ssrLoadModule("/src/App.tsx");
    const rendered = renderToStaticMarkup(createElement(App));
    assert.match(rendered, /<button[^>]*aria-label="关于 Embit"[^>]*aria-haspopup="dialog"/);
    const dialog = rendered.match(/<dialog[^>]*aria-labelledby="about-title"[^>]*>([\s\S]*?)<\/dialog>/)?.[1];
    assert.ok(dialog);
    assert.match(dialog, /aria-label="关闭关于 Embit"/);
    const labels = [...dialog.matchAll(/<label>.*?<span>([^<]+)<\/span><\/label>/g)].map(match => match[1]);
    assert.deepEqual(labels, ["LICENSE", "NOTICE", "PI-LICENSE.txt"]);
    const bodies = [...dialog.matchAll(/<pre([^>]*)>([\s\S]*?)<\/pre>/g)];
    assert.equal(bodies.length, 3);
    for (const [index, file] of ["LICENSE", "NOTICE", "vendor/pi/LICENSE"].entries()) {
        const source = readFileSync(join(root, file), "utf8");
        assert.ok(source.trim());
        const [, attrs, body] = bodies[index];
        assert.ok(attrs.includes('aria-label="' + labels[index] + '"'));
        assert.equal(attrs.includes("hidden"), index !== 0);
        // React adds a second leading newline in <pre> to offset HTML parsing.
        assert.equal(body, renderToStaticMarkup(createElement("pre", null, source)).slice(5, -6));
    }
});
