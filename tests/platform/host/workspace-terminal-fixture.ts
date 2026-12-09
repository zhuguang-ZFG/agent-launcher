import { mkdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import { terminalResourceKey } from "../../../packages/workspace-service/src/operations/terminal.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";

const [mode, root, contextPath] = process.argv.slice(2);
const input = JSON.parse(readFileSync(contextPath, "utf8"));
const binding = validateContract("RootOwnerBinding", input.owner);
const rootBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
const target = validateContract("TerminalTarget", input.target);
const ledger = join(root, "workspace.sqlite");
const store = mode === "seed" ? WorkspaceStore.create(ledger, rootBinding) : WorkspaceStore.open(ledger, rootBinding);
try {
    if (mode === "seed") {
        mkdirSync(join(root, "events"), { recursive: true });
        const sessions = SessionEventStore.create(join(root, "events", "sessions.sqlite"), rootBinding);
        sessions.close();
        store.transaction(state => state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
            principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"], allowedResourceKeys: [terminalResourceKey(target)],
            revokedSources: [], revokedCapabilities: [], canRead: true, canDispatch: true }));
    } else if (mode === "inspect") {
        process.stdout.write(JSON.stringify(store.read()));
    } else {
        throw new Error("Unknown fixture mode");
    }
} finally { store.close(); }
