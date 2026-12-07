import type { JsonValue } from "./json.ts";
import type { ImmutableReference, Sha256, UtcTimestamp, Uuid } from "./operations.ts";

export interface QueryContext {
    callerId: Uuid;
    workspaceId: Uuid;
    projectId?: Uuid;
    targetId?: Uuid;
    sessionId?: Uuid;
    contextRevision: number;
    permissionEpoch: number;
}

export interface CommandQuery {
    queryId: Uuid;
    clientInstanceId: Uuid;
    viewId: Uuid;
    selectionRevision: number;
    inputRevision: number;
}

export interface CommandAvailabilityRequest {
    commandId: string;
    commandVersion: string;
    definitionDigest: Sha256;
    action: string | null;
    parametersDraft: Record<string, JsonValue>;
    context: QueryContext;
    query: CommandQuery;
}

export interface CommandAvailability {
    commandId: string;
    commandVersion: string;
    definitionDigest: Sha256;
    action: string | null;
    query: CommandQuery;
    contextRevision: number;
    contextDigest: Sha256;
    parametersDigest: Sha256;
    registryRevision: number;
    permissionEpoch: number;
    state: "available" | "needs-input" | "unavailable";
    reasonCode?: string;
    explanation?: string;
    issues: Array<{
        path: string;
        code: string;
        message: string;
    }>;
    remedies: Array<{
        commandId: string;
        parameters: Record<string, JsonValue>;
    }>;
}

export interface CommandOverview {
    commandId: string;
    commandVersion: string;
    definitionDigest: Sha256;
    status: "registered" | "unavailable";
    actionNames: Array<string>;
    reasonCode?: string;
    explanation?: string;
}

export interface CommandHelp {
    summary: string;
    parameterDescriptions: Record<string, string>;
    examples: Array<{
        title: string;
        invocation: string;
        expected: string;
    }>;
    prerequisites: Array<string>;
    effects: Array<string>;
    outputDescription: string;
    cancellation: {
        supported: boolean;
        description: string;
    };
    errors: Array<{
        code: string;
        meaning: string;
        recovery: string;
    }>;
    relatedCommandIds: Array<string>;
    introducedIn: string;
}

export interface CommandHelpResult {
    registryRevision: number;
    commandId: string;
    commandVersion: string;
    definitionDigest: Sha256;
    help: CommandHelp;
    overview: CommandOverview;
    usage: {
        slash?: string;
        cli?: string;
    };
}

export interface CommandDefinition {
    id: string;
    version: string;
    kind: "action" | "prompt" | "skill";
    owner: {
        kind: "builtin" | "extension";
        id: string;
        digest: Sha256;
    };
    title: string;
    description: string;
    help: CommandHelp;
    aliases: Array<string>;
    surfaces: Array<"slash" | "palette" | "menu" | "cli" | "agent">;
    inputSchema: {
        schemaId: string;
        digest: Sha256;
    };
    outputSchema: {
        schemaId: string;
        digest: Sha256;
    };
    argumentBindings: Array<{
        flag: string;
        property: string;
        repeatable: boolean;
    }>;
    contextRequirements: Array<"project" | "target" | "session" | "device">;
    effect: "query" | "workspace-write" | "process" | "hardware" | "configuration" | "action-dependent";
    permissionScopes: Array<string>;
    cancellable: boolean;
    actionPolicies?: {
        discriminator: "action";
        cases: Record<string, {
            effects: Array<"query" | "workspace-write" | "process" | "hardware" | "configuration">;
            permissionScopes: Array<string>;
            contextRequirements: Array<"project" | "target" | "session" | "device">;
            cancellable: boolean;
        }>;
    };
    completionProviderId?: string;
}

export interface CommandInvocation {
    invocationId: Uuid;
    commandId: string;
    commandVersion: string;
    registryRevision: number;
    source: "slash" | "palette" | "menu" | "cli" | "agent";
    workspaceId: Uuid;
    projectId?: Uuid;
    targetId?: Uuid;
    sessionId?: Uuid;
    parameters: Record<string, JsonValue>;
    contextRevision: number;
    intentDigest: Sha256;
}

export interface RegistrySnapshot {
    revision: number;
    digest: Sha256;
    definitions: Array<CommandDefinition>;
    overviews: Array<CommandOverview>;
    generatedAt: UtcTimestamp;
}

export interface CommandPreview {
    previewId: Uuid;
    intentDigest: Sha256;
    definitionDigest: Sha256;
    effectiveParameters: Record<string, JsonValue>;
    resources: Array<ImmutableReference>;
    permissionEpoch: number;
    authorizationRequirements: Array<string>;
    expiresAt?: UtcTimestamp;
    digest: Sha256;
    preparedInputRef?: {
        schemaId: string;
        artifactId: Uuid;
        digest: Sha256;
    };
    domainPlanRef?: {
        kind: "MemoryChangePlan" | "MemoryExportPlan" | "SystemConfigurationPlan" | "SystemDeploymentPlan" | "SystemValidationPlan" | "SystemEvidenceExportPlan" | "KnowledgeAcceptancePlan" | "ResearchPlan" | "FileClassificationRulePlan" | "ModelConfigurationChangePlan" | "ModelProbePlan" | "BridgeActionPlan" | "ProjectIntegrationPlan" | "ProjectIntegrationExportPlan" | "HostTaskPlan" | "SessionModeChangePlan";
        id: Uuid;
        digest: Sha256;
        action: string;
        contextBindingDigest: Sha256;
    };
}

export interface CommandResult {
    kind: string;
    summary: string;
    valueSchemaId: string;
    value: JsonValue;
    artifactIds: Array<Uuid>;
    resourceRefs: Array<ImmutableReference>;
}
