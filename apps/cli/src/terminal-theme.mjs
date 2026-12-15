// Human-readable CLI styling follows the terminal's own ANSI palette so the
// user's dark/light theme remains authoritative. Machine output never uses it.

const ANSI = Object.freeze({
    brand: "1;36",
    heading: "1",
    ready: "1;32",
    missing: "1;33",
});

export function supportsTerminalColor(ctx) {
    const env = ctx?.env ?? {};
    const noColor = Object.hasOwn(env, "NO_COLOR") && env.NO_COLOR !== "";
    return ctx?.stdout?.isTTY === true && !noColor && env.TERM !== "dumb";
}

export function terminalText(ctx, role, text) {
    const code = ANSI[role];
    if (code === undefined) throw new TypeError(`Unknown terminal style role: ${role}`);
    const value = String(text);
    if (!supportsTerminalColor(ctx)) return value;
    return `\u001b[${code}m${value}\u001b[0m`;
}
