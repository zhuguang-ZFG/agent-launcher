import assert from "node:assert/strict";
import { test } from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";

const ref = {
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: "a".repeat(64),
};

const linuxProfile = {
    id: "linux-profile-1",
    revision: 1,
    kind: "linux-connector",
    identity: {
        hostId: "host-1",
        bootId: "boot-1",
        sshHostKeyDigest: "SHA256:bbXpuKG6zhzdmnxq256TlqzFBzRl2f6OOg722cYNbU8",
        sshHostPublicKey: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAINdamAGCsQq31Uv+08lkBzoO4XLz2qYjJa8CGmj3B1Ea",
        userId: "dev",
    },
    agentProtocolVersion: "1",
    agentBinaryDigest: "c".repeat(64),
    remoteRoot: "/srv/chipdeck/runs/run-1",
    filesystem: {
        identity: "ext4-uuid-1",
        caseSensitive: true,
        symlinks: true,
        unixModes: true,
        freeBytes: 1073741824,
    },
    environmentRef: ref,
    supportedFamilies: ["yocto", "buildroot"],
    networkPolicyRef: ref,
};

const localProfile = {
    id: "local-profile-1",
    revision: 2,
    kind: "local-host",
    identity: {
        machineIdentity: "machine-1",
        bootIdentity: "boot-1",
        authorityId: "authority-1",
        authorityEpoch: "epoch-1",
        userSid: "S-1-5-21-1-2-3-1001",
    },
    graphRef: ref,
    configurationAppliedReceiptRef: ref,
    environmentBindings: [{ buildId: "build-1", environmentRef: ref }],
    supportedFamilies: ["baremetal", "freertos"],
    networkPolicyRef: ref,
};

const runBinding = {
    executorProfileRef: ref,
    parentOperationId: "11111111-1111-4111-8111-111111111111",
    remoteRunId: "run-1",
    executorBootId: "boot-1",
    processClaimId: "claim-1",
    authorityBinding: {
        rootId: "root-1",
        restoreGeneration: "gen-1",
        authorityId: "authority-1",
        authorityEpoch: "epoch-1",
        fencingToken: "token-1",
    },
    inputManifestRef: ref,
};

const connectorProfile = {
    id: "connector-1",
    revision: 1,
    dutId: "dut-1",
    endpointIdentity: "endpoint-1",
    kind: "ssh",
    hostKeyDigest: "d".repeat(64),
    allowedOperations: ["inspect", "run", "status"],
    targetRootRefs: [ref],
};

const deploymentRequest = {
    provenance: { kind: "source-built-system", graphRef: ref, buildSetRef: ref },
    artifactRefs: [ref],
    connectorRef: ref,
    targetIdentityRef: ref,
    methodId: "linux-image-write",
};

const deploymentPlan = {
    ...deploymentRequest,
    provenance: {
        kind: "application-artifact",
        sourceEvidenceRef: ref,
        compatibilityEvidenceRef: ref,
        artifactManifestRef: ref,
    },
    id: "plan-1",
    digest: "e".repeat(64),
    expectedDutGeneration: 3,
    leasePurpose: "deploy",
    steps: [{
        id: "step-1",
        dependsOn: [],
        operationKind: "stage",
        payloadDigest: "f".repeat(64),
        targetResourceIds: ["storage-1"],
        verificationRef: ref,
    }],
    backupArtifactRefs: [ref],
    recoveryCapability: "verified-rollback",
    expectedRuntimeIdentityRef: ref,
    downtimePolicyRef: ref,
};

test("frozen executor and deployment contracts accept valid samples", () => {
    validateContract("LinuxBuildExecutorProfile", linuxProfile);
    validateContract("LocalHostBuildExecutorProfile", localProfile);
    validateContract("BuildExecutorProfile", linuxProfile);
    validateContract("BuildExecutorProfile", localProfile);
    validateContract("ExecutorRunBinding", runBinding);
    validateContract("TargetConnectorProfile", connectorProfile);
    validateContract("DeploymentRequest", deploymentRequest);
    validateContract("SystemDeploymentPlan", deploymentPlan);
});

test("executor error samples are rejected", () => {
    // A local-host profile must never claim a Linux-only family.
    assert.throws(
        () => validateContract("LocalHostBuildExecutorProfile", { ...localProfile, supportedFamilies: ["yocto"] }),
        { code: "InvalidContract" },
    );
    // wslVersion is pinned to 2 by the frozen contract.
    assert.throws(
        () => validateContract("LinuxBuildExecutorProfile", {
            ...linuxProfile,
            identity: { ...linuxProfile.identity, wslVersion: 1 },
        }),
        { code: "InvalidContract" },
    );
    // A Linux profile relabelled local-host matches neither union branch.
    assert.throws(
        () => validateContract("BuildExecutorProfile", { ...linuxProfile, kind: "local-host" }),
        { code: "InvalidContract" },
    );
    // The authority fencing token is mandatory on every run binding.
    const missingFencing = {
        ...runBinding,
        authorityBinding: {
            rootId: runBinding.authorityBinding.rootId,
            restoreGeneration: runBinding.authorityBinding.restoreGeneration,
            authorityId: runBinding.authorityBinding.authorityId,
            authorityEpoch: runBinding.authorityBinding.authorityEpoch,
        },
    };
    assert.throws(() => validateContract("ExecutorRunBinding", missingFencing), { code: "InvalidContract" });
    // Unknown connector kinds and undeclared fields are rejected.
    assert.throws(
        () => validateContract("TargetConnectorProfile", { ...connectorProfile, kind: "telnet" }),
        { code: "InvalidContract" },
    );
    assert.throws(
        () => validateContract("LinuxBuildExecutorProfile", { ...linuxProfile, unexpectedField: true }),
        { code: "InvalidContract" },
    );
    // Recovery capability is a closed enum; unverified automation is not representable.
    assert.throws(
        () => validateContract("SystemDeploymentPlan", { ...deploymentPlan, recoveryCapability: "automatic" }),
        { code: "InvalidContract" },
    );
});

const contentRef = {
    artifactId: "22222222-2222-4222-8222-222222222222",
    digest: "b".repeat(64),
    mimeType: "text/plain",
    byteLength: 12,
    sourceId: "33333333-3333-4333-8333-333333333333",
    sourceRevision: "1",
};

const component = {
    id: "bsp-1",
    kind: "bsp",
    name: "Board Support",
    version: "1.0",
    sourceRef: ref,
    licenseRefs: [contentRef],
    targetIds: ["target-1"],
    configRefs: [ref],
    compatibility: { arch: "arm64", abi: "linux-gnueabi" },
    origin: "vendor",
};

const graph = {
    projectId: "project-1",
    worktreeId: "worktree-1",
    rootRevision: 3,
    sourceRevision: 7,
    sourceManifestRef: ref,
    targetIds: ["target-1"],
    schemaVersion: 2,
    id: "graph-1",
    revision: 1,
    digest: "c".repeat(64),
    family: "yocto",
    boardRevisionRefs: [ref],
    targetBindings: [{
        targetId: "target-1",
        targetRevision: 2,
        targetIdentityRef: ref,
        catalogSnapshotRefs: [ref],
    }],
    nodes: [component],
    edges: [{ from: "bsp-1", to: "target-1", kind: "build-requires" }],
    diagnosticsRef: "diagnostics-1",
    completeness: "complete",
};

const buildSet = {
    id: "buildset-1",
    digest: "d".repeat(64),
    graphRef: ref,
    configurationPlanRef: ref,
    executorRef: ref,
    configurationAppliedReceiptRef: ref,
    builds: [{
        id: "build-1",
        componentIds: ["bsp-1"],
        buildPlanRef: ref,
        dependsOnBuildIds: [],
        expectedArtifactKinds: ["image"],
    }],
    deployOrderRef: ref,
    sbomRequirementRef: ref,
};

const validationRequest = {
    provenance: { kind: "source-built-system", graphRef: ref, buildSetRef: ref },
    targetBindings: [{ connectorRef: ref, targetIdentityRef: ref }],
    ruleRefs: [ref],
    stimulusRefs: [],
    evidenceKind: "real-device",
    timeoutMs: 60000,
    cleanupPolicyRef: ref,
};

test("frozen section 3 graph and build contracts accept valid samples", () => {
    validateContract("SystemComponent", component);
    validateContract("SystemGraph", graph);
    validateContract("SystemBuildSet", buildSet);
    validateContract("SystemBuildRequest", { buildSetRef: ref });
    validateContract("SystemBuildRequest", {
        configurationPlanRef: ref, configurationAppliedReceiptRef: ref, executorRef: ref,
    });
    validateContract("SystemBuildRequest", {
        configurationPlanRef: ref, configurationAppliedReceiptRef: ref, localEnvironmentRef: ref,
    });
    validateContract("SystemBuildRequest", {
        configurationPlanRef: ref,
        configurationAppliedReceiptRef: ref,
        localEnvironmentBindings: [{ buildId: "build-1", environmentRef: ref }],
    });
    validateContract("SystemValidationRequest", validationRequest);
    validateContract("SystemEvidenceExportRequest", {
        evidenceRef: ref,
        destination: {
            kind: "workspace-path",
            relativePath: "exports/ev-1",
            projectId: "44444444-4444-4444-8444-444444444444",
            worktreeId: "55555555-5555-4555-8555-555555555555",
            rootRevision: 3,
        },
        includeRawArtifacts: true,
        format: "json",
    });
    validateContract("SystemEvidenceExportRequest", {
        evidenceRef: ref,
        destination: { kind: "managed-artifact" },
        includeRawArtifacts: false,
        format: "zip",
    });
});

test("section 3 error samples are rejected", () => {
    assert.throws(() => validateContract("SystemGraph", { ...graph, schemaVersion: 1 }), { code: "InvalidContract" });
    assert.throws(() => validateContract("SystemGraph", { ...graph, completeness: "full" }), { code: "InvalidContract" });
    assert.throws(() => validateContract("SystemComponent", { ...component, origin: "guessed" }), { code: "InvalidContract" });
    const noExecutor = { ...buildSet } as Record<string, unknown>;
    delete noExecutor.executorRef;
    assert.throws(() => validateContract("SystemBuildSet", noExecutor), { code: "InvalidContract" });
    // executorRef and a local-environment selection are mutually exclusive branches.
    assert.throws(() => validateContract("SystemBuildRequest", {
        configurationPlanRef: ref,
        configurationAppliedReceiptRef: ref,
        executorRef: ref,
        localEnvironmentRef: ref,
    }), { code: "InvalidContract" });
    assert.throws(
        () => validateContract("SystemValidationRequest", { ...validationRequest, evidenceKind: "bench" }),
        { code: "InvalidContract" },
    );
    assert.throws(() => validateContract("SystemEvidenceExportRequest", {
        evidenceRef: ref,
        destination: { kind: "workspace-path", relativePath: "exports/ev-1" },
        includeRawArtifacts: false,
        format: "json",
    }), { code: "InvalidContract" });
});

const yoctoConfig = {
    pokyCommit: "a".repeat(40),
    bitbakeCommit: "b".repeat(40),
    layers: [
        { name: "meta", ref: "scarthgap", commit: "c".repeat(40) },
        { name: "meta-custom", ref: "scarthgap", commit: "d".repeat(40) },
    ],
    bblayersRef: ref,
    machine: "raspberrypi4-64",
    distro: "poky",
    imageRecipe: "core-image-minimal",
    localConfRef: ref,
    bbappendRefs: [ref],
    sourceRevisionPins: [{ recipe: "linux-raspberrypi", srcrev: "e".repeat(40), sourceDigest: "f".repeat(64) }],
    devicetreeRefs: [ref],
    bootloaderRefs: [ref],
    packageConfigRefs: [ref],
    expectedArtifacts: ["kernel", "rootfs", "disk-image"],
};

const buildrootConfig = {
    buildrootCommit: "1".repeat(40),
    defconfigRef: ref,
    effectiveConfigRef: ref,
    externalTrees: [{ name: "br2-external-acme", ref, digest: "2".repeat(64) }],
    toolchainRef: ref,
    kernelConfigRef: ref,
    busyboxConfigRef: ref,
    rootfsOverlayRefs: [ref],
    patchRefs: [],
    postScriptRefs: [ref],
    expectedArtifacts: ["kernel", "rootfs", "legal-info"],
};

test("frozen yocto and buildroot frontend configs accept valid samples", () => {
    validateContract("YoctoBuildConfig", yoctoConfig);
    validateContract("BuildrootBuildConfig", buildrootConfig);
});

test("frontend config error samples are rejected", () => {
    assert.throws(
        () => validateContract("YoctoBuildConfig", { ...yoctoConfig, expectedArtifacts: ["output-target"] }),
        { code: "InvalidContract" },
    );
    const noMachine = { ...yoctoConfig } as Record<string, unknown>;
    delete noMachine.machine;
    assert.throws(() => validateContract("YoctoBuildConfig", noMachine), { code: "InvalidContract" });
    assert.throws(
        () => validateContract("BuildrootBuildConfig", { ...buildrootConfig, expectedArtifacts: ["sdk"] }),
        { code: "InvalidContract" },
    );
    const noEffective = { ...buildrootConfig } as Record<string, unknown>;
    delete noEffective.effectiveConfigRef;
    assert.throws(() => validateContract("BuildrootBuildConfig", noEffective), { code: "InvalidContract" });
});

const validationReport = {
    graphRef: ref,
    configurationRef: ref,
    ruleVersions: [{ ruleRef: ref, version: "1" }],
    findings: [{
        ruleRef: ref,
        outcome: "fail",
        severity: "error",
        message: "kernel version mismatch",
        observedValue: "6.6",
        observedUnit: "version",
        sourceRefs: [ref],
        blockingOperationIds: ["op-1"],
    }],
};

const diagnosisReport = {
    targetRef: ref,
    bootId: "boot-1",
    observedFacts: ["panic in init"],
    candidateCauses: ["dtb mismatch"],
    missingEvidence: ["serial log"],
    suggestedOperationIds: ["op-2"],
};

test("frozen validation and diagnosis reports accept valid samples", () => {
    validateContract("SystemValidationReport", validationReport);
    validateContract("SystemDiagnosisReport", diagnosisReport);
});

test("report error samples are rejected", () => {
    assert.throws(
        () => validateContract("SystemValidationReport", {
            ...validationReport,
            findings: [{ ...validationReport.findings[0], outcome: "green" }],
        }),
        { code: "InvalidContract" },
    );
    const noGraph = { ...validationReport } as Record<string, unknown>;
    delete noGraph.graphRef;
    assert.throws(() => validateContract("SystemValidationReport", noGraph), { code: "InvalidContract" });
    const noBoot = { ...diagnosisReport } as Record<string, unknown>;
    delete noBoot.bootId;
    assert.throws(() => validateContract("SystemDiagnosisReport", noBoot), { code: "InvalidContract" });
});
