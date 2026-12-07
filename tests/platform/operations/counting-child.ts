import { closeSync, fsyncSync, openSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import { OperationDispatcher } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import type { OperationRequest, StoreBinding } from "../../../packages/workspace-service/src/operations/types.ts";

// This fixture owns only its isolated database/counter and exits only itself.
const [database, crashPoint = "none"] = process.argv.slice(2);
const binding: StoreBinding = { rootId: "11111111-1111-4111-8111-111111111111", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const context = { binding, scopeId: "counter", actor: "fixture-user" };
const fixed = "2026-12-05T12:00:00.000Z";
const digest = "a".repeat(64);
let armed = false;
let commit = 0;
let definitionAvailable = true;
let blockAdmission = false;
let releaseAdmission: (() => void) | undefined;
const send = (message: unknown) => process.send?.(message as object);
const store = WorkspaceStore.open(database, binding, {
    fault(point) {
        if (!armed) return;
        if (point === "after-commit") commit++;
        const ordinal = point === "after-commit" ? commit : commit + 1;
        if (crashPoint === `${point}-${ordinal}`) process.exit(91);
    },
});
new OperationJournal(store).recover(fixed);
armed = true;
const dispatcher = new OperationDispatcher(store, {
    now: () => fixed,
    checkCurrent: () => definitionAvailable ? { definitionDigest: digest, configurationDigest: digest, preconditions: { document: 1 }, resourceKeys: ["fixture:counter"] } : undefined,
    beforeAdmission: async () => {
        if (blockAdmission) {
            send({ event: "admission-waiting" });
            await new Promise<void>(resolve => { releaseAdmission = resolve; });
        }
    },
    effect: request => {
        const counter = join(dirname(database), "counter.txt");
        const next = Number(readFileSync(counter, "utf8")) + 1;
        const fd = openSync(counter, "w");
        try { writeFileSync(fd, String(next)); fsyncSync(fd); } finally { closeSync(fd); }
        if (crashPoint === "after-effect") process.exit(92);
        return { operationId: request.operationId, state: "succeeded", result: { count: next } };
    },
});
process.on("message", async (message: { id: number; command: string; request?: OperationRequest; operationId?: string }) => {
    try {
        let value: unknown;
        switch (message.command) {
            case "submit": value = await dispatcher.submit(context, message.request!); break;
            case "status": value = dispatcher.status(context, message.operationId!); break;
            case "snapshot": value = store.read(); break;
            case "definition-removed": definitionAvailable = false; value = true; break;
            case "advance-policy":
                store.transaction(state => { state.policies[0].epoch++; state.policies[0].grantVersion++; });
                value = true;
                break;
            case "block-admission": blockAdmission = true; value = true; break;
            case "release-admission": blockAdmission = false; releaseAdmission?.(); value = true; break;
            case "revoke": value = dispatcher.revoke({ scopeId: "counter", revokedSources: [], revokedCapabilities: ["counter.increment"] }); break;
            case "close": store.close(); send({ id: message.id, value: true }); process.disconnect?.(); return;
            default: throw new Error("Unknown fixture command");
        }
        send({ id: message.id, value });
    } catch (error) {
        send({ id: message.id, error: { code: (error as { code?: string }).code, message: (error as Error).message } });
    }
});
send({ event: "ready" });
