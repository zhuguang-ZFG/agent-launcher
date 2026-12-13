// Hardware edge review submission (E17): the CLI only validates the request
// envelope and absolute paths; decisions, CAS and receipts come from the same
// shared embedded-tools command a future UI can call. The store directory is
// the caller's source library root and is never inferred from the cwd.

import { existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { ChipdeckError } from "../errors.mjs";

const here = dirname(fileURLToPath(import.meta.url));
let corePromise;

function corePath() {
    const source = join(here, "..", "..", "..", "..", "packages", "embedded-tools", "src", "hardware-context", "review-command.ts");
    if (existsSync(source)) return source;
    const packaged = join(here, "..", "..", "..", "runtime", "packages", "embedded-tools", "src", "hardware-context", "review-command.js");
    if (existsSync(packaged)) return packaged;
    throw new ChipdeckError("CapabilityUnavailable", "硬件审核命令未随本 CLI 发行提供；重新运行 scripts/build-cli-runtime.mjs");
}

function loadCore() {
    corePromise ??= import(pathToFileURL(corePath()).href);
    return corePromise;
}

function errorCode(code) {
    switch (code) {
        case "ReviewInvalid":
        case "ReviewConflict":
        case "ReviewAuthorityMismatch":
        case "ReviewReasonRequired":
        case "ReviewCommandInvalid":
            return "InvalidInput";
        case "ReviewSourceUnavailable":
        case "SourceInvalid":
        case "SourceConflict":
        case "SourceNotFound":
            return "CapabilityUnavailable";
        default:
            return "OperationFailed";
    }
}

export async function reviewHardwareRequest(request) {
    // Until the Host authority context proves the reviewer and epoch, a request
    // file cannot authorize a review decision: it would let any local caller
    // self-assert scope. Reads stay available; mutations fail closed.
    if (request !== null && typeof request === "object" && !Array.isArray(request) &&
        (request.operation === "decide" || request.operation === "withdraw")) {
        throw new ChipdeckError("PermissionDenied",
            "审核写入需要 Host authority 上下文证明 reviewer 与 authorityEpoch；当前 CLI 未接通，只提供只读 history/current");
    }
    const { runHardwareReviewCommand } = await loadCore();
    const result = runHardwareReviewCommand(request);
    if (!result.ok) throw new ChipdeckError(errorCode(result.code), result.message, { code: result.code });
    return result;
}
