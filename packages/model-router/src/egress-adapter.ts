// S02 model egress adapter: the F08 policy engine is the only egress
// authority. A credential is resolved only after a decision is allowed, its
// binding is compared before any byte moves, and the secret copy is zeroed
// after the transport settles. This module does not persist credentials or
// policy and does not grant anything by itself.

import { ContractError } from "../../contracts/src/json.ts";
import { canonicalize } from "../../contracts/src/json.ts";
import type { Sha256 } from "../../contracts/src/operations.ts";
import type { EgressDecision, EgressDestination, EgressPolicyEngine, EgressTransport, EgressTransportPayload, EgressTransportResult, EgressPurpose } from "../../workspace-service/src/policies/egress.ts";
import { EgressDispatch } from "../../workspace-service/src/policies/egress.ts";
import { CredentialError, type CredentialRef, type CredentialStore, type ResolvedCredential } from "./credentials.ts";

export interface ModelEgressRequest {
    /** Exact binding frozen by the model request; a changed binding is not silently accepted. */
    readonly credential: CredentialRef;
    readonly purpose: EgressPurpose;
    readonly destination: EgressDestination;
    readonly manifestDigest: Sha256;
    readonly sourceScopes: readonly string[];
}

/**
 * Trusted composition boundary. The factory and the returned transport may
 * read `credential.secret` only for this send and must not copy, retain, log
 * or re-export it. JavaScript cannot enforce non-retention; untrusted adapter
 * code must run behind the Host process boundary instead of this callback.
 */
export type ModelEgressTransportFactory = (
    credential: ResolvedCredential,
    destination: Readonly<EgressDestination>,
    decision: EgressDecision,
) => EgressTransport;

export interface ModelEgressOutcome {
    readonly decision: EgressDecision;
    readonly credentialId: string;
    readonly secretVersion: number;
    readonly status: number;
    readonly responseDigest?: Sha256;
}

function sameSet(left: readonly string[], right: readonly string[]): boolean {
    return canonicalize([...new Set(left)].sort()) === canonicalize([...new Set(right)].sort());
}

function bindingMatches(actual: CredentialRef, expected: CredentialRef): boolean {
    return actual.id === expected.id && actual.provider === expected.provider &&
        actual.principalIdentity === expected.principalIdentity &&
        actual.bindingRevision === expected.bindingRevision && actual.storeKind === expected.storeKind &&
        sameSet(actual.scope, expected.scope);
}

function credentialFailure(error: unknown): never {
    if (error instanceof CredentialError && error.code === "CredentialRevisionConflict") {
        throw new ContractError("CredentialRebindRequired", "the credential binding changed");
    }
    throw new ContractError("CredentialExpired", "the bound credential is unavailable");
}

export class ModelEgressAdapter {
    readonly #credentials: CredentialStore;
    readonly #engine: EgressPolicyEngine;
    readonly #transport: ModelEgressTransportFactory;

    constructor(credentials: CredentialStore, engine: EgressPolicyEngine, transport: ModelEgressTransportFactory) {
        this.#credentials = credentials;
        this.#engine = engine;
        this.#transport = transport;
    }

    /**
     * Evaluate egress first, then resolve and bind the credential, then let
     * EgressDispatch recheck the decision immediately before the transport.
     * Any denial leaves the transport untouched.
     */
    async send(request: ModelEgressRequest, payload: EgressTransportPayload): Promise<ModelEgressOutcome> {
        if (typeof request !== "object" || request === null) {
            throw new ContractError("InvalidInput", "model egress request must be an object");
        }
        const decision = this.#engine.evaluate({
            purpose: request.purpose,
            destination: request.destination,
            manifestDigest: request.manifestDigest,
            sourceScopes: request.sourceScopes,
        });
        if (typeof payload !== "object" || payload === null || payload.digest !== request.manifestDigest) {
            throw new ContractError("AttachmentInvalid", "payload digest differs from the egress manifest");
        }
        let usedCredential: ResolvedCredential | undefined;
        const transport: EgressTransport = {
            send: async (destination, checkedPayload) => {
                // EgressDispatch has now rechecked the decision and hashed the
                // bytes against the manifest. Resolve at that boundary so a
                // revocation between evaluate() and send() still denies, and
                // construct the transport only after those checks.
                usedCredential = this.#resolveBound(request.credential);
                try {
                    return await this.#transport(usedCredential, destination, decision).send(destination, checkedPayload);
                } catch {
                    throw new ContractError("EgressDenied", "egress transport failed");
                } finally {
                    usedCredential.secret.fill(0);
                }
            },
        };
        const result = await new EgressDispatch(this.#engine, transport).send(decision, payload);
        if (!usedCredential) throw new ContractError("EgressDenied", "egress transport did not run");
        return {
            decision,
            credentialId: usedCredential.ref.id,
            secretVersion: usedCredential.secretVersion,
            status: result.status,
            ...(result.responseDigest === undefined ? {} : { responseDigest: result.responseDigest }),
        };
    }

    #resolveBound(expected: CredentialRef): ResolvedCredential {
        let resolved: ResolvedCredential;
        try {
            resolved = this.#credentials.resolve(expected.id);
        } catch (error) {
            return credentialFailure(error);
        }
        if (!bindingMatches(resolved.ref, expected)) {
            resolved.secret.fill(0);
            throw new ContractError("CredentialRebindRequired", "the credential binding changed");
        }
        return resolved;
    }
}

export type { EgressTransportResult };
