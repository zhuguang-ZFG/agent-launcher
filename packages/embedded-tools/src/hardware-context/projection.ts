// E17 visibility projection: only contexts whose source scope is valid for
// the current principal, and whose source is not tombstoned, may be read.
// This is deliberately separate from parsing so revocation is checked against
// current authority rather than trusted from the artifact.

import type { HardwareContext } from "./context.ts";
import { projectIsCurrent, projectParserVersion, type SchematicAuthority } from "./project-schematic.ts";
import { hardwareSourceVisible, type HardwareSourcePrincipal } from "./sources.ts";

export type HardwareContextPrincipal = HardwareSourcePrincipal;

function order(left: HardwareContext, right: HardwareContext): number {
    const keys: Array<[string, string]> = [
        [left.target, right.target],
        [left.boardRevision, right.boardRevision],
        [left.source.sourceId, right.source.sourceId],
    ];
    for (const [a, b] of keys) {
        if (a < b) return -1;
        if (a > b) return 1;
    }
    return left.revision - right.revision;
}

/**
 * Filter contexts by principal scope and current revocation tombstones.
 * Public sources stay visible; root-local sources require both the root and
 * principal identity to match. Revocation wins over visibility.
 */
export function projectVisibleHardwareContexts(
    contexts: readonly HardwareContext[],
    principal: HardwareContextPrincipal,
    revokedSourceIds: ReadonlySet<string> = new Set(),
    authority?: SchematicAuthority,
): HardwareContext[] {
    return contexts
        .filter((context) => !revokedSourceIds.has(context.source.sourceId) &&
            hardwareSourceVisible(context.source.scope, principal) &&
            ((!context.schematicProject && context.source.parserVersion !== projectParserVersion) ||
                projectIsCurrent(context, authority, principal)))
        .sort(order);
}
