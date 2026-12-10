import type {
    ModelCapabilities, ModelRequest, ModelToolCall, ModelUsage, ProviderStreamEvent,
} from "../../contracts/src/models.ts";
import type { JsonValue } from "../../contracts/src/json.ts";

export type FetchLike = (input: string | URL | Request, init?: RequestInit) => Promise<Response>;

export interface ProviderOptions {
    readonly endpoint: string;
    readonly apiKey: string;
    readonly capabilities: ModelCapabilities;
    readonly headers?: Readonly<Record<string, string>>;
    readonly fetch?: FetchLike;
}

export interface StreamOptions {
    readonly signal?: AbortSignal;
    readonly fetch?: FetchLike;
}

export interface ModelProvider {
    readonly protocol: "openai-chat" | "openai-responses" | "anthropic" | "gemini";
    stream(request: ModelRequest, options?: StreamOptions): AsyncIterable<ProviderStreamEvent>;
}

export type ProviderErrorCode = "unsupported" | "http" | "protocol" | "interrupted";

export class ProviderError extends Error {
    readonly code: ProviderErrorCode;
    readonly status: number | null;

    constructor(code: ProviderErrorCode, message: string, status: number | null = null) {
        super(message);
        this.name = "ProviderError";
        this.code = code;
        this.status = status;
    }
}

export class UnsupportedRequestError extends ProviderError {
    constructor(message: string) {
        super("unsupported", message);
        this.name = "UnsupportedRequestError";
    }
}

export class ProviderHttpError extends ProviderError {
    constructor(status: number, message: string) {
        super("http", message, status);
        this.name = "ProviderHttpError";
    }
}

export class ProviderProtocolError extends ProviderError {
    constructor(message: string) {
        super("protocol", message);
        this.name = "ProviderProtocolError";
    }
}

export class ProviderInterrupted extends ProviderError {
    constructor(message: string) {
        super("interrupted", message);
        this.name = "ProviderInterrupted";
    }
}

export interface SseMessage {
    readonly event: string | null;
    readonly data: string;
}

/** Parse one SSE response without buffering the whole body. */
export async function* readSse(response: Response): AsyncGenerator<SseMessage> {
    if (!response.body) throw new ProviderProtocolError("Provider response has no body");
    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    let buffer = "";
    try {
        for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            for (;;) {
                const boundary = /\r?\n\r?\n/u.exec(buffer);
                if (!boundary) break;
                const block = buffer.slice(0, boundary.index);
                buffer = buffer.slice(boundary.index + boundary[0].length);
                const message = parseSseBlock(block);
                if (message) yield message;
            }
        }
        buffer += decoder.decode();
        const trailing = parseSseBlock(buffer);
        if (trailing) yield trailing;
    } finally {
        reader.releaseLock();
    }
}

function parseSseBlock(block: string): SseMessage | null {
    if (block.length === 0) return null;
    let event: string | null = null;
    const data: string[] = [];
    for (const line of block.split(/\r?\n/u)) {
        if (line.length === 0 || line.startsWith(":")) continue;
        const colon = line.indexOf(":");
        const field = colon < 0 ? line : line.slice(0, colon);
        let value = colon < 0 ? "" : line.slice(colon + 1);
        if (value.startsWith(" ")) value = value.slice(1);
        if (field === "event") event = value;
        else if (field === "data") data.push(value);
    }
    if (data.length === 0) return null;
    return { event, data: data.join("\n") };
}

export function parseJson(text: string, context: string): unknown {
    try {
        return JSON.parse(text) as unknown;
    } catch {
        throw new ProviderProtocolError(`Invalid JSON in ${context}`);
    }
}

export function isRecord(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

export function asRecord(value: unknown, context: string): Record<string, unknown> {
    if (!isRecord(value)) throw new ProviderProtocolError(`Invalid ${context}`);
    return value;
}

export function asString(value: unknown, context: string): string {
    if (typeof value !== "string") throw new ProviderProtocolError(`Invalid ${context}`);
    return value;
}

export function asNumber(value: unknown, context: string): number {
    if (typeof value !== "number" || !Number.isFinite(value)) throw new ProviderProtocolError(`Invalid ${context}`);
    return value;
}

export function usageOrNull(value: unknown): ModelUsage | null {
    if (!isRecord(value)) return null;
    const input = value.input_tokens ?? value.prompt_tokens ?? value.promptTokenCount;
    const output = value.output_tokens ?? value.completion_tokens ?? value.candidatesTokenCount;
    const total = value.total_tokens ?? value.totalTokenCount;
    if (typeof input !== "number" || typeof output !== "number" || typeof total !== "number") return null;
    return { inputTokens: input, outputTokens: output, totalTokens: total };
}

/** Adapters call this before any HTTP request. */
export function assertCapabilities(request: ModelRequest, capabilities: ModelCapabilities): void {
    const reject = (name: string, state: string): never => {
        throw new UnsupportedRequestError(`Model capability ${name} is ${state}`);
    };
    if (capabilities.streaming !== "supported") reject("streaming", capabilities.streaming);
    if (capabilities.text !== "supported") reject("text", capabilities.text);
    const hasImage = request.messages.some(message =>
        message.role === "user" && typeof message.content !== "string" &&
        message.content.some(part => part.type === "image"));
    if (hasImage && capabilities.imageInput !== "supported") reject("image-input", capabilities.imageInput);
    if ((request.tools?.length ?? 0) > 0 && capabilities.tools !== "supported") reject("tools", capabilities.tools);
    if (request.parameters?.parallelToolCalls !== undefined && capabilities.parallelToolCalls !== "supported") {
        reject("parallel-tool-calls", capabilities.parallelToolCalls);
    }
}

export type ParameterSupport = Readonly<Record<keyof NonNullable<ModelRequest["parameters"]>, "supported" | "unsupported" | "unverified">>;

/** Any explicit parameter must be positively supported; inherit/omit are represented by absence. */
export function assertParameters(request: ModelRequest, support: ParameterSupport): void {
    for (const [name, value] of Object.entries(request.parameters ?? {})) {
        if (value === undefined) continue;
        const state = support[name as keyof ParameterSupport];
        if (state !== "supported") {
            throw new UnsupportedRequestError(`Parameter ${name} is ${state ?? "unverified"} for this protocol`);
        }
    }
}

interface Draft {
    id?: string;
    name?: string;
    fragments: string[];
    complete?: string;
}

/** Buffer protocol tool deltas; no tool call exists in the canonical stream until finalize succeeds. */
export class ToolCallAccumulator {
    private readonly drafts = new Map<number, Draft>();

    add(index: number, fragment: { id?: string; name?: string; argumentsDelta?: string }): void {
        if (!Number.isInteger(index) || index < 0) throw new ProviderProtocolError("Invalid tool call index");
        const draft = this.drafts.get(index) ?? { fragments: [] };
        if (fragment.id !== undefined) {
            if (draft.id !== undefined && draft.id !== fragment.id) throw new ProviderProtocolError("Tool call id changed mid-stream");
            draft.id = fragment.id;
        }
        if (fragment.name !== undefined) {
            if (draft.name !== undefined && draft.name !== fragment.name) throw new ProviderProtocolError("Tool call name changed mid-stream");
            draft.name = fragment.name;
        }
        if (fragment.argumentsDelta !== undefined) draft.fragments.push(fragment.argumentsDelta);
        this.drafts.set(index, draft);
    }

    complete(index: number, argumentsText: string): void {
        const draft = this.drafts.get(index) ?? { fragments: [] };
        draft.complete = argumentsText;
        this.drafts.set(index, draft);
    }

    get size(): number {
        return this.drafts.size;
    }

    finalize(): readonly ModelToolCall[] {
        const calls: ModelToolCall[] = [];
        const ids = new Set<string>();
        for (const index of [...this.drafts.keys()].sort((a, b) => a - b)) {
            const draft = this.drafts.get(index)!;
            if (!draft.id) throw new ProviderProtocolError(`Tool call ${index} has no id`);
            if (!draft.name) throw new ProviderProtocolError(`Tool call ${index} has no name`);
            if (ids.has(draft.id)) throw new ProviderProtocolError(`Duplicate tool call id ${draft.id}`);
            ids.add(draft.id);
            const text = draft.complete ?? draft.fragments.join("");
            if (text.length === 0) throw new ProviderProtocolError(`Tool call ${draft.id} has no complete arguments`);
            const parsed = parseJson(text, `tool call ${draft.id}`);
            if (!isRecord(parsed)) throw new ProviderProtocolError(`Tool call ${draft.id} arguments are not an object`);
            calls.push({ id: draft.id, name: draft.name, arguments: parsed as { [key: string]: JsonValue } });
        }
        return calls;
    }
}

/** A protocol may not silently drop a canonical parameter it cannot represent. */
export function rejectUnmappedParameters(request: ModelRequest, allowed: Readonly<Record<string, true>>): void {
    for (const name of Object.keys(request.parameters ?? {})) {
        const value = request.parameters?.[name as keyof NonNullable<ModelRequest["parameters"]>];
        if (value !== undefined && !Object.hasOwn(allowed, name)) {
            throw new UnsupportedRequestError(`Parameter ${name} is not representable by this protocol`);
        }
    }
}

export function toolTerminal(reason: string | null): "tool-calls" | "stop" | "length" | "content-filter" | "incomplete" | "error" {
    switch (reason) {
        case "tool_calls":
        case "tool_use":
        case "function_call":
            return "tool-calls";
        case "stop":
        case "end_turn":
        case "stop_sequence":
        case "STOP":
            return "stop";
        case "length":
        case "max_tokens":
        case "MAX_TOKENS":
            return "length";
        case "content_filter":
        case "refusal":
        case "SAFETY":
        case "RECITATION":
        case "BLOCKLIST":
        case "PROHIBITED_CONTENT":
        case "SPII":
            return "content-filter";
        case "incomplete":
        case "INCOMPLETE":
            return "incomplete";
        default:
            return reason === null ? "incomplete" : "error";
    }
}

export async function openStream(
    fetchImpl: FetchLike,
    endpoint: string,
    headers: Readonly<Record<string, string>>,
    body: unknown,
    signal: AbortSignal | undefined,
): Promise<Response> {
    let response: Response;
    try {
        response = await fetchImpl(endpoint, {
            method: "POST",
            headers: { "content-type": "application/json", accept: "text/event-stream", ...headers },
            body: JSON.stringify(body),
            signal,
        });
    } catch (error) {
        if (signal?.aborted || error instanceof DOMException && error.name === "AbortError") {
            throw new ProviderInterrupted("Model request was cancelled");
        }
        throw new ProviderError("interrupted", error instanceof Error ? error.message : "Model request failed");
    }
    if (!response.ok) {
        let detail = "";
        try { detail = (await response.text()).slice(0, 4096); } catch { /* status remains the evidence */ }
        throw new ProviderHttpError(response.status, `Provider returned HTTP ${response.status}${detail ? `: ${detail}` : ""}`);
    }
    return response;
}

export function authHeaders(options: ProviderOptions, extra: Readonly<Record<string, string>>): Record<string, string> {
    return { ...options.headers, ...extra };
}

export function assertNotAborted(signal: AbortSignal | undefined): void {
    if (signal?.aborted) throw new ProviderInterrupted("Model request was cancelled");
}
