// Real model transport for the F08 egress gate: POSTs the exact payload
// bytes to an OpenAI-compatible Responses endpoint (`{baseUrl}/responses`).
// The factory is constructed at the composition boundary with the endpoint
// base URL; each send uses the resolved credential secret only for that
// request's Authorization header and retains nothing after it settles.
// Network failures throw and are mapped by ModelEgressAdapter to
// EgressDenied; HTTP error statuses are returned as the outcome status.

import { createHash } from "node:crypto";
import type { Sha256 } from "../../contracts/src/operations.ts";
import type {
    EgressDestination,
    EgressTransportPayload,
    EgressTransportResult,
} from "../../workspace-service/src/policies/egress.ts";
import type { ResolvedCredential } from "./credentials.ts";
import type { ModelEgressTransportFactory } from "./egress-adapter.ts";
import type { FetchLike } from "./provider.ts";

export interface OpenAiResponsesTransportOptions {
    /** API base, e.g. https://api.example.com/v1. Trailing slashes are trimmed. */
    readonly baseUrl: string;
    /** Full egress destination identity this endpoint is bound to. Both must
     *  match the policy-approved destination exactly, so a payload approved
     *  for one endpoint can never be sent to a different configured URL. */
    readonly providerId: string;
    readonly endpointIdentity: string;
    readonly fetchImpl?: FetchLike;
    readonly timeoutMs?: number;
}

export function createOpenAiResponsesTransport(
    options: OpenAiResponsesTransportOptions,
): ModelEgressTransportFactory {
    if (typeof options !== "object" || options === null) {
        throw new TypeError("transport options are required");
    }
    const baseUrl = String(options.baseUrl ?? "").replace(/\/+$/u, "");
    if (!/^https?:\/\/[^/]+/u.test(baseUrl)) {
        throw new TypeError("transport baseUrl must be an http(s) URL with a host");
    }
    const fetchImpl = options.fetchImpl ?? fetch;
    const timeoutMs = options.timeoutMs ?? 120_000;
    return (credential: ResolvedCredential) => ({
        async send(
            destination: Readonly<EgressDestination>,
            payload: EgressTransportPayload,
        ): Promise<EgressTransportResult> {
            // Bind before touching the secret: the configured URL may only
            // receive payloads approved for this exact destination identity.
            if (destination.providerId !== options.providerId
                || destination.endpointIdentity !== options.endpointIdentity) {
                throw new Error("egress destination does not match transport endpoint");
            }
            const secret = Buffer.from(credential.secret);
            try {
                const response = await fetchImpl(`${baseUrl}/responses`, {
                    method: "POST",
                    headers: {
                        authorization: `Bearer ${secret.toString("utf8")}`,
                        "content-type": "application/json",
                    },
                    body: new Uint8Array(payload.bytes),
                    signal: AbortSignal.timeout(timeoutMs),
                });
                const responseBytes = Buffer.from(await response.arrayBuffer());
                return {
                    status: response.status,
                    responseDigest: createHash("sha256").update(responseBytes).digest("hex") as Sha256,
                };
            } finally {
                secret.fill(0);
            }
        },
    });
}
