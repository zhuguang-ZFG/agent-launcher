// S02: project a credential service's non-secret description into the dispatch check view.
import type { CurrentCredentialSource } from "./authorization.ts";
import type { CurrentCredential } from "./types.ts";

/** Non-secret fields a credential service must expose for dispatch checks. */
export interface CredentialView {
    readonly ref: {
        readonly id: string;
        readonly provider: string;
        readonly principalIdentity: string;
        readonly bindingRevision: number;
        readonly scope: readonly string[];
        readonly storeKind: string;
    };
    readonly secretVersion: number;
    readonly revoked: boolean;
}

export interface CredentialViewService {
    describe(id: string): CredentialView;
}

function isUnavailable(error: unknown): boolean {
    if (!(error instanceof Error) || !("code" in error)) return false;
    const code: unknown = error.code;
    return code === "CredentialNotFound" || code === "CredentialInvalid";
}

/**
 * Adapts a credential service to the dispatch check. Revoked credentials stay
 * visible so dispatch reports CredentialExpired instead of "missing"; a
 * description for another id is treated as unavailable (fail closed).
 */
export class CredentialViewSource implements CurrentCredentialSource {
    readonly #service: CredentialViewService;

    constructor(service: CredentialViewService) {
        this.#service = service;
    }

    current(id: string): CurrentCredential | undefined {
        let view: CredentialView;
        try {
            view = this.#service.describe(id);
        } catch (error) {
            if (isUnavailable(error)) return undefined;
            throw error;
        }
        if (view.ref.id !== id) return undefined;
        return {
            id: view.ref.id,
            provider: view.ref.provider,
            principalIdentity: view.ref.principalIdentity,
            bindingRevision: view.ref.bindingRevision,
            scope: [...view.ref.scope],
            storeKind: view.ref.storeKind,
            secretVersion: view.secretVersion,
            valid: !view.revoked,
        };
    }
}
