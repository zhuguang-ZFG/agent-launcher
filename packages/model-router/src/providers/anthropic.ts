import type { ModelRequest, ModelUsage, ProviderStreamEvent } from "../../../contracts/src/models.ts";
import {
    ProviderInterrupted, ProviderProtocolError, ToolCallAccumulator, UnsupportedRequestError, asRecord, asString,
    assertCapabilities, assertNotAborted, authHeaders, openStream, parseJson, readSse, rejectUnmappedParameters, toolTerminal,
    type ModelProvider, type ProviderOptions, type StreamOptions,
} from "../provider.ts";

const supportedParameters = {
    temperature: true,
    topP: true,
    topK: true,
    maxOutputTokens: true,
} as const;

export class AnthropicProvider implements ModelProvider {
    readonly protocol = "anthropic" as const;
    private readonly options: ProviderOptions;
    constructor(options: ProviderOptions) { this.options = options; }

    async *stream(request: ModelRequest, options: StreamOptions = {}): AsyncIterable<ProviderStreamEvent> {
        assertCapabilities(request, this.options.capabilities);
        rejectUnmappedParameters(request, supportedParameters);
        assertNotAborted(options.signal);
        if (request.parameters?.maxOutputTokens === undefined) {
            throw new UnsupportedRequestError("Anthropic requires an explicit maxOutputTokens value");
        }
        const response = await openStream(
            options.fetch ?? this.options.fetch ?? fetch,
            this.options.endpoint,
            authHeaders(this.options, {
                "x-api-key": this.options.apiKey,
                "anthropic-version": "2023-06-01",
            }),
            anthropicBody(request),
            options.signal,
        );
        const tools = new ToolCallAccumulator();
        let inputTokens: number | null = null;
        let outputTokens: number | null = null;
        let stopReason: string | null = null;
        let sawStop = false;
        try {
            for await (const message of readSse(response)) {
                const event = asRecord(parseJson(message.data, "Anthropic event"), "Anthropic event");
                const type = asString(event.type, "Anthropic event type");
                if (type === "message_start") {
                    const usage = asRecord(asRecord(event.message, "Anthropic message").usage, "Anthropic usage");
                    if (typeof usage.input_tokens === "number") inputTokens = usage.input_tokens;
                    if (typeof usage.output_tokens === "number") outputTokens = usage.output_tokens;
                } else if (type === "content_block_start") {
                    const content = asRecord(event.content_block, "Anthropic content block");
                    if (content.type === "tool_use") {
                        const index = indexOf(event.index);
                        tools.add(index, {
                            id: asString(content.id, "Anthropic tool id"),
                            name: asString(content.name, "Anthropic tool name"),
                        });
                        if (content.input !== undefined && Object.keys(asRecord(content.input, "Anthropic tool input")).length > 0) {
                            tools.complete(index, JSON.stringify(content.input));
                        }
                    }
                } else if (type === "content_block_delta") {
                    const delta = asRecord(event.delta, "Anthropic delta");
                    if (delta.type === "text_delta") {
                        const text = asString(delta.text, "Anthropic text delta");
                        if (text.length > 0) yield { type: "text-delta", text };
                    } else if (delta.type === "input_json_delta") {
                        tools.add(indexOf(event.index), {
                            argumentsDelta: asString(delta.partial_json, "Anthropic argument delta"),
                        });
                    }
                } else if (type === "message_delta") {
                    const delta = asRecord(event.delta, "Anthropic message delta");
                    if (delta.stop_reason !== undefined && delta.stop_reason !== null) {
                        stopReason = asString(delta.stop_reason, "Anthropic stop reason");
                    }
                    if (event.usage !== undefined) {
                        const usage = asRecord(event.usage, "Anthropic usage delta");
                        if (typeof usage.output_tokens === "number") outputTokens = usage.output_tokens;
                        if (typeof usage.input_tokens === "number") inputTokens = usage.input_tokens;
                    }
                } else if (type === "message_stop") {
                    sawStop = true;
                    break;
                } else if (type === "error") {
                    const error = asRecord(event.error, "Anthropic error");
                    throw new ProviderProtocolError(
                        `Anthropic error: ${typeof error.type === "string" ? error.type : "unknown"}`,
                    );
                }
            }
        } catch (error) {
            if (options.signal?.aborted || error instanceof ProviderInterrupted) {
                throw new ProviderInterrupted("Model request was cancelled");
            }
            throw error;
        }
        if (!sawStop) throw new ProviderInterrupted("Anthropic stream ended without message_stop");
        if (stopReason === null) {
            yield { type: "terminal", reason: "incomplete", rawReason: null };
            return;
        }
        const reason = toolTerminal(stopReason);
        if (reason === "tool-calls") {
            if (tools.size === 0) throw new ProviderProtocolError("Anthropic finished with tool_use but sent no tools");
            for (const toolCall of tools.finalize()) yield { type: "tool-call", toolCall };
        } else if (reason === "stop" && tools.size > 0) {
            throw new ProviderProtocolError("Anthropic sent tool calls with a non-tool terminal reason");
        }
        if (inputTokens !== null && outputTokens !== null) {
            const usage: ModelUsage = { inputTokens, outputTokens, totalTokens: inputTokens + outputTokens };
            yield { type: "usage", usage };
        }
        yield { type: "terminal", reason, rawReason: stopReason };
    }
}

function indexOf(value: unknown): number {
    if (typeof value !== "number" || !Number.isInteger(value) || value < 0) {
        throw new ProviderProtocolError("Invalid Anthropic content block index");
    }
    return value;
}

function anthropicBody(request: ModelRequest): unknown {
    const system = request.messages.flatMap(message => message.role === "system" ? [message.content] : []).join("\n\n");
    const messages: { role: "user" | "assistant"; content: unknown[] }[] = [];
    for (const message of request.messages) {
        if (message.role === "system") continue;
        if (message.role === "tool") {
            const content = [{ type: "tool_result", tool_use_id: message.toolCallId, content: message.content }];
            const last = messages.at(-1);
            if (last?.role === "user") last.content.push(...content);
            else messages.push({ role: "user", content });
            continue;
        }
        const content: unknown[] = [];
        if (typeof message.content === "string") {
            if (message.content.length > 0) content.push({ type: "text", text: message.content });
        } else {
            for (const part of message.content) {
                content.push(part.type === "text"
                    ? { type: "text", text: part.text }
                    : { type: "image", source: { type: "base64", media_type: part.mediaType, data: part.data } });
            }
        }
        if (message.role === "assistant" && message.toolCalls?.length) {
            for (const call of message.toolCalls) {
                content.push({ type: "tool_use", id: call.id, name: call.name, input: call.arguments });
            }
        }
        const role = message.role === "assistant" ? "assistant" : "user";
        const last = messages.at(-1);
        if (last?.role === role) last.content.push(...content);
        else messages.push({ role, content });
    }
    const body: Record<string, unknown> = {
        model: request.model,
        stream: true,
        max_tokens: request.parameters!.maxOutputTokens,
        messages,
    };
    if (system.length > 0) body.system = system;
    if (request.tools?.length) {
        body.tools = request.tools.map(tool => ({
            name: tool.name,
            ...(tool.description === undefined ? {} : { description: tool.description }),
            input_schema: tool.parameters,
        }));
    }
    const parameters = request.parameters ?? {};
    if (parameters.temperature !== undefined) body.temperature = parameters.temperature;
    if (parameters.topP !== undefined) body.top_p = parameters.topP;
    if (parameters.topK !== undefined) body.top_k = parameters.topK;
    return body;
}
