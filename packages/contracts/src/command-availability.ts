import { createHash } from "node:crypto";
import { canonicalize } from "./json.ts";
import { validateContract } from "./index.ts";
import type { CommandAvailability, CommandAvailabilityRequest } from "./commands.ts";

function digest(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

export function commandQueryDigests(request: CommandAvailabilityRequest): Pick<CommandAvailability, "contextDigest" | "parametersDigest"> {
    validateContract("CommandAvailabilityRequest", request);
    return {
        contextDigest: digest(request.context),
        parametersDigest: digest({ action: request.action, parametersDraft: request.parametersDraft }),
    };
}

export function matchesCommandAvailability(request: CommandAvailabilityRequest, response: CommandAvailability): boolean {
    const { contextDigest, parametersDigest } = commandQueryDigests(request);
    validateContract("CommandAvailability", response);
    const query = request.query;
    const echoed = response.query;
    return response.commandId === request.commandId && response.commandVersion === request.commandVersion &&
        response.definitionDigest === request.definitionDigest && response.action === request.action &&
        contextDigest === response.contextDigest && parametersDigest === response.parametersDigest &&
        query.queryId === echoed.queryId && query.clientInstanceId === echoed.clientInstanceId &&
        query.viewId === echoed.viewId && query.selectionRevision === echoed.selectionRevision &&
        query.inputRevision === echoed.inputRevision;
}

