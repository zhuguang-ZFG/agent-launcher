export interface SelectionRef {
    readonly resourceId: string;
    readonly revision: number;
    readonly cursor?: string;
}

export interface SelectionSnapshot<T> {
    readonly selection: SelectionRef;
    readonly value: T;
}

export type SelectionLoadResult<T> =
    | { readonly kind: "value"; readonly selection: SelectionRef; readonly value: T }
    | { readonly kind: "cursor-stale"; readonly selection: SelectionRef };

export type SelectionUpdate<T> =
    | { readonly state: "applied"; readonly value: T }
    | { readonly state: "recovering" }
    | { readonly state: "late" };

function sameSelection(left: SelectionRef, right: SelectionRef): boolean {
    return left.resourceId === right.resourceId && left.revision === right.revision && left.cursor === right.cursor;
}

function validate(selection: SelectionRef): SelectionRef {
    if (typeof selection?.resourceId !== "string" || selection.resourceId.length === 0 ||
        !Number.isInteger(selection.revision) || selection.revision < 0 ||
        (selection.cursor !== undefined && typeof selection.cursor !== "string")) {
        throw new Error("Selection requires a stable resource id, an integer revision and an optional opaque cursor");
    }
    return Object.freeze({ ...selection });
}

export class SelectionState<T> {
    #selection: SelectionRef;
    #value: T | null = null;
    #recovering = false;
    #disposed = false;
    #token = 0;

    constructor(selection: SelectionRef) {
        this.#selection = validate(selection);
    }

    get selection(): SelectionRef {
        return this.#selection;
    }

    get value(): T | null {
        return this.#disposed ? null : this.#value;
    }

    get recovering(): boolean {
        return !this.#disposed && this.#recovering;
    }

    // Approval controls only exist next to an authoritative object; a stale cursor or an
    // outstanding load never yields an "approve" affordance without data.
    get approvalAvailable(): boolean {
        return !this.#disposed && this.#value !== null && !this.#recovering;
    }

    select(next: SelectionRef): void {
        if (this.#disposed) return;
        this.#selection = validate(next);
        this.#value = null;
        this.#recovering = false;
        this.#token += 1;
    }

    async load(loader: (selection: SelectionRef) => Promise<SelectionLoadResult<T>>): Promise<SelectionUpdate<T>> {
        if (this.#disposed) return { state: "late" };
        const issued = this.#selection;
        const token = ++this.#token;
        const result = await loader(issued);
        if (this.#disposed || token !== this.#token || !sameSelection(issued, this.#selection)) {
            return { state: "late" };
        }
        if (!sameSelection(result.selection, issued)) return { state: "late" };
        if (result.kind === "cursor-stale") {
            this.#value = null;
            this.#recovering = true;
            return { state: "recovering" };
        }
        this.#value = result.value;
        this.#recovering = false;
        return { state: "applied", value: result.value };
    }

    // F07 snapshot recovery for an expired cursor; a snapshot for another object is refused.
    restore(snapshot: SelectionSnapshot<T>): boolean {
        if (this.#disposed || !this.#recovering) return false;
        if (!sameSelection(snapshot.selection, this.#selection)) return false;
        this.#value = snapshot.value;
        this.#recovering = false;
        this.#token += 1;
        return true;
    }

    dispose(): void {
        this.#disposed = true;
        this.#value = null;
        this.#recovering = false;
        this.#token += 1;
    }
}
