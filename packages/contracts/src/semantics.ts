import { createHash } from "node:crypto";
import { ContractError } from "./json.ts";
import type { ContractTypes } from "./contract-types.ts";
import type { EventCursor, OperationReceipt } from "./operations.ts";
import type { SessionEvent, SessionSnapshot } from "./session-types.ts";
import type { HardwareBoardIdentity, HardwareCatalogEntry, HardwareCatalogSnapshot, HardwareTargetIdentity } from "./hardware.ts";

export function equalCursor(left: EventCursor, right: EventCursor): boolean {
    return left.streamId === right.streamId && left.streamEpoch === right.streamEpoch && left.sequence === right.sequence;
}

export function terminalState(state: OperationReceipt["state"]): boolean {
    return state === "succeeded" || state === "failed" || state === "cancelled";
}

function requireContract(condition: unknown): asserts condition {
    if (!condition) throw new ContractError("InvalidContract");
}

function unique<T>(items: T[], key: (item: T) => unknown): boolean {
    return new Set(items.map(key)).size === items.length;
}

function factPaths(value: unknown, prefix = "", sourceFields = new Set<string>()): string[] {
    if (value === null || typeof value !== "object") return prefix ? [prefix] : [];
    if (Array.isArray(value)) {
        if (value.length === 0) return [];
        if (value.every(item => typeof item === "string" || typeof item === "number")) return [prefix];
        return value.flatMap((item, index) => factPaths(item, `${prefix}[${index}]`, sourceFields));
    }
    const result: string[] = [];
    for (const [key, child] of Object.entries(value)) {
        if (child === undefined || ["sourceRef", "sourceRefs", "unknownFields"].includes(key) ||
            ((key.endsWith("Ref") || key.endsWith("Refs")) && !sourceFields.has(key))) continue;
        const path = prefix ? `${prefix}.${key}` : key;
        result.push(...factPaths(child, path, sourceFields));
    }
    return result;
}

function sourcedFacts(facts: unknown, fieldSources: Array<{ fieldPath: string; sourceRef: { id: string } }>, sourceRefs: Array<{ id: string }>, sourceFields = new Set<string>()): void {
    const paths = new Set(factPaths(facts, "", sourceFields));
    requireContract(unique(fieldSources, field => `${field.fieldPath}:${field.sourceRef.id}`));
    requireContract(fieldSources.every(field => paths.has(field.fieldPath) && sourceRefs.some(source => source.id === field.sourceRef.id)));
    requireContract([...paths].every(path => fieldSources.some(field => field.fieldPath === path)));
}

function hardwareSnapshot(snapshot: HardwareCatalogSnapshot): void {
    const localSources = snapshot.sources.filter(source => source.scope.kind === "root-local");
    requireContract((snapshot.origin !== "user-local" && localSources.length === 0) || snapshot.localOwner !== undefined);
    requireContract(snapshot.origin !== "user-local" || localSources.length > 0);
    requireContract(snapshot.origin !== "mixed" || localSources.length === 0 || snapshot.localOwner !== undefined);
    requireContract(localSources.length === 0 || snapshot.origin === "user-local" || snapshot.origin === "mixed");
    if (snapshot.localOwner) {
        requireContract(localSources.length > 0 && localSources.every(source => source.scope.kind === "root-local" &&
            source.scope.rootId === snapshot.localOwner!.rootId && source.scope.principalIdentity === snapshot.localOwner!.principalIdentity));
    }
    requireContract(snapshot.sources.every(source => source.location.kind !== "content" || source.scope.kind === "root-local"));
    requireContract(unique(snapshot.sources, source => source.id));
    requireContract(unique(snapshot.coverage.sourceCoverage, row => row.sourceId));
    requireContract(snapshot.coverage.sourceCoverage.every(row => snapshot.sources.some(source => source.sourceId === row.sourceId)));
}

function identityState(state: HardwareTargetIdentity["identityState"], entry: unknown, candidates: unknown[], sources: unknown[]): void {
    switch (state) {
        case "exact":
            requireContract(entry !== undefined && candidates.length === 0);
            break;
        case "ambiguous":
            requireContract(entry === undefined && candidates.length >= 2);
            break;
        case "unresolved":
            requireContract(entry === undefined && candidates.length === 0 && sources.length > 0);
            break;
        case "custom-unverified":
            requireContract(entry !== undefined && candidates.length === 0 && sources.length > 0);
            break;
    }
}

function hardwareTarget(identity: HardwareTargetIdentity): void {
    identityState(identity.identityState, identity.catalogEntryRef, identity.candidateEntryRefs, identity.sourceRefs);
    const payloads = [identity.mcu, identity.fpga, identity.plc].filter(payload => payload !== undefined).length;
    switch (identity.domain) {
        case "mcu": requireContract(identity.mcu !== undefined && identity.fpga === undefined && identity.plc === undefined); break;
        case "fpga": requireContract(identity.fpga?.programmableLogicKind === "fpga" && identity.mcu === undefined && identity.plc === undefined); break;
        case "cpld": requireContract(identity.fpga?.programmableLogicKind === "cpld" && identity.mcu === undefined && identity.plc === undefined); break;
        case "plc": requireContract(identity.plc !== undefined && identity.mcu === undefined && identity.fpga === undefined); break;
        case "custom": requireContract(payloads === 0); break;
    }
    if (identity.identityState === "custom-unverified") {
        requireContract(identity.normalizedManufacturer === undefined && identity.normalizedFamily === undefined &&
            identity.canonicalModel === undefined && identity.canonicalPartNumber === undefined && identity.canonicalOrderCode === undefined);
    }
    requireContract(unique(identity.candidateEntryRefs, ref => ref.id));
    requireContract(unique(identity.sourceRefs, ref => ref.id));
    requireContract(unique(identity.aliases, alias => alias.value));
    requireContract(identity.fieldSources.every(field => identity.sourceRefs.some(source => source.id === field.sourceRef.id)));
    requireContract(identity.identityState !== "exact" || Boolean(identity.rawModelOrOrderCode?.trim()));
    const factual = {
        rawManufacturer: identity.rawManufacturer,
        rawModelOrOrderCode: identity.rawModelOrOrderCode,
        normalizedManufacturer: identity.normalizedManufacturer,
        normalizedFamily: identity.normalizedFamily,
        canonicalModel: identity.canonicalModel,
        canonicalPartNumber: identity.canonicalPartNumber,
        canonicalOrderCode: identity.canonicalOrderCode,
        silicon: identity.silicon,
        mcu: identity.mcu,
        fpga: identity.fpga,
        plc: identity.plc,
    };
    if (identity.aliases.length) {
        requireContract(identity.aliases.every(alias => identity.sourceRefs.some(source => source.id === alias.sourceRef.id) &&
            identity.fieldSources.some(field => field.fieldPath === "aliases" && field.sourceRef.id === alias.sourceRef.id)));
    }
    sourcedFacts(factual, identity.fieldSources.filter(field => field.fieldPath !== "aliases"), identity.sourceRefs);
}

function hardwareBoard(identity: HardwareBoardIdentity): void {
    identityState(identity.identityState, identity.catalogEntryRef, identity.candidateEntryRefs, identity.sourceRefs);
    requireContract(unique(identity.candidateEntryRefs, ref => ref.id));
    requireContract(unique(identity.componentTargetIdentityRefs, ref => ref.id));
    requireContract(identity.componentTargetIdentityRefs.every(ref => ref.id !== identity.id));
    requireContract(unique(identity.sourceRefs, ref => ref.id));
    requireContract(identity.fieldSources.every(field => identity.sourceRefs.some(source => source.id === field.sourceRef.id)));
    requireContract(identity.identityState !== "exact" || identity.rawLabels.length > 0);
    const factual = {
        manufacturer: identity.manufacturer,
        modelOrOrderCode: identity.modelOrOrderCode,
        revisionLabel: identity.revisionLabel,
        bomRef: identity.bomRef,
        schematicRef: identity.schematicRef,
        rawLabels: identity.rawLabels,
    };
    sourcedFacts(factual, identity.fieldSources, identity.sourceRefs, new Set(["bomRef", "schematicRef"]));
}

function catalogEntry(entry: HardwareCatalogEntry): void {
    const fields = entry.fields;
    const payloads = [fields.mcu, fields.fpga, fields.plc, fields.board].filter(payload => payload !== undefined).length;
    switch (entry.domain) {
        case "mcu": requireContract(fields.mcu !== undefined && fields.fpga === undefined && fields.plc === undefined && fields.board === undefined); break;
        case "fpga": requireContract(fields.fpga?.programmableLogicKind === "fpga" && fields.mcu === undefined && fields.plc === undefined && fields.board === undefined); break;
        case "cpld": requireContract(fields.fpga?.programmableLogicKind === "cpld" && fields.mcu === undefined && fields.plc === undefined && fields.board === undefined); break;
        case "plc": requireContract(fields.plc !== undefined && fields.mcu === undefined && fields.fpga === undefined && fields.board === undefined); break;
        case "board": requireContract(fields.board !== undefined && fields.mcu === undefined && fields.fpga === undefined && fields.plc === undefined); break;
        case "custom": requireContract(payloads === 0); break;
    }
    requireContract(entry.sourceRefs.length > 0 && unique(entry.sourceRefs, ref => ref.id));
    requireContract(entry.fieldSources.every(field => entry.sourceRefs.some(source => source.id === field.sourceRef.id)));
    requireContract(unique(entry.aliases, alias => alias.value));
    requireContract(entry.aliases.every(alias => entry.sourceRefs.some(source => source.id === alias.sourceRef.id) &&
        entry.fieldSources.some(field => field.fieldPath === "aliases" && field.sourceRef.id === alias.sourceRef.id)));
    const factual = {
        rawManufacturer: entry.rawManufacturer,
        rawModelOrOrderCode: entry.rawModelOrOrderCode,
        normalizedManufacturer: entry.normalizedManufacturer,
        canonicalModel: entry.canonicalModel,
        canonicalPartNumber: entry.canonicalPartNumber,
        canonicalOrderCode: entry.canonicalOrderCode,
        fields,
        lifecycle: undefined,
    };
    const fieldSources = entry.fieldSources.filter(field => field.fieldPath !== "aliases" && field.fieldPath !== "lifecycle");
    sourcedFacts(factual, fieldSources, entry.sourceRefs);
    if (entry.lifecycle !== "unknown") requireContract(entry.lifecycleSourceRef !== undefined && entry.sourceRefs.some(source => source.id === entry.lifecycleSourceRef!.id) &&
        entry.fieldSources.some(field => field.fieldPath === "lifecycle" && field.sourceRef.id === entry.lifecycleSourceRef!.id));
}

function sessionEvent(event: SessionEvent): void {
    const payload = event.payload;
    if ("receipt" in payload) requireContract("operationId" in event && payload.receipt.operationId === event.operationId);
    switch (event.kind) {
        case "accepted":
            requireContract(event.payload.receipt.state === "accepted");
            if (event.payload.submission) {
                requireContract(event.payload.submission.operationId === event.operationId &&
                    event.payload.submission.sessionId === event.sessionId);
            }
            break;
        case "settled":
            requireContract(terminalState(event.payload.receipt.state));
            break;
        case "error":
            if (event.payload.receipt.error) {
                requireContract(event.payload.code === event.payload.receipt.error.code &&
                    event.payload.diagnosticId === event.payload.receipt.error.diagnosticId);
            }
            break;
        case "approval":
            requireContract(event.payload.approval.operationId === event.operationId);
            break;
        case "metadata":
            requireContract(event.payload.title !== undefined || event.payload.projectId !== undefined ||
                event.payload.targetId !== undefined || event.payload.archived !== undefined);
            break;
        case "text":
        case "tool-candidate":
        case "model-terminal":
        case "model-usage":
            requireContract(event.operationId !== event.payload.parentPromptOperationId);
            break;
        case "tool-start":
        case "tool-update":
        case "tool-result":
            if (event.payload.source.kind === "model") {
                const { sourceModelOperationId, parentPromptOperationId } = event.payload.source;
                requireContract(new Set([sourceModelOperationId, parentPromptOperationId, event.operationId]).size === 3);
            }
            break;
    }
}

function sessionSnapshot(snapshot: SessionSnapshot): void {
    const { currentOperations, terminalReceipts, pendingApprovals, inputEntries, submissions, cursor } = snapshot;
    for (const page of [currentOperations, terminalReceipts, pendingApprovals, inputEntries, submissions]) {
        if (page.nextPage) requireContract(equalCursor(cursor, page.nextPage.atCursor));
    }
    requireContract(currentOperations.items.every(receipt => !terminalState(receipt.state)));
    requireContract(terminalReceipts.items.every(receipt => terminalState(receipt.state)));
    requireContract(unique([...currentOperations.items, ...terminalReceipts.items], receipt => receipt.operationId));
    requireContract(unique(pendingApprovals.items, approval => approval.approvalId));
    requireContract(unique(inputEntries.items, entry => entry.entryId));
    requireContract(unique(submissions.items, submission => submission.operationId));
    requireContract(submissions.items.every(submission => submission.sessionId === snapshot.sessionId));
    for (const entry of inputEntries.items) {
        requireContract(entry.sessionId === snapshot.sessionId && entry.admissionEpoch <= snapshot.admissionEpoch);
    }
}

const semanticChecks: { [Name in keyof ContractTypes]?: (value: ContractTypes[Name]) => void } = {
    HardwareCatalogSnapshot: hardwareSnapshot,
    HardwareTargetIdentity: hardwareTarget,
    HardwareBoardIdentity: hardwareBoard,
    HardwareCatalogEntry: catalogEntry,
    SessionEvent: sessionEvent,
    SessionSnapshot: sessionSnapshot,
    ModelRequestLink(link) {
        requireContract(link.operationId !== link.parentPromptOperationId);
        requireContract((link.requestOrdinal === 1) === (link.previousModelOperationId === undefined));
        if (link.previousModelOperationId !== undefined) {
            requireContract(link.previousModelOperationId !== link.operationId && link.previousModelOperationId !== link.parentPromptOperationId);
        }
    },
    ToolEventSource(source) {
        if (source.kind === "model") requireContract(source.sourceModelOperationId !== source.parentPromptOperationId);
    },
    InputEntryRequest(entry) {
        requireContract((entry.mode === "steer") === (entry.targetAttemptId !== undefined));
    },
    SessionInputEntry(entry) {
        requireContract((entry.mode === "steer") === (entry.targetAttemptId !== undefined));
        if (entry.state === "consuming" || entry.state === "consumed") requireContract(entry.promptOperationId);
    },
    CommandEnvelope(command) {
        if (command.attemptId !== undefined) requireContract(command.sessionId !== undefined);
    },
    EventEnvelope(event) {
        if (event.attemptId !== undefined) requireContract(event.sessionId !== undefined);
    },
    TerminalWriteRequest(request) {
        const bytes = Buffer.from(request.bytesBase64, "base64");
        requireContract(bytes.length > 0 && bytes.length <= 256 * 1024 && bytes.toString("base64") === request.bytesBase64 &&
            createHash("sha256").update(bytes).digest("hex") === request.bytesDigest);
    },
    RootDrainSnapshot(root) {
        if (root.state !== "ready") requireContract(!root.inputAccepting);
        const { currentOperations } = root;
        if (currentOperations.nextPage) requireContract(equalCursor(root.cursor, currentOperations.nextPage.atCursor));
        requireContract(unique(currentOperations.items, receipt => receipt.operationId) &&
            currentOperations.items.every(receipt => !terminalState(receipt.state)));
    },
    RestorePreviewRequest(request) {
        requireContract(unique(request.externalRefMapping, entry => entry.externalRefId));
    },
    RestoreSourceSnapshot(source) {
        requireContract(source.locator.kind !== "catalog" || source.locator.backupId === source.backupId);
        requireContract(unique(source.files, file => file.relativePath));
    },
    DocumentBindingTransition(transition) {
        requireContract(transition.nextBindingRevision === transition.expectedBindingRevision + 1);
        if (transition.to.state === "deleted") requireContract(transition.fromPath === transition.to.previousPath);
    },
    ChangeSetEntry(entry) {
        if (entry.kind !== "rename" && entry.kind !== "delete") return;
        if (entry.kind === "rename") requireContract(entry.destination !== undefined && entry.expectedDocuments.destination !== undefined);
        const transitions = entry.bindingTransitions;
        const source = entry.expectedDocuments.source;
        requireContract(transitions && transitions.length === source.length);
        requireContract(unique(source, item => item.bufferId) && unique(transitions, item => item.bufferId));
        for (const transition of transitions) {
            const document = source.find(item => item.bufferId === transition.bufferId);
            requireContract(document?.bindingRevision === transition.expectedBindingRevision && transition.fromPath === entry.path);
            if (entry.kind === "rename") {
                requireContract(transition.to.state === "bound" && transition.to.path === entry.destination);
            } else {
                requireContract(transition.to.state === "deleted");
            }
        }
    },
    ContextSnapshot(snapshot) {
        if (snapshot.compaction) requireContract(snapshot.compaction.parentContextId === snapshot.parentContextId);
        requireContract(snapshot.id !== snapshot.parentContextId);
    },
    EgressPolicy(policy) {
        requireContract(policy.mode !== "local-only" || policy.destinations.length === 0);
    },
    HookDefinition(definition) {
        requireContract(unique(definition.capabilityCeiling, capability => capability));
        requireContract(unique(definition.sourceRefs, ref => ref.id));
    },
    BootstrapHello(hello) {
        requireContract(unique(hello.protocolMajors, value => value));
        requireContract(unique([...hello.requiredContracts, ...hello.optionalContracts], ref => ref.id + ":" + ref.apiVersion));
        requireContract(unique(hello.extensionManifestDigests, value => value));
    },
    BootstrapAgreement(agreement) {
        requireContract(unique(agreement.contracts, ref => ref.id + ":" + ref.apiVersion));
    },
    ExtensionManifest(manifest) {
        requireContract(unique([...manifest.requiredContracts, ...manifest.optionalContracts], ref => ref.id + ":" + ref.apiVersion));
    },
    CommandAvailabilityRequest(request) {
        requireContract(request.context.contextRevision === request.query.selectionRevision);
        requireContract(!Object.hasOwn(request.parametersDraft, "action"));
    },
    CommandAvailability(availability) {
        requireContract(availability.contextRevision === availability.query.selectionRevision);
        if (availability.state === "available") {
            requireContract(availability.issues.length === 0);
        } else {
            requireContract(availability.reasonCode && availability.explanation);
        }
        if (availability.state === "needs-input") requireContract(availability.issues.length > 0);
    },
    CommandDefinition(definition) {
        requireContract((definition.effect === "action-dependent") === (definition.actionPolicies !== undefined));
        if (definition.actionPolicies) requireContract(Object.keys(definition.actionPolicies.cases).length > 0);
    },
    CommandHelpResult(result) {
        const { overview } = result;
        requireContract(result.commandId === overview.commandId && result.commandVersion === overview.commandVersion &&
            result.definitionDigest === overview.definitionDigest);
    },
};

export function validateSemantics(name: string, value: unknown): void {
    if (Object.hasOwn(semanticChecks, name)) {
        const check = semanticChecks[name as keyof ContractTypes] as (value: unknown) => void;
        check(value);
    }
}

