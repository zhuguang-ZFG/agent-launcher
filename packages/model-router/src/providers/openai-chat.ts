import type { ModelRequest, ModelUsage, ProviderStreamEvent } from "../../../contracts/src/models.ts";
import {
    ProviderInterrupted, ProviderProtocolError, ToolCallAccumulator, asRecord, asString, assertCapabilities, assertNotAborted,
    authHeaders, openStream, parseJson, readSse, rejectUnmappedParameters, toolTerminal, usageOrNull,
    type ModelProvider, type ProviderOptions, type StreamOptions,
} from "../provider.ts";

const supportedParameters = {
    temperature: true,
    topP: true,
    maxOutputTokens: true,
    seed: true,
    parallelToolCalls: true,
} as const;

export class OpenAiChatProvider implements ModelProvider {
    readonly protocol = "openai-chat" as const;
    private readonly options: ProviderOptions;
    constructor(options: ProviderOptions) { this.options = options; }

    async *stream(request: ModelRequest, options: StreamOptions = {}): AsyncIterable<ProviderStreamEvent> {
        assertCapabilities(request, this.options.capabilities);
        rejectUnmappedParameters(request, supportedParameters);
        assertNotAborted(options.signal);
        const response = await openStream(
            options.fetch ?? this.options.fetch ?? fetch,
            this.options.endpoint,
            authHeaders(this.options, { authorization: `Bearer ${this.options.apiKey}` }),
            chatBody(request),
            options.signal,
        );
        const tools = new ToolCallAccumulator();
        let finishReason: string | null = null;
        let usage: ModelUsage | null = null;
        let sawDone = false;
        try {
            for await (const message of readSse(response)) {
                if (message.data === "[DONE]") {
                    sawDone = true;
                    break;
                }
                const payload = asRecord(parseJson(message.data, "OpenAI chat event"), "OpenAI chat event");
                const choices = payload.choices;
                if (choices === undefined) {
                    if (payload.usage !== undefined) usage = usageOrNull(payload.usage);
                    if (payload.error !== undefined) throw new ProviderProtocolError("OpenAI chat returned an error event");
                    continue;
                }
                if (!Array.isArray(choices)) throw new ProviderProtocolError("OpenAI chat choices is not an array");
                if (choices.length === 0) {
                    if (payload.usage !== undefined) usage = usageOrNull(payload.usage);
                    continue;
                }
                const choice = asRecord(choices[0], "OpenAI chat choice");
                const delta = choice.delta === undefined ? {} : asRecord(choice.delta, "OpenAI chat delta");
                if (typeof delta.content === "string" && delta.content.length > 0) {
                    yield { type: "text-delta", text: delta.content };
                }
                if (delta.tool_calls !== undefined) {
                    if (!Array.isArray(delta.tool_calls)) throw new ProviderProtocolError("OpenAI chat tool_calls is not an array");
                    for (const item of delta.tool_calls) {
                        const call = asRecord(item, "OpenAI chat tool call");
                        const index = call.index;
                        if (typeof index !== "number" || !Number.isInteger(index)) {
                            throw new ProviderProtocolError("OpenAI chat tool call has no integer index");
                        }
                        const fn = call.function === undefined ? undefined : asRecord(call.function, "OpenAI chat function");
                        tools.add(index, {
                            id: call.id === undefined ? undefined : asString(call.id, "OpenAI chat tool id"),
                            name: fn?.name === undefined ? undefined : asString(fn.name, "OpenAI chat tool name"),
                            argumentsDelta: fn?.arguments === undefined ? undefined
                                : asString(fn.arguments, "OpenAI chat tool arguments"),
                        });
                    }
                }
                if (choice.finish_reason !== null && choice.finish_reason !== undefined) {
                    finishReason = asString(choice.finish_reason, "OpenAI chat finish reason");
                }
                if (payload.usage !== undefined) usage = usageOrNull(payload.usage);
            }
        } catch (error) {
            if (options.signal?.aborted || error instanceof ProviderInterrupted) {
                throw new ProviderInterrupted("Model request was cancelled");
            }
            throw error;
        }
        if (!sawDone) throw new ProviderInterrupted("OpenAI chat stream ended without [DONE]");
        if (finishReason === null) {
            yield { type: "terminal", reason: "incomplete", rawReason: null };
            return;
        }
        const reason = toolTerminal(finishReason);
        if (reason === "tool-calls" || reason === "stop") {
            if (reason === "tool-calls") {
                if (tools.size === 0) throw new ProviderProtocolError("OpenAI chat finished with tool_calls but sent no tools");
                for (const toolCall of tools.finalize()) yield { type: "tool-call", toolCall };
            } else if (tools.size > 0) {
                throw new ProviderProtocolError("OpenAI chat sent tool calls with a non-tool terminal reason");
            }
        }
        if (usage) yield { type: "usage", usage };
        yield { type: "terminal", reason, rawReason: finishReason };
    }
}

function chatBody(request: ModelRequest): unknown {
    const body: Record<string, unknown> = {
        model: request.model,
        stream: true,
        stream_options: { include_usage: true },
        messages: request.messages.map(message => {
            if (message.role === "assistant") {
                return {
                    role: "assistant",
                    content: message.content,
                    ...(message.toolCalls?.length ? {
                        tool_calls: message.toolCalls.map(call => ({
                            id: call.id,
                            type: "function",
                            function: { name: call.name, arguments: JSON.stringify(call.arguments) },
                        })),
                    } : {}),
                };
            }
            if (message.role === "tool") {
                return { role: "tool", content: message.content, tool_call_id: message.toolCallId };
            }
            if (typeof message.content !== "string") {
                return {
                    role: "user",
                    content: message.content.map(part => part.type === "text"
                        ? { type: "text", text: part.text }
                        : { type: "image_url", image_url: { url: `data:${part.mediaType};base64,${part.data}` } }),
                };
            }
            return { role: message.role, content: message.content };
        }),
    };
    if (request.tools?.length) {
        body.tools = request.tools.map(tool => ({
            type: "function",
            function: {
                name: tool.name,
                ...(tool.description === undefined ? {} : { description: tool.description }),
                parameters: tool.parameters,
            },
        }));
    }
    const parameters = request.parameters ?? {};
    if (parameters.temperature !== undefined) body.temperature = parameters.temperature;
    if (parameters.topP !== undefined) body.top_p = parameters.topP;
    if (parameters.maxOutputTokens !== undefined) body.max_tokens = parameters.maxOutputTokens;
    if (parameters.seed !== undefined) body.seed = parameters.seed;
    if (parameters.parallelToolCalls !== undefined) body.parallel_tool_calls = parameters.parallelToolCalls;
    return body;
}
