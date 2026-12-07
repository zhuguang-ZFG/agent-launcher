# Pi Agent 工作台交互记录（F12 step 1）

> 状态：合成原型与夹具走查记录。未做参与者可用性测试——相关字段留空，不以自测代替。
> 全部原型和夹具均为 synthetic：不连接真实模型、设备或 Host；任何「通过」只代表夹具行为，不是产品成功回执。

## 1. 固定对照与来源

- 对照参考：ZCode 工作台固定布局（左工程/目标、中央内容、右 Agent、底部结果），按 `docs/UI-DESIGN.md` 与 `docs/prototypes/chipdeck-workbench/` 落地；不引入常驻工具箱或默认运营中心。
- 设计 token：`docs/prototypes/chipdeck-workbench/workbench.css`（`--page/--bg/--panel/--panel-2/--panel-3/--border/--ink-1..4/--accent/--warn/--down/--code/*`，深浅主题分别定义）；旧版参考 `docs/prototype.html`。
- 字体：`--sans: "Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI","PingFang SC",system-ui`；`--mono: "Cascadia Code",CascadiaMono,Consolas,"Microsoft YaHei UI"`。
- 图标与字标：`docs/assets/chipdeck/manifest.json`（light/dark/monochrome/small 四源与 wordmark），视觉核对用 `preview.html`；导出到 `apps/desktop/resources/brand` 的 ICO/托盘 PNG 归品牌交付（step 1a 受限项），本文件不关闭。
- 关键屏与独立面板：工作台壳层（`workbench.mjs`）含系统概览、代码、波形/证据、Diff 审阅、计划等视图；面板展开随当前对象，缺服务只显示可解释缺项（夹具见 `apps/desktop/src/features/workbench/workbench-layout.ts`）。

## 2. 三条交互原型（合成）

| # | 原型 | 落点 | 覆盖要点 |
|---|------|------|----------|
| 1 | 首次工程检查 | `workbench-journeys.test.ts`（F12.3a 6 探针）+ 原型 E-01「静态检查」证据（`model.mjs`） | 可跳过/重进、逐目标 checked/format-unknown/adapter-missing、缺服务 unavailable 原因、零工程副作用 |
| 2 | 混合双目标证据导航 | 原型 E-02/E-03 与 evidence 视图（打开原始证据、历史只读、返回）+ `task-attention.ts`（F12.6a） | 冻结范围看第三目标不变、同名目标以 id 区分、证据打开返回保留原状态 |
| 3 | 并行待处理 | `task-attention.ts`（F12.6a 16 条混合快照） | 需我处理只列等待批准、已读不解除、双窗口批准解除一处另一处失效、重连未同步拒绝 |

- 失败/受阻/退出返回：缺画像服务 unavailable（3a）、缺波形服务 panel gap 与混合工程复验 blocked（4a-i）、重连未同步 refused（6a）、证据返回恢复原快照（4a-i）。
- 原型工作区为合成夹具：E-01/E-02 为固定回放与示例检查器，E-03 明确「尚无真实设备验证」（not-run）。

## 3. 任务脚本（合成走查）

- 脚本 A（工程检查）：打开工程 → 检查这个工程 → 逐目标结果 → 跳过 → 重新进入复检 → 返回工作台。
- 脚本 B（双目标证据）：双目标执行（合成）→ 查看第三目标（范围不变、同名 id 区分）→ 打开原始证据 → 返回（草稿/焦点/布局不变）。
- 脚本 C（并行待处理）：16 条任务快照 → 需我处理只列 waiting-approval → 标记已读不解除 → 双窗口批准任一解除另一失效 → 重连未同步拒绝操作 → 键盘返回保留范围且不产生新批准。

## 4. 对象 / 状态 / 下一步辨识（夹具观测）

- 对象：目标 id（同名以 id 区分）、证据 subject、任务 promptId；晚返回不覆盖新对象。
- 状态：工程检查 checked/format-unknown/adapter-missing/unavailable；轮次 in-flight/mode-binding-stale/tool-rejected/unknown-dispatch/settled；任务 running/waiting-approval/passed/failed/unknown/cancelled。
- 下一步：不可用与受阻状态一律给中文原因与下一步（补服务、重同步、核对或取消 unknown、显式重新提交），不自动重提、不伪造成功。

## 5. 求助点 / 误操作 / 耗时（留空待实测）

- 参与者求助点：待实测——本阶段未做参与者测试，留空。
- 误操作观察：待实测——留空。
- 任务耗时：待实测——留空。
- 已知待修问题（来自夹具走查，非人类测试）：
  - 真实组件未接线：CommandHelp/命令面板/ModeSelector/WorkbenchShell 均为边界夹具，接线属后续步骤与 S06/S09/S10/S11。
  - step 4a-i 夹具初稿的运营端口间谍在「显式执行」用例误抛，已改为可解除的严格模式（本批修正）。
  - 波形/纯文本证据与真实维护服务联调留 S11；终端与树/任务权威不在此重建。

## 6. 限制

- 本记录只覆盖合成原型与 Node 夹具边界；不把夹具行为当产品验收，不关闭 F12 或任何 AP。
- 真实服务接入后须按同一任务脚本复验，并补第 5 节的人类可用性数据。
