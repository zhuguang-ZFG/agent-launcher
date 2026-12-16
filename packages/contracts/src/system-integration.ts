import type { ContentRef } from "./context.ts";
import type { CommandEnvelope, ImmutableReference, OperationReceipt } from "./operations.ts";
import type { ProjectRootBinding } from "./project-lifecycle.ts";

export type SystemFamily = "baremetal" | "freertos" | "esp-idf" | "rt-thread"
    | "zephyr" | "yocto" | "buildroot";

export interface LocalBuildEnvironmentBinding {
    buildId: string;
    environmentRef: ImmutableReference;
}

export interface LocalHostBuildExecutorProfile {
    id: string;
    revision: number;
    kind: "local-host";
    identity: {
        machineIdentity: string;
        bootIdentity: string;
        authorityId: string;
        authorityEpoch: string;
        userSid: string;
    };
    graphRef: ImmutableReference;
    configurationAppliedReceiptRef: ImmutableReference;
    environmentBindings: LocalBuildEnvironmentBinding[];
    supportedFamilies: Array<Exclude<SystemFamily, "yocto" | "buildroot">>;
    networkPolicyRef: ImmutableReference;
}

export interface LinuxBuildExecutorProfile {
    id: string;
    revision: number;
    kind: "wsl2" | "linux-connector";
    identity: {
        hostId: string;
        bootId: string;
        distributionId?: string;
        wslVersion?: 2;
        sshHostKeyDigest?: string;
        sshHostPublicKey?: string;
        userId: string;
    };
    agentProtocolVersion: string;
    agentBinaryDigest: string;
    credentialRef?: string;
    remoteRoot: string;
    filesystem: {
        identity: string;
        caseSensitive: boolean;
        symlinks: boolean;
        unixModes: boolean;
        freeBytes: number;
    };
    environmentRef: ImmutableReference;
    supportedFamilies: SystemFamily[];
    networkPolicyRef: ImmutableReference;
}

export type BuildExecutorProfile = LocalHostBuildExecutorProfile | LinuxBuildExecutorProfile;

export interface ExecutorRunBinding {
    executorProfileRef: ImmutableReference;
    parentOperationId: string;
    remoteRunId: string;
    executorBootId: string;
    processClaimId: string;
    authorityBinding: {
        rootId: string;
        restoreGeneration: string;
        authorityId: string;
        authorityEpoch: string;
        fencingToken: string;
    };
    inputManifestRef: ImmutableReference;
    outputManifestRef?: ImmutableReference;
    executorReceiptRef?: ImmutableReference;
}

export interface TargetConnectorProfile {
    id: string;
    revision: number;
    dutId: string;
    endpointIdentity: string;
    kind: "ssh" | "serial" | "probe" | "simulation";
    hostKeyDigest?: string;
    credentialRef?: string;
    allowedOperations: string[];
    targetRootRefs: ImmutableReference[];
    helperProtocol?: string;
    helperDigest?: string;
}

export type DeploymentProvenance =
    | { kind: "source-built-system"; graphRef: ImmutableReference; buildSetRef: ImmutableReference }
    | {
        kind: "application-artifact";
        sourceEvidenceRef: ImmutableReference;
        compatibilityEvidenceRef: ImmutableReference;
        artifactManifestRef: ImmutableReference;
    };

export interface DeploymentRequest {
    provenance: DeploymentProvenance;
    artifactRefs: ImmutableReference[];
    connectorRef: ImmutableReference;
    targetIdentityRef: ImmutableReference;
    methodId: string;
}

export interface SystemDeploymentPlan extends DeploymentRequest {
    id: string;
    digest: string;
    expectedDutGeneration: number;
    leasePurpose: string;
    stagingRootRef?: ImmutableReference;
    steps: Array<{
        id: string;
        dependsOn: string[];
        operationKind: string;
        payloadDigest: string;
        targetResourceIds: string[];
        verificationRef: ImmutableReference;
        recoveryRef?: ImmutableReference;
    }>;
    backupArtifactRefs: ImmutableReference[];
    recoveryCapability: "verified-rollback" | "rescue-required" | "not-recoverable";
    expectedRuntimeIdentityRef: ImmutableReference;
    downtimePolicyRef: ImmutableReference;
}

export type SystemNodeKind = "board" | "bsp" | "bootloader" | "kernel" | "rtos"
    | "driver" | "middleware" | "application" | "package" | "service"
    | "devicetree" | "rootfs" | "toolchain" | "config";

export interface SystemComponent {
    id: string;
    kind: SystemNodeKind;
    name: string;
    version: string;
    sourceRef: ImmutableReference;
    licenseRefs: ContentRef[];
    targetIds: string[];
    configRefs: ImmutableReference[];
    compatibility: {
        arch: string;
        abi?: string;
        endian?: string;
        floatAbi?: string;
        osApi?: string;
        toolchainRange?: string;
    };
    origin: "user" | "vendor" | "generated" | "external-package";
    generatedBy?: { generatorRef: ImmutableReference; inputManifestDigest: string };
}

/** Projection of EngineeringEvidenceSubject identity fields (project-lifecycle spec) per system-integration spec section 3. */
export interface SystemInspectRequest {
    projectId: string;
    worktreeId: string;
    rootRevision: number;
    sourceRevision: number;
    sourceManifestRef: ImmutableReference;
    targetIds: string[];
}

export interface SystemGraph extends SystemInspectRequest {
    schemaVersion: 2;
    id: string;
    revision: number;
    digest: string;
    family: SystemFamily;
    boardRevisionRefs: ImmutableReference[];
    targetBindings: Array<{
        targetId: string;
        targetRevision: number;
        targetIdentityRef: ImmutableReference;
        boardIdentityRef?: ImmutableReference;
        catalogSnapshotRefs: ImmutableReference[];
    }>;
    nodes: SystemComponent[];
    edges: Array<{
        from: string;
        to: string;
        kind: "build-requires" | "runs-on" | "uses-driver" | "boot-after"
            | "service-requires" | "provides-interface" | "shares-resource";
        constraintRef?: ImmutableReference;
    }>;
    diagnosticsRef: string;
    completeness: "complete" | "partial";
}

export interface SystemConfigurationPlan {
    id: string;
    digest: string;
    graphRef: ImmutableReference;
    phase: "generator-preview" | "change-preview";
    sourceManifestRef: ImmutableReference;
    environmentRef: ImmutableReference;
    generatorRef: ImmutableReference;
    requestedConfigRef: ImmutableReference;
    changeSetPreviewId?: string;
    dependencyPlanRefs: ImmutableReference[];
    effectiveConfigRef?: ImmutableReference;
    resourceReportRef?: ImmutableReference;
    outputOwnership: Array<{
        path: string;
        kind: "generated" | "user" | "mixed";
        previousDigest?: string;
        generatorRegionRef?: ImmutableReference;
    }>;
    networkMode: "verified-offline" | "approved-fetch";
}

export interface SystemBuildTarget {
    id: string;
    componentIds: string[];
    targetId: string;
    configuration: string;
}

export interface SystemBuildSet {
    id: string;
    digest: string;
    graphRef: ImmutableReference;
    configurationPlanRef: ImmutableReference;
    executorRef: ImmutableReference;
    configurationAppliedReceiptRef: ImmutableReference;
    builds: Array<{
        id: string;
        componentIds: string[];
        buildPlanRef: ImmutableReference;
        dependsOnBuildIds: string[];
        expectedArtifactKinds: string[];
    }>;
    deployOrderRef: ImmutableReference;
    sbomRequirementRef: ImmutableReference;
}

export interface SystemGraphValidationRequest {
    graphRef: ImmutableReference;
}

export interface SystemConfigurationRequest {
    graphRef: ImmutableReference;
    desiredConfigRef: ImmutableReference;
}

export interface FrozenSystemBuildRequest {
    buildSetRef: ImmutableReference;
}

export type LocalBuildEnvironmentSelection = { localEnvironmentRef: ImmutableReference }
    | { localEnvironmentBindings: LocalBuildEnvironmentBinding[] };

export type SystemBuildRequest = FrozenSystemBuildRequest | ({
    configurationPlanRef: ImmutableReference;
    configurationAppliedReceiptRef: ImmutableReference;
} & ({ executorRef: ImmutableReference } | LocalBuildEnvironmentSelection));

export interface SystemDiagnosisRequest {
    targetRef: ImmutableReference;
    evidenceRefs: ImmutableReference[];
}

export type SystemValidationProvenance =
    | { kind: "source-built-system"; graphRef: ImmutableReference; buildSetRef: ImmutableReference }
    | {
        kind: "application-artifact";
        deploymentPlanRef: ImmutableReference;
        sourceEvidenceRef: ImmutableReference;
        compatibilityEvidenceRef: ImmutableReference;
        artifactManifestRef: ImmutableReference;
        targetRuntimeSnapshotRef: ImmutableReference;
    };

export interface SystemValidationRequest {
    provenance: SystemValidationProvenance;
    targetBindings: Array<{
        connectorRef: ImmutableReference;
        targetIdentityRef: ImmutableReference;
        deploymentRef?: ImmutableReference;
    }>;
    ruleRefs: ImmutableReference[];
    stimulusRefs: ImmutableReference[];
    evidenceKind: "fixture" | "host" | "simulation" | "real-device";
    timeoutMs: number;
    cleanupPolicyRef: ImmutableReference;
}

export interface SystemValidationPlan extends SystemValidationRequest {
    id: string;
    digest: string;
    expectedGenerationRefs: ImmutableReference[];
    steps: Array<{
        id: string;
        dependsOn: string[];
        targetBindingIndex: number;
        operationKind: string;
        inputDigest: string;
        verificationRef: ImmutableReference;
        requiredCapabilityIds: string[];
    }>;
    leaseSetPreviewRef: ImmutableReference;
    expectedRuntimeIdentityRefs: ImmutableReference[];
}

export interface SystemEvidenceExportRequest {
    evidenceRef: ImmutableReference;
    destination: { kind: "managed-artifact" }
        | ({ kind: "workspace-path"; relativePath: string }
            & Pick<ProjectRootBinding, "projectId" | "worktreeId" | "rootRevision">);
    includeRawArtifacts: boolean;
    format: "json" | "zip";
}

export interface SystemEvidenceExportPlan extends SystemEvidenceExportRequest {
    id: string;
    digest: string;
    artifactRefs: ImmutableReference[];
    sourceScopeRefs: ImmutableReference[];
    resolvedDestinationRef: ImmutableReference;
    expectedDestinationDigest?: string;
    estimatedBytes: number;
}

export interface YoctoLayerInput {
    name: string;
    ref: string;
    commit: string;
}

export interface YoctoBuildConfig {
    pokyCommit: string;
    bitbakeCommit: string;
    layers: YoctoLayerInput[];
    bblayersRef: ImmutableReference;
    machine: string;
    distro: string;
    imageRecipe: string;
    localConfRef: ImmutableReference;
    bbappendRefs: ImmutableReference[];
    sourceRevisionPins: Array<{ recipe: string; srcrev: string; sourceDigest: string }>;
    kernelConfigRef?: ImmutableReference;
    devicetreeRefs: ImmutableReference[];
    bootloaderRefs: ImmutableReference[];
    packageConfigRefs: ImmutableReference[];
    expectedArtifacts: Array<"bootloader" | "kernel" | "devicetree" | "rootfs" | "disk-image" | "sdk" | "package-manifest">;
    licenseManifestRef?: ImmutableReference;
    sbomRef?: ImmutableReference;
}

export interface BuildrootBuildConfig {
    buildrootCommit: string;
    defconfigRef: ImmutableReference;
    effectiveConfigRef: ImmutableReference;
    externalTrees: Array<{ name: string; ref: ImmutableReference; digest: string }>;
    toolchainRef: ImmutableReference;
    kernelConfigRef: ImmutableReference;
    ubootConfigRef?: ImmutableReference;
    busyboxConfigRef: ImmutableReference;
    rootfsOverlayRefs: ImmutableReference[];
    patchRefs: ImmutableReference[];
    postScriptRefs: ImmutableReference[];
    expectedArtifacts: Array<"bootloader" | "kernel" | "rootfs" | "disk-image" | "target-package-manifest" | "host-tools-manifest" | "legal-info">;
}

export type SystemValidationOutcome = "pass" | "fail" | "unknown" | "not-applicable";

export interface SystemValidationFinding {
    ruleRef: ImmutableReference;
    outcome: SystemValidationOutcome;
    severity: "info" | "warning" | "error";
    message: string;
    observedValue?: string;
    observedUnit?: string;
    sourceRefs: ImmutableReference[];
    blockingOperationIds: string[];
}

/** Derived from section 3.1 prose: graph/config digests, rule versions, per-item outcomes, observed values, blocking operations. */
export interface SystemValidationReport {
    graphRef: ImmutableReference;
    configurationRef: ImmutableReference;
    ruleVersions: Array<{ ruleRef: ImmutableReference; version: string }>;
    findings: SystemValidationFinding[];
}

/** Derived from section 3.1 prose: boot/run identity, observed facts, candidate causes, missing evidence, suggested operations. */
export interface SystemDiagnosisReport {
    targetRef: ImmutableReference;
    bootId: string;
    runId?: string;
    observedFacts: string[];
    candidateCauses: string[];
    missingEvidence: string[];
    suggestedOperationIds: string[];
}

/** Authenticated Host root-pipe executor.dispatch command payload (schema/contract only; no Host wiring). */
export interface ExecutorDispatchRequest {
    binding: ExecutorRunBinding;
    executable: string;
    args: string[];
    timeoutMs?: number;
}

/** Result of an executor.dispatch invocation. exitCode is null while running. */
export interface ExecutorDispatchResult {
    status: "succeeded" | "failed" | "cancelled" | "running";
    exitCode: number | null;
    timedOut: boolean;
}

/**
 * Service surface from section 3.1. Payload types are frozen in this
 * module's schema; the interface itself is TypeScript-only. ArtifactManifest
 * has no contracts TS definition yet, so exportEvidence returns the sealed
 * artifact references instead of inventing a manifest shape here.
 */
export interface SystemIntegrationService {
    inspect(request: SystemInspectRequest): Promise<SystemGraph>;
    previewConfiguration(graphId: string, expectedRevision: number,
        desiredConfigRef: ImmutableReference): Promise<SystemConfigurationPlan>;
    generateConfiguration(command: CommandEnvelope<{ planRef: ImmutableReference }>):
        Promise<OperationReceipt<SystemConfigurationPlan>>;
    applyConfiguration(command: CommandEnvelope<{ planId: string; digest: string }>):
        Promise<OperationReceipt<{ changeSetId: string; graphRef: ImmutableReference; buildTargets: SystemBuildTarget[] }>>;
    validate(graphRef: ImmutableReference): Promise<SystemValidationReport>;
    resolveLocalExecutor(configPlanRef: ImmutableReference, appliedReceiptRef: ImmutableReference,
        selection: LocalBuildEnvironmentSelection): Promise<ImmutableReference>;
    freezeBuilds(configPlanRef: ImmutableReference, appliedReceiptRef: ImmutableReference,
        executorRef: ImmutableReference): Promise<SystemBuildSet>;
    runBuilds(command: CommandEnvelope<FrozenSystemBuildRequest>):
        Promise<OperationReceipt<{ childOperationIds: string[] }>>;
    previewDeployment(request: DeploymentRequest): Promise<SystemDeploymentPlan>;
    deploy(command: CommandEnvelope<{ planRef: ImmutableReference }>):
        Promise<OperationReceipt<{ deploymentId: string }>>;
    previewValidation(request: SystemValidationRequest): Promise<SystemValidationPlan>;
    runValidation(command: CommandEnvelope<{ validationPlanRef: ImmutableReference }>):
        Promise<OperationReceipt<{ evidenceRef: ImmutableReference }>>;
    diagnose(targetRef: ImmutableReference, evidenceRefs: ImmutableReference[]):
        Promise<SystemDiagnosisReport>;
    status(operationId: string): Promise<OperationReceipt>;
    cancel(operationId: string): Promise<OperationReceipt>;
    previewExport(request: SystemEvidenceExportRequest): Promise<SystemEvidenceExportPlan>;
    exportEvidence(command: CommandEnvelope<{ planRef: ImmutableReference }>):
        Promise<OperationReceipt<{ artifactRefs: ImmutableReference[] }>>;
}
