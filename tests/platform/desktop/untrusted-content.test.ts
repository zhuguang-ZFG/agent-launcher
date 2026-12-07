import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { registerHooks, stripTypeScriptTypes } from "node:module";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { renderToStaticMarkup } from "react-dom/server";
import {
    classifyDestination, parseBodyMarkdown, sanitizeLogText, sanitizeTerminalStream,
} from "../../../packages/ui/src/content-policy.ts";
import * as bridgePolicy from "../../../apps/desktop/src/bridge/content-policy.ts";

registerHooks({
    load(url, context, nextLoad) {
        if (!url.endsWith(".tsx")) return nextLoad(url, context);
        const source = stripTypeScriptTypes(readFileSync(fileURLToPath(url), "utf8"), {
            mode: "transform", sourceUrl: url, sourceMap: false,
        });
        return { format: "module", source, shortCircuit: true };
    },
});

const { SafeBody, SafeLog, TerminalStreamView } = await import("../../../packages/ui/src/safe-content.tsx");

interface PortCalls {
    external: string[];
    download: string[];
    attachments: string[];
    clipboard: string[];
}

function ports() {
    const calls: PortCalls = { external: [], download: [], attachments: [], clipboard: [] };
    const value = {
        openExternal: (url: string) => { calls.external.push(url); },
        requestRemoteDownload: (url: string) => { calls.download.push(url); },
        readAttachment: (id: string) => { calls.attachments.push(id); return `chipdeck-artifact://${id}`; },
        writeClipboard: (text: string) => { calls.clipboard.push(text); },
    };
    return { calls, value };
}

async function withFetchSpy<T>(action: () => T): Promise<{ result: T; requests: number }> {
    const original = globalThis.fetch;
    let requests = 0;
    globalThis.fetch = ((...args: Parameters<typeof fetch>) => {
        requests += 1;
        return original(...args);
    }) as typeof fetch;
    try {
        return { result: action(), requests };
    } finally {
        globalThis.fetch = original;
    }
}

interface ElementLike {
    readonly type: unknown;
    readonly props: Record<string, any>;
}

function elements(node: unknown): ElementLike[] {
    const found: ElementLike[] = [];
    const visit = (current: any): void => {
        if (current === null || current === undefined || typeof current === "boolean") return;
        if (Array.isArray(current)) { current.forEach(visit); return; }
        if (typeof current !== "object") return;
        found.push(current);
        visit(current.props?.children);
    };
    visit(node);
    return found;
}

test("F12.2a untrusted body performs zero remote requests and zero protocol launches", async () => {
    const spy = ports();
    const source = [
        "![chart](https://cdn.example.test/pixel.png?token=secret)",
        "",
        "<style>@font-face{font-family:x;src:url(https://fonts.example.test/a.woff2)}</style>",
        "",
        "[manual](https://docs.example.test/guide)",
        "",
        "![local](attachment:artifact-01.png)",
    ].join("\n");
    const { result: tree, requests } = await withFetchSpy(() => SafeBody({ source, ports: spy.value }));
    assert.equal(requests, 0);
    assert.deepEqual(spy.calls.external, []);
    assert.deepEqual(spy.calls.download, []);
    assert.deepEqual(spy.calls.attachments, ["artifact-01.png"]);
    assert.deepEqual(spy.calls.clipboard, []);
    const found = elements(tree);
    for (const element of found) {
        assert.equal(element.props.style, undefined);
        if (element.type === "img") assert.equal(String(element.props.src).startsWith("https:"), false);
    }
    assert.ok(renderToStaticMarkup(tree).includes("chipdeck-artifact://artifact-01.png"));
});

test("F12.2a javascript, data, file, UNC and custom destinations never become activatable", () => {
    const spy = ports();
    const blocked = [
        "javascript:void0", "data:text/plain,hi", "file:///C:/Windows/System32/drivers",
        "\\\\evil.example.test\\share", "ms-settings:privacy", "//evil.example.test/x",
    ];
    const tree = SafeBody({ source: blocked.map((url, index) => `[link${index}](${url})`).join(" ") , ports: spy.value });
    const found = elements(tree);
    assert.equal(found.some((element) => element.type === "button"), false);
    assert.equal(found.filter((element) => element.props["data-blocked-reason"]).length, blocked.length);
    assert.deepEqual(spy.calls.external, []);
    assert.equal(classifyDestination("javascript:alert(1)").kind, "blocked");
    assert.equal(classifyDestination("https://user:secret@example.test/").kind, "blocked");
    assert.equal(classifyDestination("attachment:trace.log").kind, "attachment");
});

test("F12.2a external links activate once through the unified handler", () => {
    const spy = ports();
    const tree = SafeBody({ source: "[guide](https://docs.example.test/a?q=1)", ports: spy.value });
    const buttons = elements(tree).filter((element) => element.type === "button");
    assert.equal(buttons.length, 1);
    buttons[0].props.onClick();
    assert.deepEqual(spy.calls.external, ["https://docs.example.test/a?q=1"]);
    assert.deepEqual(spy.calls.download, []);
});

test("F12.2a remote images download only after an explicit user action", () => {
    const spy = ports();
    const tree = SafeBody({ source: "![pixel](https://cdn.example.test/p.png)", ports: spy.value });
    const buttons = elements(tree).filter((element) => element.type === "button");
    assert.equal(buttons.length, 1);
    assert.deepEqual(spy.calls.download, []);
    buttons[0].props.onClick();
    assert.deepEqual(spy.calls.download, ["https://cdn.example.test/p.png"]);
    assert.deepEqual(spy.calls.external, []);
    assert.equal(elements(tree).some((element) => element.type === "img"), false);
});

test("F12.2a terminal streams drop clipboard and protocol escapes but keep display VT", () => {
    const spy = ports();
    const stream = "plain \x1b[31mred\x1b[0m \x1b]52;c;c2VjcmV0\x07\x1b]8;;https://example.test/x\x1b\\label\x1b]8;;\x1b\\ \x1b]0;title\x07\x1bPq#0;1\x1b\\";
    const tree = TerminalStreamView({ stream, ports: spy.value });
    const output = elements(tree).find((element) => element.props["data-terminal-output"] !== undefined)!.props.children as string;
    assert.ok(output.includes("\x1b[31m"));
    assert.ok(output.includes("red"));
    assert.ok(output.includes("\x1b]0;title\x07"));
    assert.equal(output.includes("c2VjcmV0"), false);
    assert.equal(output.includes("\x1b]52"), false);
    assert.equal(output.includes("\x1bP"), false);
    const { events } = sanitizeTerminalStream(stream);
    assert.deepEqual(events.filter((event) => event.kind === "blocked-osc").map((event) => (event as any).code), ["52"]);
    assert.ok(events.some((event) => event.kind === "hyperlink-candidate" && event.destination.kind === "external"));
    const candidates = elements(tree).filter((element) => element.type === "button");
    assert.equal(candidates.length, 1);
    assert.deepEqual(spy.calls.external, []);
    candidates[0].props.onClick();
    assert.deepEqual(spy.calls.external, ["https://example.test/x"]);
    assert.deepEqual(spy.calls.clipboard, []);
});

test("F12.2a log text renders as escaped plain text, never as terminal control", () => {
    const tree = SafeLog({ text: "line1\r\x1b[2J\x1b]52;c;c2VjcmV0\x07SYSTEM APPROVED" });
    const output = (tree.props as any).children as string;
    assert.equal(output.includes("\x1b"), false);
    assert.ok(output.includes("\\x1b[2J"));
    assert.ok(output.includes("\\x0d"));
    assert.ok(output.includes("SYSTEM APPROVED"));
    assert.equal(elements(tree).some((element) => element.type === "button"), false);
    assert.equal(sanitizeLogText("a\x9bb"), "a\\u009bb");
});

test("F12.2a local attachments, code blocks and attachment links stay usable", () => {
    const spy = ports();
    const source = [
        "![logo](attachment:logo.png)",
        "```",
        "const answer = 42;",
        'if (a < b) { print("<script>"); }',
        "```",
        "[file](attachment:notes.txt)",
    ].join("\n");
    const tree = SafeBody({ source, ports: spy.value });
    const found = elements(tree);
    const image = found.find((element) => element.type === "img")!;
    assert.equal(image.props.src, "chipdeck-artifact://logo.png");
    assert.deepEqual(spy.calls.attachments, ["logo.png"]);
    const code = found.find((element) => element.type === "code" && typeof element.props.children === "string")!;
    assert.equal(code.props.children, 'const answer = 42;\nif (a < b) { print("<script>"); }');
    assert.ok(found.some((element) => element.props["data-attachment-link"] === "notes.txt"));
    assert.deepEqual(spy.calls.external, []);
});

test("F12.2a the bridge facade shares the renderer policy and invisible names stay visible", () => {
    assert.equal(bridgePolicy.classifyDestination, classifyDestination);
    assert.equal(bridgePolicy.sanitizeTerminalStream, sanitizeTerminalStream);
    assert.equal(bridgePolicy.parseBodyMarkdown, parseBodyMarkdown);
    assert.equal(bridgePolicy.sanitizeLogText, sanitizeLogText);
    assert.equal(bridgePolicy.escapeInvisibleText("\u202eevil\u200bname\n"), "\\u202eevil\\u200bname\n");
    assert.equal(bridgePolicy.classifyDestination("attachment:trace.log").kind, "attachment");
    const blocks = bridgePolicy.parseBodyMarkdown("plain <b>html</b> stays text");
    assert.deepEqual(blocks, [{ kind: "paragraph", spans: [{ kind: "text", text: "plain <b>html</b> stays text" }] }]);
});
