import { decodeContract } from "./index.ts";
import { ContractError } from "./json.ts";
import type { ContractTypes } from "./contract-types.ts";

export const MAX_PENDING_CONTROL_REQUESTS = 32;

export class FrameDispatcher<Name extends keyof ContractTypes> {
    #name: Name;
    #onFrame: (value: ContractTypes[Name]) => void;
    #onDiagnostic?: (text: string) => void;

    constructor(name: Name, onFrame: (value: ContractTypes[Name]) => void, onDiagnostic?: (text: string) => void) {
        this.#name = name;
        this.#onFrame = onFrame;
        this.#onDiagnostic = onDiagnostic;
    }

    protocol(frame: Uint8Array | string): void {
        this.#onFrame(decodeContract(this.#name, frame));
    }

    diagnostic(text: string): void {
        this.#onDiagnostic?.(text);
    }
}

export class ControlRequests {
    #pending = 0;

    get pending(): number { return this.#pending; }

    async run<T>(request: () => T | PromiseLike<T>): Promise<T> {
        if (this.#pending === MAX_PENDING_CONTROL_REQUESTS) throw new ContractError("ResourceBusy");
        this.#pending++;
        try {
            return await request();
        } finally {
            this.#pending--;
        }
    }
}

