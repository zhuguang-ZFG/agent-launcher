import { createElement } from "react";
import type { ReactElement } from "react";
import { parseBodyMarkdown, sanitizeLogText, sanitizeTerminalStream } from "./content-policy.ts";
import type { BodyBlock, BodySpan } from "./content-policy.ts";

export interface ContentPorts {
    readonly openExternal?: (url: string) => void;
    readonly requestRemoteDownload?: (url: string) => void;
    readonly readAttachment?: (id: string) => string;
    readonly writeClipboard?: (text: string) => void;
}

function renderSpan(span: BodySpan, key: string, ports: ContentPorts): ReactElement {
    switch (span.kind) {
        case "text":
            return createElement("span", { key }, span.text);
        case "code":
            return createElement("code", { key }, span.text);
        case "link": {
            const destination = span.destination;
            if (destination.kind === "external") {
                return createElement("button", {
                    key, type: "button", className: "safe-link", "data-destination": destination.url,
                    onClick: () => ports.openExternal?.(destination.url),
                }, span.text);
            }
            if (destination.kind === "attachment") {
                return createElement("span", {
                    key, className: "safe-attachment-link", "data-attachment-link": destination.id,
                }, span.text);
            }
            return createElement("span", {
                key, className: "safe-link-blocked", title: destination.reason, "data-blocked-reason": destination.reason,
            }, span.text);
        }
        case "image": {
            const destination = span.destination;
            if (destination.kind === "attachment") {
                const source = ports.readAttachment?.(destination.id);
                return createElement("img", { key, alt: span.alt, src: source, "data-attachment": destination.id });
            }
            if (destination.kind === "external") {
                return createElement("span", { key, className: "safe-remote-image", "data-remote-image": destination.url },
                    createElement("span", { className: "safe-remote-image-alt" }, span.alt || "远程图片"),
                    createElement("button", {
                        type: "button", className: "safe-remote-download",
                        onClick: () => ports.requestRemoteDownload?.(destination.url),
                    }, "显式加载"));
            }
            return createElement("span", {
                key, className: "safe-remote-image", "data-blocked-reason": destination.reason,
            }, span.alt || "已阻止的图片");
        }
    }
}

function renderBlock(block: BodyBlock, key: string, ports: ContentPorts): ReactElement {
    if (block.kind === "code") {
        return createElement("pre", { key, className: "safe-code" }, createElement("code", null, block.text));
    }
    return createElement("p", { key }, block.spans.map((span, index) => renderSpan(span, `${key}-${index}`, ports)));
}

export function SafeBody(props: { readonly source: string; readonly ports?: ContentPorts }): ReactElement {
    const ports = props.ports ?? {};
    return createElement("div", { className: "safe-body" },
        parseBodyMarkdown(props.source).map((block, index) => renderBlock(block, `block-${index}`, ports)));
}

export function SafeLog(props: { readonly text: string }): ReactElement {
    return createElement("pre", { className: "safe-log" }, sanitizeLogText(props.text));
}

export function TerminalStreamView(props: { readonly stream: string; readonly ports?: ContentPorts }): ReactElement {
    const ports = props.ports ?? {};
    const { output, events } = sanitizeTerminalStream(props.stream);
    const candidates = events.flatMap((event, index) => {
        if (event.kind !== "hyperlink-candidate" || event.destination.kind !== "external") return [];
        const url = event.destination.url;
        return [createElement("button", {
            key: `candidate-${index}`, type: "button", className: "terminal-link-candidate", "data-destination": url,
            onClick: () => ports.openExternal?.(url),
        }, url)];
    });
    return createElement("div", { className: "terminal-stream" },
        createElement("pre", { "data-terminal-output": "" }, output),
        candidates.length > 0 ? createElement("div", { className: "terminal-link-candidates" }, candidates) : null);
}
