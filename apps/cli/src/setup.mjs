// embit setup 首配（非秘密切片）：--input-file 草稿 + --probe 探測後綁定。
// 合同見 docs/INSTALL.md §3.5/§4：新秘密僅由 --credential-stdin 進入（本版 handler 未交付，
// 全局守衛 CapabilityUnavailable）；本模組只處理非秘密 JSON 與既有 CredentialRef 記錄，
// 不寫明文憑據、不讀取全局 Pi 憑據、不冒充模型健康（未 --probe 恆 healthy=false）。

import { randomUUID } from "node:crypto";
import { copyFileSync, existsSync, mkdirSync, readFileSync, readdirSync, renameSync, statSync, unlinkSync, writeFileSync } from "node:fs";
import { isAbsolute, join } from "node:path";
import { ChipdeckError } from "./errors.mjs";

export const SETUP_INPUT_MAX_BYTES = 64 * 1024;
export const SETUP_PROBE_TIMEOUT_MS = 5_000;

const SECRET_KEY = /api[-_]?key|secret|password|passwd|token|authorization|cookie/i;
const TOP_KEYS = new Set(["dataRoot", "workspace", "provider"]);
const PROVIDER_KEYS = new Set(["id", "protocol", "endpoint", "model", "credentialRef", "budget"]);
const BUDGET_KEYS = new Set(["maxTokensPerRequest", "maxRequestsPerDay"]);
const REF_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;

function invalid(message) {
    throw new ChipdeckError("InvalidInput", `setup 输入不合法：${message}`);
}

function assertNoSecretKeys(value, path = "") {
    if (Array.isArray(value)) {
        value.forEach((item, index) => assertNoSecretKeys(item, `${path}[${index}]`));
        return;
    }
    if (value === null || typeof value !== "object") return;
    for (const [key, item] of Object.entries(value)) {
        if (SECRET_KEY.test(key)) {
            invalid(`字段「${path ? `${path}.` : ""}${key}」疑似秘密材料；新秘密只能走 --credential-stdin（handler 未交付時如實拒絕），非秘密 JSON 不得攜帶`);
        }
        assertNoSecretKeys(item, path ? `${path}.${key}` : key);
    }
}

function boundedString(value, field, max) {
    if (typeof value !== "string" || value.trim().length === 0 || value.length > max) {
        invalid(`字段 ${field} 必須是非空且不超過 ${max} 字元的字串`);
    }
    return value;
}

function positiveInt(value, field) {
    if (!Number.isInteger(value) || value < 1 || value > 2_147_483_647) invalid(`字段 ${field} 必須是正整數`);
    return value;
}

/** 解析並驗證非秘密 setup 輸入；失敗拋 InvalidInput，不寫任何檔案。 */
export function parseSetupInput(raw) {
    assertNoSecretKeys(raw);
    if (raw === null || typeof raw !== "object" || Array.isArray(raw)) invalid("頂層必須是 JSON 物件");
    for (const key of Object.keys(raw)) if (!TOP_KEYS.has(key)) invalid(`未知頂層欄位「${key}」`);
    const provider = raw.provider;
    if (provider === null || typeof provider !== "object" || Array.isArray(provider)) invalid("provider 必須是物件");
    for (const key of Object.keys(provider)) if (!PROVIDER_KEYS.has(key)) invalid(`未知 provider 欄位「${key}」`);
    const id = provider.id === undefined ? "setup" : boundedString(provider.id, "provider.id", 64);
    if (!/^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/.test(id)) invalid("provider.id 只能含字母、數字、點、底線與連字號");
    if (provider.protocol !== "openai-completions") invalid("provider.protocol 僅支援 openai-completions");
    const endpoint = boundedString(provider.endpoint, "provider.endpoint", 2048);
    let url;
    try { url = new URL(endpoint); } catch { invalid("provider.endpoint 不是合法 URL"); }
    if (url.protocol !== "http:" && url.protocol !== "https:") invalid("provider.endpoint 必須是 http 或 https 絕對 URL");
    if (url.username.length > 0 || url.password.length > 0) {
        invalid("provider.endpoint 不得嵌入 username/password（憑據不得落盤到草稿或綁定；新秘密走 --credential-stdin）");
    }
    if (url.hash.length > 0) invalid("provider.endpoint 不得帶 fragment（可能攜帶令牌）");
    for (const name of url.searchParams.keys()) {
        if (/api[-_]?key|access[-_]?token|token|secret|password|passwd|auth|signature|credential|session/i.test(name)) {
            invalid(`provider.endpoint 查詢參數「${name}」疑似秘密材料，拒絕落盤`);
        }
    }
    const model = boundedString(provider.model, "provider.model", 128);
    let credentialRef = null;
    if (provider.credentialRef !== undefined) {
        credentialRef = boundedString(provider.credentialRef, "provider.credentialRef", 128);
        if (!REF_PATTERN.test(credentialRef)) invalid("provider.credentialRef 格式不合法");
    }
    let budget = null;
    if (provider.budget !== undefined) {
        const b = provider.budget;
        if (b === null || typeof b !== "object" || Array.isArray(b)) invalid("provider.budget 必須是物件");
        for (const key of Object.keys(b)) if (!BUDGET_KEYS.has(key)) invalid(`未知 budget 欄位「${key}」`);
        budget = {};
        if (b.maxTokensPerRequest !== undefined) budget.maxTokensPerRequest = positiveInt(b.maxTokensPerRequest, "provider.budget.maxTokensPerRequest");
        if (b.maxRequestsPerDay !== undefined) budget.maxRequestsPerDay = positiveInt(b.maxRequestsPerDay, "provider.budget.maxRequestsPerDay");
    }
    let workspace = null;
    if (raw.workspace !== undefined) {
        workspace = boundedString(raw.workspace, "workspace", 4096);
        if (!isAbsolute(workspace)) invalid("workspace 必須是絕對路徑");
        const stat = statSync(workspace, { throwIfNoEntry: false });
        if (!stat?.isDirectory()) invalid(`workspace 不是現存目錄：${workspace}`);
    }
    let dataRoot = null;
    if (raw.dataRoot !== undefined) {
        dataRoot = boundedString(raw.dataRoot, "dataRoot", 4096);
        if (!isAbsolute(dataRoot)) invalid("dataRoot 必須是絕對路徑");
    }
    return { dataRoot, workspace, provider: { id, protocol: provider.protocol, endpoint: endpoint.replace(/\/+$/, ""), model, credentialRef, budget } };
}

export function readSetupInputFile(path) {
    const stat = statSync(path, { throwIfNoEntry: false });
    if (!stat?.isFile()) invalid(`--input-file 不是現存檔案：${path}`);
    if (stat.size > SETUP_INPUT_MAX_BYTES) invalid(`--input-file 超過 ${SETUP_INPUT_MAX_BYTES} 位元組上限`);
    let parsed;
    try { parsed = JSON.parse(readFileSync(path, "utf8")); } catch { invalid("--input-file 不是合法 JSON"); }
    return parseSetupInput(parsed);
}

/** 顯式聯網探測：GET {endpoint}/models，無憑據標頭；2xx 僅證明 endpointReachable，
 * 另須解析響應列表並核對目標 model 才算 modelVerified（憑據與真實調用從不由此證明）。 */
export async function probeEndpoint(endpoint, { model, timeoutMs = SETUP_PROBE_TIMEOUT_MS, fetchImpl = fetch } = {}) {
    const base = endpoint.replace(/\/+$/, "");
    const target = base.endsWith("/models") ? base : `${base}/models`;
    try {
        const response = await fetchImpl(target, { method: "GET", redirect: "manual", signal: AbortSignal.timeout(timeoutMs) });
        const ok = response.status >= 200 && response.status < 300;
        let modelVerified = false;
        let detail = ok ? `endpoint 探測回應 ${response.status}` : `endpoint 探測回應 ${response.status}（非 2xx）`;
        if (ok) {
            try {
                const body = await response.json();
                const ids = Array.isArray(body?.data) ? body.data.map((item) => item?.id) : [];
                modelVerified = model !== undefined && ids.includes(model);
                detail = modelVerified
                    ? `endpoint 探測回應 ${response.status} 且目標模型 ${model} 在列表中`
                    : `endpoint 探測回應 ${response.status}，但目標模型 ${model ?? "(未指定)"} 不在 /models 列表中`;
            } catch {
                detail = `endpoint 探測回應 ${response.status}，但響應不是可解析的模型列表 JSON`;
            }
        }
        return { attempted: true, ok, endpointReachable: ok, modelVerified, status: response.status, detail };
    } catch (error) {
        return { attempted: true, ok: false, endpointReachable: false, modelVerified: false, status: null, detail: `endpoint 探測失敗：${error?.name ?? "Error"}` };
    }
}

export const SETUP_LOCK = ".setup.lock";
const SETUP_LOCK_STALE_MS = 30_000;

/**
 * 串行化整個 recover→probe→commit：同目錄獨占鎖（wx 建立），拒絕並發事務。
 * 鎖逾期（>30s，事務本身為秒級）視為崩潰殘留，移除後重試一次；釋放時核對 token 防刪他人鎖。
 */
export async function withSetupLock(dir, fn) {
    mkdirSync(dir, { recursive: true });
    const lockPath = join(dir, SETUP_LOCK);
    const token = randomUUID();
    const lockError = () => new ChipdeckError("OperationFailed", `另一個 setup 事務正在進行（鎖：${lockPath}），拒絕並發恢復/提交`);
    const tryAcquire = () => {
        try { writeFileSync(lockPath, `${process.pid}\n${token}\n`, { encoding: "utf8", flag: "wx" }); return true; }
        catch (error) { if (error?.code === "EEXIST") return false; throw error; }
    };
    if (!tryAcquire()) {
        const stat = statSync(lockPath, { throwIfNoEntry: false });
        if (!stat || Date.now() - stat.mtimeMs <= SETUP_LOCK_STALE_MS) throw lockError();
        unlinkQuiet(lockPath);
        if (!tryAcquire()) throw lockError();
    }
    try {
        return await fn();
    } finally {
        try { if (readFileSync(lockPath, "utf8").includes(token)) unlinkSync(lockPath); } catch { /* 鎖已被恢復流程清理 */ }
    }
}

function deterministicJson(value) {
    return `${JSON.stringify(value, null, 2)}\n`;
}

/** 目標是目錄/不可讀時回傳 null（視為不相同），後續 staged commit 以原子失敗路徑處理。 */
function readTextOrNull(path) {
    try { return readFileSync(path, "utf8"); } catch { return null; }
}

function unlinkQuiet(path) {
    try { unlinkSync(path); } catch { /* 清理失敗不掩蓋原錯誤 */ }
}

export const SETUP_JOURNAL = "setup-transaction.json";
const LITTER_PATTERN = /^\.(models|settings|setup-draft)\..+\.(tmp|bak)$/;

const JOURNAL_TARGETS = new Set(["models.json", "settings.json", "setup-draft.json"]);
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * 完整驗證 journal 後才允許任何副作用：精確 schemaVersion、UUID、頂層/條目鍵集、
 * 目標白名單、去重、hadTarget 與備份名的精確關係（backup 必為 `.{name}.{id}.bak` 或 null）。
 * 任何不符（篡改/未來版本/traversal）拋 OperationFailed 且零寫入、保留 journal。
 */
function validateJournal(journal, journalPath) {
    const fail = (why) => { throw new ChipdeckError("OperationFailed", `setup 事務 journal 不合法（${why}），保留於 ${journalPath}；未刪除、未覆寫任何配置`); };
    if (journal === null || typeof journal !== "object" || Array.isArray(journal)) fail("頂層不是物件");
    const topKeys = Object.keys(journal).sort().join(",");
    if (topKeys !== "entries,id,phase,schemaVersion") fail(`頂層鍵集不符：${topKeys}`);
    if (journal.schemaVersion !== 1) fail(`未知 schemaVersion：${JSON.stringify(journal.schemaVersion)}`);
    if (journal.phase !== "staging" && journal.phase !== "commit") fail(`未知 phase：${JSON.stringify(journal.phase)}`);
    if (typeof journal.id !== "string" || !UUID_PATTERN.test(journal.id)) fail("id 不是 UUID");
    if (!Array.isArray(journal.entries) || journal.entries.length === 0 || journal.entries.length > JOURNAL_TARGETS.size) fail("entries 必須是非空且不多於 3 項的陣列");
    const seen = new Set();
    for (const entry of journal.entries) {
        if (entry === null || typeof entry !== "object" || Array.isArray(entry)) fail("條目不是物件");
        const keys = Object.keys(entry).sort().join(",");
        if (keys !== "backup,hadTarget,name,state") fail(`條目鍵集不符：${keys}`);
        if (entry.state !== "pending" && entry.state !== "restoring") fail(`條目 state 不合法：${JSON.stringify(entry.state)}`);
        if (!JOURNAL_TARGETS.has(entry.name)) fail(`目標不在白名單：${JSON.stringify(entry.name)}`);
        if (seen.has(entry.name)) fail(`目標重複：${entry.name}`);
        seen.add(entry.name);
        if (typeof entry.hadTarget !== "boolean") fail(`hadTarget 必須是布林：${entry.name}`);
        const expectedBackup = entry.hadTarget ? `.${entry.name}.${journal.id}.bak` : null;
        if (entry.backup !== expectedBackup) fail(`備份名與目標/id 關係不符：${entry.name}`);
    }
    // 生成器只產出兩種事務：僅草稿，或完整三檔（models→settings→draft 順序提交）。
    // 恢復過程中已完成的條目會被逐個移除，故合法 journal 亦可為完整形狀的後綴（含 phase）。
    // 缺項/子集/重排一律拒絕，避免跳過某檔恢復後刪 journal 留下混合綁定。
    const names = journal.entries.map((entry) => entry.name);
    const exactShapes = [["setup-draft.json"], ["models.json", "settings.json", "setup-draft.json"]];
    const isExactOrSuffix = exactShapes.some((shape) => names.length > 0 && names.length <= shape.length
        && shape.slice(shape.length - names.length).every((name, index) => name === names[index]));
    if (!isExactOrSuffix) {
        fail(`目標集合/順序與生成器不一致：${names.join(",")}`);
    }
    return journal;
}

function writeJournal(dir, journal) {
    const journalPath = join(dir, SETUP_JOURNAL);
    const temp = join(dir, `.${SETUP_JOURNAL}.${journal.id}.tmp`);
    unlinkQuiet(temp);
    writeFileSync(temp, deterministicJson(journal), { encoding: "utf8", flag: "wx" });
    renameSync(temp, journalPath);
}

/**
 * 逐條目恢復並同步縮減 journal（完成一條即原子重寫 journal，崩潰後重跑冪等）：
 * - backup 存在 → rename 還原；還原失敗立即停，保留該備份與 journal（含剩餘條目）並報路徑；
 * - phase=staging 且 backup 不存在 → rename 尚未開始、目標未被動過，跳過該條（合法）；
 * - phase=commit 且 backup 不存在 → 已提交階段備份缺失屬未恢復，保留 journal 並如實報未恢復，絕不刪 journal 假裝完成；
 * - 無備份條目 → 刪除本次新建目標（ENOENT 視為已刪）。
 * 全部條目完成才刪 journal。
 */
function recoverEntries(dir, journal, journalPath) {
    while (journal.entries.length > 0) {
        const entry = journal.entries[0];
        const target = join(dir, entry.name);
        if (entry.backup) {
            const backupPath = join(dir, entry.backup);
            if (existsSync(backupPath)) {
                // 先持久化 restoring 意圖，再做消耗備份的 rename：兩步之間崩潰時，
                // journal 為 restoring+備份缺失即可判定已還原（冪等），不再誤報永久未恢復。
                if (entry.state === "pending") {
                    entry.state = "restoring";
                    try { writeJournal(dir, journal); }
                    catch { throw new ChipdeckError("OperationFailed", `setup 事務恢復失敗：無法持久化條目 ${entry.name} 的 restoring 狀態，備份保留於 ${backupPath}，journal 保留於 ${journalPath}；未執行還原，下次 setup 將重試恢復`); }
                }
                try { renameSync(backupPath, target); }
                catch { throw new ChipdeckError("OperationFailed", `setup 事務恢復失敗：備份保留於 ${backupPath}，journal 保留於 ${journalPath}；條目 ${entry.name} 未恢復，下次 setup 將重試恢復`); }
            } else if (entry.state === "restoring") {
                // 已還原須同時驗證目標存在且為檔案；備份與目標俱失是損壞態，保留 journal 報未恢復。
                const targetStat = statSync(target, { throwIfNoEntry: false });
                if (!targetStat?.isFile()) {
                    throw new ChipdeckError("OperationFailed", `setup 事務恢復未完成：條目 ${entry.name} 處於 restoring 但備份 ${backupPath} 與目標檔案俱不存在，屬未恢復損壞態，journal 保留於 ${journalPath}；未刪除 journal、未聲稱已恢復`);
                }
            } else if (journal.phase === "commit") {
                throw new ChipdeckError("OperationFailed", `setup 事務恢復未完成：備份 ${backupPath} 不存在，條目 ${entry.name} 未恢復，journal 保留於 ${journalPath}；未刪除 journal、未聲稱已恢復`);
            }
            // staging 且備份不存在：備份複製尚未完成、rename 尚未開始，目標維持原狀即正確。
        } else {
            try { unlinkSync(target); }
            catch (error) { if (error?.code !== "ENOENT") throw new ChipdeckError("OperationFailed", `setup 事務恢復失敗：條目 ${entry.name} 的新建目標無法刪除，journal 保留於 ${journalPath}；下次 setup 將重試恢復`); }
        }
        journal.entries.shift();
        if (journal.entries.length > 0) writeJournal(dir, journal);
        else unlinkQuiet(journalPath);
    }
}

/**
 * 下次 applySetup 啟動時的事務恢復：journal 存在表示上次提交未完成落定，整批回滾到備份；
 * 全部還原成功才刪 journal 與殘留 temp/bak；還原失敗保留 journal 與備份並如實拋出路徑。
 * 無 journal 時僅清理同命名模式的殘留臨時檔（staging 階段崩潰、尚未提交任何目標）。
 */
export function recoverSetupTransaction(dir) {
    if (!existsSync(dir)) return { recovered: false };
    const journalPath = join(dir, SETUP_JOURNAL);
    let recovered = false;
    if (existsSync(journalPath)) {
        let journal;
        try { journal = JSON.parse(readFileSync(journalPath, "utf8")); }
        catch { throw new ChipdeckError("OperationFailed", `setup 事務 journal 損壞，保留於 ${journalPath}；未刪除、未覆寫任何配置，請人工核對後移除 journal 再重跑`); }
        validateJournal(journal, journalPath);
        recoverEntries(dir, journal, journalPath);
        recovered = true;
    }
    for (const name of readdirSync(dir)) {
        if (LITTER_PATTERN.test(name)) unlinkQuiet(join(dir, name));
    }
    return { recovered };
}

/**
 * Staged commit（沿用 state.mjs 的 temp+rename 模式）+ journal：
 * 寫臨時檔 → 原子備份現有目標 → 單檔原子寫 journal → 逐個 rename 提交 → 刪 journal（提交點）→ 清備份。
 * 程序中途崩潰時 journal 尚在，下次 applySetup 經 recoverSetupTransaction 整批回滾，杜絕半綁定；
 * 進程內失敗走同一回滾路徑，還原不全時保留備份與 journal 並如實回報路徑。
 */
function commitFiles(dir, entries, { failRenameFor = null } = {}) {
    const txn = randomUUID();
    const staged = [];
    const journalPath = join(dir, SETUP_JOURNAL);
    let journal = null;
    try {
        for (const { name, content } of entries) {
            const target = join(dir, name);
            const temp = join(dir, `.${name}.${txn}.tmp`);
            writeFileSync(temp, content, { encoding: "utf8", flag: "wx" });
            staged.push({ name, temp, target, backupName: `.${name}.${txn}.bak`, hadTarget: existsSync(target), committed: false });
        }
        journal = { schemaVersion: 1, phase: "staging", id: txn, entries: staged.map((s) => ({ name: s.name, hadTarget: s.hadTarget, backup: s.hadTarget ? s.backupName : null, state: "pending" })) };
        writeJournal(dir, journal);
        for (const item of staged) {
            if (item.hadTarget) {
                const copyTemp = `${join(dir, item.backupName)}.${txn}.copy`;
                copyFileSync(item.target, copyTemp);
                renameSync(copyTemp, join(dir, item.backupName));
            }
        }
        journal.phase = "commit";
        writeJournal(dir, journal);
        for (const item of staged) {
            if (item.name === failRenameFor) throw Object.assign(new Error("injected rename failure"), { code: "INJECTED_RENAME" });
            renameSync(item.temp, item.target);
            item.committed = true;
        }
        unlinkQuiet(journalPath);
        journal = null;
        for (const item of staged) if (item.hadTarget) unlinkQuiet(join(dir, item.backupName));
    } catch (error) {
        for (const item of staged) unlinkQuiet(item.temp);
        if (journal) {
            recoverEntries(dir, journal, journalPath);
            for (const item of staged) if (item.hadTarget) unlinkQuiet(join(dir, item.backupName));
            throw new ChipdeckError("OperationFailed", `setup 原子提交失敗已整批回滾（${error?.code ?? "unknown"}）：原配置保持不變，臨時檔已清理`);
        }
        throw new ChipdeckError("OperationFailed", `setup 原子提交失敗（${error?.code ?? "unknown"}）：尚未寫入 journal，未提交任何目標`);
    }
}

/**
 * 寫草稿並（探測通過時）綁定。binding 內容與現有不同且未 --overwrite 時拋 InvalidInput 保留原檔。
 * 回傳 { mode: "draft"|"bound"|"already-bound", healthy, probe, files }。
 */
export function applySetup({ dir, config, probe, overwrite, failRenameFor }) {
    mkdirSync(dir, { recursive: true });
    recoverSetupTransaction(dir);
    const p = config.provider;
    let mode = "draft";
    let healthy = false;
    let bindingEntries = [];
    if (probe?.attempted && probe.ok && probe.modelVerified) {
        const models = { providers: { [p.id]: { baseUrl: p.endpoint, api: p.protocol, models: [{ id: p.model, name: p.model, contextWindow: 8192, maxTokens: 256 }] } } };
        const settings = { defaultProvider: p.id, defaultModel: p.model };
        const modelsPath = join(dir, "models.json");
        const settingsPath = join(dir, "settings.json");
        const modelsContent = deterministicJson(models);
        const settingsContent = deterministicJson(settings);
        const identical = readTextOrNull(modelsPath) === modelsContent
            && readTextOrNull(settingsPath) === settingsContent;
        if (identical) {
            mode = "already-bound";
        } else {
            if ((existsSync(modelsPath) || existsSync(settingsPath)) && !overwrite) {
                throw new ChipdeckError("InvalidInput", "代理目錄已存在不同模型綁定；保留原綁定不覆寫，確認替換請加 --overwrite");
            }
            bindingEntries = [
                { name: "models.json", content: modelsContent },
                { name: "settings.json", content: settingsContent },
            ];
            mode = "bound";
        }
        healthy = true;
    }
    const draft = {
        schemaVersion: 1,
        dataRoot: config.dataRoot,
        workspace: config.workspace,
        provider: { id: p.id, protocol: p.protocol, endpoint: p.endpoint, model: p.model, credentialRef: p.credentialRef, budget: p.budget },
        state: mode === "draft" ? (probe?.attempted ? "probe-failed" : "draft") : "bound",
        healthy,
        probe: probe ? { endpointReachable: probe.endpointReachable ?? probe.ok, modelVerified: probe.modelVerified ?? false, detail: probe.detail } : { endpointReachable: false, modelVerified: false, detail: "未執行聯網探測（未加 --probe）" },
    };
    // 單次 staged commit：綁定與草稿一起提交或一起回滾，杜絕半綁定。
    const draftContent = deterministicJson(draft);
    const draftPath = join(dir, "setup-draft.json");
    const draftUnchanged = readTextOrNull(draftPath) === draftContent;
    const commitEntries = [...bindingEntries, { name: "setup-draft.json", content: draftContent }];
    if (commitEntries.length > 1 || !draftUnchanged) {
        commitFiles(dir, commitEntries, { failRenameFor });
    }
    return { mode, healthy, endpointReachable: probe?.attempted ? (probe.endpointReachable ?? probe.ok) : false, modelVerified: probe?.modelVerified ?? false, probe: probe ?? { attempted: false, ok: false, endpointReachable: false, modelVerified: false, status: null, detail: "未執行聯網探測（未加 --probe）" }, files: [...bindingEntries.map((entry) => entry.name), "setup-draft.json"] };
}
