// F08 外发范围判定与派发闸门：只有放行决策可被持久化，拒绝一律抛稳定契约错误。
import { createHash, randomUUID } from "node:crypto";
import { request as httpRequest } from "node:http";
import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { EgressPolicy, Sha256, Uuid } from "../../../contracts/src/index.ts";
import { freezeJson } from "../operations/digests.ts";

export type EgressPurpose = EgressPolicy["destinations"][number]["purposes"][number];

// 与契约用途枚举保持同步；契约新增用途而此处未跟上时按默认拒绝处理（fail closed）。
const purposes = [
    "chat", "embedding", "ocr", "rerank", "evaluation", "research", "model-auth", "model-catalog", "model-health",
] as const satisfies ReadonlyArray<EgressPurpose>;
const purposeSet: ReadonlySet<string> = new Set(purposes);

const uuidPattern = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const sha256Pattern = /^[0-9a-f]{64}$/u;
const maxIdentityLength = 512;

export interface EgressDestination {
    providerId: string;
    endpointIdentity: string;
}

export interface EgressRequest {
    purpose: EgressPurpose;
    destination: EgressDestination;
    manifestDigest: Sha256;
    sourceScopes: readonly string[];
    decisionId?: Uuid;
}

/** 冻结的放行决策：绑定策略版本、epoch、目的地、用途与内容清单，可安全持久化。 */
export interface EgressDecision {
    readonly schemaVersion: 1;
    readonly decisionId: Uuid;
    readonly policyId: Uuid;
    readonly policyRevision: number;
    readonly permissionEpoch: number;
    readonly purpose: EgressPurpose;
    readonly destination: Readonly<EgressDestination>;
    readonly manifestDigest: Sha256;
    readonly sourceScopes: ReadonlyArray<string>;
    readonly decision: "allowed";
    /** 引擎本地单调序号；接入事件流后由调用方绑定真实 stream sequence。 */
    readonly decidedAtSequence: number;
}

export interface EgressRecheck {
    manifestDigest?: Sha256;
    destination?: EgressDestination;
    sourceScopes?: readonly string[];
}

export interface EgressPolicyRefresh {
    /** 省略即保留既有集合；显式传入才替换。 */
    verifiedLocalEndpoints?: Iterable<string>;
    routeCandidates?: Iterable<EgressDestination>;
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function denied(message: string): never {
    throw new ContractError("EgressDenied", message);
}

function permissionDenied(message: string): never {
    throw new ContractError("PermissionDenied", message);
}

function identity(value: unknown, subject: string): string {
    if (typeof value !== "string" || value.length === 0 || value.length > maxIdentityLength) return invalid(subject);
    return value;
}

function destinationOf(value: unknown): EgressDestination {
    if (value === null || typeof value !== "object") return invalid("destination");
    const { providerId, endpointIdentity } = value as Record<string, unknown>;
    return {
        providerId: identity(providerId, "destination.providerId"),
        endpointIdentity: identity(endpointIdentity, "destination.endpointIdentity"),
    };
}

function digestOf(value: unknown, subject: string): Sha256 {
    if (typeof value !== "string" || !sha256Pattern.test(value)) return invalid(subject);
    return value;
}

function scopesOf(value: unknown): string[] {
    if (!Array.isArray(value)) return invalid("sourceScopes");
    const scopes = new Set<string>();
    for (const scope of value as unknown[]) {
        if (typeof scope !== "string" || scope.length === 0 || scope.length > maxIdentityLength) return invalid("sourceScopes");
        scopes.add(scope);
    }
    return [...scopes].sort();
}

function sameScopes(left: readonly string[], right: readonly string[]): boolean {
    const a = [...new Set(left)].sort();
    const b = [...new Set(right)].sort();
    return a.length === b.length && a.every((scope, index) => scope === b[index]);
}

function sha256Of(bytes: Uint8Array): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function snapshotPolicy(policy: EgressPolicy): EgressPolicy {
    // 经契约注册表校验形状与语义（mode/用途枚举、revision/epoch 下界），快照冻结防止原地改动。
    return freezeJson(structuredClone(validateContract("EgressPolicy", policy)));
}

function verifiedSet(endpoints: Iterable<string>): ReadonlySet<string> {
    const set = new Set<string>();
    for (const endpoint of endpoints) set.add(identity(endpoint, "verifiedLocalEndpoints"));
    return set;
}

function routeKey(destination: EgressDestination): string {
    return destination.providerId + "\u0000" + destination.endpointIdentity;
}

function routeSet(candidates: Iterable<EgressDestination> | undefined): ReadonlySet<string> | undefined {
    if (candidates === undefined) return undefined;
    const set = new Set<string>();
    for (const candidate of candidates) set.add(routeKey(destinationOf(candidate)));
    return set;
}

function validDecision(value: EgressDecision): boolean {
    if (value === null || typeof value !== "object") return false;
    if (value.schemaVersion !== 1 || value.decision !== "allowed") return false;
    if (typeof value.decisionId !== "string" || !uuidPattern.test(value.decisionId)) return false;
    if (typeof value.policyId !== "string" || !uuidPattern.test(value.policyId)) return false;
    if (!Number.isSafeInteger(value.policyRevision) || value.policyRevision < 0 ||
        !Number.isSafeInteger(value.permissionEpoch) || value.permissionEpoch < 0) return false;
    if (typeof value.purpose !== "string" || !purposeSet.has(value.purpose)) return false;
    if (typeof value.manifestDigest !== "string" || !sha256Pattern.test(value.manifestDigest)) return false;
    if (!Array.isArray(value.sourceScopes) ||
        !value.sourceScopes.every(scope => typeof scope === "string" && scope.length > 0 && scope.length <= maxIdentityLength)) return false;
    const destination = value.destination as EgressDestination | null;
    if (destination === null || typeof destination !== "object" ||
        typeof destination.providerId !== "string" || destination.providerId.length === 0 || destination.providerId.length > maxIdentityLength ||
        typeof destination.endpointIdentity !== "string" || destination.endpointIdentity.length === 0 ||
        destination.endpointIdentity.length > maxIdentityLength) return false;
    return Number.isSafeInteger(value.decidedAtSequence) && value.decidedAtSequence >= 1;
}

/** 外发策略引擎：按 purpose/目的地/来源范围判定，dispatch 前再次核对版本、epoch 与路由候选。 */
export class EgressPolicyEngine {
    readonly #state: {
        policy: EgressPolicy;
        verifiedLocalEndpoints: ReadonlySet<string>;
        routeCandidates: ReadonlySet<string> | undefined;
        sequence: number;
    };

    constructor(policy: EgressPolicy, verifiedLocalEndpoints: Iterable<string> = [], currentRouteCandidates?: Iterable<EgressDestination>) {
        this.#state = {
            policy: snapshotPolicy(policy),
            verifiedLocalEndpoints: verifiedSet(verifiedLocalEndpoints),
            routeCandidates: routeSet(currentRouteCandidates),
            sequence: 0,
        };
    }

    /** 每次判定只返回放行决策；拒绝抛 EgressDenied / PermissionDenied，不产生可持久化结果。 */
    evaluate(request: EgressRequest): EgressDecision {
        if (request === null || typeof request !== "object") return invalid("request");
        const state = this.#state;
        const destination = destinationOf(request.destination);
        const manifestDigest = digestOf(request.manifestDigest, "manifestDigest");
        const sourceScopes = scopesOf(request.sourceScopes);
        const decisionId = request.decisionId === undefined ? randomUUID() : request.decisionId;
        if (typeof decisionId !== "string" || !uuidPattern.test(decisionId)) return invalid("decisionId");

        const purpose = request.purpose;
        if (typeof purpose !== "string" || !purposeSet.has(purpose)) return denied("purpose is not a known egress purpose");

        if (state.policy.mode === "local-only") {
            // local-only 只认已验证的本地推理端点；名称或供应商模式不构成授权。
            if (!state.verifiedLocalEndpoints.has(destination.endpointIdentity)) {
                return denied("local-only policy admits only verified local inference endpoints");
            }
        } else {
            const entry = state.policy.destinations.find(item =>
                item.providerId === destination.providerId && item.endpointIdentity === destination.endpointIdentity);
            if (!entry) return denied("destination is not listed by the policy");
            if (!entry.purposes.includes(purpose)) return denied("purpose is not granted for the destination");
        }
        for (const scope of sourceScopes) {
            if (!state.policy.allowedSourceScopes.includes(scope)) return permissionDenied("source scope is not allowed");
        }
        // 候选路由池内每个目的地都必须在范围内；池存在但目的地不在池中即拒绝。
        if (state.routeCandidates !== undefined && !state.routeCandidates.has(routeKey(destination))) {
            return denied("destination is outside the current route candidates");
        }

        const decision: EgressDecision = {
            schemaVersion: 1,
            decisionId,
            policyId: state.policy.id,
            policyRevision: state.policy.revision,
            permissionEpoch: state.policy.permissionEpoch,
            purpose,
            destination,
            manifestDigest,
            sourceScopes,
            decision: "allowed",
            decidedAtSequence: ++state.sequence,
        };
        return freezeJson(decision);
    }

    /**
     * 替换当前策略，版本与 epoch 只允许前进；回退按 PreviewStale 拒绝（稳定码表中"预览过期"），
     * 防止旧版本策略让已冻结决策重新生效。同版本替换只用于路由池或本地验证集合刷新，
     * 策略内容变化由调用方负责递增 revision/epoch。
     */
    invalidate(policy: EgressPolicy, refresh: EgressPolicyRefresh = {}): void {
        const next = snapshotPolicy(policy);
        const state = this.#state;
        if (next.revision < state.policy.revision || next.permissionEpoch < state.policy.permissionEpoch) {
            throw new ContractError("PreviewStale", "policy revision or permission epoch moved backwards");
        }
        if (refresh.verifiedLocalEndpoints !== undefined) {
            state.verifiedLocalEndpoints = verifiedSet(refresh.verifiedLocalEndpoints);
        }
        if (refresh.routeCandidates !== undefined) {
            state.routeCandidates = routeSet(refresh.routeCandidates);
        }
        state.policy = next;
    }

    /** dispatch 前复核：版本/epoch/目的地/路由与当前一致，调用方输入必须与决策逐项吻合。 */
    requireCurrent(decision: EgressDecision, recheck: EgressRecheck = {}): EgressDecision {
        const state = this.#state;
        const policy = state.policy;
        if (!validDecision(decision)) return denied("decision is not a valid allowed egress decision");
        if (decision.policyId !== policy.id) return denied("decision belongs to another policy");
        // 先核对来源范围：撤权（即使同时推进 epoch）必须报 PermissionDenied，不能被版本过期掩盖。
        for (const scope of decision.sourceScopes) {
            if (!policy.allowedSourceScopes.includes(scope)) return permissionDenied("source scope was revoked");
        }
        if (decision.policyRevision !== policy.revision || decision.permissionEpoch !== policy.permissionEpoch) {
            return denied("decision revision or permission epoch is stale");
        }
        if (policy.mode === "local-only") {
            if (!state.verifiedLocalEndpoints.has(decision.destination.endpointIdentity)) {
                return denied("local endpoint is no longer verified");
            }
        } else {
            const entry = policy.destinations.find(item =>
                item.providerId === decision.destination.providerId && item.endpointIdentity === decision.destination.endpointIdentity);
            if (!entry) return denied("destination is no longer listed by the policy");
            if (!entry.purposes.includes(decision.purpose)) return denied("purpose is no longer granted for the destination");
        }
        if (state.routeCandidates !== undefined && !state.routeCandidates.has(routeKey(decision.destination))) {
            return denied("destination is outside the current route candidates");
        }
        if (recheck.manifestDigest !== undefined && recheck.manifestDigest !== decision.manifestDigest) {
            return denied("manifest digest differs from the decision");
        }
        if (recheck.destination !== undefined) {
            const target = destinationOf(recheck.destination);
            if (target.providerId !== decision.destination.providerId ||
                target.endpointIdentity !== decision.destination.endpointIdentity) {
                return denied("destination differs from the decision");
            }
        }
        if (recheck.sourceScopes !== undefined && !sameScopes(recheck.sourceScopes, decision.sourceScopes)) {
            return permissionDenied("source scopes differ from the decision");
        }
        return decision;
    }
}

export interface EgressTransportPayload {
    bytes: Buffer;
    digest: Sha256;
}

export interface EgressTransportResult {
    status: number;
    responseDigest?: Sha256;
}

export interface EgressTransport {
    send(destination: Readonly<EgressDestination>, payload: EgressTransportPayload): Promise<EgressTransportResult>;
}

/** 派发闸门：任何字节离开前复核决策、拒绝零字节并重算摘要，替换过的附件不会打到上游。 */
export class EgressDispatch {
    readonly #engine: EgressPolicyEngine;
    readonly #transport: EgressTransport;

    constructor(engine: EgressPolicyEngine, transport: EgressTransport) {
        this.#engine = engine;
        this.#transport = transport;
    }

    async send(decision: EgressDecision, payload: EgressTransportPayload): Promise<EgressTransportResult> {
        this.#engine.requireCurrent(decision);
        const bytes: unknown = payload?.bytes;
        if (!Buffer.isBuffer(bytes) || bytes.byteLength === 0) {
            throw new ContractError("AttachmentInvalid", "egress payload is empty");
        }
        const digest = sha256Of(bytes);
        if (digest !== payload.digest) {
            throw new ContractError("AttachmentInvalid", "egress payload digest does not match its bytes");
        }
        const result = await this.#transport.send(decision.destination, { bytes, digest });
        return result.responseDigest === undefined
            ? { status: result.status }
            : { status: result.status, responseDigest: result.responseDigest };
    }
}

export interface HttpEndpointAddress {
    host: string;
    port: number;
    path?: string;
}

export interface NodeHttpTransportOptions {
    timeoutMs?: number;
    headers?: Readonly<Record<string, string>>;
}

/** 示例适配器：把已判定目的地解析成明文 http 地址并 POST 冻结字节，返回状态码与响应摘要。 */
export function nodeHttpTransport(
    endpointResolution: (destination: Readonly<EgressDestination>) => URL | HttpEndpointAddress,
    options: NodeHttpTransportOptions = {},
): EgressTransport {
    const timeoutMs = options.timeoutMs ?? 10_000;
    return {
        send(destination, payload) {
            const address = httpAddress(endpointResolution(destination));
            return new Promise<EgressTransportResult>((resolve, reject) => {
                const request = httpRequest({
                    host: address.host,
                    port: address.port,
                    path: address.path,
                    method: "POST",
                    headers: {
                        ...options.headers,
                        "content-type": "application/octet-stream",
                        "content-length": String(payload.bytes.byteLength),
                    },
                }, response => {
                    const chunks: Buffer[] = [];
                    response.on("data", (chunk: Buffer) => chunks.push(chunk));
                    response.on("end", () => {
                        resolve({ status: response.statusCode ?? 0, responseDigest: sha256Of(Buffer.concat(chunks)) });
                    });
                    response.on("error", reject);
                });
                request.setTimeout(timeoutMs, () => request.destroy(new Error("egress transport timeout")));
                request.on("error", reject);
                request.end(payload.bytes);
            });
        },
    };
}

function httpAddress(target: URL | HttpEndpointAddress): Required<HttpEndpointAddress> {
    if (target instanceof URL) {
        // 仅演示明文 http 环回；生产 TLS 与凭据仍走 Host 凭据服务。
        if (target.protocol !== "http:") return invalid("nodeHttpTransport requires an http endpoint");
        return { host: target.hostname, port: Number(target.port || 80), path: target.pathname + target.search };
    }
    if (target === null || typeof target !== "object" ||
        typeof target.host !== "string" || target.host.length === 0 ||
        !Number.isSafeInteger(target.port) || target.port <= 0 || target.port > 65535) {
        return invalid("invalid endpoint address");
    }
    return { host: target.host, port: target.port, path: target.path ?? "/" };
}
