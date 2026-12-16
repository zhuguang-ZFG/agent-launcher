export { parseYoctoTaskDiagnostics, yoctoPlan, YoctoPlanError } from "./system/frontends/yocto.ts";
export type { YoctoPlan, YoctoPlanStep, YoctoTaskDiagnostic } from "./system/frontends/yocto.ts";
export { buildrootPlan, BuildrootPlanError, diffBuildrootConfig } from "./system/frontends/buildroot.ts";
export type { BuildrootConfigDiff, BuildrootPlan, BuildrootPlanStep, RebuildDecision } from "./system/frontends/buildroot.ts";
export { inspectFirmware } from "./analysis/inspect.ts";
export { inspectElf } from "./analysis/elf.ts";
export { inspectIntelHex } from "./analysis/intel-hex.ts";
export { FirmwareInspectionError, MAX_FIRMWARE_BYTES, MAX_HEX_RECORDS, MAX_SEGMENTS } from "./analysis/types.ts";
export type { ElfInspection, IntelHexInspection, FirmwareInspection, FirmwareFormat, FirmwareInspectionErrorCode } from "./analysis/types.ts";
export { detectKicadNetlist, KICAD_NETLIST_CAPABILITY, parseKicadNetlist } from "./hardware-context/parsers/kicad.ts";
export type {
    KicadCapability, KicadComponent, KicadContext, KicadDiagnostic, KicadNet, KicadPinEdge, KicadSourceRef, KicadStatus,
} from "./hardware-context/parsers/kicad.ts";
export { HardwareSourceError, HardwareSourceRegistry, hardwareSourceVisible } from "./hardware-context/sources.ts";
export type {
    HardwareSourceErrorCode, HardwareSourceFormat, HardwareSourceInput, HardwareSourcePrincipal, HardwareSourceRecord,
    HardwareSourceScope, HardwareSourceSnapshot, HardwareSourceStatus,
} from "./hardware-context/sources.ts";
export { FileHardwareSourceStore } from "./hardware-context/source-store.ts";
export type { HardwareSourceQuery } from "./hardware-context/source-store.ts";
export { buildHardwareContext, HardwareContextError } from "./hardware-context/context.ts";
export type {
    BuildHardwareContextInput, HardwareContext, HardwareContextErrorCode, HardwareContextSource, HardwareContextStatus,
} from "./hardware-context/context.ts";
export { projectVisibleHardwareContexts } from "./hardware-context/projection.ts";
export type { HardwareContextPrincipal } from "./hardware-context/projection.ts";
export { EdgeReviewStore, ReviewError } from "./hardware-context/review.ts";
export type {
    EdgeReviewAssertion, EdgeReviewState, ReviewDecisionInput, ReviewErrorCode, ReviewWithdrawalInput,
} from "./hardware-context/review.ts";
export { assertContextReviewed, HardwareGateError } from "./hardware-context/gate.ts";
export type { HardwareGateErrorCode, ReviewedHardwareContext } from "./hardware-context/gate.ts";
export {
    ArtifactEvidence,
    EspIdfPlanError,
    isSecretLikeEnvKey,
    parseEspIdfDiagnostics,
    planEspIdfBuild,
    runEspIdfBuild,
    SUPPORTED_ESP_IDF_TARGETS,
} from "./build/adapters/esp-idf-build.ts";
export type {
    ArtifactReader,
    ArtifactRole,
    EspDiagnostic,
    EspIdfBuildInput,
    EspIdfBuildPlan,
    EspIdfBuildResult,
    EspIdfBuildStatus,
    EspIdfDiagnosticSeverity,
    EspIdfTarget,
    EspIdfToolchain,
    InputProofRef,
    ProcessRunOptions,
    ProcessRunResult,
    ProcessRunner,
    RunEspIdfBuildOptions,
} from "./build/adapters/esp-idf-build.ts";
export {
    Esp32FlashPlanError,
    planEsp32Flash,
    planRestoreFromBackup,
    verifyEsp32Readback,
} from "./flash/esp32.ts";
export type {
    Esp32Chip,
    Esp32FlashPlan,
    Esp32FlashPlanInput,
    Esp32FlashSegmentInput,
    Esp32PlannedSegment,
    Esp32ReadbackInput,
    Esp32ReadbackSegment,
    Esp32RestorePlan,
    Esp32RestorePlanInput,
    Esp32VerifyResult,
    Esp32VerifySegmentResult,
    Esp32VerifyStatus,
} from "./flash/esp32.ts";
export { assertCoverageClosed, buildCoverageManifest, CoverageError } from "./hardware-context/coverage.ts";
export type {
    CoverageErrorCode, CoverageObject, CoverageObjectKind, CoverageObjectState, CoverageReceipt, HardwareCoverageManifest,
} from "./hardware-context/coverage.ts";
