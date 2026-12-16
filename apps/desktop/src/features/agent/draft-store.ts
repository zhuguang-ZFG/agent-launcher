export interface DraftContent {
    readonly text: string;
    readonly attachments: readonly string[];
}

export interface DraftSnapshot extends DraftContent {
    readonly revision: number;
}

export interface DraftStorage {
    // Atomically compare and save. null requires an absent key. Return false on conflict.
    save(key: string, snapshot: DraftSnapshot, expectedRevision: number | null): Promise<boolean>;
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
    | { readonly state: "busy" }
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

// The page preview keeps its draft in memory. With storage, edits persist after
// a 500ms debounce and failures keep the draft for the next retry.
export class DraftSession {
    readonly #key: string;
    readonly #storage?: DraftStorage;
    readonly #clock: DraftClock;
    readonly #delay: number;
    #text = "";
    #attachments: readonly string[] = Object.freeze([]);
    #revision = 0;
    #composing = false;
    #pending: PromptSubmission | null = null;
    #savedRevision: number | null = null;
    #writes = Promise.resolve();
    #persistError: string | null = null;
    #timer: unknown = null;
    #restored = false;
    #overlays: string[] = [];

    constructor(options: { key: string; storage?: DraftStorage; clock?: DraftClock; delayMs?: number }) {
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
        // Capture the last committed text before the IME edits the buffer.
        if (this.#timer !== null) void this.flush();
        this.#composing = true;
    }

    endComposition(): void {
        this.#composing = false;
        this.#schedule();
    }

    // Reconnect and page switches never reset the draft or steal input; a persisted
    // snapshot is applied once into an untouched draft and never auto-submits.
    async restore(): Promise<boolean> {
        if (!this.#storage || this.#restored || this.#revision !== 0 || this.#composing || this.#pending) return false;
        this.#restored = true;
        try {
            const snapshot = await this.#storage.load(this.#key);
            if (this.#revision !== 0 || this.#composing || this.#pending) return false;
            this.#persistError = null;
            if (!snapshot) return false;
            if (typeof snapshot.text !== "string" || !Array.isArray(snapshot.attachments)
                || !snapshot.attachments.every(entry => typeof entry === "string")
                || !Number.isSafeInteger(snapshot.revision) || snapshot.revision < 0) {
                throw new Error("InvalidDraftSnapshot");
            }
            this.#text = snapshot.text;
            this.#attachments = Object.freeze([...snapshot.attachments]);
            this.#revision = snapshot.revision;
            this.#savedRevision = snapshot.revision;
            return true;
        } catch (error) {
            this.#restored = false;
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
        if (this.#pending) return { state: "busy" };
        const content = Object.freeze({ text: this.#text, attachments: Object.freeze([...this.#attachments]) });
        this.#pending = Object.freeze({ draftRevision: this.#revision, contentDigest: contentDigest(content), ...content });
        return { state: "frozen", submission: this.#pending };
    }

    // This is the local frozen submission, never a deserialized Host receipt.
    // Equal revisions and text in two composers do not identify the same send.
    accept(receipt: PromptSubmission): AcceptResult {
        if (receipt !== this.#pending) return "kept";
        this.#pending = null;
        if (this.#composing || receipt.draftRevision !== this.#revision) return "kept";
        const current = { text: this.#text, attachments: this.#attachments };
        if (receipt.contentDigest !== contentDigest(current)) return "kept";
        this.#text = "";
        this.#attachments = Object.freeze([]);
        this.#revision += 1;
        this.#schedule();
        return "accepted";
    }

    reject(receipt: PromptSubmission): void {
        if (receipt === this.#pending) this.#pending = null;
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
        if (!this.#storage || this.#composing) return;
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

    #write(): Promise<void> {
        const storage = this.#storage;
        if (!storage || this.#composing || this.#revision === 0) return this.#writes;
        const snapshot = Object.freeze({ text: this.#text, attachments: this.#attachments, revision: this.#revision });
        // A slow save of an accepted clear must finish before a newer flush.
        this.#writes = this.#writes.then(async () => {
            if (snapshot.revision === this.#savedRevision) return;
            try {
                const saved = await storage.save(this.#key, snapshot, this.#savedRevision);
                if (!saved) {
                    this.#persistError = "OperationConflict";
                    return;
                }
                this.#savedRevision = snapshot.revision;
                this.#persistError = null;
            } catch (error) {
                this.#persistError = error instanceof Error ? error.message : String(error);
            }
        });
        return this.#writes;
    }
}
