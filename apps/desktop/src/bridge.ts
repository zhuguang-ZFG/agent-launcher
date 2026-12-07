import { callCommand, type CommandInvoker } from "./bridge/client.ts";
import type { PlatformIdentity } from "./bridge/schemas.ts";

export type { CommandInvoker } from "./bridge/client.ts";
export type { PlatformIdentity } from "./bridge/schemas.ts";

export const inTauri = typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;

const browserIdentity: PlatformIdentity = {
    product: "ChipDeck",
    version: "0.1.0-alpha.1",
    shell: "browser-preview",
    host: "not-connected",
};

async function tauriInvoke(): Promise<CommandInvoker> {
    const { invoke } = await import("@tauri-apps/api/core");
    return invoke as CommandInvoker;
}

// The shell is not wired to the Host yet: outside Tauri the identity is reported by the renderer itself.
export async function platformIdentity(): Promise<PlatformIdentity> {
    if (!inTauri) return browserIdentity;
    try {
        return (await callCommand("platform_identity", undefined, await tauriInvoke())) as PlatformIdentity;
    } catch {
        return browserIdentity;
    }
}
