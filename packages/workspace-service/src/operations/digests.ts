import { createHash } from "node:crypto";
import { canonicalize, ContractError, MAX_FRAME_BYTES } from "../../../contracts/src/index.ts";
import type { FrozenOperationRequest, OperationRequest } from "./types.ts";

const uuid = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const sha256 = /^[0-9a-f]{64}$/u;
const secretFields = new Set([
    "authorization", "password", "passwd", "secret", "secretbody", "secretvalue", "secretversion",
    "token", "accesstoken", "refreshtoken", "idtoken", "apikey", "clientsecret", "privatekey",
    "credentialbody", "credentialvalue", "credentialsecret",
]);

function invalid(): never {
    throw new ContractError("InvalidInput");
}

function fields(value: unknown, required: string[], optional: string[] = []): Record<string, unknown> {
    if (value === null || typeof value !== "object" || Array.isArray(value)) return invalid();
    const object = value as Record<string, unknown>;
    if (!required.every(key => Object.hasOwn(object, key)) ||
        Object.keys(object).some(key => !required.includes(key) && !optional.includes(key))) return invalid();
    return object;
}

function label(value: unknown): value is string {
    return typeof value === "string" && value.trim().length > 0;
}

function safeRevision(value: unknown): value is number {
    return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function labels(value: unknown): value is string[] {
    return Array.isArray(value) && value.every(label);
}

/** Callers supply structured JSON data or references. Reject common secret-bearing fields. */
export function assertNoSecretFields(value: unknown): void {
    if (value === null || typeof value !== "object") return;
    for (const [key, entry] of Object.entries(value)) {
        if (secretFields.has(key.toLowerCase().replace(/[^a-z0-9]/gu, ""))) invalid();
        assertNoSecretFields(entry);
    }
}

function isDigest(value: unknown): value is string {
    return typeof value === "string" && value.length === 64 && sha256.test(value);
}

export function isOperationId(value: unknown): value is string {
    return typeof value === "string" && value.length === 36 && uuid.test(value);
}

function validateRequest(value: unknown): asserts value is OperationRequest & Partial<FrozenOperationRequest> {
    const request = fields(value, ["operationId", "intent", "authorizationBinding"], ["intentDigest", "requestDigest"]);
    if (!isOperationId(request.operationId)) invalid();
    if (("intentDigest" in request || "requestDigest" in request) &&
        (!isDigest(request.intentDigest) || !isDigest(request.requestDigest))) invalid();

    const intent = fields(request.intent,
        ["name", "parameters", "resourceKeys", "definitionDigest", "configurationDigest", "preconditions"],
        ["contentDigest", "credential"]);
    if (!label(intent.name) || !labels(intent.resourceKeys) ||
        !isDigest(intent.definitionDigest) || !isDigest(intent.configurationDigest) ||
        ("contentDigest" in intent && !isDigest(intent.contentDigest))) invalid();
    if (intent.preconditions === null || typeof intent.preconditions !== "object" ||
        Array.isArray(intent.preconditions) ||
        !Object.entries(intent.preconditions).every(([key, revision]) => label(key) && safeRevision(revision))) invalid();
    assertNoSecretFields(intent.parameters);

    if ("credential" in intent) {
        const credential = fields(intent.credential, ["id", "provider", "principalIdentity", "bindingRevision", "scope", "storeKind"]);
        if (!label(credential.id) || !label(credential.provider) || !label(credential.principalIdentity) ||
            !safeRevision(credential.bindingRevision) || !labels(credential.scope) || !label(credential.storeKind)) invalid();
    }

    const binding = fields(request.authorizationBinding, ["kind"], ["approvalId", "scopeId", "grantVersion", "approvedEpoch"]);
    switch (binding.kind) {
        case "approval":
            fields(binding, ["kind", "approvalId"]);
            if (!isOperationId(binding.approvalId)) invalid();
            break;
        case "scope-grant":
            fields(binding, ["kind", "scopeId", "grantVersion", "approvedEpoch"]);
            if (!label(binding.scopeId) || !safeRevision(binding.grantVersion) || !safeRevision(binding.approvedEpoch)) invalid();
            break;
        default:
            invalid();
    }
}

function digest(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

/** Freeze plain JSON without retaining references to the caller's in-memory objects. */
export function freezeJson<T>(value: T): T {
    if (value !== null && typeof value === "object") {
        for (const item of Object.values(value)) freezeJson(item);
        Object.freeze(value);
    }
    return value;
}

/** Ingress transports and live credentials are carried separately from this request. */
export function projectOperationRequest(input: unknown): { request: FrozenOperationRequest; verifyDigests: () => void } {
    const encoded = canonicalize(input);
    if (Buffer.byteLength(encoded) > MAX_FRAME_BYTES) return invalid();
    const request: unknown = JSON.parse(encoded);
    validateRequest(request);

    const { operationId, intent, authorizationBinding } = request;
    intent.resourceKeys = [...new Set(intent.resourceKeys)].sort();
    if (intent.credential) intent.credential.scope = [...new Set(intent.credential.scope)].sort();

    const intentDigest = digest(intent);
    const requestDigest = digest({ intentDigest, authorizationBinding });
    return {
        request: freezeJson({ operationId, intent, authorizationBinding, intentDigest, requestDigest }),
        verifyDigests() {
            if (request.intentDigest !== undefined &&
                (request.intentDigest !== intentDigest || request.requestDigest !== requestDigest)) invalid();
        },
    };
}

export function freezeOperationRequest(input: unknown): FrozenOperationRequest {
    const projected = projectOperationRequest(input);
    projected.verifyDigests();
    return projected.request;
}

export { freezeOperationRequest as freezeRequest };
