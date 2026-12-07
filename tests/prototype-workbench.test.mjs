import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { CHANGES, createModel, reduce, evidenceStatus, canValidate, sourceLines, currentStep, planStatuses } from '../docs/prototypes/chipdeck-workbench/model.mjs';

const act = (state, type, fields = {}) => reduce(state, { type, ...fields });
function review() { return act(act(createModel(), 'diagnose'), 'open-review'); }
function applied() { return act(review(), 'accept-patch'); }
function validated() {
    const state = act(applied(), 'start-validation');
    return act(state, 'finish-validation', { runId: state.task.run.id });
}

test('workflow: diagnosis → selected patch → new subject → independent fixture revalidation', () => {
    const original = createModel();
    const next = applied();
    assert.notEqual(next.subject, original.subject);
    assert.equal(next.task.originalSubject, original.subject);
    assert.deepEqual(next.appliedChanges, ['deadline']);
    assert.equal(next.evidence.length, original.evidence.length);
    assert.equal(evidenceStatus(next.evidence[0], next.subject), 'stale');
    const result = validated();
    assert.equal(result.task.stage, 'validated');
    assert.equal(result.evidence[1].result, 'failed');
    assert.equal(result.evidence.at(-1).subject, result.subject);
    assert.equal(result.evidence.at(-1).kind, 'simulated-fixture');
    assert.equal(result.evidence.find(item => item.layer === '设备 / 系统').result, 'blocked');
    assert.equal(result.memory.status, 'none');
});

test('reject preserves subject, evidence, draft and leaves a reopenable review', () => {
    const state = act(review(), 'set-draft', { text: '先核对采集时钟，不增加超时阈值。' });
    const rejected = act(state, 'reject-patch');
    assert.equal(rejected.subject, state.subject);
    assert.deepEqual(rejected.evidence, state.evidence);
    assert.equal(rejected.draft, state.draft);
    assert.deepEqual(rejected.appliedChanges, []);
    assert.equal(act(rejected, 'open-review').patch.status, 'pending');
});

test('invalid and out-of-order actions cannot create effects or passing evidence', () => {
    for (const type of ['accept-patch', 'start-validation', 'open-review', 'propose-memory', 'confirm-memory', 'cancel-validation']) {
        const state = createModel();
        const before = structuredClone(state);
        assert.throws(() => act(state, type));
        assert.deepEqual(state, before);
    }
    const empty = act(review(), 'select-change', { id: 'deadline' });
    assert.throws(() => act(empty, 'accept-patch'), /至少选择/);
    assert.throws(() => act(review(), 'select-change', { id: 'unknown' }), /未知/);
    assert.throws(() => act(applied(), 'accept-patch'), /没有待审阅/);
});

test('an optional logging change alone leaves the failure visible', () => {
    let state = act(review(), 'select-change', { id: 'deadline' });
    state = act(state, 'select-change', { id: 'trace' });
    state = act(act(state, 'accept-patch'), 'start-validation');
    state = act(state, 'finish-validation', { runId: state.task.run.id });
    assert.equal(state.task.stage, 'validation-failed');
    assert.equal(state.evidence.at(-1).result, 'failed');
    assert.throws(() => act(state, 'propose-memory'));
    assert.equal(act(state, 'diagnose').task.stage, 'diagnosed');
});

test('cancelled validation discards late results and a restart has a distinct run identity', () => {
    const running = act(act(applied(), 'set-draft', { text: '未发送草稿' }), 'start-validation');
    const oldRunId = running.task.run.id;
    assert.throws(() => act(running, 'send-draft'), /进行中/);
    const cancelled = act(running, 'cancel-validation');
    assert.equal(cancelled.evidence.length, running.evidence.length);
    assert.equal(cancelled.draft, '未发送草稿');
    assert.throws(() => act(cancelled, 'finish-validation', { runId: oldRunId }), /过期/);
    assert.equal(canValidate(cancelled), true);
    const restarted = act(cancelled, 'start-validation');
    assert.notEqual(restarted.task.run.id, oldRunId);
    assert.throws(() => act(restarted, 'finish-validation', { runId: oldRunId }), /过期/);
    assert.equal(act(restarted, 'finish-validation', { runId: restarted.task.run.id }).task.stage, 'validated');
});

test('changed source invalidates the old preview, evidence and experience proposal', () => {
    const state = review();
    const changed = act(state, 'external-change');
    assert.equal(changed.patch.status, 'stale');
    assert.throws(() => act(changed, 'accept-patch'));
    assert.equal(evidenceStatus(changed.evidence[0], changed.subject), 'stale');
    const newReview = act(act(changed, 'diagnose'), 'open-review');
    assert.equal(newReview.patch.subject, changed.subject);
    const proposed = act(validated(), 'propose-memory');
    const stale = act(proposed, 'external-change');
    assert.equal(stale.memory.status, 'stale');
    assert.throws(() => act(stale, 'confirm-memory', { confirmed: true }));
    let repaired = act(act(act(stale, 'diagnose'), 'open-review'), 'accept-patch');
    repaired = act(repaired, 'start-validation');
    repaired = act(repaired, 'finish-validation', { runId: repaired.task.run.id });
    assert.equal(act(repaired, 'propose-memory').memory.subject, repaired.subject);
});

test('target, panel and layout switching preserve frozen task identity and editable draft', () => {
    const running = act(act(applied(), 'set-draft', { text: '输入法尚未提交的草稿' }), 'start-validation');
    let changed = act(running, 'select-target', { target: 'plc' });
    changed = act(changed, 'set-layout', { layout: 'focus' });
    changed = act(changed, 'select-pane', { pane: 'agent' });
    changed = act(changed, 'toggle-theme');
    assert.equal(changed.target, 'plc');
    assert.equal(changed.view, 'io');
    assert.equal(changed.draft, running.draft);
    assert.deepEqual(changed.task, running.task);
    assert.equal(changed.subject, running.subject);
});

test('experience remains a proposal until content and project-only scope are confirmed', () => {
    const state = act(validated(), 'propose-memory');
    assert.equal(state.memory.status, 'proposal');
    assert.equal(state.memory.scope, '本演示工程');
    assert.throws(() => act(state, 'confirm-memory'), /明确确认/);
    assert.throws(() => act(state, 'confirm-memory', { confirmed: false }), /明确确认/);
    assert.equal(act(state, 'dismiss-memory').memory.status, 'none');
    const confirmed = act(state, 'confirm-memory', { confirmed: true });
    assert.equal(confirmed.memory.status, 'saved');
    assert.throws(() => act(confirmed, 'confirm-memory', { confirmed: true }));
});

test('unsupported hardware actions have no handler and cannot mutate the fixture', () => {
    const state = act(createModel(), 'select-target', { target: 'plc' });
    for (const type of ['deploy', 'force-output', 'online-edit', 'write-register']) {
        assert.throws(() => act(state, type), /不支持的原型动作/);
    }
    assert.equal(state.subject, 'fixture-src-001');
    assert.equal(state.history.length, 1);
});

test('resource navigation changes viewing target and document without rebinding the task', () => {
    const sensor = act(createModel(), 'select-target', { target: 'mcu' });
    const source = act(sensor, 'select-view', { view: 'code' });
    assert.equal(source.target, 'linux');
    assert.equal(source.resource.document, 'frame_reader');
    const trace = act(sensor, 'select-document', { document: 'trace' });
    assert.equal(trace.target, 'linux');
    assert.equal(trace.resource.document, 'trace');
    assert.ok(sourceLines(trace).some(line => line.text.includes('log_timeout')));
    assert.ok(!sourceLines(trace).some(line => line.text.includes('receive_fragment')));
    const io = act(sensor, 'select-view', { view: 'io' });
    assert.equal(io.target, 'plc');
    assert.equal(io.resource.document, 'line_mapping');
    assert.deepEqual(io.task, sensor.task);
});

test('historical evidence opens immutable owner/source without diagnosing the current task', () => {
    const changed = act(validated(), 'external-change');
    const plc = act(changed, 'select-target', { target: 'plc' });
    const history = act(plc, 'view-evidence', { id: 'E-02' });
    assert.equal(history.target, 'linux');
    assert.deepEqual(history.resource, { subject: 'fixture-src-001', evidenceId: 'E-02', document: 'frame_reader' });
    assert.deepEqual(history.task, plc.task);
    assert.deepEqual(history.history, plc.history);
    assert.equal(history.subject, plc.subject);
    const code = act(history, 'select-view', { view: 'code' });
    assert.equal(code.resource.subject, 'fixture-src-001');
    assert.ok(sourceLines(code).some(line => line.text.includes('budget = 8')));
    assert.equal(history.evidence.at(-1).target, 'system');
    assert.equal(history.evidence.at(-1).resourceTarget, 'linux');
});

test('approved diff content including zero-budget guard exactly appears in the new snapshot', () => {
    const state = applied();
    const texts = sourceLines(state, 'frame_reader', state.subject).map(line => line.text);
    for (const line of CHANGES[0].after) assert.ok(texts.includes(line));
    for (const line of CHANGES[0].before) assert.ok(!texts.includes(line));
    const old = sourceLines(state, 'frame_reader', 'fixture-src-001').map(line => line.text);
    assert.ok(old.includes(CHANGES[0].before[0]));
    assert.ok(!old.includes(CHANGES[0].after[2]));
});

test('already-applied changes cannot create identical subjects or stale valid evidence', () => {
    let state = act(review(), 'select-change', { id: 'deadline' });
    state = act(state, 'select-change', { id: 'trace' });
    state = act(act(state, 'accept-patch'), 'start-validation');
    state = act(state, 'finish-validation', { runId: state.task.run.id });
    state = act(act(state, 'diagnose'), 'open-review');
    assert.deepEqual(state.patch.available, ['deadline']);
    assert.throws(() => act(state, 'select-change', { id: 'trace' }), /没有内容差异/);
    const tampered = structuredClone(state);
    tampered.patch.selected = ['trace'];
    assert.throws(() => act(tampered, 'accept-patch'), /没有新的内容差异/);
    assert.equal(state.subject, 'fixture-src-002');
    assert.equal(evidenceStatus(state.evidence.at(-1), state.subject), 'failed');
});

test('external reset has explicit new source content and never carries the old deadline repair', () => {
    let state = act(validated(), 'external-change');
    assert.deepEqual(state.appliedChanges, []);
    assert.ok(sourceLines(state).some(line => line.text.includes('External fixture reset 1')));
    assert.ok(sourceLines(state).some(line => line.text.includes('budget = 8')));
    state = act(act(state, 'diagnose'), 'open-review');
    state = act(state, 'select-change', { id: 'deadline' });
    state = act(state, 'select-change', { id: 'trace' });
    state = act(act(state, 'accept-patch'), 'start-validation');
    state = act(state, 'finish-validation', { runId: state.task.run.id });
    assert.equal(state.task.stage, 'validation-failed');
});

test('timeline and plan reflect the current object after accepted experience becomes stale', () => {
    const state = act(act(validated(), 'propose-memory'), 'confirm-memory', { confirmed: true });
    assert.equal(currentStep(state), 6);
    assert.deepEqual(planStatuses(state), ['已关联 · 示例', '已接受', '模拟通过', '受阻', '已确认 · 本页']);
    const reset = act(state, 'external-change');
    assert.equal(currentStep(reset), 4);
    assert.deepEqual(planStatuses(reset), ['待定位', '待生成', '待复验', '受阻', '待生成']);
});

// Minimal DOM substitute for exercising the actual controller's delegated handlers.
// It models element identity/replacement and focus, not rendering, layout, browser input or accessibility.
function controllerDom(html) {
    const listeners = new Map();
    const doc = { activeElement: null };
    const dataName = name => name.slice(5).replace(/-([a-z])/g, (_, letter) => letter.toUpperCase());
    class Element {
        constructor(tag, attributes = {}, parent = null) {
            this.tagName = tag.toUpperCase(); this.parentElement = parent; this.children = [];
            this.attributes = { ...attributes }; this.dataset = {}; this.listeners = new Map();
            this.scrollTop = 0; this.scrollHeight = 100; this.value = ''; this.open = false;
            this.disabled = 'disabled' in attributes; this.hidden = 'hidden' in attributes; this.checked = 'checked' in attributes;
            for (const [key, value] of Object.entries(attributes)) if (key.startsWith('data-')) this.dataset[dataName(key)] = value;
            this.classList = { toggle: (name, enabled) => { const values = new Set(this.className.split(' ').filter(Boolean)); if (enabled) values.add(name); else values.delete(name); this.className = [...values].join(' '); } };
        }
        get id() { return this.attributes.id ?? ''; }
        get className() { return this.attributes.class ?? ''; }
        set className(value) { this.attributes.class = value; }
        get isConnected() { return this === doc.root || Boolean(this.parentElement?.isConnected); }
        setAttribute(key, value) { this.attributes[key] = value; }
        removeAttribute(key) { delete this.attributes[key]; }
        getAttribute(key) { return this.attributes[key] ?? null; }
        addEventListener(type, listener) { if (!this.listeners.has(type)) this.listeners.set(type, []); this.listeners.get(type).push(listener); }
        dispatch(type, fields = {}) { for (const listener of this.listeners.get(type) ?? []) listener({ target: this, preventDefault() {}, ...fields }); }
        get innerHTML() { return this.html ?? ''; }
        set innerHTML(value) {
            for (const child of this.children) child.parentElement = null;
            this.children = []; this.html = value;
            parse(value, this);
        }
        closest(selector) { for (let current = this; current; current = current.parentElement) if (matches(current, selector)) return current; return null; }
        focus() { if (this.isConnected) doc.activeElement = this; }
        getClientRects() { return this.isConnected && !this.hidden ? [{}] : []; }
        showModal() { this.open = true; descendants(this).find(element => element.tagName === 'BUTTON')?.focus(); }
        close() { this.open = false; this.dispatch('close'); }
        requestSubmit() { this.dispatch('submit'); }
    }
    function matches(element, selector) {
        if (selector.startsWith('#')) return element.id === selector.slice(1);
        const match = selector.match(/^\[([\w-]+)(?:="([^"]*)")?\]$/);
        if (match) return match[1].startsWith('data-')
            ? element.dataset[dataName(match[1])] !== undefined && (match[2] === undefined || element.dataset[dataName(match[1])] === match[2])
            : element.attributes[match[1]] !== undefined && (match[2] === undefined || element.attributes[match[1]] === match[2]);
        return element.tagName.toLowerCase() === selector.toLowerCase();
    }
    function descendants(element) { return element.children.flatMap(child => [child, ...descendants(child)]); }
    function parse(source, parent) {
        const stack = [parent];
        for (const match of source.matchAll(/<\/?([a-z][\w-]*)([^>]*)>/gi)) {
            const [full, tag, rest] = match;
            if (full.startsWith('</')) { if (stack.at(-1).tagName === tag.toUpperCase()) stack.pop(); continue; }
            const attributes = {};
            for (const attr of rest.matchAll(/([\w-]+)(?:="([^"]*)"|='([^']*)')?/g)) attributes[attr[1]] = attr[2] ?? attr[3] ?? '';
            const element = new Element(tag, attributes, stack.at(-1));
            stack.at(-1).children.push(element);
            if (!['meta', 'link', 'img', 'input', 'br', 'hr'].includes(tag.toLowerCase()) && !full.endsWith('/>')) stack.push(element);
        }
    }
    doc.root = new Element('root'); parse(html, doc.root);
    doc.documentElement = descendants(doc.root).find(element => element.tagName === 'HTML');
    doc.getElementById = id => descendants(doc.root).find(element => element.id === id) ?? null;
    doc.querySelectorAll = selector => descendants(doc.root).filter(element => matches(element, selector));
    doc.querySelector = selector => doc.querySelectorAll(selector)[0] ?? null;
    doc.addEventListener = (type, listener) => { if (!listeners.has(type)) listeners.set(type, []); listeners.get(type).push(listener); };
    doc.fire = (type, target, fields = {}) => { for (const listener of listeners.get(type) ?? []) listener({ target, preventDefault() {}, ...fields }); };
    doc.click = selector => { const element = doc.querySelector(selector); assert.ok(element, `click target ${selector}`); element.focus(); doc.fire('click', element); };
    return doc;
}

let controllerSequence = 0;
async function withController(scenario) {
    const html = await readFile(new URL('../docs/prototypes/chipdeck-workbench/index.html', import.meta.url), 'utf8');
    const document = controllerDom(html);
    const original = Object.fromEntries(['document', 'window', 'CSS', 'setTimeout', 'clearTimeout'].map(key => [key, globalThis[key]]));
    const timers = new Map(); let timerId = 0;
    Object.assign(globalThis, { document, window: {}, CSS: { escape: value => value }, setTimeout: callback => { timers.set(++timerId, callback); return timerId; }, clearTimeout: id => timers.delete(id) });
    try {
        await import(`../docs/prototypes/chipdeck-workbench/workbench.mjs?controller-regression=${++controllerSequence}`);
        const snapshot = () => window.chipdeckPrototype.snapshot();
        const click = selector => document.click(selector);
        const flushTimers = () => { for (const [id, callback] of [...timers]) { timers.delete(id); callback(); } };
        await scenario({ document, snapshot, click, flushTimers });
    } finally { Object.assign(globalThis, original); }
}

test('actual controller preserves resource/evidence identities, navigation and focus through rerenders', async () => {
    await withController(async ({ document, snapshot, click, flushTimers }) => {
        click('[data-focus-key="topology:mcu"]');
        click('[data-focus-key="tabs:code"]');
        assert.equal(snapshot().target, 'linux');
        assert.equal(document.activeElement.dataset.focusKey, 'tabs:code');
        click('#file-trace');
        assert.equal(snapshot().resource.document, 'trace');
        assert.ok(document.getElementById('canvas').innerHTML.includes('log_timeout(elapsed_ms)'));
        click('[data-focus-key="tabs:io"]');
        assert.equal(snapshot().target, 'plc');
        click('#resource-navigation');
        click('[data-navigation-target="system"]');
        assert.equal(snapshot().target, 'system');
        click('#layout-button');
        click('#resource-navigation');
        click('[data-navigation-document="trace"]');
        assert.equal(snapshot().resource.document, 'trace');
        assert.equal(snapshot().layout, 'focus');
        click('#pane-agent');
        assert.equal(document.getElementById('pane-agent').getAttribute('aria-pressed'), 'true');
        click('#skip-workspace');
        assert.equal(snapshot().pane, 'workspace');
        assert.equal(document.activeElement.id, 'workspace');
        click('#primary-action'); click('#primary-action');
        const patchCheckbox = document.querySelector('[data-change="trace"]');
        patchCheckbox.focus(); document.fire('change', patchCheckbox);
        assert.equal(document.activeElement.dataset.focusKey, 'patch:trace');
        click('[data-action="confirm-patch"]'); click('[data-action="accept-confirmed"]');
        assert.equal(snapshot().subject, 'fixture-src-002');
        assert.equal(document.activeElement.id, 'primary-action');
        click('[data-focus-key="tabs:code"]');
        assert.ok(document.getElementById('canvas').innerHTML.includes('budget == 0'));
        click('#primary-action');
        click('[data-evidence="E-02"]');
        const oldButton = document.querySelector('[data-evidence="E-02"]');
        flushTimers();
        assert.equal(snapshot().task.stage, 'validated');
        assert.equal(oldButton.isConnected, false);
        click('[data-action="close-dialog"]');
        assert.equal(document.activeElement.dataset.focusKey, 'evidence:E-02');
        click('[data-evidence="E-02"]'); click('[data-evidence-location="E-02"]');
        assert.equal(snapshot().target, 'linux');
        assert.equal(snapshot().resource.subject, 'fixture-src-001');
        assert.equal(snapshot().task.stage, 'validated');
        assert.ok(document.getElementById('view-context').textContent.includes('历史只读'));
        click('[data-focus-key="tabs:code"]');
        assert.ok(document.getElementById('canvas').innerHTML.includes('budget = 8'));
        assert.ok(!document.getElementById('canvas').innerHTML.includes('budget == 0'));
        click('#primary-action'); click('[data-action="review-memory"]');
        const consent = document.getElementById('memory-consent');
        consent.checked = true; document.fire('change', consent);
        click('#memory-confirm-button');
        assert.equal(snapshot().memory.status, 'saved');
        click('[data-step="5"]'); click('[data-action="external-change"]');
        assert.equal(snapshot().task.stage, 'fault');
        assert.equal(document.querySelector('[data-step="4"]').getAttribute('aria-current'), 'step');
        const historyBefore = snapshot().history;
        click('[data-evidence="E-02"]'); click('[data-evidence-location="E-02"]');
        assert.equal(snapshot().task.stage, 'fault');
        assert.deepEqual(snapshot().history, historyBefore);
    });
});

test('Ctrl K routes named source and evidence to their exact immutable identities', async () => {
    await withController(async ({ document, snapshot, click, flushTimers }) => {
        click('#file-trace');
        document.fire('keydown', document.activeElement, { key: 'k', ctrlKey: true });
        click('[data-command-document="frame_reader"]');
        assert.equal(snapshot().resource.document, 'frame_reader');
        assert.equal(snapshot().target, 'linux');
        assert.ok(document.getElementById('canvas').innerHTML.includes('receive_fragment'));
        click('#primary-action'); click('#primary-action');
        click('[data-action="confirm-patch"]'); click('[data-action="accept-confirmed"]');
        click('#primary-action'); flushTimers();
        assert.equal(snapshot().task.stage, 'validated');
        document.fire('keydown', document.activeElement, { key: 'k', ctrlKey: true });
        click('[data-command-evidence="E-02"]');
        assert.equal(snapshot().resource.evidenceId, 'E-02');
        assert.equal(snapshot().resource.subject, 'fixture-src-001');
        assert.equal(snapshot().task.stage, 'validated');
        click('[data-focus-key="waveform:source"]');
        assert.ok(document.getElementById('canvas').innerHTML.includes('budget = 8'));
        document.fire('keydown', document.activeElement, { key: 'k', ctrlKey: true });
        click('[data-command-document="frame_reader"]');
        assert.equal(snapshot().resource.subject, 'fixture-src-002');
        assert.equal(snapshot().resource.evidenceId, null);
        assert.ok(document.getElementById('canvas').innerHTML.includes('budget == 0'));
    });
});

test('background completion restores each still-visible inline source, waveform and Agent control', async () => {
    for (const key of ['source:waveform', 'source:review', 'waveform:source', 'agent:plan']) {
        await withController(async ({ document, snapshot, click, flushTimers }) => {
            click('#primary-action'); click('#primary-action');
            click('[data-action="confirm-patch"]'); click('[data-action="accept-confirmed"]');
            click('#primary-action');
            if (key.startsWith('source:')) click('[data-focus-key="tabs:code"]');
            if (key.startsWith('waveform:')) {
                document.fire('keydown', document.activeElement, { key: 'k', ctrlKey: true });
                click('[data-command-evidence="E-02"]');
            }
            const originalControl = document.querySelector(`[data-focus-key="${key}"]`);
            assert.ok(originalControl);
            originalControl.focus();
            flushTimers();
            assert.equal(snapshot().task.stage, 'validated');
            assert.equal(originalControl.isConnected, false);
            assert.equal(document.activeElement.dataset.focusKey, key);
            assert.equal(document.activeElement.isConnected, true);
        });
    }
});

test('Agent review summary follows remaining and selected changes after trace-only failure', async () => {
    await withController(async ({ document, snapshot, click, flushTimers }) => {
        click('#primary-action'); click('#primary-action');
        document.fire('change', document.querySelector('[data-change="deadline"]'));
        document.fire('change', document.querySelector('[data-change="trace"]'));
        click('[data-action="confirm-patch"]'); click('[data-action="accept-confirmed"]');
        click('#primary-action'); flushTimers();
        assert.equal(snapshot().task.stage, 'validation-failed');
        click('#primary-action'); click('#primary-action');
        assert.deepEqual(snapshot().patch.available, ['deadline']);
        assert.ok(document.getElementById('agent-content').innerHTML.includes('1 个文件的建议已准备好，已选 1 项'));
        assert.ok(!document.getElementById('agent-content').innerHTML.includes(CHANGES[1].title));
        document.fire('change', document.querySelector('[data-change="deadline"]'));
        assert.deepEqual(snapshot().patch.selected, []);
        assert.ok(document.getElementById('agent-content').innerHTML.includes('已选 0 项'));
    });
});
