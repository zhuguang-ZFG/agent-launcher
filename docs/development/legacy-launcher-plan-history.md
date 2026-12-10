# 已退出的旧启动器开发任务（历史快照）

2026-12-08起不作为Embit派单或产品门禁。下文保留原任务与历史证据语义，不再执行其修复/扩建步骤。

## F02：复现并修复旧工具箱的关键点击阻断

**dependsOn:** F01。

外部桌面环境受阻不阻止 F03 的独立 P0 工作。

**必读:** 责任账 §3 LEG-01/07/08/10、旧 `DESIGN.md`、旧 `docs/UI-DESIGN.md` 中命中/焦点规则、新 UI spec §5、§15.8 的真实操作证据要求。

**文件:** 必读 `src/AgentLauncher.App/MainWindow.xaml`、`MainWindow.xaml.cs`、`MainWindow.Embedded.cs`、`WorkspaceShell.cs`、`App.xaml`；修改仅限实际复现调用链涉及文件。对应回归文件为 `EmbeddedUiChecks.cs`、`WorkspaceShellUiChecks.cs`、`UiChecks.cs` 和 `tests/AgentLauncher.Tests/Program.cs`。`ApiHubWindow.Workspace.cs` 留作旧网关、反代与迁移入口的历史索引。当前按 AP11.01 检查已移出入口在候选 WPF 包中不可达。记录至IMPLEMENTATION/LEG账，不新建平行窗口框架。

**输入/输出:** 输入 F01 包身份/入口清单。每项输出 `page/action/expectedService/hitTarget/availability/reason/observedResult/evidenceRef`；运行/失败/缺依赖分别有反馈，Invoke成功不能代替真实系统指针命中。

**执行步骤:**

- [ ] 1. 建立独立测试配置；若旧生产包不支持安全隔离，先用已有测试脚本构建测试包，不启动真实配置做写操作。
- [ ] 2. 在固定尺寸/DPI下逐个点击关键入口，记录实际坐标、遮挡、焦点、滚动和服务是否收到调用。
- [ ] 3. 对失败入口用已存在控件与事件链定位：检查 hit-test、Overlay、IsEnabled、事件绑定和 UI线程阻塞；先保留复现截图。
- [ ] 4. 增加能观察目标事件/服务结果的回归，确认失败来自已复现原因；不要仅断言某XAML属性的字符串。
- [ ] 5. 只修根因及同调用链同类问题，保留缺依赖的可解释禁用；不要隐藏坏按钮或顺手重构旧架构。
- [ ] 6. 重跑受影响行为、窄窗/深浅/焦点/弹层与真实指针；通知区故障能复现则核对相同版本/环境。
- [ ] 7. 运行相应旧门禁，保存修复前后证据和仍受阻入口；更新LEG单项，不宣称全部工程工具已验证。

**正例:** 鼠标命中可见按钮，服务收到一次请求且状态/结果可定位。**反例:** 工具未安装显示准确原因；被遮挡/灰屏/点击无响应属于失败；前台桌面不可用记受阻，不用自动Invoke替代。

**验证:** 已存在入口 `powershell -NoProfile -File scripts/test.ps1 -ArtifactDirectory artifacts/flash-F02-$flashRunId`；按实际影响可先加 `-SkipUi -SkipBrowser` 验后端，但这不能使真实 UI 用例通过。GUI执行串行且保留完整退出码。

**映射/完成产物:** LEG-01、LEG-07、LEG-08、LEG-10，AP11.01、AP11.02与AP12.02的旧入口对应场景；产物为最小修复、行为回归、实际点击记录和缺陷账，AP新平台整体仍未通过。

**停止条件:** 若需要修改生产模型/设备或管理员动作才能继续，停在具体受阻入口并保留其缺陷；不把等待桌面前台的时间当测试成功，也不终止用户进程腾位置。

**无法复现时的R0出口：** 固定包/配置/DPI及入口后，若实际前台指针验证成功且未复现原故障，保存`not-reproduced`结论、环境差异、覆盖入口和仍未验证项，不做猜测性修复；经独立复核可结束本次复现调查、推进F03，LEG-01/07/08/10仍按实际覆盖保留。仅被前台保护拦截时记blocked，不能以未发送输入的两次失败结案。后续出现新的具体失败证据即重新打开对应缺陷；不能把调查结束写为全部工具完成。



## F01：冻结旧工作基线和可追溯责任映射

**dependsOn:** 无。

**依赖说明:** 对应 R0 的只读起点。

**必读:** [责任账](../../AGENT-PLATFORM-LEGACY-GAPS.md) §1–4、HANDOFF“现有环境与禁区”、根 AGENTS 的旧模块边界；仅按责任账链接读取 IMPLEMENTATION 的相关结果，不通读历史。

**文件:** 读取 `scripts/preview-selection.ps1`、`artifacts/current-preview.json` 及其实际指向包的 `distribution.json`；新增本次 `artifacts/flash-F01-<runId>/baseline.json`；修改 `docs/AGENT-PLATFORM-LEGACY-GAPS.md` 的证据链接和 `docs/IMPLEMENTATION.md` 本次记录。不要编辑选包文件或旧包。

**输入/输出:** 输入为实际 git status、当前选择/manifest、LEG-01…LEG-10。输出基线包含 `runId/sourceIdentity/dirtyPaths/selectedPackage/manifestDigest/evidenceRefs/unknowns`，功能映射包含源行为、旧实现文件、新承接模块、迁移数据、AP/LEG与证据；未知值明确缺失，不能填历史路径当当前事实。

**执行步骤:**

- [ ] 1. 运行只读 `git status --short`，保留本次会涉及的未提交文件清单；不要 reset/clean/stash 他人修改。
- [ ] 2. 读取选择解析器，按其规则检查当前指向和 manifest 摘要；无选择时仅记录既定 fallback，不写回。
- [ ] 3. 核对 App/Worker/配套文件身份及测试钩子声明，记录可证明的包版本；不因文件名含 preview 就认为已验收。
- [ ] 4. 对照责任账引用的历史报告，分别记录历史通过、历史失败、当前未复验；缺文件保留缺失说明。
- [ ] 5. 逐 LEG 映射旧文件、新模块、迁移数据与验收。New API/CCS、反代与外部客户端接管保留历史基线和排除状态。
- [ ] 6. 列出 F02 要复现的工具箱、模型、迁移关键入口及依赖，分清 UI 命中问题和外部依赖缺失。
- [ ] 7. 保存脱敏 baseline 和未完成责任映射；在 IMPLEMENTATION 写本次只读核对的范围，不回填 AP 通过。

**正例:** 当前选择可解析且 hash匹配，得到准确包身份和未完成账。**反例:** selection损坏、包被改、历史证据缺失时记录不可信/缺失；不得静默换到另一个包、关闭旧窗口或删旧记录。

**验证:** 已存在只读入口为 `git status --short`；读取 `scripts/preview-selection.ps1` 后可点源该文件，用 `Resolve-PreviewPackage (Join-Path (Get-Location) 'artifacts/current-preview.json')`取得实际包目录，保存至`$flashPackagePath`，再运行 `Get-FileHash -LiteralPath (Join-Path $flashPackagePath 'distribution.json') -Algorithm SHA256`。未使用新平台脚本；核对baseline身份，不执行生产功能探测。

**映射/完成产物:** LEG-01…LEG-10 的起始映射，AP10.06/R0范围澄清、AP13.01身份基线；baseline和具体入口清单齐全才完成本包，不关闭旧缺口。

**停止条件:** 当前包身份不明或选择损坏时停止启动该包；源码映射仍可继续。发现生产凭据只记录引用和读取边界，不输出正文或猜接管目标。

## Host接入历史交接摘要

以下为清理前HANDOFF首页原文，记录当时的F06已验证范围与开放限制；不是旧UI修复任务。当前状态及下一步以HANDOFF为准。

日期：2026-12-07。交接对象：后续执行Agent。用户已停止OMP，授权Codex接手全部spec的分阶段实现、验证及GitHub合并/CI。F03源码底座、F04双端协议与F05操作账本已完成；F06已验证隔离所有权、单尝试旧根接入、冻结批量、同批共享、全新根与已填充根的显式跨批次共享加入，以及受支持旧Worker在Host仍持有根锁时的账本回滚拒绝。桥接Monitor退出后，当前Host进程以共享读握住已接入账本和Monitor身份，受支持Worker与测试构建的不识别所有权文件开关都不能改写或执行；Host进程释放该锁并删除所有权文件后，恢复的schema 6会再次执行，该退出后回滚保持开放。带发行摘要的更旧发行包本轮只核对清单：公开 Release 为空；本地 CI 包 `artifacts/preview-main-2b227943` 的 distribution.json 摘要与 2026-12-04 记录一致，Worker.exe 与清单内摘要一致，源码干净。该生产构建没有测试数据根开关，入口固定使用用户 LocalAppData，所以没有启动。脏预览和当前选中包没有当作发行包，选中包未改。旧包互斥与回滚仍未验证。计划回滚已能关闭新准入，并把 RootRecoveryIntent 记为 recovery-required。held 的 resource-reservation 保持 held 并被意图引用，其他根不能重领同一工程；未结算的旧尝试不进入 rollback-commit-intent。准备进程退出后，同一 OperationId 可以只读取回原意图；另一操作和普通重开都不改权威字节、账本或根锁。意图同时按 root、物理身份和 fencing token 冻结每条 held resource-reservation，其中包括指向原 rootClaim 的 data-root 占用；改过该令牌后重读返回 OwnerRecoveryRequired，权威字节停在被改过的值。固定协调服务仍缺失，不恢复账本、不释放锁，也不进入 legacy-only。可信固定协调存储与跨SID仍缺实测环境，产品UI、实机与生产迁移尚未完成。
