import assert from "node:assert/strict";
import { createServer, type IncomingHttpHeaders, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import test, { type TestContext } from "node:test";
import type { ModelCapabilities, ModelRequest, ProviderStreamEvent } from "../../../packages/contracts/src/models.ts";
import { AnthropicProvider, GeminiProvider, OpenAiChatProvider, OpenAiResponsesProvider, assertCapabilities } from "../../../packages/model-router/src/index.ts";

const capabilities: ModelCapabilities = {
    text: "supported",
    imageInput: "supported",
    tools: "supported",
    parallelToolCalls: "supported",
    streaming: "supported",
};

const request: ModelRequest = {
    model: "fixture-model",
    messages: [
        { role: "system", content: "be exact" },
        { role: "user", content: "look up two cities" },
    ],
    tools: [
        { name: "weather", description: "city weather", parameters: { type: "object", properties: { city: { type: "string" } } } },
    ],
    parameters: { maxOutputTokens: 64 },
};

interface Captured {
    readonly body: Record<string, unknown>;
    readonly headers: IncomingHttpHeaders;
    readonly url: string;
}

async function fixture(t: TestContext, respond: (request: IncomingMessage, response: ServerResponse, body: Record<string, unknown>) => void) {
    const captured: Captured[] = [];
    const server = createServer((incoming, outgoing) => {
        const chunks: Buffer[] = [];
        incoming.on("data", chunk => chunks.push(Buffer.from(chunk)));
        incoming.on("end", () => {
            const body = JSON.parse(Buffer.concat(chunks).toString("utf8")) as Record<string, unknown>;
            captured.push({ body, headers: incoming.headers, url: incoming.url ?? "" });
            respond(incoming, outgoing, body);
        });
    });
    await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
    t.after(() => new Promise<void>(resolve => {
        server.closeAllConnections();
        server.close(() => resolve());
    }));
    const address = server.address() as AddressInfo;
    return { url: `http://127.0.0.1:${address.port}/v1/stream`, captured };
}

function sse(events: readonly unknown[]): string {
    return events.map(event => `data: ${JSON.stringify(event)}\n\n`).join("");
}

async function collect(stream: AsyncIterable<ProviderStreamEvent>): Promise<ProviderStreamEvent[]> {
    const events: ProviderStreamEvent[] = [];
    for await (const event of stream) events.push(event);
    return events;
}

test("S01 OpenAI Chat maps text, parallel tools, usage and terminal once", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { role: "assistant", content: "Hel" }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { content: "lo" }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: "call_a", type: "function", function: { name: "weather", arguments: "{\"city\":" } }] }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 0, function: { arguments: "\"Paris\"}" } }] }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 1, id: "call_b", type: "function", function: { name: "weather", arguments: "{\"city\":" } }] }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 1, function: { arguments: "\"Rome\"}" } }] }, finish_reason: "tool_calls" }] },
            { choices: [], usage: { prompt_tokens: 9, completion_tokens: 4, total_tokens: 13 } },
        ]) + "data: [DONE]\n\n");
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collect(provider.stream(request, { signal: new AbortController().signal }));

    assert.equal(server.captured.length, 1);
    assert.equal(server.captured[0]!.headers.authorization, "Bearer secret");
    assert.equal(server.captured[0]!.body.model, "fixture-model");
    assert.equal(server.captured[0]!.body.stream, true);
    assert.deepEqual(events, [
        { type: "text-delta", text: "Hel" },
        { type: "text-delta", text: "lo" },
        { type: "tool-call", toolCall: { id: "call_a", name: "weather", arguments: { city: "Paris" } } },
        { type: "tool-call", toolCall: { id: "call_b", name: "weather", arguments: { city: "Rome" } } },
        { type: "usage", usage: { inputTokens: 9, outputTokens: 4, totalTokens: 13 } },
        { type: "terminal", reason: "tool-calls", rawReason: "tool_calls" },
    ]);
});

test("S01 OpenAI Responses maps text, complete function calls and usage", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { type: "response.output_text.delta", delta: "Checking" },
            { type: "response.output_item.added", output_index: 1, item: { type: "function_call", id: "fc_1", call_id: "call_a", name: "weather", arguments: "" } },
            { type: "response.function_call_arguments.delta", output_index: 1, delta: "{\"city\":" },
            { type: "response.function_call_arguments.delta", output_index: 1, delta: "\"Paris\"}" },
            { type: "response.output_item.added", output_index: 2, item: { type: "function_call", id: "fc_2", call_id: "call_b", name: "weather", arguments: "" } },
            { type: "response.function_call_arguments.delta", output_index: 2, delta: "{\"city\":\"Rome\"}" },
            {
                type: "response.completed",
                response: {
                    status: "completed",
                    usage: { input_tokens: 11, output_tokens: 7, total_tokens: 18 },
                    output: [
                        { type: "message", role: "assistant", content: [{ type: "output_text", text: "Checking" }] },
                        { type: "function_call", call_id: "call_a", name: "weather", arguments: "{\"city\":\"Paris\"}" },
                        { type: "function_call", call_id: "call_b", name: "weather", arguments: "{\"city\":\"Rome\"}" },
                    ],
                },
            },
        ]));
    });
    const provider = new OpenAiResponsesProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collect(provider.stream(request));
    assert.deepEqual(events, [
        { type: "text-delta", text: "Checking" },
        { type: "tool-call", toolCall: { id: "call_a", name: "weather", arguments: { city: "Paris" } } },
        { type: "tool-call", toolCall: { id: "call_b", name: "weather", arguments: { city: "Rome" } } },
        { type: "usage", usage: { inputTokens: 11, outputTokens: 7, totalTokens: 18 } },
        { type: "terminal", reason: "tool-calls", rawReason: "completed" },
    ]);
});

test("S01 Anthropic maps interleaved tool fragments and authoritative usage", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { type: "message_start", message: { usage: { input_tokens: 10, output_tokens: 1 } } },
            { type: "content_block_start", index: 0, content_block: { type: "text", text: "" } },
            { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "Look" } },
            { type: "content_block_start", index: 1, content_block: { type: "tool_use", id: "toolu_a", name: "weather", input: {} } },
            { type: "content_block_start", index: 2, content_block: { type: "tool_use", id: "toolu_b", name: "weather", input: {} } },
            { type: "content_block_delta", index: 1, delta: { type: "input_json_delta", partial_json: "{\"city\":" } },
            { type: "content_block_delta", index: 2, delta: { type: "input_json_delta", partial_json: "{\"city\":" } },
            { type: "content_block_delta", index: 1, delta: { type: "input_json_delta", partial_json: "\"Paris\"}" } },
            { type: "content_block_delta", index: 2, delta: { type: "input_json_delta", partial_json: "\"Rome\"}" } },
            { type: "content_block_stop", index: 1 },
            { type: "content_block_stop", index: 2 },
            { type: "message_delta", delta: { stop_reason: "tool_use" }, usage: { output_tokens: 6 } },
            { type: "message_stop" },
        ]));
    });
    const provider = new AnthropicProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collect(provider.stream(request));
    assert.deepEqual(events, [
        { type: "text-delta", text: "Look" },
        { type: "tool-call", toolCall: { id: "toolu_a", name: "weather", arguments: { city: "Paris" } } },
        { type: "tool-call", toolCall: { id: "toolu_b", name: "weather", arguments: { city: "Rome" } } },
        { type: "usage", usage: { inputTokens: 10, outputTokens: 6, totalTokens: 16 } },
        { type: "terminal", reason: "tool-calls", rawReason: "tool_use" },
    ]);
    assert.equal(server.captured[0]!.headers["x-api-key"], "secret");
    assert.equal(server.captured[0]!.headers["anthropic-version"], "2023-06-01");
});

test("S01 Gemini maps text, synthetic parallel ids, usage and STOP tools", async t => {
    const server = await fixture(t, (incoming, response) => {
        assert.match(incoming.url ?? "", /alt=sse/u);
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            {
                candidates: [{ content: { role: "model", parts: [{ text: "Checking" }] }, finishReason: null }],
                usageMetadata: { promptTokenCount: 8, candidatesTokenCount: 1, totalTokenCount: 9 },
            },
            {
                candidates: [{
                    content: {
                        role: "model",
                        parts: [
                            { functionCall: { name: "weather", args: { city: "Paris" } } },
                            { functionCall: { name: "weather", args: { city: "Rome" } } },
                        ],
                    },
                    finishReason: "STOP",
                }],
                usageMetadata: { promptTokenCount: 8, candidatesTokenCount: 5, totalTokenCount: 13 },
            },
        ]));
    });
    const provider = new GeminiProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collect(provider.stream(request));
    assert.deepEqual(events, [
        { type: "text-delta", text: "Checking" },
        { type: "tool-call", toolCall: { id: "gemini-call-0", name: "weather", arguments: { city: "Paris" } } },
        { type: "tool-call", toolCall: { id: "gemini-call-1", name: "weather", arguments: { city: "Rome" } } },
        { type: "usage", usage: { inputTokens: 8, outputTokens: 5, totalTokens: 13 } },
        { type: "terminal", reason: "tool-calls", rawReason: "STOP" },
    ]);
});

test("S01 image request to text-only binding sends zero requests", async t => {
    let requests = 0;
    const server = await fixture(t, (_request, response) => {
        requests += 1;
        response.writeHead(500);
        response.end("must not run");
    });
    const imageRequest: ModelRequest = {
        ...request,
        messages: [{ role: "user", content: [
            { type: "text", text: "describe" },
            { type: "image", mediaType: "image/png", data: "AA==" },
        ] }],
    };
    assert.throws(
        () => assertCapabilities(imageRequest, { ...capabilities, imageInput: "unsupported" }),
        /image-input is unsupported/u,
    );
    const provider = new OpenAiChatProvider({
        endpoint: server.url,
        apiKey: "secret",
        capabilities: { ...capabilities, imageInput: "unsupported" },
    });
    await assert.rejects(async () => {
        for await (const _event of provider.stream(imageRequest)) {
            assert.fail("no stream event may be produced");
        }
    }, /image-input is unsupported/u);
    assert.equal(requests, 0);
    assert.equal(server.captured.length, 0);
});

test("S01 a UTF-8 tool argument split inside a code point survives the SSE decoder", async t => {
    let splitAt = -1;
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        const payload = Buffer.from(sse([
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: "call_cn", function: { name: "weather", arguments: "{\"city\":\"北京\"}" } }] }, finish_reason: "tool_calls" }] },
        ]) + "data: [DONE]\n\n");
        const marker = Buffer.from("北");
        splitAt = payload.indexOf(marker) + 1;
        response.write(payload.subarray(0, splitAt));
        setTimeout(() => response.end(payload.subarray(splitAt)), 10);
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collect(provider.stream(request));
    assert.ok(splitAt > 0);
    assert.deepEqual(events, [
        { type: "tool-call", toolCall: { id: "call_cn", name: "weather", arguments: { city: "北京" } } },
        { type: "terminal", reason: "tool-calls", rawReason: "tool_calls" },
    ]);
});
