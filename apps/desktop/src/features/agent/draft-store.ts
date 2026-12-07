export interface DraftContent {
    readonly text: string;
    readonly attachments: readonly string[];
}

export interface DraftSnapshot extends DraftContent {
    readonly revision: number;
}

export interface DraftStorage {
    save(key: string, snapshot: DraftSnapshot): Promise<void>;
    load(key: string): Promise<DraftSnapshot | null>;
    clear(key: string): Promise<void>;
}

export interface DraftClock {
    setTimeout(callback: () => void, ms: number): unknown;
    clearTimeout(handle: unknown): void;
}

export interface PromptSubmission extends DraftContent {
    readonly draftRevision: number;
    readonly contentDigest: string;
}

export type SubmitResult =
    | { readonly state: "frozen"; readonly submission: PromptSubmission }
    | { readonly state: "ime" };

export type AcceptResult = "accepted" | "kept";

const defaultClock: DraftClock = {
    setTimeout: (callback, ms) => globalThis.setTimeout(callback, ms),
    clearTimeout: (handle) => globalThis.clearTimeout(handle as ReturnType<typeof setTimeout>),
};

function contentDigest(content: DraftContent): string {
    let hash = 0x811c9dc5;
    const bytes = content.text + "\u0000" + content.attachments.join("\u0000");
    for (let index = 0; index < bytes.length; index += 1) {
        hash ^= bytes.charCodeAt(index);
        hash = Math.imul(hash, 0x01000193) >>> 0;
    }
    return hash.toString(16).padStart(8, "0");
}

// A draft survives window close, reconnect and page switches: edits persist with a 500ms
// debounce, failures keep the in-memory draft for the next retry, and only an accepted
// receipt that still matches the frozen revision and content may clear the field.
export class DraftSession {
    readonly #key: string;
    readonly #storage: DraftStorage;
    readonly #clock: DraftClock;
    readonly #delay: number;
    #text = "";
    #attachments: readonly string[] = Object.freeze([]);
    #revision = 0;
    #composing = false;
    #persistError: string | null = null;
    #timer: unknown = null;
    #restored = false;
    #overlays: string[] = [];

    constructor(options: { key: string; storage: DraftStorage; clock?: DraftClock; delayMs?: number }) {
        if (typeof options.key !== "string" || options.key.length === 0) {
            throw new Error("Draft key is required");
        }
        this.#key = options.key;
        this.#storage = options.storage;
        this.#clock = options.clock ?? defaultClock;
        this.#delay = options.delayMs ?? 500;
    }

    get text(): string {
        return this.#text;
    }

    get attachments(): readonly string[] {
        return this.#attachments;
    }

    get revision(): number {
        return this.#revision;
    }

    get composing(): boolean {
        return this.#composing;
    }

    get persistError(): string | null {
        return this.#persistError;
    }

    get overlays(): readonly string[] {
        return this.#overlays;
    }

    beginComposition(): void {
        this.#composing = true;
    }

    endComposition(): void {
        this.#composing = false;
    }

    // Reconnect and page switches never reset the draft or steal input; a persisted
    // snapshot is applied once into an untouched draft and never auto-submits.
    async restore(): Promise<boolean> {
        if (this.#restored || this.#revision !== 0 || this.#text !== "" || this.#attachments.length > 0) return false;
        this.#restored = true;
        try {
            const snapshot = await this.#storage.load(this.#key);
            if (!snapshot || typeof snapshot.text !== "string" || !Array.isArray(snapshot.attachments)) return false;
            this.#text = snapshot.text;
            this.#attachments = Object.freeze(snapshot.attachments.filter((entry) => typeof entry === "string"));
            this.#revision = Number.isInteger(snapshot.revision) && snapshot.revision >= 0 ? snapshot.revision : 0;
            return true;
        } catch (error) {
            this.#persistError = error instanceof Error ? error.message : String(error);
            return false;
        }
    }

    edit(change: Partial<DraftContent>): void {
        if (typeof change.text === "string") this.#text = change.text;
        if (Array.isArray(change.attachments)) this.#attachments = Object.freeze([...change.attachments]);
        this.#revision += 1;
        this.#schedule();
    }

    // While the IME owns the composition the field never produces a prompt; committed
    // text arrives through edit() and only then can be frozen for sending.
    submit(): SubmitResult {
        if (this.#composing) return { state: "ime" };
        const content = Object.freeze({ text: this.#text, attachments: Object.freeze([...this.#attachments]) });
        return {
            state: "frozen",
            submission: Object.freeze({ draftRevision: this.#revision, contentDigest: contentDigest(content), ...content }),
        };
    }

    // busy, cancel, unknown results and reconnect never clear a draft; a receipt only
    // clears the original text when the user has not edited since the submission.
    accept(receipt: PromptSubmission): AcceptResult {
        const current = { text: this.#text, attachments: this.#attachments };
        if (!Number.isInteger(receipt.draftRevision) || receipt.draftRevision !== this.#revision) return "kept";
        if (receipt.contentDigest !== contentDigest(current)) return "kept";
        this.#text = "";
        this.#attachments = Object.freeze([]);
        this.#revision += 1;
        this.#schedule();
        return "accepted";
    }

    openLayer(name: string): void {
        this.#overlays.push(name);
    }

    // Esc closes only the highest layer; the draft and its revision stay untouched.
    closeTop(): string | null {
        return this.#overlays.pop() ?? null;
    }

    async flush(): Promise<void> {
        this.#cancel();
        await this.#write();
    }

    #schedule(): void {
        this.#cancel();
        this.#timer = this.#clock.setTimeout(() => {
            this.#timer = null;
            void this.#write();
        }, this.#delay);
    }

    #cancel(): void {
        if (this.#timer !== null) {
            this.#clock.clearTimeout(this.#timer);
            this.#timer = null;
        }
    }

    async #write(): Promise<void> {
        try {
            await this.#storage.save(this.#key, Object.freeze({
                text: this.#text,
                attachments: Object.freeze([...this.#attachments]),
                revision: this.#revision,
            }));
            this.#persistError = null;
        } catch (error) {
            this.#persistError = error instanceof Error ? error.message : String(error);
        }
    }
}
