import type { ModelRequest, ModelUsage, ProviderStreamEvent } from "../../../contracts/src/models.ts";
import type { JsonValue } from "../../../contracts/src/json.ts";
import {
    ProviderInterrupted, ProviderProtocolError, ToolCallAccumulator, UnsupportedRequestError, asRecord, asString,
    assertCapabilities, assertNotAborted, authHeaders, isRecord, openStream, parseJson, readSse, rejectUnmappedParameters,
    toolTerminal, usageOrNull,
    type ModelProvider, type ProviderOptions, type StreamOptions,
} from "../provider.ts";

const supportedParameters = {
    temperature: true,
    topP: true,
    topK: true,
    maxOutputTokens: true,
    seed: true,
} as const;

export class GeminiProvider implements ModelProvider {
    readonly protocol = "gemini" as const;
    private readonly options: ProviderOptions;
    constructor(options: ProviderOptions) { this.options = options; }

    async *stream(request: ModelRequest, options: StreamOptions = {}): AsyncIterable<ProviderStreamEvent> {
        assertCapabilities(request, this.options.capabilities);
        rejectUnmappedParameters(request, supportedParameters);
        assertNotAborted(options.signal);
        for (const message of request.messages) {
            if (message.role === "tool" && !message.name?.trim()) {
                throw new UnsupportedRequestError("Gemini tool results require the tool name");
            }
        }
        const endpoint = this.options.endpoint.includes("alt=")
            ? this.options.endpoint
            : `${this.options.endpoint}${this.options.endpoint.includes("?") ? "&" : "?"}alt=sse`;
        const response = await openStream(
            options.fetch ?? this.options.fetch ?? fetch,
            endpoint,
            authHeaders(this.options, { "x-goog-api-key": this.options.apiKey }),
            geminiBody(request),
            options.signal,
        );
        const tools = new ToolCallAccumulator();
        let toolIndex = 0;
        let usage: ModelUsage | null = null;
        let finishReason: string | null = null;
        try {
            for await (const message of readSse(response)) {
                const payload = asRecord(parseJson(message.data, "Gemini event"), "Gemini event");
                if (payload.error !== undefined) {
                    const error = asRecord(payload.error, "Gemini error");
                    throw new ProviderProtocolError(`Gemini error: ${typeof error.status === "string" ? error.status : "unknown"}`);
                }
                if (payload.usageMetadata !== undefined) usage = usageOrNull(payload.usageMetadata);
                const candidates = payload.candidates;
                if (candidates === undefined) continue;
                if (!Array.isArray(candidates) || candidates.length === 0) continue;
                const candidate = asRecord(candidates[0], "Gemini candidate");
                const content = candidate.content === undefined ? undefined : asRecord(candidate.content, "Gemini content");
                if (content?.parts !== undefined) {
                    if (!Array.isArray(content.parts)) throw new ProviderProtocolError("Gemini parts is not an array");
                    for (const value of content.parts) {
                        const part = asRecord(value, "Gemini part");
                        if (typeof part.text === "string" && part.text.length > 0) {
                            yield { type: "text-delta", text: part.text };
                        } else if (part.functionCall !== undefined) {
                            const call = asRecord(part.functionCall, "Gemini function call");
                            const name = asString(call.name, "Gemini function name");
                            const args = call.args === undefined ? {} : call.args;
                            if (!isRecord(args)) throw new ProviderProtocolError("Gemini function arguments are not an object");
                            const index = toolIndex++;
                            tools.add(index, { id: `gemini-call-${index}`, name });
                            tools.complete(index, JSON.stringify(args as { [key: string]: JsonValue }));
                        }
                    }
                }
                if (candidate.finishReason !== undefined && candidate.finishReason !== null) {
                    finishReason = asString(candidate.finishReason, "Gemini finish reason");
                }
            }
        } catch (error) {
            if (options.signal?.aborted || error instanceof ProviderInterrupted) {
                throw new ProviderInterrupted("Model request was cancelled");
            }
            throw error;
        }
        if (finishReason === null) throw new ProviderInterrupted("Gemini stream ended without a finish reason");
        let reason = toolTerminal(finishReason);
        if (reason === "stop" && tools.size > 0) reason = "tool-calls";
        if (reason === "tool-calls") {
            if (tools.size === 0) throw new ProviderProtocolError("Gemini finished with tools but sent none");
            for (const toolCall of tools.finalize()) yield { type: "tool-call", toolCall };
        } else if (reason === "stop" && tools.size > 0) {
            throw new ProviderProtocolError("Gemini sent tool calls with a non-tool terminal reason");
        }
        if (usage) yield { type: "usage", usage };
        yield { type: "terminal", reason, rawReason: finishReason };
    }
}

function geminiBody(request: ModelRequest): unknown {
    const contents: unknown[] = [];
    const system: string[] = [];
    for (const message of request.messages) {
        if (message.role === "system") {
            system.push(message.content);
            continue;
        }
        if (message.role === "tool") {
            contents.push({
                role: "user",
                parts: [{
                    functionResponse: {
                        name: message.name,
                        response: { content: message.content },
                    },
                }],
            });
            continue;
        }
        const parts: unknown[] = [];
        if (typeof message.content === "string") {
            if (message.content.length > 0) parts.push({ text: message.content });
        } else {
            for (const part of message.content) {
                parts.push(part.type === "text"
                    ? { text: part.text }
                    : { inlineData: { mimeType: part.mediaType, data: part.data } });
            }
        }
        if (message.role === "assistant" && message.toolCalls?.length) {
            for (const call of message.toolCalls) {
                parts.push({ functionCall: { name: call.name, args: call.arguments } });
            }
        }
        contents.push({ role: message.role === "assistant" ? "model" : "user", parts });
    }
    const body: Record<string, unknown> = { contents };
    if (system.length > 0) body.systemInstruction = { parts: [{ text: system.join("\n\n") }] };
    if (request.tools?.length) {
        body.tools = [{ functionDeclarations: request.tools.map(tool => ({
            name: tool.name,
            ...(tool.description === undefined ? {} : { description: tool.description }),
            parameters: tool.parameters,
        })) }];
    }
    const parameters = request.parameters ?? {};
    const generationConfig: Record<string, unknown> = {};
    if (parameters.temperature !== undefined) generationConfig.temperature = parameters.temperature;
    if (parameters.topP !== undefined) generationConfig.topP = parameters.topP;
    if (parameters.topK !== undefined) generationConfig.topK = parameters.topK;
    if (parameters.maxOutputTokens !== undefined) generationConfig.maxOutputTokens = parameters.maxOutputTokens;
    if (parameters.seed !== undefined) generationConfig.seed = parameters.seed;
    if (Object.keys(generationConfig).length > 0) body.generationConfig = generationConfig;
    return body;
}
