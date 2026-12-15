import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { tmpdir } from 'node:os';
import { parseArgs } from 'node:util';
import { proposedOutput } from './platform-build.mjs';

// F06 isolated foundation. The complete host suite stays unavailable until shared
// execution admission, terminal receipts and root drain have their own evidence.
const root = realpathSync.native(fileURLToPath(new URL('../../', import.meta.url)));
const requiredTests = [
    'F06 first apply requires the exact accepted plan before observation or effects',
    'F06 first apply stages and hands off once without claiming service readiness',
    'F06 first apply fault at every boundary stops effects and preserves query only replay',
    'F06 first apply reads every original phase without creating restarting or repairing',
    'F06 first apply refuses conflicting original identity and frozen plan without writes',
    'F06 first apply unavailable original never falls through to fresh creation',
    'F06 first apply SCM refusal retains original stage and prevents handoff or start',
    'F06 first apply failed or uncertain startup stays nonready and never retries',
    'F06 first apply cleanup faults cannot report success or hide the original failed step',
    'F06 first apply cancellation after an effect remains recovery required with no replay',
    'F06 first apply fatal memory fault propagates after cleanup without replacement',
    'F06 fixed first apply rejects synthetic paths without reaching machine creation',
    'F06 command boundary preserves normal exits without extra diagnostics',
    'F06 command boundary contains ordinary faults without disclosure or replay',
    'F06 command boundary preserves known recovery refusal without raw details',
    'F06 command boundary broken diagnostics never retries the command',
    'F06 command boundary propagates fatal memory faults after cleanup',
    'F06 service start lease requires sealed native custody and original handoff',
    'F06 service start uses original created handle after verified handoff without declaring readiness',
    'F06 service start refuses unpublished handoff or changed payload before SCM and consumes custody',
    'F06 service start rejects changed stopped configuration before its only native attempt',
    'F06 service start preserves native errors and never retries or adopts an already running service',
    'F06 service start treats backend exceptions as unknown and keeps the original operation closed',
    'F06 concurrent service start callers issue exactly one SCM request',
    'F06 abandoned service startup closes retained payload and SCM handle without start or delete',
    'F06 created service start rejects direct calls outside active startup custody',
    'F06 service start refuses lost administrator context or new thread impersonation before SCM',
    'F06 coordinator service can query itself without SCM mutation rights',
    'F06 coordinator proof rejects changed fixed SCM configuration before process inspection',
    'F06 coordinator service query descriptor refuses additional rights principals and inheritance',
    'F06 coordinator embeds exact protocol schemas without loose runtime files',
    'F06 provisioning receipt distinguishes payload manifest and executable digests',
    'F06 service dispatcher refuses SCM connection failure without console activation',
    'F06 service dispatcher refuses handler registration failure before activation',
    'F06 service dispatcher retains activation until stop and disposes before stopped',
    'F06 service dispatcher initialization failure stops with service specific error',
    'F06 service dispatcher status publication failure cannot activate authority',
    'F06 service dispatcher concurrent stop waits for in flight activation before disposal',
    'F06 service dispatcher cancelled initializer stops without initialization failure',
    'F06 service dispatcher stop during running publication prevents activation',
    'F06 service dispatcher interrogate reports current status without lifecycle regression',
    'F06 service dispatcher idle identity failure tears down before stopped',
    'F06 service dispatcher teardown failure remains nonzero and stopped is not retried',
    'F06 service dispatcher native boundary failures never escape callbacks',
    'F06 service dispatcher failed final status is attempted once after owned teardown',
    'F06 authority status requires verified store and native SCM absence',
    'F06 authority status rejects incomplete absence and foreign service observations',
    'F06 authority status retains recovery for one-sided fixed resources',
    'F06 authority status redacts records when trust operation or physical identity fails',
    'F06 authority status exposes the original phase without leaking frozen private paths',
    'F06 authority status preserves a receipt without treating it as current service health',
    'F06 authority status reports configured progress and rejects changed SCM policy',
    'F06 authority status rejects noncanonical operation IDs before native observation',
    'F06 authority status refuses interleaved fixed resource changes before reporting absence',
    'F06 authority status observes native absent fixed resources without writes',
    'F06 service discovery exposes only verified descriptor and process evidence',
    'F06 service discovery withholds every descriptor until status is verified',
    'F06 service discovery rejects mismatched descriptor and process evidence',
    'F06 service discovery rejects a noncanonical operation ID',
    'F06 root claim rejects malformed options before discovery or root mutation',
    'F06 root claim refuses unavailable discovery without touching the root',
    'F06 root claim does not treat a provisioned state as ready discovery',
    'F06 root claim publishes only after isolated service admission',
    'F06 root claim rejects discovery for another operation before touching the root',
    'F06 first provisioning publish contains intent and never an isolated empty authority',
    'F06 first provisioning writer rejects root and resource admission without publication',
    'F06 first provisioning invalid frozen input leaves no lock or authority record',
    'F06 first provisioning collision retains created directory and unknown bytes',
    'F06 first provisioning prelock verifier fault retains empty directory and closes lease',
    'F06 first provisioning prepublication verifier fault retains original lock and refuses recreation',
    'F06 first provisioning out of memory propagates after original handle cleanup',
    'F06 provisioning directory postcreate memory fault retains bytes and releases its handle',
    'F06 explicit provisioning parent transfer closes the whole original lease chain',
    'F06 fixed provisioning refuses a real nonadministrator before any machine write',
    'F06 fixed provisioning refuses an actual thread token without machine writes',
    'F06 provisioned record parsing revalidates final payload stage against the frozen plan',
    'F06 synthetic provisioned receipt remains bound to the original service writer and handoff',
    'F06 step2 prepare keeps Node suspended inside every supplied Job',
    'F06 step2 Resume preserves Unicode argv and cwd and is single use',
    'F06 step2 AbortBeforeResume has zero effects and rejects later Resume',
    'F06 step2 Dispose before Resume aborts only the suspended fixture',
    'F06 step2 mismatched executable digest refuses process creation',
    'F06 step2 missing Jobs and relative launch paths refuse execution',
    'F06 step2 losing a supplied Job before Resume aborts the suspended child',
    'F06 step2 AbortBeforeResume cannot stop an already resumed child',
    'F06 step2 Dispose after Resume leaves the owned process running',
    'F06 step2 stopping one Job drains its descendants and preserves another tree',
    'F06 step2 harness crash drains Node descendants and preserves another tree',
];
const requiredOwnershipTests = [
    'F06 authenticated user-Host workspace bootstrap binds, refuses bad input, and drains only the owned writer',
    'F06 session control disconnect releases the runtime without joining its own handler',
    'F06 root drain persists original operation and freezes exact claims without stopping writer',
    'F06 root drain rejects identity and operation collisions while other roots remain available',
    'F06 root drain owner publication failure preserves barrier and original control',
    'F06 root drain intent publication failure preserves barrier and original control',
    'F06 root drain lost reply queries the original intent without repeating begin',
    'F06 root drain recovery reads the original intent and refuses reopening or corrupt records',
    'F06 root drain preflights record capacity before closing admission',
    'F06 root drain authenticates the actual Node peer and rejects altered or oversized requests',
    'F06 root child stop preserves the writer and replays one authoritative receipt',
    'F06 root child stop refuses foreign tuples without mutation or writer stop',
    'F06 root child stop publication failure preserves the original record and fails closed',
    'F06 root child stop keeps a registered claim without a live handle unresolved',
    'F06 root child stop recovery refuses an invalid persisted process error unchanged',
    'F06 ownership actual process token and boot identities reject forged evidence',
    'F06 ownership directory aliases retain one physical identity and exclusive lock',
    'F06 ownership hardlinked metadata and traversal cannot alter an external sentinel',
    'F06 ownership two processes racing one coordinator have exactly one winner',
    'F06 ownership two roots share one authority and retain distinct starting owners',
    'F06 ownership root path alias returns the existing owner without rewriting claims',
    'F06 ownership different coordinators cannot claim one live physical root',
    'F06 ownership abrupt starting owner exit retains records and requires recovery',
    'F06 explicit empty authority rollover requires original exit and unchanged bytes',
    'F06 root intent before machine claim blocks empty authority rollover',
    'F06 ownership crash after persisted root claim preserves intent and blocks takeover',
    'F06 ownership malformed and future root metadata remains unchanged on refusal',
    'F06 ownership malformed and future authority records are never reset',
    'F06 ownership every stale binding dimension is refused without metadata changes',
    'F06 ownership disposal closes admission while durable claims still require recovery',
    'F06 missing machine record with existing lock cannot reset occupancy',
    'F06 ownership incompatible persistent product versions refuse startup unchanged',
    'F06 ownership authenticated pipe describes the actual OS peer without mutation',
    'F06 ownership pipe refuses wrong PID digest authority epoch and endpoint',
    'F06 ownership pipe rejects an unauthorized OS client without descriptor disclosure',
    'F06 ownership an unresponsive actual pipe peer fails within the caller deadline',
    'F06 workspace Journal reconciles real terminal disconnect without writing the same input twice',
    'F06 device and DUT exclusions arbitrate with slots and projects without partial admission',
    'F06 ConPTY reports a native partial write and freezes the original writer',
    'F06 terminal preparation respects root drain and failed claim publication',
    'F06 Host crash drains the registered Node tree without releasing durable claims',
    'F06 Host crash drains the ConPTY tree including a detached descendant',
    'F06 device submission checks both fences and live generations before dispatch',
    'F06 device settlement retains incomplete batches and fences late submissions',
    'F06 fixed discovery ignores user-controlled environment and does not initialize an alternate root',
    'F06 fixed ACL accepts bounded coordinator rights and refuses broader or inherited writers',
    'F06 fixed discovery rejects ordinary user-owned coordination storage without changing bytes',
    'F06 fixed discovery refuses a real junction accepted by root discovery',
    'F06 ownership sixteen public slots arbitrate two claimed roots with durable replay and conflict',
    'F06 ownership shared project alias denies across roots without consuming a slot',
    'F06 ownership two roots reserve one physical volume without allocating fixture bytes',
    'F06 ownership root drain fences new holds and preserves other roots and original claims',
    'F06 Host observes an exact legacy drain without contacting a wrong peer',
    'F06 legacy fence retains authenticated replies without conflating drain',
    'F06 legacy common admission owns actual process lifecycle and shared resources',
    'F06 legacy lost resume reply queries the original attempt without replay',
    'F06 legacy ledger publication failure retains original Host resource claims',
    'F06 legacy root drain fences resume while retaining stop control',
    'F06 legacy stop publication failure drains only its tree and retains claims',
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
    'F06 legacy batch members hold distinct machine slots under one root',
    'F06 cross-batch catalog validates frozen content and protocol versions',
    'F06 explicit shared joins reject invalid provenance capacity and drain unchanged',
    'F06 three legacy batches share the original project and reconcile a lost join reply',
    'F06 enrolled legacy cross-batch joins preserve history and original custody',
    'F06 cross-batch projection failure retains every joined claim before execution',
    'F06 legacy shared batch holds one physical project claim',
    'F06 legacy batch capacity rejection preserves every original machine byte',
    'F06 legacy independent batch owns separate suspended Jobs and per-member resumes',
    'F06 legacy shared batch releases its physical project only after the last member',
    'F06 legacy batch lost member resume reply reconciles without duplicate execution',
    'F06 legacy batch old ledger failure retains the complete Host reservation',
    'F06 legacy shared batch last stop failure drains without releasing unknown claims',
    'F06 legacy root drain fences every batch resume and preserves targeted stop',
    'F06 legacy shared project remains held for an uncreated batch sibling',
    'F06 fixed metadata trust checks the actual file owner and independent writers',
    'F06 authority plan observes native relative leaf absence without writes',
    'F06 authority plan observes present identity and descriptor without writes',
    'F06 authority plan observation leases reject writers without creating files',
    'F06 authority plan does not report a denied-access descriptor as absent',
    'F06 authority plan refuses reparse leaves and ancestors as unavailable',
    'F06 authority plan refuses file leaves and unnormalized paths as unavailable',
    'F06 authority plan ignores environment spoofing and writes no alternate store',
    'F06 SCM absence access denial deletion and unavailable remain distinct',
    'F06 SCM configuration freezes exact account image arguments and dependencies',
    'F06 SCM configuration rejects external pointers and truncated native buffers',
    'F06 SCM configuration rejects unterminated strings and dependencies',
    'F06 SCM process status preserves stopped running and transient native evidence',
    'F06 SCM descriptor binds owner group and exact DACL bytes',
    'F06 SCM partial query failure retains observed configuration without readiness',
    'F06 SCM real fixed service probe reads only and ignores alternate roots',
    'F06 payload observation reports missing payload as incomplete',
    'F06 payload observation inspects an explicitly synthetic self-contained closure',
    'F06 payload observation rejects manifest traversal and Windows path collisions',
    'F06 payload observation rejects unlisted files and altered manifest hashes',
    'F06 payload observation rejects nested required runtime components',
    'F06 payload observation rejects truncated and malformed AMD64 PE images',
    'F06 payload observation closes win-x64 runtimeTargets asset paths',
    'F06 payload observation keeps raw and canonical manifest digests distinct',
    'F06 authority plan binds verified absence and fixed machine policy',
    'F06 authority plan refuses incomplete ancestor and descriptor evidence',
    'F06 authority plan requires recovery for an existing unbound store or service',
    'F06 authority plan blocks missing target closure and non-provision actions',
    'F06 authority plan rejects arbitrary actions and unverified caller identities',
    'F06 authority plan digest binds every frozen precondition and policy',
    'F06 decommission plan freezes the original record and blocks on live inventory',
    'F06 decommission plan refuses an unreadable original record without inventing inventory',
    'F06 repair plan continues only a stopped original provisioning phase',
    'F06 repair apply refuses a plan that does not bind the original operation',
    'F06 service-upgrade plan binds old and target payload without claiming apply',
    'F06 lifecycle inventory reads the provisioned record without mutation',
    'F06 provisioning intent stays in original authority record and is idempotent',
    'F06 provisioning rejects changed requests and blocks root and resource admission',
    'F06 provisioning refuses prior root admission and held resources without rewriting',
    'F06 provisioning handoff preserves original identity and stable request digest',
    'F06 provisioning inspection is stable and rejects mismatched request identity',
    'F06 provisioning inspection rejects deleted or replaced coordination lock identities',
    'F06 provisioning child exit retains intent-recorded and refuses open or empty recovery',
    'F06 provisioning child exit retains payload-staging-intent and refuses open or empty recovery',
    'F06 provisioning child exit retains payload-staged and refuses open or empty recovery',
    'F06 provisioning child exit retains scm-create-intent and refuses open or empty recovery',
    'F06 provisioning child exit retains service-configured and refuses open or empty recovery',
    'F06 provisioning child exit retains handoff-pending and refuses open or empty recovery',
    'F06 provisioning persists monotonic payload and SCM checkpoints in original authority record',
    'F06 provisioning stage transitions reject wrong operation plan replay and malformed receipt unchanged',
    'F06 provisioning reads prior v1 intents without rewriting or ordinary recovery',
    'F06 provisioning rejects tampered phase revision nonce plan store lock and v14 records',
    'F06 provisioning resume continues original intent-recorded record after original writer exit',
    'F06 provisioning resume continues original payload-staging-intent record after original writer exit',
    'F06 provisioning resume refuses a live writer, another plan or operation, and post-handoff records',
    'F06 stored payload revalidation re-proves the original staged closure and refuses drift',
    'F06 apply and resume entry validation never touches machine state',
    'F06 bootstrap requires consent, an accepted digest and a reviewable plan before any elevation',
    'F06 bootstrap refuses elevated and non-interactive sessions without observing or launching',
    'F06 bootstrap pins the plan bytes and launches the fixed helper exactly once',
    'F06 bootstrap maps UAC denial and helper failure without replay',
    'F06 bootstrap refuses an unpackaged entry without requesting elevation',
    'F06 provisioning creator fixes protected administrator owner group and service metadata rights',
    'F06 provisioning creator refuses descriptor owner group protection and ordinary writer drift',
    'F06 provisioning retained parent creates expected absent leaf with original physical identity only',
    'F06 provisioning creator rejects unsafe leaf names and nonservice SID without side effects',
    'F06 provisioning creator directory collision preserves original bytes ACL and identity',
    'F06 provisioning creator file collision preserves original bytes and ACL',
    'F06 provisioning creator junction collision preserves target bytes ACL and reparse point',
    'F06 provisioning concurrent retained parent creators elect one FILE_CREATE winner',
    'F06 provisioning postcreate verification fault retains original directory bytes and ACL',
    'F06 coordinator process proof factory accepts no synthetic identity input',
    'F06 service handoff requires the sealed OS proof type',
    'F06 service handoff requires the sealed OS proof type',
    'F06 fixed coordinator process proof uses only the read-only SCM observation',
    'F06 coordinator process proof binds executable hash to exact manifest entry',
    'F06 SCM install uses fixed service configuration and quoted digest image path',
    'F06 SCM install rejects digest and image path injection',
    'F06 SCM install gates handoff on flushed intent registration and lock release',
    'F06 SCM install maps absence deletion existing and access errors without repairing services',
    'F06 SCM writer creates fixed stopped service in protected configuration order',
    'F06 SCM writer preserves existing and marked-for-delete services without repair',
    'F06 SCM writer reports partial registration for same-operation recovery without deleting',
    'F06 SCM writer rejects non-Windows and nonadministrator callers before mutation',
    'F06 SCM writer maps create access denial before creating any service',
    'F06 SCM writer rejects invalid digest before touching SCM',
    'F06 SCM writer rejects existing thread impersonation before every SCM mutation',
    'F06 SCM writer readback rejects changed display name load group or dependencies',
    'F06 SCM registration proof retains exact handle verifies drift and disposes without serialization',
    'F06 payload proof permits read execute rights and refuses each mutation right',
    'F06 payload staging policy grants the service no payload mutation rights',
    'F06 payload staging copies exact synthetic closure and returns operation-bound physical receipt',
    'F06 payload staging collision preserves existing bin bytes and ACL',
    'F06 retained payload stage proof pins bytes until disposal and cannot claim native fixture trust',
    'F06 payload staging interrupted copy retains original target and never publishes manifest',
    'F06 payload staging pins source handles and refuses source closure mutation',
    'F06 payload staging rejects unsafe manifest paths altered hashes and unlisted source files',
    'F07 writer stop refuses until a complete child receipt is persisted',
    'F07 writer stop records exit evidence and replays one authoritative receipt',
    'F07 writer stop publication failure preserves the original record and fails closed',
    'F07 writer stop refuses foreign tuples without mutation',
    'F07 writer stop recovery refuses an invalid persisted writer stop unchanged',
    'F07 writer stop authenticated transport rejects altered tuples without mutation',
    'F07 stopped bootstrap writer leaves the durable receipt to surviving Host inspection',
];
const requiredCredentialTests = [
    'credential create persists DPAPI-protected metadata and secret',
    'credential rotation advances only secret version and rejects stale binding',
    'credential revocation deletes secrets and remains idempotent',
    'credential validation and missing IDs return stable error codes',
    'credential metadata and secret corruption fail closed',
    'credential metadata ID must match its filename and default path is local',
    'credential secret ciphertext is bound to its record',
    'credential store serializes cross-instance mutations',
];
const hash = path => createHash('sha256').update(readFileSync(path)).digest('hex');
const canonicalTextHash = path => createHash('sha256').update(readFileSync(path, 'utf8').replaceAll('\r\n', '\n')).digest('hex');
const json = path => JSON.parse(readFileSync(path, 'utf8'));
const { values } = parseArgs({ options: { artifacts: { type: 'string' }, ownership: { type: 'boolean', default: false } } });
if (values.ownership) requiredTests.push(...requiredOwnershipTests);
if (!values.artifacts) throw new Error('Supply --artifacts with a new evidence directory');
const output = proposedOutput(values.artifacts);
mkdirSync(output, { recursive: true });
const stage = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-host-foundation-'));
const scratch = join(stage, 'AgentLauncher-tests-native-fixture');
const pin = json(join(root, 'runtime/dotnet-host.json'));
const nodePin = json(join(root, 'runtime/dependencies.json')).node;
const legacySdk = join(process.env.ProgramFiles, 'dotnet/dotnet.exe');
const hostSdk = join(root, 'artifacts/toolchains', `dotnet-${pin.sdkVersion}`, 'dotnet.exe');
const report = { schemaVersion: 1, packetId: 'F06', steps: values.ownership ? [2, 3, 4, 6, 7, '3a'] : [2],
    scope: values.ownership ? 'isolated-process-ownership-read-only-authority-plan-and-store-creation-primitive' : 'host-compilation-and-process-primitives',
    state: 'running', exitCode: 1, checks: [], inputsSha256: null, outputs: [],
    inputChanges: [],
    fullHostSuitePassed: false, authorityReady: false, error: null };
const save = () => writeFileSync(join(output, 'host-foundation-report.json'), JSON.stringify(report, null, 2) + '\n');
const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, SystemDrive: process.env.SystemDrive,
    ProgramFiles: process.env.ProgramFiles, 'ProgramFiles(x86)': process.env['ProgramFiles(x86)'], ProgramW6432: process.env.ProgramW6432,
    ComSpec: process.env.ComSpec, ProgramData: stage, ALLUSERSPROFILE: stage, USERPROFILE: stage,
    APPDATA: stage, LOCALAPPDATA: stage, TEMP: stage, TMP: stage,
    PATH: dirname(process.execPath) + ';' + join(process.env.SystemRoot, 'System32'),
    DOTNET_CLI_HOME: stage, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1',
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: 'false', DOTNET_NOLOGO: '1', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE: '1',
    MSBUILDDISABLENODEREUSE: '1', PI_CODING_AGENT_DIR: join(stage, 'pi') };

function files(directory, excludedDirectories = ['bin', 'obj']) {
    const result = [];
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
        const path = join(directory, entry.name);
        if (entry.isDirectory()) {
            if (excludedDirectories.includes(entry.name)) continue;
            result.push(...files(path, excludedDirectories));
        }
        else if (entry.isFile()) result.push(path);
        else throw new Error('Linked or non-regular build input: ' + path);
    }
    return result;
}

function inputs() {
    const paths = ['src/AgentLauncher.Core', 'src/AgentLauncher.Windows', 'src/AgentLauncher.Host', 'tests/AgentLauncher.Host.Tests',
        'packages/contracts', 'packages/workspace-service', 'packages/agent-runtime', 'packages/linux-executor/src']
        .flatMap(path => files(join(root, path), ['bin', 'obj', 'NuGet']));
    if (values.ownership) paths.push(...files(join(root, 'src/AgentLauncher.Worker'), ['bin', 'obj', 'NuGet']));
    paths.push(...['Directory.Build.props', 'runtime/dotnet-host.json', 'runtime/dependencies.json', 'runtime/product.json',
        'tests/platform/host/workspace-terminal-fixture.ts',
        'scripts/lib/platform-host-foundation.mjs', 'scripts/lib/workspace-runtime.mjs', 'scripts/lib/platform-build.mjs'].map(path => join(root, path)));
    return paths.sort().map(path => ({ path: path.slice(root.length + 1).replaceAll('\\', '/'), sha256: hash(path) }));
}

function preserveNativeEvidence() {
    if (!existsSync(scratch)) return;
    mkdirSync(join(output, 'native-evidence'), { recursive: true });
    for (const source of files(scratch)) {
        const target = join(output, 'native-evidence', source.slice(scratch.length + 1));
        mkdirSync(dirname(target), { recursive: true });
        copyFileSync(source, target);
    }
    report.nativeEvidence = files(join(output, 'native-evidence'))
        .map(path => ({ path: path.slice(output.length + 1).replaceAll('\\', '/'), sha256: hash(path) }));
}

function run(name, executable, argv, cwd, verify = () => null, expectedExitCode = 0, timeout = 180_000) {
    const child = spawnSync(executable, argv, { cwd, env, windowsHide: true, encoding: 'utf8', timeout, maxBuffer: 8 * 1024 * 1024 });
    writeFileSync(join(output, name + '.stdout.log'), child.stdout ?? '', { flag: 'wx' });
    writeFileSync(join(output, name + '.stderr.log'), child.stderr ?? '', { flag: 'wx' });
    const check = { name, exitCode: child.status, expectedExitCode, state: 'failed', result: null,
        command: { executable, executableSha256: hash(executable), argv, cwd }, error: null,
        stdout: { path: name + '.stdout.log', sha256: hash(join(output, name + '.stdout.log')) },
        stderr: { path: name + '.stderr.log', sha256: hash(join(output, name + '.stderr.log')) } };
    report.checks.push(check);
    try {
        if (child.error) throw child.error;
        if (child.status !== expectedExitCode) throw new Error(`${name} exited ${child.status}; expected ${expectedExitCode}`);
        check.result = verify(child.stdout ?? '');
        check.state = 'passed';
    } catch (error) { check.error = error.message; throw error; }
    finally { save(); }
}

try {
    if (process.versions.node !== nodePin.version || hash(process.execPath) !== nodePin.executableSha256) throw new Error('Pinned Node is required');
    if (realpathSync.native(hostSdk) !== resolve(hostSdk) || hash(hostSdk) !== pin.executableSha256) throw new Error('Pinned independent Host SDK is required');
    const frozen = inputs();
    const frozenCanonical = new Map(frozen.map(input => [input.path, canonicalTextHash(join(root, input.path))]));
    writeFileSync(join(output, 'inputs.json'), JSON.stringify(frozen, null, 2) + '\n', { flag: 'wx' });
    report.inputsSha256 = hash(join(output, 'inputs.json'));
    const legacyStage = join(stage, 'sdk8');
    const hostStage = join(stage, 'sdk10');
    mkdirSync(legacyStage); mkdirSync(hostStage);
    for (const [directory, version] of [[legacyStage, pin.legacySdkVersion], [hostStage, pin.sdkVersion]]) {
        writeFileSync(join(directory, 'global.json'), JSON.stringify({ sdk: { version, rollForward: 'disable' } }));
    }
    run('legacy-sdk-version', legacySdk, ['--version'], legacyStage, text => {
        if (text.trim() !== pin.legacySdkVersion) throw new Error('Legacy SDK version mismatch');
        return text.trim();
    });
    run('host-sdk-version', hostSdk, ['--version'], hostStage, text => {
        if (text.trim() !== pin.sdkVersion) throw new Error('Host SDK version mismatch');
        return text.trim();
    });
    const nuget = join(stage, 'NuGet.Config');
    writeFileSync(nuget, '<configuration><packageSources><clear /></packageSources></configuration>');
    const legacyOutput = join(output, 'legacy');
    const hostOutput = join(output, 'host');
    const flags = ['-m:1', '--nologo', '--configuration', 'Release', '-p:RestoreConfigFile=' + nuget,
        '-p:UseSharedCompilation=false', '-nodeReuse:false'];
    run('legacy-compile', legacySdk, ['build', join(root, 'src/AgentLauncher.Windows/AgentLauncher.Windows.csproj'), ...flags,
        '--artifacts-path', join(stage, 'build8'), '--output', legacyOutput], legacyStage);
    const legacyFixtureOutput = join(output, 'legacy-worker-fixture');
    if (values.ownership) run('legacy-worker-fixture-compile', legacySdk, ['build',
        join(root, 'src/AgentLauncher.Worker/AgentLauncher.Worker.csproj'), ...flags, '-p:DefineConstants=INTEGRATION_TESTS',
        '--artifacts-path', join(stage, 'build8-fixture'), '--output', legacyFixtureOutput], legacyStage);
    run('host-compile', hostSdk, ['build', join(root, 'tests/AgentLauncher.Host.Tests/AgentLauncher.Host.Tests.csproj'), ...flags,
        '--artifacts-path', join(stage, 'build10'), '--output', hostOutput, '-p:ChipDeckLegacyOutput=' + legacyOutput], hostStage);
    const host = join(hostOutput, 'AgentLauncher.Host.dll');
    const runtime = json(join(hostOutput, 'AgentLauncher.Host.runtimeconfig.json')).runtimeOptions;
    if (runtime.framework?.name !== 'Microsoft.NETCore.App' || runtime.framework.version !== pin.runtimeVersion ||
        runtime.rollForward !== 'Disable' || runtime.frameworks ||
        files(hostOutput).some(path => /(?:PresentationFramework|PresentationCore|WindowsBase|System\.Xaml)\.dll$/i.test(path)))
        throw new Error('Host must use only the pinned console runtime without WPF');
    report.runtime = runtime;
    run('host-local-executor', process.execPath, [join(root, 'tests/AgentLauncher.Host.Tests/run-local-executor.mjs'),
        join(hostOutput, 'AgentLauncher.Host.Tests.dll')], hostStage, text => {
        const result = JSON.parse(text);
        const transfer = result.transfer;
        if (!transfer?.passed || result.failed !== 0 || result.passed !== result.total ||
            transfer.evidence?.bytes !== 1179653 || transfer.evidence.sha256 !== '5482f3bf328c2c5f35bb2c09e5ab9cb969b67a9da9081e584c9bd47a712d4dce')
            throw new Error('Missing or incorrect local executor transfer evidence');
        return result;
    });
    run('host-version', hostSdk, [host, '--version'], hostStage, text => {
        const product = json(join(root, 'runtime/product.json'));
        if (!text.includes(product.version)) throw new Error('Host version differs from product identity');
        return text.trim();
    });
    run('host-diagnostics', hostSdk, [host, '--diagnostics'], hostStage, text => {
        const value = JSON.parse(text);
        if (value.authorityReady !== false || value.executionAvailable !== false || value.state !== 'not-ready')
            throw new Error('Foundation must not publish an executable authority');
        return value;
    });
    run('authority-plan-readonly', hostSdk, [host, 'authority', 'plan'], hostStage, text => {
        const value = JSON.parse(text);
        if (value.schemaVersion !== 1 || value.plan?.action !== 'provision' || value.plan?.state !== 'blocked' ||
            value.authorityReady !== false || value.executionAvailable !== false || !/^[0-9a-f]{64}$/.test(value.planDigest) ||
            !value.plan.blockers.some(item => item.code === 'EvidenceIncomplete' && item.subject === 'target-payload' && item.detail.includes('absent')) ||
            existsSync(join(hostOutput, 'coordinator-payload')))
            throw new Error('authority plan did not report the missing fixed payload as a read-only blocker');
        return value;
    }, 4);
    run('host-launch-unavailable', hostSdk, [host, 'start'], hostStage, () => null, 4);
    run('authority-service-reject-console', hostSdk, [host, 'authority', 'serve'], hostStage, () => null, 20);
    run('authority-status-readonly-absent', hostSdk,
        [host, 'authority', 'status', '--operation-id', '680ea654-c404-44d5-a9e3-aed3c8ccf6fb'], hostStage, text => {
            const value = JSON.parse(text);
            if (value.state !== 'not-provisioned' || value.provisioning !== null || value.provisionedReceipt !== null ||
                value.authorityReady !== false || value.executionAvailable !== false)
                throw new Error('authority status did not report the absent fixed machine state without readiness');
            return value;
        });
    run('authority-status-invalid-operation', hostSdk, [host, 'authority', 'status', '--operation-id', 'invalid'], hostStage, () => null, 2);
    run('authority-discover-readonly-absent', hostSdk,
        [host, 'authority', 'discover', '--operation-id', '680ea654-c404-44d5-a9e3-aed3c8ccf6fb'], hostStage, text => {
            const value = JSON.parse(text);
            if (value.state !== 'not-provisioned' || value.authority !== null || value.server !== null ||
                value.authorityReady !== false || value.executionAvailable !== false)
                throw new Error('authority discover published service evidence without a verified live service');
            return value;
        }, 4);
    run('authority-discover-invalid-operation', hostSdk, [host, 'authority', 'discover', '--operation-id', 'invalid'], hostStage, () => null, 2);
    run('authority-discover-reject-path', hostSdk, [host, 'authority', 'discover', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--path', scratch], hostStage, () => null, 2);
    const claimRoot = join(stage, 'claim-root');
    mkdirSync(claimRoot);
    run('claim-root-reject-unknown', hostSdk, [host, 'authority', 'claim-root', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--root', claimRoot, '--accept-root', '--path', scratch], hostStage,
        () => null, 2);
    run('claim-root-invalid-operation', hostSdk, [host, 'authority', 'claim-root', '--operation-id', 'invalid',
        '--root', claimRoot, '--accept-root'], hostStage, () => null, 2);
    run('claim-root-relative-root', hostSdk, [host, 'authority', 'claim-root', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--root', 'relative-root', '--accept-root'], hostStage,
        () => null, 2);
    run('claim-root-missing-root', hostSdk, [host, 'authority', 'claim-root', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--accept-root'], hostStage, () => null, 2);
    run('claim-root-consent-required', hostSdk, [host, 'authority', 'claim-root', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--root', claimRoot], hostStage, () => null, 2);
    run('claim-root-refuse-unavailable-discovery', hostSdk, [host, 'authority', 'claim-root', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--root', claimRoot, '--accept-root'], hostStage, text => {
            const value = JSON.parse(text);
            if (value.authorityReady !== false || value.executionAvailable !== false ||
                value.authority !== null || value.server !== null || readdirSync(claimRoot).length !== 0)
                throw new Error('claim-root did not refuse unavailable discovery without touching the root');
            return value;
        }, 4);
    run('authority-repair-missing-plan', hostSdk, [host, 'authority', 'repair', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--plan-digest', 'a'.repeat(64), '--accept-plan'], hostStage, () => null, 2);
    run('authority-repair-missing-consent', hostSdk, [host, 'authority', 'repair', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--plan', join(stage, 'missing-repair-plan.json'),
        '--plan-digest', 'a'.repeat(64)], hostStage, () => null, 2);
    run('root-drain-status-readonly-absent', hostSdk,
        [host, 'authority', 'root-drain', 'status', '--operation-id', '680ea654-c404-44d5-a9e3-aed3c8ccf6fb'], hostStage, text => {
            const value = JSON.parse(text);
            if (!['unavailable', 'absent'].includes(value.state) || value.writerStop !== null || value.childStop !== null)
                throw new Error('root-drain status returned a receipt for an operation it did not durable own');
            return value;
        }, 4);
    run('root-drain-status-invalid-operation', hostSdk,
        [host, 'authority', 'root-drain', 'status', '--operation-id', 'invalid'], hostStage, () => null, 2);
    run('root-drain-status-reject-path', hostSdk, [host, 'authority', 'root-drain', 'status', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--path', scratch], hostStage, () => null, 2);
    run('authority-service-reject-path', hostSdk, [host, 'authority', 'serve', '--path', scratch], hostStage, () => null, 2);
    run('authority-status-reject-path', hostSdk, [host, 'authority', 'status', '--operation-id',
        '680ea654-c404-44d5-a9e3-aed3c8ccf6fb', '--path', scratch], hostStage, () => null, 2);
    run('host-invalid-command', hostSdk, [host, 'unknown-command'], hostStage, () => null, 2);
    run('host-invalid-arguments', hostSdk, [host, 'start', '--invalid'], hostStage, () => null, 2);
    run('authority-plan-reject-path', hostSdk, [host, 'authority', 'plan', '--path', scratch], hostStage, () => null, 2);
    run('authority-plan-reject-service', hostSdk, [host, 'authority', 'plan', '--service', 'alternate'], hostStage, () => null, 2);
    run('authority-plan-reject-action', hostSdk, [host, 'authority', 'plan', '--action', 'run-command'], hostStage, () => null, 2);
    run('bootstrap-reject-unknown', hostSdk, [host, 'bootstrap', 'provision', '--unknown-option'], hostStage, () => null, 2);
    run('bootstrap-invalid-operation-id', hostSdk, [host, 'bootstrap', 'provision', '--accept-machine-plan',
        '--plan-digest', 'a'.repeat(64), '--operation-id', 'invalid'], hostStage, () => null, 2);
    run('bootstrap-consent-required', hostSdk, [host, 'bootstrap', 'provision', '--plan-digest', 'a'.repeat(64)], hostStage, text => {
        const value = JSON.parse(text);
        if (value.schemaVersion !== 1 || value.state !== 'machine-provisioning-required' || value.error !== 'ConsentRequired' ||
            value.helperExitCode !== null)
            throw new Error('bootstrap without consent did not refuse before observation or elevation');
        return value;
    }, 11);
    mkdirSync(scratch);
    const nativeArgs = [join(hostOutput, 'AgentLauncher.Host.Tests.dll'), '--node', process.execPath, '--scratch', scratch];
    if (values.ownership) {
        const workspace = join(stage, 'workspace-runtime');
        const manifest = join(workspace, 'workspace-runtime.json');
        const frozenWorkspace = frozen.filter(({ path }) => /^(?:packages\/(?:contracts|workspace-service|agent-runtime)\/(?:package\.json|src\/.+\.ts)|packages\/contracts\/schemas\/.+\.json)$/.test(path));
        for (const { path, sha256 } of frozenWorkspace) {
            const target = join(workspace, path);
            mkdirSync(dirname(target), { recursive: true });
            copyFileSync(join(root, path), target);
            if (hash(target) !== sha256) throw new Error('Workspace runtime input changed: ' + path);
        }
        writeFileSync(manifest, JSON.stringify({ schemaVersion: 1, files: frozenWorkspace }), { flag: 'wx' });
        report.workspaceRuntimeManifestSha256 = hash(manifest);
        nativeArgs.push('--schemas', join(workspace, 'packages/contracts/schemas'), '--workspace-runtime', workspace,
            '--workspace-fixture', join(root, 'tests/platform/host/workspace-terminal-fixture.ts'), report.workspaceRuntimeManifestSha256);
        nativeArgs.push('--legacy-worker', join(legacyFixtureOutput, 'AgentLauncher.Worker.exe'));
    }
    // Real Monitor join and authenticated-pipe scenarios keep growing the ownership suite;
    // it now exceeds 300s on slower machines. Bound only the hang case; compiles stay at 180s.
    run('host-native-tests', hostSdk, nativeArgs, hostStage, text => {
        const summary = JSON.parse(text);
        if (summary.schemaVersion !== 1 || !Number.isSafeInteger(summary.passed) || summary.passed < requiredTests.length || summary.failed !== 0 ||
            summary.skipped !== 0 || summary.setupError !== null || summary.exitCode !== 0 || summary.total !== summary.passed ||
            !Array.isArray(summary.checks) || summary.checks.length !== summary.passed || summary.checks.some(check => check.passed !== true) ||
            new Set(summary.checks.map(check => check.name)).size !== summary.checks.length ||
            requiredTests.some(name => !summary.checks.some(check => check.name === name))) throw new Error('Host foundation tests did not all execute and pass');
        return summary;
    }, 0, 600_000);
    const credentialScratch = join(scratch, 'AgentLauncher-tests-credential');
    mkdirSync(credentialScratch);
    run('host-credential-tests', hostSdk, [join(hostOutput, 'AgentLauncher.Host.Tests.dll'),
        '--credential-service-checks', '--scratch', credentialScratch], hostStage, text => {
        const summary = JSON.parse(text);
        if (summary.schemaVersion !== 1 || summary.total !== requiredCredentialTests.length ||
            summary.passed !== summary.total || summary.failed !== 0 || summary.skipped !== 0 ||
            summary.setupError !== null || summary.exitCode !== 0 || !Array.isArray(summary.checks) ||
            summary.checks.length !== summary.total || summary.checks.some(check => check.passed !== true) ||
            new Set(summary.checks.map(check => check.name)).size !== summary.checks.length ||
            requiredCredentialTests.some(name => !summary.checks.some(check => check.name === name)))
            throw new Error('Host credential tests did not all execute and pass');
        return summary;
    }, 0, 120_000);
    preserveNativeEvidence();
    const current = inputs();
    const beforeByPath = new Map(frozen.map(input => [input.path, input.sha256]));
    const afterByPath = new Map(current.map(input => [input.path, input.sha256]));
    report.inputChanges = [...new Set([...beforeByPath.keys(), ...afterByPath.keys()])].sort().flatMap(path => {
        const beforeSha256 = beforeByPath.get(path) ?? null;
        const afterSha256 = afterByPath.get(path) ?? null;
        return beforeSha256 === afterSha256 ? [] : [{ path, beforeSha256, afterSha256,
            beforeCanonicalSha256: frozenCanonical.get(path) ?? null,
            afterCanonicalSha256: afterSha256 === null ? null : canonicalTextHash(join(root, path)) }];
    });
    if (report.inputChanges.length > 0) throw new Error('Host inputs changed during validation');
    report.inputsSha256 = hash(join(output, 'inputs.json'));
    report.outputs = [legacyOutput, ...(values.ownership ? [legacyFixtureOutput] : []), hostOutput, join(output, 'native-evidence')].flatMap(directory => files(directory))
        .map(path => ({ path: path.slice(output.length + 1).replaceAll('\\', '/'), sha256: hash(path) }));
    report.state = 'passed'; report.exitCode = 0;
} catch (error) { report.error = error.message; report.state = 'failed'; }
finally {
    // This generated directory contains only this run's fixture inputs and build intermediates.
    try {
        if (!report.nativeEvidence) preserveNativeEvidence();
        if (realpathSync.native(stage) !== stage || dirname(stage) !== realpathSync.native(tmpdir())) throw new Error('Unexpected Host scratch identity');
        rmSync(stage, { recursive: true, force: true });
        report.cleanup = { state: 'passed' };
    } catch (error) {
        report.cleanup = { state: 'failed', error: error.message };
        report.state = 'failed'; report.exitCode = 1;
    }
    save();
    console.log(join(output, 'host-foundation-report.json'));
    process.exitCode = report.exitCode;
}
