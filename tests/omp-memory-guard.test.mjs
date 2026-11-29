import test from "node:test";
import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import memoryGuard, { checkMemory, createMemoryGate, restrictConcurrency } from "../src/AgentLauncher.Windows/omp-memory-guard.mjs";

const pipe = "AgentLauncher-memory-" + "a".repeat(32);
function transport(send) {
    return () => {
        const socket = new EventEmitter();
        socket.setEncoding = () => {};
        socket.destroy = () => {};
        socket.write = request => { assert.deepEqual(request, Buffer.from([1])); queueMicrotask(() => send(socket)); };
        queueMicrotask(() => socket.emit("connect"));
        return socket;
    };
}

test("ACC-R07 fresh allow and deny responses survive fragmented delivery", async () => {
    for (const allowed of [true, false]) {
        const result = await checkMemory(pipe, transport(socket => {
            socket.emit("data", '{"allowed":');
            socket.emit("data", `${allowed},"reason":"中文内存余量"}\n`);
        }));
        assert.deepEqual(result, { allowed, reason: "中文内存余量" });
    }
});
test("ACC-R07 missing endpoint, closed peer, malformed and oversized responses block", async () => {
    assert.equal((await checkMemory(undefined)).allowed, false);
    for (const send of [s => s.emit("close"), s => s.emit("error", new Error("gone")),
        s => s.emit("data", "{}\n"), s => s.emit("data", "x".repeat(4097)), s => s.emit("data", "not-json\n")]) {
        assert.equal((await checkMemory(pipe, transport(send))).allowed, false);
    }
});
test("ACC-R07 a silent endpoint has a bounded wait", async () => {
    const start = Date.now();
    let destroyed = false;
    const connect = transport(() => {});
    assert.equal((await checkMemory(pipe, () => {
        const socket = connect();
        socket.destroy = () => { destroyed = true; };
        return socket;
    })).allowed, false);
    assert.equal(destroyed, true, "timed-out socket remained open");
    assert.ok(Date.now() - start < 3000);
});
test("ACC-R07 scheduler cap preserves a user's lower concurrency and does not touch async jobs", () => {
    for (const physicalBytes of [15.2 * 1024 ** 3, 16 * 1024 ** 3, 32 * 1024 ** 3, NaN]) {
    const cap = !Number.isFinite(physicalBytes) || physicalBytes <= 16 * 1024 ** 3 ? 1 : 2;
    for (const initial of [0, 1, 2, 4, 32]) {
        let current = initial;
        let writes = 0;
        const scope = {};
        const lookup = id => {
            assert.equal(id, "task.maxConcurrency");
            return { get: s => { assert.equal(s, scope); return current; }, override: (s, value) => { assert.equal(s, scope); current = value; writes++; } };
        };
        assert.equal(restrictConcurrency(lookup, scope, physicalBytes), true);
        assert.equal(current, initial === 1 ? 1 : cap);
        assert.equal(writes, initial > 0 && initial <= cap ? 0 : 1);
    }
    }
    assert.equal(restrictConcurrency(() => undefined, {}), false);
});
test("ACC-R07 extension load announces a 0x02 hello before tool_call registration", async () => {
    const previous = process.env.AGENT_LAUNCHER_MEMORY_PIPE;
    process.env.AGENT_LAUNCHER_MEMORY_PIPE = pipe;
    try {
        const requests = [];
        const registered = [];
        const pi = { on: (name, handler) => registered.push({ name, handler }) };
        memoryGuard(pi, () => {
            const socket = new EventEmitter();
            socket.setEncoding = () => {};
            socket.destroy = () => {};
            socket.write = request => {
                requests.push(Buffer.from(request));
                queueMicrotask(() => socket.emit("data", '{"allowed":true,"reason":"内存保护已加载"}\n'));
            };
            queueMicrotask(() => socket.emit("connect"));
            return socket;
        });
        assert.deepEqual(registered.map(entry => entry.name), ["agent_start", "agent_end", "session_shutdown", "tool_call"]);
        assert.equal(typeof registered.find(entry => entry.name === "tool_call").handler, "function");
        await new Promise(resolve => setTimeout(resolve, 20));
        assert.deepEqual(requests, [Buffer.from([2])]);
    } finally {
        if (previous === undefined) delete process.env.AGENT_LAUNCHER_MEMORY_PIPE;
        else process.env.AGENT_LAUNCHER_MEMORY_PIPE = previous;
    }
});
test("ACC-R07 a failed 0x02 hello retries once and never blocks tool_call registration", async () => {
    const previous = process.env.AGENT_LAUNCHER_MEMORY_PIPE;
    process.env.AGENT_LAUNCHER_MEMORY_PIPE = pipe;
    try {
        let attempts = 0;
        const registered = [];
        memoryGuard({ on: name => registered.push(name) }, () => {
            attempts++;
            const socket = new EventEmitter();
            socket.setEncoding = () => {};
            socket.destroy = () => {};
            socket.write = () => queueMicrotask(() => socket.emit("error", new Error("guard endpoint gone")));
            queueMicrotask(() => socket.emit("connect"));
            return socket;
        });
        assert.deepEqual(registered, ["agent_start", "agent_end", "session_shutdown", "tool_call"]);
        await new Promise(resolve => setTimeout(resolve, 20));
        assert.ok(attempts >= 1 && attempts <= 2, `hello attempted ${attempts} times`);
    } finally {
        if (previous === undefined) delete process.env.AGENT_LAUNCHER_MEMORY_PIPE;
        else process.env.AGENT_LAUNCHER_MEMORY_PIPE = previous;
    }
});

const pressure = { allowed: false, reason: "等待内存余量", code: "SystemPressure", retryable: true };
const ready = { allowed: true, reason: "内存余量充足", code: "Ready", retryable: false };

function controlledClock(context, earlyBy = 0) {
    let now = 0;
    const timers = new Map();
    const flush = () => new Promise(resolve => setImmediate(resolve));
    context.mock.method(performance, "now", () => now);
    context.mock.method(globalThis, "setTimeout", (callback, milliseconds) => {
        const timer = {};
        // Model timer rounding / early wakeups relative to the monotonic clock.
        timers.set(timer, { callback, due: now + Math.max(1, Math.floor(milliseconds) - earlyBy) });
        return timer;
    });
    context.mock.method(globalThis, "clearTimeout", timer => timers.delete(timer));
    return {
        async advanceTo(target) {
            await flush();
            for (let callbacks = 0; ; callbacks++) {
                const next = [...timers].sort((a, b) => a[1].due - b[1].due)[0];
                if (!next || next[1].due > target) break;
                assert.ok(callbacks < 1000, "timer loop failed to make progress");
                now = next[1].due;
                timers.delete(next[0]);
                next[1].callback();
                await flush();
            }
            now = target;
            await flush();
        }
    };
}

test("ACC-R07 temporary pressure rechecks current memory and permits recovery", async () => {
    let queries = 0;
    const gate = createMemoryGate(pipe, transport(socket => {
        queries++;
        socket.emit("data", JSON.stringify(queries < 3 ? pressure : ready) + "\n");
    }));
    const start = performance.now();
    assert.deepEqual(await gate(), ready);
    assert.equal(queries, 3);
    assert.ok(performance.now() - start >= 900, "pressure rechecks were not spaced apart");
});

test("ACC-R07 persistent pressure shares one deadline and later batch tools do not each wait again", async () => {
    let queries = 0;
    let healthy = false;
    const gate = createMemoryGate(pipe, transport(socket => {
        queries++;
        socket.emit("data", JSON.stringify(healthy ? ready : pressure) + "\n");
    }));
    const start = performance.now();
    const first = gate();
    assert.equal(gate(), first, "concurrent tools did not share the pressure wait");
    assert.deepEqual(await first, pressure);
    const elapsed = performance.now() - start;
    assert.ok(elapsed >= 7800 && elapsed < 9500, `bounded wait took ${elapsed}ms`);
    assert.ok(queries >= 2 && queries <= 17, `unexpected polling frequency: ${queries}`);
    const before = queries;
    for (let i = 0; i < 5; i++) assert.deepEqual(await gate(), pressure);
    assert.equal(queries, before + 5, "later tools retried during the failure cooldown");
    healthy = true;
    assert.deepEqual(await gate(), ready, "cooldown hid fresh recovery");
});

test("ACC-R07 early timer callbacks preserve poll spacing and the shared deadline", async context => {
    const clock = controlledClock(context, 1);
    const queryTimes = [];
    const gate = createMemoryGate(pipe, transport(socket => {
        queryTimes.push(performance.now());
        socket.emit("data", JSON.stringify(pressure) + "\n");
    }));
    const first = gate();
    let result;
    void first.then(value => { result = value; });
    assert.equal(gate(), first, "concurrent tools did not share the pressure wait");
    await clock.advanceTo(8000);
    assert.deepEqual(result, pressure, "early callbacks extended the shared deadline");
    assert.ok(queryTimes.length <= 17, `early callbacks caused extra polls: ${queryTimes.join(", ")}`);
    for (let i = 1; i < queryTimes.length; i++) {
        assert.ok(queryTimes[i] - queryTimes[i - 1] >= 500, "pressure rechecked before the next poll was due");
    }
    const before = queryTimes.length;
    assert.deepEqual(await gate(), pressure);
    assert.equal(queryTimes.length, before + 1, "deadline did not start the batch cooldown");
});

test("ACC-R07 cancellation stops a wait re-armed after an early timer callback", async context => {
    const clock = controlledClock(context, 1);
    const controller = new AbortController();
    let queries = 0;
    const gate = createMemoryGate(pipe, transport(socket => {
        queries++;
        socket.emit("data", JSON.stringify(pressure) + "\n");
    }), controller.signal);
    const result = gate();
    await clock.advanceTo(499);
    controller.abort();
    assert.equal((await result).code, "Cancelled");
    await clock.advanceTo(8000);
    assert.equal(queries, 1, "a cancelled wait sent another pressure query");
});

test("ACC-R07 the last silent IPC query expires at the shared deadline", async context => {
    const clock = controlledClock(context);
    let waiting;
    let destroyed = false;
    const gate = createMemoryGate(pipe, transport(socket => {
        if (performance.now() === 7500) {
            waiting = socket;
            socket.destroy = () => { destroyed = true; };
        } else socket.emit("data", JSON.stringify(pressure) + "\n");
    }));
    let result;
    void gate().then(value => { result = value; });
    await clock.advanceTo(7999);
    assert.ok(waiting, "last query never reached the endpoint");
    assert.equal(result, undefined, "last query did not retain its remaining IPC budget");
    assert.equal(destroyed, false);
    await clock.advanceTo(8000);
    assert.equal(result?.code, "GuardUnavailable", "last IPC query exceeded the shared deadline");
    assert.equal(destroyed, true, "deadline left the IPC socket open");
    waiting.emit("data", JSON.stringify(ready) + "\n");
    assert.equal(result.allowed, false, "late IPC recovery changed the completed denial");
});

test("ACC-R07 unavailable IPC and unclassified or unknown readings do not retry", async () => {
    for (const reply of [undefined, {}, { allowed: false, reason: "old endpoint" },
        { allowed: false, reason: "unknown reading", code: "ReadingsUnavailable", retryable: false },
        { allowed: false, reason: "unknown classification", code: "FutureStatus", retryable: true },
        { allowed: false, reason: "invalid retry type", code: "SystemPressure", retryable: "true" }]) {
        let queries = 0;
        const gate = createMemoryGate(pipe, transport(socket => {
            queries++;
            if (reply === undefined) socket.emit("error", new Error("endpoint gone"));
            else socket.emit("data", JSON.stringify(reply) + "\n");
        }));
        assert.equal((await gate()).allowed, false);
        assert.equal(queries, 1, "unavailable or unclassified response was retried");
    }
    assert.equal((await createMemoryGate(undefined)()).retryable, false);
});

function extensionHarness(send, loadRegistry = async () => ({ lookup: () => ({ get: () => 1 }) })) {
    const previous = process.env.AGENT_LAUNCHER_MEMORY_PIPE;
    process.env.AGENT_LAUNCHER_MEMORY_PIPE = pipe;
    const handlers = new Map();
    const sockets = [];
    const requests = [];
    try {
        memoryGuard({ pi: { settings: {} }, on: (name, handler) => handlers.set(name, handler) }, () => {
            const socket = new EventEmitter();
            socket.destroyed = false;
            socket.destroy = () => { socket.destroyed = true; };
            socket.setEncoding = () => {};
            socket.write = request => {
                requests.push(request[0]);
                queueMicrotask(() => {
                    if (request[0] === 2) socket.emit("data", JSON.stringify(ready) + "\n");
                    else send(socket);
                });
            };
            sockets.push(socket);
            queueMicrotask(() => socket.emit("connect"));
            return socket;
        }, loadRegistry);
    } finally {
        if (previous === undefined) delete process.env.AGENT_LAUNCHER_MEMORY_PIPE;
        else process.env.AGENT_LAUNCHER_MEMORY_PIPE = previous;
    }
    return { handlers, sockets, requests };
}

test("ACC-R07 wait remains available without registry or memory access", async () => {
    let loaded = 0;
    const harness = extensionHarness(() => assert.fail("wait queried memory"), () => { loaded++; throw new Error("unsupported host"); });
    assert.equal(await harness.handlers.get("tool_call")({ toolName: "wait" }), undefined);
    assert.equal(loaded, 0);
    assert.ok(!harness.requests.includes(1));
    harness.handlers.get("session_shutdown")();
});

test("ACC-R07 agent end cancels polling and a fresh generation can recover", async () => {
    let notifyQuery;
    const queried = new Promise(resolve => { notifyQuery = resolve; });
    let healthy = false;
    let queries = 0;
    const harness = extensionHarness(socket => {
        queries++;
        socket.emit("data", JSON.stringify(healthy ? ready : pressure) + "\n");
        notifyQuery();
    });
    const first = harness.handlers.get("tool_call")({ toolName: "bash" });
    await queried;
    // Let the response enter its delayed retry, then cancel the agent turn.
    await new Promise(resolve => setTimeout(resolve, 20));
    harness.handlers.get("agent_end")();
    healthy = true;
    harness.handlers.get("agent_start")();
    assert.deepEqual(await first, { block: true, reason: "本轮工具等待已取消。" });
    await new Promise(resolve => setTimeout(resolve, 550));
    assert.equal(queries, 1, "cancelled generation continued polling");
    assert.equal(await harness.handlers.get("tool_call")({ toolName: "bash" }), undefined);
    assert.equal(queries, 2, "new generation did not query current memory");
    assert.ok(harness.sockets.every(socket => socket.destroyed), "completed sockets remain open");
    harness.handlers.get("session_shutdown")();
});

test("ACC-R07 shutdown destroys an in-flight socket and rejects a late allow", async () => {
    let notifyQuery;
    const queried = new Promise(resolve => { notifyQuery = resolve; });
    let waiting;
    const harness = extensionHarness(socket => { waiting = socket; notifyQuery(); });
    const result = harness.handlers.get("tool_call")({ toolName: "bash" });
    await queried;
    harness.handlers.get("session_shutdown")();
    assert.equal(waiting.destroyed, true, "cancelled socket was not destroyed");
    waiting.emit("data", JSON.stringify(ready) + "\n");
    assert.deepEqual(await result, { block: true, reason: "本轮工具等待已取消。" });
    harness.handlers.get("agent_start")();
    assert.equal((await harness.handlers.get("tool_call")({ toolName: "bash" })).block, true);
    assert.equal(harness.requests.filter(value => value === 1).length, 1, "shutdown allowed a later query");
});
