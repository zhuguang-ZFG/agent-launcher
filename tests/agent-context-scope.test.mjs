import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const spec = 'docs/superpowers/specs/2026-12-05-embedded-agent-workbench-design.md';
const plan = 'docs/superpowers/plans/2026-12-05-pi-agent-platform-development.md';
const acceptance = 'docs/AGENT-PLATFORM-ACCEPTANCE.md';
const foundation = 'docs/superpowers/plans/2026-12-05-flash-foundation.md';
const services = 'docs/superpowers/plans/2026-12-05-flash-services-release.md';
const engineering = 'docs/superpowers/plans/2026-12-05-flash-engineering.md';
const gateRequirements = 'tests/platform/gate-requirements.json';

// Hand-derived sparse fixtures keep expectations independent of live docs and checker logic.
const supportFiles = [
    'docs/development/legacy-wpf.md', 'docs/AGENT-PLATFORM-PARALLEL.md',
    'docs/AGENT-PLATFORM-LEGACY-GAPS.md', 'docs/CHIPDECK-COMMANDS.md',
    'CONTRIBUTING.md', 'docs/development/legacy-readme.md',
    'docs/research/agent-capability-evidence.md', 'docs/INSTALL.md',
    'docs/research/magpie-bridge-reference.md', 'docs/AGENT-PLATFORM-REVIEW.md',
    'docs/product-completion-20261205.md', 'docs/contracts/agent-platform-v1.md',
    'docs/contracts/extension-api-v1.md',
    'docs/superpowers/plans/2026-12-05-embedded-agent-workbench-m1.md',
    ...[
        'chipdeck-brand-commands', 'agent-platform-memory', 'embedded-system-integration',
        'knowledge-maintenance-selection', 'file-dependency-context', 'chipdeck-prompt-system',
        'model-configuration', 'agent-model-bridge', 'github-distribution',
        'local-project-integration', 'agent-modes', 'agent-resource-access',
        'agent-platform-contracts', 'fpga-plc-engineering', 'agent-platform-ui',
        'agent-platform-references', 'agent-platform-data-lifecycle',
        'agent-platform-project-lifecycle', 'commands-build-simulation-performance',
    ].map(name => `docs/superpowers/specs/2026-12-05-${name}.md`),
];
const acceptanceTable = `| ID | 场景/输入 | 必须观察到的结果 |
|---|---|---|
| AP01.01 | 导入 | 结果 |
| AP01.02 | 重开 | 结果 |
| AP03.01 | 编辑 | 结果 |
| AP31.01 | 接入 | 结果 |
| AP32.01 | FPGA | 结果 |
| AP33.01 | PLC | 结果 |`;
const bindingTable = `### 必需场景补充门禁（设计范围，尚未实现）

| AP / owner / suite | 必需 scenario | 场景与判据 |
|---|---|---|
| AP01.01 / F01 / fixture-foundation | fixture-hook-admission | 原准入检查 |
| AP31.01 / S01 / services-S01 | fixture-hook-isolation | 隔离执行 |`;
const fixtureRequirements = {
    schemaVersion: 1,
    fullProduct: { requirements: null, requiredScenarios: [
        { suite: 'fixture-foundation', owner: 'F01', evidencePhase: 'pre-publication', scenarios: { 'AP01.01': ['fixture-hook-admission'] } },
        { suite: 'services-S01', owner: 'S01', evidencePhase: 'pre-publication', scenarios: { 'AP31.01': ['fixture-hook-isolation'] } },
    ] },
};
const featureTable = `| 模块 | 必交付能力 | 验收 ID |
|---|---|---|
| 工程与编辑 | 受管工程 | AP01/AP03 基线 |
| 既有接入 | 受管接入 | AP31 |
| FPGA | 工程 | AP32 |
| PLC | 工程 | AP33 |`;
const stageTable = `| 阶段 | 交付模块 | 主要验收 | 依赖 |
|---|---|---|---|
| P0 | 工程与编辑 | AP01/AP03 基础 | 无 |
| P1 | 接入 | AP31/AP32 | P0 |
| P2 | 扩展与编辑 | AP03/AP33 | P1 |`;
const tables = [
    { name: 'SPEC', file: spec, heading: '## 6. 完整功能范围', table: featureTable,
        row: '| PLC | 工程 | AP33 |', missing: '| PLC | 工程 | AP01 |',
        extra: value => `| 额外 | 说明 | ${value} |` },
    { name: 'PLAN', file: plan, heading: '## 总任务与依赖', table: stageTable,
        row: '| P2 | 扩展与编辑 | AP03/AP33 | P1 |', missing: '| P2 | 扩展与编辑 | AP03 | P1 |',
        extra: value => `| P3 | 说明 | ${value} | P2 |` },
];
const defaults = {
    'AGENTS.md': '[入口](docs/AGENT-PLATFORM-HANDOFF.md)\n[subagent](docs/AGENT-PLATFORM-PARALLEL.md)\n',
    'README.md': '[入口](docs/AGENT-PLATFORM-HANDOFF.md)\n',
    'DESIGN.md': '[入口](docs/AGENT-PLATFORM-HANDOFF.md)\n',
    'docs/README.md': '[入口](AGENT-PLATFORM-HANDOFF.md)\n',
    'docs/AGENT-PLATFORM-EXECUTION.md': '[入口](AGENT-PLATFORM-HANDOFF.md)\n',
    'docs/AGENT-PLATFORM-HANDOFF.md': '# 隔离验收夹具\n',
    [acceptance]: `${acceptanceTable}\n\n${bindingTable}\n`,
    [gateRequirements]: JSON.stringify(fixtureRequirements),
    [spec]: `# Spec\n\n## 6. 完整功能范围\n\n${featureTable}\n\n## 7. 扩展\n`,
    [plan]: `# Plan\n\n## 总任务与依赖\n\n${stageTable}\n\n## P0 / P1：底座和 UI 基准\n`,
    [foundation]: '## F01：工程\n**dependsOn:** 无。\nAP01.01 AP01.02 AP03.01\n1. 验证`fixture-hook-admission`。\n',
    [services]: '## S01：接入\n**dependsOn:** F01。\nAP31.01\n- [ ] 2a. 验证`fixture-hook-isolation`。\n',
    [engineering]: '## E01：领域\n**dependsOn:** S01。\nAP32.01 AP33.01\n',
};

function withFixture(overrides, action) {
    const root = fs.mkdtempSync(path.join(tmpdir(), 'AgentLauncher-tests-agent-scope-'));
    try {
        const documents = { ...Object.fromEntries(supportFiles.map(file => [file, '# 夹具\n'])), ...defaults, ...overrides };
        for (const [file, content] of Object.entries(documents)) {
            const destination = path.join(root, file);
            fs.mkdirSync(path.dirname(destination), { recursive: true });
            fs.writeFileSync(destination, content);
        }
        for (const file of ['scripts/check-agent-context.mjs', 'scripts/lib/agent-plan-dependencies.mjs']) {
            const destination = path.join(root, file);
            fs.mkdirSync(path.dirname(destination), { recursive: true });
            fs.copyFileSync(path.join(repo, file), destination);
        }
        const execute = (args = []) => {
            const result = spawnSync(process.execPath, [path.join(root, 'scripts/check-agent-context.mjs'), ...args],
                { cwd: root, encoding: 'utf8', windowsHide: true, timeout: 15_000 });
            assert.equal(result.error, undefined, `checker must start: ${result.error}`);
            assert.notEqual(result.status, null, `checker must exit normally: ${result.signal}`);
            return result;
        };
        const check = (args = []) => {
            const result = execute(args);
            assert.equal(result.stderr, '', 'fixture must execute the real checker, not fail to load a module');
            return { status: result.status, report: JSON.parse(result.stdout) };
        };
        return action({ root, execute, check });
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
}

function run(overrides = {}) {
    return withFixture(overrides, ({ check }) => check());
}

function expectFailure(result, ...diagnostics) {
    assert.equal(result.status, 1, `checker must reject this fixture; got ${JSON.stringify(result.report)}`);
    for (const diagnostic of diagnostics) assert.match(result.report.failures.join('\n'), diagnostic);
}

test('scope golden: complete sparse groups, slash lists, suffixes and shared phases pass', () => {
    const { status, report } = run();
    assert.equal(status, 0, JSON.stringify(report.failures));
    assert.deepEqual(report.failures, []);
    assert.equal(report.acceptanceCases, 6);
    assert.equal(report.referencedCases, 6);
    assert.equal(report.taskPackets, 3);
    assert.equal(report.activeTaskPackets, 3);
    assert.equal(report.retiredTaskPackets, 0);
    assert.equal(report.linksChecked, 6);
    assert.equal(report.requiredScenarioBindings, 2);
});

test('scope acceptance: supplement cannot leave later AP rows outside a table', () => {
    const broken = acceptanceTable.replace('| AP03.01 |',
        '\n### 新增补充\n\n| 场景 | 结果 |\n|---|---|\n| Hook | 拒绝 |\n\n| AP03.01 |');
    expectFailure(run({ [acceptance]: broken }), /AP03\.01.*outside.*three-column/);
});

test('scope acceptance: restored three-column header preserves later AP rows', () => {
    const restored = acceptanceTable.replace('| AP03.01 |',
        '\n### 新增补充\n\n| 场景 | 结果 |\n|---|---|\n| Hook | 拒绝 |\n\n' +
        '| ID | 场景/输入 | 必须观察到的结果 |\n|---|---|---|\n| AP03.01 |');
    const result = run({ [acceptance]: `${restored}\n\n${bindingTable}\n` });
    assert.equal(result.status, 0, JSON.stringify(result.report.failures));
    assert.equal(result.report.acceptanceCases, 6);
});

test('scenario bindings: deleting the acceptance row fails despite prose and fenced copies', () => {
    const row = '| AP31.01 / S01 / services-S01 | fixture-hook-isolation | 隔离执行 |';
    const incomplete = defaults[acceptance].replace(row, '');
    expectFailure(run({ [acceptance]: `${incomplete}\n${row.slice(1, -1)}\n\n\`\`\`markdown\n${bindingTable}\n\`\`\`\n` }),
        /missing scenario binding AP31\.01 \/ S01 \/ services-S01 \/ fixture-hook-isolation/);
});

for (const [name, before, after] of [
    ['AP', 'AP31.01 / S01', 'AP01.01 / S01'],
    ['owner', '/ S01 / services-S01', '/ F01 / services-S01'],
    ['suite', '/ services-S01 |', '/ wrong-suite |'],
    ['scenario', '| fixture-hook-isolation |', '| fixture-hook-isolation-extra |'],
]) {
    test(`scenario bindings: wrong ${name} cannot cover the mandatory tuple`, () => {
        expectFailure(run({ [acceptance]: defaults[acceptance].replace(before, after) }),
            /scenario binding not in fullProduct.requiredScenarios/, /missing scenario binding.*fixture-hook-isolation/);
    });
}

test('scenario bindings: a designated table hidden in a fence cannot satisfy coverage', () => {
    expectFailure(run({ [acceptance]: `${acceptanceTable}\n\n~~~markdown\n${bindingTable}\n~~~\n` }),
        /required scenario bindings.*expected exactly one section/);
});

test('scenario bindings: removing a manifest scenario rejects its remaining acceptance binding', () => {
    const manifest = structuredClone(fixtureRequirements);
    manifest.fullProduct.requiredScenarios.pop();
    expectFailure(run({ [gateRequirements]: JSON.stringify(manifest) }),
        /scenario binding not in fullProduct.requiredScenarios.*fixture-hook-isolation/);
});

test('scenario bindings: unknown AP references and inactive task owners fail', () => {
    const manifest = structuredClone(fixtureRequirements);
    manifest.fullProduct.requiredScenarios[1].scenarios = { 'AP99.01': ['fixture-hook-isolation'] };
    expectFailure(run({ [gateRequirements]: JSON.stringify(manifest) }), /required scenario references undefined case AP99\.01/);
    expectFailure(run({ [services]: defaults[services].replace('**dependsOn:**', '**scope:** user-removed\n**dependsOn:**') }),
        /required scenario owner S01 is not an active task/);
});

for (const [name, decoy] of [
    ['prose', '**门禁绑定:** fixture-hook-isolation'],
    ['fenced step', '```markdown\n- [ ] 2a. 验证`fixture-hook-isolation`。\n```'],
    ['extended scenario token', '- [ ] 2a. 验证`fixture-hook-isolation-extra`。'],
]) {
    test(`scenario bindings: ${name} cannot replace an owner task step`, () => {
        expectFailure(run({ [services]: defaults[services].replace('- [ ] 2a. 验证`fixture-hook-isolation`。', decoy) }),
            /S01: required scenario fixture-hook-isolation missing from an unfenced task step/);
    });
}

test('scenario bindings: another task cannot satisfy the owner implementation step', () => {
    expectFailure(run({
        [services]: defaults[services].replace('- [ ] 2a. 验证`fixture-hook-isolation`。', ''),
        [foundation]: defaults[foundation] + '3. 验证`fixture-hook-isolation`。\n',
    }), /S01: required scenario fixture-hook-isolation missing from an unfenced task step/);
});

test('scenario bindings: a fenced task packet cannot supply the active scenario owner', () => {
    expectFailure(run({ [services]: `~~~markdown\n${defaults[services]}\n~~~\n` }),
        /required scenario owner S01 is not an active task/);
});

test('scenario bindings: missing or malformed mandatory manifest fails closed', () => {
    expectFailure(run({ [gateRequirements]: '{' }), /cannot read required scenarios/);
    expectFailure(run({ [gateRequirements]: JSON.stringify({ schemaVersion: 1, fullProduct: { requirements: null } }) }),
        /missing fullProduct.requiredScenarios/);
});

for (const phase of ['post-publication', 'not-a-valid-phase']) {
    test(`scenario bindings: mandatory baseline rejects phase ${phase} even with identical inventory`, () => {
        const manifest = structuredClone(fixtureRequirements);
        manifest.fullProduct.requiredScenarios[0].evidencePhase = phase;
        manifest.fullProduct.requirements = structuredClone(manifest.fullProduct.requiredScenarios);
        expectFailure(run({ [gateRequirements]: JSON.stringify(manifest) }), /invalid required evidence phase/);
    });
}

for (const target of tables) {
    for (const suffix of ['API 基础', 'mapping 基线']) {
        test(`scope ${target.name}: ordinary text suffix ${suffix} passes`, () => {
            const { status, report } = run({
                [target.file]: `${target.heading}\n\n${target.table}\n${target.extra(`AP01 ${suffix}`)}\n`,
            });
            assert.equal(status, 0, JSON.stringify(report.failures));
            assert.deepEqual(report.failures, []);
        });
    }

    for (const reference of ['AP99', 'AP32/33']) {
        for (const edge of ['leading', 'trailing']) {
            test(`scope ${target.name}: missing ${edge} pipe cannot hide ${reference}`, () => {
                const row = target.extra(reference);
                const broken = edge === 'leading' ? row.slice(1) : row.slice(0, -1);
                expectFailure(run({ [target.file]: `${target.heading}\n\n${target.table}\n${broken}\n` }),
                    new RegExp(`${target.name}.*malformed table row`));
            });
        }
    }

    test(`scope ${target.name}: malformed row does not hide later rows`, () => {
        const broken = target.extra('AP01').slice(0, -1);
        expectFailure(run({
            [target.file]: `${target.heading}\n\n${target.table}\n${broken}\n${target.extra('AP99')}\n`,
        }), new RegExp(`${target.name}.*malformed table row`), new RegExp(`${target.name}.*unknown.*AP99`));
    });

    for (const group of ['AP31', 'AP32', 'AP33']) {
        test(`scope ${target.name}: missing ${group} fails despite complete packet references`, () => {
            const incomplete = target.table.replace(group, 'AP01');
            expectFailure(run({ [target.file]: `${target.heading}\n\n${incomplete}\n` }),
                new RegExp(`${target.name}.*missing.*${group}`));
        });
    }

    test(`scope ${target.name}: deleting the AP33 row fails with a named diagnostic`, () => {
        expectFailure(run({ [target.file]: `${target.heading}\n\n${target.table.replace(target.row, '')}\n` }),
            new RegExp(`${target.name}.*missing.*AP33`));
    });
    const incomplete = target.table.replace(target.row, target.missing);
    const decoys = [
        ['surrounding prose', `${incomplete}\n\nAP33 is handled elsewhere.\n`],
        ['another table', `${incomplete}\n\n| 其他 | 验收 |\n|---|---|\n| PLC | AP33 |\n`],
        ['delivery cell', target.name === 'SPEC' ? incomplete.replace('受管工程', '受管工程 AP33') : incomplete.replace('工程与编辑', 'AP33 工程与编辑')],
        ['row label', incomplete.replace('| P0 |', '| AP33 |').replace('| PLC |', '| AP33 |')],
        ['backtick fenced table', `${incomplete}\n\n\`\`\`markdown\n${target.table}\n\`\`\`\n`],
        ['tilde fenced table', `${incomplete}\n\n~~~~markdown\n~~~\n${target.table}\n~~~~\n`],
        ['next section', `${incomplete}\n\n## 其他章节\n\n${target.table}\n`],
    ];
    if (target.name === 'PLAN') decoys.push(['dependency cell', incomplete.replace(target.missing, target.missing.replace('| P1 |', '| AP33 |'))]);
    for (const [name, content] of decoys) {
        test(`scope ${target.name}: ${name} cannot cover AP33`, () => {
            expectFailure(run({ [target.file]: `${target.heading}\n\n${content}\n` }),
                new RegExp(`${target.name}.*missing.*AP33`));
        });
    }

    for (const [name, content] of [
        ['absent', 'AP01/AP03/AP31/AP32/AP33'],
        ['header mismatch', target.table.replace(target.name === 'SPEC' ? '验收 ID' : '主要验收', '其他验收')],
        ['duplicate', `${target.table}\n\n${target.table}`],
        ['duplicate section', `${target.table}\n\n${target.heading}\n\n${target.table}`],
        ['wrong row width', `${target.table}\n| Extra | AP33 |`],
        ['no separator', target.table.replace(/\|---[^\n]+\n/, '')],
        ['fenced only', `\`\`\`markdown\n${target.table}\n\`\`\``],
        ['outside section only', `## 其他章节\n\n${target.table}`],
    ]) {
        test(`scope ${target.name}: ${name} table fails closed`, () => {
            expectFailure(run({ [target.file]: `${target.heading}\n\n${content}\n` }),
                new RegExp(`${target.name}.*table`));
        });
    }

    test(`scope ${target.name}: unknown AP99 fails even with complete required coverage`, () => {
        expectFailure(run({ [target.file]: `${target.heading}\n\n${target.table}\n${target.extra('AP99')}\n` }),
            new RegExp(`${target.name}.*unknown.*AP99`));
    });
    for (const reference of ['AP32–AP33', 'AP32 - AP33', 'AP32-33', 'AP32 至 33', 'AP3', 'AP033',
        'AP33.01', 'AP32/33', 'AP32/AP33/', 'AP32 AP33', 'AP32 AP', 'AP32/AP33 基础 AP99', '']) {
        test(`scope ${target.name}: malformed reference ${JSON.stringify(reference)} is not endpoint coverage`, () => {
            expectFailure(run({ [target.file]: `${target.heading}\n\n${target.table}\n${target.extra(reference)}\n` }),
                new RegExp(`${target.name}.*(?:malformed|format)`));
        });
    }
}

test('scope groups follow actual case IDs, not a hardcoded AP01-AP33 span', () => {
    expectFailure(run({
        [acceptance]: `${acceptanceTable}\n| AP47.02 | 新范围 | 结果 |\n\n${bindingTable}\n`,
        [engineering]: `${defaults[engineering]}AP47.02\n`,
    }), /SPEC.*missing.*AP47/, /PLAN.*missing.*AP47/);
});

test('scope acceptance headings, prose and fenced example IDs do not create required groups', () => {
    const { status, report } = run({
        [acceptance]: `${defaults[acceptance]}\n\n## AP98 示例\nAP98.01 prose\n\n\`\`\`markdown\n| AP99.01 | 示例 | 示例 |\n\`\`\`\n`,
    });
    assert.equal(status, 0, JSON.stringify(report.failures));
    assert.equal(report.acceptanceCases, 6);
});

for (const [name, content] of [['empty', ''], ['fenced examples only', `\`\`\`markdown\n${acceptanceTable}\n\`\`\`\n`]]) {
    test(`scope ${name} acceptance cannot vacuously pass`, () => {
        expectFailure(run({
            [acceptance]: content,
            [foundation]: '## F01：旧责任\n**dependsOn:** 无。\nLEG-01\n',
            [services]: '## S01：旧责任\n**dependsOn:** F01。\nLEG-01\n',
            [engineering]: '## E01：旧责任\n**dependsOn:** S01。\nLEG-01\n',
        }), /AGENT-PLATFORM-ACCEPTANCE.*(?:empty|no acceptance)/);
    });
}

test('scope report retains packet graph and explicit conditional/semantic limitations', () => {
    withFixture({}, ({ root, check }) => {
        const destination = path.join(root, 'artifacts', 'scope.json');
        assert.equal(check([destination]).status, 0);
        const report = JSON.parse(fs.readFileSync(destination, 'utf8'));
        assert.deepEqual(report.tasks.E01.dependencies, ['S01']);
        assert.deepEqual(report.caseReferences['AP33.01'], ['E01']);
        assert.equal(report.dependencyScope, 'unconditional-packet-prerequisites-only');
        assert.equal(report.conditionalReadinessVerified, false);
        assert.equal(report.applicationTestsRun, false);
        assert.match(report.limitation, /conditional/);
        assert.match(report.limitation, /semantic coverage/);
    });
});

test('scope checks do not hide broken packet prerequisites or cycles', () => {
    expectFailure(run({ [engineering]: defaults[engineering].replace('S01。', 'S99。') }), /unknown dependency S99/);
    expectFailure(run({ [foundation]: defaults[foundation].replace('无。', 'E01。') }), /dependency cycle/);
});

const retiredPacket = '\n## S02：历史接入\n**scope:** user-removed\n**dependsOn:** 无。\nAP31.01\n';

test('scope report counts retired packets and preserves their historical references', () => {
    const activePacket = defaults[services].replace('**dependsOn:**', '**scope:** active\n**dependsOn:**');
    withFixture({ [services]: activePacket + retiredPacket }, ({ root, check }) => {
        const destination = path.join(root, 'artifacts', 'scope.json');
        const { status, report } = check([destination]);
        assert.equal(status, 0, JSON.stringify(report.failures));
        assert.equal(report.taskPackets, 4);
        assert.equal(report.activeTaskPackets, 3);
        assert.equal(report.retiredTaskPackets, 1);
        const artifact = JSON.parse(fs.readFileSync(destination, 'utf8'));
        assert.equal(artifact.tasks.S01.scope, 'active');
        assert.equal(artifact.tasks.S02.scope, 'user-removed');
        assert.deepEqual(artifact.caseReferences['AP31.01'], ['S01', 'S02']);
    });
});

test('scope retired packet cannot be an active prerequisite', () => {
    expectFailure(run({
        [services]: defaults[services] + retiredPacket,
        [engineering]: defaults[engineering].replace('S01。', 'S02。'),
    }), /E01.*retired dependency S02/);
});

test('scope historical references cannot cover an active acceptance case', () => {
    const result = run({ [services]: defaults[services].replace('AP31.01', 'LEG-01') + retiredPacket });
    expectFailure(result, /Cases without active packet references: AP31\.01/);
    assert.equal(result.report.referencedCases, 5);
});

test('scope unknown and duplicate declarations are rejected', () => {
    expectFailure(run({
        [services]: defaults[services] + retiredPacket.replace('user-removed', 'optional-unselected'),
    }), /S02.*invalid scope.*optional-unselected/);
    expectFailure(run({
        [services]: defaults[services] + retiredPacket.replace('**scope:** user-removed', '**scope:** user-removed\n**scope:** active'),
    }), /S02.*duplicate scope/);
});

test('scope declarations in fenced examples do not retire an active packet', () => {
    const { status, report } = run({ [services]: defaults[services] + '\n~~~markdown\n**scope:** user-removed\n~~~\n' });
    assert.equal(status, 0, JSON.stringify(report.failures));
    assert.equal(report.activeTaskPackets, 3);
    assert.equal(report.retiredTaskPackets, 0);
});

test('scope report still refuses destinations outside artifacts or the artifacts directory itself', () => {
    withFixture({}, ({ root, execute }) => {
        const protectedPath = path.join(root, 'README.md');
        const original = fs.readFileSync(protectedPath, 'utf8');
        for (const destination of [protectedPath, path.join(root, 'artifacts'), path.join(root, 'artifacts', '..', 'README.md')]) {
            const result = execute([destination]);
            assert.equal(result.status, 1);
            assert.match(result.stderr, /Report path must be a file under repository artifacts/);
        }
        assert.equal(fs.readFileSync(protectedPath, 'utf8'), original);
    });
});
