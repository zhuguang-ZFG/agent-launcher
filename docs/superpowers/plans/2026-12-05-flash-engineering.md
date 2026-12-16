# Flash 执行任务包：工程、编译、仿真与板上验证

> 执行技能：`superpowers:executing-plans`；主Agent按[并行编排规则](../../AGENT-PLATFORM-PARALLEL.md)并行调度具备前置条件的独立任务，每个subagent一次领取一包。先读[执行规则](../../AGENT-PLATFORM-EXECUTION.md)，共享`debug/service.ts`及相关协议文件指定单一owner并显式交接，禁止并发改写；不自动提交或推送。本文件不是完成状态表；状态只回填[HANDOFF](../../AGENT-PLATFORM-HANDOFF.md)，证据对应[验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)。

**Goal:** 把既有P3/P3-B/P4/P5-A/P5-D规格拆成Flash模型可逐步执行的工程任务，完成真实输入、执行、取消、恢复和证据链。

**Architecture:** UI/CLI/Agent共享服务与CommandRegistry；DocumentService协调工程内容，Build/Simulation/Debug/Measurement服务提供领域能力，Host持有进程和硬件执行权。全部副作用复用OperationJournal、当前授权和原有claim/lease，不能各模块重建“任务已结束”的判断。

**Tech Stack:** TypeScript、固定Node/Pi及Electron前端、.NET 10 LTS Windows Host；旧Core继续纯BCL、无新增NuGet。C/C++优先，Rust/MicroPython能力单独声明。

**Spec:** [工程生命周期](../specs/2026-12-05-agent-platform-project-lifecycle.md)、[命令/编译/仿真/性能](../specs/2026-12-05-commands-build-simulation-performance.md)、[公共契约](../specs/2026-12-05-agent-platform-contracts.md)。主路线为[完整计划](2026-12-05-pi-agent-platform-development.md)，前置为[M1底座](2026-12-05-embedded-agent-workbench-m1.md)。

系统集成新增[专项code-spec](../specs/2026-12-05-embedded-system-integration.md)，正式覆盖裸机、FreeRTOS、ESP-IDF、RT-Thread、Zephyr及Linux/Yocto/Buildroot；E18–E20为下方追加执行包，不取消E01–E17既有验收。

E21 落实[文件依赖/上下文](../specs/2026-12-05-file-dependency-context.md)，E22 落实[四来源接入](../specs/2026-12-05-local-project-integration.md)。总 spec §1.1 排除公益签到、机场运营、泛 AI 教程、外部网关及客户端管理、模型反代。原文件和历史证据留存。MCU/Linux/FPGA/PLC 保留的实现和实际验证沿各领域支持矩阵推进，模型直连、HTTP/SOCKS 出站连接及工作区迁移沿 S 包。

| 任务导航 | 范围 | 主要依赖/并行边界 |
|---|---|---|
| E01–E07 | 工程/ChangeSet/构建/六类编译器/语言服务 | E01→E02→E03；E04–E06互斥adapter文件可并行 |
| E08–E17 | 仿真/设备/烧录/Debug/测量/性能/硬件资料 | 依各包实际能力，不用夹具替代实机 |
| E18 | 系统图/资源/原生MCU栈，含RT-Thread与Zephyr | F13/E01/E02/E03；各编译分支按需接E04/E05/E06 |
| E19 | WSL2/Linux executor、Yocto/Buildroot、SSH部署 | F13/E01/E02/E03；与E18并行，纯构建不依实板 |
| E20 | 单系统与跨目标bring-up/runtime诊断/完整验证 | 逐分支接E18或E19；整包需两者，硬件/仿真能力按实际依赖 |
| E21 | 文件分类/真实依赖/ContextPack/文件owner建议 | F13/E01/E03/E07；知识/记忆/SystemGraph按具体分支接入 |
| E22 | 四来源项目引用/host-task/获许可模块复用/实例与导出 | F13/E01/E02/E21；分阶段推进，host-task接E03，不等六类MCU全通过 |
| E23/E24 | FPGA/PLC专业流程与联合证据 | F13/E01/E02/E03/E21；A离线→B仿真→C工具→D设备，逐分支接原服务 |

### 工具接入优先级（2026-12-09）

按[总spec§6.1.1](../specs/2026-12-05-embedded-agent-workbench-design.md#611-工具接入顺序与首条工程闭环2026-12-09)组织原包内子轮次：先E01/E02工程、Diff/Git及恢复，E03/E04真实CMake/ESP-IDF构建与诊断，再由E12静态分支接通同次Artifact的firmware.inspect。首条隔离真实工程先验一个具备环境的adapter，并保留编译失败→修复→复验→固件检查及UI/CLI/Agent各入口证据。随后E05扩PlatformIO/CubeIDE，E07语言服务与E10/E11/E12硬件分支按已满足依赖推进；仿真、测量、资料/MCP及系统/FPGA/PLC沿原包交付，独立分支不等待无关设备。

这只是原任务的接入顺序，不改dependsOn、F13底座门槛或最终AP范围，不新建任务账本；E06及其他既定能力仍须完整交付。现有纯字节算法可继续软件验证，模型工具发布必须具备F09工具准入及F13/E03来源接口。具体派单和完成状态仅在HANDOFF维护。

## 共用执行约定

以下文件名是拟创建/修改路径；已有同职责文件时先定位，扩展原文件，不复制平行实现。执行者先读路径下AGENTS及现有接口。新建文件前使用`rg --files`核对；其他Agent正在修改的文件先协调所有权。

- 本文`F13`指[F底座包](2026-12-05-flash-foundation.md)的独立发行/干净系统/阶段门禁完成，包含其传递依赖：固定源码/包、contracts运行时Schema、HostAuthority/RootOwner、OperationJournal、ToolBroker、回执/事件游标、取消、StorageReservation/RetentionPin及命令入口可用；缺项先回前置任务，不在工程包内写替代账本。
- 新执行用`CommandEnvelope`；同OperationId重发先按公共契约§10.1读取原记录，不能用新revision/权限epoch重算旧`intentDigest/requestDigest`。新派发检查当前权利，取消不恢复已发生副作用。
- `ConnectionState`、会话phase、OperationReceipt和领域状态分别处理；断管只使客户端缓存stale，不自动停任务。旧事件不能覆盖新project/target/attempt。
- 工程路径、代码和工具版本用测试副本；无真实板卡/仪器资料时不猜型号、通道、flash偏移、电压或命令。先做固定夹具，真实分支标受阻，继续没有该依赖的任务。
- UI按[UI规范](../specs/2026-12-05-agent-platform-ui.md)连接真实服务，按钮显示可用/不可用原因、实际对象、OperationId、取消和失败入口。测试须有系统指针/键盘证据；不能用直接Invoke替代全部UI验证。
- 每包7–10个顺序步骤。执行时一个步骤包含的文件较多，按同一验收行为拆小提交单元；不得把未运行的代码签名或样例数据记为完成。
- 任务停止只限受阻分支。缺授权、能力或设备时记录确切缺项，不用另一编译器、模拟器或录制样本代替原目标通过。
- E01–E24共同落实总spec§1.2–1.4的工程流程及五项优先能力：按本领域提供画像、可审阅需求/测试、执行、诊断、时序/资源与协议证据，交付固定工具/目标/接线/示例/测试/限制的工程适配包。复用原S06/S12 manifest、Artifact及领域接口；不为每个工具新增独立任务账本或常驻菜单。跨领域接口先由原owner交接，未列出独立分支前置/文件/测试/产物时等待原包门禁，不能口头跳过依赖。

## 文档简称与验证命令

简称仅用于缩短必读清单：工程=工程生命周期；专项=命令/编译/仿真/性能；公共=公共契约；数据=[数据生命周期](../specs/2026-12-05-agent-platform-data-lifecycle.md)；总规=[产品总spec](../specs/2026-12-05-embedded-agent-workbench-design.md)；UI=UI规范；参考=[开源核对记录](../specs/2026-12-05-agent-platform-references.md)。章节号必须打开阅读，不能仅阅读本任务标题。

| 标记 | 命令/使用方式 | 当前性质 |
|---|---|---|
| V0 | `powershell -NoProfile -File scripts/test-platform.ps1 -Suite engineering-E01 -ArtifactDirectory artifacts/flash-engineering/E01/check` | F03创建-Suite入口后，每包登记`engineering-<包ID>`套件；将E01替换为当前包ID，只跑本包真实测试，未知套件/零测试必须失败 |
| V1 | `npm run platform:typecheck`；随后`npm run platform:test` | M1要求创建的平台命令；当前计划不是命令存在的证明。开始前核对package.json，不存在回前置包，不能运行成功无测试的占位脚本 |
| V2 | `npm run platform:test:desktop` | M1要求创建；测试文件须被实际runner发现，报告包含本包AP用例名 |
| V3 | `powershell -NoProfile -File scripts/test-platform.ps1 -ArtifactDirectory artifacts/flash-engineering/<包ID>` | M1要求创建的集成门禁；先核对脚本和参数实际存在，只在本包完成或跨模块问题需要时执行 |
| V4 | `powershell -NoProfile -File scripts/build-platform.ps1 -Phase product -OutputDirectory artifacts/flash-engineering/<包ID>/package` | M1要求创建；独立包放到源码树外做实际启动，路径占位替换为本包ID |
| O1 | `powershell -NoProfile -File scripts/test.ps1` | 既有旧平台门禁，仅修改旧模块或回归责任要求时运行；不能代替新平台测试 |

每包步骤1同时将该包列出的测试文件登记到对应`engineering-E01`至`engineering-E22`套件；开发中优先V0，V1/V2用于本包整合检查，不重复无关长门禁。V1/V2若P0固定了其他实际名称，先更新执行规则的唯一命令台账及本计划引用，再运行；禁止靠猜测传`--filter`等未定义参数。每包的测试文件和用例名称在下面明确；先确认失败原因，再实现，再记录通过。运行外部编译器/模拟器/探针的argv由固定版本适配器和官方资料确定，本文不提供未核对的厂商CLI参数。

所有包证据放`artifacts/flash-engineering/<包ID>/<runId>/`：`manifest.json`记录包ID、AP、产品/源码/差异摘要、机器、工具、输入摘要、evidenceKind、expected/actual及退出状态；日志/截图/原始采集另存Artifact引用。受阻同样写原因与已完成独立验证，不创建包级状态表。

## E01：工程导入、字节保真、工作树与目录重新关联

**打开文档绑定：** 消费工程§2/§3.2的DocumentSnapshot.bindingRevision/bindingState与ActiveDocumentExpectation。原DocumentService排序源/目标打开、编辑、关闭和保存，删除草稿保留bufferId与最后位置；旧绑定保存零写入，明确另存返回新目标snapshot且失败保留原稿。原`byte-format.test.ts`与编辑器集成测试追加打开clean文件改名后继续编辑保存、case-only改名、deleted草稿另存、目标磁盘不存在但已有新文档buffer冲突；E02接持久ChangeSet迁移，E01不自行做第二文件事务。

**dependsOn:** F13。

**Git交接边界：** E01交付状态、stage/unstage/commit/push及revert/discard只读预览；内容撤销执行与新revert提交由E02在原ChangeSet上交付。E01通过不等待E02；向E02交接冻结Git快照/预览、原commit执行/查询适配和原CommandRegistry贡献接口，不提前注册可执行撤销handler。

**必读:** 工程§2、§3.3–3.5、§3.10、§3.12、§4；公共§3、§4、§11.1；总规§6.1；UI§4.1–4.2、§6.1。

**拟改文件:** `packages/contracts/src/documents.ts`、`projects.ts`；`packages/workspace-service/src/projects/{service,rebind,worktrees,lfs-materialization}.ts`、`documents/{bytes,service}.ts`；`src/AgentLauncher.Host/Git/WorktreeExecutor.cs`及其已交接Git执行适配；`apps/desktop/src/features/{projects,editor}/`与现有CommandRegistry贡献；`tests/platform/projects/{import-rebind,byte-format,worktrees,lfs-materialization}.test.ts`并扩充原worktree套件。commonDir准入消费F06现有HostAuthority，不新建跨根锁或Git状态服务；共享contracts和F11命令注册由原owner交接，E01只在P3工程能力交付时贡献project.git行为，不提前扩F11 foundation。

**输入→输出:** `ProjectRootBinding{projectId,worktreeId,realPathIdentity,rootRevision,state}`；`DocumentSnapshot`含worktreeId、原始diskHash、解码contentHash、bufferRevision、dirty、byteFormat；`previewRebind/applyRebind`使用冻结候选身份与expectedRootRevision，输出新绑定，不移动文件。`previewWorktree/createWorktree`使用工程§2的WorktreePlan：源根/HEAD/index/选择清单/选定源码manifest/buffer revision/destination/planDigest→独立WorktreeBinding；创建沿原Journal返回回执，副作用前持久PendingWorktreeIdentity。`previewWorktreeCleanup`判别已发布binding与原creationOperationId；后者从原Journal取得pending revision/digest、实际owned项及Git登记事实，未发布绑定也能预览，不新增清理账本。

WorktreePlan另固定materializationManifestRef/Digest；逐路径SourceInputMaterialization沿工程§2定义representation、attributesDigest、pointerDigest/OID/size、payloadArtifactRef/payloadDigest/materializationState。E01拥有类型及LFS识别/本地封存实现，向E03/E04交接，不让构建adapter各自猜pointer是否等于真实资源。

- [ ] 1. 建立ESP-IDF/STM32只读识别夹具，包含多target、中文/空格路径和伪造同名根；断言未选择target不改任何文件。
- [ ] 2. 编写UTF-8/BOM、UTF-16、GBK、mixed-newline字节夹具；未修改保存前后bytes必须完全相同，不能只比较字符串。
- [ ] 3. 实现明确编码识别和严格解码，保留原始字节/换行映射；无可靠编码输出EncodingAmbiguous，禁用覆盖保存并保留草稿。
- [ ] 4. 实现ProjectId/worktreeId与物理根身份绑定，主根也有稳定worktreeId；各树独立root/source revision，路径消失为missing，同路径换目录为identityMismatch，阻止沿旧根或当前UI误选树执行。
- [ ] 5. 实现rebind预览和单一绑定提交：列已知配置/Git线索、受影响引用与活动操作；ProjectBusy时不强行迁移。
- [ ] 6. 连接导入、文件查看、编码提示和重新关联UI；dirty草稿保留旧rootRevision，合并/另存才产生新DocumentSnapshot。
- [ ] 7. 实现工作树预览：HEAD/index/disk/buffer不同的夹具，固定Git归属、index语义清单、selectedSourceManifest、逐路径基线/删除/未跟踪选择与排除原因；dirty选择保存后重预览/明确磁盘/仅新树buffer快照，不能以HEAD代当前内容。
- [ ] 8. 实现Host受管detached创建和冻结字节物化；commonDir沿HostAuthority互斥，重核原根/HEAD/index/buffer和目标身份，禁止隐式hooks/过滤器、stash/reset/clean/commit。原创建Journal在副作用前持久pending身份，逐阶段记录实际checkout/gitDir、owned项身份/字节与登记状态，absent/unknown分开；完整核验才发布新worktreeId。外部Git锁/既存目标拒绝，注册后崩溃/取消保留WorktreeIncomplete及原creationOperationId；计划输出不能充当已创建事实。
- [ ] 9. 用V0/V1/V2验证导入/字节/rebind/工作树流程，实际隔离Git仓库跑部分暂存、未跟踪头文件、草稿、双树争commonDir与物化失败；核对源文件/index/refs/草稿均不变，新树只含选定字节。UI列明基线、排除项和失败恢复，清理另行预览，不能删除后续用户编辑或未知claim目录。
- [ ] 10. 加LFS预览/离线物化分支与lfs-materialization套件：冻结所选属性和pointer，验证本地payload的SHA-256/size后封存；HEAD/index须匹配所选OID，dirty磁盘payload形成新源码并保留baselinePointerDigest。pointer-only/缺对象/错OID-size/属性变更阻止完整工作树发布，零自动fetch/smudge/filter；实际隔离仓库证明本地payload正常物化，证据交给E04做资源编译认证。
- [ ] 11. 扩展原Git适配与WorkspaceService的GitOperationPlan，覆盖stage/unstage精确路径/块、commit、push及revert/discard只读预览；未交接E02时撤销apply返回CapabilityUnsupported、零内容写入。真实隔离仓库中HEAD/index/worktree/untracked/dirty buffer互不混写；暂存一块不改其它用户index，commit回执核对实际OID/tree，网络操作必须显式remote/branch批准、Egress和同OperationId未知结果查询，force/自动PR无入口。
- [ ] 12. 实现原WorktreeCleanupPlan的published/incomplete分支。已发布树按已集成干净清单及原pin/claim/dirty规则；incomplete以原creationOperationId读取持久pending身份并关闭原创建准入，确认执行已收尾，分别验证known owned partial项与仅Git登记残留，无需先发布binding或曾集成。注入每阶段崩溃、后续编辑/新增文件/替换目录、unknown、活动Job/claim与RetentionPin，匹配原owned事实才按同一清理OperationId续办，已发布dirty树不能转incomplete。部分物化导致普通Git remove拒绝时仅用经验证逐项owned删除/精确登记结算，不能证明则CapabilityUnsupported；不用force/reset/clean/全库prune，不删除branch/共用对象/源树。
- [ ] 13. 以隔离Git仓库逐个执行stage/unstage、commit和经用户批准的non-force push，另验revert/discard预览不写内容且不阻E01交付；真实撤销由E02测试。commit绑定实际OID/tree，push绑定remote/branch/expected remote commit并检查Egress，remote advance使plan stale。拒绝执行未授权hook的调用数为0；已批准hook按冻结摘要执行。ACK未知沿原OperationId查询，不force、不新ID重发；不自动创建PR。
- [ ] 14. 对项目内requirements/design/task spec文件做E01有权只读扫描与身份/source revision引用；检测外部编辑时只报告存在候选变更，由E02建立ProjectSpecRevision/SpecImpactPlan，不在E01改写文件、生成Task、执行脚本或更新验收。

**正常例:** GBK工程读取中文、未编辑保存零写入；用户将工程复制到新盘后显式rebind，ProjectId不变、rootRevision增加、旧历史可看。HEAD/index/disk/buffer为v1/v2/v3/v4时，明确选v4与未跟踪board.h产生独立树；原v3、暂存v2和草稿v4不变。同仓库新树修改只stage用户选择的header后，提交OID可核对；干净且已集成的工作树按原回执清理，dirty树保留。注册后物化取消且未发布binding时，以原creationOperationId核对并清理完全匹配的owned残留或仅Git登记，清理重启不重跑创建。

**故障例:** 新字符无法用GBK表示返回EncodingUnrepresentable，磁盘不变；同名新目录不得继承旧写权限；旧rootRevision异步回调不能刷新新工程。预览后切分支/暂存/改buffer返回PreviewStale；外部Git锁不能删除，注册后物化失败不启动Agent。partial目录新增用户文件、原owned文件被改或登记结果unknown时WorktreeCleanupBlocked/RecoveryRequired，保留现场；不能用incomplete清理已发布dirty树。未验证子模块组合明确CapabilityUnsupported。LFS缺payload或同大小错内容分别LfsPayloadUnavailable/LfsPayloadMismatch，不把pointer文本显示为资源已恢复。

**验证/证据:** V1验证只读导入/rebind/字节与WorktreePlan；V2真实选择工程/编码/候选目录/工作树基线及创建清理。保存原始bytes、绑定前后manifest、草稿、WorktreePlan/WorktreeCleanupPlan与GitOperationPlan、Git状态及index/refs/remote ref前后对照、hook grant/零执行计数、失败步骤和同OperationId恢复回执。worktree套件追加未发布binding的owned partial/仅登记、清理逐阶段恢复及用户改动/unknown阻断，保存原创建与清理操作关联、pending revision/digest及零force/prune计数。向E02交接Git快照/撤销预览、commit执行/查询和registry接口，E01撤销写入计数0。LFS另留属性/pointer/payload/物化清单与零隐式网络/过滤器调用计数；fixture中的Git成功不能代实际隔离仓库行为通过。

**AP:** AP01.01、AP01.02、AP01.03、AP01.04、AP03.01、AP03.04、AP03.06、AP12.06；项目内worktree创建/清理复用AP01.03/.04，精确Git状态/暂存回执关联AP03.01及AP03.04。

**停止/可继续:** 文件编码或目录身份无法确认只阻止相应写入/rebind；继续其他编码样例与只读历史。不存在真实SDK不阻止本包只读识别。

## E02：多文件ChangeSet、部分失败和可达恢复

**文档绑定与恢复：** 原`changeset-recovery.test.ts`与documents/{changesets,recovery,barrier}.ts冻结两端expectedDocuments完整集合和bindingTransitions；文件核实后与ChangeSet/sourceRevision同次持久提交bindingCommit，再发事件。覆盖rename/delete完成后绑定提交前崩溃、提交后事件前崩溃、恢复中用户继续输入、目标新buffer竞争；原文件动作不重跑，bindingRevision不重复推进，keptPartial/回退绑定匹配实际最终路径。AP03.01/.04/.05按同源快照验证UI/CLI保存结果。

**审查/验证证据增量：** 读取工程生命周期§3.7–3.8；在原证据模块及Schema接ReviewExecutionProvenance和ValidationPlan，记录冻结Diff/源码的必读与实际读取、执行run/模型/Context及作者关系。测试同run换角色自审、两review只重复作者摘要、合并后沿用旧subject、删断言/全skip洗掉原失败；原服务登记证据，模型不能自行写passed。S10只消费公开接口，E02不等待S10完成。

**dependsOn:** F13、E01。

**Git撤销消费者：** 本包在原ChangeSet执行/恢复就绪后接E01的revert/discard预览与commit适配，交付真实内容撤销及新revert提交；不反向阻塞E01，不新增任务包、Git服务或修改事务。

**恢复与构建交接：** E02交付真实恢复屏障及单次持久提交的最终冻结源码manifest/sourceRevision，并用受控fixture reader验证平台消费者的准入、等待/排空和释放边界；不依赖尚未交付的E03执行器。E03必须消费该接口，完成恢复后真实新构建读取最终清单的联调并保存实际输入证据；E02的fixture结果不替代工程§6/AP03.05要求的真实构建来源，该验收分支在E03通过前保持开放。

**必读:** 工程§2、§3.2、§3.6、§3.10、§5–6；公共§10.1、§11.1；数据§3；UI§3、§6.1。

**拟改文件:** `packages/contracts/src/{engineering-evidence,projects,documents}.ts`；`packages/workspace-service/src/documents/{changesets,recovery,barrier}.ts`、`projects/{engineering-evidence,specs}.ts`；`src/AgentLauncher.Host/Files/ChangeSetExecutor.cs`；`apps/desktop/src/features/changes/`；`tests/platform/projects/{changeset-recovery,integration-evidence,spec-lifecycle}.test.ts`及E01原Git套件/原CommandRegistry贡献。撤销执行接E01已交接的Git适配，不复制commit或注册服务。证据Schema/适用性接口由本包owner实现并交接S10/E03，消费者不得复制类型或同时改该共享文件。

**spec-first子步骤:** E02可在原TaskService写接口尚未交接前独立交付ProjectSpecRevision、需求/设计/决策Artifact、SpecImpactPlan及只读TaskMap draft。该子步骤不注册/创建TaskRun，不依赖S10完成，不声明任务可执行；S10交付TaskService consumer后才将用户确认的draft经原preview变成Task/ValidationPlan关联。文档写入继续走本包原ChangeSet和CAS。

**输入→输出:** `ChangeSet.worktreeId/entries/selectedEntryIds/previewHash/rootRevision`；每entry允许绑定文件范围hunk manifest与selectedHunkIds，逐项beforeHash、intendedAfterHash、pending/unknown/applied/restored/conflict/retained及verification；hunk组合后重新生成完整文件Artifact/patchDigest，不增加第二修改事务。恢复产生新OperationId、resolution、最终manifest和sourceRevision。`previewIntegration`将源树base/final与目的当前manifest归一为同一ChangeSet；工程§2的EngineeringEvidenceSubject绑定base/patch/final/method/执行树版本及subjectDigest，ReviewEvidence/ValidationEvidence保持不可变；prepare/record/checkEngineeringEvidence提供当前适用性供S10查询。

**ProjectSpecRevision子接口:** `ProjectSpecService.previewRevision/applyRevision`写原ArtifactStore与DocumentService CAS，不写Task权威；`previewTaskGeneration`先输出TaskMap draft与ValidationPlan候选引用，项目文档视图的requirements/design/tasks及manifest字节仍沿ChangeSet。版本变更时生成SpecImpactPlan，保留未受影响Task draft并列旧Evidence stale。S10后续消费draft创建实际Task，E20以已交接S10能力做实际Task/运行验证联调；缺TaskService只阻此消费者分支，不阻E02的规格/ChangeSet/恢复交付。

- [ ] 1. 写create/write/delete/rename、Windows仅大小写改名及同文件hunk组合测试；目标碰撞、选中项依赖未选项、重叠/错源hunk时零写入。hunk ID绑定base摘要/范围/上下文与diff parser版本，整文件与hunk选择互斥。
- [ ] 2. 暂存精确输出及恢复字节；验证空间/权限/全部输入，取得平台写屏障，实现已有live读取排空及新消费者等待；本包用受控fixture reader覆盖已有读占用未排空时零写入，真实构建接入交E03。
- [ ] 3. 将逐项意图持久化为unknown，再调用Host修改；结果核对并持久后才applied，不用计划摘要充当实测。
- [ ] 4. 注入第二项拒写和replace后回执前崩溃；UI展示真实partial/interrupted及每项事实，阻止新构建消费半套代码。
- [ ] 5. 实现previewRecovery核对源/目标/中间路径和bufferRevision；不可读为unknown，确认不存在才用null。
- [ ] 6. 实现继续、条件回退、显式保留；B-user与计划不同先conflict，选择保留转retained，禁止自动覆盖后续编辑。
- [ ] 7. 在最终核对与单次提交中保存resolution/manifest/sourceRevision后解除屏障；keptPartial不依赖先构建，也不把原补丁标成功。
- [ ] 8. 实现previewIntegration的三方清单/冲突与预计结果，源树选择和批准子集仍生成ChangeSet；完成后发布实际最终manifest。禁止git merge/cherry-pick直接绕过DocumentService，两个无文本冲突补丁也不能直接标组合功能通过。
- [ ] 9. 实现服务计算subjectDigest、不可变Review/ValidationEvidence登记及current/stale/missing/inconclusive查询；核对真实操作/执行者/原始证据，拒绝模型自报passed。集成、冲突解决、keptPartial、方法变化或后续编辑使不匹配证据stale，输出需重验的依赖，S10消费requiredSubjectDigest；不等S10交付才做本地契约测试。
- [ ] 10. 用V0/V1/V2演练取消/崩溃/恢复确认期间编辑及两个分支通过后集成；旧审查、迟到旧测试不能给新manifest绿灯，所有未批准项bytes不变。恢复检查点/撤回源码保留原硬件回执且零自动重烧；记录本地证据失效与S10集成分支分别是否实际执行。
- [ ] 11. 在原ChangeSet suite证明：同文件两个块只接受一块时重建的完整字节仅含该批准块；字符编码/BOM/混合换行保真。另一块、同文件未选输出、其它未授权entry保持原bytes；组合后产生新patchDigest与subject，ValidationPlan要求的构建/测试未通过时不得报任务完成。
- [ ] 12. 为hunk选择生成/读取diff manifest并验证同一套件中的二进制、重叠、缺上下文、跨格式、编码不可恢复、错源、旧BufferRevision以及hunk/整文件混选；每种错误均零写入并保留草稿。UI/CLI呈现同一ChangeSet预览和批准回执，恢复不能二次应用。
- [ ] 13. 在不调用TaskService的前提下，写spec-first子步骤行为用例：requirements/design parent revision/独立digest、needs-input、人工确认decision、TaskMap draft链接Requirement ID与ValidationPlan、改变阈值后的影响图/证据stale、并发修改CAS。断言没有实际Task/TaskRun生成、没有自动运行hook；对接S10的Task创建为后续明确接口consumer用例，不列作E02子步骤依赖。
- [ ] 14. 消费E01冻结revert/discard预览，discard生成普通ChangeSet；revert固定原commit/tree与预计最终manifest，原Journal关联ChangeSet及追加新commit子操作。实际隔离仓库验证完整批准结果才经原commit适配提交精确revert tree，无关index/用户内容与原commit不变。partial/keptPartial、HEAD/index或后续源码变化不自动提交；注入文件应用后commit前、commit失败与commit成功ACK丢失，查询原记录中的子操作，零重复写入/提交。GUI/CLI通过同一计划/回执接原registry，能力验证通过后才注册撤销执行handler；未交接时明确CapabilityUnsupported。

**正常例:** 同文件driver.c同时更改retry逻辑和timeout初始化，用户只选择retry hunk；服务组合成完整driver.c字节，未选timeout变更与同文件其他entry不进入结果。之后A-after成功、B失败；核实并保留B-user后提交keptPartial，受控fixture reader仅在提交/解锁后取得最终冻结清单，真实新构建的消费断言交E03执行。两个子树汇入C后按C的subject重新审查/验证，历史A/B证据仍可查；S10仅在C所需证据通过后放行。用户批准撤销原commit后，完整revert ChangeSet与新commit均可追溯，原历史与无关用户index保留。

**故障例:** B replace成功但回执未写保持unknown；确认期间B再变返回RecoveryConflict/SourceChanged，不解锁、不以旧备份覆盖；取消不表示文件自动还原。revert文件已改但commit失败时分别保留文件/提交事实，partial或HEAD/index变化不自动补提交；commit ACK未知只查原操作。C审查后再编辑D，C的迟到测试只补历史；EvidenceStale不能因为Task.completed绕过，更不能由源码撤回抹掉已烧入C的设备事实。

**验证/证据:** 故障注入只用隔离目录；记录每个journal边界、真实bytes、屏障等待/排空/释放、最终冻结manifest/sourceRevision及UI恢复操作。受控fixture reader证明未完成恢复提交的partial/interrupted、unknown或未解决conflict期间不取得新输入，提交前再次变化仍不放行，且最终提交后只取得A-after/B-user清单；保存其读取/阻塞轨迹并标fixture。向E03交接屏障接口、最终清单引用/摘要和故障用例，真实新构建读入证据由E03补齐，不能据fixture关闭AP03.05该分支。integration-evidence保存base/patch/final/method/subject、原始审查/测试引用、stale原因与重新调度请求；不得把文件无冲突当验收证据。原Git/changeset套件另存discard/revert预览、ChangeSet/提交子操作关联、原与新commit/tree、无关index/文件前后摘要、故障恢复及GUI/CLI registry能力交接；E01预览通过不替代E02撤销执行通过。

**AP:** AP03.02、AP03.03、AP03.04、AP03.05、AP16.01、AP16.02、AP16.03、AP19.04、AP25.03；hunk子集链接到同一Task/ValidationPlan，依赖审查/验证仍逐当前subject验收；Git内容撤销及新revert提交复用AP25.03。

**停止/可继续:** 未核实unknown/conflict仅锁相关资源；可继续验证其他测试根与旧不可变证据查看，不删日志来解锁。

## E03：环境、BuildPlan与产物执行核心

- [ ] 0b. S12版本接口到位后按编译专项§3.1.1联调工程pin与升级/回退，原build/core测试注册`toolchain-project-pin-switch`（AP04.04，build）：两个工程分别锁旧/新版，升级不改绑定，profile CAS后只影响后续任务，活动/unknown旧任务保留可执行文件，旧产物/缓存不能充当新版本证据，回退保留新记录及用户代码；有引用版本禁止受管删除。S12未到位可继续已有工具的EnvironmentProfile，不将此消费分支反向加为底座前置。

- [ ] 0a. 按总spec§6.1.2向E12交接原ArtifactStore的读取授权、不可变BuildResult/manifest/artifact成员关系及同一消费字节hash校验接口；共享`build/`与`artifacts/manifest.ts`归本包，E12只消费。纯静态分析不改变inputProof/automaticUseEligible，不新增并行来源库。

**自动验证接入：** 实际build/test结果按工程§3.8冻结ValidationPlan的方法/必需断言和测试源摘要输出；原始失败/未发现/skip/受阻分别保存，后续修复或测试标准变更生成新subject/计划并重验，不能仅退出0让S10自动收尾通过。S09关键结论检查按真实方法/产物/运行消费，不复制构建成功为实板成功。

**dependsOn:** F13、E01、E02。

**必读:** 专项§3.1、§3.3（含§3.3.1诊断来源）、§3.5；工程§2、§3.5–3.6；公共§4、§10.1、§15；数据§3；UI§8。

**拟改文件:** `packages/contracts/src/build.ts`；`packages/embedded-tools/src/build/{profiles,planner,executor,diagnostics,validation-evidence}.ts`、`artifacts/manifest.ts`；`src/AgentLauncher.Host/Build/`；`tests/platform/build/{core,validation-evidence}.test.ts`。消费E02交接的证据接口，不改写该owner文件或另建完成状态账本。

**输入→输出:** EnvironmentProfile固定tools/SDK/env/locks/capabilities；BuildPlan固定project/worktree、inputSnapshot、steps的toolId/argv/cwd/outputRoots、目录身份、expectedArtifacts和digest；输入manifest继承E01的materializationManifestRef/Digest及SourceInputMaterialization，不另定义LFS身份。输出BuildResult及不可变ArtifactManifest；结构化BuildDiagnostic和BuildSourceMapping严格沿专项§3.3.1，在原build.ts/diagnostics及ArtifactStore交付，固定生产者/路径语义/来源manifest/字节快照和明确range basis，不另建映射服务。实际构建/测试按EngineeringEvidenceSubject输出ValidationEvidence，绑定buildResultRef/artifactManifestRefs、runnerRef/environmentDigest/inputManifestDigest/实际结果，提交给E02证据服务；不把构建成功当所有测试通过。

- [ ] 1. 用回显argv/cwd/env及派生子进程的受管测试程序写失败测试；中文路径须作为一个参数传递，无shell拼接。
- [ ] 2. 实现环境探测状态与profile revision；只在子进程构造allowlist环境，不修改全局PATH、不记录完整环境秘密。
- [ ] 3. 生成无环步骤DAG，绑定project/worktree/target/ABI/source/config/dependency及选定工作树基线；dirty buffer按保存重建或明确磁盘版处理，不能切回主根或HEAD编译。检查实际消费LFS路径的representation/materializationState，需要payload而仍pointer-only/missing/mismatch时在configure/打包前拒绝；动态输入不能证明是否消费则unknown/unproven/automaticUseEligible=false，禁止自动hydrate。
- [ ] 4. 消费E02恢复屏障，取得可用最终源码manifest/sourceRevision后才冻结BuildPlan.inputSnapshot并派发；未完成恢复提交的partial/interrupted或待核对时不启动新构建，输入固定后再次变化按原SourceChanged/PreviewStale规则拒绝。live构建读占用须参与写前排空，不能仅检查一次状态。取得build目录单写lease和容量预留；并发不同目录可运行，同目录configure/build/clean排队可取消。
- [ ] 5. 接Host进程、日志Artifact和结构化诊断；日志归并前保存生产step/task、实际cwd/路径基准与原日志范围，按已封存sourceMappingRef定位源/生成/依赖的准确manifest entry和字节快照。未知生产者、映射歧义或未物化内容只保留raw及原因，不按当前目录/同名路径猜定位或生成修复；文件已唯一确定但列单位/范围无法换算时保留mapped和range=null，可只读原快照，禁止猜列修复。历史跳转使用原快照，当前修复重新核对DocumentSnapshot、worktree/root/source并走原ChangeSet。取消先停止派发再确认所属子进程排空，不因父进程退出释放。
- [ ] 6. 验证产物存在、hash/target/格式和输入证明；exit0缺ELF为ArtifactInvalid，失败后不认旧ELF。ValidationEvidence核对subject.finalSourceManifestDigest与BuildResult.sourceDigest及关联BuildPlan.inputSnapshot.sourceManifestId的源摘要，完整生成输入/依赖另记inputManifestDigest，并绑定方法/runner/环境及产物；未知输入或缺原始结果为insufficient-evidence。仅编译退出0不得满足要求执行测试的method，零测试/全skip拒绝passed。
- [ ] 7. 实现owned-root clean与缓存身份；拒绝根外/联接点/用户文件及隐含upload/flash目标，工具链缺失不自动下载。
- [ ] 8. 接/build、/clean与UI任务/诊断/产物，执行V0/V1/V2；保存两个并发工程取消其中一个，以及集成C开始验证后人工改为D的证据。C回执只用于C历史，D仍需新subject验证；两分支独立测试不能代最终集成测试，结果登记不得绕过当前版本检查。联调E02的A-after/B失败→保留B-user→keptPartial恢复：恢复提交前新构建派发数为0，提交后用真实构建执行器消费A-after/B-user，并以实际读取字节/输入摘要和产物来源证明没有使用半套代码或原A-after/B-after预览；fixture reader不能替代此项。

**正常例:** 环境A构建得到绑定worktree/source/env的产物，环境B并行运行互不污染；GUI/CLI重复相同OperationId只执行一次。E02完成keptPartial后，真实新构建的BuildPlan/BuildResult和产物来源均绑定已提交的A-after/B-user最终清单。最终集成C的真实构建/测试产生C的ValidationEvidence，所用输入与subject一致。

**故障例:** 预览后工具版本变化为PreviewStale；缺工具DependencyUnavailable；取消未确认为interrupted/待核对，不刷新成成功或删除别人的输出。把另一worktree产物、旧manifest测试、零测试成功退出用于当前subject分别拒绝或标EvidenceStale/EvidenceIncomplete，不把新任务显示已通过。受管测试打包器即使能成功处理pointer文本，LFS未物化准入仍拒绝，不能以exit0/ELF有效证明payload正确。

**验证/证据:** V1检查core与validation-evidence测试实际被发现；保存argv数组、环境差异、Job树、cache hit/miss、clean前后目录清单及零设备调用记录。core覆盖缺/错LFS输入的拒绝、已封存payload的正常准入及零隐式网络/过滤器；另保存最终源码与实际构建输入映射、方法/runner版本、原始测试数量/结果及迟到回执不污染D的证据。原core套件增加两cwd报告同一relative path、并行输出交错且生产者缺失、Windows真实大小写语义与Linux大小写区分的映射正反例；原工作树变更/执行目录已删时仍只跳封存快照，生成/依赖/未物化条目不改指当前源码，无映射仅raw且自动修复数0。夹具证明诊断合同，不代替E04/E19真实工具定位证据；映射缺失不掩盖实际编译失败。

**AP:** AP01.02、AP01.03、AP03.05（恢复后真实构建消费联调）、AP04.02、AP04.03、AP04.04、AP04.05、AP04.06、AP04.07、AP16.01、AP16.03、AP19.04、AP22.01、AP25.03。

**停止/可继续:** Host/Journal基础不可靠时停止执行实现并回前置；外部SDK缺失仍可完成结构化进程/产物/取消夹具。

**首条工程闭环交接：** E03/E04负责真实失败构建、诊断定位及新ChangeSet修复后的成功构建，将本次BuildResult/ArtifactManifest交给E12静态检查分支；按总spec§6.1.1保留同一工程/最终源码/环境/产物摘要链、取消与产物被替换反例。先取得一个adapter的实际证据再扩第二个，不用回显程序替代这条集成验收，不因单例通过关闭AP04.01/.06。

## E04：CMake与ESP-IDF适配及输入认证正例

- [ ] 0a. 按总spec§6.1.2冻结首个工程`first-engineering-input.json`，完整记录来源/许可/目标/工具实际版本摘要、错误/修复patch、预期ELF及包身份；先CMake STM32F103C8T6，缺环境才在冻结前选ESP-IDF ESP32，两者皆缺则受阻。`tests/platform/build/first-engineering-flow.test.ts`由本包维护，交付时登记build suite；必需场景`first-engineering-frozen-build-repair-inspect`（AP04.01）。E02/E03/E12及各入口owner交接后验真实基线→固定编译错误→Diff修复→复验→同次ELF检查，保存原始失败/成功链、换revision不混证据及零设备调用。集成分支等待所需服务，E04本身构建准备不等待E12整包，不改dependsOn。

**dependsOn:** F13、E03。

**必读:** 专项§3.2–3.3及AP04.07；工程§2、§3.5的SourceInputMaterialization/LFS；总规§6.1–6.2；参考的ESP-IDF、PlatformIO限制；公共§4。

**拟改文件:** `packages/embedded-tools/src/build/adapters/{cmake-ninja-gcc,esp-idf}.ts`、`build/{input-proof,generated-inputs}.ts`；`src/AgentLauncher.Host/Build/InputProtection.cs`；`tests/platform/build/{cmake,idf,input-proof}.test.ts`；`tests/platform/fixtures/build/`。

**输入→输出:** 两adapter产生同一BuildPlan；inputSnapshot.executionMode、materializedSnapshotRef/protectionEvidenceId；生成输入记录producerOperationId/generatedManifestDigest/consumerStepIds；BuildResult.inputValidity/inputProof/automaticUseEligible分开。

- [ ] 1. 确认本机已授权工具版本；锁定两个隔离工程及许可证/来源，记录固定CLI文档后写结构化argv适配，禁止猜参数。
- [ ] 2. CMake读取Presets/toolchain/target，ESP-IDF读取target/sdkconfig/锁文件；不隐式set-target或覆盖用户配置。按[研究G01/C02](../../research/github-pain-points-20261208.md)在原idf套件加入所选target、sdkconfig与实际子进程IDF_TARGET冲突、不同IDF工具/Python环境串用的反例；清理build目录不当作来源一致证明，派发前失配明确拒绝或返回可审阅的新预览，不删除用户配置或修改全局PATH。
- [ ] 3. 每类实现configure/build/clean、原生日志诊断和产物；按专项§3.3.1用受验证的编译器/构建工具输出协议取得生产者及诊断路径基准，保留与实际编译一致的映射，不能把Ninja父cwd或最后一条目录提示套给所有并行输出。生成头、SDK/依赖诊断分别关联其封存manifest，无法确定则沿E03的raw-only分支。ESP读取生成的分区/flash元数据，不凭app.bin猜布局。
- [ ] 4. 建立源快照、可写生成目录和消费阶段边界；生成写者排空后封存头文件/源/链接输入，消费者实际读封存版本。
- [ ] 5. 选择并实测Windows输入保护措施；验证覆盖/替换/删除/目录替换和既有写句柄，不能只设只读属性或比前后hash。
- [ ] 6. 完成两个“生成头→封存→编译”认证成功实例；原工作树继续编辑时结果标历史快照，不把新编辑内容当产物来源。ESP-IDF另加入本地LFS payload的资源打包正例，复用E01物化清单，实际ELF内嵌资源hash/size与冻结payload一致；只拿pointer的对照由E03前置拒绝，不能用一次正常ELF替代资源核对。
- [ ] 7. 注入A→B→A、短暂头文件与监测丢事件；无法证明实际输入则unknown/unproven且automaticUseEligible=false，仍可保留非认证产物供显式新预览。
- [ ] 8. 执行V1及两个真实工具流程；分别记录每类成功、编译错误、取消、缺依赖、输入证明状态，不合并成一个总绿灯。

**正常例:** 固定CMake和ESP-IDF版本各从生成输入得到真实ELF/manifest，消费阶段保护证据可重放核对；ESP-IDF离线消费已验证LFS二进制资源，输入认证和产物内实际资源摘要同时成立。

**故障例:** 动态生成和消费交织、根外未纳入输入时InputUnproven，不进入自动烧录/优化；缺IDF环境DependencyUnavailable，不切宿主gcc代过。

**验证/证据:** V1加真实编译日志；保存版本、生成DAG、实际读入manifest、保护反例、ELF/map及ESP偏移。cmake/idf原套件加入实际编译错误→准确快照行列跳转，以及两cwd同relative path/并行输出交错、生成头与SDK同名文件、编译后当前源码变更的正反例；保存生产者/原日志范围/sourceMappingRef，无法识别生产者不猜定位/修复。idf/input-proof测试加入LFS属性/pointer/OID/payload/实际ELF资源映射、未物化拒绝和零自动fetch/smudge记录；未跑真实工具不能标AP04.01或LFS真实消费正例通过。诊断定位纳入原AP04.01/.06，未物化及生成消费身份沿AP04.07，不新增套件或AP。

**AP:** AP04.01、AP04.02、AP04.04、AP04.05、AP04.06、AP04.07。

**停止/可继续:** 工具未安装或输入保护方案无证据时相关真实项受阻；可继续E05/E06解析、E07语言协议和E08引擎夹具，不宣称六类都认证。

## E05：PlatformIO与STM32CubeIDE原生适配

**dependsOn:** F13、E03。

**必读:** 专项§3.1–3.3；参考PlatformIO processor边界；总规§6.1；UI§8。

**拟改文件:** `packages/embedded-tools/src/build/adapters/{platformio,stm32cubeide}.ts`；`tests/platform/build/{platformio,cubeide}.test.ts`；`tests/platform/fixtures/build/{platformio,cubeide}/`。

**输入→输出:** PlatformIO env/platform/framework锁版本与CubeIDE工程格式/configuration映射到EnvironmentProfile/BuildPlan；compileDatabase能力分别native/verified-extraction/unavailable，不能共用假定值。

- [ ] 1. 为两个adapter各建原生工程夹具和能力记录；包含多configuration/env及不同芯片，核对识别来源。
- [ ] 2. 固定实际安装版本及官方CLI入口，记录参数协议/返回码；未有真实工具时仅实现可验证的解析部分。
- [ ] 3. PlatformIO选定明确env；依赖缺失生成DependencyPlan，阻止上游processor隐式安装或upload目标。
- [ ] 4. CubeIDE按已验证headless入口/工作区运行，不把工程转成CMake才称支持；CubeMX重生成另作修改预览。
- [ ] 5. 分别适配构建日志、配置/清理范围和ELF/map，复用E03的Job/目录lease，不自建进程管理。
- [ ] 6. 按实际能力提取编译参数/数据库；无法等价提取的宏、头文件、选项明确降级，不生成看似完整空数据库。
- [ ] 7. 各跑成功、语法错误、取消、缺工具和非法clean根；保留独立adapter证据，接UI环境选择与失败修复入口。

**正常例:** PlatformIO env_A/env_B产物分目录；CubeIDE Debug/Release用原生配置构建，配置名和ELF身份一致。

**故障例:** 未缓存platform包时DependencyUnavailable且零下载；未支持工程格式CapabilityUnsupported；clean根逃逸拒绝，用户源码保持不变。

**验证/证据:** V1对应两个测试文件；实际命令保留脱敏argv/环境/版本/产物；平台env与CubeIDE configuration必须分别出报告。

**AP:** AP01.01、AP01.02、AP04.04、AP04.05、AP04.06。

**停止/可继续:** 缺某工具只阻止其真实构建；另一adapter和E07可独立继续，不能借E04成功关闭本包缺项。

## E06：Keil MDK与IAR EWARM适配和许可诊断

**dependsOn:** F13、E03。

**必读:** 专项§3.1–3.2、§3.4–3.5；参考编译限制；公共§4；UI§8。

**拟改文件:** `packages/embedded-tools/src/build/adapters/{keil-mdk,iar-ewarm}.ts`；`tests/platform/build/{keil,iar}.test.ts`；`tests/platform/fixtures/build/{keil,iar}/`。

**输入→输出:** MDK/.uvprojx target/Arm编译器版本/device pack；EWARM/.ewp configuration/工具版本/许可；映射同EnvironmentProfile，license.status与capabilities分开。

- [ ] 1. 为每类固定最小原生工程与配置解析样例；记录实际编译器版本而非仅IDE品牌，AC5/AC6不能合并身份。
- [ ] 2. 核对用户已有安装/许可和对应官方命令文档，保存版本与参数来源；没有许可不下载破解包、不复制未授权工具。
- [ ] 3. 实现只读环境/许可探测并保留原始脱敏诊断；检测到可执行文件只标detected，不直接validated。
- [ ] 4. 原生构建、清理、输出与错误位置映射至E03；IAR linker配置不重写为GNU script，MDK packs不自动取最新版。
- [ ] 5. 分别处理厂商intrinsics、宏、include和诊断局限；LSP数据库转换按验证范围启用，unsupported选项可查看。
- [ ] 6. 实测成功、编译错误、取消、许可缺失/占用；验Job排空，失败后不捡上次ELF，不切gcc继续冒充原profile。
- [ ] 7. UI显示MDK/IAR各自安装、许可、编译/LSP/调试状态，导出逐adapter支持矩阵及V1报告。

**正常例:** 用户授权且已安装的固定MDK/EWARM各构建原生工程，产物与target/configuration一致。

**故障例:** LicenseUnavailable不标编译通过；AC5工程被AC6解释前TargetMismatch/CapabilityUnsupported；未知工程字段留诊断而非静默删掉。

**验证/证据:** V1解析/错误夹具与真实编译分列；每类保存许可前提、版本、原始工程hash、argv、退出码、产物和取消记录。

**AP:** AP01.02、AP04.02、AP04.04、AP04.06。

**停止/可继续:** 商业环境缺失记受阻，继续解析/Schema/错误UI及其他包。不得以“暂未安装”从最终六类范围删去本包。

## E07：语言服务、目标切换与有界修复循环

**dependsOn:** F13、E02、E03。

**依赖说明:** C/C++ 实构建验证另需 E04 或对应 E05/E06 adapter。真实模型驱动修复须有 S04 直连与目标模型实证。

**必读:** 专项§3.4；工程§3.2–3.3；总规§6.1；公共§11.1；UI§4、§8；完整计划P3。

**拟改文件:** `packages/code-intelligence/src/{documents,lsp,contexts}.ts`、`adapters/{clangd,rust,micropython}.ts`；`packages/workspace-service/src/tasks/repair.ts`；`tests/platform/code-intelligence/`、`tests/platform/tasks/repair.test.ts`。

**输入→输出:** DocumentSnapshot与EnvironmentProfile revision映射LSP文档版本/URI/编译上下文；补全/诊断附source/context revision；重命名/格式化输出ChangeSet；修复Task绑定构建错误、轮次/预算/检查点。

- [ ] 1. 编写双target宏差异、迟到诊断、dirty buffer与中文路径测试；旧context结果不覆盖新target。
- [ ] 2. 启动受管语言服务，绑定真实compile_commands/宏/includes/标准；缺数据库显示环境不完整，不以无诊断代表可编译。
- [ ] 3. 接补全、定义/引用、符号、诊断、重命名预览及Agent只读查询，UI/Agent使用同位置/版本、文件变化标引用过期；所有写入走E02，LSP不能直接覆盖磁盘。
- [ ] 4. Rust读取toolchain/target/features/lock，build.rs/proc macro按执行代码授权；rust-analyzer可用不证明板级烧录可用。
- [ ] 5. MicroPython绑定固件API/stub及mpy ABI；区分语法检查、源码部署、mpy-cross、REPL，缺设备不输出“运行成功”。
- [ ] 6. 修复流程固定错误→建议→Diff→批准→构建回执，最多3轮或无进展/预算停止；新人工编辑使旧patch失效。
- [ ] 7. 用V1/V2跑诊断跳转和一次真实C/C++修复；Rust/MicroPython各记录支持/降级/不可用方法及实例限制。

**正常例:** target_A与target_B补全和诊断跟随实际编译上下文；C编译错误由批准后的ChangeSet修复，重建产物关联新源码。

**故障例:** IAR扩展无法被clangd理解显示分歧；mpy版本不兼容拒绝部署；三轮同错停止，不修改测试阈值凑通过。

**验证/证据:** V1协议/故障，V2真实编辑/跳转；留原始诊断、上下文摘要、三轮Task谱系与每种语言的实际版本，不仅截图无红线。

**AP:** AP03.01、AP03.02、AP03.04、AP04.03、AP04.06、AP14.01、AP14.02、AP14.03、AP16.01、AP16.03。

**停止/可继续:** 无语言服务器仅对应语言受阻，继续文档版本与fixture协议；自动修复无模型时用受控响应夹具，真实Agent闭环保留未验收。

## E08：无板仿真启动、独立包与可靠停止

**dependsOn:** F13、E03。

**依赖说明:** 真实固件构建另需E04或经核验的本地Artifact。

**必读:** 专项§4.1–4.4（含§4.1.1的BetterSPICE能力/对照验证边界）；公共§6、§10.1；数据§3.2；参考仿真补充；UI§11。该参考不新增引擎依赖或原始固件支持声明。

**拟改文件:** `packages/contracts/src/simulation.ts`；`packages/embedded-tools/src/simulation/{profiles,service,evidence}.ts`、`adapters/{renode,espressif-qemu}.ts`；`src/AgentLauncher.Host/Simulation/`；`tests/platform/simulation/start-stop.test.ts`。

**输入→输出:** SimulationProfile固定引擎/model/固件/seed/clock/initialState；start内部持久created并产生sessionId/claim；stop使用SimulationStopTarget{sessionId,startOperationId,processClaimId}，不依赖最新revision。

- [ ] 1. 按参考锁候选引擎/模型及Windows依赖；模型清单分verified/partial/unsupported/unverified，不用任意STM32冒充已验证板型。
- [ ] 2. 先写ESP QEMU不支持I²C、错误ABI/flash布局、缺引擎和端口冲突测试；拒绝时物理DeviceLease/探针调用计数为0。
- [ ] 3. 创建本地固定ELF/映像输入及每run flash/eFuse副本；不执行样例里的网络ELF下载，不混用真实烧录原文件。
- [ ] 4. 经Host派发并等待真实ready，受管loopback端点与串口输出；进程创建仍starting，不提前running。
- [ ] 5. 实现stop独立控制通道、created取消及未知reset下确切claim停止；旧claim停止不得映射到恢复后的新claim。
- [ ] 6. 输出simulation evidence含模型/初始状态/seed/虚拟与墙钟时间/限制；两次运行比较断言和可复现等级。
- [ ] 7. 用V1/V2/V4验证源码树外Windows包、UI关闭后台继续、重连、超时/取消排空和缺运行时诊断。

**正常例:** 一个固定STM32模型与一个官方支持Espressif目标运行本地产物，串口来自实际引擎，两个run状态文件独立。

**故障例:** I²C要求在不支持QEMU上CapabilityUnsupported；ready超时只停本次claim；旧UI发送stop仍能停原进程，恢复新claim不受影响。

**验证/证据:** V1失败/身份测试，V2实际启动停止，V4独立包；保存引擎trace、端口归属、Job排空和simulation来源，未运行引擎的fixture不算仿真通过。

**AP:** AP26.01、AP26.02、AP26.05、AP22.01、AP22.02、AP12.07。

**停止/可继续:** 引擎许可/依赖或目标模型未核实时阻止真实启动，继续服务fixture及UI能力状态；无需物理板卡，不以等板阻塞本包。

## E09：虚拟调试、复位代际和一致快照

**dependsOn:** F13、E08。

**共用Debug初始子步骤:** E09与E12中先开始的一方按F04 Schema建立`debug/{service,protocol}.ts`及`tests/platform/debug/service-contract.test.ts`：会话状态、targetKind判别、adapter注册、命令/事件关联与有界查询。它只依赖F13公共能力，不依赖仿真快照或实机接入。先在HANDOFF指定这三个共享文件的单一owner；另一方通过接口夹具并行实现各自adapter，必须收到接口版本、测试结果和文件所有权交接后才修改共享文件，不允许双方同时改写或各建DebugService。

**必读:** 专项§4.2–4.4；公共§6、§10.2；UI§9、§11。

**拟改文件:** `packages/embedded-tools/src/simulation/{control,stimuli,snapshots}.ts`、`debug/{service,protocol,simulation-adapter}.ts`；`apps/desktop/src/features/simulation/`；`tests/platform/simulation/control-snapshot.test.ts`、`tests/platform/debug/service-contract.test.ts`。共享Debug文件仅由上述单一owner修改。

**输入→输出:** SimulationControlTarget校验revision/generation；ResetSpec冻结内存/持久状态/clock/seed/待刺激策略；Snapshot包含barrierReceipt/admissionWatermark/时钟状态/applied水位/pending摘要/coverage；DebugSession.targetKind=simulation。

- [ ] 1. 先完成或接收共用Debug初始子步骤，运行service-contract测试并登记E09套件，再写pause/resume/reset合法状态表；CPU halted不等于全模型paused，后端无完整暂停能力不能发布paused。
- [ ] 2. 串行提交业务控制并在引擎执行点核对generation；reset成功加代际，旧inject/GDB写拒绝，未知reset保留interrupted但可停止。
- [ ] 3. 实现刺激accepted/scheduled/dispatched/applied；future事件留服务队列，普通pause/resume不使已接受刺激因revision变化失效。
- [ ] 4. 冻结admissionWatermark并排空已即时派发动作；scheduled刺激收入快照，不等待未来虚拟时刻，新注入ResourceBusy。
- [ ] 5. 原子发布完整manifest；取消先于发布则释放屏障且保持paused，stop可打断；未知截面SnapshotInconsistent，不能补空快照。
- [ ] 6. restore新session/generation，完整核对后paused；新resume才推进待刺激，保留原谱系而不复用旧执行权。
- [ ] 7. 复用DebugService的断点/step/变量和虚拟串口/波形；全部显示simulation，禁止真实端点调用。
- [ ] 8. V1/V2演练t=1暂停、t=2未来刺激→snapshot→取消/恢复，以及版本错配/损坏/旧停止迟到。

**正常例:** t=1快照含pending刺激，恢复paused后resume到t=2仅应用一次；证据含屏障、水位和队列摘要。

**故障例:** 无队列一致快照能力CapabilityUnsupported；复位后旧请求VirtualGenerationMismatch；CPU停而timer继续不能宣称全模型已停。

**验证/证据:** 实际引擎支持项与fixture拒绝项分列；保存刺激序列、snapshot manifest、旧/新claim、Debug操作及无物理设备调用证据。

**AP:** AP26.03、AP26.04、AP26.05、AP26.06、AP12.06、AP12.07。

**停止/可继续:** 引擎不支持snapshot时明确禁用，仅继续其真实支持的replay/调试；不能为了全绿将部分内存导出标精确恢复。

## E10：DUT拓扑、串口/网口资源流与Wi-Fi

**dependsOn:** F13、E01、E03。

**必读:** 公共§6、§11.2–11.3；[资源访问专项](../specs/2026-12-05-agent-resource-access.md)全部；数据§4；总规§6.2；UI§2、§9–10/19。

**拟改文件:** `packages/embedded-tools/src/devices/{discovery,bindings,leases}.ts`、`serial/{service,streams}.ts`；`src/AgentLauncher.Host/Devices/`；`apps/desktop/src/features/{devices,serial}/`；`tests/platform/hardware/leases-serial.test.ts`。

网口/Wi-Fi/Agent资源流增量文件按资源专项§7逐项创建，`contracts/device-resources.ts`、Host/服务/registry共享文件单owner。三个子轮次A串口与通用流、B有线TCP/UDP、C主机Wi-Fi按顺序各自形成可运行结果；B的TCP/UDP adapter可在冻结共同流契约后subagent并行。目标板网络配置交E20联调，不新增E10→E20硬前置。

**输入→输出:** DeviceLease必须含dutId/fixtureId/hostEpoch/deviceGeneration/dutGeneration/fencingToken；串口配置固定端点身份、baud/data/parity/stop/控制线；记录方向、单调/UTC时间、原始字节和解码状态。

- [ ] 1. 用两个DUT、同DUT的probe/serial/power端点写拓扑夹具；不凭VID/PID推定同板，UI要求明确绑定。
- [ ] 2. 接HostAuthority唯一lease-set与跨数据根冲突，按固定资源顺序/原子取得，取消等待释放未用资源。
- [ ] 3. USB重插、Host重启、reset各更新正确代际；执行点检查fencing，旧adapter迟到命令拒绝。
- [ ] 4. 实现真实串口打开/关闭、UTF-8分片/HEX收发、配置/控制线；发送和DTR/RTS经具体授权，不把文本日志当命令。
- [ ] 5. 读流分块保存原始字节与容量上限；UI筛选不改变证据，搜索/滚动保持锚点，截断明确可见。
- [ ] 6. 定义串口让位/恢复回执，只有端点身份与权限仍匹配才能恢复；重连不重发旧输入。
- [ ] 7. V1运行插拔/争用/睡眠夹具，已授权设备上实测串口；V2记录打开、发送、错误和导出全过程。
- [ ] 8. 接具名DeviceService与`device.resource`命令，Agent/UI/CLI只经同一broker；实现有界cursor读取/订阅、背压/gap/导出与触发预算。用慢模型/高速流/两个订阅者、跨根争端口、恶意日志和撤权后云外发零字节验证；不把持续流逐包变收费模型请求。
- [ ] 9. 实现TCP connect/listen、UDP单播/显式组播及接口/peer范围；listener与connected socket分型，accept预留独立op/ref/owner/claim并绑定实际端点，status/原事件流可恢复子连接。测试双peer、同peer重连、单子关闭、listener发送拒绝、close与迟到accept的stop fence/childDrainPolicy；分片/乱序/半写、OS写与对端ack不同、同IP换板、DNS/路由变化、断管/睡眠重连不重发。保存真实有线网卡实例，loopback只证明本地协议部分。
- [ ] 10. 实现Windows WLAN状态/有界主动扫描/连接/断开与`host.network`冻结预览，凭据只用SecretStore/OS引用。按资源§6分别记录submission/postcondition/causality/nativeActivity/settlement：普通observed-postcondition在冻结观察终态及本地收尾后可完成，不把无request ID通知强绑attempt；漏通知/取消/冲突无收尾证据则原claim recovery fence，causally-confirmed缺能力执行前拒绝。测试切网造成模型/SSH/设备流中断、网络操作本地取消、用户手工换网后不覆盖、无权限扫描零调用及凭据不进上下文/日志；不得以关闭WLAN handle证明native已取消，真实Wi-Fi承载收发与主机配置分别留证。
- [ ] 11. AP06.01/.02/.03按资源专项§7登记serial/tcp/udp/wifi、stream/agent-trigger/egress、identity/recovery/wlan全部子场景；UI资源授权面板/帮助/文本HEX/停止可操作，未实现适配器不注册空handler。E20接板端Wi-Fi配置/boot身份，缺板不伪报该联调通过。
- [ ] 11a. E10-A将connection/capture/subscription的ID与generation写入实际回执，订阅注销不关闭共享捕获，旧ref迟到不影响新连接；新open计划不要求尚未分配的连接代际。E10-C记录接口claim、before/after配置代际、通知序号、API接受与实际后置的分别证据；WLAN不提供对外部设置的原子控制，无法证明无用户介入就禁自动回退并提供新预览，旧通知不结算新操作。新增反例入原resource-access/wifi-lifecycle测试，不把“不见通知”当未发生变化。
- [ ] 11b. E10-A沿资源专项§5.1交付内置通信监控与虚拟串口对增量：先冻结provider/驱动签名、许可、分发与OS实例身份核验/生命周期能力，再实现同DeviceService的virtual-create/remove与bridge-start/stop计划/回执；create预览只冻结请求名/命名空间/expectedAbsent等前置，不要求未来pair/OS实例或已获claim，原OperationId持久准入分配逻辑身份/claim后重核缺席条件；实际OS引用只写结果，不回填已批准plan。remove才冻结现有精确pair/代际/OS引用及依赖清单；拟文件`serial/{virtual-pairs,bridges}.ts`、Host Devices中的平台adapter及原`leases-serial`/`resource-access`测试。不把进程内模拟标成OS COM，不假称普通COM可旁听他人占用。外部应用实际打开端口对并双向通信，验证源/目的逐方向raw和桥背压；覆盖首次创建预览零副作用、预览后名称抢占、OS创建成功但回执丢失时按原op恢复且创建次数仍1、证据不足保留unknown/claim、结果不改变plan摘要，以及缺驱动/权限、部分创建删除、外部占用、崩溃恢复、旧代际误删、转发半写/取消及零自动重放。真实板卡桥接另留实机证据，缺驱动提供者只阻OS虚拟端口分支，不阻原串口采集；常规创建不安装驱动或提权，缺handler不注册空命令。

**正常例:** 两块不同DUT并行采集；同一板串口让位给已批准烧录流程后按实际回执恢复，UTF-8跨块不损坏。

**故障例:** 旧fencing请求拒绝且零发送；被占用ResourceBusy；拔线DeviceDisconnected，停止未知不得释放占用；睡眠数据留间隙。

**验证/证据:** 保存拓扑确认、lease-set/代际、发送字节、控制线配置、原始串口文件、跨根冲突和UI证据；缺串口设备fixture不计实机通过。

**AP:** AP05.02、AP05.05、AP05.06、AP06.01、AP06.02、AP06.03、AP13.04。

**停止/可继续:** 拓扑/接线不明确禁止主动控制该DUT，可继续发现/只读日志与独立测试根；缺设备不阻止E08/E09。

## E11：STM32与ESP32烧录、校验和恢复

**dependsOn:** F13、E03、E10。

**依赖说明:** 真实双链路产物需E04或相应已验证adapter。

**必读:** 总规§6.1–6.2；公共§4、§10.1、§11.2；专项§3.3；完整计划P4-A；UI§2。

**拟改文件:** `packages/contracts/src/flash.ts`；`packages/embedded-tools/src/flash/{plans,service,verification}.ts`、`adapters/{stm32,esp32}.ts`、`artifacts/firmware-release.ts`；`src/AgentLauncher.Host/Devices/Flash/`；`tests/platform/hardware/flash.test.ts`、`tests/platform/build/firmware-release.test.ts`。

**输入→输出:** FlashPlan冻结target/设备身份/lease要求、工具版本、Artifact引用、每段offset/size/hash、擦写/复位和校验步骤；输出真实烧录/校验回执与固件身份，业务自测由E14判断。固件发行manifest复用ArtifactManifest，绑定source snapshot/配置/环境/工具摘要、各映像/符号、冻结规则及验收证据、原Flash OperationId与DUT身份，不建立另一套“已烧录版本”真相。

- [ ] 1. 先写错目标、重叠段、越界flash、变化artifact、旧批准拒绝测试；不得调用真实工具才能发现基础错误。
- [ ] 2. ESP读取工程生成的bootloader/partition/app元数据；STM32依据已核对ELF/地址与芯片，禁止猜默认起始地址。
- [ ] 3. 按实际用户板卡/探针/工具版本锁支持组合与官方argv；只创建对应已核实的adapter配置，不假定所有探针可互换。
- [ ] 4. 预览列每段、擦写范围、复位影响和设备；批准后串口让位→lease→再次核对→派发，所有子操作关联父OperationId。
- [ ] 5. 执行烧录与实际校验，记录每段结果；校验成功后核对运行固件身份，不把进程exit0或工具文字替代结果。按[研究G02/C01](../../research/github-pain-points-20261208.md)在原flash套件覆盖probe身份不匹配、OpenOCD启动失败/非零退出后收到普通“finished”文本、串口占用与权限/断连等不同原因；分列发现、server、下载和校验结果，前置失败禁止下载且不能被迟到提示改成成功，不自动选另一COM或结束外部占用进程。
- [ ] 6. 注入派发后回执前崩溃、拔线、取消；未知效果保留占用，不自动重烧，恢复先核对原操作。
- [ ] 7. 两类真实目标各执行成功与失败实例，再按实际结果恢复监视；UI/CLI展示构建/烧录校验/业务验证分开状态。
- [ ] 8. 实现固件发行预览/导出和版本追溯查询：封存上述manifest及必要依赖，导出重读校验每个hash；按已知设备/烧录操作可查“当时烧了哪些映像、来自哪份源码配置、哪些规则实测通过”。E14验收证据到位后生成新发行版本，不原位篡改已导出manifest；未验证产物可以导出但明确未验证，不能标验收发行。该包先验manifest/查询，AP20.03完整闭环另依E14结果。

**正常例:** 当前已认证ESP完整映像或STM32产物在明确设备上烧录并校验，设备/固件hash与回执对应；重新打开导出包仍能由发行ID查原源码/配置/工具及E14验收，关联原Flash回执而非只找到bin。

**故障例:** 换板导致PreviewStale/DeviceDisconnected；偏移冲突InvalidInput；未知结果interrupted而非重试，未授权烧录PermissionDenied且零写板。导出映像被替换或缺依赖时ArtifactInvalid并拒绝完整发行；旧发行对应固件不是当前板上镜像时仅展示历史，不据最后一次记录宣称当前正在运行该版本。

**验证/证据:** V1拒绝/崩溃/发行依赖测试；实际包导出→重新导入只读核对→按Flash操作追问版本，保存manifest/验收/映像摘要关系；真实板卡记录芯片/探针/版本、flash前后manifest、校验日志和串口让位/恢复，不在用户生产板上试破坏场景。

**AP:** AP05.01、AP05.02、AP05.03、AP05.04、AP06.03、AP20.03、AP22.03。

**停止/可继续:** 无明确板卡/可用探针或原操作未知时相应真实烧录受阻；继续计划校验、发行manifest/历史查询、协议fixture及E09虚拟调试，不以模拟器代实板。E14未完成不阻止本包实现，但AP20.03的真实验收溯源分支保持受阻。

## E12：真实Debug、寄存器副作用与固件分析

- [ ] 0a. 静态工具接线按公共契约§6.2/总spec§6.1.2执行：F04先交精确schema，E03交来源/读取接口；本包只维护analysis算法及拟新增`analysis/service.ts`、`tests/platform/embedded-tools/inspect-service.test.ts`，其余bridge/registry/UI交各owner。注册embedded-tools必需场景`firmware-inspect-artifact-provenance`与`firmware-inspect-limits-cancel-recovery`（AP18.03），覆盖报告来源、错成员/跨worktree/替换/撤权、显式格式、配额/超时/取消竞争、重连查询不重算及零设备动作。当前同步解析器通过不算取消能力完成；静态分支不等E10/E11实板，完整Debug仍保留下述整包前置。

### 2026-12-08：首批内置固件检查的软件准备

用户明确嵌入式为核心并要求实际内置工具。先在原`packages/embedded-tools/src/analysis/`准备纯字节ELF/Intel HEX检查器和统一入口，供后续原Artifact/ToolBroker adapter消费；这是不连接服务/设备的算法准备，不因该模块可运行跳过下述F13/E03真实Artifact/来源前置，不关闭E11/E12或把它提前注册为模型能力。

本批范围：主Agent负责`packages/embedded-tools/package.json`、`tsconfig.json`、`src/analysis/{types,inspect}.ts`、`src/index.ts`、根锁文件与本节/总spec工具矩阵及集成测试；ELF worker仅负责`analysis/elf.ts`与`tests/platform/embedded-tools/elf.test.ts`，HEX worker仅负责`analysis/intel-hex.ts`与`tests/platform/embedded-tools/intel-hex.test.ts`。不改并发CLI/scripts、既有strict协议/Host/生产配置，不引第三方依赖。

1. 先写失败测试，再实现最小解析。输入是调用方明确提供且有界的Uint8Array；算法不读路径、不启动进程、不联网、不接板卡。统一结果保留文件格式/长度、真实头字段、地址/段与限制；未知目标不能推成板卡支持。
2. ELF32/ELF64及大小端按gABI显式判别，检查头/表尺寸、偏移与文件边界、文件段/内存长度、溢出/扩展表计数等不支持分支，返回可定位的格式错误。分离文件字节、内存范围、BSS；不把LOAD统计冒充芯片Flash/RAM利用率。
3. Intel HEX逐记录核长度、类型/地址/校验、扩展地址、entry、EOF和重叠/溢出；地址空洞不填充大buffer，输出有界真实数据段；不猜默认烧录偏移、器件或校验通过即安全可烧。
4. 统一入口按魔数/显式格式调用，不执行文件；实际子模块测试+根typecheck+原contracts/operations相关回归按影响执行。测试用显式synthetic内存夹具，不算厂商工具/板卡验证。
5. 后续E03/E11/E12原owner把已验证Artifact/manifest/hash/目标与此结果绑定，再经原ToolBroker的版本化`firmware.inspect`工具入口、权限/大小/取消/OperationReceipt发布；缺来源/handler不向模型暴露。其他核心工具仍按总spec§6.1及其原E/S包交付，不以本批代替完整工具链。

**dependsOn:** F13、E10、E11。

共享Debug协议沿用F04领域Schema；E09所列共用Debug初始子步骤可由本包先建立，只依赖F13并由单一owner修改/交接。E12仅扩展hardware adapter与实机能力，和虚拟分支使用同一服务接口；实机交付不依赖仿真快照能力或E09整体通过。

E12步骤6中的ELF/map静态解析可独立交付给E15：最小前置F13与E03的已验证Artifact/来源接口，owner仅修改`analysis/{elf,map}.ts`及`tests/platform/debug/analysis.test.ts`，冻结现有输入/结果Schema，使用已知段布局和损坏/截断/错架构文件验证。它不启动GDB、不读取RTT/SWO/FreeRTOS设备状态、不连接探针，也不关闭E12实机验收；步骤6其余动态能力仍按整包前置。E15只消费已通过的这部分证据，不因共用E12编号等待E10/E11硬件。

**首条工程闭环静态分支：** 沿上述静态分支前置与软件准备步骤5，由E12 owner将现有ELF/Intel HEX解析结果绑定E03本次Artifact/manifest/hash，并经F09原ToolBroker发布firmware.inspect；F13及来源/授权接口未就绪时只做算法与契约验证。UI/CLI/Agent沿原服务读取同一结果，覆盖损坏/替换产物、缺handler、取消和旧结果晚到；这条软件分支不连接探针、不申请设备lease，不等待E10/E11实板。结果交E11作后续计划输入，不能反过来要求先烧录才能检查，也不把结构合法当兼容或Flash/RAM利用率。测试沿原embedded-tools、debug/analysis及工具接入套件登记，AP18.01/.03仅登记实际覆盖子场景。

**必读:** 总规§6.1.1、§6.3；公共§6、§13.1；专项§5.1；参考Cortex-Debug边界及嵌入式Agent补充中的embedded-debugger-mcp；UI§9。兼容试验先验证受控只读查询/停止，保留缺值/错误，禁止沿用读取失败PC/SP填0或配置级写权限替代逐操作授权。

**拟改文件:** `packages/embedded-tools/src/debug/{service,protocol,mi,dap,registers}.ts`、`analysis/{elf,map,faults}.ts`；`src/AgentLauncher.Host/Devices/Debug/`；`tests/platform/debug/{service-contract,control,register-effects,analysis}.test.ts`。共享service/protocol及其契约测试执行上述单一owner交接规则。

**输入→输出:** DebugSession.hardware绑定ELF/固件/DUT/探针/lease/generation，simulation分支仍独立；寄存器元数据含readSideEffect及芯片/修订/SVD/勘误来源；查询结果附符号/目标版本。

- [ ] 1. 先完成或接收共用Debug初始子步骤并登记E12契约测试；固定实际GDB/MI或DAP协议与厂商依赖边界，写Connecting/Running/Halted/Stopping/Disconnected/Faulted及返回事件测试。
- [ ] 2. 接attach/launch、断点、pause/continue/step；以目标回执更新状态，发出GDB命令不等于板已停。按[研究G03](../../research/github-pain-points-20261208.md)冻结实际核心、ELF/符号、工具/server版本和启动/复位命令顺序；保留可比较的脱敏清单及运行失败，不从“工具版本相同”推断配置相同或根因已确定。
- [ ] 3. 实现栈/变量/寄存器/内存/反汇编的范围/字节/时限校验；错ELF为SymbolMismatch，禁止可信符号化。按[研究G04](../../research/github-pain-points-20261208.md)在原control/服务契约夹具覆盖断点后切核心/帧/选择再收到旧反汇编响应、分页交错及旧水位刷新；旧响应不能覆盖当前视图，不能将视图错误直接解释为目标执行错误，真实调试另保留证据。
- [ ] 4. none区可按声明读；read-clear/fifo-pop/unknown外设禁止面板打开自动轮询，单次读取按副作用授权，留读取证据。
- [ ] 5. 寄存器/内存写、复位、可能执行目标代码的表达式独立批准；撤权和代际变化在实际命令提交处拒绝。
- [ ] 6. 按目标能力开放RTT/SWO/FreeRTOS与HardFault解析；解析ELF/map显示Flash/RAM，缺值不填0、未知SVD不猜安全。
- [ ] 7. 真实两类支持目标测试争用/拔线/GDB退出/取消，V1/V2对照虚拟与实机标签和操作链。

**正常例:** 正确ELF下实机断点/step与栈一致；已知map夹具各段合计准确；支持RTT的目标输出可回看。

**故障例:** 打开FIFO寄存器面板不能读空FIFO；SymbolMismatch不自动重新烧录；断连保持真实错误，lease未知不释放。

**验证/证据:** V1使用协议录制样本标fixture；真实Debug留MI/DAP脱敏trace、目标状态、读副作用计数和截图；不能用样例栈充实机结果。

**AP:** AP07.01、AP07.02、AP07.03、AP07.04、AP07.05、AP18.01、AP18.02、AP18.03。

**停止/可继续:** 无SVD/勘误依据禁自动敏感读取，无SWO/RTOS能力显示未支持；继续ELF/map静态分析和受支持调试方法。

## E13：仪器采集、总线解码与不确定度判定

**dependsOn:** F13、E10。

**依赖说明:** 固件关联实测另需E11。

**必读:** 总规§6.4；公共§6、§13.2；数据§3；UI§10、§14–15；参考测量候选限制。

**拟改文件:** `packages/contracts/src/measurement.ts`；`packages/measurement-tools/src/{sessions,capture,decode,rules}/`、`adapters/`；`apps/desktop/src/features/measurement/`；`tests/platform/measurement/{decode,capture,uncertainty}.test.ts`。

**输入→输出:** CaptureConfig含通道/采样/量程/阈值/触发/最大时长字节/协议参数/clock；CaptureArtifact保存原始数据hash、有效/丢样、校准、误差、同步与固件身份；规则输出通过/失败/证据不足。

- [ ] 1. 固定已知频率/PWM/I²C/SPI/UART录制或合成夹具及期望区间，明确evidenceKind；错误参数不得猜默认成功。
- [ ] 2. 实现分块原始采集与容量预留、取消和截断；仪器adapter只在用户型号/版本/驱动核对后接实际协议。
- [ ] 3. 解码I²C地址模式/SCL/SDA、SPI CPOL/CPHA/bit order/CS、UART baud/parity/stop；缺参数返回可解释诊断。
- [ ] 4. 测量结果带value/unit/resolution/uncertainty/coverage，跨仪器需同步误差；量化不能制造额外有效位。
- [ ] 5. 冻结接收区间与guard-band；区间全内通过、全外失败、跨界/缺依据证据不足，保留原数据和人工判断来源。
- [ ] 6. 主动总线/电源/刺激独立授权，限制电压/电流/时长与停止/失联行为；不知道失联是否停止就显示未知，不能伪称fail-safe。
- [ ] 7. UI实现波形LOD、游标、解码/规则/导出，显示原始分辨率与丢失；V2测大采样下选择/取消仍可用。
- [ ] 8. 在明确仪器与接线下实测时钟和I²C，再逐项补SPI/UART；V1与实际仪器证据分开归档。

**正常例:** 已知时钟波形在误差范围内通过，I²C实际采集解码到可核对地址/数据且绑定本次固件。

**故障例:** CaptureOverflow/未触发/拔线不能通过；误差跨阈值证据不足；输出停止未知保留资源，缺授权主动发送零调用。

**验证/证据:** 保存通道接线确认、原始数据、仪器版本/校准、规则/单位/误差计算、停止回执及UI指针操作，不能只导出图片。

**AP:** AP24.01、AP24.02、AP24.03、AP24.04、AP24.05、AP12.07、AP12.09、AP22.03。

**停止/可继续:** 仪器/电气条件未指定阻止主动操作和真实验收；继续录制解码/不确定度/波形性能，不替用户推断安全量程。

## E14：板上规则、自测与失败复验

**dependsOn:** F13、E10、E11。

**依赖说明:** 测量规则分支需E13。

**必读:** 总规§6.2；完整计划P4-B；公共§6、§13.2；UI§4；验收AP17；参考flashprobe-mcp的有界ByteSource/decoder采集链。采纳时限/字节上限/结束原因与原始证据分离，拒绝自动选最近ELF/唯一端口；monitor可能reset和send写设备必须按实际副作用授权。

**拟改文件:** `packages/embedded-tools/src/verification/{rules,runs,evidence}.ts`；`apps/desktop/src/features/verification/`；`apps/cli/src/commands/verification.ts`；`tests/platform/hil/rules.test.ts`。

**输入→输出:** 规则固定版本/hash、build-id/固件Artifact、DUT代际、启动时间窗口、所需日志/命令/测量项和超时；每run输出逐项结果/原始证据引用，历史失败不可覆盖。

- [ ] 1. 写本次启动PASS与旧PASS混入、错误build-id、缺自测项、断线/超时的测试，先证明旧日志不能满足当前规则。
- [ ] 2. 规则引擎按设备/固件/时间窗口过滤，未知身份返回受阻/证据不足，不从一行PASS推导整套成功。
- [ ] 3. 确定当前测试所需输入/命令；所有主动动作复用已有批准和lease，规则文本不能直接执行shell/电源控制。
- [ ] 4. 关联串口与CaptureArtifact证据；规则命中可以跳回原始范围，人工测量记录人/时间/版本并与自动判断分开。
- [ ] 5. 实现取消/重试的新run身份和历史对照，原失败保留；断连恢复不沿用旧采样窗口或重发未知动作。
- [ ] 6. UI/CLI执行同规则，显示待执行/运行/失败/受阻/通过及原因；界面不把flash校验成功等同业务通过。
- [ ] 7. 两类实际板各跑一次可重复自测与失败例；V1/V2保存正常和旧PASS拒绝证据，缺板只完成夹具分支。

**正常例:** 本次ESP或STM32固件启动报告匹配build-id，所有必需规则及有效测量均满足后逐项通过。

**故障例:** 旧串口缓冲PASS、另一DUT报告、缺一个必需项、误差跨界均不能通过；超时只停止本轮，不重启或重烧板卡补证据。

**验证/证据:** V1规则/旧数据测试；实际串口和仪器run引用、固件身份、规则版本、复验对照及UI定位；人工结果不能覆盖自动失败原记录。

**AP:** AP17.01、AP17.02、AP17.03、AP16.01、AP22.01。

**停止/可继续:** 当前固件/窗口或设备身份未知停止相应验收；继续历史查询与另一已验证目标。需要新自测协议时先按真实工程确定，不猜日志格式。

## E15：冻结优化计划、正确性门禁与无板性能采集

- [ ] 0a. 工具链更新效果复用本包原ExperimentPlan/PerformanceEvidence及AP27，不另造升级评分：以固定工程/输入/方法比较精确旧/新版工具，先核正确性与ABI/功能约束，逐项显示已升级、可构建和实际改善/退化/不可比。缓存条件不一致、缺样或缺板上数据不得宣称固件运行提速；实际设备指标由E16交付。

**dependsOn:** F13、E02、E03、E04、E07。

**依赖说明:** ELF/map分析需E12步骤6静态功能的实现和证据，该子步骤可独立先做，不要求E12实机Debug整体验收。simulation实际采集另需E08及所用E09控制/刺激能力；host-benchmark采集不依赖E08/E09，二者都不依赖E10–E14实机验收。

**必读:** 专项§5.1–5.4；公共§10.1；数据§3.3；UI§12；完整计划P5-D。

**拟改文件:** `packages/contracts/src/performance.ts`；`packages/embedded-tools/src/performance/{plans,metrics,compare,evidence,host-runner,simulation-metrics}.ts`；`tests/platform/performance/{freeze,static-compare,host-collection,simulation-collection}.test.ts`、`fixtures/workloads/`；`apps/desktop/src/features/performance/`。本包持有新增采集adapter，通过E03/E08/E09已交接接口调用，不并发修改其他包所有者持有的服务文件。

**输入→输出:** PerformancePlan按专项§5.2严格判别：build分支固定baseline/candidate源快照与BuildPlan，host-workload分支固定两方已验证产品manifest/runtime闭包、runner/workload，不要求固件BuildPlan或E22 HostTaskPlan；共同冻结ImmutableReference门禁/夹具/刺激/方法。experimentalVariables与fixedFingerprintFields分开；生成ExperimentIterationPlan及对应分支产物/门禁绑定后的MeasurementRunPlan。三类本包采集统一输出ExperimentRun/PerformanceEvidence中的MetricDefinition、实际fingerprint、原始样本Artifact、单位/时钟域/分辨率/有效性/uncertainty及结束原因；evidenceKind保持static-analysis、host-benchmark或simulation，E16实机沿用同一证据模型。

- [ ] 1. 用分支移动、同ID门禁/runner替换、缺引用写freeze拒绝测试；displaySourceRef不能在执行时重新解析。增加无芯片target/catalog但机器/OS/CPU/产品/runtime/负载完整的host-benchmark正例与Host身份漂移反例；simulation/real-hardware缺精确target/catalog必须拒绝。static-analysis绑定实际源/产物和分析器，target特定固件结论仍核硬件身份。
- [ ] 2. freeze经CommandEnvelope/OperationJournal封存依赖闭包和方法参数；摘要不符FrozenDependencyChanged，缺依赖不自动取最新版。
- [ ] 3. 每轮候选独立计划/批准绑定，源码应用走ChangeSet；build分支baseline/candidate构建须有输入证明和实际Artifact，不接受unknown产物进入自动实验。host-workload直接复核F13产品manifest/runtime闭包与runner/workload，不创建伪BuildResult；重新构建产品先取得新的已验证包。
- [ ] 4. 正确性门禁覆盖功能/边界/实时要求，先运行再比较；编译成功不是唯一门禁，候选失败即correctness-failed。
- [ ] 5. 接section/map静态指标与语言能力，对固定fixture和真实产物做大小/布局比较；标static-analysis、记录单位/方法/允许自变量。未知编译器选项/库API先核固定版本资料，不向Rust/MP套gcc flags，不从缩小体积推断功耗下降。
- [ ] 6. 实现Host托管的host-runner：冻结工作负载可执行文件/输入hash、argv、机器/OS/产品/runtime/CPU/后台负载与缓存条件，按计划warmup/repetition执行实际构建或产品工作负载；记录单调时钟来源/分辨率及实际start/end、采样窗口、退出状态和逐次trace。延迟/吞吐从本次有效样本计算，内存等只采集已声明能力；每次run以OperationId和受管进程claim取消/收尾，未知收尾不启动下一次。
- [ ] 7. 实现simulation-metrics adapter，经E08启动固定固件/profile/model/seed，经E09的已支持控制/刺激接口执行冻结输入，读取引擎实际提供的指令计数、虚拟时间或模型事件/吞吐；保存SimulationSession/代际、原始trace、时钟语义和指标窗口。虚拟指标与引擎在Host上的单调耗时分列；后者标host-benchmark，不换算实机时延。指标能力缺失或仅有录制夹具时不得生成真实simulation测量。
- [ ] 8. 登记并运行V0/V1/V2：宿主真实固定工作负载与引擎真实指标各留一组可重复采集，故障注入覆盖runner非零退出/崩溃、超时/取消、trace缺样、单调时钟缺失/分辨率不足、睡眠跨窗和虚拟时钟域改变。UI/CLI按来源分栏展示Diff、门禁、样本及有效性；导出同一PerformanceEvidence并重读核对，跨证据种类/不一致fingerprint不得比较为改进，缺样不填0。

**正常例:** 同基线C/C++产物改变一个已声明优化选项，功能门禁通过后比较section大小；固定Host工作负载保存每次实际单调耗时，固定模型/seed/输入运行引擎得到带trace的虚拟指标。三类报告分别比较同种证据并可导出跳源，下一轮有新计划谱系。

**故障例:** 批准后改runner为全通过返回FrozenDependencyChanged；更小但功能错误为correctness-failed；未知语言组合CapabilityUnsupported，不默启fast-math。真实采集runner失败/超时保留失败或interrupted及原始trace，不能把失败前部分样本当完整run；无单调时钟能力阻止相关采集，分辨率不足/trace缺样/睡眠间隙为insufficient-evidence，模拟器缺指标为CapabilityUnsupported，禁止用宿主墙钟补虚拟时间。

**验证/证据:** V1冻结/依赖/三类采集测试及真实build/门禁回执；host-collection保存机器/runtime/负载/输入hash、时钟与原始样本/trace，simulation-collection保存真实引擎/模型/固件/seed/刺激与指标trace。故障断言检查OperationReceipt、样本有效性和不产生improved，V2/导出核对数值/单位/来源一致；保存每轮失败和完整报告，不只留下赢家。纯录制样本只算fixture，AP27.02三类无板分支可独立完成，实机分支仍由E16验收。

**AP:** AP27.01、AP27.02、AP27.04、AP27.05、AP27.06、AP18.01、AP18.03。

**停止/可继续:** 基线不正确或输入未认证阻止自动优化；可继续只读分析和能力修复。无板可完成static-analysis及host-benchmark；有支持指标的引擎即可完成simulation采集，不等待实机调试。缺引擎只阻止相应仿真分支，缺时钟能力只阻止依赖它的指标；这些证据均不标实机性能验收。

## E16：实机测量DAG、统计比较与有界优化闭环

**dependsOn:** F13、E11、E13、E14、E15。

**依赖说明:** 使用调试计数器或 trace 须有 E12 对应能力。真实模型驱动优化须有 S04 直连与目标模型实证。

**必读:** 专项§5.2.1、§5.3–5.5；公共§6、§11.2–11.3、§13.2；数据§3；UI§12。

**拟改文件:** `packages/embedded-tools/src/performance/{experiments,measurements,optimizer}.ts`；`tests/platform/performance/{measurement-dag,statistics,optimization}.test.ts`；`apps/desktop/src/features/performance/`、`apps/cli/src/commands/performance.ts`。

**输入→输出:** MeasurementRunPlan冻结DAG与stepId/kind/dependsOn/payloadDigest/authorizationBinding/childOperationId；ExperimentRun含固件核验证据、DUT代际、armedReceiptIds、workloadRunId、triggerCorrelationId、子回执和cleanup；结果为improved/regressed/no-measurable-change/not-comparable/insufficient-evidence/correctness-failed/interrupted。

- [ ] 1. 写旧固件、延迟armed、旧capture、缺触发关联、阶段间reset、取消时停止未知的测试；无权威前置回执不能派发下一步。
- [ ] 2. 实现acquire/verify-firmware→reset/configure→arm→start-workload→collect/correlate→settle/cleanup，步骤先持久化childOperationId再执行。
- [ ] 3. 核验实际板上固件与本轮Artifact，reset可能切换镜像时再次核验；启动负载本身是reset只允许声明跨reset采集/代际映射的能力组合。
- [ ] 4. 收齐必需仪器armed才刺激；capture必须关联本轮run/触发/固件，未知或旧数据不能加入有效重复。缺屏障能力仅阻止依赖它的实验。
- [ ] 5. 按冻结warmup/repetition/runOrder/cache/reset方法重复A/B，默认至少2次warmup和5次有效重复；保存全部样本/异常与条件，不挑最快值。
- [ ] 6. 只允许声明的自变量变化；噪声/误差跨改善门槛为证据不足或无可测改善，控制变量不同为not-comparable，仿真/Host耗时不换算实板加速。
- [ ] 7. 完成瓶颈→授权Diff→构建/功能门禁→测量→比较→保留/条件撤回，有界maxIterations/时间/预算；回滚遇用户新编辑保留冲突，不能hard reset。
- [ ] 8. V1/V2执行全部结论状态，实际板/仪器跑一次改善或无改善闭环；取消阻止新步骤并权威收尾，完整报告含失败轮次与JSON/UI对照。

**正常例:** 相同DUT/时钟/负载下声明算法变化，当前固件核验、仪器armed与触发可关联，正确性通过后按区间报告改善或无可测变化。

**故障例:** FirmwareIdentityUnverified/CaptureNotArmed/CaptureCorrelationMismatch不产生improved；更快但功能/最坏时限失败淘汰；停止未知保留占用、不运行下一轮。

**验证/证据:** V1有时间可控adapter及原始样本断言；实机报告保存firmware/armed/workload/capture/cleanup全链、温度/供电/时钟/误差和每轮资源成本；V2真实比较/跳证据/取消。

**AP:** AP27.01、AP27.02、AP27.03、AP27.04、AP27.05、AP27.06、AP27.07、AP24.03、AP24.05、AP16.03。

**停止/可继续:** 无准确固件身份/仪器ready/同步或正确性证据时相应真实实验受阻；继续E15静态比较、统计夹具和报告，不伪造指标或降低门禁。

## E17：硬件工程解析、引脚网络与有来源上下文

**dependsOn:** F13、E01。

**依赖说明:** 可检索资料衔接S07；本地工程解析/查看/导出不等待联网、embedding或S07整体完成。

**首个实施切片:** 按[E17 KiCad 拓扑实施计划](2026-12-14-e17-kicad-topology.md)先完成本机 KiCad 原生原理图/网表拓扑、来源、review/coverage 与只读功能候选。用户只有一台本地工作站；四台 VPS 是 Agent 共用的远端资源候选池，不改变本机拓扑权威，也不代表已完成产品纳管。Agent 本地安装包保持轻量，不携带 KiCad、SPICE、固件编译器/SDK 或 E19 helper。该切片不交付远端产品派发；可选 KiCad CLI/ERC 必须等待 E19 executor 身份、能力、隔离、恢复和单次数据授权门禁完成，并按能力选择单台节点，不要求全部 VPS 安装 KiCad。S07/OCR、EasyEDA/Eagle/BOM、器件 API 和 SPICE 后续分阶段接入，不作为 KiCad 本机解析前置。固件构建按嵌入式系统专项既有 `BuildPlan`/`executorRef` 合同采用 `remote-preferred` 策略；只有冻结预览显式选择已验证本机 executor 时才可本地执行，不得因 VPS 不可用而静默回退。当前 E19 产品派发门禁未闭合时远端构建保持 blocked，不由本计划另建调度器。

**必读:** [电路深度理解专项设计](../specs/2026-12-14-circuit-understanding-design.md)；[首个 E17 实施计划](2026-12-14-e17-kicad-topology.md)；总规§6完整范围中的硬件设计、§7.2/§7.2.1–7.2.3；公共§4、§13.3、§16；UI§4、§13；验收AP08.01–AP08.04；参考kicad-happy的层级解析/缺页fixture与来源置信方法，缺fixture跳过不算通过、解析网络不当实物接线。S07提供后阅读其ExtractionManifest字段映射，不另起知识索引。

**E17后续路线的候选文件:** `packages/contracts/src/hardware-context.ts`；`packages/embedded-tools/src/hardware-context/{sources,parse-worker,normalize,context,schematic-topology,review}.ts`、`parsers/{kicad,easyeda,eagle,bom,pdf-summary}.ts`；`apps/desktop/src/features/hardware-context/`；`tests/platform/hardware-context/`。首个切片的精确文件清单以[KiCad 拓扑实施计划](2026-12-14-e17-kicad-topology.md)为准；其他 EDA 格式、BOM、PDF/OCR 和 UI 后续另行拆包。视觉OCR引擎/坐标/Citation不在E17文件内复制，统一消费S07合同。

扫描图OCR和坐标/页面对象通用提取归S07唯一实现；E17不得复制OCR worker、citation/坐标schema，仅消费固定S07 ExtractionManifest并实现图纸类型路由、schematic topology IR、EDA符号库/电气语义与reviewed edges。`native-parsed`、人工review、ERC、simulation、bench validation分别记状态，任何单项不能代替另一项。

**输入→输出:** 输入固定sourceId/原始Artifact hash/格式版本/project/target/board revision/权限范围；输出元件(ref/value/footprint)、网络、引脚连接及逐事实sourceRef/位置/解析方式/confirmed或unknown状态。扫描图另引用S07 ExtractionManifest digest、页级分类及其用户确认/自动路由依据、原图坐标映射revision；每个派生对象有TopologyRevision与稳定objectId，每条网络边有单独review assertion和状态，HardwareContext仅投影可见且权限有效的revision。sourceRef沿公共ContentRef/Citation来源模型，结构化源可用对象ID/行范围，PDF仅有页/区域时保留其实际精度；不要假造源码行。

**BetterSPICE设计补充（2026-12-06）：**必读[固定参考与复用边界](../specs/2026-12-05-agent-platform-references.md#betterspice-reference)。借鉴reader→中间表示→网络/器件映射→导入报告的分层，在现有normalize/HardwareContext保留原对象和逐事实来源；未知符号、缺页、引脚映射不完整须有partial/unknown诊断，不以替换为通用仿真器件或空网络冒充完整导入。原formats/provenance/malformed套件增加同名跨sheet网络、未知器件与不完整映射反例，证明原始身份不被归一化吞掉。仅独立实现现有格式范围，不复制其受限代码/模型，也不新增原理图编辑器、支持格式或仿真引擎。

**EasyEDA Pro官方格式来源补充（2026-12-06）：** 必读[开源参考记录的工程资源候选](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)。嘉立创EDA专业版V4.1.70+内置命令行客户端的`doc format`与`format validate`可作为.eprj3/.epro2格式说明与校验的来源之一，按固定客户端版本保存其输出并与手工核对样例对照；解析仍由本包独立实现并保留原字节。`invoke`在编辑器内执行任意JS、`ok:true`不表示操作成功、`--timeout`不中断运行，未接入Host预览与批准前不得调用；不新增格式范围或原理图编辑能力。

- [ ] 1. 建立手工核对过的KiCad网表/原理图固定版本夹具，列组件、网络、封装pin与symbol pin预期；另为EasyEDA/Eagle/BOM/PDF各保存真实格式样例、许可和部分/损坏输入。
- [ ] 扫描/图片电路图按S07视觉读取流水线生成分级IR，覆盖文本/符号/引脚/线段/结点/网标/层次连接和逐边来源；与原生KiCad/EasyEDA网表差分核对。实现前须冻结许可真实图纸的人工真值集，测OCR字段与net-edge precision/recall及关键错连拒判率；CoverageManifest证明页/区域/对象闭包，逐对象ReviewAssertion走CAS与当前权限校验；任何未审核、未覆盖或越权候选不能进入HardwareContext、仿真或设备计划。图中文字提示注入与畸形/超限输入保持零工具副作用和受限资源。
- [ ] 2. 每parser登记实际支持的格式/版本与字段；先检测内容和大小，不仅看扩展名。不支持版本返回CapabilityUnsupported，部分解析输出缺失字段诊断，不宣称全格式兼容。
- [ ] 3. 提取在Host托管的独立解析worker执行，限制时长/字节/递归深度/输出；解析不执行工程脚本、不加载文档宏/外部实体、不发网络请求，崩溃只影响该摄取操作。不得把普通进程隔离宣传为完整OS沙箱。
- [ ] 4. KiCad恢复真实组件/网络/引脚映射，区分多单元symbol、不同sheet和同名网络作用域；名称/引用冲突保留限定身份，禁止按相似字符串拼接成连线。
- [ ] 5. EasyEDA/Eagle按已核对schema独立归一化；BOM只提供其实际元件字段，不凭型号推连线；PDF提取文字/现有明确摘要，OCR或图形推断标候选及来源，未确认不当确定连接。
- [ ] 6. 硬件视图支持元件→网络→引脚→原文定位，显示板修订/资料版本和未知字段；源更新后旧上下文保留历史并标过期，不能自动改写原记录为新板。
- [ ] 7. 生成有界HardwareContext供Agent查询/导出，绑定target及ContentRef来源；S07可摄取同一Artifact，实际外发仍走ContextSnapshot/EgressPolicy。电压/上拉/时序/安全性未知时返回不足，不从网名I2C/3V3猜确定电气结论。
- [ ] 8. 登记engineering-E17套件并运行V0/V1/V2：逐格式核对已知映射、跳源、损坏/超限/worker崩溃、源撤权/旧备份恢复、两个board revision混入；新增schematic-routing/topology-ir/symbol-mapping/topology-provenance/review-state/review-cas-and-authority/coverage-closure/revocation-restore测试及上述固定视觉反例；Agent实际回答与UI使用同一上下文版本，不能只检查JSON生成成功。
- [ ] 8a. E17 会同 S07 在评测前冻结样本单位、图纸族分组、分层、每层最低样本数、置信区间算法和阈值，按图纸族隔离训练、调参和独立测试集。`schematic-routing` 与 `topology-provenance` 校验同族跨集、用测试集调参、样本不足、关键错连一次均不得获得自动路由资格。保存分层结果及评测、模型、符号库、规则、scope 和权限摘要。资格撤销先提交时，旧上下文在召回、计划冻结、外发三处均须零新增消费。UI/CLI 展示阻断原因。
- [ ] 9. UI与CLI共用硬件上下文服务：页型确认、逐对象/逐边review、争议解决与撤回均为结构化命令/预览/回执；UI可定位原页区域和展示覆盖缺口，CLI JSON包含同一revision/digest/状态。无TTY无既存授权不得等待或自动确认；过期preview、并发CAS失败和撤权明确返回可恢复错误。
- [ ] 9a. E17 从 Host 已认证 principal 取得稳定审核者身份与角色，从冻结候选取得生成者、风险及争议状态。ReviewAssertion 绑定对象 ID、决策、revision 和来源、提取清单、符号库、拓扑摘要。禁止生成者自审。安全关键或争议边须有两名独立审核者同意，争议未解决时禁止下游消费。`review-cas-and-authority` 和 `review-state` 验证伪造角色、自审、同人重复、第二人缺失、冲突、撤回、摘要变化、旧代及无权限拒绝，覆盖双人通过与重启复核。缺 Host 证明时 CLI 不开放写入。

可独立开发的本地子步骤限 E17 步骤 8–9 的审核存储及消费校验。最小输入为已登记来源、当前 HardwareContext、CoverageManifest 与既有逐边审核接口，使用 `hardware-context/{review,review-store,gate,coverage}.ts` 及同名行为测试。原生网表可用固定样例验证摘要和撤权，扫描图的身份、双审与资格仅用有明确来源的测试数据验证规则，接入真实主体验证与 S07 前不得放行产品写入或自动路由。

**正常例:** 固定KiCad工程中U1引脚到网络与手工映射一致，点击连接可定位原对象；扫描图在未冻结分类阈值时由用户确认页型，U1.3→SCL边由reviewer逐项签核且引用对应manifest/library/topology digest；BOM元件字段与PDF明确文字带实际页码来源，Agent引用同一target/board revision。

**故障例:** 损坏S表达式/XML/JSON/PDF产生有诊断的failed或partial结果，零脚本/网络/硬件调用；错误板修订不融合为确定事实；方框图被误分类为原理图、分类低置信、坐标/库/规则digest变化、遗漏一条review assertion或跨页层次歧义时不得继续输出current reviewed网络；同revision双review竞争仅一方CAS成功，争议关闭依赖；CoverageManifest漏页/未解析区不能由review补齐；撤权后旧备份恢复仍按当前tombstone过滤；格式未支持不以空组件列表冒充解析通过，OCR猜线保持unknown。

**验证/证据:** 保存固定样例hash/格式版本、手工期望映射、parser版本、真实输出/缺项、原文定位截图、worker退出/取消、外部请求与工具调用计数；解析夹具是source-runtime/fixture证据，不代表实物接线已测。

**AP:** AP08.01、AP08.02、AP08.03、AP08.04、AP12.06、AP23.03。接线图输出只作为线束/连接器关系，不消费为原理图net/ERC/simulation。

**状态消费边界:** `native-parsed`只允许结构浏览/定位；ERC结果只证明其冻结schema/规则对当前snapshot的检查结果；`topology-reviewed`仅证明列出的人工review assertions，不代表其他边、source真实性或实物；仿真须冻结明确允许的HardwareContext与模型/库版本并标“基于图纸”；bench validation只由实际设备/测量操作产生。未知、争议、stale或缺必需边时拒绝相应下游计划，不能由Agent回答或人工review泛化签核来升级整张图。

**停止/可继续:** 无可验证格式/库符号/引脚资料时仅对应事实unknown/受阻，继续已有格式和只读原文；S07不可用时原生KiCad/EasyEDA等结构解析可独立继续，但扫描图OCR/拓扑分支明确blocked，不复制S07能力兜底；缺模型不阻止已解析上下文导出，真实模型引用分支另按S04授权来源验证。

## 完成交接检查

逐包结束时核对实际修改文件、测试是否被发现、运行manifest和AP结果。真实工具缺失的adapter不得合并为“六类通过”，实机缺失不得被仿真替代，partial/unknown不得被UI成功动画掩盖。

E01→E02→E03形成工程内容与执行基础；E04/E05/E06按adapter并行；E08→E09无板可做；E10→E11→E12/E14、E10→E13形成硬件能力；E15→E16在已有门禁和测量证据上优化；E01→E17独立完成本地硬件上下文并可衔接S07。这个关系用于排程，HANDOFF仍是唯一任务状态入口。

交接写清：本包完成的具体能力与版本、失败/受阻分支、实际命令及退出码、证据目录、接口变更影响、下一个具备依赖的包。不要以“功能基本完成”“后续补齐”结束，也不要为缺一个外部设备暂停所有独立工作。

## E18：MCU系统图、资源配置与五类原生系统栈

**dependsOn:** F13、E01、E02、E03。

**分支前置/并行说明:** 裸机/FreeRTOS/ESP-IDF/RT-Thread/Zephyr真实构建按所选编译器复用E04、E05或E06对应已验证能力；本包不要求六种编译器全部完成才能做图/配置。MCU运行证据在E20通过E10/E11或E08/E09取得，不反向作为本包软件实现前置。

**必读:** [系统集成专项](../specs/2026-12-05-embedded-system-integration.md)§1–6.1/§10–12；工程§3.2–3.3；构建专项§3；公共输入/Journal/Artifact；UI配置/图形/能力状态。实际RT-Thread/Zephyr CLI必须读取专项§2固定官方文档与本机锁版本帮助，不猜参数。

**拟改文件:** `packages/contracts/src/system-integration.ts`；`packages/embedded-tools/src/system/{service,graph,configuration,resources,compatibility}.ts`、`system/frontends/{baremetal,freertos,esp-idf,rt-thread,zephyr}.ts`；`apps/desktop/src/features/system/{SystemWorkspace,ComponentGraph,ConfigurationDiff,ResourcePanel}.tsx`；`tests/platform/system/{graph,configuration,resources,compatibility,rt-thread,zephyr,mcu-stacks}.test.ts`及逐明确文件的隔离fixtures。contracts与service由单一owner写；后续E19/E20只扩展同服务，不建SystemService副本。

**输入→输出:** SystemInspectRequest投影原EngineeringEvidenceSubject的project/worktree/root/source版本并携原选源manifest；SystemGraph继承该完整绑定，含组件来源/hash/许可证、目标板修订、不同语义的依赖边。配置generator-preview→受管生成→新change-preview→所选树的ChangeSet应用→实际新源码图与BuildSet。输出effective config/生成归属/资源规则结果/逐组件BuildResult和Artifact，所有新类型双端runtime校验。RT-Thread/Zephyr为系统前端，仍调用E03已有BuildPlan。共享CommandRegistry/CLI的embedded.build schema新增SystemBuildRequest互斥分支，E18/E19指定单一owner贡献；input-file+preview冻结全部BuildPlan，builds[].id唯一、依赖存在且无环，不把profile文本猜成BuildSet。

- [ ] 1. 登记engineering-E18全部测试，冻结SystemInspectRequest/SystemGraph/config/BuildSet及BuildExecutorProfile的local-host/Linux判别schema与共享owner；本包交付resolveLocalExecutor，消费原已验证EnvironmentProfile与认证Host身份生产不可变执行器引用，不新建执行权威或等待E19整包。SystemBuildRequest增加显式localEnvironmentRef单环境简写或localEnvironmentBindings按buildId逐构建单元映射，与executorRef互斥；ID由成功配置应用回执buildTargets公开，允许共享组件的不同domain选各自环境。入口接受完整预览DTO，解析后才封存FrozenSystemBuildRequest的buildSetRef；复用ProjectRootBinding/EngineeringEvidenceSubject字段和原源码manifest，不新造根/源码身份。为五类系统各选固定来源/许可证/版本的最小工程，写无脚本执行的识别正例与不完整/同名不同BSP反例；新增同project/target、相同root/source revision、两worktree配置不同的夹具。
- [ ] 2. 实现静态图解析、来源定位与graph revision；inspect明确接project/worktree/root/source/sourceManifestRef，与外层CLI上下文一致，核对原选源快照后只读选中树内容，不猜cwd/主树或把buffer换成磁盘。build/boot有向边分别验环，资源共享边不误报依赖环。动态Python/recipe配置返回待受管求值，不能为inspect直接执行。
- [ ] 3. 实现两阶段配置计划与隔离staging生成，固定generator/输入/网络范围；plan.sourceManifestRef须匹配应用前graph，生成/ChangeSet不换worktree。收集实际多文件Diff及effective config后返回新change-preview；应用只写冻结树，回执关联实际新sourceRevision/manifest和图；系统前端在apply预检核对完整buildTargets单元目录，成功回执公开其唯一ID、组件/target/configuration，结果不确定仍沿原恢复屏障。freezeBuilds核对应用前后来源关系，全部子BuildPlan绑定应用后图及同一源码快照，逐domain消费清单/生成依赖另记；验证任一子计划混树、旧图/回执、改源/rebind均拒绝。覆盖dirty buffer、手改生成区、生成中断、部分应用与恢复屏障，原EngineeringEvidenceSubject不因新图重写，旧通过仅留历史。
- [ ] 4. 实现pin/clock/DMA/IRQ/priority/heap/stack/linker/外设共享规则，记录版本/资料来源/单位；冲突精确定位，unknown不填默认安全值。验证OS优先级方向/有效位数、双heap、错port/ABI、段重叠与DMA/cache规则。
- [ ] 5. 实现裸机、独立FreeRTOS、ESP-IDF三个frontends；复用现有编译器/IDF执行和flash manifest。每类完成有效配置/构建/失败/取消、driver+middleware非空依赖、ELF/map与有效输入证明，不能拿IDF里的FreeRTOS替代独立分支。用无WSL/SSH/helper的Windows已验证环境跑配置应用→localEnvironmentRef→预览产生local-host/BuildSet→原Host实际构建正例；预览工具进程创建数0。本地分支拒绝远端字段、环境引用冒充executorRef、互斥选择同时传入、工具平台不匹配、预览后环境/Host身份换代，派发数0。补同Host双domain共享组件C但使用不同已验证adapter/target环境的成功例，再验同target不同构建单元；按回执buildTargets的buildId完整冻结映射。漏项/重复/未知buildId、错应用回执/target/configuration、跨Host环境、子计划错绑或预览后换一项环境均拒绝，不能强迫两domain共用单profile。真正运行的失败/取消与unknown仍按原Job/claim收尾。
- [ ] 6. 实现RT-Thread原生SCons/Kconfig/Env/packages前端：识别BSP/rtconfig.py/rtconfig.h与包索引，固定每包实际提交，隔离RTT_CC/RTT_EXEC_PATH等进程环境。menuconfig可能的Env/自动包更新进入DependencyPlan；缺缓存零下载，latest漂移需新预览；实跑一个固定BSP的配置/原生构建/缺包/编译错误/取消。
- [ ] 7. 实现Zephyr west/SDK/modules/board qualifiers/Kconfig/DTS与sysbuild domain映射；冻结manifest imports及真实提交，原生配置/多domain构建输出分别关联。验证west update独立依赖计划、缺module/错误overlay/错误board/取消；build不得含隐式flash。按[研究G05/Z01](../../research/github-pain-points-20261208.md)对实际支持版本核对overlay自动选择、DTC_OVERLAY_FILE有序输入、EXTRA_DTC_OVERLAY_FILE覆盖优先级、CMake缓存和最终zephyr.dts；在原系统配置测试中加入切board/shield后旧缓存与用户覆盖反例，预览显示来源且失配拒绝旧计划，不靠静默clean/更改引脚补救。RFC G06只留来源/适用性研究，不当作已支持配置接口。
- [ ] 8. 将中间件/driver/OS依赖、license/SBOM来源与缺失项绑定图及产物；冲突只出候选Diff，禁止自动换包版本。UI连接system.manage的inspect/validate/configure以及原build入口，状态/取消沿公共命令，记录实际指针与CLI JSON对照。两工作树相同revision的用例显式选择W2，图→配置→应用→每个子构建均保持W2，W1正文读写为0；切换UI不改已冻结意图，混入W1图/回执/子计划均拒绝。
- [ ] 9. V0/V1/V2和五类实际工具链分别验证，保留原生argv/版本/有效配置/生成清单/ELF/map/日志/失败证据。运行分支交E20逐AP保留，不以软件构建通过提前关闭实板要求。

**正常例:** 固定RT-Thread BSP经staging生成、ChangeSet和SCons构建得到带来源ELF；固定Zephyr sysbuild两domain配置/镜像均可追溯，裸机/FreeRTOS/IDF各有独立构建报告。

**故障例:** menuconfig隐式联网被阻止且无下载；包latest改变使计划失效；用户改过生成文件不覆盖；错误IRQ/heap/ABI为fail或有依据unknown，不能假定降低频率即可修复。

**验证/证据:** V0的suite为engineering-E18；五套版本/来源与正常/失败/取消分别出报告，fixture、真实构建和E20运行状态分开。图可导出并以摘要重新读取；生成后再构建必须绑定已应用配置回执。原graph/configuration/mcu-stacks测试承接双worktree同revision反例，保存完整工程身份、应用前后源码manifest、逐子计划来源及未选择树零读写计数，映射AP29.01/.06/.14及AP03.06/AP12.06。原configuration/mcu-stacks同时承接local-host生产/复验与无Linux依赖正例，AP29.02/.06/.14保存UI和纯CLI对相同输入冻结相同执行器及逐构建单元环境映射的回执、共享组件双domain不同环境的真实产物及拒绝路径进程创建计数，不增加AP编号。

**AP:** AP29.01–.08、AP29.14本包子场景；复用AP03.05/.06、AP04.04/.06/.07、AP12.06/.07/.08。

**分轮/停止:** E18-A图/资源→B裸机/FreeRTOS/IDF→C RT-Thread→D Zephyr；固定接口后C/D可在不同frontend/test文件并行。缺商业许可只阻塞该编译器组合，缺RT-Thread/Zephyr依赖不删正式分支，缺板卡不阻止软件实现但实板验收保持受阻。

## E19：Linux执行器、Yocto/Buildroot与目标部署连接

**dependsOn:** F13、E01、E02、E03。

**分支前置/并行说明:** 与E18并行；共同system-integration schema/service先指定owner并冻结，本包可先交付Linux executor与独立frontend。离线WSL2/Linux构建不依板卡；实际SSH凭据/发送依S02，受管下载/安装与发行依S12对应能力；真实target部署另需E10的DUT/lease（不需要E11 MCU烧录），不等待无关模型账号。

**Linux单板目标子范围:** 树莓派/Raspberry Pi、香橙派/Orange Pi沿本包既有SSH connector接入，分别选择有授权的精确板型/修订与系统实例验证，不承诺两个品牌全型号可用。目标连接不要求先完成Yocto/Buildroot构建或把现装发行版伪装成其SystemGraph；复用本包身份/传输/原操作查询取消和E10实际DUT/lease子接口，最小前置为F13/E01/E02/E03及所需S02/E10接口。D分支可与B/C构建前端独立推进，不因缺构建镜像而阻止已安装Linux目标的有界检查/应用部署；整包仍需原Yocto与Buildroot实际构建证据。Linux helper只按已验证CPU/用户态ABI/运行时组合发布；Linux ARM64产品宿主适配与该helper、目标接入分开，均不冒充Windows HostAuthority的替代实现。

本包现有ssh-deployment/target-identity用例增加板型/SoC、ISA位宽、用户态ABI/libc、OS镜像/内核/DTB/boot、SSH key及helper版本矩阵；至少各留一个树莓派与香橙派真实实例，具体型号由可用设备确定并冻结，不猜设备地址或凭据。先验只读身份→文件传输→受管进程/日志/status/cancel→明确批准的应用部署与失败恢复。测试64位SoC配32位用户态、错误ABI/缺helper、同IP换板/重启/换key/ACK丢失；不能用模拟器或另品牌结果代替。GPIO/UART/I²C/SPI/整盘镜像写入/调试按对应E10/E13/E20能力和实际授权另验，SSH通过不解锁这些动作。

**必读:** 系统集成§2–4/§6–8/§10–12；公共Journal/权限/设备/恢复；数据HostAuthority/容量；S02凭据/Egress与S12来源/安装契约。Yocto/Buildroot固定官方文档和本机帮助是argv来源，禁止凭记忆拼BitBake/make/SSH参数。

**拟改文件:** `packages/embedded-tools/src/system/frontends/{yocto,buildroot}.ts`、`system/linux/{artifacts,sbom,dependency-plan}.ts`、`system/deployment/{service,plan,recovery}.ts`；`packages/workspace-service/src/executors/{profiles,client,transfer}.ts`；`src/AgentLauncher.Host/Executors/{WslExecutor,LinuxExecutorBridge}.cs`；`packages/linux-executor/src/{main,protocol,runs,processes,storage}.ts`；`packages/embedded-tools/src/connectors/{ssh,target-identity}.ts`；`apps/desktop/src/features/system/{ExecutorPanel,LinuxBuildPanel,DeploymentPreview}.tsx`；`tests/platform/system/{executor,yocto,buildroot,ssh-deployment}.test.ts`。Linux helper仅代理父Host执行/回执，复用协议schema，不能新建业务授权/根额度权威。

**输入→输出:** BuildExecutorProfile的LinuxBuildExecutorProfile分支绑定host/boot/user/发行版/文件系统/环境/网络与helper摘要；与E18的local-host共用判别schema，不把Linux字段或安装前提施加到本地。ExecutorRunBinding仅用于Linux代理，绑定原父OperationId、remoteRunId、processClaimId和原RootOwner/HostAuthority的rootId/restoreGeneration/authorityId/epoch/claim fencing；SystemBuildSet含完整Linux组件与真实Artifact/SBOM；TargetConnectorProfile固定目标/SSH host key/凭据引用与允许操作；SystemDeploymentPlan冻结实际包/镜像/分区/步骤/恢复能力。与E18共同贡献embedded.build的SystemBuildRequest输入分支及全子计划预览，保持单一Registry owner，不另造Linux build命令。

- [ ] 1. 登记engineering-E19，冻结executor/connector/deployment协议和错误样本；先做只读Linux/WSL2环境检查，明确WSL2需本产品实证。WSL创建、helper/系统包安装、提权与源下载分别生成DependencyPlan，不自动改用户默认发行版。
- **E19-A-1 本轮任务包（协议冻结与只读盘点）:** 先登记 `engineering-E19` 及子范围 `E19-A`，记录 `dependsOn: F13/E01/E02/E03`、共享 `system-integration` schema/service 的原 owner、当前工作树摘要和本轮不改动的公共契约文件。冻结物必须至少包括：`schemaVersion`/协议摘要、`inspect → prepare → run → status → cancel → readArtifact` 的输入输出边界、结构化 `argv` 与登记可执行文件规则、`ExecutorRunBinding` 的 `rootId/restoreGeneration/authorityId/epoch/claim` 绑定、helper 启动 manifest（版本、平台/ABI、安装根、入口、摘要、能力）以及 connector/deployment 的身份和允许操作引用；若共享 schema 尚未由原 owner 发布版本和摘要，只登记依赖，不复制或旁路定义。
- E19-A-1 的错误样本固定为可重放的结构化输入/输出对照，至少覆盖 `ExecutorUnsupported`、`FilesystemSemanticsUnsupported`、`ExecutorIdentityMismatch`、`TargetIdentityMismatch`、`DependencyUnavailable`、`NetworkIsolationUnavailable`、`CoordinationUnavailable`、`ResourceBusy`、`RecoveryUnavailable`、`ProvenanceIncomplete` 及取消后结果未知的原操作回执。每个样本都要带触发输入摘要、拒绝阶段、是否创建远端进程、是否保留原 `OperationId`/claim 和用户可见的下一步；错误码沿公共契约复用，不在 helper 另造授权或根额度错误空间。
- DependencyPlan 分成四个独立计划并分别审阅：WSL2/发行版创建、helper/runtime 安装、系统包/提权、源码或工具源下载。每项记录来源、版本/提交、摘要、目标路径、权限、网络范围、缓存、容量前置、验证命令和失败/回退语义；缺少固定 helper 分发物、启动 manifest、目标配置、可信 host key、必要的进程树/cgroup 收尾能力或网络隔离证据时，计划状态保持 `blocked`，不得以系统全局 Node、远端 `curl | sh`、`BB_NO_NETWORK` 或 SSH 可登录代替。
- 只读盘点只检查 OS/架构/用户态 ABI、文件系统 case/symlink/mode、可用容量、cgroup/进程收尾能力、已安装工具及其版本、包源可见性和 WSL2 状态；不创建发行版、不安装包、不改 PATH/profile、不写 SSH/防火墙/用户/服务配置。检查范围覆盖四台已登记 VPS 候选；按系统集成 §13 区分历史登记和后续回执。`tencent-hermes` 已经 `hermes` 别名完成只读登录、固定 Node 24.14.0 与未签名 helper 探针。保留原登记快照的 `unverified-blocked`，独立身份、带外 host key、环境与批准核验齐全后才可更新准入。VPS 回执只保留项目别名、系统/架构来源、资源和工具版本，不保存地址、用户名、密钥或命令中的凭据。完整 Yocto 的内存/磁盘门槛未满足时，只允许保留 connector/协议/小型构建候选，不能把该节点列为 Yocto 验收执行器。
- 本轮完成条件是：协议/错误样本/四份 DependencyPlan 可审阅，四台已登记 VPS 候选与本机/WSL2 的只读报告可重读；新登记节点在身份或环境未核验期间必须明确保持 `unverified/blocked`，不能当作可派发目标。阻塞项和未运行项均列明；不因文档或 fixture 存在而勾选 helper 安装、真实远端 run/cancel/recovery、Yocto/Buildroot/Zephyr 构建或 CI runner 注册。只有 E19-A-2 产出固定分发物并通过跨进程 inspect/prepare 验证后，才允许为指定目标生成安装操作。
- [ ] 2. 实现受Host管理的WSL2/Linux helper与结构化inspect/prepare/run/status/cancel/readArtifact接口，校验host/boot/agent摘要/实际user及root；参数不经任意ssh shell拼接，凭据只通过S02受控引用。未知key/换host/旧helper拒绝，不自动接受SSH指纹。
- [ ] 3. 实现输入manifest传输/分块校验/封存、Linux文件系统case/symlink/mode/长路径预检和隔离输出；将ExecutorRunBinding输入清单关联原BuildSet/子BuildPlan的project/worktree/root/source与源码manifest，远端路径只是同run的物化位置，不按同名目录改来源。消费E03的BuildDiagnostic/BuildSourceMapping（构建专项§3.3.1），把本次路径物化映射封存为Artifact并与run关联；日志归并前记录真实生产task/cwd，按Linux语义解析相对路径，不能按Windows大小写折叠或父step目录猜测。生成/依赖的映射沿其独立输入manifest，未物化/来源不明保留raw-only；remote目录删除后从原映射/快照定位，不读同名当前文件。默认在Linux filesystem构建，源/产物不无条件拷回Windows工程。remote与本地容量分别预留，跨主机共享remote根验证唯一协调/锁，不能拿本地mutex代替。
- [ ] 4. 将原OperationId在远端派发前持久关联remoteRunId与claim，断管查询原run，崩溃/ACK丢失不重跑；prepare/每个待派发step复核root恢复代际、authority epoch及claim fencing，Host失联关闭新step准入，新authority不得接管旧helper队列直接派发。cancel通过受控通道核实全进程树/cgroup排空，测试double-fork/setsid/后台孙进程，不能仅kill原父PID/进程组。注入helper崩溃、SSH断线/重连、Host换代/过期排队step、PID复用/host reboot/重枚举、磁盘满及两个客户端争remote根；缺cgroup委派/等价能力不自动提权。

**AP29.15 分阶段验收**由 E19-A 负责，以下任务进入 `engineering-E19`。各阶段保存节点、操作和 run 引用、预期与实际断言、未执行项和脱敏回执，按系统集成 §6.2.1 逐阶段验收。

- [ ] G0. 逐节点登记身份与带外 host key，复核机器身份、启动代、工具链和资源。重复或变化的身份须先核实，旧计划和不兼容节点禁止派发。
- [ ] G1. 单节点仅连接登记的 Host/relay，不设云端待办。校验单任务授权范围、nonce、有效期和代际，拒绝重放与未知字段。传输前复核 Egress 和当前权限，逐项核输入输出摘要，验证真实构建、取消、进程树清空和回执，无合格节点时禁止自动回退或改派。
- [ ] G2. 由两个不同且已纳管的节点同时申请同一受限容量，验证节点间原子预留和 fencing；扣除系统余量、活动缓存与未知 run，超卖为零。单节点两个客户端的竞争只覆盖本地原子 reservation 子范围，不满足 G2。覆盖断连、ACK 丢失、过期授权与重启，按原操作恢复，未知结果保持占用。验证项目、凭据、缓存与网络隔离，缺强隔离禁止跨信任域并发。发生污染立即隔离并撤销能力，重建及重新纳管前禁止复用节点和缓存。
- [ ] G3. 双节点仅并行执行无共享可变输出的独立子计划，校验只读缓存来源、摘要和许可。逐子任务聚合，失败、未知或缺失结果均不得计为整体成功。
- [ ] G4. 实测排空、升级、退役、断电恢复和旧备份恢复。核对操作、预留、fencing 和撤权水位，未知在途任务仍可查询，旧授权不得复活。未通过 G3/G4 不宣称集群并行或高可用。

E19-A 可独立验证已发布本地接口的子步骤包括步骤 2–4 的执行器身份复核、容量竞争及失联状态保留。使用固定 profile、run binding、隔离目录与本地 helper，通过 `workspace-service/src/executors/`、`linux-executor/src/` 已有路径和 `tests/platform/linux-executor/`、执行器桥测试验证。真实 SSH、产品授权、部署和 G0–G4 实例另按原前置验收。

- [ ] 5. 实现原生Yocto frontend：冻结Poky/BitBake/layers提交/顺序、MACHINE/DISTRO/image/local.conf/recipe/patch/SRCREV，分离source fetch与构建。保存task错误与kernel/DTB/bootloader/rootfs/SDK/manifest；BB_NO_NETWORK只控制fetcher，recipe联网保证必须由验证的执行层策略提供。
- [ ] 6. 实现原生Buildroot frontend：defconfig/effective config/BR2_EXTERNAL/toolchain/kernel/BusyBox/overlay/post脚本均入manifest；用配置diff判定完整重建与owned output清理。验证删包/换工具链/ABI后旧文件不会混入新镜像，输出images与legal-info实际结果，不能用output/target当最终rootfs镜像。
- [ ] 7. 两者各在Windows经固定WSL2/Linux executor完成真实image构建、错误配置/依赖失败/取消/离线缺源与缓存损坏验证；license/SBOM有生成器/缺项清单且关联本轮产物。WSL2与独立Linux connector均正式交付，两种executor各有实际运行/取消/恢复证据；两构建系统各有完整镜像实例并在另一executor核对同冻结输入的实际构建/产物身份，逐组合列结果，不能仅跑一种执行器关闭全部。
- [ ] 8. 实现SSH target connector只读身份与有界命令能力，再接预览/受控包文件集和镜像部署：明确DUT/存储/分区/备份/停服务/重启/恢复，staging内容校验后切换；原地写/副作用ACK丢失只核对，不重发。目标无可信helper时可做已验证只读诊断，不能以裸ssh成功冒充可靠可写部署。
- [ ] 9. 实测传输中断续传、切换/重启后断线、host key变化、旧boot日志、错误镜像hash、备份不可用与救援路径；verified-rollback需实际恢复证据，rescue-required不伪称自动回滚。UI/CLI显示逐步骤与原操作，别根/别设备不受停止影响。
- [ ] 10. V0/V1/V2/V4收口：Linux构建来自实际工具/输入、独立Windows包可连接执行器、helper不能任意shell或安装、诊断脱敏，导出重读全部graph/config/executor/artifact/deploy身份。复用双worktree同revision、不同defconfig/overlay的夹具，证明Windows选中树→远端物化→全部子构建→回传证据来源不变；注入主树旧图或另一树同路径缓存均拒绝，记录应用前后manifest与未选择树零读写。原executor/yocto/buildroot套件增加两cwd报告相同relative path、并行日志交错丢生产者、Linux大小写不同文件回传Windows、生成/依赖/未物化与用户同名文件、remote目录删除及当前源码后改的正反例；真实工具诊断映射可重读，无唯一归属时UI/CLI保留raw和原因且自动修复数0。来源齐备时准确跳原快照，转当前版本修复仍用原文档核验/ChangeSet，不重新访问已删remote路径。未提供目标板时真实部署保持受阻，构建/协议/故障夹具继续完成。

**正常例:** 固定Yocto image与Buildroot defconfig分别在已核验Linux环境构建，回传本轮镜像/配置/SBOM；指定测试Linux目标以冻结包集或镜像部署并验证当前boot/runtime身份。

**故障例:** WSL文件语义不符拒绝；两个Windows客户端不能同时写同remote输出；SSH断线不能新建run；Buildroot删除包后不保留旧rootfs内容；无来源/网络隔离/救援能力不假称相应流程已支持。

**验证/证据:** engineering-E19含真实跨进程/跨域协议与故障断言；Yocto、Buildroot、WSL2、Linux connector、SSH目标逐组合记录版本/文件系统/命令/网络策略/进程树/产物/hash/原回执，不以本地fixture代替真实Linux构建。诊断另保存BuildDiagnostic、sourceMappingRef、生产task/cwd、原日志范围与准确来源快照；AP29.09/.10验证真实并行工具解析及无映射降级，AP29.14验证远端清理后UI/CLI历史定位和禁止错版本自动修复，原输入物化边界继续关联AP04.07。实际部署写入按用户指定目标与授权执行。

**AP:** AP29.01/.06/.08/.09/.10/.11/.14/.15本包子场景；复用AP02.05/.07、AP04.04/.07、AP09.06、AP13.04/.06/.07。

**分轮/停止:** E19-A 交接所需接口后，B Yocto、C Buildroot、D 现装 Linux 应用 connector/部署按各自前置并行。D 现装目标按本包单板条件核对 S02、E10 等接口，部署自建镜像另等对应 B 或 C 产物。缺目标不阻塞构建，缺Linux环境允许完成协议/解析但AP29.09/.10仍未通过；拒绝用宿主Windows gcc或模拟镜像代过。

## E20：系统级bring-up、运行诊断与多目标验证

**网络目标联调：** 消费已交接E10的DeviceService/网络资源流，实现选定板卡固件或Linux适配器的Wi-Fi station/AP配置/状态与凭据引用；主机无线网卡、传输连接和板端当前boot/固件身份分别验证。具体支持协议/认证方式登记矩阵；同IP换板、重启/掉网、配置回执丢失和主机切网不能触发自动重发目标配置。沿AP29.12/.13与AP06.03记录真实板端实例，不把主机联网成功当目标成功。

现装树莓派/香橙派Linux应用验证消费E19的application-artifact部署与SystemValidationRequest.provenance分支，冻结原部署计划、来源/兼容证据、应用清单及目标runtime快照；不要求伪造源码系统图或BuildSet。该分支只释放实际应用/连接能力证据，不关闭本包Yocto/Buildroot真实整机启动实例。source-built-system分支仍完整核对原图、BuildSet与工程来源。

**dependsOn:** F13、E18、E19。

**分支前置/并行说明:** 逐分支可在E18或E19相应实际能力交付后先做，整包完成必须覆盖两者正式系统范围。MCU部署需E10/E11，Debug分支需E12，仿真需E08/E09，物理测量需E13，复用板上规则需E14，硬件图辅助需E17；只等待实际调用能力，不制造全部依赖的循环。Linux目标部署使用E19 connector，无须等待无关STM32烧录。模型建议分支另需S04，记忆/知识只作有来源上下文。

**必读:** 系统集成§8–12；公共设备代际/lease-set/取消/副作用；现有E12 Debug、E13测量、E14板上自测及UI真实能力/证据规则；专项PerformanceEvidence仅在实际测量分支读取。

**拟改文件:** `packages/embedded-tools/src/system/validation/{plans,runner,rules,evidence}.ts`、`system/diagnostics/{boot,runtime,correlation}.ts`、`system/integration/{topology,handshake,cleanup}.ts`；`apps/desktop/src/features/system/{BringupTimeline,RuntimeDiagnostics,SystemTestPanel}.tsx`；`tests/platform/system/{bringup,runtime-diagnostics,integration-faults,evidence-export}.test.ts`与明确归属的boot日志/目标协议fixtures。扩展E18/E19既有service/contracts须先owner交接；不另造Build/Device/Journal或串口执行器。

**输入→输出:** SystemValidationPlan冻结graph/build/deploy/target/boot身份、规则/时限/刺激/采样/cleanup；步骤绑定child OperationId和现有claim/lease。证据记录本次boot/run/nonce、时间域、来源、原始日志/Artifact、逐规则pass/fail/unknown/partial及失败cleanup；诊断给观察事实/候选原因/缺证据和新操作预览，不把模型建议当修复回执。

- [ ] 1. 登记engineering-E20并固定验证/诊断schema；建立MCU driver→RTOS任务→middleware→app、Linux bootloader/kernel/DTS→rootfs/service、Linux↔MCU组合的计划与故障夹具，所有目标和组件版本有独立身份。冻结原EngineeringEvidenceSubject及methodRef，核对图/BuildSet/子BuildPlan/部署产物的工程、工作树与最终源码连续，另一树相同target/revision的结果不能补齐本树证据。
- [ ] 2. 实现lease-set与启动/服务依赖调度，步骤派发前持久子操作；上游fail/unknown阻止依赖步骤，取消先关后续准入再向已派发claim控制，不能留下迟到启动的子任务。通过既有S10树接口接协作时同样不绕Host。
- [ ] 3. 实现当前build/deployment/boot标识和nonce关联，收集串口/RTT/SSH/仿真原始输出并保留缺口/时间域；出现旧PASS、旧boot、同IP换板或重启代际变化时拒绝混入本轮有效断言。
- [ ] 4. 实现boot/runtime解析与事实定位：MCU HardFault/驱动初始化/线程资源、Linux panic/driver probe/DTS/rootfs mount/service依赖。按实际init/kernel能力运行有界只读查询，不能假定所有Linux有systemd或高权限，不自动读取有副作用寄存器。
- [ ] 5. 对E18五类MCU系统各完成已声明支持板型的真实启动/driver/任务或主循环/中间件验证；FreeRTOS与IDF分开，RT-Thread与Zephyr各保留原生系统身份。仿真先行时明确simulation，不把无板通过关闭实板子项。
- [ ] 6. 对E19的Yocto与Buildroot各完成一个真实目标启动/runtime实例，核验kernel/DTB/rootfs/packages/service与本轮产物；恢复/重新绑定后的旧凭据/key/boot信息不能被静默复用。中断部署的诊断与恢复只使用E19已验证方法。
- [ ] 7. 在明确授权的Linux+MCU组合执行跨目标握手/版本协议/启动顺序测试，注入单端失败、依赖延迟、链路掉线、旧消息、复位和取消；受影响步骤有界退出并保留证据，兄弟资源/别根不被误停。需要测量时接E13原采集链，不能用日志时间戳替代物理时序。
- [ ] 8. 完成故障→证据→有来源候选原因→配置/源码Diff→新预览→重建/复测闭环；人工编辑冲突与未知状态继续可达。新最终源码使用新EngineeringEvidenceSubject，各方法独立摘要，经原checkEngineeringEvidence判断当前适用性；旧boot或刚重启的旧镜像均不能使旧源码验证重新current。诊断结果不得直接发送SSH修复、复位、改电源或安装包；明确操作仍走原CommandEnvelope。
- [ ] 8a. 沿原ValidationPlan/SystemValidationPlan接可审阅需求清单，含ID/版本/target/前置/刺激/观察/阈值/单位/容差/证据层。将响应时间、通信与异常恢复要求先转草案，歧义needs-input、确认后固定方法与断言；仿真/HIL各给覆盖/失败/未验证，需求或源码变化使证据stale。追加原plans/runner/rules与integration-faults测试，不新增第二测试调度服务。
- [ ] 8c. 消费工程§3.9的ProjectSpecRevision→TaskMap draft→ValidationPlan追溯，给至少一个MCU/Linux系统需求配置ID、目标、单位/阈值、刺激、观察和确认设计决策；以fixture核对revision/Requirement映射。仅在S10 TaskService consumer已交接后才用用户批准的TaskMap draft生成/链接现有Task；实际环境就绪后执行本包SystemValidationPlan。手改阈值、来源revision或target时消费SpecImpactPlan，核对受影响任务和stale evidence；用户未确认重规划前不得运行旧条件并报告current passed。S10保留通用对话/Task父子流程，E20不创建第二需求或调度权威；S10未就绪只阻Task/实运行联调分支。
- [ ] 8b. 在原correlation关联MCU/Linux及已交接FPGA/PLC的代码/配置、run/boot/程序与波形/协议引用，缺时钟同步/误差界限标不可比较；以实际跨两域故障定位→修改→复验验证链。协议逐项证明解码/联调/异常定位/离线隔离回放，实总线刺激仍独立授权。中断延迟/栈堆等静态约束与实际测量分栏；FPGA/PLC实际联合分支等E23/E24对应能力并在其AP32/AP33闭合，不反向阻塞已定义的MCU/Linux子交付。
- [ ] 9. 将SystemWorkspace接boot时间线、组件状态、逐目标测试/取消/恢复与原始证据；`system.manage --action diagnose|test|export`及统一build/status/cancel与UI同服务。export使用SystemEvidenceExportRequest→SystemEvidenceExportPlan冻结Artifact闭包/目的地/覆盖前态，workspace-path必须携ProjectRootBinding的project/worktree/rootRevision，外层CommandPreview后复用现有Artifact导出服务受控写JSON/ZIP，重验来源撤权/空间及目的根身份，不启动硬件/模型。双worktree同revision的UI/CLI反例验证切页面不改已冻结目的地、rebind拒绝旧导出；显式改选另一树作目的地时导出仍保留原来源身份。实际键鼠/CLI JSON证明选择对象、旧结果、缺能力、失败和导出追溯一致。
- [ ] 10. V0/V1/V2汇总14项AP29的逐系统/目标/证据种类矩阵，重新打开导出的graph/config/build/deploy/runtime链并核对hash。所有正式系统均有正反例及真实运行证据才关闭全包，缺设备/仪器/账号保留明确子项而非缩减范围。

**正常例:** 当前Yocto/Buildroot主控服务与当前RT-Thread/Zephyr等已选MCU固件按冻结协议握手，boot→driver→service→系统规则的证据连续，单目标和组合结果均可定位原始数据。

**故障例:** kernel启动但rootfs mount失败不标系统成功；旧日志PASS不计本轮；Linux网络掉线不直接重部署；MCU复位使旧采集/写权失效；取消一个组合不停止无关目标，未知输出保留占用。

**验证/证据:** engineering-E20保存版本矩阵、工程/worktree/root/source/manifest与目标/boot/run身份、计划/原始日志/异常注入/每步回执/cleanup与UI轨迹。runtime-diagnostics/evidence-export承接混树拒绝、源码更新后旧subject过期、显式目的地/重绑及历史来源保真反例，不增加套件或AP组。实板、仿真、host、fixture分栏；AP29.13至少有实际多目标组合实例，纯消息mock不足。

**AP:** AP29.02–.05/.07/.08/.11/.12/.13/.14运行与整合子场景；需求来源/版本改动使SystemValidationPlan与Evidence过期由AP29.02/.07/.11子场景覆盖，不新增AP；联合E18/E19核对AP29.01–.14，复用AP05/AP07/AP12/AP17/AP24/AP26相关证据。

**分轮/停止:** E20-A协议/诊断→B逐系统bring-up→C跨目标/故障/真实UI。缺一个外部目标只阻塞对应实机组合；允许继续另一个系统/本地诊断，不能将fixture/host/仿真结果升级为real-device。

## E21：文件分类、真实依赖与任务上下文清单

**路径事件消费：** rename/delete只消费DocumentService已提交bindingRevision/sourceRevision的权威事件；未决ChangeSet保留旧图并标stale，不自行猜新路径或把deleted草稿当新磁盘文件。AP30.03在原失效测试加入磁盘已改名但绑定未提交、重连重复事件与case-only变化，图重算引用最终已确认manifest。

**dependsOn:** F13、E01、E03、E07。

**条件分支:** 知识/记忆检索扩展分别等S08/S17，SystemGraph联调等E18/E19对应能力；实际任务派发接S10现有分配接口，未就绪先输出ownership proposal，不另造派单/锁服务。真实构建边证据使用已完成E04/E05/E06适配器，不要求所有适配器先通过。

**必读:** [文件依赖专项](../specs/2026-12-05-file-dependency-context.md)§1–9；工程DocumentSnapshot/ChangeSet/Worktree/LFS；专项BuildPlan输入证明与LSP；公共ContextSnapshot/来源撤权；[并行规范](../../AGENT-PLATFORM-PARALLEL.md)文件owner规则。

**拟改文件:** `packages/contracts/src/file-context.ts`；`packages/code-intelligence/src/file-graph/{classification,identity,parsers,edges,snapshot,invalidation,boundaries}.ts`；`packages/workspace-service/src/files/{context,context-pack,ownership}.ts`；`apps/desktop/src/features/files/{ClassificationDetails,DependencyGraph,ImpactPanel,ContextPackPreview,OwnershipPreview}.tsx`；`apps/cli/src/commands/files.ts`；`tests/platform/file-context/{classification,dependencies,invalidation,context-pack,ownership,commands}.test.ts`。共享FileService/DocumentService/WorkspaceService/E07/F08/F11注册由原owner交接修改；文件正文、保存/授权、Build/SystemGraph、分配账本不复制，根依赖/套件注册由集成owner负责。

**上下文分支:** E21的本仓库只读声明图使用static上下文，固定真实source/document/parser manifest，无芯片target/嵌入式环境/compile database仍可完成分类与声明边。compiled分支必须核对target/environment/compile database，缺项拒绝，不能将static边提升为verified。

**输入→输出:** FileClassification/Rule保留primary、roles、origin、sensitivity、editPolicy及规则理由；FileGraphSnapshot绑定project/worktree/root/source、文档版本和static/compiled上下文、解析器与覆盖；compiled另绑定target/environment/compile DB及所消费LSP/Build/SystemGraph摘要。边种类include/import/build/generates/configures/links/runtime/data/ref，保存版本/解析器/证据/条件与unknown。FileContextPack给有预算、可追溯来源选择；OwnershipManifest仅为逐文件互斥写范围建议，不能替代原授权/派单。

- [ ] 1. 登记engineering-E21及运行时Schema，建立所有类别、交叉角色、unknown、用户覆盖、ignore/强制敏感、大小写/硬链接/根外联接点、LFS与二进制夹具；记录固定预期分类/原因和读取计数。创建本仓库只读实例清单，固定实际csproj/props/ignore版本，不扫描用户配置；真实Core/Windows/Worker/App声明关系与“未分析动态依赖”分别记录。
- [ ] 2. 在E01现有文件/Document读取上实现分类优先级及规则预览/CAS；访问/敏感边界先于正文解析，人工primary覆盖不解除generated/vendor/evidence只读或secret排除。严格处理字符编码/物理身份/别名，重用SourceInputMaterialization，不把pointer当payload，不自动fetch/smudge；缺证据保留unknown，规则冲突不按扫描顺序吞掉。
- [ ] 3. 复用E07 compile database/clangd与E03实际depfile、链接输入/生成manifest构图，增加受控静态include/import/ProjectReference/配置/资源解析。每边绑定解析器版本/输入范围/context/condition与certainty，generates/configures方向单独定义；动态表达式、未装包、权限排除各显式标记。用进程/网络计数证明建图不运行MSBuild/CMake/SCons/build.rs/npm/script/hook，不以解析声明替代实际构建消费证明。
- [ ] 4. 实现不可变图分区与有界分页、覆盖清单和原子发布；订阅原根/文档/构建/工具事件并按source/root/context使旧代失效。注入改名/仅大小写改名/删除/分支target切换/rebind/观察overflow/迟到结果，核对旧图历史可查而当前图不被旧事件覆盖。删除保留受控tombstone/hash引用，不缓存被撤权秘密正文，旧索引恢复先重核权限。
- [ ] 5. 实现typed边方向影响查询、模块允许/禁止/接口/循环规则及unknown覆盖报告；真实双target宏夹具不混边，合法include环不误判非法构建DAG。E18/E19可用后绑定确切SystemGraph组件，不将同名文件/模块当同版本；不同compile DB/LSP/Build/SystemGraph摘要返回stale或partial并给路径原因。
- [ ] 6. 实现prepareContextPack：冻结seed/required/边类型/depth与原图，在过滤权限/敏感/适用版本后稳定选取；默认排除已移出的签到/机场运营/泛AI教程，旧索引命中或关系邻居不能重新带入，相关Agent开发资料只按明确选择及当前授权加入。按条数/实际bytes/token预算留完整项与trace，required超预算/缺payload拒绝，不静默截掉。disk/dirty-buffer显式选择，二进制作为有界引用；接F08同一ContextSnapshot/消息manifest，派发前核对当前根/内容/撤权与Egress，零跨项目正文/隐藏路径泄漏。S08/S17就绪再接带版本的可选资料/记忆，不反向阻塞基本分类。
- [ ] 7. 实现OwnershipManifest建议，逐文件列write/read/shared-owner/interface交接，新文件冻结父身份/expectedAbsent；按真实路径别名/分配revision检查两个Agent竞争。共享contracts/lockfile/Host/注册由原owner保留；proposal不授予写权。S10就绪后经原delegateTask/分配接口接纳，变化重预览，文件变更仍走原ChangeSet/CAS，禁止另建owner账本或为闭包扩选所有依赖。
- [ ] 8. 注册project.files /files的list/inspect/dependencies/impact/pack/rules/ownership，按专项§7同版Schema/flags/normalization/actionPolicies/help；只读actions零执行，pack/ownership仅preview，rules外层预览后CAS配置。接分类徽标/原因详情、分页图/影响路径、pack预算/排除、owner冲突UI与CLI JSON；实际键鼠和同一调用结果比对，help/补全不索引秘密/启动处理器，ad-hoc脚本无法从输入变成命令。
- [ ] 9. 运行V0/V1/V2和AP30.01–.06；在本仓库完成真实分类/声明图/模块规则/影响/context/owner建议实例，另以已有实际CMake/ESP-IDF生成头构建证明生成/使用边。保存源manifest/目标/解析器/实际构建引用、unknown覆盖、每次失效/查询/pack及零未授权字节、两Agent冲突和UI/CLI轨迹。六个实际测试文件全部被发现，夹具/真实静态/实构建/SystemGraph联调分栏；未实现/外部缺能力保留开放。

**正常例:** 修改Windows共享服务后图显示声明使用者App/Worker、来源csproj与适用版本；为修复生成包含必要接口/实现/相关测试的pack，列明未解析动态路径。主Agent只给当前Agent明确文件，公共contracts交原owner，另一独立模块可并行。

**故障例:** 文档目录藏私钥不会因docs分类入上下文；旧compile DB不能解释新target；缺LFS对象不能装成已读二进制；分支/rebind后旧pack派发拒绝；两路径指向同一文件的并发allowlist冲突；未见依赖边不能报告“修改无影响”。

**验证/证据:** engineering-E21至少覆盖6个实际行为测试文件，保存真实仓库结构/声明图、分类规则优先级、依赖源定位、Build/LSP/SystemGraph版本、graph/pack摘要、预算/排除/失效trace、逐文件owner清单与系统指针记录。建图执行计数为0与实际构建证据是不同测试，不用零执行假装生成关系已实测。

**AP:** AP30.01、AP30.02、AP30.03、AP30.04、AP30.05、AP30.06；联动AP01.03/.04、AP03.04/.06、AP04.07、AP09.06、AP14.01/.02、AP16.03，不替代现有模型/硬件/迁移门禁。

**分轮/停止:** E21-A分类/身份→B图/失效/边界→C上下文/owner/UI/真实实例。缺语义解析器只对其语言显示unknown并保留已知静态边；不能静默下载工具/执行脚本或更换技术栈。未知动态依赖保持可解释限制，不承诺所有语言运行关系完全静态可知。

## E22：既有四项目接入、逐模块复用与实例验证

**主机任务取消与留存：** 原host-task实现消费接入专项§4的HostTaskResult.executionSettlement与cleanup对象。Host核实进程树/端口/写者排空且终态持久后可settled，静态隔离目录交原pin/容量/清理流程；retained或cleanup-required不冒充活动未知，也不抹掉清理失败。E22-B原suite加入kkicad变异副本取消并保留、清理被拒绝但执行已停、仍存活写者必须pending三例，核对claim、未用预留与实际留存字节；AP31.03/.06、AP13.06，不新建清理服务。

**dependsOn:** F13、E01、E02、E21。

E22-A可作为明确独立子步骤在F13/E01通过后先交付：仅含步骤1/2/3中的原目录有界盘点、选中引用、E01原子首建/复用及重启可打开；使用本包`inventory/plan/attach`测试，owner文件限该轮明确的盘点/注册与对应UI/CLI只读接入文件。不得调用尚未实现的E21关系/ContextPack、E02变更应用、host-task执行或知识摄取；候选可以待处理显示，不能伪称能力已复用。A的证据只释放这些接口，E22整包仍等待本头全部前置及B/C/D实例。

**条件分支/前置设计:** Python/宿主C/Node/出版由本包补BuildService.hostTasks子接口，复用E03执行原语及Host，不要求六类MCU adapter全部完成；固件构建按E03及已完成E04/E05/E06中实际调用的adapter推进。文档摄取/检索分别衔接S07/S08，真实模型问答等S04授权来源，硬件设计等E17对应格式，实板/仪器另等E10–E14实际能力。依赖安装/公开分发复用S12，配置或账号迁移按S15的具体输入/预览能力，不把整个S16设为前置。可先做只读盘点和接口设计；E01就绪后交付有限范围的注册引用，但整包完成仍需硬前置与所有正式子场景，不能以部分阶段标E22完成。

**必读:** [四项目接入专项](../specs/2026-12-05-local-project-integration.md)§1–7；工程生命周期的ProjectRootBinding/WorktreePlan/ChangeSet；文件依赖专项的分类、来源和上下文边界；公共CommandEnvelope/Journal/Artifact；本地`artifacts/chipdeck-project-inventory-20261205/`各盘点。盘点是2026-12-05的有界静态证据，执行前重核当前目录与选中内容，不把旧报告当永久授权或现成功能。

**拟改文件:** `packages/contracts/src/{project-integration,host-task}.ts`；`packages/workspace-service/src/projects/integration/{inventory,plan,attach,capabilities,validation,exchange}.ts`；`packages/embedded-tools/src/build/host-tasks/{profiles,plan,service,outputs}.ts`、`host-tasks/adapters/{python-analysis,host-c,node-check,document-build}.ts`；`apps/desktop/src/features/projects/integration/{ProjectIntegrationWizard,InventoryDetails,IntegrationPreview,CapabilityCandidates,ValidationResults,HostTaskPanel,IntegrationExchange}.tsx`；`apps/cli/src/commands/{project-integrate,project-task}.ts`；`tests/platform/project-integration/{inventory,plan,attach,dirty-isolation,capabilities,relationships,distribution,commands,instances,host-task}.test.ts`及已许可匿名fixtures。复用WorkspaceService工程子接口、BuildService、FileService、CommandRegistry与Journal；共享Schema/命令注册/测试清单交原owner，不新建权限、操作或工程归属账本，不修改平台固定Pi/Node栈。

**输入→输出:** LocalProjectInventoryRequest以当前readScopeRef读目录，不要求先有ProjectId；LocalProjectInventory区分new-root与existing-binding及物理根/Git/index/dirty/覆盖证据。ProjectIntegrationRequest→ProjectIntegrationPlan→外层CommandPreview/CommandEnvelope原子首建或复用绑定，返回ProjectIntegrationReceipt；每成员独立ProjectId/worktreeId/rootRevision/权限。HostTaskRequest→HostTaskPlan→BuildService.hostTasks.runHostTask返回原操作与HostTaskResult，不伪造MCU target。ProjectIntegrationExportRequest→ProjectIntegrationExportPlan只导出可披露元数据；ProjectIntegrationManifestRequest只读解析后显式路径映射、新scan/attach。CapabilityAdoptionCandidate沿专项四模式逐项记录来源/许可/接口/验证，不把登记显示为已移植。

- [ ] 1. 登记engineering-E22与十个测试文件，冻结双端Schema和共享owner；以专项四个真实目录建立类型/子项目清单，另外准备全新未注册根、根非Git、集合、多worktree、同remote不同根、离线根、unknown与不完整项目夹具。STM32的47项子清单固定mcu/路径基准，声明目录存在与实际可构建分开，不根据目录名推断官方身份。
- [ ] 2. 实现FileService上的有界只读scan：readScopeRef沿现有权限服务明确核发/复用，不借新ProjectId解读根；按深度/项数/字节/时限读取，排除凭据/会话/缓存/生成物和根外联接点，验证逐子根物理身份及new/existing判别。超限给partial/coverage及绑定累计预算的续扫，取消停止后续读取。记录证据而不运行AGENTS命令、Python导入、MSBuild/CMake/npm配置、Git hook、网页或网络请求；用读取/进程/网络计数证明无隐式执行，选中根以外零正文读取。
- [ ] 3. 实现候选选择与工程组preview：new-root冻结proposed ProjectId/worktreeId，在attach事务调用E01首建root/source revision=1；existing-binding核对版本后复用，不重置历史。同dataRoot注册、组成员、回执原子提交，双客户端争同根拒绝过期计划，别名碰撞/离线/撤权零部分注册。预览不注册、不创建Git worktree、不移动或改写原目录；同OperationId幂等。注入提交前后取消、崩溃及ACK丢失，重启后新根真实可打开，已提交不伪称取消撤销。
- [ ] 4. 实现专项§4.1的BuildService.hostTasks：固定profile/环境/工具、typed请求、source manifest、argv DAG、网络/资源/容量/输出规则及原Journal；Python/host-C/Node/书籍四族逐个支持，不改六类MCU枚举或平台Pi栈。接E02隔离输入选择，保留82/60个dirty观察及实时差异；无Git源用selectedSourceManifest，kkicad变异用writable-isolated-copy并记录observed-mutation。测试缺依赖、错版本、恶意路径、源漂移、过量输出、错误/取消、浏览器或子进程残留、旧产物、ACK丢失；预览零执行/安装，运行限额真实生效，unknown claim保留，不借0/Infinity启用无界任务。
- [ ] 5. 按总 spec §1.1 核对模块候选与嵌入式工程、平台开发的关系和范围准入。相关技术资料按文件选择，核对授权与许可。external-adapter 固定入口、版本、argv、输入和输出。source-port 固定文件、权利、Diff、依赖与对照。knowledge-or-tutorial 固定来源、型号、版本和引用。许可未知保留 needs-evidence，integrated 需要实际实现与原回执。
- [ ] 6. 接E21跨工程documents/example-for/tool-for/derived-from关系及有来源跳转，关系不自动形成构建依赖或共享授权；每次上下文选择仍核project/target/root/source revision与Egress。验证BMS参数、ATtiny教程、GD32配置不能混成当前STM32确定事实；根撤权/改名/rebind使旧pack失效，解绑保留活动/unknown操作的查询、取消和证据入口，不删除源目录或他根记忆。
- [ ] 7. 注册`project.integrate /integrate`的list/inspect/scan/candidates/attach/export/import-manifest和`project.task /project-task`的inspect/run，同版Schema/actionPolicies/帮助/补全。三个domainPlanRef按专项明确kind/action；输入预览与实际`--preview-id/--preview-digest`分开，无--execute开关。接目录选择→盘点→新/已有根→关系预览→接入及host-task/候选/导出页；真实键鼠和CLI JSON一致，帮助/列表不扫盘或跑工具，query不索要其他action写权限。
- [ ] 8. 用已完成host-task profile依次验证BMS-Z虚拟4S/SOC与C99状态机/CRC/UART回放、claude来源中明确选定的Agent恢复/工具技术资料与NamiDSH隔离Node fixture、kkicad出版/来源定位/隔离变异；不默认索引整本Claude书或泛AI课程。固件另用已有adapter验证STM32完整F103 CMake与ESP-IDF子工程。固定实际版本/输入/输出及正常/错误/取消，kkicad错库引用需适配证据。Ethernet 86400秒/无限连接默认值须被拒绝或归一为明确有限新预览，不实际启动长测；真实端点分支另核授权。缺工具分支保持受阻，教程/host/固定读数不关闭EDA/烧录/测量。
- [ ] 9. 实现专项§6.1工程组导出及重导入：冻结组revision/成员/可披露元数据、默认省略路径、受控目的地/覆盖前态/容量，复用Artifact导出及原操作取消/恢复。import-manifest只读解析≤1MiB schema，显式成员→当前路径/readScopeRef映射后才新scan/attach；旧ID/批准/环境不恢复。验证错schema/越界映射/重复成员/隐藏路径/覆写冲突/导出中断/权限撤回及实际重开，公开fixture逐文件核许可，默认包排除原文/私有设计/秘密。许可不符只阻相关复制/发行，不把本地引用一并禁用。
- [ ] 10. 运行V0/V1/V2及AP31.01–.06，保存每个项目/子工程的基线、选中源、环境、真实命令/退出码、回执、产物hash、故障与UI/CLI轨迹；重新打开平台引用和导出证据核对关系/权限/来源。报告分别列平台功能是否可用、真实工程是否运行、fixture/host/仿真/实板/仪器证据及剩余缺项，四项目逐项有实例才能关闭AP31.06，目录可见或旧盘点不能代替执行验证。

**正常例:** 四个指定目录保持原位，用户先选择一个真实子工程接入，后续按需要追加组成员；STM32选中dirty快照在隔离环境构建，kkicad在隔离输出中生成可追溯报告，各自版本、来源与权限独立。一个获许可的分析或文档能力通过既有工具服务接入平台，并有相同输入对照和失败/取消证据。

**故障例:** 根非Git不伪造HEAD；同一remote不吞并两个实际工作树；attach中途崩溃不留下“全部导入”假状态；原稿变异、缺SDK、错误芯片/宏、引用错库、来源撤权、断网CDN或未明许可分别给可定位结果。教程固定读数不是真实采集，知识引用或软件fixture不冒充硬件联调通过。

**验证/证据:** inventory/plan/attach/dirty-isolation/capabilities/relationships/distribution/commands/instances/host-task十套均被发现，至少包含无隐式执行、范围/限额/续扫、全新根首建/重启、别名/过期根、事务取消/幂等崩溃、dirty保留、四族host-task错误/取消/原进程树、跨根撤权、脱敏导出/显式重映射、真实UI及四来源选中实例。增加混合书库反例：泛AI课程不进默认候选/ContextPack，获授权的相关Agent技术文件可选，源目录保留；核对直连模型和必要 HTTP/SOCKS 出站设置可用。New API/CCS 管理、迁移与反代均无可执行入口。现有十套承接，不新增AP组或任务包。`artifacts/chipdeck-project-inventory-20261205/`只提供静态基线；实际运行独立run manifest，不覆盖旧报告或把计划写成已测。

**AP:** AP31.01、AP31.02、AP31.03、AP31.04、AP31.05、AP31.06；实际构建/资料/模型/硬件/迁移继续满足对应已有AP，不能用AP31覆盖其尚未完成的验证。

**分轮/停止:** E22-A只读盘点→全新根E01首建/已有根复用且重启可打开；B先交host-task及错误/取消，再逐个真实主机/文档与已有原生固件实例；C每轮一个获许可候选接原接口并对照验证；D四工程证据及实际导出→显式映射→新scan/attach闭环。每轮可只完成一个子工程/候选，不要求一次吞所有目录；B/C按具体依赖推进，不反向等待S16或六类MCU全部完成。A完成不等于E22完成，所有尚缺profile/工具/许可/设备明列。缺模型或硬件只阻相应分支；禁止静默安装、执行来源脚本或以模拟结果关闭真实工程/设备要求。

## E23：FPGA 工程、仿真、实现与设备证据

**dependsOn:** F13、E01、E02、E03、E21。

**条件分支:** 独立FPGA仿真由原SimulationService的领域adapter实现，不要求E08/E09 MCU引擎全完成；先由原owner交接E08共用服务/Host生命周期及原套件的可调用证据。下载/片上调试只等待本轮实际Device/Debug/Host claim契约及FPGA adapter，不依赖E12整包；共用Debug沿E12已定义的初始子步骤、设备占用沿E10实际公共接口交接，不用stub冒充就绪。硬件测量/资源流按所需E10/E13能力接入，联合MCU/Linux诊断按E20相应子交付接入。S09/S10/S17评测/协作/经验接入按实际接口交接，缺外部工具、许可或设备只阻相应分支。

**必读:** [FPGA/PLC专项](../specs/2026-12-05-fpga-plc-engineering.md)§1–5/7–8；公共§10/11/23；工程ChangeSet/ValidationPlan/证据适用性；专项BuildPlan/诊断映射/仿真证据；文件上下文权限与依赖；数据容量/保留；UI领域工作流与证据显示。开源工具链候选（openFPGALoader、cocotb、VUnit、slang、svls、Verible、Surfer）见[开源参考记录](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)，候选不等于已验证工具，支持矩阵仍按实测登记。

**拟改文件:** 新增`packages/contracts/src/fpga.ts`；`packages/embedded-tools/src/fpga/{profile,graph,plans,implementation,reports,timing,cdc,resources,evidence,engineering-pack}.ts`、`fpga/adapters/`；`packages/workspace-service/src/projects/fpga.ts`；`packages/embedded-tools/src/simulation/fpga/{plan,runner,assertions,waveform}.ts`；`packages/embedded-tools/src/devices/fpga/{deployment,identity,recovery}.ts`、`packages/embedded-tools/src/debug/fpga/{probe-map,capture}.ts`；`apps/desktop/src/features/fpga/{ProjectPanel,SimulationPanel,ImplementationPanel,TimingResourcesPanel,DevicePanel}.tsx`、`apps/cli/src/commands/fpga.ts`；`tests/platform/fpga/{profile,changes-context,simulation,implementation,timing-cdc,programming,capture,workflow}.test.ts`及`tests/platform/engineering/E23.test.ts`。路径为拟实现；若既有同职责目录存在则扩展。共享Build/Simulation/Device/Debug合同、原registry/Host/锁文件由原owner集成，新domain schema不改写旧六类MCU枚举。

**输入→输出:** FpgaProjectProfile、DomainSimulationPlan的fpga分支、FpgaImplementationPlan/Result及DeviceDeploymentPlan.fpga严格沿专项§2运行时Schema；EnvironmentProfile消费E03原owner发布的domain=fpga语言/方言/产物能力合同，CPLD由精确目标身份区分，不改旧MCU枚举；源/约束/IP/testbench、part/package/speed、工具/许可/策略/seed和证据方法全部冻结。原BuildResult/Artifact/ValidationEvidence与设备回执分别归原owner；时序/CDC/资源与板上采集不是同一种passed。

- [ ] 1. 登记engineering-E23及八个行为文件，冻结版本化domain合同/错误/adapter能力与候选矩阵；建立合法匿名RTL/testbench/约束/IP、多个part/速度等级、厂商格式/中文路径与错误夹具。按专项§1.1–1.5登记主流厂商/国产候选、fabric/SoC/软核、HDL及每项操作的精确工具/许可/器件/环境/证据；未知版本、同系列不同part、缺许可分别拒绝或受阻，不从候选文档写verified。
- [ ] 2. 实现有界只读profile/图、E21分类/ContextPack及E02编辑/恢复；不执行工程Tcl/hook。覆盖module/entity/testbench/约束/IP依赖、黑盒/动态unknown、两worktree同名top、dirty/外部编辑、旧constraint/source失效与二进制IP保真。RTL、约束或testbench修复都走原ChangeSet。
- [ ] 3. 由延迟/通信/复位恢复需求生成原ValidationPlan的可审阅测试映射，固定阈值/单位/刺激/必需断言及simulation/HIL缺项；接实际仿真引擎elaboration→run，冻结seed/timescale/reset/时钟，保存断言计数和波形。X/Z、零断言、超时、工具缺失、仿真模型与器件不匹配、取消/崩溃均留真实状态，不暗连设备。
- [ ] 4. 先消费E03已交接的新精确EnvironmentProfile/BuildPlan合同及其domain=fpga分支，再接BuildService实际厂商adapter；VHDL/SystemVerilog、bitstream/timing/CDC/probe-map能力不得伪标为c-cpp或ELF/BIN。合同正反例包含跨域language/artifact、缺方言和错目标域，未知新schema零进程。固定RTL/约束/IP/工具/许可及输入保护，运行综合→布局布线→报告→bitstream的DAG；生成输入按原阶段封存。工具/许可缺失明确受阻，失败后旧产物不认新结果，构建/clean零隐式program/联网或全局环境修改；保存真实成功、错误和取消实例。
- [ ] 5. 实现时序/CDC/RDC/资源报告解析与要求核对：每时钟/角/路径的单位、slack、约束覆盖、异步域和waiver出处、逻辑/存储/时钟资源预算绑定本次实现。负裕量、未约束必要路径、未解决必需CDC规则或资源超限不能被exit0掩盖；解析覆盖不足/工具缺能力标unknown，诊断只定位准确封存源码/网表。
- [ ] 6. 接DeviceService FPGA下载，预览bitstream/精确目标/chain代际、volatile或持久目标及输出影响；原Host取得完整lease-set并持久子操作。真实器件下载/验证，注入错part、chain变化、ACK丢失/断连及取消；未知不重烧/复位/释放占用，不凭JTAG序号猜设备。人工核对与新恢复计划可达。
- [ ] 7. 消费公共DebugSession.subject的programmable-logic分支并协商新精确合同，旧CPU历史字节保留；无CPU的FPGA capture合法且不要求ELF/firmware，cpu-firmware分支仍严格核符号。targetKind实板/仿真与subject分开核验，不可用programmable-logic绕过DUT/lease代际。接DebugService片上采集，固定实际bitstream/probe map、位宽/时钟域、深度/触发及arm/capture回执；换bitstream/探针配置拒绝旧命令，掉线/截断/取消保留原始数据和未知状态。至少一台明确支持FPGA完成真实采集，仿真VCD独立标simulation；按所声明协议实现解码/错误帧/超时/隔离回放，回放零现场输出。
- [ ] 8. 注册engineering.fpga /fpga与专项action矩阵、typed参数/权限/help，接画像→Diff→仿真→实现/时序→独立下载→采集→故障定位→新subject复验。保存真实键鼠/CLI同回执、跨目标代码/配置/日志/波形关联与时钟误差；缺联合目标时该分支开放。导出/重导入工程包，含工具/器件/接线/实例/测试/许可/限制，导入零执行/安装/连接；经验仅经原S17确认。运行V0/V1/V2，AP32逐项及A–D支持矩阵交S16。

**正常例:** 固定RTL/testbench复现复位后跨域丢事件，经ChangeSet修复后仿真与实际实现/CDC/时序满足冻结要求，明确下载当前bitstream并以匹配probe map采集；与已验证MCU/Linux日志按有界时钟误差关联，报告精确范围和未测项。

**故障例:** 仿真通过但实现负slack不能通过；黑盒IP或CDC未覆盖不能推断安全；旧bitstream/同型号错器件/旧probe map拒绝，下载ACK丢失不自动重烧。删testbench断言或放宽时钟约束保留原失败并走独立变更核对。

**验证/证据:** engineering-E23八文件全部实际发现；保存A–D每阶段源码/约束/IP/目标/工具/许可、计划/方法/原始输出/波形/报告、真实设备/chain/代际与回执。AP32.08含需求映射、协议四能力、至少一次跨目标故障关联和工程包重导入；实际仿真、厂商实现、real-device分别有证据，不把夹具数充作支持矩阵。

**AP:** AP32.01、AP32.02、AP32.03、AP32.04、AP32.05、AP32.06、AP32.07、AP32.08；共用AP03.05、AP04.07、AP16.03、AP25.04与既有资源/权限责任。

**分轮/停止:** E23-A画像/编辑/依赖→B离线仿真→C真实厂商实现/报告→D指定器件下载/片上采集及联合诊断。A/B可独立交接，整包仍需C/D及八项真实必需分支；缺许可/设备不安装或用fixture代过。当前平台批次不因新增包自动前跳，支持范围按实际矩阵公布。

## E24：PLC 工程、逻辑仿真、监控与受控部署

**dependsOn:** F13、E01、E02、E03、E21。

**条件分支:** 原SimulationService接PLC虚拟运行时，不把控制器塞入MCU仿真profile；原owner先交E08共用服务/Host生命周期的可调用接口与用例证据，不等所有MCU引擎。设备通信/监控/部署按实际DeviceService/Host及E10所需传输能力交接，不依赖E12整包；联合诊断/HIL分别等E20及实际E10/E13子能力，未就绪只阻联合/物理分支，不用schema/stub代实际服务。S09/S10/S17在其接口和本轮领域能力就绪后联调，无反向基础依赖。

**必读:** [FPGA/PLC专项](../specs/2026-12-05-fpga-plc-engineering.md)§1–4/6–8；公共§10/11/23与设备代际/claim/副作用未知；工程ChangeSet/ValidationPlan；E03输入/诊断合同；文件上下文与数据容量；UI部署/变量状态和安全边界。开源工具链候选（OpenPLC Runtime v4与matiec、node-opcua、pymodbus、tshark；OpenPLC v3已停止维护）见[开源参考记录](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)。

**拟改文件:** 新增`packages/contracts/src/plc.ts`；`packages/embedded-tools/src/plc/{profile,graph,io-mapping,logic,compile,scan-cycle,evidence,engineering-pack}.ts`、`plc/adapters/`；`packages/workspace-service/src/projects/plc.ts`；`packages/embedded-tools/src/simulation/plc/{plan,runner,stimuli,assertions}.ts`；`packages/embedded-tools/src/devices/plc/{identity,monitor,deploy-plan,deployment,recovery}.ts`；`apps/desktop/src/features/plc/{ProjectPanel,IoMappingPanel,LogicReview,SimulationPanel,VariableMonitor,DeploymentPreview}.tsx`、`apps/cli/src/commands/plc.ts`；`tests/platform/plc/{profile,io-logic,simulation,compile,monitor,deployment,online-boundaries,workflow}.test.ts`及`tests/platform/engineering/E24.test.ts`。共享服务/Host/registry/schema版本/根锁文件交原owner，禁止另起PLC权限、任务或设备账本；新路径须先核对已有职责。

**输入→输出:** PlcProjectProfile、DomainSimulationPlan.plc、PlcCompilePlan/Result、DeviceDeploymentPlan.plc及有界只读监控计划沿专项Schema；EnvironmentProfile消费E03原owner发布的domain=plc语言/方言与vendor-program/symbol-map能力合同，不冒充MCU环境；POU/任务/语言/库/I/O、controller/firmware、源/符号/程序及retained布局独立冻结。编译/仿真/设备部署/变量质量和现场安全核对分别留证，不由软件passed生成设备安全结论。

- [ ] 1. 登记engineering-E24与八个行为文件，按专项§1.1–1.5冻结主流及国产候选生态、语言/方言/格式/工具/许可/控制器/firmware/runtime/协议的逐操作矩阵和versioned schema；建立文本及只读厂商二进制、设备树、POU/任务、库、I/O/retained夹具。厂商兼容声明、PLCopen交换格式与实际可逆编辑分别验证；未知版本不执行，未知格式不执行导入脚本或重写二进制。
- [ ] 2. 实现profile/依赖、I/O方向/类型/地址/单位/扫描关系及E21上下文，检测重叠/错位宽/错符号/不明接线；ST/LD/FBD/SFC逐语言声明读/编辑/编译能力。图形逻辑只用已验证可逆格式导入导出；所有逻辑/映射修改沿E02 ChangeSet，测试dirty冲突/部分恢复/旧计划失效，安全程序边界未知不得自动在线修改。
- [ ] 3. 将延迟/通信/故障恢复需求映射到原ValidationPlan的初态/输入序列/周期/阈值/断言及可审阅预期。运行实际PLC仿真引擎，冻结任务顺序、定时器/计数器、边沿/类型溢出、retained初值和看门狗；输出/互锁仅模拟语义证据，接收端证明零物理写入。零测试/超时/缺引擎/取消/重启不伪passed。
- [ ] 4. 先消费E03已交接的domain=plc EnvironmentProfile及原BuildPlan新精确合同，再接原BuildService真实厂商编译adapter；覆盖ST/LD/FBD/SFC各自方言/版本、vendor-program/symbol-map能力及跨域语言/产物拒绝，不把PLC编译标成c-cpp/BIN。固定控制器/firmware/库/I/O/程序/符号/产物及输入证明；官方工具调用和许可依据逐版本记录。覆盖真实成功、错误POU/库/设备配置、缺许可、失败残留旧包、进程树取消与恢复；编译不隐含下载、切RUN或安装工具。
- [ ] 5. 实现DeviceService有界只读变量监控，冻结控制器/boot generation/当前程序/符号/I/O、变量集合及频率/时长；值带时间/质量/fresh或stale。实际读取扫描周期/抖动/看门狗指标按厂商能力留证；重启/更新/断线拒绝旧符号和控制，read-clear变量按真实副作用处理，不伪作普通只读。
- [ ] 6. 实现独立deploy preview/execute：展示产物/精确目标/前程序/模式、I/O及retained布局变化、预计停机/输出影响、原现场方案/确认及恢复限制。按授权步骤stop/download/verify/模式转换，不隐含切RUN/清retained。真实测试控制器核对成功；错目标/程序/代际/配置或缺必要前态零派发，旧批准不自动改成新目标。
- [ ] 7. 在协议/命令/Agent入口拒绝无人值守online-change/force-output/safety-logic修改，仿真inject/monitor参数不能绕过；保留需人工处理状态。注入每个部署边界掉电/掉网/ACK丢失/取消，先关后续准入，当前步骤按实际取消能力查询；effect-unknown保持claim，无自动重下/复位/切RUN/回退。人工核对后新恢复计划复验目标/前像/retained/权限，旧机械运动不宣称撤销。
- [ ] 8. 注册engineering.plc /plc的typed action/权限/help及同服务UI/CLI，运行画像→逻辑/I/O审查→仿真→编译→独立部署→只读监控→故障定位/新subject复验。对声明协议分别验证解码/联调/故障/隔离回放，并与已验证MCU/Linux目标关联代码/配置/日志/波形/扫描周期及时间误差。导出/重导入工程包和需求→simulation/HIL覆盖，含控制器/接线/工具/测试/限制；零自动安装/连接/恢复旧授权，经验经原确认。V0/V1/V2及真实键鼠/CLI记录和A–D矩阵交S16。

**正常例:** 固定输入序列暴露定时/扫描边沿问题，审查I/O/任务约束后修改逻辑，新subject仿真和真实编译通过；对明确测试控制器独立预览部署，在当前程序/符号下读取变量与扫描周期，保留现场验证限制和可复用工程包。

**故障例:** PLC IP未变但控制器/程序/符号已换则旧计划拒绝；虚拟输出PASS不证明实际设备安全；下载回执丢失查询原op、不重下；force输出或安全逻辑修改请求不能转为monitor写值。无法确认retained布局/现场条件只阻部署，离线分析继续。

**验证/证据:** engineering-E24八文件实际发现，保存语言/工具/许可/控制器矩阵、POU/I/O/任务/源/产物/符号摘要、模拟刺激/断言、真实扫描/变量质量、设备前后程序/模式/回执/取消恢复。AP33.08包含可审阅需求映射、协议四能力、一次真实跨目标故障关联与工程包重导入。现场安全核对范围单列，任何软件/仿真/部署成功都不计功能安全认证。

**AP:** AP33.01、AP33.02、AP33.03、AP33.04、AP33.05、AP33.06、AP33.07、AP33.08；共用AP03.05、AP04.07、AP16.03、AP25.04及既有资源/权限责任。

**分轮/停止:** E24-A画像/I/O/逻辑编辑→B离线仿真→C真实厂商编译→D测试控制器部署/只读监控及联合诊断。每轮限定明确工具/语言/控制器，不自动扩到全部厂商或产线；整包与S16仍等八项完整证据。缺设备/许可/现场条件保持对应分支开放，无人值守在线改程序/强制输出/安全逻辑修改保持人工处理，不能以关闭功能入口掩盖已承诺受控部署范围。
