import { BridgeValidationError, commandSchemas, isCommandName, MAX_COMMAND_ARGUMENT_BYTES } from "./schemas.ts";

export type CommandInvoker = (command: string, args?: Record<string, unknown>) => Promise<unknown>;

export function encodeCommandArguments(args: unknown): Uint8Array {
    return new TextEncoder().encode(JSON.stringify(args ?? null));
}

export async function callCommand(name: string, args: unknown, invoke: CommandInvoker): Promise<unknown> {
    if (!isCommandName(name)) throw new BridgeValidationError(`Unknown bridge command: ${name}`);
    const schema = commandSchemas[name];
    if (!schema.args(args)) throw new BridgeValidationError(`Invalid arguments for ${name}`);
    if (encodeCommandArguments(args).byteLength > MAX_COMMAND_ARGUMENT_BYTES) {
        throw new BridgeValidationError(`Arguments for ${name} exceed ${MAX_COMMAND_ARGUMENT_BYTES} bytes`);
    }
    const result: unknown = await invoke(name, args as Record<string, unknown> | undefined);
    if (!schema.result(result)) throw new BridgeValidationError(`Invalid result for ${name}`);
    return result;
}
