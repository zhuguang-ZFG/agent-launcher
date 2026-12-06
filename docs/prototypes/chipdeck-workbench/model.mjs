// Local design fixture only. This model has no project, model-provider or device adapter.
export const TARGETS = Object.freeze([
    { id: 'system', name: '整条采集链路', type: 'SYSTEM', detail: '4 个目标 · 3 条接口' },
    { id: 'mcu', name: 'sensor-node', type: 'MCU', detail: 'STM32H743 · FreeRTOS' },
    { id: 'fpga', name: 'capture-bridge', type: 'FPGA', detail: 'Artix-7 · SPI → AXI' },
    { id: 'linux', name: 'edge-gateway', type: 'LINUX', detail: 'Linux · 数据接收服务' },
    { id: 'plc', name: 'line-controller', type: 'PLC', detail: 'IEC 61131-3 · I/O 映射' },
]);

export const CHANGES = Object.freeze([
    { id: 'deadline', document: 'frame_reader', path: 'gateway/src/frame_reader.c', title: '按完整帧计算接收截止时间', line: 81,
        before: ['    const uint32_t budget = 8;'], after: ['    const uint32_t budget = frame_budget_ms(frame);', '    // Bound the complete frame by protocol constraints.', '    if (budget == 0) return FRAME_INVALID;'] },
    { id: 'trace', document: 'trace', path: 'gateway/src/trace.c', title: '在超时日志中保留 frame_id', line: 36,
        before: ['    log_timeout(elapsed_ms);'], after: ['    log_timeout(frame->id, elapsed_ms);', '    trace_frame_source(frame->source);'] },
]);

export const DOCUMENTS = Object.freeze([
    { id: 'frame_reader', name: 'frame_reader.c', target: 'linux', view: 'code' },
    { id: 'trace', name: 'trace.c', target: 'linux', view: 'code' },
    { id: 'line_mapping', name: 'line_mapping.csv', target: 'plc', view: 'io' },
]);

export function sourceLines(state, document = state.resource.document, subject = state.resource.subject) {
    const snapshot = state.snapshots[subject];
    requireCondition(snapshot, '源码快照不可用');
    const change = CHANGES.find(item => item.document === document);
    requireCondition(change, '该目标没有源码夹具');
    const replacement = snapshot.changes.includes(change.id) ? change.after : change.before;
    const before = document === 'frame_reader'
        ? ['// Wait for the complete frame, not the first fragment.', 'int receive_frame(frame_t *frame) {', '    const uint32_t start = monotonic_ms();']
        : ['// Record gateway timeout context.', 'void trace_timeout(frame_t *frame, uint32_t elapsed_ms) {'];
    const after = document === 'frame_reader'
        ? ['', '    while (!frame_complete(frame)) {', '        if (monotonic_ms() - start >= budget)', '            return FRAME_TIMEOUT;', '        receive_fragment(frame);', '    }', '    return FRAME_OK;', '}'] : ['}'];
    const first = document === 'frame_reader' ? 78 : 34;
    const rows = [...before, ...replacement, ...after].map((text, index) => ({ number: first + index, text }));
    if (snapshot.externalRevision) rows.unshift({ number: first - 1, text: `// External fixture reset ${snapshot.externalRevision}: baseline receive and trace restored.` });
    return rows;
}

export function currentStep(state) {
    if (state.task.stage === 'validated' && ['proposal', 'saved'].includes(state.memory.status) && state.memory.subject === state.subject) return 6;
    return ['review', 'applied', 'validating', 'cancelled', 'validated', 'validation-failed'].includes(state.task.stage) ? 5 : 4;
}

export function planStatuses(state) {
    const stage = state.task.stage;
    const validMemory = state.memory.subject === state.subject;
    return [stage === 'fault' ? '待定位' : '已关联 · 示例', state.patch?.status === 'accepted' ? '已接受' : stage === 'rejected' ? '已拒绝' : stage === 'review' ? '待审阅' : '待生成',
        stage === 'validated' ? '模拟通过' : stage === 'validation-failed' ? '模拟失败' : stage === 'validating' ? '模拟运行中' : stage === 'cancelled' ? '已取消' : '待复验', '受阻',
        validMemory && state.memory.status === 'saved' ? '已确认 · 本页' : validMemory && state.memory.status === 'proposal' ? '待确认' : '待生成'];
}

export const STEPS = Object.freeze(['工程画像', '任务规划', '受控执行', '分层验证', '故障定位', '修复复验', '经验确认']);

export function createModel() {
    return {
        section: 'project', target: 'system', view: 'system', pane: 'workspace', theme: 'light', layout: 'balanced',
        draft: '', messages: [], notice: '', subject: 'fixture-src-001', sourceRevision: 1, externalRevision: 0,
        resource: { subject: 'fixture-src-001', evidenceId: null, document: 'frame_reader' },
        snapshots: { 'fixture-src-001': { changes: [], externalRevision: 0 } },
        task: { id: 'TASK-024', target: 'system', originalSubject: 'fixture-src-001', stage: 'fault', run: null, runSequence: 0 },
        patch: null, appliedChanges: [], memory: { status: 'none', scope: '本演示工程', subject: null },
        evidence: [
            { id: 'E-01', subject: 'fixture-src-001', target: 'system', resourceTarget: 'linux', layer: '静态检查', result: 'passed', title: '接收路径检查完成', detail: '示例检查器 · 12 项规则', kind: 'simulated-fixture' },
            { id: 'E-02', subject: 'fixture-src-001', target: 'system', resourceTarget: 'linux', layer: '离线回放', result: 'failed', title: '37 / 1000 帧超时', detail: '固定夹具 run-042 · 8 ms 接收窗口', kind: 'simulated-fixture' },
            { id: 'E-03', subject: 'fixture-src-001', target: 'system', resourceTarget: 'system', layer: '设备 / 系统', result: 'blocked', title: '尚无真实设备验证', detail: '缺实板、同步采集与现场条件', kind: 'not-run' },
        ],
        history: [{ action: 'fixture-loaded', subject: 'fixture-src-001' }],
    };
}

export function evidenceStatus(evidence, subject) {
    return evidence.subject === subject ? evidence.result : 'stale';
}

export function canValidate(state) {
    return state.patch?.status === 'accepted' && ['applied', 'cancelled', 'validation-failed'].includes(state.task.stage);
}

export function primaryAction(state) {
    const stage = state.task.stage;
    if (stage === 'fault' || stage === 'validation-failed') return { type: 'diagnose', label: stage === 'validation-failed' ? '检查复验失败' : '定位这次超时' };
    if (stage === 'diagnosed' || stage === 'rejected') return { type: 'open-review', label: '审阅修复建议' };
    if (stage === 'review') return { type: 'show-review', label: '继续审阅变更' };
    if (canValidate(state)) return { type: 'start-validation', label: stage === 'cancelled' ? '重新运行模拟复验' : '运行模拟复验' };
    if (stage === 'validating') return { type: 'cancel-validation', label: '取消模拟复验' };
    if (stage === 'validated' && ['none', 'stale'].includes(state.memory.status)) return { type: 'propose-memory', label: '预览经验候选' };
    if (state.memory.status === 'proposal') return { type: 'show-memory', label: '审阅经验候选' };
    return { type: 'show-evidence', label: '查看这次任务证据' };
}

function requireCondition(condition, message) {
    if (!condition) throw new Error(message);
}

function selectView(next, view, preserveEvidence = false) {
    next.view = view;
    next.pane = 'workspace';
    if (!preserveEvidence) next.resource = { subject: next.subject, evidenceId: null, document: next.resource.document };
    if (['code', 'waveform', 'review'].includes(view)) next.target = 'linux';
    if (view === 'io') { next.target = 'plc'; next.resource.document = 'line_mapping'; }
    if (view === 'code' && !CHANGES.some(change => change.document === next.resource.document)) next.resource.document = 'frame_reader';
    if (view === 'waveform') next.resource.document = 'frame_reader';
    if (['plan', 'profile', 'memory', 'system'].includes(view)) next.target = 'system';
    if (view === 'memory' && next.memory.subject) next.resource.subject = next.memory.subject;
}

function saveSnapshot(next) {
    next.snapshots[next.subject] = { changes: [...next.appliedChanges], externalRevision: next.externalRevision };
    next.resource = { subject: next.subject, evidenceId: null, document: next.resource.document };
}

// Invalid or out-of-order actions fail before mutating the caller's state.
export function reduce(state, action) {
    const next = structuredClone(state);
    next.notice = '';
    const stage = state.task.stage;
    switch (action.type) {
        case 'select-target':
            requireCondition(TARGETS.some(target => target.id === action.target), '未知的查看目标');
            next.target = action.target;
            next.view = action.target === 'plc' ? 'io' : 'system';
            next.resource = { subject: state.subject, evidenceId: null, document: action.target === 'plc' ? 'line_mapping' : 'frame_reader' };
            next.pane = 'workspace';
            break;
        case 'select-section':
            requireCondition(['project', 'tasks', 'evidence'].includes(action.section), '未知入口');
            next.section = action.section;
            if (action.section === 'tasks') selectView(next, 'plan');
            if (action.section === 'project') selectView(next, 'system');
            next.pane = action.section === 'evidence' ? 'evidence' : 'workspace';
            break;
        case 'select-view':
            requireCondition(['system', 'code', 'waveform', 'io', 'profile', 'plan', 'review', 'memory'].includes(action.view), '未知视图');
            requireCondition(action.view !== 'review' || state.patch, '请先定位故障并生成修复建议');
            requireCondition(action.view !== 'memory' || state.memory.status !== 'none', '尚无经验候选');
            selectView(next, action.view, ['code', 'waveform'].includes(action.view) && ['code', 'waveform'].includes(state.view) && Boolean(state.resource.evidenceId));
            break;
        case 'select-document': {
            const document = DOCUMENTS.find(item => item.id === action.document);
            requireCondition(document, '未知文件');
            selectView(next, document.view);
            next.target = document.target;
            next.resource.document = document.id;
            break;
        }
        case 'view-evidence': {
            const evidence = state.evidence.find(item => item.id === action.id);
            requireCondition(evidence?.layer === '离线回放', '该证据没有时序夹具');
            selectView(next, 'waveform');
            next.target = evidence.resourceTarget;
            next.resource = { subject: evidence.subject, evidenceId: evidence.id, document: 'frame_reader' };
            break;
        }
        case 'select-pane':
            requireCondition(['workspace', 'agent', 'evidence'].includes(action.pane), '未知面板');
            next.pane = action.pane;
            break;
        case 'set-layout':
            requireCondition(['balanced', 'focus'].includes(action.layout), '未知布局');
            next.layout = action.layout;
            break;
        case 'toggle-theme': next.theme = state.theme === 'light' ? 'dark' : 'light'; break;
        case 'set-draft':
            requireCondition(typeof action.text === 'string', '草稿必须为文本');
            next.draft = action.text;
            break;
        case 'send-draft':
            requireCondition(state.draft.trim(), '请先输入任务补充');
            requireCondition(stage !== 'validating', '模拟复验进行中；草稿已保留');
            next.messages.push({ role: 'user', text: state.draft });
            next.messages.push({ role: 'fixture', text: '补充已留在本页。此原型不调用模型；可使用下方动作体验固定的超时排查流程。' });
            next.draft = '';
            break;
        case 'diagnose':
            requireCondition(['fault', 'validation-failed'].includes(stage), '当前阶段不能重复定位');
            next.task.stage = 'diagnosed';
            selectView(next, 'waveform');
            next.notice = '已展开固定诊断示例。接收窗口是候选原因；跨设备因果仍待同步测量。';
            break;
        case 'open-review':
            requireCondition(['diagnosed', 'rejected'].includes(stage), '请先定位故障');
            next.patch = { id: `PATCH-${state.sourceRevision}`, subject: state.subject, available: CHANGES.filter(change => !state.appliedChanges.includes(change.id)).map(change => change.id), selected: state.appliedChanges.includes('deadline') ? [] : ['deadline'], status: 'pending' };
            next.task.stage = 'review';
            selectView(next, 'review');
            break;
        case 'select-change':
            requireCondition(stage === 'review' && state.patch?.status === 'pending', '补丁当前不可编辑');
            requireCondition(CHANGES.some(change => change.id === action.id), '未知变更');
            requireCondition(state.patch.available.includes(action.id), '此变更已存在于当前源码，没有内容差异');
            next.patch.selected = state.patch.selected.includes(action.id)
                ? state.patch.selected.filter(id => id !== action.id) : [...state.patch.selected, action.id];
            break;
        case 'accept-patch':
            requireCondition(stage === 'review' && state.patch?.status === 'pending', '没有待审阅补丁');
            requireCondition(state.patch.subject === state.subject, '预览已过期，请重新定位并生成建议');
            requireCondition(state.patch.selected.length > 0, '至少选择一项变更');
            requireCondition(state.patch.selected.every(id => state.patch.available.includes(id) && !state.appliedChanges.includes(id)), '所选变更没有新的内容差异');
            next.patch.status = 'accepted';
            next.appliedChanges = [...new Set([...state.appliedChanges, ...state.patch.selected])];
            next.sourceRevision += 1;
            next.subject = `fixture-src-${String(next.sourceRevision).padStart(3, '0')}`;
            saveSnapshot(next);
            next.task.stage = 'applied';
            next.notice = '已接受所选模拟变更。新源码对象需独立复验，旧结果保留。';
            break;
        case 'reject-patch':
            requireCondition(stage === 'review' && state.patch?.status === 'pending', '没有待审阅补丁');
            next.patch.status = 'rejected';
            next.task.stage = 'rejected';
            next.notice = '已拒绝建议，模拟源码对象和原始失败记录保持原状。';
            break;
        case 'external-change':
            requireCondition(stage !== 'validating', '请先取消模拟复验');
            next.sourceRevision += 1;
            next.subject = `fixture-src-${String(next.sourceRevision).padStart(3, '0')}`;
            next.externalRevision += 1;
            next.appliedChanges = [];
            saveSnapshot(next);
            if (next.patch) next.patch.status = 'stale';
            if (next.memory.status !== 'none') next.memory.status = 'stale';
            next.task.stage = 'fault';
            next.notice = '已模拟外部重置：接收窗口和日志恢复原始内容，并写入重置版本注释。原预览与旧证据不再适用。';
            break;
        case 'start-validation':
            requireCondition(canValidate(state), '请先接受仍有效的补丁');
            next.task.stage = 'validating';
            next.task.runSequence += 1;
            next.task.run = { id: `fixture-run-${next.task.runSequence}`, subject: state.subject, target: state.task.target };
            next.pane = 'evidence';
            break;
        case 'cancel-validation':
            requireCondition(stage === 'validating', '当前没有运行中的模拟复验');
            next.task.stage = 'cancelled';
            next.task.run = null;
            next.notice = '模拟复验已取消；没有生成通过证据，草稿与所选上下文已保留。';
            break;
        case 'finish-validation': {
            requireCondition(stage === 'validating' && state.task.run?.id === action.runId, '已取消或过期的复验结果');
            requireCondition(state.task.run.subject === state.subject, '复验对象已变化');
            const passed = state.appliedChanges.includes('deadline');
            next.task.stage = passed ? 'validated' : 'validation-failed';
            next.evidence.push({
                id: `E-${String(state.evidence.length + 1).padStart(2, '0')}`, subject: state.subject,
                target: state.task.run.target, resourceTarget: 'linux',
                layer: '离线回放', result: passed ? 'passed' : 'failed',
                title: passed ? '0 / 1000 帧超时（模拟）' : '37 / 1000 帧仍超时（模拟）',
                detail: `${action.runId} · 固定夹具 · 不代表实机结果`, kind: 'simulated-fixture',
            });
            next.task.run = null;
            next.notice = passed ? '模拟回放通过。真实设备与跨时钟域验证仍未执行。' : '仅增加日志不能消除超时。保留失败结果，继续审阅接收窗口修复。';
            break;
        }
        case 'propose-memory':
            requireCondition(stage === 'validated', '需要当前对象的复验结果');
            requireCondition(['none', 'stale'].includes(state.memory.status), '已有经验候选');
            next.memory = { status: 'proposal', scope: '本演示工程', subject: state.subject };
            selectView(next, 'memory');
            break;
        case 'confirm-memory':
            requireCondition(state.memory.status === 'proposal' && action.confirmed === true, '需要明确确认经验内容与范围');
            requireCondition(state.memory.subject === state.subject, '经验候选已过期');
            next.memory.status = 'saved';
            next.notice = '已确认并保留在本页模拟记录中。刷新后重置，未写入长期记忆服务。';
            break;
        case 'dismiss-memory':
            requireCondition(state.memory.status === 'proposal', '没有待确认经验');
            next.memory = { status: 'none', scope: '本演示工程', subject: null };
            selectView(next, 'system');
            break;
        case 'show-review': selectView(next, 'review'); break;
        case 'show-memory': selectView(next, 'memory'); break;
        case 'show-evidence': next.pane = 'evidence'; next.section = 'evidence'; break;
        default: throw new Error(`不支持的原型动作：${action.type}`);
    }
    if (!['set-draft', 'toggle-theme', 'select-pane', 'select-view', 'select-target', 'select-section', 'select-document', 'view-evidence', 'set-layout'].includes(action.type)) {
        next.history.push({ action: action.type, subject: next.subject });
    }
    return next;
}
