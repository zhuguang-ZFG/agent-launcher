# Flash 执行计划：R0 / P0 / P1 通用底座

> **For agentic workers:** 按 [共同执行规则](../../AGENT-PLATFORM-EXECUTION.md)、[强制subagent并行编排](../../AGENT-PLATFORM-PARALLEL.md)和 `superpowers:executing-plans` 执行。主Agent同时调度独立任务，每个subagent一次一个包；先核对 dependsOn 的实际产物和证据，任务包编号不是完成状态。

**Goal:** 把仓库输入基线、Pi 源码派生、公共协议/执行权、可恢复会话、真实桌面与 CLI 及独立运行包做到可运行、可验证。

**Architecture:** Tauri 2/React桌面 + 共用CLI/workspace-service + Pi源码派生runtime + Windows .NET10 LTS新Host。RootOwner管理一根数据，HostAuthority复用已有进程/资源权威；不建立第二套Job、批准或幂等账本。

**Tech Stack:** Windows x64、Node24、TypeScript/npm、Tauri 2/React、固定Pi v1.7.0、新Host .NET10 LTS。`runtime/dotnet-host.json`固定新SDK/下载摘要及目标框架；隔离安装、不改旧.NET8项目与全局PATH。所有依赖按实际兼容验证锁定。

**Spec:** [总规格](../specs/2026-12-05-embedded-agent-workbench-design.md)、[公共契约](../specs/2026-12-05-agent-platform-contracts.md)、[原 M1](2026-12-05-embedded-agent-workbench-m1.md)、[完整计划](2026-12-05-pi-agent-platform-development.md)；本文件只细化底座。当前批次与实际状态只在 [HANDOFF](../../AGENT-PLATFORM-HANDOFF.md) 及其指向的证据中维护。

## 使用边界与命令约定

每次只加载共同规则、当前包必读章节、直接上游产物和对应 AP；不要同时展开全部后续模块。每包末尾留下实际改动、命令退出码、证据和限制；不能用字段存在、类型通过、静态样例或模型自称完成代替功能验收。

以下路径均相对仓库根。标“新增”的文件若已存在，先读取并接续，禁止覆盖别人的成果。`vendor/pi/` 仅引入固定源码，不在用户全局配置目录构建；状态测试使用仓库外 `%TEMP%/AgentLauncher-tests-*`，报告在独立 `artifacts/flash-Fxx-<runId>/`。不扫描凭据、清理 worktree、切生产配置或自动提交/推送。

交付范围按总 spec §1.1。保留 MCU/Linux/FPGA/PLC、模型直连、凭据与预算、必要的 HTTP/SOCKS 出站连接和范围内工作区迁移。New API/CCS 内置替代和数据接管、反代与外部 Agent 授权桥按用户移出项处理。原文件、配置与历史证据留存。工程工具并入编辑器、任务和设置，learn 提供嵌入式与项目开发知识。

F01原冻结基线与历史状态不回写；新映射按现行范围由S11承接。F02旧启动器修复已退出当前范围，原任务见[历史记录](../../development/legacy-launcher-plan-history.md)。F12交付Embit工作台，S14/S15验证实际工作区迁移/回滚，S16核对当前支持矩阵；数据/进程保护沿当前AP继续验证。

每次执行包前在当前PowerShell设置 `$flashRunId = Get-Date -Format 'yyyyMMdd-HHmmss-fff'`；下文命令中的 `$flashRunId`由当前shell展开，每次重跑生成新值。新增TS package时同包创建其 `package.json` 与 `tsconfig.json`：F04为`packages/contracts`，F05为`packages/workspace-service`，F07为`packages/agent-runtime`，F09为`packages/prompt-system`，F11为`apps/cli`，F12为`apps/desktop`和`packages/ui`；根workspace登记与引用拓扑同步，不引用尚未存在的入口。

现有命令包括 `scripts/test.ps1`、`scripts/build.ps1`、`node --test tests/prototype.test.cjs`；它们验证旧系统。`scripts/build-platform.ps1`、`scripts/test-platform.ps1` 和 `platform:*` npm scripts 由 F03 创建，之前不可执行。找不到脚本、依赖下载失败、编译器缺失均是入口/环境问题，不能记为目标行为的失败测试。

F03给新构建入口增加`-Phase source|product -OutputDirectory <path>`；source只交Pi源码/模型数据闭包和兼容探测产物，product要求当阶段的runtime/服务/UI/CLI/Host全部存在，缺组件失败。P0/F03只能使用source，不因后续应用尚未实现而构造假桌面包；F12/F13才能验证完整product阶段。phase写入构建manifest，source产物不能被产品启动/发行测试接受。

F03给新测试入口增加`-Suite <name> -ArtifactDirectory <path> -GateScope development|foundation|full-product`，默认development；运行包类测试另必需`-PackageDirectory <path> -PackageManifestDigest <sha256>`，指向本次显式构建的`package-manifest.json`原字节摘要，不猜current-preview或最近目录。构建该套件的实际测试后运行，检查每级退出码；未知suite、零测试、缺文件均失败。development的`-Suite all`只汇总已登记范围；foundation/full-product只接受all并按`tests/platform/gate-requirements.json`的版本化必需suite/AP子场景清单对账，缺登记、缺断言、全skip或必需项未执行/受阻都失败。foundation清单由F03定义、F13收口；full-product清单由S16对照当前全部AP/范围内LEG维护，不能从已发现测试倒推出必需清单。每子场景有owner和`evidencePhase: pre-publication | post-publication`，foundation均为pre；post仅供S16登记AP13.08/.10中必须公开URL的下载/手册路径。post待验时full-product仍未通过；候选发布资格与同字节最终晋级按发行专项分开判定，不增加GateScope或把其他阻断挪到post。报告包含gateScope、requirements摘要、必需/实际套件差异、源码/包摘要、测试数、退出码及未完成项；foundation不要求后续P2–P6场景，但不得宣称full-product通过。

每包都有正常与失败用例；断管、撤权和 unknown 的跨包主场分别是 F07、F05/F08、F05/F06/F10。没有实际网络/设备授权的地方使用明确标 fixture 的本地接收器/进程，不把其计为外部模型或硬件成功。F13 是底座收口门禁，后续正式实现以 F13 通过为依赖；外部验证受阻时允许先做明确独立的准备工作，不能篡改依赖状态。

## F01：冻结 Embit 源码、输入与责任基线

**dependsOn:** 无。

**必读:** 当前HANDOFF、总spec§1、AP10.06/AP13.01；历史处置只在实际兼容/数据保护任务需要时查LEG账，不从旧启动器未勾选项生成新任务。

**文件:** 当前派单的源码/依赖/契约清单、`docs/IMPLEMENTATION.md`与`artifacts/<runId>/baseline.json`；不改真实用户配置或运行包。

**执行步骤:**

- [ ] 1. 保存当前分支/SHA、既有未提交文件清单、本轮allowlist与输入摘要，禁止覆盖并行工作。
- [ ] 2. 核对本轮实际消费的Pi源码、依赖锁、Host/协议及已发布接口版本；缺件明确受阻，不用最新版替代冻结输入。
- [ ] 3. 建立本轮需求→现有AP→owner→行为证据映射；旧启动目录、多窗格、广播/对比组与旧工具箱修复属于退出范围，不放回产品队列。
- [ ] 4. 仅在需要迁移或核对现有执行归属时，读取真实数据根/选中包引用及摘要；保留用户数据与未知进程，不把旧包运行成功作为Embit前置。
- [ ] 5. 校验输入可复核、文件所有权无冲突、原证据未改写，向F03及当前实现包交接；后续输入变化按执行规则§8.3复核。

**验证:** `node scripts/check-agent-context.mjs`核对结构，基线文件逐项核SHA256；它们均不代替产品执行证据。

**映射/完成产物:** AP10.06范围排除及AP13.01输入身份子范围；实际基线、责任与所有权清单。原R0/旧启动器调查步骤仅留[历史快照](../../development/legacy-launcher-plan-history.md)，不重复执行、不改其原结论。

## F02：旧启动器点击修复（已退出）

**scope:** user-removed

**dependsOn:** F01。

旧WPF启动器/工具箱的修复和扩建从当前产品计划删除，不再派发、不作为F13或其他活跃包前置。原步骤保存于[历史任务快照](../../development/legacy-launcher-plan-history.md)，LEG-01/07/08/10及历史AP11/AP12结果不改写。Embit自己的真实指针、托盘、工具和失败恢复由F12/S11/S16按当前AP验收。

## F03：固定 Pi 源码、依赖闭包和基础构建入口

**dependsOn:** F01。

**依赖说明:** 对应 P0 / 原 M1 Task1。

**必读:** 总 spec §2.2/§3、公共契约 §7/§9/§12来源验证、[参考记录](../specs/2026-12-05-agent-platform-references.md)首段与Pi链接、原M1 Task1；不加载硬件驱动说明。

**文件:** 新增`vendor/pi/`、`vendor/pi-model-data/`、`runtime/{pi-upstream,pi-model-data.lock,dependencies}.json`、`runtime/PI-PATCHES.md`、根`package.json/package-lock.json/tsconfig.base.json`、`scripts/{build-platform,test-platform}.ps1`、`scripts/prepare-pi-model-data.mjs`、`tests/platform/runtime/{source-baseline,runtime-compatibility}.test.ts`、`tests/platform/gate-requirements.json`及只用于P0探测的`tests/platform/runtime/electron-probe/{main.cjs,preload.cjs,index.html}`；已有LICENSE/NOTICE只增加实际引入的许可说明。F03 owner独占根锁文件、runtime依赖清单与这些构建入口；F06/F12/F13通过明确交接扩展，不并发修改或等待它们先实现才完成source阶段。

**输入/输出:** Pi清单固定`schemaVersion/repository/tag/commit/license`，Pi为`v1.7.0/fb0fe823539f6d04850f6e34748c01f01f212e1f`。源码与模型目录数据分别锁定：原上游package-lock随固定源码保留，自有root lock单独维护；runtime/dependencies.json固定Node/Electron/npm及实际打包目标、工具版本/下载hash/许可、Pi运行方式和兼容探测引用。source阶段输出`source-manifest.json`与不可变Pi包/模型数据闭包；product阶段输出`package-manifest.json`和全组件，后者到F12/F13才具备。P0兼容probe不依赖应用服务或真实模型账号，未知不写支持。

**执行步骤:**

- [x] 1. 检查目标目录是否已存在并保存差异；从固定官方commit取得源码到隔离目录，核对tag/许可后引入，不携带.git、node_modules或用户配置。
- [x] 2. 创建上游清单与补丁账；原样文件摘要、必要派生补丁及原因分开记录，禁止借格式化抹平上游差异。
- [x] 3. 创建npm workspaces/基础TS配置与独立root lock，保留上游vendor lock，不把vendor workspaces并入apps/*、packages/*；固定Node/npm精确版本和完整性来源。创建platform:typecheck/platform:test/platform:test:desktop映射到实际入口；尚无桌面suite明确不可运行。F03先按已核对engines/支持范围选定一个精确Electron/React/Vite/测试工具组合，将版本/目标平台/下载来源/hash/许可/待验证状态写runtime/dependencies.json，之后才进行该组合的受控下载和probe；不下载未选版本、不扫描最新版尝试直到成功。独立probe只做本地SDK import/有界消息往返、子进程创建/退出与搬移，使用隔离配置、零模型请求，不要求F06/F12业务代码或全产品build。Electron所含Node与独立Node分别记录实际版本/可执行路径；不兼容时明确新候选记录并锁定随包独立Node，不借用户PATH。原生/wasm资源按真实入口验证，不把开发机import成功视为包闭包；失败给确切依赖，不改平台技术栈。
- [x] 4. 建立源码基线测试：错SHA/包版本/缺许可/解析到global pi均失败；先执行并确认针对被测行为失败。
- [x] 5. 先静态核对固定上游脚本并安装锁依赖，必要安装脚本逐项核对，不能全量放开postinstall。该SHA的root build会进入ai的generate-models --strict，catalog/sources会实时读取models.dev/OpenRouter/Vercel/NVIDIA/Radius，且providers/data被上游.gitignore排除；因此普通npm run build不得作为可重现生产构建。F03负责单独取得获许可的有限原始目录快照；获取前固定允许来源/目的地、字节/时限和本地输出，不发模型推理、不读用户账号、不复用生产凭据。记录URL/响应hash/许可/时间到pi-model-data.lock.json；来源许可不明、必要响应缺失或变化未审查时保持受阻，不自动用实时最新结果填空。prepare-pi-model-data只读已锁本地快照，经记录在PI-PATCHES的最小本地source-loader适配运行原生成器，固定生成时间/输入顺序并产出TS聚合/分片、providers/data JSON及其manifest；全部输出hash入锁并核一致性。后续运行上游check:model-data与build:offline，断网重建不得调用fetch，源目录/依赖锁相同但数据锁不同必须产生不同来源身份。包内只包含获许可生成数据/必要运行资源，原始响应是否分发按逐来源许可另核。

  2026-12-05接手核对后的等价官方输入分支：固定Pi源码`nix/model-catalog.json`已经给出不可变typed catalog revision，`nix/package.nix`使用该revision/hash下载、调用原`packages/ai/scripts/hydrate-model-catalog.ts`后`build:offline`并声明MIT。F03默认可采用此官方发布目录，lock v2判别`upstream-published-catalog`，记录精确URL、revision/SHA256、上游pin/hydrator摘要、大小、取得时间和发行许可依据；不称其为7家原始GET响应或证明已重新运行实时生成器。水合仅对已校验的本地文件运行原函数，时间按上游固定1970，既有TS包装保持固定源码字节，provider JSON/manifest及包装摘要全部封存。缺pin/摘要/输出、目录与固定源码不兼容或许可依据改变均失败；不刷新revision或回退实时抓取。raw-responses v1保留给确需自行生成的分支，继续逐来源核权。两者均满足固定离线构建输入/来源可追溯的总spec目标，不要求为采用官方离线打包流程再获取无关原始响应。
- [x] 6. 创建build-platform的source/product判别与逐命令退出检查；F03 source只构建已存在的Pi/probe闭包，product缺F06/F07/F11/F12任一正式组件明确失败，不成功跳过。创建test-platform的source套件及gateScope/精确包输入契约，登记source两份实际测试与future-required清单。development可列尚未实现项；foundation/full-product缺必需套件或收到source阶段manifest必须失败。包目录/hash不符、两个候选包混用、删除登记或全skip均有反例；不得从测试目录现状生成全产品完成条件。
- [x] 7. 验证本地SDK import解析到vendor构建包；将最小构建产物搬到隔离目录，检查无源码绝对路径/symlink/global pi依赖。
- [x] 8. 保存许可/SBOM输入、版本/patch清单、构建命令与限制，为F13独立发行包提供基础。

**正例:** 固定源码构建成功且本地SDK身份与清单一致。**反例:** 缺编译产物/网络下载失败记环境问题；不能改用全局pi“跑通”、修改tag到最新版或删锁文件绕过。

**验证:** vendor引入并核对脚本后执行`npm --prefix vendor/pi ci --ignore-scripts`；本包本地快照脚本创建且输入锁齐全后执行`node scripts/prepare-pi-model-data.mjs --input-manifest runtime/pi-model-data.lock.json`、`npm --prefix vendor/pi run check:model-data`、`npm --prefix vendor/pi run build:offline`，逐次检查退出码。新入口创建后运行`powershell -NoProfile -File scripts/build-platform.ps1 -Phase source -OutputDirectory artifacts/flash-F03-$flashRunId/source`及`powershell -NoProfile -File scripts/test-platform.ps1 -Suite source -GateScope development -ArtifactDirectory artifacts/flash-F03-$flashRunId/check`。清空生成目录但保留已锁快照的受控副本断网重建正常；缺快照、错hash、隐式fetch、缺wasm/native资源与产物被换必须失败。不要现在运行尚不存在脚本。

**映射/完成产物:** AP20.01、AP20.02的源码闭包部分、AP20.04来源基础；固定源码、lock、可用构建/测试入口和实际证据，不能把源码build当桌面打包完成。

**停止条件:** 固定版本无法构建时先记录真实依赖/平台失败，停止依赖该SDK的F09；可继续不依赖SDK成功的协议设计，但不能自行改Pi版本或伪造基线通过。

**Tauri改选后的增量交接（未验收）：** 上述已勾选Electron probe仅是原组合的历史证据，不改写为Tauri通过。F03原owner在runtime/dependencies.json新增独立Tauri/Rust工具、固定Windows x64 WebView2运行时和Node sidecar候选版本/来源/摘要/许可/待验证字段，F12消费具名桥与生命周期，F13冻结实际随包闭包。新增tests/platform/runtime/tauri-probe/仅验证本地受限桥、固定Node闭包、启动/停止/搬移与缺WebView2拒绝，零模型/设备请求；缺具体版本/许可或未跑probe保持未验证，不读取用户PATH补运行时。旧source与已发布schema原字节不重算；product不再携带Electron来补齐Tauri。

## F04：将公共字段变成双端运行时 schema

- [ ] 0a. 后续工程接线子轮次按公共契约§6.2及总spec§6.1.2，在`packages/contracts/src/firmware-inspection.ts`和原双端schema/协商测试发布firmware.inspect精确合同，完整覆盖请求/结果/报告/诊断与额外字段拒绝，冻结ApiContractRef。必需场景：`firmware-inspect-schema-negotiation`（AP22.02，contracts）；不原地扩旧strict schema，不作为F13底座前置。

**本轮契约增量：** 原data/backup契约登记数据§1的BackupPreviewRequest、RestorePreviewRequest、BackupSourceLocator、DataTargetIdentity与RestoreSourceSnapshot；原documents契约登记工程§2的bindingRevision/bindingState、ActiveDocumentExpectation和DocumentBindingTransition。严格样本拒绝未知locator、重复externalRefId、pending目标伪fileId、错误绑定状态/版本；计划消费者沿同一类型，F10/E01/E02交实际持久和恢复，不由Schema测试冒充磁盘行为。公共§14.1的ProtectedConfigurationPreimageRef在原migration/credentials合同登记，S02/S14消费，普通ContentRef不能充当可解密秘密引用。

**dependsOn:** F03。

**依赖说明:** 对应 P0 / 原 M1 Task2。

**必读:** 公共契约 §1–4/§10/§16–18/§23（含§2.3终端与root退出、§16.5输入准入、升级扩展的精确schema协商）、数据生命周期 §1/§4、工程生命周期 §2、原M1 Task2的最新SessionSnapshot/Event定义。

**文件:** 新增 `packages/contracts/src/{session,operations,capabilities,context,egress,workbench,project-lifecycle,terminal,input-admission}.ts`、`src/AgentLauncher.Host/Protocol/Contracts.cs`、`tests/platform/contracts/{session,envelope,terminal,input-admission}.test.ts`、`tests/AgentLauncher.Host.Protocol.Tests/AgentLauncher.Host.Protocol.Tests.csproj`及`Program.cs`、`docs/contracts/agent-platform-v1.md`。C#控制台测试通过编译链接生产Contracts.cs验证，不要求尚未创建的Host进程入口；更新F03脚本登记contracts套件。

**输入/输出:** 使用原 `CommandEnvelope/EventEnvelope/OperationReceipt`、`intentDigest/requestDigest`、完整cursor、`SessionSnapshot.currentOperations/pendingApprovals/terminalReceipts`。RootOwner/HostAuthority、ContextSnapshot、ByteFormat/ChangeSet的字段名按现契约；输出可执行schema/序列化样本，不新增另一种receipt或统一“成功”布尔值。

新增输入准入与终端类型直接沿公共§16.5/§2.3：P1单在途prompt、后续S10的SessionInputEntry身份/模式/状态与输入代际；`draftRevision/submittedContentDigest`；`TerminalTarget{rootId,restoreGeneration,terminalId,terminalGeneration,processClaimId}`、TerminalSnapshot屏幕/游标、writerLease、inputSequence、writeResult和resizeRevision。输入写入PTY与shell执行结果分开，partial/unknown不可归入成功；root退出使用原操作账本与root准入状态，不新建全局停止通道。

**执行步骤:**

- [x] 1. 列每类消息的唯一写者、必需/可选字段、最大尺寸及错误码；将运行/连接状态分开，复制最新契约而非旧样例。
- [x] 2. 写双端合法/非法序列化样本，覆盖缺ID、未知major、非法状态、错operationId/attempt及畸形JSON。
- [x] 3. 实现TS运行时验证和C#独立验证；共享类型不能替代Host验证，错误帧必须零派发。
- [x] 4. 实现1MiB帧限制、32待答控制请求限制与stderr分流；大集合用同水位分页引用，不扩大帧绕过。
- [x] 5. 按M1判别事件实现reducer：accepted不结案，子工具settled只更新对应操作，权威state才改变会话phase。
- [x] 6. 验证旧attempt、重复/乱序/缺序列、epoch改变；分别返回EventGap/StreamReset，不能偷偷跨代应用。
- [x] 7. 固定schema版本、规范化规则和失败样本；后续硬件/扩展仅提供明确未实现能力描述，不能返回available。
- [x] 8. 对双窗口prompt争用、旧输入代际、旧terminal claim/writer lease、部分PTY写入和root drain快照建立双端样本；后续S10的队列/steer字段可先验证schema但能力保持未实现，不能因此放行。
- [x] 8a. 按公共§10.2验证input-invalidated及最低快照水位/revision/admissionEpoch，A取消后持续连接B立即禁新准入，旧快照拒绝，刷新后按权威开关恢复。按§2.3验证TerminalSnapshot必填输入/resize水位与冻结状态，新lease不清零，移交返回同水位快照，partial/unknown仍冻结；实际发布与PTY留F06/F07。
- [x] 9. 按公共§23新增`packages/contracts/src/compatibility.ts`、`tests/platform/contracts/compatibility.test.ts`及`docs/contracts/extension-api-v1.md`，Host协议测试接相同合法/非法样本。固定bootstrap schema、ApiContractRef与协商摘要；新旧端精确schema交集、缺必需合同、错误digest、未知控制字段拒绝和未知事件重取快照均有断言。v1样本保持原字节/语义，不把新可选字段直接塞入旧strict schema；无兼容status/cancel时升级不能激活。这里只验证基础合同，S06插件与S15实际迁移仍开放。
- [x] 10. 在原operations/commands/workbench契约登记公共§10.1.1的ModelRequestLink/ToolEventSource及命令专项§2.1的CommandAvailabilityRequest/CommandAvailability/CommandOverview。新增`tests/platform/contracts/command-availability.test.ts`与模型请求身份样本，验证commandVersion/definitionDigest/action、parametersDraft与query关联字段、缺输入/不支持分支的判别结果；客户端选择revision不冒充资源/权限版本。F04只交严格类型/Schema和错误样本，F08/F09负责普通模型循环，F11/F12负责真实按钮/CLI联调。

**正例:** 同一合法消息在TS与Host独立校验通过且语义一致。**反例:** 旧epoch、缺必需字段、回执ID不符或超大帧被拒绝；错误不会创建进程/消费批准。

**后置扩展Schema交接（F04原owner，AP19.03/AP19.06/AP16.03/AP02.07）：** S06/S10接入前，沿公共§23发布HookDefinition/HookInvocation、subagent执行许可及独立Host进程容量的新严格Schema/精确版本与双端兼容反例，拟增`packages/contracts/src/hooks.ts`、`capacity.ts`及`tests/platform/contracts/{hooks,capacity}.test.ts`，Host接收端同步。拒绝未知事件/结果组合、权限扩大、run/许可错配；冻结旧schema原字节。此为后续增量，不回填已过F04证据，也不令F05/F06基础任务反向等待S06/S10。

**步骤7/9历史证据核对：** 按公共契约§23.4，逐文件登记冻结schema闭包的原件、完整摘要和来源；原件缺失时保留历史通过记录，同时明确当前不能复核的兼容子场景。找回原件后核摘要并运行双端旧新schema/协商测试；新合同另发精确版本，不覆盖原样本或旧门禁摘要。当前具体缺件及调查结果只在HANDOFF和IMPLEMENTATION维护。本项属于既有AP02.06与AP22.02协议兼容验证，不新增AP或改变历史执行事实。

**验证:** F03入口已存在后运行 `powershell -NoProfile -File scripts/test-platform.ps1 -Suite contracts -ArtifactDirectory artifacts/flash-F04-$flashRunId`，先编译两端再运行协议样本；类型检查通过只记为本包部分证据。

**映射/完成产物:** AP02.02/.03/.05/.06/.07/.08与AP12.04输入/终端契约基础，AP22.02协议部分，AP03.04、AP03.05、AP03.06仅字段基础；schema、reducer和双端行为测试。后三项实际编辑行为交P3工程包，其他后续模块未实现的AP保持未执行。

**停止条件:** 文档之间有字段语义冲突先给最小反例并修同一权威定义，不在UI/Host各做兼容猜测；必须新增协议major才能解决时停在契约变更，不能静默破坏现有消息。

## F05：实现 OperationJournal、批准摘要与未知结果保护

**dependsOn:** F04。

**依赖说明:** 对应 P1 操作协调，先以可计数的隔离本地副作用夹具验证。

**必读:** 公共契约 §4/§5/§10.1/§12撤权、原M1 Task2/4、验收AP02.05/AP19.06；工程生命周期§3.2用于理解unknown，完整ChangeSet留给P3。

**文件:** 新增 `packages/workspace-service/src/operations/{journal,digests,authorization,dispatcher}.ts`、`packages/workspace-service/src/store.ts`、`tests/platform/operations/journal.test.ts`、`tests/platform/operations/revocation.test.ts`、`tests/platform/operations/counting-child.ts`；测试副作用仅写隔离计数器，F06再接真实Host，不提前新建生产文件写工具。

**输入/输出:** Approval绑定intentDigest；requestDigest含首次冻结authorizationBinding，OAuth普通刷新只换secretVersion。持久顺序 `prepared→authorized→dispatching→result`；dispatch后无权威结果为effect-unknown/interrupted并保护资源，同OperationId查原冻结记录，不用当前revision重算历史摘要。

**执行步骤:**

- [x] 1. 写规范化摘要测试：字段顺序一致、改实际参数改变intent、Approval自身ID不参与intent、传输端不改变请求身份。
- [x] 2. 实现单写者存储及flush/原子替换，损坏/未来schema拒绝覆盖；在每个持久化点提供测试构建故障注入。
- [x] 3. 实现当前身份/结果读取授权检查后先查OperationId；原请求返回原回执，参数或批准绑定改变返回OperationConflict。
- [x] 4. 将执行意图与批准消费放在一次持久提交中；可计数夹具在该提交后才执行，重复并发提交只产生一次动作。
- [x] 5. 派发前独立记录DispatchDecision，核对当前权限epoch、principal/bindingRevision和有效secret；未派发撤权返回PermissionDenied。
- [x] 6. 注入动作后回执前崩溃，恢复为unknown；同ID或换新ID都不能绕过资源待核对，不能通过删日志解除。
- [x] 7. 演练回执丢失后会话revision/权限epoch推进，再提交原冻结请求；只查原结果，当前读取权限仍有效检查。
- [x] 8. 验证取消/恢复走明确控制或新操作，原历史不覆盖；实际计数器、journal和回执三方对照。

**正例:** 两客户端重复发送同请求，夹具计数为1且回执相同。**反例:** 撤权后未派发动作计数为0；未知结果不能重放；历史请求不是以新epoch重新组装后报冲突或重执行。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite operations -ArtifactDirectory artifacts/flash-F05-$flashRunId`；suite由本包登记，真实崩溃注入只作用隔离子进程，不停止用户CLI。

**映射/完成产物:** AP02.05、AP19.06公共授权部分、AP16.02、AP16.03操作恢复子场景；原子账本、摘要/权限实现、逐故障点结果与零重复副作用证据。AP16完整任务计划/人工变更闭环交P3工程包，插件撤权实调用交P2服务包。

**停止条件:** 持久提交与执行之间出现无法解释的第二写者或次数不符，停止后续自动派发并修根因；不能放宽unknown、重试次数或删除失败用例换通过。

## F06：接通共享 HostAuthority 与单根 RootOwner

**dependsOn:** F05。

**依赖说明:** 对应 P1 / 原M1 Task4，必须先于可写Pi会话创建。

**必读:** 数据生命周期 §4.1–4.3、公共契约 §2.1/§2.3/§3/§5、旧AGENTS中的Job/claim规则、原M1 Task4；按旧模块索引读取实际Worker/Windows执行权代码。旧主窗口默认停止全部只作为旧产品语义，不复制到新Tauri窗口关闭。

**文件:** 新增 `src/AgentLauncher.Host/AgentLauncher.Host.csproj`、`Program.cs`、`Authority/HostAuthority.cs`、`Authority/RootOwner.cs`、`Protocol/PipeServer.cs`、`Terminals/ConPtySession.cs`、`Terminals/TerminalRegistry.cs`、`packages/workspace-service/src/lifecycle/owner.ts`、`tests/platform/host/{owner,terminal-claim,root-drain}.test.ts`；必要复用修改限 `src/AgentLauncher.Windows/Services.cs`、`Native.cs`、`src/AgentLauncher.Worker/Program.cs` 的实际适配点。TerminalRegistry复用本Host的Job/claim与F05账本，不成为第二进程所有者。Windows机器预置与协调服务升级沿同一Host新增`Authority/Provisioning.cs`、`Authority/CoordinatorService.cs`、`Authority/CoordinatorClient.cs`、`Authority/Decommission.cs`和每用户ProductInstallRegistration，Program接入独立`authority plan/apply/status/resume/repair`、受控`authority serve`及decommission计划；原HostAuthority保留机器资源唯一写者，用户Host保留Job/进程所有权。新增`tests/AgentLauncher.Host.Tests/{AuthorityProvisioningChecks,CoordinatorServiceChecks,CoordinatorDecommissionChecks}.cs`并登记原host套件；路径可按现有同职责文件合并，不新建并行机器账本。

**输入/输出:** 使用DataRootIdentity、HostAuthorityDescriptor、RootOwnerBinding、OwnerDescriptor；根锁按真实目录身份，公共槽位/设备/工程/卷容量由同HostAuthority仲裁。状态discovering/claiming/starting/ready/draining/recovery-required；错误OwnerVersionConflict/OwnerEpochStale/HostAuthorityUnavailable/ResourceBusy按契约。

旧Worker共同准入沿本包扩展，文件职责细化为Core `LegacyAdmissionContracts.cs`、Windows `LegacyAdmissionClient.cs`、Worker `LegacyAdmissionBridge.cs`/`LegacyHostedMonitor.cs`/`LegacyEnrollmentHandoff.cs`，以及Host `Authority/LegacyAdmission.cs`/`LegacyEnrollmentPermit.cs`、`Processes/LegacyMonitorSession.cs`、`Transport/LegacyAdmissionPipe.cs`/`LegacyDrainClient.cs`；继续复用原HostAuthority、进程和Job实现。集成验证位于`tests/AgentLauncher.Host.Tests/LegacyAdmissionChecks.cs`及`LegacyEnrollmentChecks.cs`，公共门禁映射由`scripts/lib/platform-host-admission.mjs`收集。全新根与显式已排空旧根的单尝试子范围证据不关闭以下完整步骤，当前进度只在HANDOFF维护。

全新根的冻结批量/同批共享子范围沿相同链路扩展，行为契约见数据生命周期§4.1，独立集成验证位于`tests/AgentLauncher.Host.Tests/LegacyBatchAdmissionChecks.cs`。整批准入须一次提交；各成员槽位独立，共享工程待最后成员确认排空才释放。旧根批量接入、跨批次共享、旧发行入口及恢复/回滚仍逐项核证，不因该子范围通过关闭步骤8或完整F06。

**执行步骤:**

- [x] 1. 追踪既有claim/Job唯一写者，列复用方法与新Host边界；不复制资源仲裁或设备lease数据库，不将旧启动器窗格常量作为subagent配额。
- [x] 2. 创建不引用WPF的新.NET10 LTS console Host，独立SDK及目标框架按runtime/dotnet-host.json固定；接现有Windows边界并将Node进程以挂起创建/归Job/恢复顺序托管。旧.NET8模块的复用引用/源码边界须实际编译验证，不默改旧项目框架。
- [ ] 3. 实现HostAuthority发现/身份验证及RootOwner原子claim；校验SID、boot、进程创建时间/摘要、endpoint和两层epoch。
  **F06 RootOwner logon-session contract (step 3):**
  1. **范围/触发：** 服务进程与用户Host运行在不同Windows AuthenticationId下，但共用同一物理root与原HostAuthority。Coordinator不得启动用户Host/工具；用户Host创建root binding，Coordinator验证并保存。
  2. **签名：** `RootOwnerBinding.ownerLogonSessionId?: string`；新binding必填1–20位ASCII十进制LUID字符串，旧持久binding可省略。Host C# binding、shared TS interface与严格JSON Schema同名同语义。
  3. **合同：** `RootOwner.Prepare`从OS验证的当前用户进程证据取LUID；`root.admit`只比较请求值与认证管道peer的OS SID/LUID及原authority ID/epoch后持久化。Host准备/注册的child process和恢复claim均对比owner binding中的LUID，而非Coordinator服务的LUID；owner field 缺失时仅旧claim按旧authority-process LUID解释。owner descriptor中原有ProcessIdentity仍绑定实际创建RootOwner的用户Host，不以binding字段替代。
  4. **校验/错误：** 格式错误->`InvalidInput`/`InvalidContract`；peer SID/LUID与binding不符、authority/epoch不符->`OwnerIdentityMismatch`且coordination record不变；持久claim的boot/SID/LUID与binding不符->`OwnerRecoveryRequired`；旧binding无该字段按旧进程身份校验，不能凭新请求补写/迁移旧owner。
  5. **正/基线/反例：** 正：Coordinator与root owner LUID不同，owner LUID匹配peer时准入成功；基线：同进程旧binding仍按旧authority身份可读；反：同SID但另一个LUID或伪造LUID不得获得root admission/child claim。
  6. **必需回归：** shared schema允许旧binding缺字段、接受合法十进制并拒绝空/非数字/超长；Host root.admit用认证peer拒绝错LUID且零record变更；process-claim回归令owner/Coordinator LUID不同并证明child只按owner LUID接受，错owner和旧binding的边界各有断言；重开Coordinator时对持久claim应用相同身份规则。
  7. **错误与正确：** 错误：比较child.LUID==Coordinator.LUID，造成服务代RootOwner判定用户进程归属；正确：peer LUID在root admission时冻结到RootOwnerBinding，child及claim恢复引用该冻结身份，服务只保留/核验原HostAuthority claim。
  **F06 user-Host process/Job registration contract (step 3a prerequisite):**
  1. **Ownership:** `root.admit` freezes the OS-observed `ProcessEvidence` of the exact pipe peer as this binding's RootOwner process in the original authority record. The user Host retains the root lock, child process/thread handles, and original Job handle; the Coordinator never creates the Host or child and never receives a primary-thread resume handle.
  2. **Registration:** `root.process.register(owner, claim, jobHandle)` authenticates the exact frozen RootOwner peer before parsing capability-bearing fields, pins that peer while duplicating the Job, and treats the transmitted numeric handle only as a transient lookup in that peer's handle table. It retains only `JOB_OBJECT_QUERY | JOB_OBJECT_TERMINATE` Job access plus an exact child `SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION` witness. It verifies OS child evidence against the claim, owner SID/AuthenticationId/boot, exact Job membership, KILL_ON_JOB_CLOSE, and disabled breakaway; validates root/operation/resource uniqueness; then publishes the claim before returning. No raw handle value is persisted.
  3. **Resume/drain ordering:** the claim records a monotonic resume stage. `root.process.beginResume` persists `resume-intent` under the original authority lock before replying. Only the same live Host may then call its locally retained primary thread once; after successful return it submits `root.process.completeResume`, which persists `resume-reported`. While intent is unresolved, drain returns `ResourceBusy` without publishing a drain; if drain committed first, beginResume refuses. Query uses the original claim/operation identity and never replays resume. An unresolved claim remains fenced until verified exact-Job termination and empty proof or authorized recovery.
  4. **Stop/recovery:** Coordinator-directed stop uses only the retained restricted Job capability, waits for the exact Job to become empty, then persists `stopped` and releases linked resources. Host exit alone is not stop proof. Service restart cannot rebuild handles from record/PID/name; unavailable custody leaves the original claim and resources held/recovery-required. Existing schema-16 records remain readable, but missing RootOwner peer evidence is never inferred from a reconnect request; new external process claims use schema 17.
  5. **Errors/regressions:** peer/root/SID/AuthenticationId/boot mismatch or invalid Job/child association is rejected without record change; duplicate/conflicting operation is `OperationConflict`; drain during `resume-intent` is `ResourceBusy`. Isolated tests must authenticate an actual pipe peer; reject another process and mismatched SID/session; prove the duplicated object is the original exclusive leaf Job with the exact child; cover drain-first and resume-intent-first order, lost reply/query without a second resume, and settlement only after verified Job emptiness.
- [ ] 3a. 按数据生命周期§4.1交付最小机器预置与service-upgrade组件：`authority plan`只读冻结固定位置/身份/ACL/组件摘要，`apply`只接受调用者已明确取得的管理员权限及原计划摘要，建立固定SCM服务`Embit.Coordinator.v1`与受保护payload/机器存储；`status`只读，`resume`可续同一service-upgrade OperationId的任一已持久阶段，包括准入关闭、draining和handoff，`repair`仅续原预置操作中已证明安全的阶段。独立升级计划冻结原provisioningId、authorityId/epoch、SCM配置、当前及目标payload摘要、协议兼容和受影响claims；准入关闭或排空阶段中断时，同ID resume继续核对/排空，活动或unknown execution claim使准入保持关闭并阻止handoff。服务接管须沿同一记录flush、交接锁并保留原authority/claims，失败按原OperationId恢复旧payload，不能清claim或创建空权威。服务不启动用户Host/工具；只接受按已登记process/job claim绑定的受限查询/同步/定向终止句柄，不建新进程。受管Job设置KILL_ON_JOB_CLOSE、禁止breakaway，Host与服务句柄全关闭后由OS排空；服务不可用时保留原记录、claims和恢复状态。首次记录、受信文件、SCM与ready发布顺序可恢复；预置/升级中断或服务/目录单边残留不得当空环境重建，不清claim。运行时从SCM、受保护部署清单及实际token/image/pipe取得可信进程证据，不能信自报PID。
- [ ] 3b. F06直接构建同源Host，用管理员明确审阅的本地精确payload摘要在独立Windows环境验证预置前拒绝、预置后普通用户准入、第二SID身份隔离、并发/取消/崩溃/坏ACL或服务身份与恢复保全；本地信任标注admin-reviewed-digest，不伪称正式签名发行。另核对v1→v2升级、目标服务接管同一authority与claims、兼容性拒绝、准入关闭/draining/handoff各持久边界崩溃、`authority resume --operation-id <原ID> --plan-digest <原摘要> --accept-plan`从任一已持久阶段恢复及健康失败后精确回退原payload/原记录。Host/Coordinator分别终止与同时终止时核验job query handle、KILL_ON_JOB_CLOSE、breakaway拒绝及无遗留进程；Coordinator不可用期间尝试启动实际旧Worker，接入schema不得被改写或执行。隔离管理员环境缺失时仅对应实测受阻。该最小组件不依赖F13产品包、S12下载、S15升级或S16安装器；后续F13封装，S12/S16消费同一入口，不能用安装产品才能预置的循环前提。
- [ ] 3c. 支持`authority plan --action decommission`和同计划摘要的apply/status/resume。安装首启/升级在机器记录中登记ProductInstallRegistration，只有同SID原UninstallPlan提交后撤销。退役计划从原HostAuthority盘点全部SID的安装登记、roots、RootOwner、操作、Job、claim、pin、迁移/安装意图；任何active/unknown/不可核对项目及held/unknown execution或非data-root resource claim阻止关闭准入。静止data-root rootClaim按物理身份转入retirement tombstone并标记rebind-required。逐项冻结保留数据并需rebind；F06本包只验证原始保留根、数据根claim/tombstone、SCM退役与同锁恢复，不执行擦除或要求未来DataErasePlan回执。已擦除根的expectedAbsent证明和根外擦除水位由S13/S16在消费F06退役服务后，使用同一operationAuthority下实际DataErasePlan/Receipt端到端验证，不能伪造synthetic tombstone，也不能成为F06前置。F06真实管理员隔离Windows仍覆盖服务停启/SCM删除/机器payload清理各提交点中断、原OperationId恢复、服务停止前后的claim不变、全机用户数据未改写及受保护retirement tombstone；未来重装对已核验tombstone走显式provision分支，经同authorityId更高epoch恢复服务并由原SID逐根rebind，核对rootClaim新令牌。
- [ ] 4. GUI/CLI同时连接同根时只有胜者创建后台；败者连接或有界受阻，不各占一个域写锁。
- [ ] 5. 两根同时竞争当前冻结档案的进程资源、同工程/设备夹具及同卷预留；断言共用权威，RootOwner不能自行给第二份额度。
- [ ] 6. 注入owner创建中崩溃/PID复用/旧发现文件/双版本，未证明旧owner终止保持recovery-required，心跳超时不接管。
- [ ] 7. 验证管道ACL/实际进程身份，跨SID根排他；无法建立经验证的公共仲裁时拒绝相关执行，保留只读诊断。
- [ ] 8. 跑受影响旧托管停止/资源回归并保存claim/Job/握手证据，确认旧生产包和进程未被切换。
- [ ] 8a. 在唯一Host实现ConPTY创建/ready/输出排空/resize/write/close原语，绑定TerminalTarget和Job进程树；校验root、restore/terminal代际及写者lease，close只作用原processClaimId。输入写操作在原Journal登记后执行，返回written/partial/rejected/unknown与writtenBytes；partial不重试剩余字节，unknown不重发，ACK丢失可按原ID查询。
- [ ] 8b. 实现root drain准入屏障：与该root任务/runtime/终端/输入创建共用协调域，先冻结新准入再取得待收尾集合；恢复后仍为draining，其他root与共享Host继续服务。输出/查询/既有停止控制不被屏障阻塞；不能复用旧全局StopAll误杀旧App或用户CLI。

  步骤8b可先独立交付认证屏障/查询子范围：最小前置为F05原操作身份、F06已验证RootOwner/Job/WorkspaceBootstrap私有启动通道；在原HostAuthority同步域及原记录中持久化RootDrainIntent，冻结原writer claim与该根process/terminal/resource身份，同OperationId仅读原意图。Host只核验自己持有的普通操作身份，F07公开stopRootAndExit前须与原WorkspaceStore/F05账本统一，不能声称跨会话全域唯一。文件沿HostAuthority/RootDrain、AuthorityPipe、WorkspaceBootstrap及Node lifecycle/root-drain、operations/authority-root-pipe、bootstrap；测试为RootDrainControlChecks和tests/platform/host/root-drain.test.ts，验证真实隔离Node认证往返、断管原ID查询、持久失败屏障不撤销和另一root继续。此子范围保持writer存活，不发布停止完成或代造RootDrainSnapshot.currentOperations；会话结算、输出尾部保存、最终停止writer及完整恢复仍按F07步骤8d与本包余项验收。
- [ ] 8c. 用真实隔离shell和子进程验证ANSI/UTF-8分片、尺寸、输入计数、ACK丢失、写一部分后故障、终端关闭排空；与另一root的长任务并行执行drain，核对其claim仍活跃。保持Host套件非零发现并保存进程树/输入写回执。
- [ ] 8d. 验证旧Worker回滚事务及Host进程消失后的恢复：分别注入计划退出、Host强制终止、Coordinator服务重启/同时终止和每个持久提交点崩溃。Host死亡时核对受管Job的KILL_ON_JOB_CLOSE与breakaway禁用，job members归零或保留RecoveryRequired；Coordinator不可用时根仍是接入schema且新Host不得启动，实际旧发行包必须fail-closed。用原RootRecoveryIntent/OperationId核对root/job/lock身份、原rootClaimId及其物理根resource-reservation状态、所有attempt/claims、旧账本和旧包摘要；rollback-commit-intent前必须结算所有execution claim及副作用，held/unknown的执行claim阻止提交，resource-reservation claims则按原身份保留为held recovery-custody reservation并持续占用额度。提交前还须证明冻结目标在旧schema下的执行准入：普通monitor/run/resume不得绕过同一authority；无受管桥接且能恢复本地调度的旧包拒绝为安全回滚目标，保持recovery-required和接入schema，不能靠UI标记只读放行。安全只读目标零新增执行；具备已验证桥接的目标每次新操作仍走原authority/grants/claim/fencing/槽位准入，custody reservation不授权新execution。commit-intent先持久化，精确旧schema同目录原子替换是legacy-only线性化点，重复恢复只收敛原结果，execution claim不复活。分别验证替换之前/之后崩溃；替换后与另一根竞争此前未预留工程/设备和最后槽位，确认公共仲裁拒绝冲突且不超16，并验证authority不可用时零新执行。不能手工删除文件或恢复旧账本。真实旧发行包或准入证据缺失则该分支受阻，当前Worker测试开关不替代；本条不派生独立旧产品调度器。

**步骤8d的重新接入边界：** legacy-only只恢复冻结历史数据可访问性，普通入口保持零新增执行。受支持桥接必须先完成既有显式重新接入，核清旧写者/资源并把rootClaim以更高fencing token原子转交给当前RootOwnerBinding，才可按步骤5验证新操作与另一根的公共准入竞争。回滚提交本身不创建RootOwner、不重启新Host、不恢复旧execution claim；重新接入与回滚使用各自原操作回执，不把后者的成功当作前者已完成。

**正例:** 两客户端同根连接同owner，两根共享同authority。**反例:** owner活着但握手挂起、资源unknown、旧epoch回调或不兼容版本都不能创建私有authority放行。

**Host命令异常出口（AP02.07，沿公共§2.2）：** 进程入口保留各命令正常返回及SCM服务退出码；仅对漏出的普通异常输出固定脱敏stderr，绝不回显异常消息、任意错误码、参数或路径，不向可能已部分写入的stdout补第二份JSON。已知OwnerRecoveryRequired/HostAuthorityUnavailable保持退出4；其余未分类异常及未取得确认的取消返回5，不能宣称副作用未发生或已停止。输出管道失败仍非零退出，不重跑命令或诊断写入；OutOfMemoryException、StackOverflowException和AccessViolationException不降为普通业务错误。测试须覆盖异常前已有一次副作用、正常退出码保真、敏感错误文本、诊断流再次失败及致命异常传播。此出口不是持久操作回执；apply/repair的恢复仍须查询原记录并遵循步骤3a。

**首次apply内部编排（AP02.07）：** 在观察或写入前校验并复制原完整计划、OperationId及明确接受的精确计划摘要。已有可信原记录时只核对同操作、同计划和原阶段，不重建、不自动repair或重启；原记录忙、不可读、目录/SCM单边残留或摘要冲突均不能落入全新创建。首次链路依次使用原记录创建、payload意图/物化/提交、SCM意图/原创建句柄登记/提交、原锁handoff及单次启动；每个意图先持久化再执行相应外部副作用。创建调用一旦发出，异常或取消按结果可能已发生处理，不能从上一个返回阶段推定当前持久阶段。失败只关闭保留句柄，不删除现场、不写第二账本；清理失败也不能报告成功，须保留原失败步骤。只有可核对原记录的读取才返回其阶段，StartService返回只表示启动已请求，authorityReady/executionAvailable保持false。内部编排与合成故障注入不替代CLI/bootstrap、明确repair、最终回执观察或真实管理员/第二SID部署验收。

**步骤3a/3b首次预置验证矩阵（AP02.07）：** 以下把数据生命周期§4.1的既有要求落实为断言；不新增持久状态或第二恢复入口。每例保留原OperationId/计划摘要、目录与锁身份、持久阶段、SCM/进程事实及副作用调用计数。当前实现中的阶段名须映射到对应提交边界，不能仅用最后一次成功断言覆盖中间故障。

| 注入边界 | 必需断言与恢复出口 |
|---|---|
| 固定目录已创建、首份记录尚未持久 | 无法证明归属时RecoveryRequired，保留现场；不清空重建，不把此状态列为自动resume成功 |
| 原记录持久后、payload部署或SCM登记前后 | 核对原记录与精确物理后态；重复apply仅查询原回执，repair只按已批准的repair计划续已证明安全阶段；错摘要/身份、单边残留或未知结果保留恢复状态，不重复创建 |
| 待交接记录flush前后、helper释放原锁前后 | 未完成持久交接不启动服务；释放原锁后才允许服务接管；旧helper不能继续写，持锁等待与双写者均被拒绝 |
| 服务启动调用前后、返回丢失或状态不明 | 启动请求不等于provisioned；重复apply/status不再次启动，核对原SCM与实际进程/原记录，未知结果不重放 |
| 服务取得原锁后、provisioned提交前后 | 只允许匹配原nonce/计划/payload及OS服务身份的写者续办；回执丢失查询原结果，错服务/替换锁拒绝，未完成前根和资源准入保持关闭 |
| 机器预置回执已存在、原用户安装尚未继续 | 机器预置成功不代表产品安装或业务执行可用；F06提供同操作可查询回执，F13/S16分别验证封装与setup返回原用户上下文的实际交接 |

上述夹具、软件集成、管理员部署与第二SID实测分别记录；缺实际环境只阻对应分支。service-upgrade任一持久阶段的同ID resume及根回滚另按步骤3b/8d验证，不将首次预置repair、升级resume和旧根回滚混作同一恢复路径。

- [ ] 10. 后置subagent准入交接（F06原owner，AP02.07）：消费F04新版capacity Schema，在原`Authority/SharedResourceClaims.cs`、原HostAuthority持久记录及Node受管调用中分别关联非根run执行许可与实际进程claim，不改旧Core的窗格常量冒充扩容。拟增`tests/AgentLauncher.Host.Tests/SubagentCapacityChecks.cs`及`tests/platform/host/subagent-capacity.test.ts`；验证跨根共享许可、根run不伪装后代/后代不伪装根、许可与进程恢复幂等、关闭派发/等待交接/真实退出的各提交边界及unknown保留。S10再消费真实服务验证当前配置N个活跃后代（默认4）；full-product绑定`subagent-runtime-claim-capacity-separation`，foundation既有Host门禁不等待后置S10。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite host -ArtifactDirectory artifacts/flash-F06-$flashRunId`；旧回归使用已存在test.ps1独立ArtifactDirectory。跨SID环境未提供时该场景受阻，不用同账户模拟计通过。

**映射/完成产物:** AP02.07、AP05.05资源仲裁基础、AP13.06跨根预留基础、AP12.04终端claim/root退出Host部分；Host/owner/ConPTY、最小机器协调服务与独立预置入口、受保护部署/身份合同，及并发/崩溃/身份拒绝与零重复输入证据。机器预置真实证据关联AP02.07，F13/S16消费后分别补AP13.07/.10，不因预置设计补全关闭F06。终端屏幕恢复交F07、实际xterm/托盘交F12，真实硬件排他仍留P4。

**停止条件:** 无法证明唯一Host/Job权威时停止创建可执行runtime；不要靠kill所有Node、强删锁、运行时提权或新空数据根绕过。步骤3a独立明确授权的机器预置只建立受信前提，不授予模型/工具管理员执行权。

## F07：实现会话事件、断管重连与权威恢复

**dependsOn:** F06。

**依赖说明:** 对应 P1 / 原M1 Task2/4。

**必读:** 公共契约 §1/§2.3/§5/§10.2/§11.3/§16.5、原M1 Task2最新类型及Task4、UI spec §3.1/§4.2/§6.2/§7；数据生命周期§2.3只读恢复代际规则。

**文件:** 新增 `packages/workspace-service/src/{sessions,events}.ts`、`lifecycle/{recovery,shutdown}.ts`、`terminals/{service,screen,output,input}.ts`（这些相对目录同在workspace-service/src）、`packages/agent-runtime/src/events.ts`、`tests/platform/sessions/{reconnect,recovery,input-admission}.test.ts`、`tests/platform/terminals/{reconnect,input,shutdown}.test.ts`；继续使用F04类型、F05journal、F06身份，不再定义SessionEvent副本或另建Host。固定屏幕解析依赖由单一lockfile owner登记，子任务不得并发改根依赖文件。

**输入/输出:** `snapshotAndCursor(resource)`原子返回同水位状态与streamId/streamEpoch/sequence；pendingApprovals/currentOperations/terminalReceipts分页固定同水位。客户端ConnectionState与权威phase独立；断管不改后台运行，CursorExpired/EventGap/StreamReset触发重同步，不重放工具。

**执行步骤:**

- [ ] 1. 用已受Host托管的测试runtime产生accepted/text/tool/approval/settled/state事件，先验证会话与操作终态分离。
- [ ] 2. 实现分段事件存储和快照游标一致提交；在查快照与订阅之间插入批准/完成事件，客户端必须接到。
- [ ] 3. 实现从cursor回放→实时流的连续切换、去重、缺序列检测；慢消费者有界断开并给恢复游标。
- [ ] 4. 对大批准/回执集合分页，检查每页atCursor一致且帧不超过1MiB；未加载页不代表没有待批准操作。
- [ ] 5. 仅断开客户端A，后台和客户端B继续；A重连时先身份/权限核对再快照，不自动发送原prompt。
- [ ] 6. 注入runtime/Host崩溃，核对Job/claims/journal后进入真实interrupted/unknown；只读历史不复活批准。
- [ ] 7. 验证cancel请求/ack/settled、超时和迟到事件；SDK或子工具一个完成不能让整轮idle。
- [ ] 7a. 按模式专项§5.1固定旧Attempt收尾事件与准入边界：模式配置操作成功和旧prompt回执分开；拒绝尚未派发的toolCall需有原ID配对结果，已派发结果核对后仅一个终态。F07以可控runtime验证failed后权威可接收状态、unknown保留及断线重投影，真实Pi停止后续推理在F09验证，不以fixture宣布SDK行为已满足。
- [ ] 8. 保存每个事件序列/水位/客户端状态和进程事实；睡眠/恢复能测则记录，不能用墙钟超时证明停止。
- [ ] 8a. 在SessionService实现同会话单在途prompt准入与输入代际，运行/待批准/取消/未知时新prompt busy拒绝，重复原OperationId仍查询原回执；F09提供SDK执行，服务先用计数runtime验证两个客户端只有一个准入。后续S10的SessionInputEntry快照/事件按公共schema保留明确能力，真正queue/steer交S10，不创建伪成功队列。
- [ ] 8a-i. 输入投影每次变化与input-invalidated同提交发布，两个始终连接客户端中取消/恢复/能力变化均刷新；保留失效水位，拒绝旧快照和迟到accepted重新开放准入。测试通知后断管、同revision的phase事件先到、连续多次失效及分页，不以重连碰巧刷新替代同步通道。
- [ ] 8b. 实现TerminalService连接F06 ConPTY，唯一屏幕解析者维护主/备用缓冲、光标/模式、滚动区域、尺寸及UTF-8/VT解析连续状态；固定并验证screenFormatVersion。原子快照带outputCursor及screenStateRef，后续输出从同水位连续回放；分段/scrollback有上限，过期或缺口重取屏幕，不能拿纯文本日志假装完整终端恢复。
- [ ] 8c. 实现单writer lease及转移、inputSequence/字节摘要的原ID查询、resizeRevision和终端关闭；断管时继续排空输出，输入拒绝且未知不重发。验证快照期间输出、半个UTF-8/ANSI序列、备用屏幕、writer失效、partial/unknown ACK、旧claim迟到关闭及结束后只读历史。
- [ ] 8c-i. 持久水位以完整TerminalTarget为域；lease移交返回含lastInputSequence/resizeRevision/inputFrozen的原子TerminalSnapshot。新writer从水位接续，旧writer、重置序号、移交与写入竞争及Host恢复不能重复输入；换lease不解除unknown冻结，恢复缺水位保持recovery-required。
- [ ] 8d. 实现stopRootAndExit服务编排：F06先设root准入屏障，按公共规则处理队列/待批准/运行任务及terminal/工具后代，停止走独立控制，逐项查询权威回执；全部收尾才允许退出完成。超时/未知保留draining和原操作，重连只核对不重新派发；另一root与旧App不受影响。后续S10树调度只扩展同一屏障/停止协调器。
- [ ] 8e. 扩展原SessionService/SessionIndex历史读取入口，按当前SID、ProjectRootBinding、rootId及读取权过滤。游标绑定index revision和最后更新时间，支持有界的标题/工程/日期/目标/消息搜索，以及rename/archive/unarchive的CAS与原OperationId回执。查询不恢复后台任务、不连接设备或发送模型，归档不清理任务、工程和EvidencePin。
- [ ] 8f. 验证会话历史分页、游标过期、并发rename/archive、跨SID/root拒绝及同操作回执读取。F07仅交索引、只读历史/证据和权威事件恢复，不创建分支或调用ChangeSet；F09/F12消费完整消息边界后验证conversation-only分支并保留文件现状，E02与S10后续联调files-only/combined的真实ChangeSet预览/CAS及撤权水位。对应能力在交接前明确不可用，不能伪造后置接口满足F07门禁。

**正例:** 断管后重连看到同一次操作、待批准卡和完整回执，执行次数不变。**反例:** 游标过期取新快照；旧epoch不覆盖新状态；网络断开不能把运行任务标interrupted或完成。

**验证:** 先将本包sessions与terminals实际测试文件全部登记到sessions套件，再执行 `powershell -NoProfile -File scripts/test-platform.ps1 -Suite sessions -ArtifactDirectory artifacts/flash-F07-$flashRunId`；真实命名管道断开配合可控子进程，不仅调用reducer函数，不能漏跑新增终端/退出用例。

**会话历史/分支交接:** SessionService/SessionIndex由本包提供分页、受权搜索、rename/archive/unarchive、只读历史/证据及同op回执；F09提供完整消息边界与Pi历史映射，F12接conversation-only分支/预览，保留文件现状；E02与S10接files-only/combined的真实ChangeSet与运行态联调。F07不依赖后置E02、S10或伪ChangeSet，未交接能力明确不可用。历史索引不恢复/重派发原Run，撤权输入重新组ContextSnapshot。AP02.03/AP16.02/AP12.06在F07验只读恢复、跨SID/root拒绝及旧请求零重放；分支血缘和完整对话/文件恢复仍按后续owner验收。

**映射/完成产物:** AP02.02、AP02.03、AP02.06，AP12.04终端/退出服务部分、AP12.07输入接收基础、AP16.02会话恢复部分、AP13.04本机部分；事件/TerminalService、快照与输入回执、root drain和跨进程断管证据。AP12.04实际托盘/重开交F12，AP13.04硬件休眠交P4。

**停止条件:** 发现丢批准、重复派发、unknown被自动释放、分页混水位即停止依赖功能接入；不能扩大内存队列掩盖慢客户端或忽略缺序列。

## F08：封存模型上下文、外发范围与预算准入

**控制面用途:** F08 登记 model-auth、model-catalog、model-health、research及mcp-auth，旧配置的权限维持当前用途；mcp-auth仅供S05经S02执行公共§16/§23的MCP认证控制请求，不授模型chat或MCP工具调用。S02 接模型直连实际认证、目录与健康请求，同用 F08 Decision/epoch 检查。秘密走 Host 凭据服务。

**dependsOn:** F07。

**依赖说明:** 对应 P1 Context/Egress基础，P2实际来源和P5知识发送仍分别验收。

**必读:** 公共契约 §10.3/§13.3/§16全部、总spec §5/§7.3、UI spec §17；AP02.08、AP09.05、AP09.06。

**文件:** 新增 `packages/workspace-service/src/content/{store,attachments}.ts`、`packages/workspace-service/src/policies/egress.ts`、`packages/workspace-service/src/budgets/ledger.ts`、`packages/agent-runtime/src/context/{prepare,manifest}.ts`、`tests/platform/runtime/context.test.ts`、`tests/platform/egress/dispatch.test.ts`、`tests/platform/budgets/reservation.test.ts`；复用F04 context/egress类型。

**输入/输出:** PromptRequest→ContextService.prepare→持久ContextSnapshot→CommandEnvelope<PromptSubmission>。固定消息顺序/工具配对/附件摘要、parentContextId、piCheckpointRef、modelCapabilityDigest、promptSnapshotDigest、tokenBudget、egressDecisionId；EgressDecision绑定目的地/用途/内容manifest，预算按OperationId原子预留。

**模型请求身份补充：** 按公共§10.1.1区分父prompt和每次实际模型请求的ModelRequestLink。沿原operations/ledger记录请求子OperationId、父身份/序号、冻结ContextSnapshot和绑定；预留/结算按子请求记一笔，父prompt只聚合，不把一个prompt内R1/R2复用成同一预留键，也不双计父子费用。F08在原`tests/platform/budgets/reservation.test.ts`验证两轮各一笔、同子ID幂等、R1迟到usage只更新R1、取消/unknown不释放未结预留；F09再接真实Pi循环，不新增预算服务或等待S10。

**执行步骤:**

- [ ] 1. 创建隔离内容库，附件实际媒体/尺寸/字节校验后封存；导入中/失败/移除不能作为可发送ContentRef。
- [ ] 2. 实现prepare不发网络、不消费批准，冻结实际消息和附件，正文仅入受控内容库；普通日志只有引用与脱敏诊断。
- [ ] 3. 校验图像/工具能力与输入+输出预留+margin；超限或文本模型遇图像返回明确错误，保留草稿。
- [ ] 4. 每次后续工具结果/压缩创建child快照并继承来源；压缩失败保留旧上下文，撤权来源无法剥离则阻止续用并给干净会话。
- [ ] 5. 实现按purpose/目的地/来源范围判定，local-only 只允许实际已验证的本地推理；dispatch前再次核对epoch和路由候选。
- [ ] 6. 使用本地接收器测试拒绝零字节发送、排队后撤权、目标改变和附件hash替换，不能仅看日志无敏感字段。
- [ ] 7. 实现共享预算原子预留/结算和未知usage保留；重复ID不重复扣款，多会话不能读取旧余额各自放行。
- [ ] 8. 将chat受控发送入口接F05/F07，其他尚未实现purpose保留明确能力状态和同一授权契约，禁止默认放行。

**正例:** 已授权本地接收器收到与快照摘要相同的文本/图片/工具配对。**反例:** AttachmentInvalid/ContextTooLarge/EgressDenied/PermissionDenied在网络前拒绝；断流usage未知不清零预算，不换账号重发。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite context-egress -ArtifactDirectory artifacts/flash-F08-$flashRunId`；套件包含预算并发测试，本地接收端保留请求计数/摘要而不导出秘密。

**映射/完成产物:** AP02.08（SDK联调在F09完成）、AP09.05、AP09.06基础及AP15.06来源撤权基础；实际内容库/快照/判定/账本和拒绝零发送证据。真实provider、embedding/OCR/rerank/evaluation和知识撤权完整场景分别交P2/P5服务包。

**停止条件:** 当前SDK发送无法被可靠拦截/冻结时先停止接SDK并回到适配边界；不可把首轮预览变成所有后续模型调用的永久外发授权。

## F09：接入 Pi 源码 SDK、只读工具与提示词基础

- [ ] 0a. E12静态服务交接后按公共§6.2/总spec§6.1.2回接firmware.inspect，由本包独占runtime工具bridge与模式允许目录，注册真实handler；新增`tests/platform/runtime/firmware-inspect.test.ts`并注册runtime。必需场景：`firmware-inspect-real-model-tool-roundtrip`（AP02.01），使用已授权真实模型完成Pi→Broker→E12→后续模型回合，保留同一工具定义/产物/原操作证据及缺handler/越权零分析；本地模型夹具不替代该实测。属于工程阶段消费者，不给F13增加E12前置。

**候选资产交接：** `docs/assets/chipdeck/prompts/modes-v2/manifest.json`和16模板现为已创建设计资源，F09须校验/发布到受管资源并接真实v2组合/模式，不能覆盖新候选回到空模板，也不能以目录存在关闭runtime验收。按提示词§13选择精简core、恰好一个role、零或一个scope内细域；无硬件身份的通用分析不默认加载embedded/全部domain。原v1当前core已有清单/正文摘要不符，旧目录保持原字节并拒绝不可信装载；历史读取仍按其实际封存快照，新模式零降级。S06技能运行加载/完整S10模式仍按各自前置，不新增F09等待S06/S10的依赖。

**dependsOn:** F08。

**依赖说明:** 对应 P1 / 原M1 Task3/5和提示词基础。

**必读:** 总spec §3/§4/§7.3、原M1 Task3/5、公共契约 §4/§16（含§16.5输入准入）、工程生命周期 §3.3、[模式专项](../specs/2026-12-05-agent-modes.md)§1–5；固定源码中的SDK类型/文档按实际包读取，不使用记忆中的最新版API。

**文件:** 新增 `packages/agent-runtime/src/{main,pi-session,resources,modes}.ts`、`tools/{inspect,read,bridge}.ts`、`packages/prompt-system/src/{templates,compose}.ts`及内部`compose/{resolver,provenance,budget}.ts`；按提示词专项§4.2创建`docs/assets/chipdeck/prompts/modes-v2/manifest.json`、`runtime-context.zh-CN.md`、`roles/plan.ask.zh-CN.md`完整候选bundle并发布到原受管资源库，不运行时读取docs。增量修改F04既有session/prompts契约与F07的SessionService/snapshot，新增其内部`packages/workspace-service/src/sessions/modes.ts`；新增`tests/platform/runtime/{session,read-tool,prompt,modes}.test.ts`、`tests/platform/sessions/modes.test.ts`及`tests/platform/prompts/runtime-context-versions.test.ts`并登记原runtime套件。必要SDK派生变更只在 `vendor/pi/` 并同步 `runtime/PI-PATCHES.md`，不能修改全局pi；模式API/类型与组合入口由本包单一owner交接F11/F12/S09/S10，不重建SessionService。

**输入/输出:** createWorkbenchSession options显式projectRoot/agentDir/modelRuntime/model/resourceLoader/customTools/sessionDirectory/sessionFile；modelRuntime必须经过F08。PromptSnapshot固定模板/变量/来源/预算/hash；project.read返回原ToolCallId、摘要/范围/truncated/ByteFormat，64KiB上限。模式沿专项ModeSelection/ModeBinding/SessionModeSnapshot/SessionModeChangeRequest/Plan及queryMode/previewModeChange/applyModeChange；新会话ask+suggest+local，P1提供ask/plan/build的已实现只读/提案能力，自动循环及专业环境未交付时明确不可用。新请求必须ChipDeckRuntimePromptContextV2（schemaVersion=2，mode={bindingRef,revision,selection,limits}）、PromptCompositionRequest.v2与PromptCompositionManifest.v3，复用单一ModeSelection/AutoRunLimits，冻结指令分类、适用范围及冲突裁决。Runtime DTO v1/v2、composition request v1/v2与composition manifest v1/v2/v3分别登记严格Schema；旧request和manifest仅按原格式历史读取，v1资产/历史保持原Schema和摘要，不暗加字段或降级发送。

**执行步骤:**

- [ ] 1. 从固定源码d.ts核对原M1 createAgentSession/SessionManager/SettingsManager结构，编译适配器；不凭错误提示臆造SDK方法。
- [ ] 2. 创建前取得F06 writer/owner/根绑定，恢复先核对F07；所有用户配置目录显式隔离，不自动发现全局/项目扩展。
- [ ] 3. 禁用默认bash/edit/write等内置工具，只注册project.inspect/read，经ToolBroker/Host授权和真实路径验证；有效工具再取模式上限/执行策略/当前grants交集，build在E02/E03前不获得写入或构建能力。plan可经明确动作保存受控Artifact，工程目录hash保持不变。
- [ ] 4. 实现根内只读inspect/read；覆盖联接点、绝对路径/..、凭据排除、读取中变动、GBK/UTF-16及截断字符不损坏。
- [ ] 5. 实现规划/只读分析模板、plan.ask单role变体及变量校验/有效预览；ModeDefinition显式引用role/策略/完成判据，不宣称已有九模板。实现SessionService模式query/preview/apply、modeRevision/CAS/旧会话null迁移与同水位snapshot；仅从真实绑定生成V2 mode投影并核session/role/variant/环境/限额，auto时limits精确解析引用，非auto为null且无ref。PromptCompositionManifest按schemaVersion=1/2/3严格判别：新请求仅使用request v2与manifest v3；v3必含runtimeContext{schemaId:"ChipDeckRuntimePromptContext.v2",modeBindingRef,modeRevision}并与DTO.mode精确匹配，同时冻结逐段instructionClass/strength/disposition及完整instructionResolution，均进入实际摘要。manifest v1/v2只按原Schema历史读取，不添字段/不改hash，也不用于新派发。缺runtime DTO v2资源、request v2或manifest v3所需字段均阻止新请求，不降级；旧8模板/22题/builder@1保持V1历史语义。默认上下文只选嵌入式/项目开发内容，排除来源不自动载入或删除。
- [ ] 6. 将模型发送接F08、事件接F07、工具回执接F05；P1由服务与runtime共同保证每会话一条在途prompt，busy拒绝保留提交记录/草稿，不启用SDK隐式queue。运行实际Pi源码+本地模型接收器的文本→工具→最终回复；两窗口不同OperationId并发发送时只允许一个准入，同原ID查询不重新推理。
- [ ] 6a. 在原pi-session/modelRuntime适配实现公共§10.1.1的逐模型请求子操作与父prompt关联，在预留和发送前持久分配序号/ID/冻结输入。新增`packages/agent-runtime/src/model-requests.ts`与`tests/platform/runtime/model-requests.test.ts`，登记原runtime套件；验证R1→工具→R2有两个不同摘要/子op且同一父，重复父查询零发送、R1迟到事件不结算R2、轮间崩溃查原记录、父取消阻止新一轮。记录/派发竞争在原准入域处理，不另建会话、TaskRunTree或请求账本；该基础由F09交付，S10仅复用。
- [ ] 6b. 读取[模型专项§10.4](../specs/2026-12-05-model-configuration.md)，在原modelRuntime→工具bridge边界将流式参数保留为候选；只有协议允许的终态、完整调用集合和当前准入均确认后才交ToolBroker。新增`tests/platform/runtime/tool-admission.test.ts`，用实际Pi派生代码和本地协议夹具验证完整JSON后异常终态/EOF、一个完整工具后第二个截断、终态与取消竞争均无新工具执行；正常允许工具终态各执行一次并进入后续请求。若SDK提前调用工具则在受管adapter/固定vendor派生处阻断并更新PI-PATCHES，不能仅靠UI隐藏；P1只验当前已接入协议，S01再补四协议映射与真实来源。
- [ ] 7. 取消与准入在同协调域先关闭输入接收并改变输入代际，再按公共契约处理目标待消费项、clearQueue后abort；已消费子操作按权威结果停止，未确认不settled。取消中新的prompt/queue/steer拒绝且不迟到执行，SDK agent_end或abort返回不直接当所有工作结束；恢复不自动重开原队列。后续S10的消费/steer适配由S10扩展该入口，不能另起一个直连SDK通道。
- [ ] 7a. 用真实Pi adapter和本地模型接收器执行模式专项§5.1的ModeBindingStale收尾：每个未派发toolCallId持久拒绝并完成工具配对，停止旧轮下一模型请求，收齐已派发结果/检查点后旧prompt一次failed settled并释放本轮busy；确有未知副作用继续待核对。覆盖单/多工具部分派发、待批准、cancel竞争、存储失败和重连，断言额外模型/被拒工具执行均0、旧hash/回执不改、合法新prompt可准入。F09只测试已实现非自动模式，S10才补自动策略/后代树。
- [ ] 8. 正常停止后恢复原会话，崩溃/缺checkpoint/撤权时拒绝危险续用；验证模型拒绝与工具错误可见且不回退原生shell。加入ask/plan/build与模式切换/dispatch竞争：先dispatch保留原binding，旧未派发工具ModeBindingStale且接收数0。分别验证runtime DTO v1/v2、request v1/v2、manifest v1/v2/v3三个版本序列：V1 DTO/manifest额外模式字段拒绝；DTO v2缺mode、manifest v3缺runtimeContext/逐段指令分类/完整instructionResolution、manifest与DTO.mode错配/伪投影/错限额/session或role不符均零请求。用合法历史request v1或manifest v1/v2尝试新派发也须拒绝，缺新版本资源零降级；历史hash不变，旧会话首次绑定expectedModeRevision=0后新请求以DTO v2、request v2和manifest v3重新prepare，重连不重新推理。保存实际能力、Pi转换后内容摘要及缺E工具的受阻证据。

- [ ] 8a. 按公共§16.7在原`pi-session.ts`/SessionService交付完整消息前缀、settled prompt/工具配对的SessionForkPoint及Pi历史映射；拟增`packages/agent-runtime/src/history.ts`、`tests/platform/runtime/history-boundary.test.ts`和原SessionService内部`history.ts`，登记runtime套件。验证sourceRevision/throughSequence/manifest错配、未配对或unknown工具、撤权引用拒绝；查询边界和fork apply不请求模型、不重放工具、不改来源字节。F12接预览/apply与历史UI，F11复用同服务；第一次显式PromptSubmission另创建新操作、当前绑定/Context/Egress。files-only/combined留E02/S10，不反向成为本包前置。映射AP02.03/AP16.02/AP12.06。
- [ ] 8b. S06实际Hook服务与F04精确Schema交接后，在原`tools/bridge.ts`消费tool.before结果和tool.after观察，测试`tests/platform/runtime/hook-dispatch.test.ts`登记runtime套件及full-product的`hook-tool-dispatch-binding`（AP19.06）。执行前重核同工具/operation/定义digest/epoch；deny、批准未消费、defer、超时及unknown均零工具派发；allow不代替现有权限检查，after失败不改工具回执。此前不注册Hook能力，F09基础交付不反向等待S06。

**正例:** 实际派生runtime通过inspect/read取得工程内容，下一轮模型输入含同ToolCallId结果并最终settled。**反例:** 根外读取计数为0；模型能力错/busy保留输入；abort挂起保持取消中，取消与新输入竞争后请求计数不增加，未知工具不重跑。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite runtime -ArtifactDirectory artifacts/flash-F09-$flashRunId`；必须包含真实构建Pi代码和本地模型请求，单独mock SDK通过不算本包完成。

**映射/完成产物:** AP02.01、AP02.02、AP02.03、AP02.04、AP02.08 SDK联调；AP21.01模板/变量子场景、AP21.02资料/工具防越权子场景、AP16.02会话恢复部分、AP16.04/.06的ask/plan/build与切换基础、AP03.04只读版本边界。完整模式/自动策略与TaskRun/队列交S10，完整提示词编辑发布/skill注入交P2/P5服务包，任务计划与编辑恢复交P3；本包产物为runtime/tool/prompt/mode基础及真实工具回合证据，不关闭全部AP16。

- [ ] 9. 登记`builtin-embedded-skill-effect-comparison`到既有runtime套件，冻结同模型/工程/工具/预算配对、完整分母及越权/伪证据反例；将AP21.05纳入F09责任，未授权真实模型组标not-run。
**停止条件:** 缺固定SDK或本地模型夹具不通先定位，不能运行global pi代替；权限/上下文旁路、源码身份错或工具重复执行均阻断本包完成。

## F10：建立容量控制和跨 writer 备份恢复基础

**定位输入补充：** 消费数据专项§1的BackupPreviewRequest/RestorePreviewRequest；备份显式传target.path，恢复可按catalog ID或external manifestPath定位，并传externalRefMapping。原backup/restore服务核验source snapshot和DataTargetIdentity三分支empty-directory/owned-staging/pending，不要求外部备份先有本机catalog、不在preview建目标根。`tests/platform/backup/recovery.test.ts`验证手建空目标、异卷目的地、无本机catalog的完整外部备份、映射改址/缺失、新根正常恢复、源替换/目标抢建/祖先联接变更拒绝，以及根登记/目录创建/映射中断按原op恢复。仅覆盖P1现有writer；S13扩全域，不能反向等待S13才让基础恢复可用。

**dependsOn:** F07、F09。

**依赖说明:** 对应 P1结构与当前writer验证，完整知识/硬件域恢复在P6。

**必读:** 数据生命周期 §1–3及§4公共容量、公共契约§3/§5、工程生命周期§3.1；AP13.05、AP13.06。

**文件:** 新增 `packages/workspace-service/src/storage/{capacity,pins,cleanup}.ts`、`backup/{checkpoint,manifest,restore}.ts`、`tests/platform/storage/capacity.test.ts`、`tests/platform/backup/recovery.test.ts`；Host停止控制仅修改F06 `Authority/HostAuthority.cs` 的既有路径，不新建旁路kill服务。

**输入/输出:** CapacitySnapshot/StorageReservation/RetentionPin共用HostAuthority物理卷仲裁；BackupPlan/CheckpointSet/BackupManifest及RestorePlan/RestoreGeneration按专项字段。容量normal/low/write-blocked/recovering；备份只有committed manifest才可恢复，恢复不导入旧活动Approval/claim。

**执行步骤:**

- [ ] 1. 列P1已存在writer：Pi session、产品索引、Journal、内容库/事件；分别实现checkpoint并固定共同一致点。
- [ ] 2. 实现并发空间预留、受保护控制回执预算与已用/预留观测；普通日志/附件不能耗用控制预算。

F05当前SQLite单投影有明确1MiB上限及恢复/控制保留预算。F10在原writer中实现可扩展分段/留存与引用查询；不能以提高网络帧上限或删掉活动/unknown历史解决增长。按16路并发与长期历史压测，旧OperationId跨段查询仍不执行，迁移/备份保留批准消费与占用。实际磁盘空间预留与逻辑投影容量分别验证。
- [ ] 3. 对隔离测试卷实际写满，确认停止可绕过日志队列送达；观察已停与持久回执失败分开，不假报持久成功。
- [ ] 4. 实现pin保护活动/unknown/会话/备份/验收引用，清理计划删除前重核pin代际，只删经证明可再生内容。
- [ ] 5. 在独立staging生成备份，所有writer/依赖/hash核对后发布；阻塞writer、缺块、中断均不得发布完整manifest。
- [ ] 6. 恢复至新根，核对schema、引用、授权与当前Host事实，生成新generation/streamEpoch；不抢原根/重发任务。
- [ ] 7. 跨账户凭据不可解密时返回CredentialRebindRequired并保留原引用；未知撤权来源不重新获得外发权。
- [ ] 8. 记录P1已覆盖域和P5/P6仍需接入的writer；有备份接口不等于全平台恢复完成。

**正例:** P1共同一致点在新根恢复为可读历史，显式新操作才运行。**反例:** 磁盘写满仍能请求停止，未保存回执保持待核对；不完整备份拒绝激活，旧unknown/pinned证据不被GC删除。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite data-lifecycle -ArtifactDirectory artifacts/flash-F10-$flashRunId`；真实写满仅在已验证容量受限的测试卷/容器进行，缺这种环境标该场景受阻，不写满用户磁盘。

**映射/完成产物:** AP13.05、AP13.06的P1域和AP02.07公共预留接入；容量/备份实现、实际故障记录与明确覆盖域。P5知识/P4设备writer加入后在P6完成全域恢复，不提前关闭全AP。

**停止条件:** writer无法建立一致点则等待/受阻，不跳过后假称全量；清理候选含用户原文或活动引用立即拒绝，不通过放松pin判断完成测试。

## F11：统一命令注册与共用 CLI

- [ ] 0a. E12服务交接后由本包独占原CommandRegistry、CLI注册及adapter文件，按公共§6.2/命令专项登记firmware.inspect与中文帮助，结构化引用请求不转成裸路径；在`tests/platform/cli/firmware-inspect.test.ts`注册commands-cli场景`firmware-inspect-cli-authoritative-result`（AP22.01）。真实CLI经同一服务验证JSON、原操作查询/取消、缺handler不可用和来源绑定；不以注册元数据代执行，也不让后置工程接线阻塞F13。
- [ ] 0b. 按命令专项§3.1.1登记`dependency.manage`严格action/schema和中文help，覆盖inspect、prepare-install/import/switch/rollback；准备只生成原DependencyPlan/CommandPreview，执行仅由通用command.execute提交preview-id/digest，经同一DependencyService、当前授权、容量和EnvironmentProfile CAS，禁止裸shell/任意路径；在`tests/platform/cli/dependency-manage.test.ts`注册commands-cli场景`toolchain-cli-preview-and-switch`（AP22.01），覆盖GUI/CLI同回执、JSON、旧预览/撤权/冲突拒绝及同OperationId恢复。

**模型直连动作接入:** F11 提供 typed query、preview、execute、status 与 cancel。S01/S04 向 model.manage 贡献配置和探测动作及同版帮助。首次测试使用草稿回执中的 configurationRef。F11 用通用壳夹具验证字段、计划引用种类与 UI/CLI 原操作接力。

**dependsOn:** F09、F10。

**依赖说明:** 对应 P1-B / 原M1 Task6的CLI与命令部分。

**必读:** [命令专项](../specs/2026-12-05-commands-build-simulation-performance.md) §2.1–2.6、[品牌与帮助](../specs/2026-12-05-chipdeck-brand-commands.md)§3–5、[命令手册](../../CHIPDECK-COMMANDS.md)§1–8、[发行专项](../specs/2026-12-05-github-distribution.md)§5.1、[模式专项](../specs/2026-12-05-agent-modes.md)§5、公共契约§2.2/§10.1/§15/§16.5、UI spec§7、原M1 Task6；不要提前实现P3/P4命令服务或把S17记忆定义标为已交付。

**文件:** 新增/扩展F04的`packages/contracts/src/commands.ts`，新增`packages/workspace-service/src/commands/{registry,parser,dispatcher,preview}.ts`、`apps/cli/src/{main,client,input-file,submissions}.ts`、`tests/platform/commands/{parser,help,preview}.test.ts`、`tests/platform/cli/{receipt,input-file,submission-recovery}.test.ts`；将F04已有capabilities、F07订阅及F08内容库复用给CLI。client submissions仅持久恢复引用，不创建第二Journal；根npm/打包入口由唯一owner登记`embit`。

**输入/输出:** CommandDefinition/CommandInvocation/CommandHelp及typed CommandPreview按专项§2；P1支持/help、/status、/model、/mode、/target、/cancel、/resume及实际会话服务。session.mode仅query/apply，query只读、apply为configuration并用SessionModeChangeRequest→SessionModeChangePlan→外层CommandPreview；实际可用模式来自F09。CLI提供`embit command <id>`、`embit help --command <id>`、`project inspect`、`agent run/status/cancel/resume`、`doctor`、`--json`。控制flags固定input-file/preview/preview-id/preview-digest/approval/operation-id与上下文；`--operation`为业务目标。冻结提交含root/principal、envelopeRef及原intent/requestDigest/authorizationBinding，先持久后执行；输出公共receipt/events，退出码0/1/2/3/4/5/130按公共契约。F11为S05提供`extension.mcp` typed-action contribution接口；F11仅登记/校验定义与多入口合同，S05交付真实handler后才出现login/reauthenticate/logout/discover可执行动作。

**执行步骤:**

- [ ] 1. 固定P1 commandId、版本、参数schema/argumentBindings、上下文/副作用/权限和CommandHelp；多action定义校验actionPolicies与schema逐项一致，查询/写入实际按分支检查。CommandHelp释义字段（summary、逐参数说明、示例标题/预期、前置、副作用、输出、取消、错误含义与恢复，以及合并的外层控制flag说明）必须中文，commandId/别名/flag/错误码/路径/型号不翻译；缺中文或与同版schema不一致返回InvalidCommandDefinition且不进可执行注册表，核心与扩展贡献同一标准。实现顶层help/version离线可用及安装版本帮助。未来服务未实现时只在产品规划/可用性说明呈现，不注册成功空handler；帮助样例纯解析不执行。登记`extension.mcp`可贡献的login/reauthenticate/logout/discover typed schema与Help，F11只提供严格贡献接口和fixture，不声明S05领域服务可执行或建立空handler。system.manage与SystemBuildRequest实际服务交E18–E20，knowledge.manage/engineering.choose交S18，project.files交E21，不能用fixture宣称领域闭环已完成。
- [ ] 2. 实现同表生成的`embit command`分发/便捷入口、有界slash parser与本地补全，分离保留控制flags和业务参数；普通文本/代码块/IME不触发动作。实现受控input-file的1MiB/UTF-8/schema/真实身份检查，错误不回显正文，不跟随嵌套路径/URL；纯验证不得创建模型/进程请求。
- [ ] 3. dispatcher仅调用同一ToolBroker/SessionService或已注册领域服务，生成冻结CommandPreview/preparedInputRef/domainPlanRef；显式preview通过F08内容库封存允许inline-text，禁止执行业务/收费模型。接F09真实queryMode/previewModeChange/applyModeChange，domainPlanRef登记SessionModeChangePlan，query拒绝写入flags，apply仅input-file+preview或同类plan/digest+preview，执行只preview-id/digest。类型/action/上下文/计划hash重验且批准只消费一次；MemoryProposal/MemoryFeedbackRequest/MemoryChangePlan/MemoryExportPlan、SystemBuildRequest/KnowledgeAcceptancePlan仍用契约夹具验证路由与互斥，不把S17/S18或E18–E20实际服务当已实现。
- [ ] 4. 实现CLI首发冻结envelope Artifact和原子ClientSubmissions引用文件，UUID operation-id生成/指定、单写/摘要冲突、持久失败零执行；复用F06连接/F07订阅。响应丢失重启先读原提交/查原Journal，不读新输入或prepare；缺文件只读查明确根，未知不生成新ID，stdout只JSON、stderr只脱敏恢复ID/诊断。
- [ ] 5. /cancel独立控制通道，业务operation和调用operation-id分开；Ctrl+C调用真实取消，detach只在持久accepted后返回，EOF不取消后台。P1忙返回ResourceBusy保稿；queue/steer只引用后续S10 SessionInputEntry能力，当前不启用。
- [ ] 6. 用实际CLI进程注入accepted响应丢失/客户端退出，修改输入文件/模型/权限epoch/命令版本再以原ID恢复：副作用数仍1、原摘要不变、当前读权生效；旧文件损坏/跨根/同ID新参数拒绝。另验预览后撤权/换目标/换领域plan或action，未授权副作用数0。
- [ ] 7. 验证中文路径/引号/未知参数/保留flag冲突与历史定义消失；逐help例子schema检查，命令和参数说明同版本。多action缺策略拒绝注册、query不索取另一写分支权限、写入伪装query零派发，以及preview-only的prepare/adopt/pack/ownership拒绝execute/approval均用契约夹具证明。/mode覆盖缺/冲突session、query携带input-file、apply同时input-file与plan、错计划kind/action、自动策略缺限额、补全接受不执行及恢复原ID不重复改modeRevision。记忆scope五枚举、shared-collection必需collection、working必需task-run/attempt、工作树/工程冲突和research错用途也覆盖，S17/S18/E21再做实际实例。
- [ ] 8. 以CLI运行F09真实工具回合、preview→授权复用→执行→断管恢复→cancel，记录JSON/退出码/原始提交引用及Host执行次数。手工操作与代理入口复用同一ID/回执，不把解析/帮助通过当真实领域功能已完成。
- [ ] 9. 复用公共§23协商结果登记精确命令/帮助版本与弃用别名；`tests/platform/commands/compatibility.test.ts`覆盖新旧CLI、不支持action/schema零派发、历史命令只读及同版帮助。插件未启用/禁用/不兼容或S05 handler未交接时不注册可执行空handler；旧operation查询和取消不依赖当前命令别名仍存在，S06再做真实插件升级联调。对mcp login/reauthenticate/logout/discover运行GUI/slash/CLI同一schema/CommandHelp/plan digest/原OperationReceipt和status恢复夹具，确认CLI提交不含凭据、code、state、PKCE，取消/unknown不另建operation或重发授权请求；真实OAuth与目录网络证据由S05执行。
- [ ] 10. 在原registry/dispatcher实现`availability(request: CommandAvailabilityRequest)`与CommandOverview总览，新增`tests/platform/commands/availability.test.ts`并登记commands-cli；按已验证action/parametersDraft和当前服务事实计算available/needs-input/unavailable，返回原query关联。query/apply、inspect/test同屏可不同，不以顶层scope误禁查询；缺action/参数时引导补输入，不调用领域prepare/扫描/收费模型，拒绝未知action、伪版本和与分支冲突的参数。help/snapshot使用目录总览和分支说明，无全局enabled可复用为执行许可；调用执行仍走原校验/预览/批准。

**正例:** `embit agent run --operation-id <uuid> --json`得到公共回执，响应丢失后从原冻结文件查询仍只有一次推理；cancel等权威停止。**反例:** 保存恢复文件失败、读入JSON泄密、拿revise计划当forget、缺collection、同ID新输入或跨根读取均拒绝；未注册/simulate和未知斜杠不得回退shell。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite commands-cli -ArtifactDirectory artifacts/flash-F11-$flashRunId`；断言真实子进程stdout、stderr、退出码和服务计数，不只单元测试parser。

**映射/完成产物:** AP02.05的CLI冻结提交/响应丢失恢复、AP22.01、AP22.02基础、AP25.01、AP25.02、AP25.03的P1命令部分、AP25.04定义/撤权基础、AP16.04/.06的模式命令基础；共用命令层、可运行chipdeck入口/帮助和跨入口证据。MCP action schema/帮助/原OperationReceipt恢复合同交AP19.06/AP25.01；真实处理程序及OAuth/目录结果由S05交AP19.01/.06。AP28.10的类型/参数基础在本包，实际记忆闭环交S17；完整模式策略交S10，AP25.04插件命令交服务包，AP25.03烧录/调试/仿真实际动作及AP22.03硬件拒绝交工程包。

**开箱使用分轮（命令专项§2.6）：**

- [ ] A. 在原CLI/控制schema实现裸TTY首页、多轮输入/IME/多行替代、单次UTF-8文本输入、setup编排与project list/agent sessions发现；增加data-root、credential-stdin、wait-timeout的同版帮助/互斥/范围。setup只消费现有服务；S02/S04 handler未交接时显示缺项，P1用明确fixture验证调用和零秘密输出，不冒充首配已可用。所有新DTO沿公共§23精确版本发布，保留旧strict v1/历史摘要。
- [ ] B. 实际CLI子进程覆盖TTY/重定向、文本与typed JSON区别、BOM/非法编码/超限、空输入/缺授权不等待、单JSON、detach/等待超时/断管、Ctrl+C与原操作恢复；在真实终端验中文/多行/键盘/问题答复和工具批准。超时/离开客户端不取消、不重放；只以权威终态报成功或130。
- [ ] C. 根workspace登记实际CLI开发/构建/测试命令和bin映射，从runtime/product.json生成版本；F13把固定Node/Pi/Host和embit.cmd打入同包，缺组件/运行时或混版拒绝，不调用全局Pi/Node。CONTRIBUTING给可验证的干净checkout路径。公开平台/渠道仍仅现有Windows x64资产。
- [ ] D. S02/S04交接后补终端安全凭据→模型draft/test/publish→默认绑定→工程注册→首轮流式/工具/取消/恢复联调；F11和服务包分开留证。S16再按最终公开资产/手册验证无GUI、无开发运行时首用，不把D反向要求为F13或F11前置。

新增行为测试归原`tests/platform/cli/`的onboarding、terminal、output、distribution场景，由commands-cli及F13/package、S16/full-product原owner登记；复用AP22.01/.02/.03，不新建包/门禁或用空handler注册完整命令。

**停止条件:** 为让CLI通过而新增第二执行引擎、通用yes、shell兜底或改变权限定义均停止；只有未授权外部依赖受阻不影响只读命令可用。

## F12：实现 ZCode 工作区底座与真实 Agent 首屏

- [ ] 0a. F11/E12交接后沿总spec§6.1.2在原产物视图与具名bridge接firmware.inspect；本包单独维护UI/bridge，不复制解析器或registry。注册`tests/platform/desktop/firmware-inspect.test.ts`中的`firmware-inspect-ui-authoritative-result`（AP12.07，desktop），以实际包指针/键盘操作验证检查、报告来源跳转、取消/失败和晚到选择隔离；组件fixture仅计准备，不能关闭该产品场景。此为P3工程回接，不增加F13底座依赖。

**dependsOn:** F11。

**依赖说明:** 对应 P0设计基准/P1桌面。设计参考可在F03后提前只读准备，实现必须接当前服务。

**必读:** UI spec §1–7（含输入§3.1/终端退出§6.2）/§14–19（含三触点设计交接和不可信内容）、公共契约§2.3/§16.5/§16.7（历史与分支）、UI§3.4、F07步骤8e/8f交接、总spec§8、工程生命周期§3.1、[模式专项](../specs/2026-12-05-agent-modes.md)、[Embit品牌与命令规范](../specs/2026-12-05-chipdeck-brand-commands.md)、[命令手册](../../CHIPDECK-COMMANDS.md)、参考记录中的固定ZCode来源/许可、原M1 Task6；复杂构建/波形页面只读其场景定位，不提前做静态成功演示。

**文件:** 新增 `apps/desktop/src-tauri/src/{lib,commands,lifecycle,tray}.rs`、`apps/desktop/src-tauri/{Cargo.toml,Cargo.lock,tauri.conf.json}`、`apps/desktop/src-tauri/capabilities/main.json`、`apps/desktop/src/bridge/{client,schemas}.ts`、`apps/desktop/src/renderer/App.tsx`、`apps/desktop/src/assets/brand.ts`、`apps/desktop/src/features/workbench/WorkbenchShell.tsx`、`features/agent/{AgentPanel,InputQueue}.tsx`、`features/commands/{CommandPalette,CommandHelp}.tsx`、`features/onboarding/StartupPage.tsx`、`features/terminal/{TerminalPanel,TerminalView}.tsx`（这些features同在`apps/desktop/src/`）；新增 `packages/workspace-service/src/bootstrap.ts`、`packages/ui/src/{tokens.ts,controls.tsx}`、`tests/platform/desktop/{workbench,workbench-journeys,input,session,terminal,lifecycle,brand-help}.test.ts`、`docs/design/pi-agent-workbench.md`。图标源只读使用`docs/assets/chipdeck/manifest.json`与`icon-light.svg`/`icon-dark.svg`/`icon-monochrome.svg`，`preview.html`用于视觉核对；ICO/托盘PNG复制转换的确切输出路径先按品牌规范登记，由唯一构建owner接入Tauri资源与发行配置，不能多个worker同时改App/类型化桥接/锁文件。

**历史/分支文件:** 修改已有 `packages/workspace-service/src/sessions.ts`、`events.ts`及`commands/{registry,dispatcher,preview}.ts`，复用F07原SessionEventStore/OperationJournal；新增 `packages/workspace-service/src/sessions/history.ts`承载同一SessionService的分支校验/预览实现，不另建会话库或执行服务。修改 `apps/desktop/src/bridge/{client,schemas}.ts`、`apps/desktop/src/App.tsx`，新增 `apps/desktop/src/features/agent/{SessionHistory,SessionForkPreview}.tsx`及`session-history.ts`投影；扩展 `tests/platform/sessions/history.test.ts`，新增 `tests/platform/sessions/fork.test.ts`与`tests/platform/desktop/session-history.test.ts`。F04沿已有 `packages/contracts/src/{session,session-types}.ts`发布缺少的严格历史/分支DTO；F09交付Pi历史映射与完整边界后才接分支。F11协作修改已有 `apps/cli/src/backends/sessions.mjs`、`registry.mjs`、`tests/platform/cli/output.test.ts`，由原CLI owner登记同版命令/帮助；本包交付具名服务及回执，不维护另一份CLI历史状态。

**输入/输出:** Tauri invoke仅具名窄方法，WebView无Node或任意文件/进程权限；SelectionContext里的资源身份/版本与后台可用性来自权威服务，窗口/视图的selectionRevision及本地输入revision由UI维护并关联查询响应，不作为服务授权或资源revision。ActionState组合具名动作的服务结果与本地输入状态，不能按commandId共用一个enabled值。聊天发送采用PromptSubmission与草稿revision绑定，后续S10的队列读取公共SessionInputEntry而非自行调SDK；终端使用F07的TerminalSnapshot/outputCursor/writer lease及F06输入回执。布局只存视图；ConnectionState断线不改变任务phase，首屏按StartupReport能力显示正常/limited/repairRequired。

**历史/分支交接:** 消费F07的`listSessions`、`renameSession`、`setSessionArchived`及索引revision/cursor；按公共§16.7补`searchSessionHistory`、`previewSessionFork`、`applySessionFork`到原SessionService。F09必须交出由权威事件/Pi消息映射核定的`SessionForkPoint`：sourceSessionId/sourceRevision、session-start或完整after-prompt边界、throughSequence、includedManifestDigest及对应lastSettledPromptOperationId，附实际消息/来源引用清单与已结算tool-call/result配对依据；UI不能从可见文本/任意cursor推算。fork apply只创建新分支和来源血缘，编辑正文保留为新分支草稿；首次PromptSubmission必须由用户另行发送并通过当前准入。files-only/combined等E02真实ChangeSet预览/CAS及S10运行态联调后开放；不增加F07前置，也不在本包创建伪ChangeSet。

**执行步骤:**

- [ ] 1. 产出固定ZCode对照与Embit的token/字体/图标来源记录，画出关键屏和独立面板。页面实现前按UI§5完成首次工程检查、混合双目标证据导航、并行待处理三条交互原型，含失败/受阻/退出返回、宽窄与键盘路径；夹具显式synthetic。在原`docs/design/pi-agent-workbench.md`记录任务脚本、对象/状态/下一步辨识、求助点/误操作/耗时与待修问题；未做参与者测试明确留空状态，不以自测代替，真实服务接入后按同任务复验。原型不关闭产品AP，也不重开F03源码底座。
- [ ] 1a. 实际接入首启/窗口/关于/诊断品牌、应用/任务栏/托盘图标及打包各尺寸资源，核对深浅主题/DPI；不能以设计稿或单独SVG存在关闭品牌交付。
- [ ] 2. 建立Tauri安全边界：按窗口/WebView固定capability与具名command allowlist，本地受信来源与frame核验、DTO大小/严格Schema校验；每次仍由后台核当前身份/epoch/权限。远程文档不能获得invoke桥，CSP/受控资源加载与Markdown按数据渲染；不配置通用shell/fs/http wildcard权限。
- [ ] 2a. 按UI§19新增`apps/desktop/src/bridge/content-policy.ts`、`packages/ui/src/safe-content.tsx`与`tests/platform/desktop/untrusted-content.test.ts`：正文远程图片/字体零隐式请求、协议链接/OSC52零主机动作，普通日志/设备流不作ANSI终端处理；正常本地附件/代码/终端显示仍可用。以实际网络/剪贴板/协议启动观测断言，不用字符串过滤假验收。F07交接其唯一终端应答边界，F12不复制PTY所有者。
- [ ] 3. 实现BootstrapService实际包/数据根/Host就绪探测及启动失败时Tauri壳层最小诊断；再接项目/会话导航、中央内容、右Agent、底部结果与布局保存。记忆中心纳入导航与能力状态，详细跨项目/长期记忆服务按专项接入；未实现时显示具体状态，不用聊天历史冒充记忆或默认跨项目共享。折叠/窄窗不销毁任务，不保存批准或运行权。
- [ ] 3a. 按UI§6.1接入可跳过/重新进入的“检查这个工程”路径与范围明确的结果，缺画像服务时解释未实现，不输出空的通过报告。本包只接已可用只读服务，以`workbench-journeys.test.ts`的显式synthetic画像验证多目标、格式未知、缺适配器与返回；断言零工程hook/厂商工具/安装/模型/设备/外发及工程文件写入。E01/E18/E19/E23/E24分别补真实领域检查，本包不因此取得这些后续整包依赖，也不先实现新的扫描器。
- [ ] 3b. 接工程/目标下历史列表与本机标题/正文搜索：调用同一SessionService，以当前principal/root/project/target读取权限过滤，显示更新时间排序、title/target/归档/分支来源、historyIndexRevision及stale。分页cursor携原过滤条件，CursorExpired显示“列表已变化”并重取首屏；切工程/目标或查询条件后旧响应不得回填。打开命中前重核ScopeRevocation/来源读取权，撤权正文和snippet不得返回；关闭正文索引后仍可查标题/metadata。rename/archive/unarchive均提交expectedRevision与新OperationId，冲突展示权威新状态，不覆盖；重复同OperationId返回原回执。归档只改变默认筛选，活动/unknown会话仍可从运行中/需我处理进入原查询/取消；搜索/归档不触发模型、网络、设备或任务恢复。
- [ ] 4. 接F11命令/补全和F09真实会话，工具/批准/日志/最终结果分开；P1 busy时输入可编辑、发送有原因，不能触发第二prompt。发送冻结draftRevision/submittedContentDigest，accepted只清仍匹配的原稿；后续S10的InputQueue按能力显示未实现或真实权威状态，S10完成后才启用queue/steer/撤回，不用本地数组模拟已接收。
- [ ] 4a. 由当前CommandRegistry生成CommandHelp/命令面板/斜杠帮助与参数/能力/不可用原因，连接Embit命令手册说明；帮助页、命令面板、斜杠候选与CLI显示同一份中文释义及不可用原因，缺中文释义的贡献不显示可执行入口；UI点击、键盘与CLI执行同一具名服务。新增`features/agent/ModeSelector.tsx`及`tests/platform/desktop/modes.test.ts`：ask/plan/build与策略/环境/模型/布局独立显示，经同一session.mode预览执行，分别显示原在途/后续模式、revision冲突及缺E能力，不先画切换成功。其他模式待S09/S10，公益签到/机场运营/泛AI学习中心不进导航或默认命令；源内容不清理。覆盖品牌命令名、未知命令、禁用理由与帮助跳转，不复制静态执行表。
- [ ] 4a-i. 按总spec§1.1–1.4与工作台交互原型接任务主流程；左工程/目标、中央代码/拓扑/波形/I/O、侧区Agent、底部任务证据，专业面板随当前对象展开。完整功能待E/S能力时保持可解释缺项，不将原型夹具接成产品成功回执。当前任务直接打开原始证据并返回，页面/主题/目标切换保留草稿/焦点/布局；混合工程故障→Diff审查→复验最终需真实服务/指针证据。按UI§1将格式化/环境检查/端口诊断/受控构建缓存清理分别归编辑器、画像/设置、任务/连接及构建/存储；登记旧入口→新落点→原commandId，不增加常驻工具箱或默认运营中心。`workbench-journeys.test.ts`验证宽窄/键盘/命令面板可达、迁移后草稿与目标不变、可选未选零运营调用；S11补真实维护服务联调，不将入口合并算功能通过，也不取消专业浮窗。
- [ ] 4b. 模式配置成功、旧prompt的ModeBindingStale受阻与真实unknown分别显示；按专项§5.1保留旧工具配对/结果和新草稿，确定收尾后允许显式新提交。配置成功不把旧轮画成功，拒绝工具不留下永久busy；仍有已派发unknown时保留核对/取消入口，不用切页清除状态。
- [ ] 4c. 在时间线消费F09完整settled边界输出，接`previewSessionFork`并展示父会话/源revision、保留前缀/舍弃后缀摘要、来源资料复核项及不继承的批准/队列/任务。仅开放conversation-only；无F09边界能力时给出不可用原因。选择旧user消息编辑时固定该消息之前最近完整边界，并成对传editedUserMessageId/editedUserPayloadRef；旧assistant/tool消息不改写为user、不修补tool-result。未完成prompt、活动或未配对tool-call/result、interrupted/unknown副作用均由服务拒绝，先回原会话核对；失败/取消但已结算且完整配对的工具结果允许作为历史内容。
- [ ] 4d. 沿原CommandPreview/OperationJournal实现`applySessionFork`：以新OperationId提交，原子复核expectedSourceRevision、边界/消息manifest摘要、当前会话与Artifact/Memory来源读取权及ScopeRevocation，过期preview、源CAS冲突或撤权均不创建分支。成功创建全新sessionId，记录parentSessionId/forkPoint并独立冻结ModelBinding/运行manifest；来源消息、原Pi历史文件、事件序列、回执及工程文件保持字节不变。仅复制/引用历史内容，旧tool/model请求执行计数必须为0，不继承Approval、TaskRun claim、队列、运行槽位或已消费批准；同apply OperationId重试返回原branch回执，不再建分支。
- [ ] 4e. 明确“创建分支”与“发送新消息”两个动作：apply成功后导航到新session，编辑后的正文/附件留在新draftRevision，禁止自动调用prompt或自动继续旧轮；首次显式发送生成新的rootPromptOperationId/PromptSubmission，并重新执行当前权限、model binding、Egress及来源撤权检查。初次发送失败保留新分支和草稿，不能改写父会话或重放历史工具；编辑原user及后代仍可从父会话查看。F11经相同具名SessionService和CommandRegistry暴露列表/搜索、CAS与fork preview/apply，CLI apply同样只创建分支，后续`agent run`显式提交；UI/CLI消费同一OperationReceipt/status，不创建第二会话服务。
- [ ] 4f. 先在`tests/platform/sessions/{history,fork}.test.ts`增加失败用例再实现3b/4c–4e：跨项目/目标及SID读取隔离、过滤变化/索引漂移的CursorExpired、并发rename/archive/unarchive CAS、同op回执、索引重建不改历史；session-start/完整配对边界成功，unknown/未配对/未完成prompt拒绝，来源revision竞争与预览后撤权拒绝，编辑旧user创建新分支且父消息/Pi历史/回执/工程文件摘要逐字节不变。对runtime、ToolBroker、模型/Egress及设备端口设调用计数，证明preview/apply与重试均零旧副作用和零自动prompt；首次显式发送只产生一个新rootPromptOperationId，再次撤权拒绝且保稿。`tests/platform/desktop/session-history.test.ts`覆盖过期分页恢复、晚响应、归档后unknown恢复入口、预览保留/舍弃范围、apply后草稿与键盘焦点；与F11在`tests/platform/cli/output.test.ts`对同一隔离服务核对UI/CLI分支身份、CAS错误及原回执一致，CLI单JSON不夹日志。将新增文件登记原sessions/desktop/commands-cli套件；纯投影fixture结果不能代替实际SessionService调用、持久化重开及服务计数断言。
- [ ] 5. 实现草稿500ms启动持久化及失败保留，IME组合不发送；发送等待时继续输入、删除/增加附件再收到旧accepted均保留新revision。Esc只关闭最高层，重连/切页不抢焦点和输入；busy/取消/结果未知不清草稿，恢复草稿不能自动提交。
- [ ] 6. 按SelectionContext拒绝晚返回覆盖新对象；游标过期取F07快照恢复批准卡/回执，不构造无对象批准按钮。
- [ ] 6a. 按UI§1.3/§3.2/§4.3在原工作台与任务视图分开查看对象/冻结执行范围，并提供“需我处理”和精确证据返回。`workbench-journeys.test.ts`覆盖双目标执行时查看第三目标、同名目标、单项通过但整组未通过、16条混合任务快照、已读不解除待处理、双窗口解除/失效批准、重连未同步与键盘返回；断言导航/通知关闭不产生新批准或设备调用。跨时间域映射有效/失效/缺段用显式fixture验投影，无真实映射只并列不猜对齐；F12不重建任务/时钟权威，E13/E20/E23/E24按原服务补实际联动，S10/E24补实际等待状态。
- [ ] 7. 实测680/960/1280宽、125%/150%DPI、深浅、真实指针拖动/点击、键盘/中文IME、辅助技术及依赖错误入口。
- [ ] 8. 用大数据夹具记录本地可见反馈P95目标/峰值内存/慢样本；每类预热后至少50次，>1秒冻结属于失败，不用动画掩盖。
- [ ] 8a. 实现xterm真实投影与具名Tauri bridge TerminalService API，输入/resize/close都携带terminal/restore代际和writer lease；创建/Job归属只由F06 Host执行。恢复F07完整screenState与同水位后续输出，恢复期间屏蔽onData及终端查询响应回灌；解析中断、备用屏幕和Unicode分片用实际ConPTY核对。
- [ ] 8b. 实现断管缓存/输入禁用、过期cursor重取屏幕、单writer转移、partial/unknown输入状态及原ID查询；禁止自动补发粘贴/剩余字节。终端关闭等待原claim进程树排空才移除活动视图，结束后保留只读历史；切页/布局/隐藏及普通窗口关闭不执行terminal close。
- [ ] 8c. Tauri普通关窗flush草稿并进入后台；最后窗口隐藏前成功建立托盘，失败/Explorer重建失败恢复窗口。停止当前root并退出接F07 stopRootAndExit，展示范围与逐项结果，未知保留窗口/诊断/停止意图；不直接调用旧WPF全局停止，别根及旧App继续。两个窗口和CLI同时发新任务时，root屏障必须阻止迟到执行。
- [ ] 8d. 在实际桌面包做ANSI/中文IME/粘贴/resize、ACK丢失零重发、快照/增量缺口、终端关闭旧claim、关窗重开同身份、托盘失败和跨root退出验证；将UI轨迹与Host回执/进程树对照。另核对图标资源、品牌与帮助；双窗口模式CAS、中文选字/接受补全不切模式、模式/布局切换零隐式工具调用、旧流回执不改标签、无模型仍可查询和保稿。
- [ ] 9. 公共§23的声明式面板投影由`features/workbench/PanelRegistry.ts`解释，新增`tests/platform/desktop/panel-compatibility.test.ts`。面板只引用已协商的数据/命令，缺来源或新旧版本不兼容时保留布局占位和修复说明，不执行未知HTML/JS或清空布局；旧客户端不能静默全量覆盖新配置。F12用明确fixture验证UI边界，S06提供真实贡献后补启停/升级/崩溃实例。
- [ ] 10. 将命令专项§2.1查询身份接入每个ActionState，新增`tests/platform/desktop/action-availability.test.ts`：两个窗口/同窗两个面板各有clientInstanceId/viewId及选择/输入revision；query/apply按钮发不同action，输入变化即使目标没变也作废旧响应。原视图销毁后旧响应不能更新新同名面板；缺输入提供可达表单/帮助，unavailable显示原因，available不代批准。用实际系统指针/键盘验证两分支不同状态且本可查询的按钮能用，同时观察查询业务副作用计数为0，不能仅靠前端独立规则凑绿。

**正例:** 用户真实点击发送→继续编辑下一条草稿→原accepted→流式→取消/完成→重开恢复同任务且新稿保留；终端重连同claim并恢复屏幕，品牌/帮助可实际使用。**反例:** 无模型仍浏览本地工程；Host失败进入修复页；撤权卡禁用可解释，断管保留草稿与终端缓存，unknown输入零重发；停止一个root不结束另一root进程。

**验证:** `powershell -NoProfile -File scripts/test-platform.ps1 -Suite desktop -ArtifactDirectory artifacts/flash-F12-$flashRunId`；历史/分支增量另运行原`sessions`套件，并与F11运行`commands-cli`套件，分别用`artifacts/flash-F12-history-sessions-$flashRunId`和`artifacts/flash-F12-history-cli-$flashRunId`保存回执、源/分支摘要与零重放计数。GUI串行，真实系统输入轨迹/截图与服务回执同时保存，组件Invoke与录像样例不替代实际命中。

**映射/完成产物:** AP12.01–AP12.09的P1子场景（AP12.07包含草稿提交竞态，AP12.04包含完整终端/退出链），AP13.07首屏与独立包终端部分、AP25.02图形输入/帮助、AP16.04/.06基础模式UI，AP16.02/AP02.06/AP12.06/AP12.07的历史列表、CAS及conversation-only分支/编辑旧user子场景（完整文件恢复仍交E02/S10）、LEG-07新UI承接部分。真实桌面/品牌资源/设计/组件/输入/终端与退出证据齐备；AP12.07完整工程图形闭环及上述AP中的调试/测量/仿真/性能/知识面板交P3–P6，queue/steer与完整九模式/自动策略交S10，不能用原型代过。

**停止条件:** 输入丢失、点击无效、错误对象、焦点陷阱、假取消或模板成功图均阻断本包；禁止隐藏按钮减少验收范围。前台环境不足保留受阻并继续可独立服务测试。

## F13：独立发行包、干净 Windows 与底座门禁

**dependsOn:** F12。

**依赖说明:** 对应 P1收口，P6仍需最终全平台包再次验收。

**必读:** 工程生命周期§1/§3.1/§6、公共契约§7/§12来源、原M1 Task7、AP13/AP20；F01基线与本轮所有实际失败记录。

**文件:** 完成 `scripts/build-platform.ps1/test-platform.ps1`、新增 `tests/platform/package/{manifest,relocation,clean-start}.test.ts`、`runtime/distribution-schema.json`；新Host自包含发布设置仅修改 `src/AgentLauncher.Host/AgentLauncher.Host.csproj`，不改旧App/Worker部署；更新IMPLEMENTATION和HANDOFF指向证据。沿F06同源Host交付机器预置与协调服务payload、受保护部署清单及中文帮助；另交可由S16消费的固定machine-authority plan/apply/status/resume接口和隔离package基础验证，不等待S16图形/下载安装体验才提供预置组件。F13不实现或验收完整bootstrap、用户级安装事务、安装/升级/修复/卸载体验，也不以人工预置代替同一安装流程。

**输入/输出:** 产品manifest包含product/build、Pi SHA+patch digest、protocol、Host、依赖锁、文件hash、schema范围、许可/SBOM。新Host采用.NET10 LTS win-x64自包含；Tauri/WebView2与独立Node/Pi兼容runtime随包固定；StartupReport与实际配套文件/数据根状态一致。新Host升级不代表旧预览运行时已迁移。

**执行步骤:**

- [ ] 1. 冻结本次源码/lock/工具/补丁输入，构建自有runtime/服务/桌面/CLI/Host及F06机器预置组件全闭包；不修改用户当前预览选择。
- [ ] 2. 检查production无测试钩子、源码symlink/绝对路径和global pi依赖，核对所有许可/SBOM及可信来源验证记录。
- [ ] 2a. 从runtime/product.json生成UI/CLI/Host产品元数据、Windows数字版本及包文件名；先运行产品身份检查，再核包内组件与最终manifest一致。同版品牌manifest/hash、全部PNG/ICO、任务栏/托盘/快捷方式必须实际加载；默认壳图标或版本不符均失败。上游Pi/协议/数据schema版本独立展示，0.1.0-alpha.1不冒充正式发行。
- [ ] 3. 将包复制到独立中文路径，用真实入口运行F09会话与F11CLI；确认两者连接同owner/authority。
- [ ] 4. F13在隔离目录验证自包含Host机器authority组件、固定manifest/来源闭包、基础产品启动/relocation与缺依赖拒绝，并证明标准用户入口能生成reviewable机器计划、显式摘要同意与原OperationId交接契约；该步骤不请求UAC、不部署真实机器服务、不声称setup/每用户安装完成。真实干净机首次机器预置及返回原用户后完成安装由S16在同一setup/bootstrap事务验收；不得人工预置后再安装来冒充该路径。
- [ ] 5. 测数据根不可写、未来schema、Host缺失/版本不符，诊断/修复入口可操作且原数据不覆盖；工作台不自行提权或调用系统任意runtime兜底，缺少机器服务时回到setup/bootstrap受控恢复流程。
- [ ] 6. 运行所有已登记新套件和本轮必要旧门禁，记录源码/包身份与每次退出码；重跑覆盖同一最终包而非混合不同构建结果。
- [ ] 7. 审核AP子场景完成/失败/未执行/受阻及LEG残留；真实模型、两类板卡、仪器、迁移等后续范围明确保留。
- [ ] 8. 发布本地可审查包与证据索引，更新唯一交接入口的下一批；未经指定不切桌面生产入口、不上传发布或提交代码。

**正例:** 隔离包在无开发Node/.NET/global Pi的干净Windows核对配套闭包及机器组件计划/同op交接，未预置时明确显示机器服务不可用，不请求UAC或冒充安装完成；已具备可信authority的组件测试环境另验证真实Pi工具回合并标明前提。单一setup/bootstrap的首次预置、原用户安装和拒绝UAC无半安装由S16实测，不能用该组件环境代替。**反例:** 仅开发机通过、源码路径残留、混版本、无反馈双击或修复覆盖旧数据都失败；缺干净环境记录受阻，不能用删除PATH替代。

**验证:** 新入口已实现后运行`powershell -NoProfile -File scripts/build-platform.ps1 -Phase product -OutputDirectory artifacts/flash-F13-$flashRunId/package`。将该目录`package-manifest.json`经Get-FileHash读取的SHA-256保存到`$flashPackageManifestDigest`，再运行`powershell -NoProfile -File scripts/test-platform.ps1 -Suite all -GateScope foundation -PackageDirectory artifacts/flash-F13-$flashRunId/package -PackageManifestDigest $flashPackageManifestDigest -ArtifactDirectory artifacts/flash-F13-$flashRunId/gate`。测试启动前及发布结果前核对目录/hash/组件身份，不读取最近包或重新build后默用不同包；PackageManifest不包含自身hash，CLI参数校验的是已写manifest原字节。旧test.ps1另用报告目录，完整/专项/重跑分别标记。

**映射/完成产物:** AP13.01、AP13.03独立入口/基础启动子场景、AP13.07基础包身份、AP20.01、AP20.02、AP20.04来源验证基础、LEG-10阶段门禁；隔离package、manifest/SBOM/来源验证、机器authority组件接口和逐项结果。foundation必需套件/子场景齐全才完成F13；F13不关闭AP13.03真实setup首装/回滚、AP13.07真实安装路径、AP13.08–.10公开发行/安装指南、AP20.04完整更新/回退。S16产出安装器/用户级事务并在同一安装流程消费F13 machine-authority计划/组件，然后按full-product清单再次验证；不因foundation或development all为绿而提前关闭后续AP。

- [ ] 9. 登记`builtin-skill-package-provenance`并核最终本机包内技能字节、来源、许可证/NOTICE及离线目录；将AP25.04纳入F13责任，无许可/伪官方/空正文拒绝入包。
**停止条件:** 关键门禁失败先回对应 F 包修复，再验最终包。真实账号、硬件和工作区迁移各按实际目标与授权验证。F13 交底座，后续 P2–P6 和范围内 LEG 责任按各自证据关闭。

## 交接给后续任务包

F01固定仓库/输入基线，F02退役留档；F03/F04提供源码和schema；F05/F06提供执行与所有权；F07–F10提供恢复/runtime/内容/数据基础；F11/F12提供实际入口；F13提供阶段证据。后续计划只引用这些产物和验收，不再复制本文件的状态表或另建权限/队列/账本。

后续模型/扩展功能可依赖F09/F11的接口做隔离准备；真正整合交付依赖F13。若前置证据受阻，把具体阻断与可以独立推进的部分写入HANDOFF，不能修改dependsOn或把fixture结果更名为真实成功来跳过。
