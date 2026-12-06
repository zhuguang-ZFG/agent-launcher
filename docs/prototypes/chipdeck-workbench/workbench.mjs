import { TARGETS, CHANGES, DOCUMENTS, STEPS, createModel, reduce, primaryAction, evidenceStatus, sourceLines, currentStep, planStatuses } from './model.mjs';

let state = createModel();
let validationTimer;
let noticeTimer;
let composing = false;
let dialogReturnFocus;
const scrollPositions = new Map();
const $ = id => document.getElementById(id);
const escapeHtml = value => String(value).replace(/[&<>"']/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character]));
const stageNames = { fault: '待定位', diagnosed: '待审阅', review: '待审阅', rejected: '已拒绝建议', applied: '待复验', validating: '模拟复验中', cancelled: '复验已取消', validated: '模拟回放通过', 'validation-failed': '模拟复验失败' };
const viewNames = { system: '系统拓扑', code: '源码', waveform: '波形 / 时序', io: 'I/O 映射', profile: '工程画像', plan: '任务计划', review: '变更审阅', memory: '经验候选' };

function notify(message) {
    clearTimeout(noticeTimer);
    $('notice').textContent = message;
    $('notice').hidden = false;
    noticeTimer = setTimeout(() => { $('notice').hidden = true; }, 6500);
}

function dispatch(action) {
    try {
        scrollPositions.set(state.view, $('canvas').scrollTop);
        const oldStage = state.task.stage;
        state = reduce(state, action);
        render();
        if (state.notice) notify(state.notice);
        if (action.type === 'start-validation') {
            const runId = state.task.run.id;
            validationTimer = setTimeout(() => {
                if (state.task.stage === 'validating' && state.task.run?.id === runId) dispatch({ type: 'finish-validation', runId });
            }, 2400);
        } else if (oldStage === 'validating' && state.task.stage !== 'validating') {
            clearTimeout(validationTimer);
        }
        return true;
    } catch (error) {
        notify(error.message);
        return false;
    }
}

function focusIdentity(element) {
    if (!element) return null;
    if (element.id) return { id: element.id };
    if (element.dataset?.focusKey) return { key: element.dataset.focusKey };
    return { element };
}

function restoreFocus(identity, fallback = 'primary-action') {
    if (!identity) return;
    const element = identity.id ? $(identity.id) : identity.key ? document.querySelector(`[data-focus-key="${CSS.escape(identity.key)}"]`) : identity.element;
    if (element?.isConnected && element.getClientRects().length && !element.disabled) element.focus({ preventScroll: true });
    else $(fallback)?.focus({ preventScroll: true });
}

function render() {
    const focusKey = focusIdentity(document.activeElement);
    document.documentElement.dataset.theme = state.theme;
    $('brand-icon').src = `../../assets/chipdeck/icon-${state.theme}.svg`;
    $('theme-button').setAttribute('aria-label', state.theme === 'light' ? '切换深色主题' : '切换浅色主题');
    $('layout-button').setAttribute('aria-pressed', String(state.layout === 'focus'));
    $('shell').dataset.layout = state.layout;
    $('shell').dataset.pane = state.pane;
    $('subject-label').textContent = state.subject;
    const currentAction = primaryAction(state);
    $('primary-action').textContent = `${currentAction.label}  ${currentAction.type === 'cancel-validation' ? '×' : '→'}`;
    $('primary-action').dataset.action = currentAction.type;
    $('task-badge').textContent = stageNames[state.task.stage];
    $('task-badge').className = `badge ${state.task.stage === 'validated' ? 'success' : state.task.stage === 'validation-failed' ? 'danger' : 'warning'}`;
    $('timeline').innerHTML = STEPS.map((name, index) => `${index ? '<span class="step-link" aria-hidden="true">›</span>' : ''}<button data-focus-key="timeline:${index}" data-step="${index}" class="${index === currentStep(state) ? 'active' : ''}" ${index === currentStep(state) ? 'aria-current="step"' : ''}><span class="step-number">${index + 1}</span>${name}</button>`).join('');
    document.querySelectorAll('[data-section]').forEach(button => {
        button.classList.toggle('active', button.dataset.section === state.section);
        if (button.dataset.section === state.section) button.setAttribute('aria-current', 'page'); else button.removeAttribute('aria-current');
    });
    document.querySelectorAll('[data-pane]').forEach(button => {
        if (button.tagName === 'BUTTON') button.setAttribute('aria-pressed', String(button.dataset.pane === state.pane));
    });
    $('agent-pending').textContent = ['review', 'diagnosed'].includes(state.task.stage) ? '· 待审阅' : '';
    $('target-list').innerHTML = TARGETS.map((target, index) => `<button class="target ${state.target === target.id ? 'selected' : ''}" data-focus-key="sidebar:${target.id}" data-target="${target.id}" aria-pressed="${state.target === target.id}"><span class="target-icon">${['◇', 'M', 'F', 'L', 'P'][index]}</span><span><strong>${target.name}</strong><small>${target.detail}</small></span>${target.id === 'linux' ? '<span class="target-warning" aria-label="存在超时记录">●</span>' : ''}</button>`).join('');
    const tabs = ['system', 'code', 'waveform', 'io'];
    if (!tabs.includes(state.view)) tabs.push(state.view);
    $('view-tabs').innerHTML = tabs.map(view => `<button data-focus-key="tabs:${view}" data-view="${view}" class="${state.view === view ? 'active' : ''}" aria-current="${state.view === view ? 'page' : 'false'}">${viewNames[view]}</button>`).join('');
    $('view-context').textContent = `${TARGETS.find(target => target.id === state.target).name} / ${viewNames[state.view]} / ${state.resource.subject}${state.resource.subject !== state.subject ? ' · 历史只读' : ''}`;
    $('canvas').innerHTML = renderCanvas();
    $('canvas').scrollTop = scrollPositions.get(state.view) ?? 0;
    $('agent-content').innerHTML = renderAgent();
    $('messages').innerHTML = state.messages.map(message => `<div class="chat-message"><small>${message.role === 'user' ? '你 · 本页输入' : '示例回应 · 未调用模型'}</small>${escapeHtml(message.text)}</div>`).join('');
    if ($('agent-draft').value !== state.draft) $('agent-draft').value = state.draft;
    updateComposer();
    renderEvidence();
    restoreFocus(focusKey);
}

function header(kicker, title, description, badge = '') {
    return `<div class="canvas-header"><div><div class="section-label">${kicker}</div><h2>${title}</h2><p>${description}</p></div>${badge}</div>`;
}

function renderCanvas() {
    if (state.view === 'profile') return renderProfile();
    if (state.view === 'plan') return renderPlan();
    if (state.view === 'code') return renderCode();
    if (state.view === 'waveform') return renderWaveform();
    if (state.view === 'io') return renderIo();
    if (state.view === 'review') return renderReview();
    if (state.view === 'memory') return renderMemory();
    return renderSystem();
}

function renderSystem() {
    const names = ['传感器节点', '采集桥接', '边缘网关', '产线控制器'];
    const parts = ['STM32H743', 'Artix-7', 'Linux Gateway', 'PLC / IEC 61131-3'];
    const nodes = TARGETS.slice(1).map((target, index) => `${index ? '<span class="node-connector" aria-hidden="true">→</span>' : ''}<button class="system-node ${target.id === 'linux' ? 'problem' : ''} ${target.id === state.target ? 'selected' : ''}" data-focus-key="topology:${target.id}" data-target="${target.id}"><span class="node-type">${target.type}<i></i></span><strong>${names[index]}</strong><small>${parts[index]}</small></button>`).join('');
    return `${header('SYSTEM OVERVIEW', '从信号到动作，看见整条链路', '同一任务里关联代码、接口与证据。选择节点可查看目标上下文。', '<span class="badge neutral">示例工程</span>')}
        <div class="diagram"><div class="node-row">${nodes}</div><div class="link-labels"><span>SPI · 24 MHz</span><span>AXI → UDP</span><span>Modbus TCP · 只读映射</span></div></div>
        <div class="diagram-caption">◇ 4 个目标 · 3 条接口 <span>${state.target === 'system' ? '整条链路' : `当前节点：${TARGETS.find(target => target.id === state.target).name}`}</span></div>
        ${['mcu', 'fpga'].includes(state.target) ? '<p class="callout info">当前节点只有示例画像，未提供源码或波形夹具。打开关联源码 / 波形会切换到 Linux 网关；I/O 映射属于 PLC。</p>' : ''}
        <div class="finding"><span class="finding-symbol">!</span><div><h3>边缘网关：1000 帧中有 37 帧接收超时</h3><p>固定回放 run-042 · frame_reader.c:84 · 接收窗口 8 ms</p></div><button class="text-button" data-action="locate-fault">定位证据 ↗</button></div>
        <div class="analysis-grid"><div class="analysis-column"><h3><span class="claim-mark"></span>已有观察 · 模拟夹具</h3><p>部分完整帧在 8 ms 截止后到达；网关在原窗口内结束等待。原始失败保留在证据区。</p></div><div class="analysis-column"><h3><span class="claim-mark hypothesis"></span>尚待验证</h3><p>MCU 与 Linux 时钟偏差为 ±2.4 ms，无法据此证明跨设备因果；实际板卡尚未连接。</p></div></div>
        ${state.target === 'plc' ? '<div class="callout">PLC 当前仅提供示例 I/O 映射。在线修改、强制输出和安全逻辑变更需要独立现场流程。</div>' : ''}`;
}

function renderProfile() {
    return `${header('PROJECT PROFILE', '先知道工程里有什么', '画像来自固定示例元数据；识别、推断和未知分别呈现。')}
        <table class="info-table"><thead><tr><th>对象</th><th>工程画像</th><th>确定程度</th></tr></thead><tbody>
        <tr><td>MCU</td><td>STM32H743 / FreeRTOS<br>SPI 采样与帧编号</td><td>示例声明</td></tr>
        <tr><td>FPGA</td><td>Artix-7 / Verilog<br>采集缓存与 AXI 桥接</td><td>示例声明</td></tr>
        <tr><td>Linux</td><td>接收服务 / C<br>8 ms 超时策略</td><td>夹具已知</td></tr>
        <tr><td>PLC</td><td>IEC 61131-3 / I/O 映射<br>控制器型号未提供</td><td>型号未知</td></tr>
        <tr><td>时钟关系</td><td>MCU ↔ Linux 偏差 ±2.4 ms</td><td>示例误差，不可比绝对时间</td></tr>
        <tr><td>工具与许可</td><td>真实工具链、FPGA 厂商许可、现场设备</td><td>未检测 / 未连接</td></tr></tbody></table>
        <div class="callout info">当前可继续：浏览示例工程、定位固定故障、审阅模拟变更、回放夹具。真实能力需后续服务与设备验收。</div>
        <button class="button" data-focus-key="profile:plan" data-view="plan">查看这次任务计划 →</button>`;
}

function renderPlan() {
    const statuses = planStatuses(state);
    return `${header('TASK / TASK-024', '只做与这次超时有关的事', '任务固定绑定整条链路与原始失败；浏览其他目标不会重新绑定执行对象。')}
        <ol class="plan-list"><li><span class="plan-number">01</span><div><h3>关联故障与接收路径</h3><p>检查 frame_id、截止时间与波形；明确时钟误差。</p></div><span class="badge neutral">${statuses[0]}</span></li>
        <li><span class="plan-number">02</span><div><h3>审阅最小修复</h3><p>预览逐文件 Diff，允许选择子集或拒绝。原始失败不覆盖。</p></div><span class="badge neutral">${statuses[1]}</span></li>
        <li><span class="plan-number">03</span><div><h3>在新源码对象上复验</h3><p>固定 1000 帧回放；失败仍保留，可取消并重新运行。</p></div><span class="badge neutral">${statuses[2]}</span></li>
        <li><span class="plan-number">04</span><div><h3>补齐现场验证</h3><p>需要实际板卡、同步采集与安全现场条件。</p></div><span class="badge neutral">受阻</span></li>
        <li><span class="plan-number">05</span><div><h3>确认可复用经验</h3><p>限定适用版本、证据与共享范围；确认前仅为候选。</p></div><span class="badge neutral">${statuses[4]}</span></li></ol>`;
}

function codeLines(lines) {
    return `<pre class="code-block">${lines.map(([number, text, className = '']) => `<span class="code-line ${className}"><span class="line-number">${number}</span>${text}</span>`).join('')}</pre>`;
}

function renderCode() {
    const document = DOCUMENTS.find(item => item.id === state.resource.document);
    const historical = state.resource.subject !== state.subject;
    const lines = sourceLines(state);
    return `${header('SOURCE / LINUX', document.name, `gateway/src · ${state.resource.subject} · ${historical ? '历史源码快照' : '当前模拟源码'}`, '<button class="text-button" data-focus-key="source:waveform" data-view="waveform">查看关联波形 ↗</button>')}
        ${codeLines(lines.map(line => [line.number, escapeHtml(line.text), line.text.includes('monotonic_ms() - start') ? 'highlight' : '']))}
        <div class="finding"><span class="finding-symbol">◇</span><div><h3>${document.id === 'trace' ? '日志上下文：帧身份与超时记录' : '接收路径：完整帧预算与零预算保护'}</h3><p>源码与批准 Diff 共用同一固定内容。此示例不代表真实实现或边界测试已交付。</p></div></div>
        ${historical ? '<div class="callout">正在查看历史证据的不可变源码。主任务动作仍绑定顶部当前对象；浏览历史不会推进任务。</div><button class="button" data-focus-key="source:current" data-action="current-source">返回当前源码</button>' : `<button class="text-button agent-link" data-focus-key="source:review" data-action="review-from-code">${state.patch ? '打开当前变更审阅' : '定位并生成当前修复预览'} →</button>`}`;
}

function renderWaveform() {
    const evidence = state.resource.evidenceId ? state.evidence.find(item => item.id === state.resource.evidenceId) : state.evidence.findLast(item => item.subject === state.resource.subject && item.layer === '离线回放');
    if (!evidence) return `${header('DIAGNOSTIC / LINUX', '当前对象尚无波形证据', `${state.resource.subject} · 请复验当前对象，或打开原始失败。`)}<button class="button" data-evidence="E-02">查看 E-02 历史失败</button>`;
    const passed = evidence.result === 'passed';
    const historical = evidence.subject !== state.subject;
    return `${header(`DIAGNOSTIC / ${evidence.id}`, passed ? '当前夹具中的完整帧按时接收' : '完整帧晚于接收截止时间', `${evidence.subject} · ${historical ? '历史只读' : '当前对象'} · 执行目标：整条采集链路 / 事件资源：Linux`, `<span class="badge ${passed ? 'success' : 'warning'}">${passed ? '0' : '37'} 次模拟超时</span>`)}
        <div class="waveform"><svg viewBox="0 0 560 220" role="img" aria-labelledby="wave-title wave-desc"><title id="wave-title">${evidence.subject} 模拟接收时序</title><desc id="wave-desc">在网关时钟上，完整帧约 9.6 毫秒到达，${passed ? '早于 12 毫秒示例预算截止' : '晚于 8 毫秒截止'}。MCU 与网关时钟不确定度正负 2.4 毫秒，不能直接归因。</desc>
        ${passed ? '' : '<rect x="386" y="27" width="70" height="160" class="region"/>'}
        <path d="M106 28V190M176 28V190M246 28V190M316 28V190M386 28V190M456 28V190M526 28V190M106 70H535M106 125H535M106 180H535" class="gridline"/>
        <text x="106" y="16">0 ms</text><text x="238" y="16">4 ms</text><text x="378" y="16">8 ms</text><text x="512" y="16">12 ms</text>
        <text x="6" y="57">RX fragments</text><text x="6" y="112">Frame complete</text><text x="6" y="167">Timeout</text>
        <path d="M106 63H135V42H157V63H208V42H231V63H286V42H309V63H428V42H452V63H535" class="signal"/>
        <path d="M106 118H442V97H466V118H535" class="signal"/>
        <path d="${passed ? 'M106 173H535' : 'M106 173H386V152H410V173H535'}" class="signal fault-signal"/>
        <path d="M${passed ? 526 : 386} 25V191" class="deadline"/><text x="${passed ? 435 : 365}" y="211" class="fault-text">${passed ? '12 ms 示例预算' : '8 ms 截止'}</text><text x="433" y="88">9.6 ms</text></svg></div>
        <div class="waveform-legend"><span><i></i>网关本地事件 · 模拟</span><span><i class="amber"></i>${passed ? '协议预算截止线' : '截止线 / 超过截止时间区间'}</span></div>
        <div class="callout">时钟不确定性：MCU ↔ Linux 偏差 ±2.4 ms。不能仅靠时间重合断言 FPGA 或 MCU 是根因。</div>
        <div class="analysis-grid"><div class="analysis-column"><h3><span class="claim-mark"></span>支持证据</h3><p>${evidence.id}：${passed ? '固定回放 1000 帧全部在示例预算内收齐。' : '固定回放中的 37 个超时帧，在同一网关时钟的截止后才收齐。'}</p></div><div class="analysis-column"><h3><span class="claim-mark hypothesis"></span>边界</h3><p>实际预算需结合帧长与现场时序验证。${historical ? '浏览历史记录不改变当前任务阶段或执行对象。' : '此结果只适用于当前模拟对象。'}</p></div></div>
        <button class="text-button agent-link" data-focus-key="waveform:source" data-view="code">定位对应 frame_reader.c 源码 →</button>`;
}

function renderIo() {
    return `${header('I/O / PLC', '只读映射，保留现场边界', '映射用于解释数据如何进入控制逻辑；当前示例没有任何设备输出动作。', '<span class="badge neutral">未连接</span>')}
        <table class="info-table"><thead><tr><th>源信号</th><th>目标映射</th><th>当前含义</th></tr></thead><tbody>
        <tr><td>frame.valid</td><td>%IX0.0 / DataReady</td><td>完整帧已接收 · 示例</td></tr>
        <tr><td>sensor.value</td><td>%IW2 / ProcessValue</td><td>原始量 → 工程量 · 示例</td></tr>
        <tr><td>gateway.timeout</td><td>%IX0.1 / LinkFault</td><td>接收超时告警 · 示例</td></tr>
        <tr><td>line.interlock</td><td>安全逻辑，未载入</td><td>需要现场资料</td></tr></tbody></table>
        <div class="callout">在线修改、强制输出和安全逻辑变更不属于本任务。真实操作需要独立授权、现场人员与设备状态核对。</div>
        <div class="finding"><span class="finding-symbol">◇</span><div><h3>程序正确与设备动作安全分别验证</h3><p>网关回放通过不能证明 PLC 现场动作安全，也不能关闭设备 / 系统验收缺口。</p></div></div>`;
}

function renderReview() {
    if (!state.patch) return '<div class="workspace-empty">先定位故障，再生成可审阅的变更建议。</div>';
    const pending = state.patch.status === 'pending' && state.patch.subject === state.subject;
    return `${header('CHANGE REVIEW / ' + state.patch.id, '审阅变更，再决定是否采用', `预览对象 ${state.patch.subject} · 当前对象 ${state.subject}`, `<span class="badge ${pending ? 'warning' : 'neutral'}">${({ pending: '待确认', accepted: '已接受模拟变更', rejected: '已拒绝', stale: '预览已过期' })[state.patch.status]}</span>`)}
        <p class="subtle">可选择变更子集。接收窗口修复与诊断日志各自独立；仅添加日志不会修复超时。</p>
        ${CHANGES.map(change => state.patch.available.includes(change.id) ? `<section class="review-item"><label class="review-item-header"><input type="checkbox" data-focus-key="patch:${change.id}" data-change="${change.id}" ${state.patch.selected.includes(change.id) ? 'checked' : ''} ${pending ? '' : 'disabled'} aria-label="选择 ${change.title}"><code>${change.path}</code><span class="diff-count"><span>+${change.after.length}</span><span>−${change.before.length}</span></span></label>
        ${codeLines([...change.before.map((line, index) => [change.line + index, `− ${escapeHtml(line.trimStart())}`, 'code-removed']), ...change.after.map((line, index) => [change.line + index, `+ ${escapeHtml(line.trimStart())}`, 'code-added'])])}</section>` : `<p class="callout info">${change.path}：当前内容已包含该变更，无需重复应用。</p>`).join('')}
        ${pending ? '<div class="review-actions"><button class="button primary" data-action="confirm-patch">接受所选模拟变更</button><button class="button" data-action="reject-patch">拒绝建议</button><span class="subtle">不写入实际文件</span></div>' : `<div class="callout info">${state.patch.status === 'accepted' ? '已创建新的模拟源码对象。旧证据保留并标记不适用，下一步复验当前对象。' : state.patch.status === 'stale' ? '源码对象已变化。请重新定位故障，再生成新的变更预览。' : '拒绝已记录。源码对象与原始失败证据保持原状，可再次打开建议。'}</div>`}
        <details class="advanced"><summary>检查失效预览场景</summary><p>模拟外部重置：接收窗口恢复 8 ms，日志恢复原始调用，并增加重置版本注释。旧快照保留，当前变更需要重新审阅。</p><button class="text-button" data-action="external-change" ${state.task.stage === 'validating' ? 'disabled' : ''}>模拟外部源码重置</button></details>`;
}

function renderMemory() {
    const saved = state.memory.status === 'saved';
    return `${header('EXPERIENCE / PROJECT ONLY', saved ? '已确认的本页模拟记录' : '这条经验，是否值得留下', '确认前只是一份候选。来源、适用范围和未验证条件会一起保留。', `<span class="badge ${saved ? 'success' : 'warning'}">${saved ? '已确认 · 本页模拟' : state.memory.status === 'stale' ? '候选已过期' : '未保存候选'}</span>`)}
        <div class="memory-content"><h3>候选内容</h3><p>对 FieldLink 网关接收链路，完整帧预算替代固定 8 ms 截止后，1000 帧固定夹具回放从 37 次超时降为 0 次。</p><h3>适用条件</h3><p>仅本示例工程，源码对象 ${state.memory.subject ?? state.subject}，相同协议与夹具。不同帧长、板型与协议版本需重新验证。</p><h3>证据与不确定性</h3><p>E-02 原始失败与新对象的模拟回放记录。跨设备时钟偏差 ±2.4 ms；未证明真实硬件根因，也未验证现场 PLC 行为。</p><h3>共享范围</h3><p>本演示工程。未共享到其他工程或任何长期记忆服务。</p></div>
        ${state.memory.status === 'proposal' ? '<div class="review-actions"><button class="button primary" data-action="review-memory">确认内容与范围</button><button class="button" data-action="dismiss-memory">暂不保留</button></div>' : '<div class="callout info">这是一份内存中的设计演示记录；刷新页面后重置。长期记忆服务尚未接入。</div>'}`;
}

function renderAgent() {
    const stage = state.task.stage;
    const initial = stage === 'fault';
    let copy = '<p>故障已关联到 <strong>Linux 接收路径</strong>。完整帧晚于 8 ms 截止，但跨设备时间尚未同步。</p><p>建议先审阅接收窗口修复，再对新源码对象运行同一组回放。</p>';
    let note = '这是待验证假设。时间相关性不等于硬件根因，旧失败会保留。';
    if (initial) copy = '<p>我会从 <strong>37 次接收超时</strong>开始，将日志、源码和时序关联到同一个任务。</p><p>先核对同一时钟上的截止时间，再给出可审阅的最小修改。</p>';
    if (stage === 'review') {
        const available = CHANGES.filter(change => state.patch.available.includes(change.id));
        copy = `<p><strong>${available.length} 个文件的建议已准备好，已选 ${state.patch.selected.length} 项。</strong>${available.map(change => escapeHtml(change.title)).join('；')}。</p><p>仅列出当前源码尚未包含的改动。接受后会创建新的模拟源码对象；拒绝会保留现有状态。</p>`;
    }
    if (stage === 'rejected') copy = '<p><strong>建议已拒绝。</strong>源码对象未改变，原始故障与上下文仍在。</p><p>可以补充约束，或再次打开相同建议进行选择。</p>';
    if (stage === 'applied') copy = `<p>已接受所选模拟变更，当前对象是 <strong>${state.subject}</strong>。</p><p>旧结果不适用于这个对象。下一步对相同的 1000 帧夹具重新验证。</p>`;
    if (stage === 'validating') copy = '<p><strong>正在模拟回放 1000 帧。</strong>此过程不启动构建工具或连接硬件。</p><p>可以继续查看其他目标或编辑草稿，也可以取消；取消后不会生成通过证据。</p>';
    if (stage === 'cancelled') copy = '<p><strong>模拟复验已取消。</strong>已有变更和草稿已保留，没有新增通过记录。</p><p>重新运行时会创建独立的回放身份，旧结果不会混入。</p>';
    if (stage === 'validated') {
        copy = '<p><strong>固定回放：0 / 1000 帧超时。</strong>新结果与原始失败并列保留。</p><p>这只证明当前夹具中的变化。真实设备、跨时钟域与现场控制仍待验证。</p>';
        note = '可以生成经验候选，明确证据与适用范围；确认前不会保存。';
    }
    if (stage === 'validation-failed') copy = '<p><strong>固定回放仍有 37 次超时。</strong>仅增加日志没有改变接收窗口。</p><p>失败记录已保留。可回到诊断并审阅窗口修复。</p>';
    return `<div class="agent-intro"><strong>任务目标</strong><br>找到偶发超时的可验证原因，保留现场控制逻辑。</div>
        <div class="agent-meta"><span class="agent-avatar">✦</span><span><strong>工程 Agent</strong><small>预编写示例回应 · 未调用模型</small></span></div>
        <div class="agent-copy">${copy}</div>
        <ul class="agent-checks"><li><span class="check-icon">✓</span>日志 / 源码 / 时序已关联（示例）</li><li><span class="pending-icon">◷</span>跨设备时间误差 ±2.4 ms</li><li><span class="pending-icon">○</span>真实设备验证尚未执行</li></ul>
        <div class="agent-note">${note}</div>
        <button class="text-button agent-link" data-focus-key="agent:plan" data-view="plan">查看任务范围与完成条件 ↗</button>
        <div class="agent-collaboration"><span class="mini-avatar">R</span><span>审阅角色 · 示例计划</span><span style="margin-left:auto">独立复验</span></div>`;
}

function renderEvidence() {
    const labels = { passed: '模拟通过', failed: '模拟失败', blocked: '未执行', stale: '旧对象' };
    const symbols = { passed: '✓', failed: '×', blocked: '○', stale: '◷' };
    $('evidence-list').innerHTML = state.evidence.map(item => {
        const status = evidenceStatus(item, state.subject);
        const label = status === 'stale' ? `旧对象 · ${labels[item.result]}` : labels[status];
        return `<button class="evidence-row" data-focus-key="evidence:${item.id}" data-evidence="${item.id}" aria-label="${item.id} ${label} ${item.title} 执行目标整条采集链路 ${item.subject}"><span class="evidence-state ${status}">${symbols[status]} ${label}</span><span class="evidence-title">${escapeHtml(item.title)}<small class="evidence-target">执行目标：${TARGETS.find(target => target.id === item.target).name}</small></span><span class="evidence-subject">${item.subject}</span><span class="evidence-layer">${item.layer}</span><span class="subtle">↗</span></button>`;
    }).join('');
    for (const id of ['evidence-count', 'nav-evidence-count', 'evidence-total']) $(id).textContent = state.evidence.length;
    $('run-progress').hidden = state.task.stage !== 'validating';
}

function updateComposer() {
    $('send-draft').disabled = !state.draft.trim() || state.task.stage === 'validating';
    $('draft-status').textContent = state.task.stage === 'validating' ? '复验中 · 可编辑草稿，完成后手动提交' : state.draft ? '草稿已保留在本页 · Ctrl Enter 提交' : '本页草稿 · Ctrl Enter 提交';
}

function showDialog(title, html) {
    dialogReturnFocus = focusIdentity(document.activeElement);
    $('dialog-title').textContent = title;
    $('dialog-body').innerHTML = html;
    $('dialog').showModal();
}

function closeDialog() { $('dialog').close(); }
$('dialog').addEventListener('close', () => { restoreFocus(dialogReturnFocus); });

function openEvidence(id) {
    const item = state.evidence.find(evidence => evidence.id === id);
    if (!item) return;
    const stale = evidenceStatus(item, state.subject) === 'stale';
    showDialog(`${item.id} · ${item.title}`, `<p><span class="badge ${item.result === 'failed' ? 'danger' : 'neutral'}">${item.kind === 'simulated-fixture' ? '模拟夹具证据' : '未执行记录'}</span></p><table class="info-table"><tbody><tr><td>来源</td><td>${escapeHtml(item.detail)}</td></tr><tr><td>执行目标</td><td>${TARGETS.find(target => target.id === item.target).name}</td></tr><tr><td>事件资源</td><td>${TARGETS.find(target => target.id === item.resourceTarget).name}</td></tr><tr><td>源码对象</td><td><code>${item.subject}</code></td></tr><tr><td>当前适用性</td><td>${stale ? '旧对象记录；不能验证当前源码。' : '适用于当前模拟对象。'}</td></tr><tr><td>层级</td><td>${item.layer}</td></tr></tbody></table><div class="callout">原始结果保持不变。查看历史不会推进当前任务；此证据不代表真实模型、构建工具或设备已执行。</div>${item.layer === '离线回放' ? `<div class="dialog-actions"><button class="button primary" data-evidence-location="${item.id}">定位对应源码与时序 →</button></div>` : ''}`);
}

function runAction(type) {
    if (type === 'theme') return dispatch({ type: 'toggle-theme' });
    if (type === 'layout') {
        dispatch({ type: 'set-layout', layout: state.layout === 'balanced' ? 'focus' : 'balanced' });
        notify(state.layout === 'focus' ? '专注布局：保留当前任务、页签和草稿。' : '已恢复标准布局，任务与草稿未改变。');
        return;
    }
    if (type === 'close-dialog') return closeDialog();
    if (type === 'current-source') return dispatch({ type: 'select-document', document: state.resource.document });
    if (type === 'resource-navigation') return showDialog('工程目标与关联文件', `<div class="section-label">工程目标</div><div class="command-list">${TARGETS.map(target => `<button data-navigation-target="${target.id}"><span>${target.name}</span><small>${target.detail}</small></button>`).join('')}</div><div class="section-label" style="margin-top:20px">关联文件</div><div class="command-list">${DOCUMENTS.map(document => `<button data-navigation-document="${document.id}"><span>${document.name}</span><small>${document.target.toUpperCase()} · 示例资源</small></button>`).join('')}</div>`);
    if (type === 'about') return showDialog('关于芯舟 · ChipDeck', '<div class="dialog-brand"><img src="../../assets/chipdeck/icon-light.svg" alt="芯舟图标"><div><strong>芯舟 · ChipDeck</strong><small>0.1.0-alpha.1 · 交互设计原型</small></div></div><p>懂工程、能动手、有证据、长经验。</p><p>围绕混合嵌入式工程的任务工作台。这一原型用于评审主流程与状态表达，所有数据与响应来自本地固定夹具；没有接入真实工程、模型或设备。</p><p>刷新页面会重置本页任务与草稿。F12 正式工作台及领域服务仍待实现与验收。</p>');
    if (type === 'help') return showDialog('体验这一条工程流程', '<p>1. 点击“定位这次超时”，查看波形中的截止时间与时钟不确定性。</p><p>2. 审阅建议，选择要接受的文件，或拒绝并保留原状。</p><p>3. 运行模拟复验，观察新源码对象与旧失败同时保留。</p><p>4. 预览经验候选，再明确确认内容与共享范围。</p><p><kbd>Ctrl K</kbd> 打开跳转面板，<kbd>Ctrl Enter</kbd> 提交本页输入，<kbd>Esc</kbd> 关闭弹窗。布局和主题切换保留草稿与上下文。</p><p>原型只改变本页内存状态；刷新会重置。本页不提供真实部署或设备控制。</p>');
    if (type === 'commands') return showDialog('跳转到当前任务上下文', `<div class="command-list">${[['view', 'profile', '工程画像', '对象 / 已知 / 未知'], ['view', 'plan', '任务计划', '目标与验收条件'], ['view', 'system', '系统拓扑', 'MCU → FPGA → Linux → PLC'], ['evidence', 'E-02', '故障波形', 'E-02 / 8 ms 截止'], ['document', 'frame_reader', '关联源码', 'frame_reader.c / 当前源码'], ['document', 'line_mapping', 'PLC I/O 映射', '只读示例']].map(([kind, value, name, detail]) => `<button data-command-${kind}="${value}"><span>${name}</span><small>${detail}</small></button>`).join('')}</div>`);
    if (type === 'locate-fault') return dispatch({ type: 'view-evidence', id: 'E-02' });
    if (type === 'review-from-code') {
        if (['fault', 'validation-failed'].includes(state.task.stage)) dispatch({ type: 'diagnose' });
        if (['diagnosed', 'rejected'].includes(state.task.stage)) return dispatch({ type: 'open-review' });
        return dispatch({ type: 'select-view', view: 'review' });
    }
    if (type === 'confirm-patch') {
        if (!state.patch.selected.length) return notify('至少选择一项变更后再确认。');
        return showDialog('接受所选模拟变更', `<p>工程：FieldLink / Linux 网关</p><p>预览对象：<code>${state.patch.subject}</code></p><p>选择 ${state.patch.selected.length} 个文件：${state.patch.selected.map(id => escapeHtml(CHANGES.find(change => change.id === id).title)).join('；')}。</p><div class="callout info">接受后生成新的模拟源码对象，旧证据不再适用于新对象。仅改变本页示例，不写入实际文件或设备。</div><div class="dialog-actions"><button class="button" data-action="close-dialog">返回审阅</button><button class="button primary" data-action="accept-confirmed">接受模拟变更</button></div>`);
    }
    if (type === 'accept-confirmed') { closeDialog(); return dispatch({ type: 'accept-patch' }); }
    if (type === 'review-memory') return showDialog('确认经验内容与范围', `<p>保存内容：完整帧预算在固定夹具中消除超时；保留“未验证实机根因”的限制。</p><p>范围：仅本演示工程。来源：E-02 与 ${state.subject} 的模拟复验。</p><label class="memory-check"><input id="memory-consent" type="checkbox">我已核对内容、模拟证据限制与本工程范围。</label><div class="dialog-actions"><button class="button" data-action="close-dialog">继续审阅</button><button class="button primary" id="memory-confirm-button" data-action="memory-confirmed" disabled>确认并保留在本页</button></div>`);
    if (type === 'memory-confirmed') {
        if (!$('memory-consent')?.checked) return notify('请先确认经验内容与范围。');
        closeDialog();
        return dispatch({ type: 'confirm-memory', confirmed: true });
    }
    return dispatch({ type });
}

document.addEventListener('click', event => {
    if (event.target.closest('#skip-workspace')) {
        event.preventDefault();
        dispatch({ type: 'select-pane', pane: 'workspace' });
        $('workspace').focus();
        return;
    }
    const button = event.target.closest('button');
    if (!button || button.disabled) return;
    if (button.dataset.action) return runAction(button.dataset.action);
    if (button.dataset.target) return dispatch({ type: 'select-target', target: button.dataset.target });
    if (button.dataset.document) return dispatch({ type: 'select-document', document: button.dataset.document });
    if (button.dataset.navigationTarget || button.dataset.navigationDocument || button.dataset.evidenceLocation) {
        closeDialog();
        if (button.dataset.navigationTarget) return dispatch({ type: 'select-target', target: button.dataset.navigationTarget });
        if (button.dataset.navigationDocument) return dispatch({ type: 'select-document', document: button.dataset.navigationDocument });
        return dispatch({ type: 'view-evidence', id: button.dataset.evidenceLocation });
    }
    if (button.dataset.view) return dispatch({ type: 'select-view', view: button.dataset.view });
    if (button.dataset.pane) return dispatch({ type: 'select-pane', pane: button.dataset.pane });
    if (button.dataset.section) return dispatch({ type: 'select-section', section: button.dataset.section });
    if (button.dataset.evidence) return openEvidence(button.dataset.evidence);
    if (button.dataset.commandView || button.dataset.commandDocument || button.dataset.commandEvidence) {
        closeDialog();
        if (button.dataset.commandDocument) return dispatch({ type: 'select-document', document: button.dataset.commandDocument });
        if (button.dataset.commandEvidence) return dispatch({ type: 'view-evidence', id: button.dataset.commandEvidence });
        return dispatch({ type: 'select-view', view: button.dataset.commandView });
    }
    if (button.dataset.step !== undefined) {
        const index = Number(button.dataset.step);
        if (index === 3) return dispatch({ type: 'show-evidence' });
        if (index === 5 && !state.patch) return notify('尚无修复预览。先定位故障，再审阅建议。');
        if (index === 6 && state.memory.status === 'none') return notify('经验尚未形成。当前对象复验后可生成候选，确认前不会保存。');
        return dispatch({ type: 'select-view', view: ['profile', 'plan', 'code', 'system', 'waveform', 'review', 'memory'][index] });
    }
});

document.addEventListener('change', event => {
    if (event.target.dataset.change) dispatch({ type: 'select-change', id: event.target.dataset.change });
    if (event.target.id === 'memory-consent') $('memory-confirm-button').disabled = !event.target.checked;
});
$('agent-draft').addEventListener('input', event => {
    state = reduce(state, { type: 'set-draft', text: event.target.value });
    updateComposer();
});
$('agent-draft').addEventListener('compositionstart', () => { composing = true; });
$('agent-draft').addEventListener('compositionend', () => { composing = false; });
$('composer').addEventListener('submit', event => {
    event.preventDefault();
    if (composing) return;
    if (dispatch({ type: 'send-draft' })) $('agent-scroll').scrollTop = $('agent-scroll').scrollHeight;
});
document.addEventListener('keydown', event => {
    if (event.isComposing || composing || event.keyCode === 229) return;
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        if (!$('dialog').open) runAction('commands');
    }
    if ((event.ctrlKey || event.metaKey) && event.key === 'Enter' && document.activeElement === $('agent-draft')) {
        event.preventDefault();
        if (!$('send-draft').disabled) $('composer').requestSubmit();
    }
});

// Read-only snapshot for local interaction verification; this is not a product service API.
window.chipdeckPrototype = Object.freeze({ snapshot: () => structuredClone(state) });
render();
