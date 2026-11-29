import { createConnection } from "node:net";
import { totalmem } from "node:os";

const unavailable = "启动器内存保护连接不可用，已暂停新增工具。请核对启动器仍在运行后重试；已有工具可以继续结束。";
const cancelled = { allowed: false, reason: "本轮工具等待已取消。", code: "Cancelled", retryable: false };
const pressureCodes = new Set(["JobPressure", "PoolPressure", "SystemPressure"]);

function exchange(pipeName, request, connect, accept, { signal, timeoutMs = 1500 } = {}) {
    if (signal?.aborted || !/^AgentLauncher-memory-[0-9a-f]{32}$/.test(pipeName ?? "")) return Promise.resolve(undefined);
    return new Promise(resolve => {
        let socket;
        let text = "";
        let settled = false;
        const finish = result => {
            if (settled) return;
            settled = true;
            clearTimeout(timer);
            signal?.removeEventListener("abort", fail);
            socket?.destroy();
            resolve(result);
        };
        const fail = () => finish(undefined);
        const timer = setTimeout(fail, timeoutMs);
        signal?.addEventListener("abort", fail, { once: true });
        try {
            socket = connect(`\\\\.\\pipe\\${pipeName}`);
            if (settled) { socket.destroy(); return; }
            socket.once("connect", () => { if (!settled) socket.write(request); });
            socket.setEncoding("utf8");
            socket.on("data", chunk => {
                if (settled) return;
                text += chunk;
                if (Buffer.byteLength(text, "utf8") > 4096) return fail();
                const end = text.indexOf("\n");
                if (end < 0) return;
                try { finish(accept(text.slice(0, end))); } catch { fail(); }
            });
            socket.once("error", fail);
            socket.once("close", fail);
        } catch { fail(); }
    });
}

export function checkMemory(pipeName, connect = createConnection, options = {}) {
    return exchange(pipeName, Buffer.from([1]), connect, line => {
        const result = JSON.parse(line);
        if (typeof result.allowed !== "boolean" || typeof result.reason !== "string") throw new TypeError("invalid guard response");
        if (result.retryable !== undefined && typeof result.retryable !== "boolean"
            || result.code !== undefined && typeof result.code !== "string") throw new TypeError("invalid guard classification");
        return result;
    }, options).then(result => options.signal?.aborted ? cancelled
        : result ?? { allowed: false, reason: unavailable, code: "GuardUnavailable", retryable: false });
}

export function announceLoaded(pipeName, connect = createConnection, options = {}) {
    // A load hello only proves the extension ran; tool calls still query the endpoint below.
    return exchange(pipeName, Buffer.from([2]), connect, line => {
        const result = JSON.parse(line);
        return typeof result.allowed === "boolean" && typeof result.reason === "string";
    }, options).then(result => result === true);
}

function delayUntil(deadline, signal) {
    if (signal?.aborted) return Promise.resolve(false);
    return new Promise(resolve => {
        let timer;
        const finish = () => {
            clearTimeout(timer);
            const remaining = deadline - performance.now();
            // Timer callbacks can arrive early relative to the monotonic clock.
            // Re-arm the same wait instead of sending another pressure query.
            if (!signal?.aborted && remaining > 0) {
                timer = setTimeout(finish, Math.ceil(remaining));
                return;
            }
            signal?.removeEventListener("abort", finish);
            resolve(!signal?.aborted);
        };
        signal?.addEventListener("abort", finish, { once: true });
        finish();
    });
}

export function createMemoryGate(pipeName, connect = createConnection, signal) {
    let pending;
    let cooldownUntil = 0;
    const run = async () => {
        const deadline = performance.now() + 8000;
        let result = await checkMemory(pipeName, connect, { signal });
        while (!result.allowed && result.retryable === true && pressureCodes.has(result.code)) {
            if (signal?.aborted) return cancelled;
            if (performance.now() < cooldownUntil) return result;
            const remaining = deadline - performance.now();
            if (remaining <= 0) {
                // Omp prepares a batch before executing it. A persistent denial must not
                // make every following tool in that batch wait another eight seconds.
                cooldownUntil = performance.now() + 8000;
                return result;
            }
            if (!await delayUntil(Math.min(performance.now() + 500, deadline), signal)) return cancelled;
            const queryBudget = deadline - performance.now();
            if (queryBudget <= 0) {
                cooldownUntil = performance.now() + 8000;
                return result;
            }
            result = await checkMemory(pipeName, connect, { signal, timeoutMs: Math.min(1500, queryBudget) });
        }
        if (signal?.aborted) return cancelled;
        if (result.allowed) cooldownUntil = 0;
        return result;
    };
    return () => {
        if (signal?.aborted) return Promise.resolve(cancelled);
        // Concurrent checks share the bounded wait. This is only a fresh sample;
        // neither a successful check nor a retry reserves memory for tool execution.
        if (!pending) pending = run().finally(() => { pending = undefined; });
        return pending;
    };
}

export function restrictConcurrency(lookup, scope, physicalBytes = totalmem()) {
    const concurrency = lookup("task.maxConcurrency");
    if (!concurrency || !scope) return false;
    // Small hosts cannot sustain two growing subagents alongside the parent and MCPs.
    // Use total RAM (stable per run), not momentary free RAM that would oscillate the scheduler.
    const cap = !Number.isFinite(physicalBytes) || physicalBytes <= 16 * 1024 ** 3 ? 1 : 2;
    const current = concurrency.get(scope);
    if (!Number.isFinite(current) || current <= 0 || current > cap) concurrency.override(scope, cap);
    return concurrency.get(scope) > 0 && concurrency.get(scope) <= cap;
}

export default function memoryGuard(pi, connect = createConnection,
    loadRegistry = () => import("@oh-my-pi/pi-coding-agent/config/registry")) {
    const pipeName = process.env.AGENT_LAUNCHER_MEMORY_PIPE;
    const lifetime = new AbortController();
    let turn = new AbortController();
    let check = createMemoryGate(pipeName, connect, turn.signal);
    // Announce load immediately with the same pipe protocol, retrying once on a fresh short timeout.
    // Registration below never waits for it; a missing hello only costs the Runner's fail-open disclosure.
    const announce = () => announceLoaded(pipeName, connect, { signal: lifetime.signal })
        .then(ok => ok || announceLoaded(pipeName, connect, { signal: lifetime.signal }));
    void announce().catch(() => {});
    pi.on("agent_start", () => {
        turn.abort();
        turn = new AbortController();
        if (lifetime.signal.aborted) turn.abort();
        check = createMemoryGate(pipeName, connect, turn.signal);
    });
    pi.on("agent_end", () => turn.abort());
    pi.on("session_shutdown", () => { lifetime.abort(); turn.abort(); });
    // Omp rebinds this factory for child sessions, so the same Job gate covers their tools too.
    // The endpoint belongs to the pane; it queries live kernel counters on every call.
    pi.on("tool_call", async event => {
        // These built-ins drain/cancel existing jobs and must remain usable under pressure.
        if (event.toolName === "wait") return;
        const signal = turn.signal;
        const currentCheck = check;
        // Use Omp's per-task scheduler; do not shrink the shared async job manager,
        // whose parent jobs may themselves await child jobs occupying its slots.
        let settingsReady = false;
        try {
            const { lookup } = await loadRegistry();
            settingsReady = restrictConcurrency(lookup, pi.pi?.settings);
        } catch { /* An unsupported host must not silently execute unguarded tools. */ }
        if (signal.aborted) return { block: true, reason: cancelled.reason };
        if (!settingsReady) return { block: true, reason: "Omp 内存保护的并发设置未能生效，请使用已验证的 Omp 18.20.0 或核对扩展加载错误后重试。" };
        const result = await currentCheck();
        if (signal.aborted) return { block: true, reason: cancelled.reason };
        if (!result.allowed) return { block: true, reason: result.reason };
    });
}
