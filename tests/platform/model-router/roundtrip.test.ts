import assert from "node:assert/strict";
import { createServer, type IncomingHttpHeaders, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import test, { type TestContext } from "node:test";
import type { ModelCapabilities, ModelRequest, ProviderStreamEvent } from "../../../packages/contracts/src/models.ts";
import {
    AnthropicProvider, GeminiProvider, OpenAiChatProvider, OpenAiResponsesProvider, ProviderHttpError, ProviderProtocolError,
    UnsupportedRequestError,
} from "../../../packages/model-router/src/index.ts";

const capabilities: ModelCapabilities = {
    text: "supported",
    imageInput: "supported",
    tools: "supported",
    parallelToolCalls: "supported",
    streaming: "supported",
};

async function fixture(t: TestContext, respond: (request: IncomingMessage, response: ServerResponse) => void) {
    const bodies: Record<string, unknown>[] = [];
    const headers: IncomingHttpHeaders[] = [];
    let requests = 0;
    const server = createServer((incoming, outgoing) => {
        requests += 1;
        headers.push(incoming.headers);
        const chunks: Buffer[] = [];
        incoming.on("data", chunk => chunks.push(Buffer.from(chunk)));
        incoming.on("end", () => {
            bodies.push(JSON.parse(Buffer.concat(chunks).toString("utf8")) as Record<string, unknown>);
            respond(incoming, outgoing);
        });
    });
    await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
    t.after(() => new Promise<void>(resolve => {
        server.closeAllConnections();
        server.close(() => resolve());
    }));
    const address = server.address() as AddressInfo;
    return { url: `http://127.0.0.1:${address.port}/v1/stream`, bodies, headers, count: () => requests };
}

function sse(events: readonly unknown[]): string {
    return events.map(event => `data: ${JSON.stringify(event)}\n\n`).join("");
}

async function collect(stream: AsyncIterable<ProviderStreamEvent>): Promise<ProviderStreamEvent[]> {
    const events: ProviderStreamEvent[] = [];
    for await (const event of stream) events.push(event);
    return events;
}

const toolRequest: ModelRequest = {
    model: "fixture-model",
    messages: [
        { role: "user", content: "weather?" },
        { role: "assistant", content: "", toolCalls: [{ id: "call_a", name: "weather", arguments: { city: "Paris" } }] },
        { role: "tool", toolCallId: "call_a", name: "weather", content: "18C" },
    ],
    tools: [{ name: "weather", parameters: { type: "object" } }],
    parameters: { maxOutputTokens: 32 },
};

test("S01 Chat round-trip keeps the exact tool id and arguments", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { choices: [{ index: 0, delta: { content: "done" }, finish_reason: "stop" }] },
        ]) + "data: [DONE]\n\n");
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    assert.deepEqual(await collect(provider.stream(toolRequest)), [
        { type: "text-delta", text: "done" },
        { type: "terminal", reason: "stop", rawReason: "stop" },
    ]);
    const messages = server.bodies[0]!.messages as Record<string, unknown>[];
    assert.deepEqual(messages[1], {
        role: "assistant",
        content: "",
        tool_calls: [{ id: "call_a", type: "function", function: { name: "weather", arguments: "{\"city\":\"Paris\"}" } }],
    });
    assert.deepEqual(messages[2], { role: "tool", content: "18C", tool_call_id: "call_a" });
});

test("S01 Anthropic round-trip keeps tool_use and tool_result ids", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([
            { type: "message_start", message: { usage: { input_tokens: 1, output_tokens: 1 } } },
            { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "done" } },
            { type: "message_delta", delta: { stop_reason: "end_turn" }, usage: { output_tokens: 2 } },
            { type: "message_stop" },
        ]));
    });
    const provider = new AnthropicProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await collect(provider.stream(toolRequest));
    const messages = server.bodies[0]!.messages as Record<string, unknown>[];
    assert.deepEqual(messages[1], {
        role: "assistant",
        content: [{ type: "tool_use", id: "call_a", name: "weather", input: { city: "Paris" } }],
    });
    assert.deepEqual(messages[2], {
        role: "user",
        content: [{ type: "tool_result", tool_use_id: "call_a", content: "18C" }],
    });
});

test("S01 Gemini round-trip uses the tool name for its nameless function response", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([{ candidates: [{ content: { role: "model", parts: [{ text: "done" }] }, finishReason: "STOP" }] }]));
    });
    const provider = new GeminiProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await collect(provider.stream(toolRequest));
    const contents = server.bodies[0]!.contents as { role: string; parts: Record<string, unknown>[] }[];
    assert.deepEqual(contents[1], {
        role: "model",
        parts: [{ functionCall: { name: "weather", args: { city: "Paris" } } }],
    });
    assert.deepEqual(contents[2], {
        role: "user",
        parts: [{ functionResponse: { name: "weather", response: { content: "18C" } } }],
    });
});

for (const status of [401, 429]) {
    test(`S01 HTTP ${status} fails once without account switching or replay`, async t => {
        const server = await fixture(t, (_request, response) => {
            response.writeHead(status, { "content-type": "application/json" });
            response.end(JSON.stringify({ error: { message: "quota" } }));
        });
        const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
        await assert.rejects(collect(provider.stream(toolRequest)), (error: unknown) =>
            error instanceof ProviderHttpError && error.status === status);
        assert.equal(server.count(), 1);
    });
}

test("S01 provider error SSE is not mistaken for a successful turn", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([{ error: { message: "overloaded", type: "server_error" } }]));
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await assert.rejects(collect(provider.stream(toolRequest)), ProviderProtocolError);
    assert.equal(server.count(), 1);
});

test("S01 malformed SSE JSON is a protocol failure", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end("data: {not json}\n\n");
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await assert.rejects(collect(provider.stream(toolRequest)), ProviderProtocolError);
});

test("S01 Responses round-trip keeps function_call and function_call_output ids", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([{
            type: "response.completed",
            response: { status: "completed", usage: { input_tokens: 2, output_tokens: 1, total_tokens: 3 }, output: [] },
        }]));
    });
    const provider = new OpenAiResponsesProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await collect(provider.stream(toolRequest));
    const input = server.bodies[0]!.input as Record<string, unknown>[];
    assert.deepEqual(input[1], {
        type: "function_call",
        call_id: "call_a",
        name: "weather",
        arguments: "{\"city\":\"Paris\"}",
    });
    assert.deepEqual(input[2], { type: "function_call_output", call_id: "call_a", output: "18C" });
});

test("S01 a protocol that cannot represent topK refuses before sending", async t => {
    const server = await fixture(t, (_request, response) => {
        response.writeHead(200, { "content-type": "text/event-stream" });
        response.end(sse([{ choices: [{ index: 0, delta: { content: "unexpected" }, finish_reason: "stop" }] }]) + "data: [DONE]\n\n");
    });
    const provider = new OpenAiChatProvider({ endpoint: server.url, apiKey: "secret", capabilities });
    await assert.rejects(collect(provider.stream({
        ...toolRequest,
        parameters: { maxOutputTokens: 32, topK: 5 },
    })), UnsupportedRequestError);
    assert.equal(server.count(), 0);
});
