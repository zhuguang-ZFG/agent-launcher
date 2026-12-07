// The shell handlers and the renderer share one set of untrusted-content decisions.
export {
    classifyDestination, escapeInvisibleText, parseBodyMarkdown, sanitizeLogText, sanitizeTerminalStream,
} from "../../../../packages/ui/src/content-policy.ts";
export type {
    BodyBlock, BodyImageSpan, BodyLinkSpan, BodySpan, TerminalEvent, TerminalSanitization, UrlDecision,
} from "../../../../packages/ui/src/content-policy.ts";
