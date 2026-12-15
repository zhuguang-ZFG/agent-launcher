import { contractByteLimit, ContractError, parseFrame } from "./json.ts";
import type { JsonValue } from "./json.ts";
import type { ContractTypes } from "./contract-types.ts";
import type { CommandEnvelope, OperationReceipt } from "./operations.ts";
import type { FirmwareInspectResult } from "./firmware-inspect.ts";
import { loadContractRegistry } from "./schema.ts";

export { ContractError, MAX_FRAME_BYTES, MAX_JSON_DEPTH, canonicalJson, canonicalDigest, canonicalize } from "./json.ts";
export type { JsonValue } from "./json.ts";
export type { ContractTypes } from "./contract-types.ts";
export { loadContractRegistry } from "./schema.ts";
export type { ContractRegistry, SchemaBundle } from "./schema.ts";
export { reduceSession, SessionReceiver } from "./session.ts";
export { FrameDispatcher, ControlRequests, MAX_PENDING_CONTROL_REQUESTS } from "./transport.ts";
export { negotiateContracts, verifyNegotiation, checkNegotiatedCommand, verifyUpgradeContracts } from "./compatibility.ts";
export { checkTerminalWrite, checkTerminalResize, reserveTerminalWrite, recordTerminalWrite, transferTerminalWriter } from "./terminal.ts";
export type { TerminalControlState } from "./terminal.ts";
export { checkP1Prompt, matchesSubmission } from "./input-admission.ts";
export type { PromptAdmissionState, FrozenPromptRequest, PromptAdmissionRequest } from "./input-admission.ts";
export { validateHardwareCatalogResolution } from "./hardware-resolution.ts";
export type { HardwareCatalogManifest, HardwareCatalogMaterialization, HardwareCatalogResolution, ResolvedHardwareReference } from "./hardware-resolution.ts";
export { commandQueryDigests, matchesCommandAvailability } from "./command-availability.ts";
export type * from "./operations.ts";
export type * from "./input-admission-types.ts";
export type * from "./session-types.ts";
export type * from "./context.ts";
export type * from "./terminal-types.ts";
export type * from "./capabilities.ts";
export type * from "./data.ts";
export type * from "./project-lifecycle.ts";
export type * from "./commands.ts";
export type * from "./workbench.ts";
export type * from "./hardware.ts";
export type * from "./hardware-context.ts";
export type * from "./modes.ts";
export type * from "./prompts.ts";
export type * from "./models.ts";
export type * from "./system-integration.ts";
export type * from "./firmware-inspect.ts";
export type * from "./hooks.ts";
export { checkHookBinding } from "./hooks.ts";
export * from "./build-diagnostics.ts";

const registry = loadContractRegistry();
export const schemaDigest = registry.schemaDigest;
export const schemaBundle = registry.schemaBundle;

export function decodeContract<Name extends keyof ContractTypes>(name: Name, bytes: Uint8Array | string): ContractTypes[Name];
export function decodeContract(name: string, bytes: Uint8Array | string): JsonValue;
export function decodeContract(name: string, bytes: Uint8Array | string): JsonValue {
    const roundedIntegers = new Set<string>();
    const parsed = parseFrame(bytes, roundedIntegers, contractByteLimit(name));
    registry.validateWireValue(name, parsed, roundedIntegers);
    return parsed;
}

/** Decode the envelope and its registered payload before admitting a control callback. */
export function decodeCommand<Name extends keyof ContractTypes>(
    bytes: Uint8Array | string, commandName: string, payloadContract: Name,
): CommandEnvelope<ContractTypes[Name]> {
    const roundedIntegers = new Set<string>();
    const parsed = parseFrame(bytes, roundedIntegers);
    registry.validateWireValue("CommandEnvelope", parsed, roundedIntegers);
    const command = parsed as unknown as CommandEnvelope;
    if (command.name !== commandName) throw new ContractError("InvalidContract");
    registry.validateWireValue(payloadContract, command.payload, roundedIntegers, ["payload"]);
    return command as CommandEnvelope<ContractTypes[Name]>;
}

/** The 64 KiB inspection control budget includes the complete receipt. */
export function decodeFirmwareInspectReceipt(bytes: Uint8Array | string): OperationReceipt<FirmwareInspectResult> {
    const roundedIntegers = new Set<string>();
    const parsed = parseFrame(bytes, roundedIntegers, contractByteLimit("FirmwareInspectResult"));
    registry.validateWireValue("OperationReceipt", parsed, roundedIntegers);
    const receipt = parsed as unknown as OperationReceipt;
    if (receipt.state === "succeeded") {
        if (receipt.result === undefined || receipt.error) throw new ContractError("InvalidContract");
        registry.validateWireValue("FirmwareInspectResult", receipt.result, roundedIntegers, ["result"]);
    } else if (receipt.result !== undefined || receipt.error?.retryable ||
        (receipt.state === "failed" && !receipt.error)) {
        throw new ContractError("InvalidContract");
    }
    return parsed as unknown as OperationReceipt<FirmwareInspectResult>;
}

export function validateContract<Name extends keyof ContractTypes>(name: Name, value: unknown): ContractTypes[Name];
export function validateContract(name: string, value: unknown): unknown;
export function validateContract(name: string, value: unknown): unknown {
    registry.validateSchema(name, value);
    return value;
}

