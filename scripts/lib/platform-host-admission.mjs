import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const scenarioCases = new Map([
    ['AP02.07/single-root-owner-and-shared-authority', [
        'F06 ownership two processes racing one coordinator have exactly one winner',
        'F06 ownership two roots share one authority and retain distinct starting owners',
        'F06 legacy lost resume reply queries the original attempt without replay',
        'F06 legacy root drain fences resume while retaining stop control',
        'F06 legacy ledger failure cannot prevent original Host stop',
        'F06 populated legacy root preserves history and transfers original Job custody',
        'F06 populated legacy status preserves paged history after Host reservation',
        'F06 populated legacy enrollment refuses outstanding original attempts',
        'F06 populated legacy enrollment refuses a stale Monitor epoch unchanged',
        'F06 populated legacy enrollment rejects archived attempt reuse without changing history',
        'F06 populated legacy retirement publication failure preserves history and blocks fallback',
        'F06 interrupted legacy enrollment retains history and refuses ordinary fallback',
        'F06 populated legacy batch enrollment preserves history and transfers original Job custody',
        'F06 populated legacy batch enrollment refuses an outstanding member attempt unchanged',
        'F06 populated legacy batch enrollment rejects archived member reuse without changing history',
        'F06 populated legacy batch enrollment refuses a settled member attempt unchanged',
        'F06 populated legacy batch enrollment refuses a member matching a retained queue claim unchanged',
        'F06 interrupted legacy batch enrollment retains history and refuses ordinary fallback',
        'F06 enrolled legacy root refuses ordinary entries and privileged operations unchanged',
        'F06 enrolled legacy rollback refuses admission before acquiring Host claims',
        'F06 supported legacy worker refuses execution after monitor exit and ledger rollback',
        'F06 host exit rollback executes on a restored schema 6 root and stays open',
        'F06 planned rollback keeps a held resource reservation and records recovery-required',
        'F06 planned rollback records recovery-required without restoring the ledger',
        'F06 planned rollback does not commit while a legacy attempt is unsettled',
        'F06 planned rollback rereads the same recovery intent and refuses a different operation',
        'F06 planned rollback checks the root reservation fencing token and refuses a changed token',
        'F06 planned rollback repeat recover does not revive the execution claim',
        'F06 cross-batch catalog validates frozen content and protocol versions',
        'F06 three legacy batches share the original project and reconcile a lost join reply',
        'F06 enrolled legacy cross-batch joins preserve history and original custody',
        'F06 legacy independent batch owns separate suspended Jobs and per-member resumes',
        'F06 legacy batch lost member resume reply reconciles without duplicate execution',
        'F06 legacy root drain fences every batch resume and preserves targeted stop',
    ]],
    ['AP12.04/conpty-claims-and-root-drain', [
        'F06 root drain persists original operation and freezes exact claims without stopping writer',
        'F06 root drain rejects identity and operation collisions while other roots remain available',
        'F06 root drain owner publication failure preserves barrier and original control',
        'F06 root drain intent publication failure preserves barrier and original control',
        'F06 root drain lost reply queries the original intent without repeating begin',
        'F06 root drain recovery reads the original intent and refuses reopening or corrupt records',
        'F06 root drain preflights record capacity before closing admission',
        'F06 root drain authenticates the actual Node peer and rejects altered or oversized requests',
        'F06 terminal preparation respects root drain and failed claim publication',
        'F06 root terminal drain stops only its registered processes even if fence persistence fails',
        'F06 workspace Journal reconciles real terminal disconnect without writing the same input twice',
    ]],
    ['AP05.05/shared-resource-claims', [
        'F06 ownership sixteen public slots arbitrate two claimed roots with durable replay and conflict',
        'F06 ownership shared project alias denies across roots without consuming a slot',
        'F06 device and DUT exclusions arbitrate with slots and projects without partial admission',
        'F06 legacy common admission owns actual process lifecycle and shared resources',
        'F06 legacy ledger publication failure retains original Host resource claims',
        'F06 legacy stop publication failure drains only its tree and retains claims',
        'F06 legacy batch capacity rejection preserves every original machine byte',
        'F06 explicit shared joins reject invalid provenance capacity and drain unchanged',
        'F06 cross-batch projection failure retains every joined claim before execution',
        'F06 legacy shared batch releases its physical project only after the last member',
        'F06 legacy batch old ledger failure retains the complete Host reservation',
        'F06 legacy shared batch last stop failure drains without releasing unknown claims',
        'F06 legacy shared project remains held for an uncreated batch sibling',
    ]],
    ['AP13.06/shared-capacity-reservation', [
        'F06 ownership two roots reserve one physical volume without allocating fixture bytes',
    ]],
]);

export function observeHostFoundation(root, output, requirement) {
    const scenarios = Object.entries(requirement.scenarios).flatMap(([id, cases]) => cases.map(name => `${id}/${name}`));
    if (requirement.owner !== 'F06' || requirement.evidencePhase !== 'pre-publication' ||
        new Set(scenarios).size !== scenarioCases.size || scenarios.length !== scenarioCases.size ||
        scenarios.some(key => !scenarioCases.has(key))) throw new Error('Host acceptance scenario mapping is incomplete');

    const path = 'host-foundation/host-foundation-report.json';
    const child = spawnSync(process.execPath, [join(root, 'scripts/lib/platform-host-foundation.mjs'),
        '--ownership', '--artifacts', join(output, 'host-foundation')],
    { cwd: root, encoding: 'utf8', windowsHide: true, timeout: 420_000 });
    writeFileSync(join(output, 'host-foundation.stdout.log'), child.stdout ?? '', { flag: 'wx' });
    writeFileSync(join(output, 'host-foundation.stderr.log'), child.stderr ?? '', { flag: 'wx' });
    const result = { state: 'failed', error: null, foundation: null, scenarios: [], blockers: [] };
    try {
        const bytes = readFileSync(join(output, path));
        result.foundation = { path, sha256: createHash('sha256').update(bytes).digest('hex'), exitCode: child.status };
        const report = JSON.parse(bytes);
        if (child.error) throw child.error;
        if (child.status !== 0 || report.exitCode !== 0 || report.state !== 'passed' || report.cleanup?.state !== 'passed')
            throw new Error(report.error ?? 'Isolated Host foundation did not pass');
        const diagnostic = report.checks.find(check => check.name === 'host-diagnostics');
        const start = report.checks.find(check => check.name === 'host-launch-unavailable');
        const native = report.checks.find(check => check.name === 'host-native-tests');
        const summary = native?.result;
        if (report.schemaVersion !== 1 || report.packetId !== 'F06' || report.scope !== 'isolated-process-ownership-read-only-authority-plan-and-store-creation-primitive' ||
            report.authorityReady !== false || report.fullHostSuitePassed !== false || diagnostic?.state !== 'passed' ||
            diagnostic.result?.authorityReady !== false || diagnostic.result?.executionAvailable !== false ||
            start?.state !== 'passed' || start.exitCode !== 4 || native?.state !== 'passed' || native.exitCode !== 0 ||
            summary?.schemaVersion !== 1 || summary.exitCode !== 0 || summary.setupError !== null ||
            summary.failed !== 0 || summary.skipped !== 0 || summary.total !== summary.passed ||
            !Array.isArray(summary.checks) || summary.checks.length !== summary.passed || summary.checks.some(check => check.passed !== true))
            throw new Error('Isolated Host evidence is incomplete or inconsistent');
        const passed = new Set(summary.checks.map(check => check.name));
        if (passed.size !== summary.checks.length) throw new Error('Isolated Host evidence contains duplicate cases');
        result.scenarios = scenarios.map(key => {
            const cases = scenarioCases.get(key);
            if (cases.some(name => !passed.has(name))) throw new Error(`Isolated Host evidence missing for ${key}`);
            return { key, state: 'blocked', isolatedCases: cases };
        });
        result.blockers = [
            { id: 'fixed-store', detail: diagnostic.result.coordinationStoreDetail ?? 'positive trusted admission not verified' },
            { id: 'cross-sid', detail: 'cross-SID root claim and shared arbitration not verified' },
            { id: 'legacy-common-admission', detail: 'isolated same-SID fresh and explicitly drained populated roots support frozen batches, same-batch shared projects, and explicit frozen cross-batch shared joins; after the bridge exits this Host process seals the enrolled ledger and monitor identity, so a worker that ignores ownership file names cannot replace them or execute; once the Host process releases that lock and the ownership files are removed, a restored schema 6 root executes again, and that post-exit rollback stays open without the fixed coordination store; a planned rollback closes new admission, keeps a held resource reservation referenced by a recovery-required intent, does not enter rollback-commit-intent while a legacy attempt is unsettled, rereads that same intent after the preparing host exits, freezes each held reservation by root, physical identity and fencing token including the data-root rootClaim, refuses a changed token without rewriting the record, repeats recover without reviving the execution claim, and does not restore the ledger' },
            { id: 'public-start', detail: 'public start refused execution', exitCode: start.exitCode },
        ];
        result.state = 'blocked';
        result.error = 'Host acceptance blocked; isolated evidence does not establish public execution';
    } catch (error) {
        result.error = child.error?.message ?? error.message;
    }
    return result;
}
