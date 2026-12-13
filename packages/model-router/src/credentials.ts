import { createHash, randomUUID } from "node:crypto";
import { canonicalize } from "../../contracts/src/json.ts";
import type { ImmutableReference } from "../../contracts/src/operations.ts";

export type CredentialErrorCode =
    | "CredentialInvalid"
    | "CredentialNotFound"
    | "CredentialRevoked"
    | "CredentialRevisionConflict";

export class CredentialError extends Error {
    readonly code: CredentialErrorCode;

    constructor(code: CredentialErrorCode, message: string) {
        super(message);
        this.name = "CredentialError";
        this.code = code;
    }
}

export type CredentialStoreKind = "memory" | "host-protected";

/**
 * Fixed identity of one credential. The secret itself is never part of the
 * reference; bindingRevision changes only on account/scope rebind, not on a
 * same-identity secret rotation.
 */
export interface CredentialRef {
    readonly id: string;
    readonly provider: string;
    readonly principalIdentity: string;
    readonly bindingRevision: number;
    readonly scope: readonly string[];
    readonly storeKind: CredentialStoreKind;
}

export interface CredentialDescription {
    readonly ref: CredentialRef;
    /** Non-secret immutable reference suitable for model configuration drafts. */
    readonly reference: ImmutableReference;
    readonly secretVersion: number;
    readonly revoked: boolean;
    readonly updatedAt: string;
}

export interface ResolvedCredential {
    readonly ref: CredentialRef;
    readonly secretVersion: number;
    /** Caller-owned copy; zero it after use. */
    readonly secret: Buffer;
}

export interface CreateCredentialInput {
    provider: string;
    principalIdentity: string;
    scope: readonly string[];
    secret: string | Uint8Array;
}

export interface CredentialStore {
    create(input: CreateCredentialInput): CredentialDescription;
    rotate(id: string, expectedBindingRevision: number, secret: string | Uint8Array): CredentialDescription;
    revoke(id: string): CredentialDescription;
    describe(id: string): CredentialDescription;
    resolve(id: string): ResolvedCredential;
}

export interface MemoryCredentialStoreOptions {
    idFactory?: () => string;
    now?: () => Date;
}

interface CredentialRecord {
    ref: CredentialRef;
    secret: Buffer;
    secretVersion: number;
    revoked: boolean;
    updatedAt: string;
}

const UUID_PATTERN = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const NAME_PATTERN = /^[a-z0-9][a-z0-9._-]{0,63}$/u;
const MAX_IDENTITY_LENGTH = 256;
const MAX_SECRET_BYTES = 64 * 1024;

function referenceOf(ref: CredentialRef): ImmutableReference {
    return {
        id: ref.id,
        version: String(ref.bindingRevision),
        digest: createHash("sha256").update(canonicalize({
            id: ref.id,
            provider: ref.provider,
            principalIdentity: ref.principalIdentity,
            bindingRevision: ref.bindingRevision,
            scope: ref.scope,
            storeKind: ref.storeKind,
        })).digest("hex"),
    };
}

function invalid(message: string): never {
    throw new CredentialError("CredentialInvalid", message);
}

function requireName(value: string, label: string): string {
    if (!NAME_PATTERN.test(value)) invalid(`${label} must match ${NAME_PATTERN.source}`);
    return value;
}

function requireIdentity(value: string): string {
    if (value === "" || value.length > MAX_IDENTITY_LENGTH || value.includes("\0")) {
        invalid("principalIdentity must be a non-empty bounded string");
    }
    return value;
}

function requireScope(scope: readonly string[]): readonly string[] {
    if (scope.length === 0) invalid("scope must not be empty");
    const seen = new Set<string>();
    const copy: string[] = [];
    for (const value of scope) {
        if (!NAME_PATTERN.test(value)) invalid(`invalid scope entry: ${value}`);
        if (seen.has(value)) invalid(`duplicate scope entry: ${value}`);
        seen.add(value);
        copy.push(value);
    }
    return Object.freeze(copy);
}

function requireSecret(secret: string | Uint8Array): Buffer {
    const bytes = typeof secret === "string" ? Buffer.from(secret, "utf8") : Buffer.from(secret);
    if (bytes.byteLength === 0 || bytes.byteLength > MAX_SECRET_BYTES) {
        bytes.fill(0);
        invalid("secret must be between 1 and 65536 bytes");
    }
    return bytes;
}

/**
 * Ephemeral credential store for Host/runtime injection and tests. It never
 * persists secrets and never includes them in descriptions or error text.
 * Durable Host-protected storage is a separate S02 implementation.
 */
export class MemoryCredentialStore implements CredentialStore {
    readonly #records = new Map<string, CredentialRecord>();
    readonly #idFactory: () => string;
    readonly #now: () => Date;

    constructor(options: MemoryCredentialStoreOptions = {}) {
        this.#idFactory = options.idFactory ?? randomUUID;
        this.#now = options.now ?? (() => new Date());
    }

    create(input: CreateCredentialInput): CredentialDescription {
        const provider = requireName(input.provider, "provider");
        const principalIdentity = requireIdentity(input.principalIdentity);
        const scope = requireScope(input.scope);
        const secret = requireSecret(input.secret);
        const id = this.#idFactory();
        if (!UUID_PATTERN.test(id)) {
            secret.fill(0);
            invalid("idFactory returned a non-UUID");
        }
        if (this.#records.has(id)) {
            secret.fill(0);
            invalid("credential id already exists");
        }
        const ref = Object.freeze({
            id,
            provider,
            principalIdentity,
            bindingRevision: 1,
            scope,
            storeKind: "memory" as const,
        });
        const record: CredentialRecord = {
            ref,
            secret,
            secretVersion: 1,
            revoked: false,
            updatedAt: this.#now().toISOString(),
        };
        this.#records.set(id, record);
        return this.#describe(record);
    }

    rotate(id: string, expectedBindingRevision: number, secret: string | Uint8Array): CredentialDescription {
        const record = this.#require(id);
        if (record.revoked) throw new CredentialError("CredentialRevoked", `credential ${id} is revoked`);
        if (!Number.isSafeInteger(expectedBindingRevision) || expectedBindingRevision < 1) {
            invalid("expectedBindingRevision must be a positive integer");
        }
        if (record.ref.bindingRevision !== expectedBindingRevision) {
            throw new CredentialError(
                "CredentialRevisionConflict",
                `credential ${id} binding revision is ${record.ref.bindingRevision}, not ${expectedBindingRevision}`,
            );
        }
        const nextSecret = requireSecret(secret);
        record.secret.fill(0);
        record.secret = nextSecret;
        record.secretVersion += 1;
        record.updatedAt = this.#now().toISOString();
        return this.#describe(record);
    }

    revoke(id: string): CredentialDescription {
        const record = this.#require(id);
        if (!record.revoked) {
            record.revoked = true;
            record.secret.fill(0);
            record.updatedAt = this.#now().toISOString();
        }
        return this.#describe(record);
    }

    describe(id: string): CredentialDescription {
        return this.#describe(this.#require(id));
    }

    resolve(id: string): ResolvedCredential {
        const record = this.#require(id);
        if (record.revoked) throw new CredentialError("CredentialRevoked", `credential ${id} is revoked`);
        return {
            ref: record.ref,
            secretVersion: record.secretVersion,
            secret: Buffer.from(record.secret),
        };
    }

    #require(id: string): CredentialRecord {
        if (!UUID_PATTERN.test(id)) invalid("credential id must be a UUID");
        const record = this.#records.get(id);
        if (!record) throw new CredentialError("CredentialNotFound", `credential ${id} not found`);
        return record;
    }

    #describe(record: CredentialRecord): CredentialDescription {
        return {
            ref: record.ref,
            reference: referenceOf(record.ref),
            secretVersion: record.secretVersion,
            revoked: record.revoked,
            updatedAt: record.updatedAt,
        };
    }
}
