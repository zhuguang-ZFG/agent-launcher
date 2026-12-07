export type UrlDecision =
    | { readonly kind: "external"; readonly url: string }
    | { readonly kind: "attachment"; readonly id: string }
    | { readonly kind: "blocked"; readonly reason: string };

const attachmentId = /^attachment:([A-Za-z0-9][A-Za-z0-9._-]{0,127})$/;

export function classifyDestination(raw: string): UrlDecision {
    const value = raw.trim();
    if (value.length === 0) return { kind: "blocked", reason: "empty" };
    const attachment = attachmentId.exec(value);
    if (attachment) return { kind: "attachment", id: attachment[1] };
    if (/^[\\/]{2}/.test(value)) return { kind: "blocked", reason: "unc-or-protocol-relative" };
    let url: URL;
    try {
        url = new URL(value);
    } catch {
        return { kind: "blocked", reason: "malformed" };
    }
    const protocol = url.protocol.toLowerCase();
    if (protocol !== "https:" && protocol !== "http:") {
        return { kind: "blocked", reason: `protocol-${protocol.slice(0, -1)}` };
    }
    if (url.username || url.password) return { kind: "blocked", reason: "embedded-credentials" };
    return { kind: "external", url: url.href };
}

export interface BodyTextSpan { readonly kind: "text"; readonly text: string }
export interface BodyCodeSpan { readonly kind: "code"; readonly text: string }
export interface BodyLinkSpan { readonly kind: "link"; readonly text: string; readonly destination: UrlDecision }
export interface BodyImageSpan { readonly kind: "image"; readonly alt: string; readonly destination: UrlDecision }
export type BodySpan = BodyTextSpan | BodyCodeSpan | BodyLinkSpan | BodyImageSpan;
export type BodyBlock =
    | { readonly kind: "paragraph"; readonly spans: readonly BodySpan[] }
    | { readonly kind: "code"; readonly text: string };

const inline = /(!?)\[([^\]]*)\]\(([^()\s]+)\)|`([^`]+)`/g;

function parseInline(text: string): BodySpan[] {
    const spans: BodySpan[] = [];
    let last = 0;
    for (const match of text.matchAll(inline)) {
        const index = match.index ?? 0;
        if (index > last) spans.push({ kind: "text", text: text.slice(last, index) });
        if (match[4] !== undefined) spans.push({ kind: "code", text: match[4] });
        else if (match[1] === "!") spans.push({ kind: "image", alt: match[2], destination: classifyDestination(match[3]) });
        else spans.push({ kind: "link", text: match[2], destination: classifyDestination(match[3]) });
        last = index + match[0].length;
    }
    if (last < text.length) spans.push({ kind: "text", text: text.slice(last) });
    return spans;
}

// Deliberately a restricted parser: raw HTML, tags and styling never survive as markup.
export function parseBodyMarkdown(source: string): BodyBlock[] {
    const blocks: BodyBlock[] = [];
    const lines = source.split(/\r?\n/);
    let paragraph: string[] = [];
    const flush = () => {
        if (paragraph.length === 0) return;
        blocks.push({ kind: "paragraph", spans: parseInline(paragraph.join("\n")) });
        paragraph = [];
    };
    for (let index = 0; index < lines.length; index += 1) {
        const line = lines[index];
        if (/^```/.test(line)) {
            flush();
            const body: string[] = [];
            index += 1;
            while (index < lines.length && !/^```\s*$/.test(lines[index])) {
                body.push(lines[index]);
                index += 1;
            }
            blocks.push({ kind: "code", text: body.join("\n") });
            continue;
        }
        if (line.trim().length === 0) { flush(); continue; }
        paragraph.push(line);
    }
    flush();
    return blocks;
}

export type TerminalEvent =
    | { readonly kind: "blocked-osc"; readonly code: string }
    | { readonly kind: "blocked-string"; readonly introducer: string }
    | { readonly kind: "hyperlink-candidate"; readonly destination: UrlDecision };

export interface TerminalSanitization {
    readonly output: string;
    readonly events: readonly TerminalEvent[];
}

const keptOsc = new Set(["0", "1", "2", "7"]);
const oscSequence = /(?:\x1b\]|\x9d)([^\x07\x1b\x9c]*)(?:\x07|\x1b\\|\x9c)/g;

// Display VT stays intact (colors, cursor moves); host actions smuggled through the
// stream — clipboard OSC52, notifications, iTerm2 file transfer, DCS/APC strings —
// are removed before any terminal host sees the bytes.
export function sanitizeTerminalStream(stream: string): TerminalSanitization {
    const events: TerminalEvent[] = [];
    const stripString = (match: string) => {
        events.push({ kind: "blocked-string", introducer: match.slice(1, 2) });
        return "";
    };
    let output = stream.replace(/\x1b[P^_X][\s\S]*?(?:\x1b\\|\x9c)/g, stripString);
    output = output.replace(/\x1b[P^_X][\s\S]*$/, stripString);
    output = output.replace(oscSequence, (whole, payload: string) => {
        const code = payload.split(";", 1)[0];
        if (code === "8") {
            const parts = payload.split(";");
            events.push({ kind: "hyperlink-candidate", destination: classifyDestination(parts.slice(2).join(";")) });
            return "";
        }
        if (keptOsc.has(code)) return whole;
        events.push({ kind: "blocked-osc", code });
        return "";
    });
    return { output, events };
}

export function sanitizeLogText(text: string): string {
    return Array.from(text, (character) => {
        const point = character.codePointAt(0) ?? 0;
        if (character === "\n" || character === "\t") return character;
        if (point < 0x20 || point === 0x7f) return `\\x${point.toString(16).padStart(2, "0")}`;
        if (point >= 0x80 && point <= 0x9f) return `\\u${point.toString(16).padStart(4, "0")}`;
        return character;
    }).join("");
}

export function escapeInvisibleText(text: string): string {
    return Array.from(text, (character) => {
        const point = character.codePointAt(0) ?? 0;
        const invisible = (point >= 0x202a && point <= 0x202e) || (point >= 0x2066 && point <= 0x2069) ||
            point === 0x061c || point === 0x200b || point === 0x200c || point === 0x200d ||
            point === 0x200e || point === 0x200f || point === 0x2028 || point === 0x2029 || point === 0xfeff;
        return invisible ? `\\u${point.toString(16).padStart(4, "0")}` : character;
    }).join("");
}
