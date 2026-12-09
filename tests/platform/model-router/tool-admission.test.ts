import assert from "node:assert/strict";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import test, { type TestContext } from "node:test";
import type { ModelRequest, ProviderStreamEvent } from "../../../packages/contracts/src/models.ts";
import {
    AnthropicProvider, GeminiProvider, OpenAiChatProvider, ProviderInterrupted, ProviderProtocolError,
    ToolCallAccumulator, UnsupportedRequestError, assertCapabilities, assertParameters,
} from "../../../packages/model-router/src/index.ts";

const capabilities = {
    text: "supported",
    imageInput: "supported",
    tools: "supported",
    parallelToolCalls: "supported",
    streaming: "supported",
} as const;

const request: ModelRequest = {
    model: "fixture-model",
    messages: [{ role: "user", content: "run the tools" }],
    tools: [{ name: "weather", parameters: { type: "object" } }],
    parameters: { maxOutputTokens: 64 },
};

function sse(events: readonly unknown[], done = false): string {
    return events.map(event => `data: ${JSON.stringify(event)}\n\n`).join("") + (done ? "data: [DONE]\n\n" : "");
}

async function fixture(t: TestContext, respond: (request: IncomingMessage, response: ServerResponse) => void) {
    let requests = 0;
    const server = createServer((incoming, outgoing) => {
        requests += 1;
        incoming.resume();
        respond(incoming, outgoing);
    });
    await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
    t.after(() => new Promise<void>(resolve => {
        server.closeAllConnections();
        server.close(() => resolve());
    }));
    const address = server.address() as AddressInfo;
    return { url: `http://127.0.0.1:${address.port}/v1/stream`, count: () => requests };
}

async function collectUntilError(stream: AsyncIterable<ProviderStreamEvent>): Promise<{ events: ProviderStreamEvent[]; error: unknown }> {
    const events: ProviderStreamEvent[] = [];
    try {
        for await (const event of stream) events.push(event);
    } catch (error) {
        return { events, error };
    }
    return { events, error: null };
}

test("S01 complete JSON with an abnormal terminal never publishes tools", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { content: "partial" }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: "call_a", function: { name: "weather", arguments: "{\"city\":\"Paris\"}" } }] }, finish_reason: "length" }] },
        ], true));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collectUntilError(provider.stream(request));
    assert.equal(events.error, null);
    assert.deepEqual(events.events, [
        { type: "text-delta", text: "partial" },
        { type: "terminal", reason: "length", rawReason: "length" },
    ]);
});

test("S01 truncated second tool call fails without publishing the complete first tool", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { content: "before" }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: "call_a", function: { name: "weather", arguments: "{\"city\":\"Paris\"}" } }] }, finish_reason: null }] },
            { choices: [{ index: 0, delta: { tool_calls: [{ index: 1, id: "call_b", function: { name: "weather", arguments: "{\"city\":" } }] }, finish_reason: "tool_calls" }] },
        ], true));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const result = await collectUntilError(provider.stream(request));
    assert.ok(result.error instanceof ProviderProtocolError);
    assert.deepEqual(result.events, [{ type: "text-delta", text: "before" }]);
});

test("S01 duplicate tool ids are rejected", () => {
    const accumulator = new ToolCallAccumulator();
    accumulator.add(0, { id: "same", name: "weather", argumentsDelta: "{}" });
    accumulator.add(1, { id: "same", name: "weather", argumentsDelta: "{}" });
    assert.throws(() => accumulator.finalize(), /Duplicate tool call id/u);
});

test("S01 unknown finish reason stays an error with its raw value", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { content: "odd" }, finish_reason: "vendor_specific" }] },
        ], true));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collectUntilError(provider.stream(request));
    assert.deepEqual(events.events, [
        { type: "text-delta", text: "odd" },
        { type: "terminal", reason: "error", rawReason: "vendor_specific" },
    ]);
});

test("S01 EOF after text preserves text, unknown usage and no tools", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { content: "kept" }, finish_reason: null }] },
        ]));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const result = await collectUntilError(provider.stream(request));
    assert.ok(result.error instanceof ProviderInterrupted);
    assert.deepEqual(result.events, [{ type: "text-delta", text: "kept" }]);
    assert.equal(server.count(), 1);
});

test("S01 cancellation interrupts once without retry and keeps received text", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.write(sse([
            { choices: [{ index: 0, delta: { content: "kept before cancel" }, finish_reason: null }] },
        ]));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const controller = new AbortController();
    const iterator = provider.stream(request, { signal: controller.signal })[Symbol.asyncIterator]();
    const first = await iterator.next();
    assert.deepEqual(first.value, { type: "text-delta", text: "kept before cancel" });
    controller.abort();
    await assert.rejects(async () => {
        for (;;) {
            const next = await iterator.next();
            if (next.done) return;
        }
    }, /cancelled/u);
    assert.equal(server.count(), 1);
});

test("S01 unsupported parameters and capabilities reject before any request", () => {
    assert.throws(() => assertParameters({ ...request, parameters: { seed: 7 } }, {
        seed: "unsupported",
        temperature: "supported",
        topP: "supported",
        topK: "unsupported",
        maxOutputTokens: "supported",
        parallelToolCalls: "supported",
    }), /seed is unsupported/u);
    assert.throws(() => assertCapabilities(request, {
        text: "supported",
        imageInput: "unverified",
        tools: "unverified",
        parallelToolCalls: "unverified",
        streaming: "supported",
    }), UnsupportedRequestError);
});

test("S01 Anthropic max_tokens preserves text and terminal without tools", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { type: "message_start", message: { usage: { input_tokens: 5, output_tokens: 1 } } },
            { type: "content_block_start", index: 0, content_block: { type: "text", text: "" } },
            { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "truncated" } },
            { type: "content_block_start", index: 1, content_block: { type: "tool_use", id: "toolu_a", name: "weather", input: {} } },
            { type: "content_block_delta", index: 1, delta: { type: "input_json_delta", partial_json: "{\"city\":\"Paris\"}" } },
            { type: "message_delta", delta: { stop_reason: "max_tokens" }, usage: { output_tokens: 2 } },
            { type: "message_stop" },
        ]));
    });
    const provider = new AnthropicProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collectUntilError(provider.stream(request));
    assert.deepEqual(events.events, [
        { type: "text-delta", text: "truncated" },
        { type: "usage", usage: { inputTokens: 5, outputTokens: 2, totalTokens: 7 } },
        { type: "terminal", reason: "length", rawReason: "max_tokens" },
    ]);
});

test("S01 Gemini MAX_TOKENS preserves complete candidates as non-executable", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([{
            candidates: [{
                content: { role: "model", parts: [{ text: "cut" }, { functionCall: { name: "weather", args: { city: "Paris" } } }] },
                finishReason: "MAX_TOKENS",
            }],
            usageMetadata: { promptTokenCount: 3, candidatesTokenCount: 2, totalTokenCount: 5 },
        }]));
    });
    const provider = new GeminiProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    const events = await collectUntilError(provider.stream(request));
    assert.deepEqual(events.events, [
        { type: "text-delta", text: "cut" },
        { type: "usage", usage: { inputTokens: 3, outputTokens: 2, totalTokens: 5 } },
        { type: "terminal", reason: "length", rawReason: "MAX_TOKENS" },
    ]);
});
