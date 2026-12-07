import type { JsonValue } from "@chipdeck/contracts";

export interface PlatformIdentity {
    product: string;
    version: string;
    shell: "tauri" | "browser-preview";
    host: "not-connected";
}

interface NativeCommands {
    platform_identity: { args: undefined; result: PlatformIdentity };
}

export const inTauri = typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;

const browserIdentity: PlatformIdentity = {
    product: "ChipDeck",
    version: "0.1.0-alpha.1",
    shell: "browser-preview",
    host: "not-connected",
};

export async function callPlatform<K extends keyof NativeCommands>(
    command: K,
    args?: NativeCommands[K]["args"],
): Promise<NativeCommands[K]["result"]> {
    const { invoke } = await import("@tauri-apps/api/core");
    return invoke(command, args as Record<string, JsonValue> | undefined) as Promise<NativeCommands[K]["result"]>;
}

// The shell is not wired to the Host yet: outside Tauri the identity is reported by the renderer itself.
export async function platformIdentity(): Promise<PlatformIdentity> {
    if (!inTauri) return browserIdentity;
    try {
        return await callPlatform("platform_identity");
    } catch {
        return browserIdentity;
    }
}
