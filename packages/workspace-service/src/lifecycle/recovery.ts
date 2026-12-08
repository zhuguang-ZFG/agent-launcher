import type { SessionSnapshot, Uuid } from "../../../contracts/src/index.ts";
import type { SessionEventInput } from "../events.ts";
import { SessionEventStore } from "../events.ts";

export interface RecoveryReport {
    sessionId: Uuid;
    from: SessionSnapshot["phase"];
    to: SessionSnapshot["phase"];
}

const unsettled = new Set<SessionSnapshot["phase"]>(["running", "cancelling", "awaiting-approval"]);

/** 进程重启后把无主活动会话冻结为 interrupted；旧批准只作历史过期，不重放任何操作。 */
export function recoverSessions(store: SessionEventStore): RecoveryReport[] {
    const report: RecoveryReport[] = [];
    for (const { sessionId } of store.sessions()) {
        const state = store.inspect(sessionId);
        if (state.phase === "starting") {
            store.append(sessionId, [
                { kind: "state", payload: { revision: state.revision + 1, phase: "idle" } },
            ], { inputAccepting: true });
            report.push({ sessionId, from: "starting", to: "idle" });
            continue;
        }
        if (!unsettled.has(state.phase)) continue;
        const attemptId = state.attemptId;
        const expired: SessionEventInput[] = attemptId === undefined ? [] : state.pendingApprovals.items
            .filter(approval => approval.state === "pending" || approval.state === "approved")
            .map((approval): SessionEventInput => ({
                kind: "approval", attemptId, operationId: approval.operationId,
                payload: { approval: { ...approval, state: "expired" } },
            }));
        store.append(sessionId, [
            ...expired,
            {
                kind: "state", ...(attemptId === undefined ? {} : { attemptId }),
                payload: { revision: state.revision + 1, phase: "interrupted" },
            },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        ], { inputAccepting: false });
        report.push({ sessionId, from: state.phase, to: "interrupted" });
    }
    return report;
}
