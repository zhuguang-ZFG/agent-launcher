import type { ModelRequest, ModelUsage, ProviderStreamEvent } from "../../../contracts/src/models.ts";
import {
    ProviderInterrupted, ProviderProtocolError, ToolCallAccumulator, asRecord, asString, assertCapabilities, assertNotAborted,
    authHeaders, openStream, parseJson, readSse, rejectUnmappedParameters, usageOrNull,
    type ModelProvider, type ProviderOptions, type StreamOptions,
} from "../provider.ts";

const supportedParameters = {
    temperature: true,
    topP: true,
    maxOutputTokens: true,
    seed: true,
    parallelToolCalls: true,
} as const;

export class OpenAiResponsesProvider implements ModelProvider {
    readonly protocol = "openai-responses" as const;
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
            responsesBody(request),
            options.signal,
        );
        const tools = new ToolCallAccumulator();
        let usage: ModelUsage | null = null;
        let terminal: "stop" | "tool-calls" | "length" | "content-filter" | "incomplete" | "error" | null = null;
        let rawReason: string | null = null;
        try {
            for await (const message of readSse(response)) {
                const event = asRecord(parseJson(message.data, "OpenAI responses event"), "OpenAI responses event");
                const type = asString(event.type, "OpenAI responses event type");
                if (type === "response.output_text.delta") {
                    const delta = asString(event.delta, "OpenAI responses text delta");
                    if (delta.length > 0) yield { type: "text-delta", text: delta };
                } else if (type === "response.output_item.added") {
                    const item = asRecord(event.item, "OpenAI responses output item");
                    if (item.type === "function_call") {
                        const index = integer(event.output_index, "OpenAI responses output index");
                        tools.add(index, {
                            id: optionalString(item.call_id) ?? asString(item.id, "OpenAI responses function call id"),
                            name: asString(item.name, "OpenAI responses function name"),
                            argumentsDelta: optionalString(item.arguments),
                        });
                    }
                } else if (type === "response.function_call_arguments.delta") {
                    tools.add(integer(event.output_index, "OpenAI responses output index"), {
                        argumentsDelta: asString(event.delta, "OpenAI responses argument delta"),
                    });
                } else if (type === "response.function_call_arguments.done") {
                    tools.complete(integer(event.output_index, "OpenAI responses output index"),
                        asString(event.arguments, "OpenAI responses arguments"));
                } else if (type === "response.completed") {
                    const completed = asRecord(event.response, "OpenAI responses completed response");
                    if (completed.status !== "completed") throw new ProviderProtocolError("OpenAI responses completed without completed status");
                    usage = usageOrNull(completed.usage);
                    collectOutput(completed.output, tools);
                    terminal = tools.size > 0 ? "tool-calls" : "stop";
                    rawReason = "completed";
                    break;
                } else if (type === "response.incomplete") {
                    terminal = "incomplete";
                    rawReason = "incomplete";
                    break;
                } else if (type === "response.failed") {
                    terminal = "error";
                    rawReason = "failed";
                    break;
                } else if (type === "error") {
                    terminal = "error";
                    rawReason = "error";
                    break;
                }
            }
        } catch (error) {
            if (options.signal?.aborted || error instanceof ProviderInterrupted) {
                throw new ProviderInterrupted("Model request was cancelled");
            }
            throw error;
        }
        if (terminal === null) throw new ProviderInterrupted("OpenAI responses stream ended without a terminal event");
        if (terminal === "tool-calls") {
            for (const toolCall of tools.finalize()) yield { type: "tool-call", toolCall };
        } else if (tools.size > 0) {
            throw new ProviderProtocolError("OpenAI responses reported tools without a completed tool turn");
        }
        if (usage) yield { type: "usage", usage };
        yield { type: "terminal", reason: terminal, rawReason };
    }
}

function collectOutput(output: unknown, tools: ToolCallAccumulator): void {
    if (output === undefined) return;
    if (!Array.isArray(output)) throw new ProviderProtocolError("OpenAI responses output is not an array");
    output.forEach((value, index) => {
        const item = asRecord(value, "OpenAI responses output entry");
        if (item.type !== "function_call") return;
        const callId = optionalString(item.call_id) ?? asString(item.id, "OpenAI responses function call id");
        const name = asString(item.name, "OpenAI responses function name");
        tools.add(index, { id: callId, name });
        if (item.arguments !== undefined) {
            tools.complete(index, asString(item.arguments, "OpenAI responses arguments"));
        }
    });
}

function responsesBody(request: ModelRequest): unknown {
    const input: unknown[] = [];
    const instructions: string[] = [];
    for (const message of request.messages) {
        if (message.role === "system") {
            instructions.push(message.content);
        } else if (message.role === "tool") {
            input.push({ type: "function_call_output", call_id: message.toolCallId, output: message.content });
        } else if (message.role === "assistant") {
            if (message.content.length > 0) {
                input.push({ role: "assistant", content: [{ type: "output_text", text: message.content }] });
            }
            for (const call of message.toolCalls ?? []) {
                input.push({
                    type: "function_call",
                    call_id: call.id,
                    name: call.name,
                    arguments: JSON.stringify(call.arguments),
                });
            }
        } else {
            const parts = typeof message.content === "string" ? [{ type: "text" as const, text: message.content }] : message.content;
            input.push({
                role: "user",
                content: parts.map(part => part.type === "text"
                    ? { type: "input_text", text: part.text }
                    : { type: "input_image", image_url: `data:${part.mediaType};base64,${part.data}` }),
            });
        }
    }
    const body: Record<string, unknown> = { model: request.model, stream: true, input };
    if (instructions.length > 0) body.instructions = instructions.join("\n\n");
    if (request.tools?.length) {
        body.tools = request.tools.map(tool => ({
            type: "function",
            name: tool.name,
            ...(tool.description === undefined ? {} : { description: tool.description }),
            parameters: tool.parameters,
        }));
    }
    const parameters = request.parameters ?? {};
    if (parameters.temperature !== undefined) body.temperature = parameters.temperature;
    if (parameters.topP !== undefined) body.top_p = parameters.topP;
    if (parameters.maxOutputTokens !== undefined) body.max_output_tokens = parameters.maxOutputTokens;
    if (parameters.seed !== undefined) body.seed = parameters.seed;
    if (parameters.parallelToolCalls !== undefined) body.parallel_tool_calls = parameters.parallelToolCalls;
    return body;
}

function integer(value: unknown, name: string): number {
    if (typeof value !== "number" || !Number.isInteger(value)) throw new ProviderProtocolError(`Invalid ${name}`);
    return value;
}

function optionalString(value: unknown): string | undefined {
    return value === undefined || value === null ? undefined : asString(value, "OpenAI responses string");
}
