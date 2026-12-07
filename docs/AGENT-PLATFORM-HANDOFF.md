# 自有嵌入式 Agent 平台：执行交接入口

日期：2026-12-07。交接对象：后续执行Agent。用户已停止OMP，授权Codex接手全部spec的分阶段实现、验证及GitHub合并/CI。F03源码底座、F04双端协议与F05操作账本已完成；F06已验证隔离所有权、单尝试旧根接入、冻结批量、同批共享、全新根与已填充根的显式跨批次共享加入，以及受支持旧Worker在Host仍持有根锁时的账本回滚拒绝。桥接Monitor退出后，当前Host进程以共享读握住已接入账本和Monitor身份，受支持Worker与测试构建的不识别所有权文件开关都不能改写或执行；Host进程释放该锁并删除所有权文件后，恢复的schema 6会再次执行，该退出后回滚保持开放。带发行摘要的更旧发行包本轮只核对清单：公开 Release 为空；本地 CI 包 `artifacts/preview-main-2b227943` 的 distribution.json 摘要与 2026-12-04 记录一致，Worker.exe 与清单内摘要一致，源码干净。该生产构建没有测试数据根开关，入口固定使用用户 LocalAppData，所以没有启动。脏预览和当前选中包没有当作发行包，选中包未改。旧包互斥与回滚仍未验证。计划回滚已能关闭新准入，并把 RootRecoveryIntent 记为 recovery-required。held 的 resource-reservation 保持 held 并被意图引用，其他根不能重领同一工程；未结算的旧尝试不进入 rollback-commit-intent。准备进程退出后，同一 OperationId 可以只读取回原意图；另一操作和普通重开都不改权威字节、账本或根锁。意图同时按 root、物理身份和 fencing token 冻结每条 held resource-reservation，其中包括指向原 rootClaim 的 data-root 占用；改过该令牌后重读返回 OwnerRecoveryRequired，权威字节停在被改过的值。固定协调服务仍缺失，不恢复账本、不释放锁，也不进入 legacy-only。可信固定协调存储与跨SID仍缺实测环境，产品UI、实机与生产迁移尚未完成。

## 当前批次与下一步（唯一状态入口）

- 本轮spec/计划审查与PDF/OCR澄清（2026-12-07）：用户纠正本轮目标为审查计划，并确认芯片Datasheet PDF识别/OCR是刚需。总spec§7.2、S07、AP15.01–.04与UI§13已细化文本/扫描/混合页、表格/脚注/参数条件与区域引用、本地CPU离线依赖、质量门槛和取消恢复，去除“S07依赖P0已验证OCR”的错误前提；未新增包/AP、选定引擎或实现OCR。审查另有五项待修订，涉及F07/E02与F13/S16隐含环、E21静态图及Host性能的非硬件身份、MCP OAuth用途，详见`artifacts/spec-plan-review-20261207-173916/review.md`和REVIEW本轮记录；未把开放发现计作已闭合。文档检查45份/565链接/205 AP、范围/依赖99/99及本轮空白检查通过，仅为静态验证。后续先处理上述设计阻断并消费OCR细化要求，再沿下条F06交接推进；现有F03–F06实际证据和生产运行包保留，产品/管理员/跨SID/OCR质量验收未执行。

- F06 setup/bootstrap受限helper交接（2026-12-07）：新增`bootstrap provision --plan-digest <SHA-256> [--operation-id <UUID>] --accept-machine-plan`（`0a2e6ef`）。原用户交互上下文先预览冻结机器计划，要求显式同意与已接受摘要、计划reviewable且无blockers；无同意、非交互或已提权会话不观察/不落盘/不请求提权。通过后在系统临时目录CreateNew+WriteThrough写入计划并持只读句柄跨界，SHA-256复验后经一次可见UAC（ShellExecuteEx runas）调用打包`AgentLauncher.Host.exe authority apply --plan <file> --plan-digest <SHA-256> --operation-id <UUID> --accept-plan`；UAC拒绝返回`MachineProvisioningRequired`、退出11并保留操作ID；helper非零退出映射recovery-required且不重放，退出0只表示启动请求已发出，不代表authority或execution就绪。证据：`artifacts/flash-F06-bootstrap-20261207-152224/host-foundation/host-foundation-report.json`退出0、257/257、零失败/跳过、3项CLI探针（未知参数/非法操作ID/缺同意）全过、cleanup通过；顶层`gate-report.json`状态blocked系公开准入未开放的既有口径。新增5项`--provisioning-checks`为显式synthetic夹具（合成计划与helper路径，不发起真实UAC）；未执行真实提权、ProgramData、SCM或第二SID部署，F06与F12/S16保持开放。下一步由F12/S16在真实安装会话消费该入口并验证原用户上下文返回；不要重复实现已有authority serve/status或apply入口。

- F06首次apply内部编排整合（2026-12-07）：`AuthorityApply.Apply`改由`HostAuthority.ApplyFixedProvisioning`单一管线执行（`370e9c3`，并入并行Codex批次）：观察与写入前校验并复制已接受的精确计划，已有原记录只核对不重建，沿payload staging→SCM登记→handoff单次启动，阶段读取不创建/重启/repair；未知异常映射`HostCommandOutcomeUnknown`且detail不再回显异常文本，cleanup失败不掩盖原失败步骤。证据与上条同一门禁（12项first-apply用例全过）；仍为内部编排与合成故障注入，未执行真实管理员token、SCM部署或第二SID准入，authorityReady/executionAvailable仍false，F06/F07开放。

- F06首次apply编排与同操作恢复（2026-12-07）：新增`authority apply --plan <文件> --plan-digest <SHA-256> --operation-id <UUID> --accept-plan`与`authority resume --plan-digest <SHA-256> --operation-id <UUID> --accept-plan`，沿既有schema15原记录/原锁链编排payload staging→SCM创建→固定配置登记→handoff单次启动尝试，不自行请求UAC；重复apply只在固定store已present时查询原回执，resume只接受原OperationId/计划摘要并按原revision续办（rev1/2续staging、rev3/4续SCM创建与登记、rev5复核stopped固定配置后续handoff、rev6+只读查询），拒绝活写者、其他操作/计划及post-handoff记录；恢复路径不重放原创建句柄启动，改由固定服务下次SCM启动沿同一记录接管。新增stored payload复验：从固定store重开bin/target目录身份、逐文件重算FILE_ID/hash及canonical闭包，任何漂移以RecoveryRequired fail-closed。证据：pinned .NET10 SDK构建零警告/错误；`--provisioning-checks` 23/23（新增5项覆盖两阶段resume续办、活写者/异计划拒绝、payload漂移拒绝、入口校验不触机器状态），全部为显式synthetic软件夹具，与实机证据分离；完整host门禁`artifacts/flash-F06-apply-resume-20261207-144920/host-foundation/host-foundation-report.json`退出0、240/240、零失败/跳过、20项CLI探针全过、cleanup通过（顶层`gate-report.json`状态blocked，系公开准入未开放的既有口径）。未在管理员token下做真实ProgramData/SCM部署、service启动或第二SID准入，authorityReady/executionAvailable仍false，F06/F07开放。下一步按数据生命周期§4.1接setup/bootstrap受限helper和同一安装会话的原用户上下文返回；不要重复实现已存在的authority serve/status入口。

- F06命令异常出口（2026-12-07）：用户追问异常处理覆盖，已将Host Main接入单次执行的`HostCommandBoundary`，普通漏出异常固定脱敏stderr/退出5，已知OwnerRecoveryRequired/HostAuthorityUnavailable退出4；正常结果与SCM退出码保留，诊断流失败不重试，不追加stdout回执，致命异常继续抛出。专项先5项中3失败，修复后5/5；`artifacts/codex-F06-command-errors-20261207/gate-01/host-foundation-report.json`退出0、235/235、零失败/跳过、347输入一致/cleanup通过，SDK8/SDK10零警告/错误。独立子Agent仍因模型网关HTTP404无法审查，本轮未提交/推送。未接apply/resume/repair，未完成管理员服务/第二SID实测，不关闭F06/F07。下一步仍沿下述原创建句柄/原锁链实现首次apply编排及同操作核对恢复；文档新增的故障矩阵不算运行证据，不能以命令兜底代替持久恢复。

- F06 3a原创建句柄启动交接（2026-12-07）：新增`PrepareFixedCoordinatorServiceStart`，在原schema15记录flush并复读handoff-pending后，把原SCM创建句柄和sealed payload proof交给启动租约，再关闭helper写者并释放原锁。启动租约复核原OperationId/计划/nonce/store/lock/完整意图、原helper身份与管理员token、原payload及stopped SCM配置，只向原创建句柄发起一次零参数StartService；失败、结果未知和重复调用均不重放，也不把启动请求当作authority/execution ready。底层启动还绑定当前正在校验的租约，避免绕过交接直接启动。中间`artifacts/codex-F06-service-start-20261207/gate-01/host-foundation-report.json`退出0、228/228；补充直调防护与权限变化用例后的最终gate-02退出0、230/230、零失败/跳过、345输入摘要一致、cleanup通过，SDK8/SDK10编译零警告/错误；最终聚焦19/19。三次subagent尝试均被模型网关HTTP404拒绝，本轮独立复审不可用，只记录主Agent自审和实际测试；GitHub PR #30状态查询因MCP Authentication Failed受阻，未取得最新CI状态，本轮未提交/推送。仍是F06内部原语，未接生产apply/resume或UAC bootstrap，未执行真实SCM启动、管理员部署或第二SID准入；F06/F07继续开放。下一步在此原锁/原记录链上接首次apply编排及同操作恢复，再接setup/bootstrap受限helper和原用户上下文返回；不要重复实现已存在的authority serve/status入口。
- F06 3a只读计划子步骤（2026-12-07）：已接入`authority plan [--action provision|service-upgrade|repair|decommission]`及中文帮助。计划绑定实际机器GUID/调用SID、Known Folder固定位置及物理祖先/Owner-Group-DACL摘要、精确叶子不存在、固定SCM配置/状态、静态自包含payload清单/闭包、固定账户/service SID/权限与变更范围，并输出canonical计划摘要。已有目录/服务无原预置记录时要求RecoveryRequired；非provision动作因原记录链尚未实现明确blocked。真实本机固定目录absent、SCM返回1060，目标payload缺失产生EvidenceIncomplete，退出4，authorityReady/executionAvailable仍false。三个实现subagent和独立复审后，`artifacts/codex-F06-authority-plan-20261207/gate-03/host-foundation-report.json`退出0、129/129、零失败/跳过，323输入一致及清理通过；SDK8/SDK10编译零警告/错误。前两轮失败原样保留。payload夹具为显式synthetic，静态PE/闭包不证明运行或签名，来源目录观测不能替代未来apply保留身份并复制到受保护stage后的精确重验。下一步沿原HostAuthority记录/协调锁实现预置阶段与helper→service写者交接，再接真实服务及apply/status/resume；不弱化原SID/claim检查，不另建Journal。F06整包/3a部署/3b跨SID和F07仍未通过，未改机器目录、SCM、生产配置或运行包。
- F06 3a同记录预置意图与目录原语（2026-12-07）：HostAuthority原记录升级至schema 15，必需`coordinationKind=isolated|provisioning`，增加首次机器ProvisioningIntent；旧v14原字节拒绝且不自动迁移。仅允许原权限域空、尚未开始根准入且无root/resource/process/device/legacy/rollback claims的记录冻结同一机器计划。requestDigest绑定原OperationId、plan、目录/锁/authorityId/epoch及实际provisioner身份；同请求幂等，变更身份/计划拒绝；持久意图期间普通根/资源准入关闭。handoff在原记录flush+复读后写revision 2与随机nonce并释放同一原锁；helper对象永久关闭。status只读检查现存零长度原锁的实际FILE_ID/regular/single-link身份、计划摘要及稳定记录；缺锁/替换锁、v14、Open与RecoverEmpty均拒绝且不改权威字节。新增`DirectoryLease.CreateExpectedAbsent`源码原语，从保留ProgramData父句柄用leaf-only `FILE_CREATE`排他创建，创建时传入受保护SYSTEM/Admin/service SID DACL并核验native FILE_CREATED、物理身份和ACL；已有目录/文件/junction及并发失败均拒绝，创建后验证失败保留现场。生产入口固定目标目录和service SID，但尚未接入apply/CLI。本机门禁`artifacts/codex-F06-provisioning-intent-20261207/gate-04/host-foundation-report.json`退出0、147/147、零失败/跳过、327项输入、清理通过；SDK8 Windows/Worker、SDK10 Host编译零警告/错误。九项TEMP夹具明确使用当前用户作为fixture owner，只证明native创建、ACL策略、碰撞、竞争和失败留存，不证明管理员token下真实SYSTEM/Admin所有权部署。独立复审通过。仍未接SCM服务、service ProcessEvidence/同锁接管、apply/status/resume或跨SID准入；F06及F07开放。未创建本机ProgramData目录/服务或切换生产运行包。
- 固定Coordinator服务身份只读proof源码已加：工厂不接受自选服务/路径/argv，核对固定SCM配置、受保护SYSTEM/Administrators服务对象ACL、固定digest目录ImagePath、实际保留进程handle/PID/creation-time/image hash、虚拟服务SID的TokenUser+enabled group+restricted SID；在proof生命周期固定服务配置、payload目录及静态清单内文件都持只读handle且复验实际闭包/文件摘要。当前服务实际absent，所以只执行拒绝proof路径，未声称存在可接管的服务进程。proof没有接入Authority的原锁handoff，F06 deployment、管理员token、service启动及真实跨SID仍开放。`gate-05/host-foundation-report.json`退出0、149/149、零失败/跳过，329输入一致与清理通过，`authorityReady=false`且full suite关闭；新proof两项required测试确认不可由合成identity构造，并核验缺失服务时无proof/无scratch变化。此结果是isolated软件门禁，不代表机器服务部署通过。
- 固定Coordinator服务身份proof和原锁handoff源码已加：proof工厂不接受自选service/path/argv，核对固定SCM配置/受保护service对象DACL/digest ImagePath、实际保留process handle/PID/creation-time/image hash、token User+enabled group+restricted SID；manifest唯一根EXE记录与实际镜像SHA256相等，digest树全文件目录都用只读句柄固定并核ACL/身份/reparse/link及静态闭包。当前服务absent，只运行拒绝proof路径。`AcquireProvisioningHandoff`只接受真实proof证明的当前service进程，重新核对原store/lock FILE_ID、handoff OperationId/planDigest/nonce、原helper及空claims记录后，在原锁/原权威原子发布revision 3 service-owned；helper的原SID/计划/authorityId/epoch保留，准入继续关闭。普通Open/RecoverEmpty不接管。gate-07 `host-foundation-report.json`退出0、151/151、零失败/跳过，329项输入和清理通过，authorityReady=false/full suite=false；新增反例验证proof唯一清单摘要绑定，hand-off API只接受sealed proof。成功服务proof/接管仍因本机无服务没执行，管理员token、SCM安装、final provisioned回执、UAC bootstrap恢复原用户安装、apply/status/resume及真实跨SID继续开放。
- proof独立复审发现运行entrypoint摘要与唯一manifest EXE成员未直接绑定；已加入严格唯一`AgentLauncher.Host.exe`清单项摘要相等校验及重复/嵌套/错误digest反例。payload proof现在保留digest目录树中每个文件与目录的只读无写删共享句柄、核验每个ACL/物理身份/reparse/link及全closure静态摘要，生命周期复核同一批文件对象。带所述新断言的最终门禁`gate-06/host-foundation-report.json`退出0、150/150、零失败/跳过，329项输入及清理通过；无CLI/service ready发布，因机器服务absent成功path仍未实测。
- 同一`HostAuthority`上又新增专用`AcquireProvisioningHandoff`源码迁移：调用者必须是proof所绑定的实际固定服务进程；只对原服务handoff-pending intent、OperationId/planDigest/nonce/store/lock identity、原helper身份和完全空authority获取现存原锁，revision 3 current writer变为service，保留ProvisionerProcess、client SID、原AuthorityId/Epoch及请求摘要；已发布对象持有process proof并在每次record读取/写入前后重新核验，准入依旧关闭。普通Open/RecoverEmpty不接管。服务缺失意味着该success branch未运行，仍无Coordinator service host/service安装/apply/resume或跨SID根绑定；不放宽RootOwner/claim SID约束。最新门禁`gate-07/host-foundation-report.json`退出0、151/151、零失败/跳过、329输入摘要与清理通过；handoff源码独立静态复审无finding。F06整包与F07保持开放。
- 固定SCM安装纯配置契约已新增：service name/account/restricted SID/type/start/ImagePath和SYSTEM/Administrators protected DACL均固定，ImagePath digest拒绝注入；handoff顺序要求原意图flush、服务登记、helper释放原锁，SCM错误映射保留“已存在/删除中/缺失”区别。四项检查进入required门禁；独立复审确认DACL与运行时proof一致，并补足每条ACE的权限掩码/类型/标志断言。gate-09退出0，Host-native 155/155、零失败/跳过，331输入摘要对应源码、清理通过。`authorityReady=false`；当前仍只有配置描述，没有SCM mutator、service dispatcher或最终provisioned回执，apply/resume/repair及管理员/第二SID实测未完成。
- 固定SCM创建器已新增：只接受既有固定配置，要求管理员token，创建后以同一SCM handle显式设置protected DACL/Restricted SID并回读完整stopped config；不启动或自动修复已存在/删除中的服务。SYSTEM owner/group写入前用线程impersonation token暂时启用SeRestorePrivilege、检测1300并还原；已有线程impersonation在CreateService前零写入拒绝。六项fake行为进入Host门禁。最终gate-15退出0，163/163、零失败/跳过、333输入摘要与清理通过；gate-10到gate-14失败/中间通过记录保留。该writer尚未接入durable same-record stage/resume、payload staging、authority serve或最终provisioned回执；无真实SCM、管理员/SYSTEM token、service启动或第二SID证据，F06与F07仍开放。
- F06 3a同记录物化阶段内核与受保护payload stager现已接上：intent schema2只在原schema15 HostAuthority记录/原锁上单调写入payload-staging-intent、payload-staged、scm-create-intent、service-configured、handoff-pending、service-owned、provisioned；schema1只读检查，普通Open/RecoverEmpty和root/resource准入继续拒绝。payload提交需sealed retained proof，逐文件保留只读handle并复核FILE_ID/ACL/link/hash/closure；SCM登记需sealed same-created-handle proof；最后service-only方法把已证明当前服务PID/boot/image及固定配置/nonce/原记录身份写成provisioned receipt并重复查询幂等。该receipt不开放根准入或execution。gate-16退出0、Host-native179/179、零失败/skip，335 inputs一致及cleanup通过；gate报告authorityReady/fullHostSuite仍false。独立复核通过stager、SCM proof和阶段语义子范围。生产CLI/apply/status/resume/repair、authority serve dispatcher、helper→service自动启动/握手尚未接入，回执成功path尚未执行；真实管理员/SYSTEM owner/ProgramData写入、服务token/proof及第二SID未实测，F06/F07开放。
- 常用Agent工具差距与README核对（2026-12-07）：新增107–114复审，保留已覆盖功能边界；README使用GitHub原生Markdown与响应式浅/深字标。本地Edge画面在1280/390宽、浅/深主题均无横向溢出，wordmark资源加载正常；本地引用及身份源检查通过。文档/范围依赖检查45份文档560链接、205项AP及33组映射无失败，测试99/99，零跳过。仅为静态文档/品牌资源检查，不是GitHub线上Markdown渲染或ChipDeck产品验收。证据：`artifacts/agent-tools-gap-review-20261207/verification.json`。
- 常用Agent工具差距规格闭合（2026-12-07）：107–114已写入工程生命周期§3.9–3.12、公共契约§16.6–16.7、MCP配置§10.7、F07/F11/S05/S10/E01/E02/E20计划和既有AP场景；`/mcp`补login/reauthenticate/logout/discover typed actions，UI/slash/CLI共用同一计划和操作回执。S10显式依赖F07/F09/F12接口交接，E01只读规格发现、E02交付TaskMap草案，S10 TaskService就绪后才创建实际Task。AP编号未增加，设计落盘不表示运行时已实现或验收通过；PR API/PR内定位不在本轮范围。文档检查45份/561链接/205 AP引用无失败，范围与依赖测试99/99、零跳过，`git diff --check`退出0。详细记录见[实施记录](IMPLEMENTATION.md)§152；未提交或推送。
- 最近批次：规格复审编号累计114项；新增107–114常用Agent工具差距已补入既有契约、计划和AP场景，详见[对照审查](research/agent-tools-gap-review-20261207.md)。实现落点为项目spec-first（E02/E20）、会话历史分支（F07/F09/F12）、Git交付与工作树收尾（E01/E02/F11）、同文件hunk（E02/F12）、结构化提问（F04/F07/S10/F12）、MCP OAuth与目录变更（S02/S05/F09/F11）。E01只做只读规格发现，E02负责受管版本写入及TaskMap草案；S10 TaskService就绪后才创建实际Task。AP编号未增加，设计落盘不表示运行时已实现或验收通过；PR API/PR内定位不在本轮范围。101–106已补齐系统卸载入口、同操作中断/取消恢复、便携清单移除与遗留登记结算、整根受管数据擦除及离线维护闭包、机器服务退役/重新预置、同根多安装扩展授权边界。归F06 3c、S13/S16与AP02.07/AP13.09/.10/AP19.03，均待运行时实现与验收。前一规格批次闭合Target/HardwareCatalog的统一型号身份和非标本地目录、MemoryRecord.v3跨文档契约、PromptComposition request/manifest版本、可重算性能计时、真实OS图标验收，以及GitHub阶段推送与CI-success门槛。Logo导出20项已独立重复核对，尚无桌面/快捷方式/任务栏/托盘接入实测。先前批次补齐Host退出回滚恢复、Coordinator升级同ID续办及一键安装/依赖闭包契约。原189项AP保持稳定ID，新增FPGA/PLC后为33组205项；本轮不把静态规格或图像导出计作AP实际通过，F03仍仅关闭AP20源码子范围；用户移出项另列excluded，其余未验证不能计通过。55个F/S/E编号保留，54个活跃包按依赖并行，S03作为user-removed留存；详细状态与证据见下。
- 安装卸载规格验证（2026-12-07）：45份文档、561个链接、55个包、205项AP及33组映射检查通过，范围/依赖测试99/99，diff空白检查通过。证据为`artifacts/spec-install-uninstall-20261207/`。首版数据擦除按整根受管内容预览，用户工程/备份/未知文件排除；卸载后保留带运行依赖的最小维护入口，清除资料和移除维护文件均可沿同版bootstrap完成。新增规格尚待F06/S13/S16运行时实现与实机安装验证。
- 安装卸载规格阶段推送（2026-12-07）：`ac39b97`提交8份规格/验收/计划文档，`82c1ac0`补交已验证的AGENTS入口及README/DESIGN导航，已推送`merge/replacement-20261205`并进入PR #30。提交隔离副本文档检查通过、范围/依赖99/99。本次记录时GitHub gate run `47681514490`为`in_progress`，结论为`pending`；阶段CI门槛仍pending，后续先核对该commit最新状态。证据为`artifacts/spec-install-uninstall-20261207/delivery.json`。
- 后续执行记录（2026-12-07）：重新运行文档/依赖检查99/99、source/catalog独立测试19/19及产品品牌源稿导出核验。F03离线重建因固定npm缓存缺少`@anthropic-ai/sdk@0.52.0`未完成，host公开门禁因固定协调存储、跨SID与共同准入/退出回滚条件缺失保持blocked；F06未通过，不放行F07。命令与日志见[实现记录](IMPLEMENTATION.md)及`artifacts/codex-current-{source-gate-validated,host-gate-probe}/`。本记录不改变已记录的`b8d9290`/PR #30阶段推送和CI run `47671120045` success事实；本次续接没有新增推送或CI运行。
- 2026-12-07续接复核：`node scripts/check-agent-context.mjs`退出0，45份文档、561个链接、55个任务包、205项验收引用一致；合同正式suite经`node scripts/lib/platform-test.mjs --suite contracts --scope development --artifacts artifacts/codex-spec-followup-20261207/contracts`退出0，TypeScript编译、10个合同文件、合同门禁及.NET 10 Host协议135/135均通过，合同用例154/154。该命令仅验证F04 contracts suite，不代表其它登记suite通过；`git diff --check`无空白错误。PowerShell执行策略阻止包装脚本加载，已直接运行相同Node门禁入口。F03/F06阻断、F04历史`data.json`摘要兼容性缺口和Target/Board物化引用resolver缺口保持开放，本次未提交或推送。
- HardwareCatalog公共合同及物化引用校验已登记F04正式门禁：`artifacts/codex-hardware-resolver-20261207/gate-01/gate-report.json`退出0，硬件22/22、TS合同169/169、Host协议135/135。resolver核对manifest成员、完整引用/来源、mixed逐身份领域、跨快照板卡组件、user-local与canonical投影，独立复审批准。调用前提是ArtifactStore已核验不可变字节/摘要、授权及完整manifest遍历；实际WorkspaceService preview/apply接线与目录覆盖重算仍待实现。**历史兼容性缺口：**F04输入固定`packages/contracts/schemas/data.json`摘要为`c881a42a…`，当前为`66027d11…`且无可访问原始副本；原DataRootIdentity/DataTargetIdentity合同摘要保持性不能确认。新增DLL/发布ZIP/CI归档调查也未取得原字节。详情见[实现记录](IMPLEMENTATION.md)。
- F03离线重建缓存问题已解决：补齐专用缓存中的锁定包后，`artifacts/codex-source-cache-recovery-20261207/gate-report.json`退出0，基线11/11、目录8/8、真实搬移Electron SDK 1/1。新产物16,766个文件与历史通过版本逐字节一致；manifest摘要因当前根workspace lock摘要不同而变化，比较记录见同目录`rebuild-comparison.json`。此为F03源码子范围验证。后续F06前沿现为固定SCM服务安装/serve与helper→service原锁交接后的provisioned回执；F06下一轮沿数据生命周期§4.1接入受限UAC helper到bootstrap/setup，同一安装会话恢复原用户上下文后继续每用户安装。管理员隔离环境与第二SID仅阻对应部署实测。F07仍等待F06公开门禁。
- 芯舟品牌资产：浅/深主题字标和图标源稿、品牌manifest、命令帮助预览已更新；独立运行`node scripts/export-chipdeck-brand.mjs`得到19个RGBA PNG与9帧ICO，两次MuPDF/Pillow隔离导出20项均字节一致，联系表及桌面浏览器预览见`artifacts/brand-redesign-20261206/`。`node scripts/check-product-identity.mjs`验证源稿、打包PNG/ICO及hash。旧20项包资源字节存档于`artifacts/brand-redesign-20261206/previous-package-assets/`。仅为源与导出资产验证，不代表F12/S16安装器、窗口/任务栏/托盘接线通过。
- 阶段推送：规格与品牌交付由`b8d9290`提交并推送至`origin/merge/replacement-20261205`；PR #30 的GitHub Actions gate run `47671120045`已完成且success。完整门禁内旧应用测试、Omp兼容、production package与真实Terminal步骤成功；zip/release仅在main push运行，故本次按workflow条件跳过。该提交只确认规格和静态资源阶段，不关闭其要求的运行时AP。
- R0基线：F01旧包/工作树/LEG基线已复核。F02前台隔离构建WPF专项285/285，含32项原生指针断言；未复现原点击阻断，按F02的not-reproduced出口保留环境与入口证据、结束本次调查，不猜测修复、不关闭全部工具/完整旧门禁。见`artifacts/flash-F02-20261205-194135-105/foreground-verification.json`。
- 已完成F03：固定Pi源码、官方typed catalog/hydrator、两套依赖锁、离线SDK构建和搬移探针已实现。两次完整离线构建source manifest均为`edeb3d2e8c37e60538061dfd02e8ce0f21ca12851f612256d9e061317264e5be`；公开source门禁11基线+8目录+1真实Electron SDK全部通过、退出0，独立资源反例7/7。总证据`artifacts/codex-F03-takeover-20261205/completion.json`；Git独立clone后5,215固定源码字节通过。仅源码子范围完成，product入口仍拒绝缺组件。
- 已完成F04：公共contracts门禁`artifacts/codex-F04-20261205/gate-public-03/gate-report.json`退出0，TS协议147/147、门禁反例2/2、独立.NET10 Host协议135/135；严格schema/JCS/协商、事件恢复、双窗口输入失效及终端租约/写入预留结算均通过。总证据`artifacts/codex-F04-20261205/completion.json`，独立复审无剩余发现。仅协议与状态机子范围完成，真实服务发布、PTY及设备仍待后续包。
- 已完成F05：原子操作账本、批准消费/执行意图、派发前撤权及unknown保护通过公共operations门禁50/50、TypeScript检查及8份真实隔离子进程崩溃/计数证据，退出0。三项历史复审问题与新增结果写入故障已修复，最终独立复审无剩余发现；总证据`artifacts/codex-F05-resume-20261205/completion.json`。1MiB投影预留unknown/取消/核验及未决操作撤权增长；提交不确定关闭写者，重开查原结果，不自动重放。仅操作账本/隔离副作用子范围完成，物理空间预留与分段留F10。
- F05并行交付记录：`artifacts/codex-F05-resume-20261205/dispatch-F05-{capacity,authorization,review}.json`；实际执行者`/root/f05_capacity`、`/root/f05_authorization`及独立审查者`/root/f05_review`已交回，主Agent集成完成。F06已承接并完成下述身份衔接和基础层；跨SID/真实终端另行实测，不把协议夹具当产品通过。
- F05/F06身份衔接已修正：StoreBinding直接取F04 RootOwnerBinding的rootId/restoreGeneration UUID；不同owner epoch读取原操作，数字代际及旧数字账本拒绝且不改原字节。公共operations门禁`artifacts/codex-F06-resume-20261206/gate-operations-01/gate-report.json`为53/53、TypeScript检查和8份隔离子进程证据通过，独立复核批准；旧50项F05证据保留为冻结历史。
- 当前F06完成步骤1–2：三个子Agent已调查旧Job/claim并交付独立.NET10 Host、托管进程原语及测试。旧.NET8 Windows/Core单独编译后由Host引用，未升级旧框架；`host-foundation-03/host-foundation-report.json`编译与原生11/11通过，修复释放Job后仍可Resume的问题，并验证测试宿主退出后子树排空、另一树存活。总证据`artifacts/codex-F06-resume-20261206/completion.json`，派单、原始失败及最终源码/产物摘要同目录保留。
- F06本轮所有权基础已实测：`artifacts/codex-F06-authority-20261206/gate-05/host-foundation-report.json`退出0，原进程11项加所有权18项共29/29，零skip；SDK8/SDK10串行编译零警告/错误。共享协调者、物理根锁、真实PID/FILETIME/token/boot身份、受信引导的只读管道、崩溃后保留claim均已覆盖；root先刷持久intent再记authority，堵住两层发布间崩溃接管窗口。原生相对重命名与pipe回复寿命问题已修，前四轮失败及最终239输入/186产物摘要保留。两份独立复核均批准且无剩余阻断，总证据`artifacts/codex-F06-authority-20261206/completion.json`；仅批准本轮隔离子范围。
- F06新增两个隔离子范围：固定协调目录只读诊断（AP02.07）及ConPTY挂起托管启动、实际I/O、尺寸和Job排空（AP12.04）。`artifacts/omp-F06-coordination-20261206/gate-06/host-foundation-report.json`退出0、34/34、零skip；旧.NET8 `--task-stop-checks` 11/11。五项新增用例待用户复审，`task_verify`无操作员基线。固定目录未预置，公开`start`仍退出4、`authorityReady=false`。未切换生产配置、安全策略或运行包。
- F06步骤5/8b隔离实测：两个根共享同一16槽位、物理工程排他和同卷逻辑容量；根开始drain后拒绝新占用，原回执可查，另一根仍可准入。候选四例及旧记录版本拒绝断言已获用户批准；`task_verify`仍缺操作员基线。最新本机隔离检查`artifacts/omp-F06-arbitration-20261206/gate-04/host-foundation-report.json`退出0、38/38、零skip，含ConPTY单次写入计数和关闭后的零写入。
- 本机固定目录复核：直接Windows路径查询返回Win32 2。当前诊断明确报告`C:\ProgramData\ChipDeck.Coordinator.v1`为`missing`，而不是ACL拒绝；`artifacts/omp-F06-arbitration-20261206/gate-05/host-foundation-report.json`退出0、38/38，`start`仍退出4。用户已批准单次ConPTY写入计数断言；新增诊断分类断言未进入操作员基线。
- F06终端工作区：既有Journal原子核验主体与窗口、持久序号和摘要，提交后向适配器交接完整预约；原ID可查，部分/未知冻结保留到可信核验。`artifacts/omp-F06-terminal-journal/gate-04/gate-report.json`退出0、57/57、零跳过；四项候选待操作员复审。
- F06终端Host：写入、尺寸和关闭绑定原进程claim。`artifacts/omp-F06-terminal-journal/native-05/host-foundation-report.json`退出0、38/38、零跳过；隔离验证真实写入1字节、100×28、错误claim/旧窗口/旧revision/drain拒绝、定向关闭与同一祖先Job内无关进程仍存活。预约来自隔离测试，不是经生产管道从工作区传入。
- F06根级终端排空（步骤8b/8c子范围）：`artifacts/omp-F06-root-terminal-drain/gate-02/host-foundation-report.json`退出0、39/39、零跳过。目标根持久关闭准入后只停止该根终端，另一根存活；真实元数据替换失败仍执行定向停止并单列屏障错误。原生新增断言待复审，`task_verify`无操作员基线。
- F06受信终端管道隔离实测：`artifacts/omp-F06-root-terminal-drain/gate-08/host-foundation-report.json`退出0、39/39、零跳过。真实控制台收到输入但客户端未读回执；重连明确拒绝原预约，后续请求仍可结算。受管伪控制台拒绝第二棵进程树，原Job成员不变；旧`--task-stop-checks` 11/11。仅限显式绑定的同SID进程和终端，候选待复审。
- F06原生断管回查：`artifacts/omp-F06-terminal-query/gate-01/host-foundation-report.json`退出0、39/39、零跳过。实际控制台收到1字节、客户端断开未读回执后，通过`terminal.queryWrite`核对原预约；错误目标/窗口/预约拒绝，缺失或已被覆盖的证据报告`EvidenceIncomplete`，不推断零写入。仅Host同SID隔离证据，候选待复审。
- F06工作区原预约回查：`artifacts/omp-F06-workspace-reconcile/gate-02/gate-report.json`退出0、60/60、零跳过，TypeScript与8份子进程证据通过。原库重开后从提交记录重建窗口和预约；确定证据仅追加至原Journal，旧回执不改、不重发。缺证据、部分/未知结果及查询期间撤权不释放占用。此为SQLite与计数适配器证据，三个候选待复审。
- F06根级非终端进程排空：`artifacts/omp-F06-root-process-drain/gate-01/host-foundation-report.json`退出0、40/40、零跳过。实际Node父子树先挂起登记再恢复；指定根的父进程、后代及未恢复进程全部停止，同祖先Job内另一根继续运行。实际协调记录替换失败仍完成定向停止，单列`processRecordError`，保全原claim。此为已登记进程的隔离证据，候选待复审。
- F06实际工作区引导：`artifacts/omp-F06-workspace-bootstrap/gate-02/host-foundation-report.json`退出0、42/42、零跳过。Host在Job内启动固定Node，经仅该子进程继承的通道核对原root/恢复代际/claim与nonce；真实SQLite拒绝第二写者，关闭通道后可重开同库。拒绝坏入口摘要，恢复不创建缺失账本；协调记录发布失败后原字节保留、挂起进程确实排空。未发布可执行ready；新增断言待操作员复审。
- F06实际工作区断管回查：`artifacts/omp-F06-workspace-terminal/gate-01/host-foundation-report.json`退出0、43/43、零跳过；同批`operations-01`为61/61、TypeScript与8份子进程证据通过。Job内实际Node先提交原Journal预约，经受信管道写入真实ConPTY，回复丢失后只按原ID查到1字节、不变更旧回执。重提原请求未写，下一请求控制台读到不同字符，重开SQLite仍保留原证据及另一未结请求的占用。候选待操作员复审。
- F06设备夹具仲裁：`artifacts/omp-F06-device-claims/gate-01/host-foundation-report.json`退出0、44/44、零跳过。不同根共享设备/DUT与槽位、工程准入；同设备或同DUT拒绝不消费任何claim或令牌，相同集合重放返回原记录。仅验证Host解析后传入的隔离拓扑，不计真实硬件、释放或换代；候选待复审。
- F06进程资源释放：`artifacts/omp-F06-resource-settlement/gate-01/host-foundation-report.json`退出0、44/44、零跳过。原Job确认排空后和停止状态同一次提交槽位、工程释放；另一根可用更高令牌领同工程，设备/DUT仍持有。协调记录替换失败不释放原占用；隔离证据，候选待复审。
- F06根排空故障隔离：`artifacts/omp-F06-root-fault-isolation/green-01/host-foundation-report.json`退出0、44/44、零跳过。真实单根描述替换被拒时仍定向停止，其新准入保持关闭；健康根继续拿到槽位，原字节不变，显式重试方可持久化该根屏障。共享协调存储失效仍阻断所有新准入。候选待复审。
- F06原生部分写：`artifacts/omp-F06-native-partial/gate-01/host-foundation-report.json`退出0、45/45、零跳过。真实ConPTY单次接受262144字节请求的4096字节前缀，控制台观察到输入；按原预约查询同一计数，后续输入拒绝且水位不前进。候选待复审，不计生产窗口切换通过。
- F06固定权威句柄：`artifacts/omp-F06-fixed-authority-lease/gate-01/host-foundation-report.json`退出0、45/45、零跳过。共享权威入口接管原固定目录及祖先句柄，不经路径重开；本机固定目录仍`missing`，环境替代项保持原字节。仅负向验证，未触碰系统目录、ACL、旧进程或操作员策略。
- F06设备拓扑重放：`artifacts/omp-F06-device-topology/green-01/host-foundation-report.json`退出0、45/45、零跳过。原端点与DUT配对同批持久化；顺序变化返回原claim，成员不变但配对互换拒绝且原字节不变。保留`red-01`，候选待复审，仍是设备夹具。
- F06启动与排空竞态：`artifacts/omp-F06-startup-drain-race/green-01/host-foundation-report.json`退出0、45/45、零跳过。Node实际应答后若根屏障或完整排空先赢，拒绝启动确认，原Job无残留；保留`red-01`。候选待操作员复审。
- F06发现与终端管道并存：`artifacts/omp-F06-terminal-discovery/gate-01/host-foundation-report.json`退出0、45/45、零跳过。固定发现监听保持可验证，独立终端端点由原托管Node通过启动密钥验证，实际断管回查仍只读取原预约。两端点均属同一Host，不发布可执行ready。候选待复审。
- F06运行中Host崩溃隔离：`artifacts/omp-F06-host-crash/gate-01/host-foundation-report.json`退出0、46/46、零跳过。真实Host子进程跳过正常清理退出时，原Node父子树随专属Job排空，独立树仍存活；原机器/根记录保持原字节，槽位仍为`held`，重开要求核对而非自动接管。候选待复审。
- F06终端授权失效：`artifacts/omp-F06-terminal-capability/operations-01/gate-report.json`退出0、62/62（含TypeScript、8份子进程证据），`native-01/host-foundation-report.json`退出0、46/46，均零跳过。实际同机管道返回错误证明时不接收正文；已销毁的绑定拒绝再次连接。真实Node断管回查链路继续通过。
- F06工作区重启回查：`artifacts/omp-F06-workspace-restart/gate-01/host-foundation-report.json`退出0、46/46、零跳过。丢回执后原Node实际退出，另一个持有新进程claim的Node重开同一SQLite，取回原interrupted回执并按原预约从仍存活的Host核实1字节；原输入不重发，下一序号实际收到不同字符。候选待复审。
- F06工作区运行闭包：`artifacts/omp-F06-runtime-closure/gate-02/host-foundation-report.json`退出0、46/46、零跳过。按冻结清单摘要保留入口、传递模块与协议文件；依赖篡改或多出的schema在写者启动前拒绝，运行中原依赖写入被拒。隔离复制并验证，不等于生产签名/部署完成；候选待复审。
- F06同根单写者进程准入：`artifacts/omp-F06-single-workspace/green-01/host-foundation-report.json`退出0、46/46、零跳过。原Node确认前及绑定后，第二启动均在创建进程前收到`ResourceBusy`；竞争失败不改机器记录，原Job确认停止后可重开同一SQLite。保留`red-01`；未验证公开GUI/CLI冷启动或跨SID。
- F06设备代际准入：`artifacts/omp-F06-device-submission/gate-01/host-foundation-report.json`退出0、47/47、零跳过。Host核对原配对、两枚claim令牌和当前设备/DUT代际；错绑、迟到代际和排空后均不进入提交回调。仅隔离适配器边界，真实设备未操作，新增断言待复审。
- F06设备批次结算：`artifacts/omp-F06-device-settlement/gate-01/host-foundation-report.json`退出0、48/48、零跳过。设屏障后保持占用，缺项、重复或错绑的夹具证据不释放；完整原集合只释放设备/DUT，另一根可用更高令牌接手，重放旧屏障不生成关闭动作。真实设备停止与操作员复审仍未验证。
- F06空权威显式换代：`artifacts/omp-F06-empty-rollover/gate-01/host-foundation-report.json`退出0、50/50、零跳过。原进程的保留句柄确认退出、原锁与记录仍在且原字节匹配时，仅从未开始认领根的同SID权威可保留authorityId并更换epoch；实际根意图已落盘但机器claim未发布的崩溃仍拒绝。旧v8、活进程、错误证据和替换失败均不放行，不启用公开启动。
- F06终端Host崩溃保管：`artifacts/omp-F06-terminal-crash-custody/red-01/host-native-tests.stdout.log`复现脱离控制台的后代在Host退出77后仍存活；`green-01/host-foundation-report.json`退出0、51/51、零跳过。终端专属Job关闭即终止原树，父进程及独立控制台后代均退出，无关树继续运行，原根与机器记录字节不变。不代表终端持久claim已完成或已验证公开启动。
- F06协调记录丢失：`artifacts/omp-F06-missing-machine-record/red-01/host-native-tests.stdout.log`复现原锁仍在时普通重开误建空权威；`green-01/host-foundation-report.json`退出0、52/52、零跳过。只有本次新建锁才允许首次初始化；记录缺失而旧锁仍在则拒绝，原根、原锁和移出的占用记录保持字节不变，双进程冷启动仍只有一方取得权威。
- F06终端持久claim：`artifacts/omp-F06-terminal-durable-claim/red-01/host-native-tests.stdout.log`复现真实终端树已排空但机器记录无原终端claim；`green-02/host-foundation-report.json`退出0、52/52、零跳过。恢复线程前以同一进程账本持久登记原TerminalTarget、OS进程与槽位；Host崩溃保留`registered/held`，显式排空成功才提交`stopped/released`。实际替换失败时原Job仍排空、原记录不变。未发布公开终端服务。
- F06终端创建准入：`artifacts/omp-F06-terminal-prepare/gate-01/host-foundation-report.json`退出0、53/53、零跳过。Host在根准入锁内先核对原操作及资源，再挂起创建、持有ConPTY和末级Job、持久登记。根已排空、重叠代际、错操作占用或真实文件替换失败不留终端子进程、不重置占用。仍未开放公开启动。
- F06旧Worker单根停派：隔离.NET8 `--task-stop-checks` 的 `artifacts/omp-F06-legacy-fence/green-01/task-stop-results.json` 12/12、退出0；`red-01` 复现原入口没有停派操作。原`control.json`持久记录切换ID；新预约、创建及恢复授权在Monitor重启后仍拒绝，现有任务仍可查询和停止。发布失败不返回成功，当前Monitor继续停派。此证据只覆盖指定旧账本，不证明已有授权排空、所有旧根封闭或新Host可接管。
- F06旧根排空核对：`artifacts/omp-F06-legacy-drain/gate-03/legacy-cutover-results.json` 1/1，同版旧停止回归11/11。实测停派前已获授权的挂起runner仍能运行原尝试；原Job非空、持久账本不可读或切换ID/epoch不符时拒绝确认。只在指定旧根原账本无未结算项且持有的Job集合为空时确认，不移交机器执行权。
- F06停派回执复核：`artifacts/omp-F06-legacy-drain/gate-04/legacy-cutover-results.json` 1/1、退出0。账本不可读时，重复停派请求不能获得持久成功回执；当前Monitor仍拒绝新派发。恢复读取后可核对原切换ID，不重新设置屏障。
- F06 Host鉴别旧根排空：`artifacts/omp-F06-legacy-host-observation/gate-02/host-foundation-report.json` 54/54、退出0、零跳过。真实隔离Monitor以原epoch回报指定根的排空；错根、错epoch、错切换ID拒绝，同SID非原进程连接不收到请求字节，原账本不变。这是读取既有旧根证据，不是机器准入；新增原生用例与runner输入待操作员复审。
- F06旧根排空只读边界：`artifacts/omp-F06-readonly-drain/red-01/legacy-cutover-results.json`复现观察请求在回执前消费停止意图并改写账本；`green-01/`旧停止11/11、切换1/1，`host-01/host-foundation-report.json`原生54/54、零跳过、清理通过。观察不执行维护刷新；随后普通刷新仍处理原停止意图。新增回归和测试断点待操作员复审。
- F06固定记录权限复核：`artifacts/omp-F06-fixed-file-trust/green-01/host-foundation-report.json` 55/55、退出0、零跳过、清理通过。固定权威按原文件句柄核对锁与记录的所有者、独立写权限；协调者的文件继承项也不能授予修改ACL或所有者的权限。`red-01`复现继承规则漏检；实测隔离文件的错误所有者或额外写者均拒绝且原字节不变。未改固定目录，仍缺可信环境正向实测。
- F06换代原锁身份：`artifacts/omp-F06-lock-identity/red-01/host-native-tests.stdout.log`复现原进程已退出、原记录未变但同名空锁可误换代。`green-01/host-foundation-report.json` 55/55、零跳过、清理通过。v11机器记录绑定原锁文件身份；同名替换拒绝且保留现场，复位原锁后同一退出证据仍可换代。隔离开发证据，未启用生产接管。
- F06工作区终端附加：`artifacts/omp-F06-terminal-attachment/red-01/host-native-tests.stdout.log`复现真实Node接受已关闭的旧终端代际；`green-01/host-foundation-report.json` 55/55、零跳过、清理通过。Host发送附加配置前与Node应答后复核原工作区、终端实例及Job；旧代际拒绝后，同一工作区仍能附加新代际并完成原Journal回查。新增回归待操作员复审。
- F06存储只读发现：`artifacts/omp-F06-store-discovery/gate-01/host-foundation-report.json` 55/55、退出0、零跳过、清理通过。隔离存储中的描述符与预先可信的进程证据一致时，经实际管道核对后返回只读描述；错误进程摘要、空存储与不兼容版本均拒绝。不创建锁、不启动Host。固定路径仍仅验证缺失拒绝，新增断言待操作员复审。
- F06公开门禁现在可收集证据：`artifacts/omp-F06-public-evidence/gate-01/gate-report.json` 退出1、`blocked`。实际重建和隔离原生测试53/53、零跳过、清理通过；四项必需AP场景分别关联实际用例并保持待验。固定存储仍`missing`，跨SID和旧入口共同准入未证明，公开`start`退出4。历史`artifacts/omp-F06-public-frontier/gate-01/gate-report.json`保留原套件未实现失败。`task_verify plan`仍无操作员基线，未改策略。
- F06认证旧根停派回执：`artifacts/codex-F06-legacy-fence-client-20261206/review-01/host-foundation-report.json`为54/56、退出1、零跳过；新增fence和原观察均通过，两项既有固定存储ACL测试因`UnauthorizedAccessException`失败，未跳过或改成通过。真实旧Monitor保持回执连接供Host复核身份，丢回执及提交后取消保留原切换ID/epoch；fence与实际Job排空独立。旧版`legacy-regression-03/report.json`切换1/1、停止11/11均退出0；原始失败、冻结输入及复审记录位于同目录。未改变公开启动、生产配置或选中包。
- F06旧Worker共同准入的全新根子范围：`artifacts/codex-F06-spec-completion-20261206/public-green-01/host-foundation/host-foundation-report.json`退出0、62/62、零跳过，清理和源码一致性检查通过。实际同SID Monitor将单个非共享、无池本地尝试的创建/恢复/停止交原Host，保留旧Job祖先；槽位、物理工程和原进程持久关联，丢恢复回执仅回查、计数仍为1。旧账本发布失败保留占用；停止时旧账本或Host记录锁定仍排空原树，不伪报持久完成。`stop-red-01`保留61/62的停止失败反例，修复后原查询可补记恢复可写的旧账本。两项ACL夹具改为只写DACL并断言所有者不变，生产信任检查未放宽。旧版`legacy-regression-01/report.json`切换1/1、停止11/11，独立`review-02.md`通过；公开`public-green-01/gate-report.json`仍为`blocked`、退出1，不关闭F06。
- F06已填充旧根显式接入子范围：`artifacts/codex-F06-populated-root-20261206/public-green-01/host-foundation/host-foundation-report.json`退出0、69/69、零失败/跳过，源码一致性与清理通过。Host从经验证的原Monitor复制实际原Job句柄，待接入根关闭准入；原Monitor持久发布保留fence/历史/热claim/归档的schema8，原进程退出与原Job排空共同证明后才启动新桥接Monitor。实际旧预约撤销后接入、新尝试执行一次；未结尝试、旧epoch、归档身份冲突、发布失败和退役后中断均覆盖。独立审查发现大历史状态断管，`integration-03`68/69保留反例；修复后2,445,673字节历史、702条状态可分页读取，原Host回执独立查询。旧版切换1/1、停止11/11、归档12/12通过；恢复真正无参Monitor构造保持反射兼容。`review-02.md`独立批准，总证据见同目录`completion.json`。仅同SID、原旧预约已撤销及合成历史claim，不证明此前实际运行旧Agent的完整迁移或旧发行包回滚。
- F06已填充旧根冻结批量与跨批次共享拒绝子范围：`artifacts/codex-F06-drained-batch-20261206/gate-04/host-foundation-report.json`退出0、83/83、零失败/跳过，清理通过。协议v4让bootstrap/marker同时携带`Enrollment.Batch`与顶层`Batch`并顺序等值核对，v1–v3语义不变；enrollment的Batch可选但按内容比较。四例用真实旧Monitor验证：退役后schema8保留fence/历史/热claim/归档与冻结Batch；整批一次准入、乱序重放返回原记录、部分/篡改拒绝；另一根同批挂接或同物理工程请求在创建前被`ResourceBusy`拒绝且权威记录字节不变；各成员独立Job/恢复、共享工程到最后成员停止才释放、末次停止后另一根以更高令牌重领。未结成员与归档身份冲突在发布marker前拒绝，原Monitor保持唯一写者；退役后中断保留schema8并拒绝普通回退。`gate-02`79/83（fixture缺AgentId）、`gate-03`81/83（拒绝分支误期望普通回退）保留为反例，修复未删除断言。旧版.NET8切换1/1、停止11/11、归档12/12通过；公开`public-green-01/gate-report.json`仍`blocked`、退出1。`review-01.md`独立批准（无阻断；次要项：未覆盖`RequireNewAttempts`的已结算条目/留存TaskClaim两分支、64KiB理论上限），总证据见同目录`completion.json`。仅同SID、撤销预约与合成历史claim，不证明此前实际运行旧Agent迁移或旧发行包回滚。
- F06全新根冻结批量/同批共享准入：`artifacts/codex-F06-batch-shared-20261206/public-green-01/host-foundation/host-foundation-report.json`退出0、79/79、零失败/跳过，307份构建输入与当前源码一致，清理通过。Host一次提交2–16成员的槽位、物理工程及尝试记录，顺序变化重放不改原字节；每成员独立原Job和恢复状态，丢回执仅回查、执行计数均为1。共享工程直到最后一个成员确认排空才释放，未创建成员也保留占用；记录失败仍定向停止且不释放未知claim。独立审查发现通用进程可借BatchId挂接共享claim，`red-provenance-02`78/79保留反例；修复为创建前及持久链接校验均拒绝。旧.NET8隔离构建零警告/错误，切换1/1、停止11/11、归档12/12通过。实际派单`dispatch-F06-{host,worker,review}.json`及汇总在同目录保留；只报告该隔离子范围，公开门禁仍`blocked`、退出1。
- F06真实旧任务与恢复账本子范围：`artifacts/codex-F06-plan-resume-20261206/green-02/host-foundation/host-foundation-report.json`退出0、87/87、零失败/跳过，309份输入一致、清理通过。旧Worker真实执行一次并结算后接入Host；11种普通入口自然退出1且返回明确准入拒绝，三个特权操作拒绝，私有入口只证明缺引导/EOF。恢复实际v6账本的86/87反例已修：预约前精确核验接入账本，旧字节不领取Host资源；恢复准确v8后原预约成功，计数仍1。已有定向停止、发布失败与批量Job断言保留。基线PID发布竞态已改为临时文件关闭后重命名；另一次所有者夹具超时保留，原时限串行重跑通过。独立复核无阻断；仅当前Worker、同SID及隔离数据，不计旧发行包或完整根回滚通过。
- F06全新根与已填充根的显式跨批次共享加入：`artifacts/codex-F06-shared-join-20261206/public-green-01/host-foundation/host-foundation-report.json`退出0、92/92、零失败/跳过，310份输入一致、清理通过。SDK8/SDK10与Worker夹具编译均为0警告0错误。真实Monitor/Node覆盖主批次加两个附加批次：原claim与token复用、独立槽位和Job、全集合乱序重放、畸形/过期/缺失/外来/部分/容量/排空/独占/已释放拒绝且原字节不变、丢回执与旧账本发布失败保留占用、原批次停止后未创建成员仍持有、最终释放后新令牌更大；全新根与已接入根均覆盖。原生套件实测242秒，超过原180秒命令上限；`gate-01`保留当时49项已通过后被掐断的现场。测试进程改用既有300秒上限，外层包装420秒以容纳SDK构建加该上限，编译命令仍为180秒。公开`public-green-01/gate-report.json`仍`blocked`、退出1。仅同SID冻结会话，不证明旧发行包、完整回滚、跨SID、可信固定存储或公开执行。
- F06受支持旧Worker的根内回滚：`artifacts/codex-F06-rollback-20261206/gate-02/host-foundation/host-foundation-report.json`退出0、93/93、零失败/跳过，310份输入一致、清理通过。SDK8/SDK10与Worker夹具编译均为0警告0错误。真实旧任务结算并接入后，桥接Monitor被结束后，标记、根身份和owner文件可以删除，排他锁删除返回共享冲突并仍在；`control.json`换回接入前的schema 6后，受支持Worker的`monitor`和`run`均在时限内自然退出1并返回准入拒绝，权威记录字节不变，执行次数保持1。恢复接入后的原字节并排空已退出的桥后，Host仍持有该锁，普通`monitor`继续拒绝，根claim仍在记录中。`gate-01`保留既有账本发布失败用例读取`descendant.txt`时的共享冲突；读取改为最多等待2秒直到句柄关闭，原断言未放宽，该轮的回滚用例本身已通过。公开`gate-02/gate-report.json`仍`blocked`、退出1。仅同SID、门禁编译的受支持Worker，且Host进程仍活着；不证明不识别所有权文件的更旧发行包、Host退出后的回滚、跨SID、可信固定存储或公开执行。
- F06桥退出后的账本封口与Host退出后的开放回滚：`artifacts/codex-F06-rollback-seal-20261206/gate-05/host-foundation/host-foundation-report.json`退出0、94/94、零失败/跳过，311份输入一致、清理通过。SDK8/SDK10与Worker夹具编译均为0警告0错误。桥接Monitor退出后，`control.json`与`monitor-pid.json`的替换返回共享冲突且字节不变；标记、根身份和owner可以删除，排他锁不能。受支持`monitor`/`run`自然退出1并返回准入拒绝。测试构建开关`AGENT_LAUNCHER_ASSUME_UNAWARE_PACKAGE=1`只存在于`INTEGRATION_TESTS`，同时跳过所有权文件名和`HostEnrollment`检查；它在写Monitor身份时因共享冲突自然退出1，执行次数保持1。这不是带发行摘要的旧包。Host进程释放锁并删除四份所有权文件后，恢复的schema 6再次执行，执行次数变为2；固定目录仍缺失，这条退出后回滚保持开放。`gate-01`是替换断言失败，`gate-03`是94/94写完后测试进程未在300秒内退出；两处都未改成通过。公开`gate-05/gate-report.json`仍`blocked`、退出1。未占用命名管道。
- F06带发行摘要的更旧发行包：`artifacts/codex-F06-historical-package-20261206/completion.json` 状态为 `blocked`，没有启动进程。公开 Release 列表为空。`artifacts/preview-main-2b227943/distribution.json` 的 SHA-256 为 `264777A17E2DFFDEE4F46BC4AD8F88ACAE0145F55E54462570CE20D0172A1A95`，与 `artifacts/release-20261204/ci-package-verified.json` 的记录一致；`AgentLauncher.Worker.exe` 与清单内文件摘要一致。清单记录源码提交 `2b227943be6bb3da1a49df9fad5180765c7840c0`、`SourceDirty=false`，该提交仍是当前历史祖先。生产构建的 Windows 库不含 `AGENT_LAUNCHER_TEST_ROOT`，数据根是用户 LocalAppData。独立启动 `monitor`、`run`、恢复许可或 schema 回滚会写入该生产数据根，因此没有启动。`artifacts/preview` 的清单 `SourceDirty=true`；`artifacts/current-preview.json` 指向另一份 dirty 包，选中记录未改。这不是旧包互斥或可回退证明。
- F06计划回滚的准备提交：`artifacts/codex-F06-rollback-plan-20261206/gate-03/host-foundation/host-foundation-report.json`退出0、96/96、零失败/跳过，313份输入一致、清理通过。SDK8 Windows、SDK10 Host与Worker夹具编译均为0警告0错误。占用未清时关闭新准入，权威记录字节不变，claim仍为held，根锁仍在。无占用时同一OperationId把原root/restoreGeneration/物理根身份/epoch、包清单摘要`264777a17e2dffdee4f46bc4ad8f88acae0145f55e54462570ce20d0172a1a95`和schema 6账本摘要记入原权威记录，状态为`recovery-required`；重放不发布第二次结果，冲突摘要保持原字节。账本文件和根锁未改。固定目录仍`missing`，没有恢复旧schema，也没有释放屏障。`gate-01`是编译缺少类型引用，`gate-02`是运行中源码变化导致输入一致性失败；两处都未改成通过。公开`gate-03/gate-report.json`仍`blocked`、退出1。这不是旧发行包启动，也不是legacy-only释放。
- F06计划回滚的 claim 分类：`artifacts/codex-F06-recovery-intent-20261206/gate-02/host-foundation/host-foundation-report.json`退出0、97/97、零失败/跳过，313份输入一致、清理通过。SDK8 Windows 9.02秒、SDK10 Host 9.07秒、Worker夹具11.54秒，均为0警告0错误。`SharedResourceClaim.claimClass`区分`resource-reservation`与`execution`。held的槽位和工程仍为held，意图阶段是`recovery-required`，执行引用为空，另一根领取同一工程返回`ResourceBusy`。无占用时同一OperationId记下原根、包摘要`264777a17e2dffdee4f46bc4ad8f88acae0145f55e54462570ce20d0172a1a95`、schema 6原账本摘要和另一份接入摘要，重放不发布第二次结果，冲突摘要保持原字节，账本和根锁未改。未结算的旧尝试保持`held`，其尝试ID写入execution引用，阶段仍是`recovery-required`，记录中没有`rollback-commit-intent`或`legacy-only`。固定目录仍`missing`。`gate-01`是原生测试进程到达300秒上限；当时三个新用例已通过，后续旧用例未跑完，该轮未改成通过，时限未放宽。公开`gate-02/gate-report.json`仍`blocked`、退出1，`start`退出4。这不是旧发行包启动，也不是legacy-only释放。此前`rollback-plan`的`gate-03`仍只证明旧的“held占用不发布意图”行为。
- F06计划回滚的退出后重读：`artifacts/codex-F06-recovery-reread-20261206/gate-03/host-foundation/host-foundation-report.json`退出0、98/98、零失败/跳过，313份输入一致、清理通过。SDK8 Windows 6.24秒、SDK10 Host 6.28秒、Worker夹具8.50秒，均为0警告0错误。准备进程释放后，同一OperationId读回原`recovery-required`意图，权威字节、账本和根锁不变；另一操作与普通`Open`均返回`OwnerRecoveryRequired`且字节不变。空目录重读不创建权威记录。用例81毫秒。`gate-01`在原生测试写出结果前被中断，报告停在`running`。`gate-02`是98项里的重读用例失败：账本文件写在根认领之前，认领返回`OwnerRecoveryRequired`；修复后未把该轮改成通过。公开`gate-03/gate-report.json`仍`blocked`、退出1，`start`退出4。这不是`HostDirectoryService`全量恢复，也不是legacy-only或旧发行包启动。
- F06计划回滚的根占用令牌：`artifacts/codex-F06-recovery-custody-20261206/gate-01/host-foundation/host-foundation-report.json`退出0、99/99、零失败/跳过，313份输入一致、清理通过。SDK8 Windows 10.41秒、SDK10 Host 7.79秒、Worker夹具13.09秒，均为0警告0错误。准备提交把原 rootClaim 落成 held 的 data-root resource-reservation，资源身份是物理根身份，fencing token 高于同记录已有占用。意图按 root、物理身份和 fencing token 冻结每条 held reservation。data-root 令牌从 3 改成 4 后，重读返回 OwnerRecoveryRequired，权威字节停在被改过的值，账本和根锁未改，阶段仍是 recovery-required。固定目录仍 missing。公开 `gate-01/gate-report.json` 仍 blocked、退出1，start 退出4，authorityReady=false。legacy-only 释放和旧发行包启动仍未验证。
- F06下一步：根占用的物理身份与 fencing token 已有隔离证据。旧包分支保持未验证，直到出现可隔离启动、且由原清单摘要选定的更旧发行包。计划回滚的 legacy-only 释放仍要等可信固定协调服务。不要把 recovery-required 写成已回退。不要启动 `artifacts/preview-main-2b227943` 的 Worker，也不要把测试构建开关、脏预览或 Host 退出后 schema 6 再次执行写成发行包证明。测试构建开关和Host退出后schema 6再次执行的负例都不能代替发行包或把退出后回滚写成已关闭。旧.NET8隔离回归已证实`retire-for-upgrade`后可重生Monitor、已签发恢复许可可越过本地fence，故退出或单根停派不能替代共同准入。可信固定存储预置、第二SID及操作员基线仍未满足，公开门禁仍`blocked`、`start`保持退出4、`authorityReady=false`。根任务队列与服务级停止编排留F07，不因隔离证据放行其依赖。
- UI并行：沿固定ZCode参考，重构工程/目标导航、中央代码/拓扑/波形/I/O、Agent侧区与贯穿任务的证据；`docs/prototypes/chipdeck-workbench/`交互原型经独立复审修复对象/历史证据错绑、补丁内容、重复操作、窄屏入口及焦点，状态/实际控制器测试19/19通过。`npm run platform:prototype`启动本机预览；浏览器在导航前GPU进程退出，真实指针/渲染仍受阻，不计F12成品通过。品牌版本固定`0.1.0-alpha.1`；20个PNG/ICO导出资产已核对，应用/托盘/安装包集成仍待F12/S16。
- 产品主流程为工程画像→任务规划→受控执行→分层验证→故障定位→修复复验→经确认的经验沉淀。优先跨域联合诊断、需求到验收、时序/资源、协议工程及可复用适配包；固件安全生命周期与产测校准作为后续路线。MCU/Linux/FPGA/PLC共享内核，主流厂商/架构按精确工具版本和操作逐项登记支持，不以识别品牌代替已验证能力。
- 既有范围决定：杀毒/Defender中心、通用电脑清理及Clash替代已移出。后续模型范围以如下2026-12-06最新决定为准。
- 2026-12-06用户进一步确认：New API/CCS替代、管理、全量迁移/客户端接管及全部模型反代移出（user-removed），包括API proxy、Agent登录来源桥、agent-runtime桥、本机网关监听、外部客户端接线及账号池转发。ChipDeck专注Agent开发，保留自身模型直连配置（地址、凭据、模型、连接测试）、项目/角色/子Agent绑定、用量预算、MCP/skills/插件和嵌入式工程闭环；必要HTTP/SOCKS出站连接与自身工程/工作区备份恢复保留。用户已有外部网关只作为普通兼容API端点，不托管、不管理、不接管其配置。旧代码、数据、配置与历史证据保留，移出项不计通过、不阻发行、不因恢复重新激活。 权威条款见总spec§1.1；本轮入口/文档验证另列，不改F06及历史验收状态。
- 本轮模型范围退出已落实：主界面、设置、托盘及MCP/CLI的网关入口移除，直接打开明确拒绝，启动不读取或激活旧Hub配置；自身直连表单不再预填旧网关地址。原生Agent回归70/70、退出与工程工具箱WPF59/59、主WPF992/992、文档/依赖99/99，App/Worker生产编译通过；独立复核无剩余阻断。汇总见`artifacts/scope-model-direct-20261206/completion.json`与[实现记录](IMPLEMENTATION.md)。历史源码仍保留；未切换生产包、配置或既有服务，不关闭F06或全产品验收。
- 此前范围移除记录：旧WPF侧栏/窄窗口导航/直接导航、独立安全中心参数及MCP/CLI工具路由已移除或明确拒绝；.NET8生产与测试构建通过，常规WPF 216项、原生网关专项511条PASS、旧安全中心命令3例退出2。物理鼠标专项因Qoder占据前台在发送输入前受阻，未切换用户预览或生产配置。证据见`artifacts/codex-review-followup-20261205/ui-removal/report.md`。
- 除会话新指令明确调整外，后续Agent从该批次推进；复审发现落实后进入开发，不重新规划整个产品或任意跳到P4/P6。

## 最小必读与按任务加载

每轮先读仓库根AGENTS、本节和当前git status。首次接手另读[总spec的决定/架构/阶段](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)、[LEG责任表](AGENT-PLATFORM-LEGACY-GAPS.md)；随后从[验收矩阵](AGENT-PLATFORM-ACCEPTANCE.md)选择本轮ID。无需每轮全文重读全部spec、研究和实现历史。

使用Flash等执行模型时，先读[逐包执行规则](AGENT-PLATFORM-EXECUTION.md)和[强制subagent并行编排](AGENT-PLATFORM-PARALLEL.md)。主Agent按当前批次同时调度已满足依赖且文件不冲突的任务；每个子Agent只加载[F底座](superpowers/plans/2026-12-05-flash-foundation.md)、[S服务/迁移/发行](superpowers/plans/2026-12-05-flash-services-release.md)或[E工程/仿真/设备](superpowers/plans/2026-12-05-flash-engineering.md)中的一个包。每包给出前置、文件、接口/状态、步骤、正反例、验证和停止条件；完整阶段计划负责路线，任务包负责具体操作，公共/专项spec负责行为权威。

| 本轮任务 | 追加读取 | 执行计划 |
|---|---|---|
| R0/已有C#修复 | [旧模块细则](development/legacy-wpf.md)、LEG相关行、IMPLEMENTATION对应证据章节、相关旧契约 | LEG§4；使用既有门禁 |
| P0/P1协议/runtime/Host | [公共契约](superpowers/specs/2026-12-05-agent-platform-contracts.md)§1–5/10/16、[数据生命周期](superpowers/specs/2026-12-05-agent-platform-data-lifecycle.md)所有者/容量、[工程生命周期](superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)首启 | F03–F10/F13；M1仅作接口参考，变更相关身份再读其专项 |
| 后续升级/扩展接口 | 公共契约§23与本轮领域adapter定义；配置/数据仍沿原writer | F04协商/schema、F11命令、F12面板、S06插件生命周期、S12/S15升级兼容；旧端不能静默丢字段，示例不当真实支持 |
| UI/CLI/命令 | [UI规范](superpowers/specs/2026-12-05-agent-platform-ui.md)本轮页面/组件、[命令专项](superpowers/specs/2026-12-05-commands-build-simulation-performance.md)§2 | F11/F12；后续扩展按S06/S10对应依赖 |
| 品牌/图标/帮助 | [品牌规范](superpowers/specs/2026-12-05-chipdeck-brand-commands.md)、[命令手册](CHIPDECK-COMMANDS.md)、[资产预览](assets/chipdeck/preview.html) | F11/F12；源图标已生成，实际包集成待验证 |
| 跨项目/长期记忆 | [记忆专项](superpowers/specs/2026-12-05-agent-platform-memory.md)、公共Context/Egress、数据恢复 | S17/AP28；S13全域备份与遗忘联调 |
| 系统集成 | [MCU/Linux系统专项](superpowers/specs/2026-12-05-embedded-system-integration.md)对应栈、工程/构建与设备契约 | E18/E19可并行，E20系统验证；AP29 |
| 串口/网口/Wi-Fi及资源 | [资源访问专项](superpowers/specs/2026-12-05-agent-resource-access.md)、公共§6.1及UI§19 | E10-A串口/通用流、B有线TCP/UDP、C主机Wi-Fi；目标板网络配置E20，AP06各子场景独立实测 |
| 幻觉与自动review/debug | 提示词§8.1/12、工程§3.7–3.8、知识§11、模式§7、UI§4/19 | S07–S10/E02/E03与领域适配按分期接入；模型自述/多Agent共识不替代证据 |
| 资料维护/库与语言选型 | [知识维护与选型](superpowers/specs/2026-12-05-knowledge-maintenance-selection.md)、总spec§2.3 Rust边界 | S18/AP23.04–.07；现有工程版本pin不静默升级，不因语言偏好重写Pi/Host |
| 免费互联网研究 | 维护专项§10、开源参考及来源许可 | S18/AP23.08/.09；research用途与当前query/预算复验 |
| 文件依赖与上下文 | [文件依赖专项](superpowers/specs/2026-12-05-file-dependency-context.md)、工程/系统图和公共Context | E21/AP30；每subagent按任务ContextPack/allowlist加载 |
| 系统提示词打磨 | [提示词专项](superpowers/specs/2026-12-05-chipdeck-prompt-system.md)、设计资产manifest与固定评测集 | S09/AP21.05；原文模板是待接入资产，无模型效果结论 |
| P2模型/扩展/提示词 | 总spec相应模块、公共契约权限/预算/上下文、[参考记录](superpowers/specs/2026-12-05-agent-platform-references.md)所移植项目 | [完整计划](superpowers/plans/2026-12-05-pi-agent-platform-development.md)P2 |
| 模型配置/Flash策略 | [模型配置](superpowers/specs/2026-12-05-model-configuration.md)、执行规则§8 | S01/S02/S04，AP09.07–.09；真实模型能力分阶段测，不自动换账号消费 |
| P3工程/构建/仿真 | 工程生命周期编辑/恢复、命令专项§3–4、UI对应流程 | 完整计划P3/P3-B |
| P4/P5硬件/测量/知识/性能 | 总spec与公共契约相关模块、命令专项§5（性能）、UI相关页面 | 完整计划P4/P5；支持矩阵绑定实际设备/资料 |
| P6迁移/发行 | LEG、数据生命周期备份/恢复、公共CutoverPlan、对应旧迁移证据 | 完整计划P6；实际目标未知按下表收集 |
| GitHub下载/安装说明 | [发行专项](superpowers/specs/2026-12-05-github-distribution.md)、[安装指南](INSTALL.md) | S16/AP13.08–.10；截至本轮无公开Release，CI artifact不算正式安装渠道 |
| 四项目接入/能力复用 | [接入专项](superpowers/specs/2026-12-05-local-project-integration.md)、本地inventory证据 | E22/AP31，先目录/子工程引用，再主机/构建实例与逐模块复用；分轮A–D |
| 工作模式与执行方式 | [模式专项](superpowers/specs/2026-12-05-agent-modes.md)、提示词/TaskRunTree/模型绑定 | F09/F12先问答/规划/开发，S10完整模式；专业操作仍等相应E/S能力 |

复审记录用于解释已纳入契约的修订，不是另一份独立任务清单。[文档导航](README.md)区分当前/旧模块/历史材料；[IMPLEMENTATION](IMPLEMENTATION.md)只按日期或功能词定位相关段落。[原功能补齐清单](product-completion-20261205.md)按LEG追溯，不能从历史未勾选项另起主线。

## 用户已确认的方向

- 基于 Pi **源码/Agent框架二次开发自有产品**，不是增加一个外部 pi CLI 启动按钮。
- 面向嵌入式，STM32 和 ESP32 都需要；先通用底座。允许重新梳理架构、重建 UI。
- Windows 优先，边界预留 macOS/Linux；UI要精美，参考ZCode，功能要全。
- 用户要求未来可升级、可增加功能；接口版本、能力协商、插件生命周期、配置保真/迁移/回退和同版开发说明为正式设计，复用原服务边界。内置adapter不等待插件中心，新增外部贡献不绕过权限或原任务账本。
- 模型接入仅服务ChipDeck自身：直连兼容API，明确地址、凭据、模型与参数；不提供模型反代或其他Agent授权来源接入。
- 历史Magpie模型桥研究保留追溯，已移出当前开发/默认上下文；不再派发来源发现、跨Agent认证、网关监听和外部客户端接线。
- 用户要求代码写完自动code review/debug：在原授权和有限预算内执行验证→独立审查→按证据复现/修复→新subject重验，真实失败保留，不改测试标准凑绿。
- 用户要求模型使用串口流、网口和Wi-Fi；资源目录/读写/配置/外发、独占/背压/触发/取消恢复统一定义。主机Wi-Fi、无线承载和目标板配置分开验；其他候选适配器只按真实支持登记。
- MCP、skills、插件、完整知识库、系统提示词、芯片资料、Debug、测量/时钟/I²C等都是正式范围。
- 斜杠命令统一UI/CLI/插件入口；编译覆盖六类适配器并分开声明能力；无板仿真和性能优化有独立证据，不能替代实机测量。
- UI要支持完整工程操作、调试/波形/仿真/性能可视化和跨面板定位，按实际指针、键盘、中文输入法和压力场景验收；不能用静态图证明可用。
- 交互品质以商业软件为目标：共享组件状态、拖拽、表单/草稿、焦点/快捷键、滚动/通知/动效均需细化；关键操作零阻断是发布门槛，逐项保留实际包证据。
- 用户明确应用UI、图形安装包及命令行安装器都达到上述品质。独立Windows x64自包含bootstrap无需预装ChipDeck或开发运行时，支持有帮助/进度/取消恢复的交互及无TTY安装；安装/升级/卸载共用原事务和信任边界，详见发行专项。F12负责应用及共享设计，S16交付图形/命令行安装与真实干净机实例。
- 范围内工程工具、自身模型直连与用量预算仍需实际验证；New API/CCS替代及迁移接管已退出，不再作为交付缺口。
- 用户已确认移出公益站签到、机场运营、泛AI教程、安全/通用清理与Clash替代，现进一步退出New API/CCS和全部模型反代。嵌入式学习、直接服务Agent的技术资料、自身模型直连及必要出站连接保留；旧文件和证据不删除。
- 用户确认产品名“芯舟 · ChipDeck”；原创图标、统一命令与详细帮助纳入F11/F12，不批量重命名旧项目或改写旧配置根。
- 跨会话长期记忆与跨项目共享是正式能力，包含来源/适用性/纠错/遗忘/质量评估；不能用历史聊天或全局无过滤检索代替。
- 用户明确要求裸机、FreeRTOS/ESP-IDF、RT-Thread、Zephyr及Linux/Yocto/Buildroot系统集成；Windows优先指工作台平台，Linux构建/目标是独立执行边界。
- 知识库定期更新，Agent按实际资源、实时性、兼容性和许可选择合适库/语言；资料/依赖升级须固定版本、影响预览和实例验证。
- 利用互联网免费官方资料、GitHub/社区证据，搜索/下载有界且query外发受控；来源研究、知识摄取、记忆确认和安装扩展分别可追踪。
- 系统提示词参考实际开源Agent模板并原创适配，附正反行为评测；文件依赖分类与最小上下文独立验收。Claude还原镜像与Cursor提示词样本的真实性/许可限制见参考记录，不充当已验证的产品源码。
- 模型配置覆盖来源、参数能力、项目/角色/子Agent继承、Flash约束、分阶段探测、预算及冻结绑定；能连接不等于工具/多模态/取消都可用。能力改进研究与对照方法见[公开研究](research/agent-capability-evidence.md)，未在本轮声称模型效果提升。
- GitHub需可下载安装，Windows x64安装器和免安装包均附同版详细说明，覆盖首次模型配置、升级迁移、卸载与故障排查；实际下载/干净机安装通过才能宣称可安装。当前公开Release列表为空，现有CI仅存30天artifact。
- 用户确认BMS-Z/claude/kkicad/STM32两种集成都需要：既作为能管理和验证的工程，也逐项复用值得的工具能力；先盘点写spec，保留原项目及修改。实际类型/许可/实例边界按接入专项，不凭目录名假定是厂商源码或完整固件。
- 模型要识别能力并观察供应商异常/随机路由，声明/返回/实测分离；黑盒不能保证验证真实型号。提示词要支持本地补全和可审阅撤销的模型改写，保持原稿与权限边界。
- 后续跨层功能按Kiro spec-first顺序先闭合用户需求/验收、设计/接口与恢复、再拆分带依赖和证据的实现任务；小型修复缩成对应的缺陷分析与回归断言。Agent速度需以可复算的端到端回合、首个可见结果、模型生成与工具等待分项及提示词/上下文token开销评测；system prompt维持模块化、来源/强度/覆盖范围可追溯。MCU、FPGA/CPLD、PLC型号覆盖由版本化官方/本地目录和自定义目标档案维护，按精确硬件身份与各操作证据分别声明。实现任务包或阶段通过验收后推送GitHub分支并记录CI，不等全项目收尾。
- 工作必须分阶段，每阶段可用结果和实例出口明确；完整范围按下表保留，实际执行批次以页首为准，不一次派所有任务。

架构方案为 Electron/React/TypeScript 桌面 + 共用CLI + 后台服务 + Pi派生runtime + 模型/扩展/知识层 + .NET 10 LTS Windows Host（旧项目仍.NET8）。UI为主/CLI为辅是本轮针对用户选型问题给出的推荐，采用共用内核避免分叉。Rust按有证据的计算热点/硬件SDK/后续平台Host需求局部评估，当前不改变主技术栈；选型依据和准入条件见总spec§2.3。不要据此宣称用户已验证某个新UI、语言性能收益或所有依赖版本。

## 阶段推进

用户明确要求分阶段。下面是交付出口，任务依赖仍以F/S/E包为准；当前可执行批次只在页首维护，不一次派发全清单。每轮选1–2个已满足依赖的实现子任务，另一个subagent独立审查/验证；同一包过大时按步骤拆轮，缺外部环境只阻该分支。主Agent每轮报告实际产物/验证/未完成/下一步，未到阶段只按需读取接口。

| 阶段 | 交付结果与最小出口 | 任务范围与下一阶段条件 |
|---|---|---|
| 1 · R0 旧功能与工程基线 | 保留现有修改/配置/运行包，复现并修好已确认的工具箱点击阻断；四项目只读类型/基线与旧责任可追溯 | F01→F02；F01后可按独立文件开展F03研究准备；不把盘点算接入实现 |
| 2 · P0/P1 Pi底座与精美工作台 | 固定Pi源码、Host/协议、事件与取消恢复；ZCode布局的工程/对话/终端/帮助可操作，独立包首启。协议fixture与真实模型状态分列 | F03–F13按依赖逐步，接口先冻结再并行UI/适配；F13阶段门禁通过后开放服务/工程实现 |
| 3 · P2 模型与扩展 | 先一个真实授权直连模型跑通流式/工具/取消，再扩兼容协议；自身参数/角色配置、能力与用量预算，MCP/skills/插件分次接通 | S01/S02/S04–S06、S12相关分支；S03为user-removed追溯包，不派发、不作为依赖；缺账号继续本地协议验证 |
| 4 · P3 工程与四项目基础接入 | 编辑/Diff/构建/失败定位闭环；四目录先作为独立工程/集合引用，先BMS或一个主机例子，再单个F103/ESP-IDF/书籍实例；FPGA/PLC先做画像/编辑/依赖 | E01–E07、E21、E22-A/B、E23-A/E24-A；新增领域均先满足F13/E01/E02/E03/E21；文档知识分支等S07/S08，不搬四个仓库或执行全部脚本 |
| 5 · P3-B 无板验证与任务协作 | 支持目标的软件仿真/调试/取消；FPGA/PLC离线仿真；本地补全先交付，模型改写、提示词评测与subagent任务接力分别验收 | E08/E09、E23-B/E24-B、S07–S10对应依赖；领域仿真先有E08共用生命周期实际交接，不等所有MCU引擎；仿真/录制/实机持续分栏，最小闭环可先出预览版 |
| 6 · P4 实板与测量 | 先一条STM32链路，再ESP32；串口/烧录/Debug/仪器采集与失败恢复分别有实际设备证据 | E10–E14、E17；板卡/探针/仪器按具体型号验证，缺设备不以模拟替代 |
| 7 · P5 深化，拆成多个批次 | A提示词/长期记忆/知识更新；B裸机/RTOS/RT-Thread/Zephyr；CLinux/Yocto/Buildroot；D性能对照及四项目候选复用；E FPGA/PLC厂商工具、指定设备及联合诊断 | S09/S17/S18、E15/E16/E18–E20/E22-C/D、E23-C/D/E24-C/D；各分支按实际依赖与设备/许可推进，不等无关整包；每轮仍限少量任务 |
| 8 · P6 工作区迁移与GitHub正式发行 | ChipDeck自身工程/工作区迁移与回滚，图形安装器/独立命令行安装器/免安装包公开下载，按同版指南完成安装验收 | S11/S13–S16、范围内LEG/AP及移出检查；不接管New API/CCS或外部客户端；同包公开下载通过再转stable |

GitHub发行脚手架和干净机安装验证可提前做准备，已具备能力可发布如实标注的pre-release；阶段版只报告自己的通过范围。S16门禁按本次冻结发行范围核验，仍等待范围内所有承诺项，不能因为安装包出现就关闭模型、实机或自身工作区迁移缺口；用户移出项须通过候选包排除检查，不再列作可选交付。发布/真实配置切换沿已有用户授权和具体预览，不重复索取已覆盖的常规授权。

### 本轮缺口核对结论

编号1–106的设计边界见[复审记录](AGENT-PLATFORM-REVIEW.md)，本轮实施与用户范围调整以页首为准。历史64–67涉及：TCP accept独立身份与关闭范围；Wi-Fi普通观察模式有可完成路径，未决仍保留claim；旧S04-A→S09→S10-A→S03-B→S04-B曾消除条件环；现S03/S04-B模型桥已移出，只保留自身直连→提示词→任务接力；核验记录可独立供研究/记忆使用，无须伪造聊天身份。此前49–63的执行身份、模式收尾、精确工作树、构建/包门禁、证据与显示规则继续有效。新§23经并行复审统一至原extension-host包，升级不另建权限/任务系统；下一实现批次仍按页首推进。

仍未交付的核心能力是Pi派生平台实现、真实UI交互、供应商实例、四工程实际运行、各系统/板卡/仪器验证，以及生产迁移和公开安装包。安全启动/签名固件/OTA回滚/量产校准等已有候选边界继续保留，需具体设备/方案时独立定范围；不从“系统集成”推定全部已包含。没有证据宣称已找尽所有遗漏，后续每阶段以实际使用和失败路径发现新问题。

## 现有环境与禁区

工作目录 `D:\Users\pj\agent-launcher`；Windows/PowerShell，旧项目 .NET8，构建 `-m:1`。仓库多处修改尚未提交，查看并保留；用户已授权目标内的 GitHub 提交、合并及 CI 验证，不清理用户文件。旧App/Worker与用户CLI/配置可能正在使用，不为方便测试停止或覆盖。

新依赖与源码引入发生在本仓库新目录；Pi候选固定 `v1.7.0 / fb0fe823539f6d04850f6e34748c01f01f212e1f`。只读检查过package和文档，**已验证F03源码构建，尚未验证新平台成品**。所有拟新增路径/函数在实现前不存在是预期状态，不能把计划代码块当已编译API。

状态性测试使用仓库外TEMP中 `AgentLauncher-tests-*`，旧测试设置 `AGENT_LAUNCHER_TEST_ROOT`、隔离 `PI_CODING_AGENT_DIR`；finally恢复环境。GUI测试串行；不要将测试构建设为用户桌面版本。源码/配置/凭据不输出到公共日志。

现有 `scripts/test.ps1` 是旧系统支持门禁；`scripts/build-platform.ps1` / `test-platform.ps1` 和新 npm scripts 已实现 source 阶段入口，product 阶段与未登记的 suite 仍明确失败。源码构建不是桌面成品验收。

## 需按阶段补充的信息

| 信息 | 何时需要 | 缺少时能继续什么 |
|---|---|---|
| 真实STM32/ESP32工程、型号、调试探针、允许操作的板卡 | P3识别实例/P4实机 | 底座、夹具工程、UI、模型/知识库 |
| 仪器品牌型号、连接方式、采样/量程、被测信号/接线 | P4-C实测 | 仪器契约、录制数据解码/波形UI |
| 允许用于实际请求的模型/账号、限额与验证目标 | P2真实直连/提示词评测 | 本地协议夹具、直连配置预览、只读模型配置检查 |
| 芯舟生产工作区/运行包目标、允许切换时机 | P6自身工作区迁移与版本切换 | 隔离迁移、冲突/恢复演练 |
| 厂商资料或自制板资料的适用型号/版本与获取来源 | P5知识资料实测 | 摄取/索引/引用样本、管理UI |
| 实际RT-Thread/Zephyr/BSP版本，以及Yocto/Buildroot工程、Linux执行环境与部署目标 | E18/E19/E20各系统分支实例 | 静态识别/固定夹具/支持矩阵与UI；不能猜SSH目标、安装WSL或写板卡 |
| FPGA工程/HDL/IP许可、仿真与厂商工具精确版本/许可、part/package/speed、板卡/JTAG链与探针配置、允许下载/采集目标 | E23-A/B样例与仿真、C真实实现、D实机 | 缺工具/设备仅阻相应组合，静态画像/夹具/UI可继续；不从同系列器件推定兼容，不自动安装或program |
| PLC工程/语言/库/I/O、厂商工具/仿真器许可、controller/firmware/runtime、测试设备当前程序/retained/模式、现场停机/输出影响及人工确认条件 | E24-A/B离线、C真实编译、D受控部署/监控 | 无现场条件继续离线分析/仿真；不猜控制器地址或现场安全，不自动切RUN、强制输出或修改安全逻辑 |

用户明确“有不明白随时问”，但不要把常规实现选择当审批问题；先查仓库/已有配置可推知的信息。设备/实际账号/生产目标未知时不能猜测，提出具体问题，并继续不依赖答案的工作。

## 每轮完成报告格式

```text
本轮ID/构建：
实际实现（对应AP/LEG子项）：
验证命令、退出码、证据路径：
真实模型/CLI/板卡/仪器验证范围：
失败或未执行/受阻项及原因：
配置/运行包是否发生切换及恢复位置：
下批任务：
```

没有完成所有范围内AP01–AP33及LEG缺口前，不写“全部完成”“完整替代”。完成能力和实际支持范围逐项记录；用户已移出项保留决定与历史证据，不算验收通过，也不重新放回开发队列。
