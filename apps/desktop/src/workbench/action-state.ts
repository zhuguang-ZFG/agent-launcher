import { matchesCommandAvailability } from "@chipdeck/contracts";
import type { CommandAvailability, CommandAvailabilityRequest } from "@chipdeck/contracts";

export type ActionPhase = "idle" | "pending" | "needs-input" | "unavailable" | "available";

export interface ActionIdentity {
    clientInstanceId: string;
    viewId: string;
}

export class ActionState {
    readonly clientInstanceId: string;
    readonly viewId: string;
    #inputRevision = 0;
    #disposed = false;
    #pending: CommandAvailabilityRequest | null = null;
    #availability: CommandAvailability | null = null;

    constructor(identity: ActionIdentity) {
        this.clientInstanceId = identity.clientInstanceId;
        this.viewId = identity.viewId;
    }

    get disposed(): boolean {
        return this.#disposed;
    }

    get phase(): ActionPhase {
        if (this.#disposed) return "idle";
        if (this.#pending) return "pending";
        return this.#availability?.state ?? "idle";
    }

    get availability(): CommandAvailability | null {
        return this.#disposed ? null : this.#availability;
    }

    selectionChanged(): void {
        if (this.#disposed) return;
        this.#pending = null;
    }

    inputChanged(): void {
        if (this.#disposed) return;
        this.#inputRevision += 1;
        this.#pending = null;
    }

    issue(request: Omit<CommandAvailabilityRequest, "query">): CommandAvailabilityRequest {
        if (this.#disposed) throw new Error("Action view is disposed");
        const issued: CommandAvailabilityRequest = {
            ...request,
            query: {
                queryId: crypto.randomUUID(),
                clientInstanceId: this.clientInstanceId,
                viewId: this.viewId,
                selectionRevision: request.context.contextRevision,
                inputRevision: this.#inputRevision,
            },
        };
        this.#pending = issued;
        return issued;
    }

    accept(response: CommandAvailability): boolean {
        if (this.#disposed || this.#pending === null) return false;
        if (!matchesCommandAvailability(this.#pending, response)) return false;
        this.#availability = response;
        this.#pending = null;
        return true;
    }

    dispose(): void {
        this.#disposed = true;
        this.#pending = null;
        this.#availability = null;
    }
}
