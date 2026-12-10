# Agent 平台 Spec 复审：容易遗漏的执行边界

## 2026-12-09：工具与内置技能 spec review 修复复核

按用户同意修复本轮自查发现的契约与追踪缺口：firmware.inspect 的来源摘要统一为严格 Sha256 并要求服务端绑定封存 BuildResult；dependency.manage 明确严格 action 分支、prepare 零副作用及 command.execute 固定 preview-id/digest 提交；内置技能来源准入、配对效果评测、最终包逐字节来源核验补入 requiredScenarios、AP 绑定及 S06/F09/F13 任务步骤。旧 Hook 回归测试改为精确选中 AP19.03 场景，避免新增同 suite 的 AP19.02 条目造成选取歧义。

本机验证：agent-context 文档检查通过（55包/53活跃/2退役/205 AP/22场景绑定）；`node --test tests/platform/runtime/gate-report.test.ts` 19/19；`node --test tests/agent-context-scope.test.mjs` 112/112；gate-requirements JSON 可解析，`git diff --check` 通过。一次中间运行发现旧测试误选 S06 聚合行，修正为 AP19.03 精确匹配后复跑通过。这里只证明 spec 结构和现有门禁测试，不证明技能有效性、模型评测、包内容或产品功能已验收；full-product requirements 仍为 null，55/205 范围不变，独立复审未完成。

## 2026-12-09：工具合同、升级及内置提示词来源自查

延续前轮规格细化，核对firmware.inspect只有同构建Artifact溯源才可分析，静态检查不声称板卡兼容；取消需可停执行且晚到结果由原Journal裁决。工具链管理区分受管并排安装与外部引用，升级不改工程pin/在途计划，回退保留历史；本机包、干净机、远端、模型及实板证据分列。9个新增必需场景归原owner/AP，fullProduct.requirements保持null，55包/53活跃/2退役/205AP及原依赖保留。

来源选编自查发现并写入：GitHub官方组织托管社区内容不等于芯片厂商认证；乐鑫官方固定树实际无SKILL正文；社区许可证未知不随包复制；VoltAgent示例时延/资源与完成文本不能变成回执。首批选编需去固定模型/工具和隐含执行，再按原五项技能新版本交付，保留许可和适配Diff，旧manifest不重算。星数只是仓库级发现信息，S09仍须固定真实输入配对验证，S16仍须本机包验收。

136/136范围/依赖/门禁回归、617链接的文档检查与所改文件空白检查通过，证据和限制见IMPLEMENTATION同日记录。子Agent因前轮模型服务404未产生独立结果，以上为主Agent自查；没有独立批准或产品效果结论。

## 2026-12-09：工具接入顺序与首条工程闭环

用户同意优先接通已有工具规划，本轮在总spec§6.1.1记录顺序、集成方式和验收出口，并同步E03/E04→E12静态分支交接、AP关联及HANDOFF。主Agent按本轮编辑前快照核对增量：只增加文档要求，原55包/53活跃/2退役、205项AP及dependsOn保持；E12静态来源支线沿既有F13/E03与F09准入，未把E10/E11硬件改成软件检查的前置。

核对边界：现有ELF/HEX解析不等于firmware.inspect已注册；单工程构建不等于全部工具链通过；静态结构合法不等于板卡兼容或Flash/RAM利用率；UI/CLI调用成功不等于真实Agent调用通过；独立分支不因优先级表等待无关实板。第一条流程保留失败→修复→复验及同次产物身份，并要求取消/替换/晚到结果反例。

范围/依赖117/117、文档入口检查及增量空白检查通过，详见IMPLEMENTATION同日记录。独立子Agent因模型服务404未能启动，不能将主Agent自查写为独立批准；没有产品运行/实际模型/设备证据，不关闭任何AP。

## 2026-12-09：现行入口与操作、验收契约修复

本轮修复5项已确认的规格问题；只改文档，不改运行时代码、生产配置或历史冻结证据，不把文档通过记为产品AP通过。任务仍为55包、53活跃、2退役，原依赖关系和205项最终验收范围保留。

| 问题 | 根因与修复 | 影响章节、任务及验收 |
|---|---|---|
| P2：现行品牌决定互相冲突 | HANDOFF现行区仍要求ChipDeck及不全量更名，与Embit现行决定相反；现改为引用品牌规范及总spec，旧原文完整移入历史区，兼容路径和旧数据身份不改 | HANDOFF“用户已确认的方向”、历史批次；F01/F03/F11/F12读取现行输入，不重算已冻结结果 |
| P2：阶段出口仍派发退役任务 | R0出口仍写F01→F02；现改为F01完成后按依赖推进F03，F02为user-removed、不派发、不作出口或前置，原阶段行保留历史 | HANDOFF“阶段推进”；F01/F03，F02历史编号保留 |
| P1：S13与S16形成隐性验收环 | S16依赖S13，但S13先要求S16的真实bootstrap及卸载后维护闭包；现由S13真实验证原擦除服务、设置页、writer/pin和根外同OperationId恢复并交接材料，S16再封装并验证真实TTY、无TTY拒绝和卸载后独立离线闭包，均不得用模拟代替 | 数据生命周期§3.4、服务/发行计划S13步骤9与S16、AP13.09/.10；安装/维护闭包仍pre-publication，公开下载及同版指南smoke保持既定post-publication边界 |
| P2：模型来源停用没有合法写入口 | 只有停用准入约束而无服务/Registry动作；补来源级disable、严格请求分支、完整引用影响集、原owner的lifecycle CAS和dispatch fence。停用拒绝普通新请求但保留原在途结果/对账；独立受控探测可复验证据但不启用，只有显式publish恢复准入 | 模型配置§4/§7/§9.2、命令专项model.manage、公共契约§2.1、S01/S04及AP09.07/.08/.09/.12；不恢复旧BridgeActionPlan写入口，不新建来源状态库 |
| P2：虚拟串口创建要求引用未来实例 | create/remove共用身份要求，导致首次预览必须拥有尚不存在的pair/OS/claim；现将create请求及expectedAbsent、原OperationId持久准入绑定、实际结果分离，remove才冻结已有实例和精确依赖范围 | 资源接入§2/§5.1、E10步骤11b、AP06.01–AP06.03补充场景；抢名零创建，成功丢回执只补结果，证据不足unknown并保留claim，冻结计划摘要不回写 |

复核范围：独立只读复核覆盖前两项HANDOFF、S13/S16分层、虚拟串口及其直接计划/AP交接，未发现剩余P1/P2；该独立复核不包含模型停用。模型修订由主Agent逐段核对服务签名、严格分支、公共来源状态、受控probe例外、S04与AP09.12，未扩展为运行时审查结论。模型预算段遗留的“16-Agent运行槽”也改为引用公共契约§2.1的默认4及可配置执行许可。

### 输入变更与接收边界

下表是本轮修改前后磁盘完整文件的SHA-256；修改前已含用户未提交工作，不是Git HEAD。仅本轮精确段落变化属于本次修复，未覆盖或归属其它工作。实施者开始受影响新步骤前按[EXECUTION§8.3](AGENT-PLATFORM-EXECUTION.md)核对输入；已派发操作按原身份收尾，不用新文案改写旧回执。REVIEW自身不列摘要，避免自引用。

| 输入 | 修改前SHA-256 | 修改后SHA-256 |
|---|---|---|
| [HANDOFF](AGENT-PLATFORM-HANDOFF.md) | `2501e89fa8fe69daee37d4a750034b13821a8b3f6ce77523bb3943207609195c` | `9f336487a79f7f612d0b311239d4ad02f044cd848bd7cd28ad7e9c399cfd1185` |
| [ACCEPTANCE](AGENT-PLATFORM-ACCEPTANCE.md) | `13dbf092d004f385501e0329205f5441f60f152aa04472f6f3bb14ccc6620262` | `eb036c98da518a82f7545602dcd8025a3dee1e5832286d4b757715fd9b452bc5` |
| [服务与发行计划](superpowers/plans/2026-12-05-flash-services-release.md) | `4b2e546307be6403c4ba7405c045ad7c83476feefb0525b4ead6e228339f37a0` | `420ac04fb9f28256fdc8b7d1a8ce466b34ea937f78edbd129a33195d3352761b` |
| [工程计划](superpowers/plans/2026-12-05-flash-engineering.md) | `999a8284e9ed6d8f9cd72e04af84d81ae8e963396bb4a7428559fc65adc07423` | `0a2b525911233a2f59f9c41d82eedc6422637b0aa585579b23497089cc0e71e4` |
| [资源接入规格](superpowers/specs/2026-12-05-agent-resource-access.md) | `7c4639b84789597946d784326e9978cd2132df58530c301dc3377ef73d73d47e` | `e8ec683841acf613736978df3ead5dfd8db67027ba242ed2b90a31983306ebb3` |
| [模型配置规格](superpowers/specs/2026-12-05-model-configuration.md) | `837b1d5d1b9ac92e590aef24ff03556ed95e23f1503e9c5a276336f09c6b8efc` | `68140ff05cf5d2951bda343185536874ee2faca649d2c9a858bb7eaf0000df62` |
| [命令专项](superpowers/specs/2026-12-05-commands-build-simulation-performance.md) | `392dad86ee6980e006fd53c69d36ea9343461a113c2cf3852a2f3eca9fd4ec40` | `e2e7734c025fff6d19c9ae1efcdf57e989fe9f799938d2aeccba29b0af8a87da` |
| [数据生命周期规格](superpowers/specs/2026-12-05-agent-platform-data-lifecycle.md) | `15315d6e1add36a8e7670c9802f8fac1ef89b3b34486670b8d811f3e224e74a3` | `3da734fb5ed52e698c6f117dc9741d7dd8ae77b068fc7b741a6775edc2486979` |
| [公共契约](superpowers/specs/2026-12-05-agent-platform-contracts.md) | `d92cca3522ec4483d7f03e15a2fd778a50aaefbaee31e73861acd2cb2203f71b` | `5c8aaa1117847b47f5b42f071c3f65b4c7b6a33801524b77883412c904e37a32` |

### 实际验证与限制

- 五项同组静态探针修前全部失败、退出1，修后及最终复跑5/5通过、退出0；覆盖现行品牌、退役派发、create缺席前置、disable服务入口、S13不等待S16。它们不是完整语义证明。
- 历史/兼容边界检查通过：旧阶段行仅留历史，现行显示文案无旧品牌决定，品牌规格旧文件名链接仍保留。附加探针曾误把链接目标中的chipdeck判成旧品牌文案，修正为检查可见文案后通过；没有改兼容路径迎合测试。
- 九项输入修订完成后，`node scripts/check-agent-context.mjs`退出0：45文件、205/205 AP引用、9个必需场景绑定、55包/53活跃/2退役、`failures=[]`。
- `node --test --test-reporter=tap tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs`最终117/117通过，失败/取消/跳过均0；本轮规格输入`git diff --check`无空白错误。
- 未运行完整应用、GUI、真实模型、安装/擦除或硬件试验。检查器仍明确`semanticCoverageVerified=false`、`conditionalReadinessVerified=false`、`applicationTestsRun=false`；完整发行清单及产品完成状态不因本轮改变，S13分包通过也不关闭S16后置AP。

## 2026-12-08：范围、并发概念与需求证据闭合

原审查及冻结输入见 `artifacts/spec-plan-audit-20261208/`，增量基线与验证见 `artifacts/spec-plan-closure-20261208/`。本轮修订的是设计和执行链，不回写历史实测或将产品AP判为通过。

- 旧16窗格与subagent执行许可混用：总规/公共契约/计划现统一默认4个活动非根run、其余排队、在已验证范围内配置；实际Host进程、根协调run、模型/Hook/构建/设备独立核算，100为后续研究候选。旧Core与Host复用常量的实现尚未拆分，已落F06后置步骤，不能改一个常量冒充实现。
- 旧启动器交付混入当前主线：F02退役，F03依赖F01仓库/输入基线，F13依赖F12；原F01/F02及交接细节归档，现存数据与Host保护仍沿当前AP验证。55个包中53活跃、2退役，历史编号不重排。
- Hook/容量漏派：AP19.03/.06、AP16.03和AP02.07的9个场景在F06/F09/S06/S10有具体步骤，S16消费mandatory subset。完整发行清单未登记，`fullProduct.requirements=null`不变；subset不能替代完整清单。检查器验证精确AP/owner/suite/scenario及活跃owner步骤，加载器还要求evidencePhase一致；静态绑定不等于语义或实际行为通过。
- 表格与历史接收：恢复AP17.02/.03及AP18以后表头；检查器拒绝孤立AP行。F09/F12补会话搜索/改名/归档、revision/消息配对边界、分叉草稿及显式新提交接收，不重放旧工具或自动发送。
- 功能研究：实际读取6项GitHub正文、Zephyr官方overlay机制、Espressif工具/排障/勘误资料及PlatformIO论坛帖子；链接、版本、日期、访问层级与反例见两份[研究](research/github-pain-points-20261208.md)。先补E04/E11/E12/E18已有步骤；RFC保留候选，知乎及中文论坛受阻不冒充正文。总规§1.6和执行规则形成后续需求准入依据。

独立复审实际发现P2：阶段字段仅检查非空，修改mandatory baseline并复制到完整清单时可将Hook场景错标发布后。已补两处校验：只允许pre-publication/post-publication，后者仅AP13.08/.10；新增baseline同步篡改、完整清单非法阶段及合法公开证据回归，先红后绿。红测保留phase-scope-red.tap与phase-gate-red.tap。另一路只读文档复核未发现新的P1/P2；不扩大为runtime或完整产品审查结论。

实际验证：范围/依赖117/117、门禁加载器19/19通过，静态检查205/205 AP、9场景绑定、53活跃/2退役通过；diff检查无空白错误。未运行完整应用/GUI/硬件/真实模型或产品容量试验，F06/F07/S06/S10及相关AP不因本轮关闭。

## 2026-12-08 固件检查独立实现复审

`cli_spec_review`只读核对ELF/HEX解析与测试，实际运行原解析器33/33通过，并以超过2^53的ELF64地址探针确认精度。发现P2：节地址未按sh_addralign对齐仍被接受。主Agent增加32/64位、大小端回归，先红后修复，最终包含统一入口共39/39通过；新package和根TypeScript检查退出0。未发现文件/执行/设备旁路，限制与结果均不推断芯片、板卡或Flash/RAM利用率。该复审不替代工具注册、模型调用及实板验收，详情见IMPLEMENTATION本日记录。

修复后同一reviewer限定复核节地址对齐条件、四类组合回归与已实现的统一入口，未发现剩余阻断；本次复核未重复运行测试，39/39与类型检查证据来自主Agent真实执行。

2026-12-06范围更新：本页保留历次审查原文。New API/CCS替代、迁移接管及模型反代（S03、S04-B）已由用户移出，相关历史条款不再派发或阻断发行；当前责任以[交接入口](AGENT-PLATFORM-HANDOFF.md)及总spec§1.1为准。自身模型直连、预算和Agent工程执行仍按现行契约验证。

截至 2026-12-07，本页累计 114 项编号规格发现，原编号与历史证据保留。各轮记录对应当时的设计、验收和静态核对。新平台实现与验证进展见[交接入口](AGENT-PLATFORM-HANDOFF.md)和[实施记录](IMPLEMENTATION.md)，验收结果见[平台验收矩阵](AGENT-PLATFORM-ACCEPTANCE.md)。用户新增的系统集成与资源接入范围登记在对应专项。

| 问题 | 具体失败场景 | 补充契约/阶段 | 验收 |
|---|---|---|---|
| 1. 幂等记录与副作用原子点 | 板已烧录但回执未写就崩溃，恢复后重烧 | 先持久执行意图/消费批准，未知结果阻止同资源重试；P0/P1 | AP02.05 |
| 2. 快照与订阅漏事件 | 查完状态后任务完成，开始订阅时已错过 | streamId/epoch、原子快照+水位、回放/游标过期；P0/P1 | AP02.06 |
| 3. 旧设备租约与死锁 | USB重插后旧进程发命令，双任务反序占板/仪器 | fencing token、Host/device代际、lease-set；P0契约/P4验证 | AP05.05 |
| 4. 插件权限标签不等于OS隔离 | 插件绕过broker直接访问文件/网络/进程 | 区分声明式贡献与可信本机代码，准确呈现权限；P0/P2 | AP19.05 |
| 5. 休眠恢复 | USB/网络断了但Job还活，醒来沿用旧批准 | suspend/resume重新核对、采集缺口、未知输出不报停止；P1/P4 | AP13.04 |
| 6. 读寄存器也有副作用 | 打开面板自动清状态位或读空FIFO | readSideEffect、禁止未知区自动轮询；P3契约/P5实现 | AP07.05 |
| 7. 同一板卡的多接口关联 | 调试锁探针，另一任务经电源接口断电 | DutId/Fixture/电源域、reset generation和父资源冲突；P0/P4 | AP05.06 |
| 8. 测量临界值不确定 | 中心频率合格但测量误差跨出容差 | 冻结误差模型/guard-band，跨界为证据不足；P4 | AP24.05 |
| 9. 知识索引换模型 | 同维度不同embedding向量混排 | IndexGeneration、完整索引原子切换；P0契约/P5实现 | AP15.05 |
| 10. 删除资料仍在会话摘要 | 资料撤权后恢复会话继续发送已压缩片段 | 上下文来源血缘、撤权epoch、必要时干净会话；P1/P5 | AP15.06 |
| 11. 未保存编辑器内容 | Agent改磁盘旧版本，覆盖用户尚未保存修改 | diskHash+bufferRevision，三方比较，构建来源明确；P0/P3 | AP03.04 |
| 12. 接管只是改了文件 | 旧端口仍占用、客户端半切换、双刷新者 | CutoverPlan、排空/唯一权威/可恢复切换；R0/P6 | AP10.05 |
| 13. 版本冻结覆盖了撤权 | 禁用插件后旧会话仍调用已批准工具 | 权限epoch立即阻止未执行调用，运行中真实取消；P1/P2 | AP19.06 |
| 14. Hash没有证明来源 | 攻击者换包并一起改manifest | 固定可信来源/签名，手工信任单列；P0/P6 | AP20.04 |
| 15. 旧New API范围开放 | 执行者把“全还原”理解为全新支付平台或仅放入口 | R0逐源功能/部署/数据权威/等价矩阵；不删旧承诺 | AP10.06 |
| 16. 多会话同时透支预算 | 16任务都看到相同余额而同时发请求 | 原子预留/结算，未知用量不清零；P1契约/P2实现 | AP09.05 |

详细规则在 [接口契约第10–14节](superpowers/specs/2026-12-05-agent-platform-contracts.md)，该轮复审后[验收矩阵](AGENT-PLATFORM-ACCEPTANCE.md)为24组、97个子项；图形工作台及命令/编译/仿真/性能扩充后为27组119项，第二轮再补13项至27组132项。原验收ID与历史结果保留；当前范围见HANDOFF与验收表。

## 第二轮：仍会导致真实操作失败的缺口

审查输入为上一轮11份交接/spec/计划和119项待执行用例。下表中的失败是需要实现与验证的场景，并非已在应用中复现的bug。位置按契约章节定位，避免增补文档后行号漂移。

| 问题 | 具体失败场景/原缺口位置 | 补充契约/阶段 | 验收 |
|---|---|---|---|
| 17. 并发冷启动产生两个后台 | 公共契约§3只规定逐目录单写；GUI/CLI可能各抢部分目录 | 数据专项§唯一所有者：canonical root/owner epoch/握手/可证明接管；P0/P1 | AP02.07 |
| 18. 图像与上下文实际发送不完整 | 总spec§5支持图像，SessionService仍仅text；小容量模型可能丢图/工具历史 | 公共契约§16：ContentRef/ContextSnapshot、能力与容量预检、原始来源/压缩恢复；P1/P2 | AP02.08 |
| 19. 本地索引隐含向外部发送 | 读文件/入库授权没有区分远端embedding/OCR和模型目的地 | 公共契约§16：EgressPolicy覆盖用途/目的地/来源范围，派发时重验；P1/P2/P5 | AP09.06 |
| 20. 备份目录彼此一致点不同 | Pi session已前进，产品索引/知识代际仍旧；恢复重新启用旧批准 | 数据专项：跨writer一致点、恢复新generation、凭据重新绑定；P1结构/P6演练 | AP13.05 |
| 21. 磁盘写满影响停止与证据 | 各采集有maxBytes但多个生产者耗尽整卷，停止等待日志落盘 | 数据专项：容量准入、受保护回执空间、取消优先、引用pin与GC；P1/P4/P6 | AP13.06 |
| 22. 干净电脑无法启动 | 独立包测试仍在有开发运行时的电脑完成，用户双击没有首屏 | 工程专项：新产品独立运行时/首启诊断、离线/无模型降级；P0/P6 | AP13.07 |
| 23. 多文件变更只改了一半 | 公共契约§11.1只覆盖单文档版本，第二文件失败后构建半套修改 | 工程专项：ChangeSet逐项回执、平台协作屏障、部分应用与恢复；P3 | AP03.05 |
| 24. 源码被静默转码 | DocumentSnapshot没有编码/BOM/换行，GBK工程保存后乱码 | 工程专项：字节格式元数据、明确转换、统一编辑/LSP/Agent路径；P3 | AP03.06 |
| 25. 工程搬家误认同名目录 | Project记录root，原路径被别的工程占用仍可能使用旧批准 | 工程专项：显式rebind、物理身份/root revision、历史映射与失效；P3 | AP01.04 |
| 26. 构建前后摘要相同仍读到中间内容 | 专项§3.3可选隔离与前后hash不能识别A→B→A | 编译专项：immutable-snapshot/live-worktree证据等级、unknown阻止自动验收；P3 | AP04.07 |
| 27. 虚拟复位后旧刺激到达 | 仿真§4.2/4.3缺代际及快照一致屏障，暂停CPU不等于停全外设 | 仿真专项：virtualGeneration、ResetSpec、协调者/快照/待刺激序列；P3-B | AP26.06 |
| 28. 优化计划批准了可变引用 | 性能§5.2 sourceRef/门禁ID可指向已被修改的源码或规则 | 性能专项：不可变候选/门禁/方法引用、每轮冻结并绑定产物；P5-D | AP27.06 |
| 29. 测到旧固件或错过负载 | 性能§5未固定固件核对/armed/负载/触发时序 | 性能专项：步骤DAG、子操作、固件/armed/trigger证据关联；P4/P5-D | AP27.07 |

详细新增定义见[数据生命周期](superpowers/specs/2026-12-05-agent-platform-data-lifecycle.md)、[工程生命周期](superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)、[公共契约§16–17](superpowers/specs/2026-12-05-agent-platform-contracts.md)与[编译/仿真/性能专项](superpowers/specs/2026-12-05-commands-build-simulation-performance.md)。SessionIndex的lastSequence同步改为带streamId/epoch的cursor；仿真计划的独立create删除并补resume，与服务签名对齐。

## 执行优先级

本次“再检查几遍”已完成以下三遍，限于契约/文档，没有运行平台或硬件：

1. 一致性检查：三个独立审查分别核对公共协议、编译/仿真和计划/UI/数据恢复，确认下列7项，修订现有AP而不新增模块。
2. 故障时序推演：按冻结请求→撤权/刷新→重发、双数据根争槽位/设备/空间、断线重连、生成头/编译ABA、reset未知→停止、未来刺激→快照→恢复、多文件崩溃→用户编辑→保留→构建，检查可达状态与禁止副作用。
3. 交叉复核：交换检查修订后的协议、M1示例和ChangeSet/仿真，未发现需要继续扩大范围的实质冲突。随后同步UI/计划/验收和入口，结构校验结果保存到本轮文档报告。

| 问题 | 具体反例 | 收敛后的契约/阶段 | 验收 |
|---|---|---|---|
| 30. 重试摘要与当前校验混用 | 操作完成回执丢失；刷新凭据、撤权或会话前进后原ID再查却报冲突 | 公共§10.1：intentDigest不含批准自身ID；requestDigest冻结批准绑定；鉴权/读取授权后查原账本，派发另验当前权利；P0/P1 | AP02.05、AP19.06、AP25.03 |
| 31. 断线被当作操作中断 | UI断开但后台仍工作；过期游标快照缺批准/回执 | ConnectionState独立，快照同水位分页包含当前操作/批准/已结束回执；settled只结算操作，会话state独立；P0/P1 | AP02.06、AP12.04、AP22.02 |
| 32. 多根各有一套公共额度 | 两个合法RootOwner各放16个runtime或重复占同DUT/卷余额 | 数据专项HostAuthority固定公共仲裁域，RootOwner仅管本根；恢复不导入执行权；P0/P1 | AP02.07、AP05.05、AP13.06 |
| 33. 输入认证缺正常可行路径 | 同用户工具有理论写权限、生成头需写入，普通构建可能永远unknown | 编译§3.3：受信工具本次输入一致性，生成目录分离/封存后消费，实际保护验证；CMake与ESP-IDF必须有成功正例；P0试验/P3 | AP04.06、AP04.07 |
| 34. 停止被旧revision挡住 | reset未知或另一窗口改变状态，旧UI无法停止原模拟器 | SimulationStopTarget绑定原session/start/claim，独立控制通道，不依赖revision/屏障；新claim不受旧停止影响；P3-B | AP26.05、AP26.06、AP25.03 |
| 35. 快照等待未来事件自锁 | paused t=1，scheduled t=2；snapshot等结果，resume被屏障挡住 | 快照仅排空已即时派发动作；未来队列同截面冻结，停止/取消可打断，恢复paused后显式继续；P3-B | AP26.04、AP26.06 |
| 36. 多文件未知结果无法表示 | B替换后回执前崩溃，用户随后改B，旧enum无法区分未写/未知 | 逐项unknown+实际verification；核对后明确retained，最终清单/resolution持久才解屏障，随后新构建；P3 | AP03.05 |

第二遍补充的可达性：已排期刺激的revision在入队时消费，pause/resume不使其无故失效；generation/端点/撤权仍在派发核对。ChangeSet解除屏障依据恢复核对，不依赖尚被屏障禁止的构建；keptPartial不是功能通过。该轮共27组132项，全部未执行；本轮扩展未更改这些历史结果。

## 本轮：执行树、工程基线、品牌命令与长期记忆

三个subagent并行核对运行时、工程/记忆、UI/交付；主Agent维护品牌资产、命令说明与整体验收。新增需求为ChipDeck品牌、嵌入式Agent开源研究、跨项目长期记忆及嵌入式系统集成。源码调研不执行第三方程序，图标样张检查不算应用UI验收。

| 问题 | 具体反例 | 契约与交付 | 验收 |
|---|---|---|---|
| 37. 父任务取消与子任务派发竞态 | 父任务显示取消，刚创建的子Agent继续修改或占板 | 公共§18 TaskRunTree，持久父子/root与准入水位、spawn/cancel原子排序、后代unknown保留；S10 | AP16.03、AP19.04、AP02.03 |
| 38. 工作树从HEAD丢失用户改动 | staged/unstaged/untracked头文件及未保存内容没进入独立树，构建针对错基线 | 工程§3.5 WorktreePlan冻结选择与物化manifest、dirty策略，无隐式stash/reset/commit；E01/E03 | AP01.03、AP03.04 |
| 39. 集成后沿用旧审查通过 | A已审查，修改/合入B后直接放行依赖 | 工程§3.6 EngineeringEvidenceSubject及每方法requiredSubjectDigest，集成产生新subject并重新验证；E02/E03/S10 | AP16.01、AP16.03、AP19.04 |
| 40. 队列与草稿的接受边界不明 | 旧accepted回执清掉新输入；cancel后又派发已入队消息 | 公共§16.5 SessionInputEntry、draftRevision/contentDigest、准入epoch、prepare/dispatch复验；F09/F12/S10 | AP02.02、AP02.03、AP12.07 |
| 41. 终端仅有面板没有恢复/退出契约 | 重连重复输入命令、关窗口误停任务、托盘失败丢入口 | 公共§2.3 TerminalService/ConPTY屏幕+epoch/cursor、输入ACK/unknown、root drain与独立退出；F06/F07/F12 | AP12.04、AP13.07 |
| 42. 长期记忆只有聊天历史/知识检索 | 跨项目带错硬件参数、错误经验长期复用、删除后旧备份复活 | 独立记忆专项、MemoryService/Policy/Recall/Tombstone，复用数据/权限/索引权威；S17/S13 | AP28.01–AP28.10 |
| 43. Git LFS指针被当成真实资源 | HEAD/index的pointer文本被embed_files编进ELF，构建仍成功 | 工程输入物化清单绑定pointer/OID/size/payload，禁隐式fetch/filter，缺payload阻止认证；E01/E03/E04 | AP01.03、AP04.06、AP04.07 |
| 44. 召回算法更新无法追溯误召回 | 通用偏好占满预算挤掉项目约束，旧快照缺query/方法参数 | MemoryRecallSnapshot固定query/检索/重排/候选清单，反馈绑定原召回，复用S09质量runner；S17 | AP28.04、AP28.07、AP28.10、AP21.03 |
| 45. CLI无法完整准备和恢复提交 | 记忆propose误用不存在plan；响应丢失后只能换OperationId重发 | 统一typed input/preview/领域计划、scope/error名字、提交前冻结持久记录与operation-id恢复；F11/S17 | AP02.05、AP22.01、AP25.02、AP28.10 |

以上是具体契约遗漏，不意味着可证明已经找尽所有问题。下一阶段按F01起的现有批次实施；每类真实支持用实例验证后才改变验收状态。系统集成完整范围及设备/工具前提由[系统专项](superpowers/specs/2026-12-05-embedded-system-integration.md)与AP29另行约束。

## 本轮续查：四项目接入的可执行断点

用户要求分阶段并继续检查能力。按四个本地目录真实形态推演“首次接入→运行→导出重开”，确认以下三个设计阻断；由同一工程专项/E22修订，未运行应用或原项目，不称已复现运行缺陷。

| 问题 | 具体反例 | 契约与交付 | 验收 |
|---|---|---|---|
| 46. 新目录先要已有工程身份 | scan不注册，产物却必需rootRevision；attach仅引用已有绑定，首次目录无法进入 | 四项目专项new-root/existing-binding判别，授权物理候选与平台绑定分离，attach原子首建；E22-A | AP31.01、AP31.02 |
| 47. 文档/主机任务硬塞MCU构建 | Python/Node/HTML/PDF任务没有芯片target，原EnvironmentProfile仅固件语言/产物 | BuildService受管host-task分支及冻结HostTaskPlan，沿原Host/Journal/预算；E22-B | AP31.03、AP31.06 |
| 48. 工程组导出无法再次接入 | 验收要求export/import，但只有scan/attach接口，没有冻结目的地或重绑路径入口 | 工程组导出计划与Artifact；重新导入只生成候选/路径映射，再新scan/attach，不导入旧授权；E22-D | AP31.05、AP31.06 |

模型能力/供应商路由核验、输入补全/模型改写、GitHub公开下载安装为用户补充要求，分别见AP09.10–.12、AP21.06/.07、AP13.08–.10。当前全部仍待实现/实例验证。大范围硬件/系统承诺不能靠新增几个名称认定闭合，阶段出口与未完成状态以HANDOFF为准。

### 模式与Rust条款的交叉核对

用户收敛范围后独立核对：原文件保留、New API业务订阅与机场订阅分离、learn限定嵌入式/项目开发、新平台不全Rust重写均一致。继续发现两处本轮新增条款之间的接口断点，并在原专项/任务内修订，不新增产品模块或验收组：

- 模式事实需要进入runtime-context，但原ChipDeckRuntimePromptContext.v1拒绝未知字段。修订为显式版本化v2与模式冻结引用；原v1设计资产/历史快照和fixture保持原版本，新的组合、模板manifest和兼容测试在F09/S09/S10落实，禁止向v1对象临时塞字段。该检查关联AP16.04–.06、AP21.05，不代表已升级运行时。
- 平台Rust主机组件无法满足固件选型的芯片/Flash/ISR语义。总spec§2.3与知识维护§7改为平台模块架构决策记录，按OS/架构、主机基准、取消/恢复证据评审；LibraryLanguageDecisionPlan继续服务目标工程，不能伪造MCU字段。当前无Rust模块或完整产品性能对照，不引入新工具链，不倒置P0与S18依赖。

以上为新条款集成校对；前文48项编号历史发现保持原编号。后续应用测试仍须验证契约，而非把本轮文档修订算缺陷运行回归通过。

## 本轮：执行前置、阶段闭环与精确实例

按用户“继续改进spec计划”，三个subagent分别核对运行时、工程来源及构建交付；主Agent核对派单与依赖检查器。以下8项是有具体反例的执行断点，在原包/接口内修订，不新增功能大类或AP编号。

| 问题 | 具体反例 | 修订与交付位置 | 验收/核对 |
|---|---|---|---|
| 49. 条件分支被误读为整包前置 | 检查器提取dependsOn整行的全部包ID，E15主机分析因此出现E10/E14硬依赖，S12通用下载被后期扩展阻塞 | 所有头改为纯无条件包ID，条件另列依赖说明；检查器严格解析并报告只覆盖无条件图，分支仍核实际证据 | 文档工具5项回归；不计平台AP通过 |
| 50. 开发起点要求未存在的平台身份 | F01派单为了满足ready被要求先有RootRevision/Session/ModelBinding，而这些服务正等F01后才开发 | EXECUTION§8.1真实仓库/dirty摘要的development-dispatch，§8.2产品TaskContract单独说明；人工核对不冒充已实现沙箱 | R0/F01可只读派发，禁止假runtime ID；无新产品状态 |
| 51. 提示词评测与自动策略互相等待 | S09要求真实自动模式绑定，但自动策略到依赖S09的S10才实现 | F09/S09先用已实现的非自动模式生产绑定；S10扩同一suite验证自动及完整模式，Schema负例不冒充真实自动回合 | AP21.03/.05、AP16.04–.06 |
| 52. 切模式后旧工具调用无收尾 | Pi生成tool call后模式变化，直接返回错误可能再问模型，直接中止回调可能缺配对并永久busy | 公共/模式契约补同toolCallId持久拒绝、关闭旧attempt后续准入、收齐已派发结果后失败settled；未知副作用继续核对 | AP02.03/.08、AP16.06；额外模型请求0且新合法请求可准入 |
| 53. 系统图丢失工作树来源 | 同ProjectId的W1/W2拥有相同rootRevision但不同配置，仅projectId/target不能选择W2 | 系统inspect/graph/config/BuildSet/子BuildPlan和导出冻结现有工程/worktree/源码身份；E18–E20加入双树反例 | AP29.01/.06/.14、AP03.06、AP12.06 |
| 54. 固定Pi源码仍抓实时目录 | 固定SHA的build调用generate-models --strict，多来源模型目录实时抓取且本地数据不随Git跟踪 | F03冻结来源数据/生成器/模型目录产物hash与许可，水合后离线重建；缺输入失败，不把npm lock当数据锁 | AP20.01/.02；本轮只读源码核对，未运行构建 |
| 55. 早期构建要求尚未交付的产品 | F03/P0命令被要求构建F06/F07/F12才创建的Host/runtime/UI，反过来这些包又等待F03 | F03 source构建与最小兼容probe，F13 product闭包；公共技术决策按owner分期验证，不把后期实测设为F03前置 | AP20.02、AP13.07；阶段产物身份分开 |
| 56. 门禁没有固定被测包及必需集合 | Suite all只汇总已注册测试，遗漏套件也可能全绿；无包路径参数可能跑到旧包；公开下载必须发生在首次公开之后 | PackageDirectory/PackageManifestDigest与GateScope绑定，独立必需清单；pre全过才可按授权发布prerelease，同包post下载实测全过才转stable，未完成不称full-product通过 | AP13.01/.07/.08/.10、AP20.02 |

本轮文档与解析器验证不替代上述新平台行为测试。模型/硬件/干净系统/正式发布证据仍按阶段收集；现有189项AP状态未改变。

## 实现推进顺序

### 本轮续查：安装恢复、模型幻觉与错误共识

用户进一步要求三类触点商业品质，并询问模型幻觉与遗漏。独立审查核对现有规则后，仅将下列具体断点纳入编号；既有未知不重放、仿真/实机分级、记忆撤权和祖先预算不重复算新发现。

| 问题 | 具体反例 | 修订与交付 | 验收 |
|---|---|---|---|
| 57. 首次安装预览没有可恢复定位 | 未建非默认数据根、Host未安装；plan退出后apply只给ID无法找回 | 发行§3.2固定用户控制元数据仅作投影，原HostAuthority协调首次根登记/原op；plan不建目标根，help/缺对象status零初始化 | AP13.09/.10；各持久提交点断电与跨入口恢复 |
| 58. 离线setup清单摘要自环 | setup内嵌含自身最终hash的外层清单，无法固定字节或断网信任 | 发行§4–5内部payload认证信封先签，容器封装后外层清单引用最终hash，禁止反向嵌回 | AP13.08–.10；仅setup断网与坏信封/坏payload |
| 59. 引用是真的但结论是假的 | 编译Artifact被说成板上通过，正确手册页被遗漏否定 | prompt§12 ResultClaimSet及知识§11支持/反证/条件，模型自评不成为可信事实；UI显示具体方法与未核实 | AP21.05、AP15.04、AP23.03/.09、AP28.04 |
| 60. 多Agent重复同一错误而相互背书 | 不同reviewer只看作者摘要，有同subject便都标passed | 工程§3.7实际读取/执行来源与独立run；§3.8冻结验证，模式§7有界自动review/debug，不能删测试或多数投票盖过失败 | AP16.01/.03/.05、AP19.04 |
| 61. 随机路由被误算成提示词提升 | baseline/candidate同alias实际不同模型，比较仍报告优化有效 | prompt§8.1复用ModelSourceEvidence与可比性判定；S17/S18同runner，已知漂移不自动归因，未知下游只限定观察 | AP21.03/.05、AP09.12、AP28.10 |
| 62. 芯片参数丢失条件却继续使用 | µA被读成mA、绝对最大当工作值、同die不同封装引脚/跨页脚注遗漏 | 知识§11参数记录的原值/量纲/类别/表格闭包/封装与条件，记忆继承适用限制；不完整不能生成确定动作参数 | AP15.01/.04、AP23.01–.03、AP28.05 |
| 63. 不执行脚本仍可被显示内容触发副作用 | Markdown远程图片外发、链接启动协议、串口OSC控制剪贴板 | UI§19统一内容/链接/终端策略，日志纯文本，真实网络/剪贴板/协议启动反例；F12/S16接入 | AP21.02、AP12.04/.08、AP09.06 |

自动跨Agent模型接入、写后review/debug、串口/网口/Wi-Fi资源为用户继续明确的需求，分别细化模型专项、模式专项及[资源专项](superpowers/specs/2026-12-05-agent-resource-access.md)。资源候选与实际支持区分；不会因目录列出CAN/BLE/原始块存储便承诺全部可用。上述措施减少可控错误传播，不能消灭模型幻觉或证明所有平台漏洞已找尽，仍须对应正反例和真实实例验证。

先补P0/P1必需的操作账本、事件恢复、文档/资源身份、权限/撤权模型，再编写依赖这些结构的功能。硬件具体驱动阶段证明寄存器副作用、DUT拓扑、休眠和测量不确定度；新平台接管前证明切换事务/恢复。

真实芯片/开发板/探针、仪器、SDK/工程格式、模型来源必须形成版本化支持矩阵，区分已验证/仅识别/未支持；用户尚未提供的设备不从示例推定。该外部输入依旧按HANDOFF分阶段收集。

“功能做全”按既有用户范围持续交付，不等于一次承诺所有芯片/仪器/远端业务。若R0发现本地工作台无法直接承接某旧功能，记录具体适配/受管旧服务/部署前提，需用户决定的范围保持待决策；不能藏在“后续完善”中自动关闭。

## 本轮续查：资源完成路径、证据接口与条件依赖

针对“再次检查spec”，并行审查资源、核验消费和交付依赖，确认以下4个具体执行断点。修订落入原任务包与189项AP子场景；未来升级/扩展接口是用户新要求，单列公共§23，不混入缺陷编号。

| 问题 | 具体反例 | 修订与交付 | 验收 |
|---|---|---|---|
| 64. TCP监听没有接入连接身份 | 两个peer接入同listener或同peer重连，仅open的connectionRef无法选择send/capture/close目标 | 资源§2–3区分listener/socket，每accept独立op/ref/claim与端点/来源；原事件/status恢复，listener stop fence冻结并收尾全部子连接；E10-B | AP06.01/.03：双peer、同peer重连、单子关闭、迟到accept不逃逸 |
| 65. WLAN正常完成依赖不可获得的请求因果 | 标准通知没有用户attemptId，即使API返回及profile/IP读回满足，强因果条件仍令正常连接永远unknown | 资源§6按微软WLAN文档分提交/目标观察/因果/原生收尾；普通observed-postcondition有冻结观察终态完成路径，真正未决保留原claim fence；严格因果缺能力执行前拒绝；E10-C | AP06.03：正常完成、漏通知、取消/外部介入、禁自动回退与可恢复占用；未运行无线实例 |
| 66. 反代与编排存在条件依赖环 | S03 runtime等S10，S04桥等S03，而S09/S10硬等S04整包；无条件图检查仍可通过 | S计划补S03-A/B、S04-A/B、S10-A/B最小前置/输入/文件/测试/排除范围，S09/S10明确消费S04-A；EXECUTION/PARALLEL同步调度证据 | AP09.02/.04/.08/.09、AP21.03/.05、AP16.03/.05/.06；合法路径S04-A→S09→S10-A→S03-B→S04-B，部分交付不关闭整包 |
| 67. 核验引用类型冲突且强依赖聊天 | prompt要求独立Check，knowledge/memory仍给Set+局部claimId；手动知识/记忆没有session/response只能造假对象 | prompt§12统一v2 ClaimAssessmentReference，Check绑定不可变Claim/subject与真实核对操作；Set仅聚合；knowledge/memory导入同一类型，旧版只读/重核且摘要单向；S09→S17/S18 | AP21.05、AP23.09、AP28.04/.10：无聊天人工/确定性正例、错命题/subject、Check/Set错型、未来schema和输入输出摘要环拒绝 |

未来扩展设计明确ModelProvider、工程/设备/测量/知识adapter、命令/模式与声明式面板在原服务中的接入位置；合同精确版本协商、旧客户端配置保真、插件drain/迁移/回退和同版开发文档按公共§23及F04/F11/F12/S06/S12/S15/S16执行。独立交叉复审发现的新旧包路径表述已统一为原`packages/extension-host`；S06/S12复用F10已交付域，不反向等P6整包。新增接口仍待实现，不能据此声称已可热升级或支持所有未来设备。

本轮累计67项编号规格发现，53个任务包、31组189项AP数量不变；所有平台AP仍未执行。文档/解析器检查只证明其限定范围，不证明条件分支已ready、真实WLAN行为、模型效果、安装迁移或硬件可用。

## 本轮续查：动作可用性、构建定位与模型请求

OMP已在R0执行旧包/工作树核对，本轮按用户要求继续优化规格，分别委派UI、构建/系统、模型审查。下面4项均有明确反例；没有将已有命中、权限、usage归一、远端取消等规则重复计数。定义仍落入原53任务包、31组189项AP，未新增功能包或改变当前执行批次。

| 问题 | 具体反例 | 修订与归属 | 必需验证 |
|---|---|---|---|
| 68. 多action命令只能返回一个enabled | 同一session.mode的query允许、apply不可用，但availability只接commandId/context，两个按钮输入完全相同 | 命令§2.1绑定命令版本/action/参数及查询关联；目录总览与具体动作分开，帮助分支化；UI局部选择/输入revision不冒充权威资源版本；F04/F11/F12/S06 | AP12.08、AP25.01/.02/.04：同屏query/apply不同且正确，换参数/窗口旧响应不覆盖，查询零业务副作用 |
| 69. 并行/远端构建错误可能跳错文件 | 两个编译cwd分别输出同一个../src/main.c:10，现有path/range/tool/sourceDigest相同；临时远端目录删除后无法重建归属 | 构建§3.3.1补BuildDiagnostic生产上下文、BuildSourceMapping及精确manifest/snapshot字节身份，系统专项引用同一规则；E03/E04/E19 | AP04.01/.06/.07、AP29.09/.10/.14：两cwd、交错日志、路径大小写、生成/依赖、删远端与新编辑；未唯一定位保留raw且不自动修复 |
| 70. 工具参数完整被误当作执行许可 | 模型API adapter得到完整合法JSON便派发工具，随后provider发incomplete/error或断流，错误虽记录但副作用已发生 | 模型§10.4.1冻结四协议终态与完整工具集合判据；§10.4.2单列runtime桥的完整停驻调用边界，候选与可执行事件分开，当前取消/模式/授权在准入复验；F09基础、S01四协议、S03桥 | AP09.02/.08、AP02.01/.03、AP19.06：API完整JSON后异常/第二工具截断/取消竞争零派发，正常终态各执行一次；runtime停驻→结果→继续可完成 |
| 71. 多轮模型循环没有逐次请求操作身份 | 父prompt P含R1/工具/R2，新上下文若复用P则摘要冲突或第二轮预算漏计；临时新ID无持久关联则迟到usage/取消串轮 | 公共§10.1.1复用Journal持久ModelRequestLink，子请求有稳定序号/op/冻结Context/绑定及原始事件，父只聚合；F08/F09先实现，S01/S04/S10消费 | AP02.01/.03/.04、AP09.05、AP16.02：两轮两笔不双计、迟到usage归原请求、重复父查询零发送、轮间崩溃/取消不重放 |

并行执行改进见EXECUTION§8.3及PARALLEL§3：开发派单保留实际必读章节快照，规格变化按真实依赖判断继续/重验/重派/冲突；不篡改旧派单或测试。当前R0文件基线的`post-freeze-drift.json`已显示文档变化，不能把整文件hash变化一律当成旧包证据无效，也不能由此推断新协议已验。此为开发交接流程细化，暂由主Agent人工核对，不宣称已有自动门禁。

交叉复核同时保留正常路径：availability不要求尚未由preview产生的领域计划；诊断能确定文件但无法确定列编码时允许打开冻结字节并令range=null；模型API终态门槛不阻塞MCP/ACP/app-server正等待的工具调用。原生桥使用ToolEventSource.agent-runtime的bridgeCallRef，隐藏内部生成不造模型子ID，独立probe/research/evaluation不造聊天会话。相关分支在原包补正反例，不另加产品服务或AP编号。

本轮编号累计71项；当前实现进度仍以HANDOFF为准，本段只记录规格差异，不覆盖OMP维护的F01/F02执行记录。下游只加载与所派步骤有关的修订；旧工具箱鼠标实例仍由F02实际复现，以上spec不能证明已修复那个具体问题。

本轮静态验证：`check-agent-context.mjs`覆盖41份上下文文档、53个任务包和全部189项验收引用，零失败；专用文档检查覆盖40份主文档及3份支持文档，核对编码、代码块、相对文件链接、71项发现及31组189项AP，零失败。`node --test tests/agent-plan-dependencies.test.mjs`五项通过，`git diff --check`退出0。证据保存于`artifacts/chipdeck-spec-workflow-review-20261205/`，最终检查记录各文件实际摘要；并行实现可能随后更新执行记录，不能把该快照推断为持续有效。自动依赖检查只覆盖无条件前置，条件分支由上述交叉复核及实际派单继续核对。未执行应用、真实模型、硬件、GUI或配置迁移测试，平台AP状态未改变。

## 本轮续查：恢复可达性与反代实施细则

用户要求继续检查spec，并指出反代细节不足。本轮三个subagent分别审查配置迁移、安装/备份恢复、工程编辑；随后专项细化反代并交换复核。以下5项给出明确反例，保持原53任务包、31组189项AP；不修改OMP的执行状态、代码或历史验证。

| 问题 | 具体反例 | 修订与归属 | 必需验证 |
|---|---|---|---|
| 72. 备份与恢复缺少定位输入 | previewBackup无目的地；另一账户仅有复制来的完整备份，没有本机backupId，无法调用previewRestore或重映射工程 | 数据§1 typed请求、catalog/external locator、显式目标/外部映射及空目录/受管staging/待建身份；F04/F10/S13/S16 | AP13.05/.09：异卷备份、无catalog跨账户恢复、预建空目录/新根、换源/祖先/映射拒绝，原op核对 |
| 73. 含秘密配置无法同时保密与逐字节恢复 | 原JSON同时含endpoint/key，脱敏备份不能恢复原格式，原文备份违禁；同binding刷新后旧key还可能失效 | 公共§14.1 ProtectedConfigurationPreimageRef由原Host凭据服务保护原字节与封存secretVersion；普通备份仅不可移植依赖引用；S02/S14/S15 | AP09.03、AP10.02/.03/.05：原字节恢复、保护材料/旧版本失效拒绝、日志/普通备份零secret；源变化不重猜 |
| 74. 文件路径变化后打开文档仍可能指旧位置 | clean的a.c改名b.c后继续在原标签保存；目标虽无磁盘文件却已有未保存新文档 | 工程§2/§3.2的bindingRevision/state、两端expectedDocuments、同次bindingCommit及崩溃核对；E01/E02/E21与UI | AP03.01/.04/.05、AP30.03：改名后保存、case-only、deleted另存、目标buffer冲突、磁盘成功而绑定未提交不重跑 |
| 75. 取消结算被保留的静态目录阻塞 | Host已证明进程/端口/写者停止，但为保留kkicad变异证据而留目录，原文字仍禁止settled | 项目接入§4分executionSettlement与cleanup，静态保留沿原pin/容量/清理；E22-B | AP31.03/.06、AP13.06：已停目录retained、删除失败cleanup-required均可结算，未知写者仍保留claim |
| 76. 反代缺首次来源创建及跨HTTP工具结果关联 | 原配置只收已有bridgeBindingRef；外部caller收到runtime工具后，下一请求无法证明属于哪个source turn；许可回调误作工具委托 | 独立反代专项§2–8补typed绑定/认证/发布、公开route、执行者互斥、native-tool-id与runtime-v1；复用原ModelRouter/Journal/Host；S01–S04/S14/S15 | AP09.01–.09、AP02.05、AP19.06、AP22.01/.02：首次接入闭环、普通客户端与扩展分别续接、跨来源/重复/ACK未知零错送和重执行 |

[反代专项](superpowers/specs/2026-12-05-agent-model-bridge.md)补逐来源矩阵、认证profile及唯一刷新者、HTTP方法/路径/参数、公开模型与原模型映射、流/非流和协议不兼容处理、错误码、预算与恢复、UI/CLI步骤及文件/测试归属。Codex/Claude/Gemini按实际账号模式/CLI版本/执行语义分别验；Magpie/CLIProxyAPI是固定研究依据，不是已移植或实测声明。普通客户端可走已验证的原生call ID续接，显式runtime协议用于另行核验的恢复能力；未保持ID的组合明确受限，不能一律要求所有客户端改造，也不能按文本前缀猜会话。

交叉复核修正了三类正常路径：空目标目录不伪造业务revision；可移植备份明确排除受保护前像正文而仍能恢复普通历史；工具候选完整性不等于平台必须执行，external-client与platform互斥，非流式响应不等待SSE专用结束标记。控制面认证/目录/健康新增purpose沿原Egress schema迁移，旧策略不默认授新权。上述为同轮集成校正，不重复增加编号。

编号累计76项。规格前后字节快照、摘要、受影响任务及静态验证保存于`artifacts/chipdeck-spec-recovery-review-20261205/`；只覆盖本轮必读文件。HANDOFF/IMPLEMENTATION由OMP继续维护，本轮不回填旧派单或把新要求算成已通过。没有执行真实账号登录、反代/模型请求、应用UI、硬件、配置迁移或安装恢复。

本轮验证通过：上下文检查覆盖42份文档、53个任务包和全部189项AP引用，525处相对文件链接无缺失；专用文档检查覆盖41份主文档/3份支持文档，编号76项及31组189项AP一致，编码/围栏/文件链接/空白检查零失败。依赖解析器5/5通过，git diff --check退出0；后者不覆盖未跟踪新文档，已由直接文档检查补验。自动依赖检查仍仅覆盖无条件包前置，三条反代交付分支及正常/恢复时序由交叉复核核对，未称产品测试通过。

## 本轮续查：反代首接、发布与客户端恢复

用户要求继续优化spec。本轮三个subagent并行检查来源接入、协议续接和任务/命令接线，主Agent推演大批次与过期游标恢复，再交叉复核。下面4项有独立可复现反例；仍在原53任务包、31组189项AP内补子场景，不改OMP当前实现状态。

| 问题 | 具体反例 | 修订与归属 | 必需验证 |
|---|---|---|---|
| 77. 路由与配置可各自指向不同合法来源 | route展示已验证A/external-client，configuration的provider却绑定另一账号或runtime B；两者Schema单独都合法 | 模型§2、反代§5从配置权威解析唯一source/subject，重复字段只作一致性断言；S01/S04 | AP09.04/.07/.08：A/B同名、协议/执行类型/凭据/网络错配在预览/发布/派发前零发送；合法桥入口与远端地址映射可用 |
| 78. 只有来源进程启动接口，直连无法取得网关监听 | 已验证direct API没有Agent binary，publish-client后无listener配置/启动目标或真实base URL可供迁移 | 反代§3/6/9分source-process与gateway-ingress，配置listenerRef与实例claim/baseUrls分开，停机范围明确；S03/S04/S14、F11壳 | AP09.07、AP22.01、AP10.02：direct API完整接入，两来源共享监听停一源不误停另一源；占端口/旧实例/未启动不伪ready |
| 79. 合法完整工具集合超事件上限且过期恢复无可调用读口 | 256KiB合法参数加ID/token/envelope超过256KiB event；客户端拿到内部Artifact ref或过期cursor却无HTTP读取合同 | 反代§7.3 snapshot与export沿原Journal/Artifact实现，同水位、摘要/有界分块、原client/op读取权；S03-B消费公共§10.2 | AP09.02/.08、AP02.05：大batch正常收齐、断线过期快照、跨UTF-8、错摘要/混水位/撤权；不重建turn、不重执行工具、不延长期限 |
| 80. 新用户轮次允许复用来源session却无选择协议 | T1工具完成后T2携完整旧历史和新user输入，接口无session handle而要求启动/复用；可能猜错会话或重跑历史工具 | 反代§7首版新根固定fresh session，仅同turn经call/token续接；adapter证明静态历史完整初始化，不能丢历史；S03-B | AP09.02/.08：T1→T2上下文正确且旧工具执行0，同client两段独立会话隔离；无法初始化组合明确未兼容 |

同时细化既有76而不重复计数：source执行subject与当前publication/fence分开，B@1草稿经C@1测试后B@2纯发布可沿原证据/引用正常调用，disable覆盖所有旧引用；行为变化产生新subject，secretVersion轮换不冒充换账号。首接CLI先model.manage draft拿真实configurationRef再test，不能将source binding冒充模型配置。原生停驻响应按固定协议核必填usage等字段：未知不能填0或等最终turn形成互等，不具能力的组合在发布前受阻，已验可省略路径/显式扩展分别保留。

原§2.1/模型执行subject按行为字段投影计算，不包含证据/自身引用/发布状态，避免摘要环；未认证草稿、声明能力和未执行探测允许缺subject，真实探测/发布/实测必须具备，避免反过来堵住首次接入。网关静态配置、实际监听、客户端已加载和真实模型请求是四个事实，UI及命令帮助分别展示。S01先交可调用saveDraft和subject生成，S04-A交路由，S03-A联调监听，不反向把S03整包设为S04-A前置；runtime仍按S10-A→S03-B→S04-B推进。

本轮累计80项编号发现。前后文档字节/摘要、任务影响及静态检查证据保存于`artifacts/chipdeck-spec-bridge-flow-review-20261205/`。HANDOFF/IMPLEMENTATION保留OMP维护的动态状态；这里只说明待实现合同，不回填平台AP通过，也不声称真实provider、客户端、监听、GUI或配置迁移已经验证。

交叉复核还补齐两处接线：无binding的direct来源由原模型publish/CAS事务建立准入，S04-A不等待S03，后加generic包装不覆盖当前状态；runtime-v1的cursor编码/HTTP传递/缺省回放与StreamReset/EventGap沿公共流合同。静态验证通过：上下文检查42份文档、531处相对文件链接、53任务包及189项AP引用；专用文档检查41份主文档/3份支持文档、524处相对文件链接、80项发现及31组189项AP，零失败。依赖解析器5/5通过，git diff --check退出0；未跟踪文档另由直接检查覆盖。链接检查核文件存在，未验证所有锚点/外部站点；自动依赖检查仅覆盖无条件前置，具体分支仍按本轮交叉复核和实施证据判断。

## 复审限度

### Codex接手后的七项语义修订

本轮用户提供七项审查，已逐条核对原文；以下是规格修订与执行归属，不是实机复现或产品通过结论。F04有关代码仍按双端复核/门禁收口，动态状态由HANDOFF维护。

| 问题 | 原缺口 | 修订与归属 | 必需验证 |
|---|---|---|---|
| 81. E02/E03验收形成隐含闭环 | E02需要真实新构建清单，E03执行器又等E02 | E02交恢复屏障/最终冻结清单及fixture reader，E03消费并实际构建；无条件依赖仍E02→E03 | AP03.05：partial阻挡读入，keptPartial后真实构建恰好消费A-after/B-user；两层证据分列 |
| 82. 输入状态没有事件同步 | phase变化不足以更新另一窗口输入开关/代际/队列 | 公共§10.2/M1新增input-invalidated及最低快照水位，F04双端类型/接收器，F07/S10同提交发布 | AP02.03/.06、AP12.07：A取消、B不断线立即禁新提交；旧快照/旧代际不得重新开放 |
| 83. 远程媒体直传可偏离冻结内容 | provider晚抓可变URL导致摘要不对应实际输入 | 反代§6限封存字节或证明只服务同封存字节的受控不可变地址，S03/S04接原Content/Egress | AP02.08/AP09.02：prepare后URL变更、重定向/过期/错hash零静默替换，正常封存输入可达 |
| 84. 终端交接缺计数恢复 | 新writer不知道下一输入序号与resize水位 | 公共§2.3按完整target计数，Snapshot必填水位/冻结；移交核旧lease并返回同水位快照，F04–F07分层实现 | AP12.04：接续不重置、旧lease拒绝、partial/unknown不因交接解冻，已预约输入能按原身份结算 |
| 85. steer新操作与原循环归属不明 | 新prompt ID接入旧attempt却未定义模型/取消/费用归属 | 公共§16.5定义steer-contribution及根prompt链、Context来源、派发前撤回/派发后根范围取消、终态与预算去重；S10-A实现 | AP02.03/.04、AP16.02、AP12.07：多贡献单循环，迟到事件不串归属，unknown保留，单次费用 |
| 86. S08索引选型缺生产者 | 使用并未由P0任务生产的固定adapter | 总spec§7.2与S08明确本包选型/固定版本、兼容/规模/许可及交接，不等待虚构P0产物 | AP15.03/.05：真实运行时兼容、规模/恢复/离线及许可记录，未选定不虚称可用 |
| 87. V4命令缺必填Phase | 独立包验收命令不能运行 | V4显式-Phase product，source产物不得代验成品 | AP13.01/.03：执行实际产品构建并绑定最终package manifest，缺组件明确失败 |

用户随后确认产品主流程与FPGA/PLC范围、五项优先特色、后续生命周期接口；这些是新需求，记录于总spec§1.2–1.4及对应领域包，不混入上述缺陷计数。版本/logo出口归品牌规范F11/F12/F13/S16；图标导出通过不等于实际窗口、安装器或GitHub发行通过。

后续讨论已将命令扩展、完整编译、无板软件仿真、性能优化和更完整的图形工作台细化为[专项spec](superpowers/specs/2026-12-05-commands-build-simulation-performance.md)与[UI规范](superpowers/specs/2026-12-05-agent-platform-ui.md)。CubeIDE/Keil/IAR原生构建纳入六类adapter范围，按已安装版本、许可、真实工程逐能力验证；不能仅凭识别工程就标已支持。上一轮新增22项，本轮新增13项，全部保持未执行。

还需要划清的可选产品范围：固件签名/安全启动与OTA回滚、量产烧录/唯一身份与校准。这些没有经过工具/设备验证，不从“STM32/ESP32支持”推断全部已包含。先在支持矩阵中登记实际需求，必要时增加独立子spec与验收，不能由执行者悄悄承诺或宣称已支持。原New API/CCS等已有承诺仍按LEG账完成，不能借此变成可选项。

本次为文档和实现边界审查，未执行新平台代码、真实模型或设备。补充契约不证明驱动/第三方API可用；P0兼容试验、实际工程和设备测试仍是必要证据。后续发现新边界时更新契约/计划/验收三处，不仅追加一条功能名称。

## 2026-12-05：本地系统构建与范围映射补正

用户确认整体复审结论后的限定修订，独立于上述1–87历史编号；不重写旧审查或已完成子范围的证据，也不增加任务包/AP编号。

| 修订 | 变更章节与归属 | 后续实施/验证责任 |
|---|---|---|
| 本地MCU系统构建缺执行器引用生产链 | 系统集成§3/§6/§11、构建命令§2.5及CHIPDECK-COMMANDS指南；E18步骤1/3/5/8/9与E19共享schema；AP29.02/.06/.14 | local-host与Linux分支分开，原环境服务/认证Host生产不可变引用；纯CLI通过配置回执公开的构建单元目录选择单环境简写或buildId环境映射，完整预览输入归一后才冻结，执行不重解析。无WSL/SSH、同Host多domain共享组件而不同环境正例及引用冒充/错单元/平台/身份漂移反例由E18验证，远端语义由E19保留 |
| 四领域总览未同步 | 总spec§6、总计划阶段表/P3-F/P5-J、PARALLEL§4、HANDOFF阶段/外部输入表；E22/E23/E24及AP31/AP32/AP33 | 回填已有画像/仿真/厂商工具/指定设备分层，不改包前置或扩张设备支持声明；缺许可/设备/现场条件只阻对应分支 |
| 源码状态陈旧 | 总spec§3 | 固定Pi版本/提交/许可不变，动态源码/成品验证状态引用HANDOFF；不重复执行或重新认证F03 |
| 总表漏项未被门禁发现 | check-agent-context范围检查与独立行为测试 | 从实际验收项推导组集合，只计指定总表的验收列；漏项、错组、表结构错误及旁文伪覆盖应非零退出，完整映射通过；不替代语义审查/条件依赖调度 |

前后原文、文件SHA256、影响及本轮验证记录保存于`artifacts/spec-corrections-20261205-FoswbP/`，索引为`spec-change-report.json`。这是规格编辑交付，不是执行者原派单的替代：E18/E19消费者在下一接口交接时须核对新schema与AP断言，并沿EXECUTION§8.3对自己的冻结派单记录影响；本轮未读取或重写其历史派单。F05当前操作账本实现及独立UI原型不在修改范围，HANDOFF页首状态保留，不能因本轮文档检查通过替它们关闭任务。最终验证结果以该目录实际日志为准；未运行本地编译器、Linux helper、模型、UI或设备验收。

2026-12-06收口：构建契约独立复核纠正了单环境、共享组件映射和CLI预览schema三个问题，最终限定静态复核无新发现，不代表实现已通过。检查器复核发现缺首/尾竖线静默截断与API/mapping后缀误拒，实际CLI回归先红14项、逐项修复后通过；最终89项范围测试加5项依赖测试94/94通过，并经独立复跑。真实文档检查45份、565链接、55包、205项验收及33组总表映射通过，未核验语义覆盖或条件调度。HANDOFF页首在并行工作中更新为F05完成/下一包F06；本轮不修改或重新认证该状态，保存原始快照与最终并行差异说明。

## 2026-12-06：核心必交付与可选运营接入的范围划分

用户指令为“按这个方向调整spec和计划，保留四领域能力、模型接入和配置迁移，不删除旧代码和数据”。本次只调整交付边界与入口组织，不新增任务包、不新增AP编号、不改205项计数，不删除旧代码、配置、业务数据或历史证据，也不回填F01基线或改写历史测试状态。上文“原New API/CCS等已有承诺仍按LEG账完成，不能借此变成可选项”属历史审查记录，本次不重写；对支付收款、商业订阅售卖/订单、媒体运营与通用业务管理的全量替代承诺由本节覆盖，模型接入、认证/凭据、路由/权限/健康、用量/费用预算、原生客户端配置与真实迁移/回滚仍为必交付。

| 变更 | 变更章节与归属 | 后续实施/验证责任 |
|---|---|---|
| 确立core-required/optional-external划分 | 总spec§1决定7、§1.1新增2026-12-06小节、§6 AP10/AP11行、§9历史缺口条款；UI§1前新增入口合并与模型设置段落；契约§14首两段 | 四领域、模型接入与配置迁移保持必交付；可选运营项须用户显式选择外部服务/扩展及确切版本流程后才另定适配与验收，未选记“可选未接入”，既非通过也不阻核心发行 |
| 迁移与范围矩阵改为逐行为分类 | flash-services-release范围段、S11标题/边界字段/步骤1/3/6/8及场景表、S15步骤1与场景表、S16标题/边界/步骤1/2 | S11维护scopeClass并与测试状态分列；S14/S15预览逐字段显示映射或不导入原因及原值保留位置；S16的full-product按冻结发行范围解释，core-required缺口不得改标可选 |
| 底座与路线计划同步 | flash-foundation范围段、F12步骤4a-i、F13停止条件；pi-agent-platform-development全局约束、P6映射步骤与R0复审补充行；flash-engineering范围段与E22验证/证据 | F02只修旧WPF迁移期实际使用、安全/数据、取消恢复与迁移阻断，不平行扩建完整新UI；工具能力并入编辑器/任务/设置并保留原commandId可达 |
| 验收与协作入口同步 | ACCEPTANCE范围段、AP10.04、AP10.06、AP11.03；LEGACY-GAPS追加段；HANDOFF页首范围决定、外部输入两条、阶段8与发行说明；PARALLEL导语与S16波次行；github-distribution§2 full-product解释；CHIPDECK-COMMANDS§3帮助/迁移说明 | 工具入口合并后仍需真实指针/键盘/CLI验证；可选未选须断言零可执行入口与零后台任务；旧入口退役须先完成新入口映射、真实迁移/回滚与适用验收，再另行确认 |

受影响包/子步骤：F02、F12、F13、S11、S14、S15、S16；受影响AP/LEG：AP09.04、AP10.01–AP10.06、AP11.01–AP11.03、AP12.08，LEG-01–LEG-06、LEG-09、LEG-11。未波及的当前任务（尤其并行中的F05/F06、UI原型）依据：本轮未改动其输入契约、协议schema或操作账本语义，HANDOFF页首F05/F06状态原样保留、未重新认证。

旧新文件摘要（SHA256前12位，完整值与前后对照见`artifacts/spec-scope-20261206-5AMSqU/file-hashes.json`）：HANDOFF 5aca733ae6ac→c55f5d843339；LEGACY-GAPS f68ff908bfd3→30d8787565a2；ACCEPTANCE 524a612b515a→1a4cf93a651e；PARALLEL add6d8f677da→f49504cf5dba；总spec 062600dbea56→374ead19171f；UI b086123c0848→c1fe4da4fa40；契约 bc16b2ce4d0a→3a592558edd8；github-distribution 5e5e5ccbd3c8→39472e3f7fd6；pi计划 38168dcabd1d→e449046ba749；flash-foundation 3900212d7c44→9de4df51e7ef；flash-services-release 97410bdf2655→920a7a103d99；chipdeck-brand-commands 01647785071e→336eab3cbfd5；local-project-integration 5a4e7b54cbd8→03b6ad97b155；flash-engineering c78b524e23a8→02be3f71f0fe；CHIPDECK-COMMANDS 61639553a7d8→30ae11aa7504；本文件改前 dad1eed682d2，改后值记录于同目录file-hashes.json。

验证证据：`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs` 94/94通过；`node scripts/check-agent-context.mjs` 退出0，45份文档、566链接、55包、205项验收、205项被引用、33组required/feature/stage映射一致、`failures[]`为空；`git diff --check` 无空白错误。链接数由565增至566，来源为github-distribution新增的一条总spec相对链接。本轮只做规格编辑与文档一致性检查，未运行本地编译器、Host、模型、UI或设备验收，不构成任何AP通过证据；语义覆盖与条件依赖调度未由该检查器验证。原始快照、状态与差异见`artifacts/spec-scope-20261206-5AMSqU/`。

## 2026-12-06：全部注册命令的中文释义强制项

用户指令为“各种斜杠命令应该都要有中文释义吧”，并确认采用“全部注册命令强制中文，缺失即拒绝注册”。本次只补齐命令帮助的语言约束，不新增任务包、不新增AP编号、不改205项计数，不删除旧代码、配置、业务数据或历史证据，也不回填F01基线或改写历史测试状态。改前核查确认原规格只规定帮助必须解释哪些要素、未规定语言：品牌规范§3仅要求错误页优先中文，UI§15.6只要求产品摘要用清楚中文，命令专项§2.1写“显示名称可以中文”，AP25.02只核对要素完整与definitionDigest绑定，因此核心命令、扩展贡献、斜杠补全候选与目录项的中文释义此前没有强制依据。

| 变更 | 变更章节与归属 | 后续实施/验证责任 |
|---|---|---|
| 确立中文释义强制项与拒绝规则 | chipdeck-brand-commands§3新增“中文释义强制项（2026-12-06）”段；§3未知命令句补“或缺中文释义”；§5新增只给英文/缺中文贡献的结果行 | F04拥有schema，F11/F12消费，S06校验扩展贡献；释义随同版schema与argumentBindings进入definitionDigest，改释义即改定义版本，旧帮助不作授权；缺项、非中文或与同版schema不一致返回InvalidCommandDefinition，该贡献不进可执行注册表、不生成空handler，只显示原ID与缺失字段、不猜译文 |
| 命令专项与领域专项对齐 | commands-build-simulation-performance§2.1由“显示名称可以中文”改为必须中文并指向品牌规范§3；§2.3的CommandHelp落地句补“释义字段必须中文，缺失即拒绝注册”；fpga-plc-engineering§7补`/fpga`与`/plc`的CommandHelp中文要求 | 核心命令与扩展贡献同一标准，不因来源是插件或领域包放宽；commandId、别名、flag、错误码、路径、型号、版本与第三方专有名词不翻译，`examples[].invocation`保持真实可解析语法 |
| 验收、界面、计划与手册同步 | ACCEPTANCE AP25.02输入与结果补中文释义断言、AP25.04补升级后失去中文按撤权/重新注册；UI§15.6新增斜杠/命令面板/帮助页/CLI同源中文释义段；flash-foundation F11步骤1与F12步骤4a；flash-services-release S06步骤4与S18步骤8；CHIPDECK-COMMANDS导语新增手册与注册表同源说明 | 补全候选在ID之外带中文说明与当前不可用原因，目录分组标题与状态文案用中文，`registered`/`actionNames`保持原样；手册缺中文或与注册表不一致属文档缺陷，不替代注册表释义；实际指针/键盘/CLI与扩展升级证据仍由对应包留证 |

受影响包/子步骤：F04、F11、F12、S06、S18、E23、E24；受影响AP：AP25.02、AP25.04（条文已改），AP25.01的登记校验受本轮规则影响但条文未改。AP12.08已有“中文错误有解决入口”，本轮未改。未新增任务包或AP编号，205项验收与55包计数不变；并行中的F05/F06及UI原型不在本轮范围，HANDOFF页首状态原样保留、未重新认证。

旧新文件摘要（SHA256前12位，完整值与前后对照见`artifacts/spec-zh-help-20261206-7XmQdR/file-hashes.json`）：chipdeck-brand-commands 336eab3cbfd5→5cb399f2bd56；commands-build-simulation-performance afcdd883203b→365df33c8e1a；ACCEPTANCE 7a3910d6d5af→b9241a49dba2；UI c1fe4da4fa40→afef8cc1da5d；flash-foundation 226ec6ff27b9→43ee42175f06；flash-services-release 920a7a103d99→ef195f1678e1；CHIPDECK-COMMANDS 30ae11aa7504→b5f02a1974d7；fpga-plc-engineering c4e8b5c328da→4f1f8ec8ffe1；本文件改前 b80fd09a4461，改后值记录于同目录file-hashes.json。

验证证据：`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs` 94/94通过；`node scripts/check-agent-context.mjs` 退出0，45份文档、566链接、55包、205项验收、205项被引用、33组required/feature/stage映射一致、`failures[]`为空；`git diff --check` 无空白错误。链接数保持566，本轮未新增相对链接。本轮只做规格编辑与文档一致性检查，未运行本地编译器、Host、模型、UI或设备验收，不构成任何AP通过证据；语义覆盖与条件依赖调度未由该检查器验证。原始快照、状态与差异见`artifacts/spec-zh-help-20261206-7XmQdR/`。

## 2026-12-06：父子Agent委派的工具面、结果回传与子Agent定义

用户指令为“补充完全”，对象是本轮答复指出的四处缺口：模型如何发起委派、子任务结果如何回到父模型、缺少嵌套深度与扇出上限、没有可复用的子Agent定义。本次只补齐既有契约§18执行树的缺口，不新增任务包、不新增AP编号、不改205项计数，不删除旧代码、配置、业务数据或历史证据，也不回填F01基线或改写历史测试状态。改前核查确认：原§18只有服务方法delegateTask与“父runtime返回或模型说完成不能使父任务整体成功”一句，总spec§6.1工具清单没有委派工具，唯一线索是模式专项§2中ask禁止委派执行；S10用例已含孙任务但未设深度上限；Pi v1.7.0自带的subagent只是示例扩展（另起pi子进程、并行最多8任务4并发、子用量不计入父会话），与产品“不依赖全局pi、子额度计入父预算”的要求不符，不能直接采用。

| 变更 | 变更章节与归属 | 后续实施/验证责任 |
|---|---|---|
| 委派工具面与批准点 | 契约§18新增18.1，§2的WorkspaceService方法补awaitTaskRuns；总spec§6.1工具清单与§7.1；模式专项§3新增委派段；UI新增§3.3；S10文件段与步骤9 | 模型只能经ToolBroker调用task.delegate/task.await；七步准入在登记前拒绝；suggest只出提案、preview-then-execute逐次预览批准、within-grant-auto仅限冻结allowedDelegations且缺省为空。F09原owner交接工具registry、F11贡献task.*命令；两工具在S10-A验证前不注册。由AP16.03/AP19.04新子场景验证 |
| 结果回传、等待与槽位让出 | 契约§18新增18.2；UI§3.3；S10步骤9与场景表 | settle（缺省）与registered两种await、task.await按确定标识幂等且超时返回pending、有界ChildRunReport（初始候选32 KiB）、未处理结果阻止completing且不自动续问、autoClose须用户或冻结条目确认、awaiting-descendants让出槽位并从检查点恢复；摘要上限由S10实测后锁定 |
| 深度、扇出与累计上限 | 契约§18新增18.3；模式专项§3；S10场景表 | DelegationLimits随树根冻结，祖先只能收紧；初始候选深度2、单父并发4、单树累计32，可取范围已列，数值由S10实测后锁定；超限在登记前返回DelegationLimitExceeded，重开或换定义不重置累计 |
| AgentDefinition | 契约§18新增18.4；总spec§7.1；模式专项§3；UI§3.3；S10文件段与步骤9 | PromptService沿模板流程拥有定义，只引用已有role模板、模型角色策略与工具上限；首批内置developer/reviewer；不自动发现用户或工程目录，project作用域须显式启用；导入Pi/Claude Code frontmatter逐字段预览且零执行。公共schema增量由F04原owner按§23发布新版本后S10接入 |

受影响包/子步骤：F04（仅新增schema字段的后续发布，已完成门禁不失效，F05/F06不以这些字段为完成条件）、F09（工具registry交接）、F11（命令贡献）、S06（扩展中心提供定义入口，数据与校验归PromptService）、S10（主要落地）、E21（OwnershipManifest建议经delegateTask接纳的方式不变）；受影响AP：AP16.03、AP19.04（仅补子场景，输入与结果列已改）。桌面新面板文件归S10，不要求F12改动。未新增任务包或AP编号，205项验收与55包计数不变；并行中的F06及后续底座包的输入契约、Host/账本/Journal语义未改，HANDOFF页首状态原样保留、未重新认证。

旧新文件摘要（SHA256前12位，完整值与前后对照见`artifacts/chipdeck-spec-delegation-review-20261206/file-hashes.json`）：契约 3a592558edd8→c1dcb958729e；模式专项 099d24b9c19a→1c48c0ca7320；总spec 374ead19171f→0e9586432858；UI afef8cc1da5d→8af2c9bce5ac；flash-services-release ef195f1678e1→e2e1aae96364；ACCEPTANCE 6ee93bdb85ed→de9315d1113e；本文件改前 4ded3ceca276，改后值记录于同目录file-hashes.json。UI的前后差值含并行会话同轮写入的§11.1（BetterSPICE参考的工程交互），本轮只对§3.3负责；其余五份的差值仅为本轮改动。

验证证据：`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs` 94/94通过；`node scripts/check-agent-context.mjs` 退出0，45份文档、571链接、55包、205项验收、205项被引用、33组required/feature/stage映射一致、`failures[]`为空。本轮新增与修改的行不含相对链接，571含并行会话同期的其他改动。各文档换行风格保持原样（契约、模式专项、总spec、UI、flash-services-release与本文件为LF，ACCEPTANCE为CRLF），无混用；新增与修改行无尾随空白和制表符。这些文档未纳入git跟踪，`git diff --check`不覆盖，已用直接检查替代。本轮只做规格编辑与文档一致性检查，未运行本地编译器、Host、模型、UI或设备验收，不构成任何AP通过证据；语义覆盖与条件依赖调度未由该检查器验证。原始快照、状态与差异见`artifacts/chipdeck-spec-delegation-review-20261206/`。

## 2026-12-06：开源参考候选补充二：器件资料、硬件格式、开源工具链与资料摄取

用户指令为“补充进spec”，对象是本轮答复列出的、开源参考记录此前未登记的候选资源。本次只按参考记录的既有规矩登记候选（公开`git ls-remote HEAD`固定提交、按该提交读根目录许可证与README、写明用途与边界），并在相应专项和计划包各补一句引用；不新增任务包、不新增AP编号、不改205项计数，不改契约、会话协议或执行策略，不删除旧代码、配置、业务数据或历史证据，不安装依赖、不运行任何候选。改前核查确认：参考记录已有Pi、Renode、QEMU、pyOCD、labgrid、Perfetto、PlatformIO、Yosys、Verilator、OpenPLC、Beremiz等三十余项，本轮只收此前未登记者；总spec§7.2只写“官方来源索引+按型号安装包”，AP23.01要求导入SVD但没有来源工具；知识专项只写“local-only用本地路径”，没有指定提取、嵌入或索引引擎；FPGA/PLC专项§1.3的OpenPLC候选没有版本。

| 变更 | 变更章节与归属 | 后续实施/验证责任 |
|---|---|---|
| 候选登记 | 参考记录新增“工程资源候选补充二”及四个子表：器件资料、硬件格式与资料摄取11项，FPGA与PLC开源工具链13项，固件生态与Agent互操作13项，评估后暂不列为候选3项；每项含固定提交、实际读取的文件与许可、对应任务和采用边界 | 全部是原F/S/E包的候选输入，缺省未验证。真正接入前固定发行版并补逐文件、依赖、模型权重与厂商资料的许可，以及Windows和实际目标的正常、失败、取消证据；嘉立创EDA的`invoke`一类高副作用入口在接入Host预览与批准前不得调用 |
| OpenPLC版本更正 | FPGA/PLC专项§1.3候选表：OpenPLC固定到现行v4的runtime与editor仓库（v3的README声明停止维护，GitHub已归档）；开源路径行补openFPGALoader；§1.2与§1.3各补一句开源候选引用 | E23/E24登记候选矩阵时按v4仓库与Linux、Docker宿主核对；v3不再登记或排期 |
| 专项引用 | 总spec§7.2芯片资料段补CMSIS-Pack包索引与cpackget；知识专项§5末补提取、嵌入与索引候选；计划E17新增“EasyEDA Pro官方格式来源补充”，E23/E24/S07/S08/S18的必读各补一句候选引用 | S07/S08按各自既定的DependencyPlan、候选矩阵与许可测试选型，候选不等于已批准依赖；E17的格式文档只是来源之一，解析仍独立实现并保留原字节 |

受影响包/子步骤：E17、E23、E24、S07、S08、S18（仅必读引用与候选来源，步骤、文件清单和停止条件未改）；受影响AP：无条文改动，AP08.02、AP23.01、AP15.05及AP32、AP33各子项仅作为候选映射对象。未新增任务包或AP编号，205项验收与55包计数不变；并行中的F06及后续底座包的输入契约、Host/账本/Journal语义未改，HANDOFF页首状态原样保留、未重新认证。

口头答复后经许可证原文更正的事实：MinerU现行LICENSE.md为Apache-2.0加附加条款（月活或月收入门槛、在线服务标注义务），不是第三方文章所称的AGPL-3.0；GitHub上的KiCad/kicad-python是已废弃的v6绑定（GPL-2.0-or-later），KiCad IPC API的官方Python绑定在GitLab（MIT）；cve-bin-tool已转到OpenSSF仓库且为GPL-3.0；Verible根LICENSE为Apache-2.0加IETF sha256例外，没有LLVM例外条款；Surfer为EUPL-1.2。Ollama的嵌入接口、mcumgr-cli的功能与matiec的实现本轮未读，已在条目中注明。另复核PlatformIO Core上游2026-11-09仍有提交，未见停止维护声明，原登记不变。

旧新文件摘要（SHA256前12位，完整值与前后对照见`artifacts/chipdeck-reference-candidates-20261206/file-hashes.json`）：参考记录 bad82a142549→46338cd3e2e0；FPGA/PLC专项 4f1f8ec8ffe1→6abd60224027；总spec 0e9586432858→e1d77a2e377e；知识专项 b4d62be6eefa→91e97601ddac；flash-engineering d7c7bb8bd490→0113d2faa4be；flash-services-release e2e1aae96364→b7add7b65dcb；本文件改前 e637fed2c56a，改后值记录于同目录file-hashes.json。六份文件的差值仅为本轮改动。

验证证据：`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs` 94/94通过；`node scripts/check-agent-context.mjs` 退出0，45份文档、584链接、55包、205项验收、205项被引用、33组required/feature/stage映射一致、`failures[]`为空。链接数由571增至584，新增13条即本轮加入的相对链接。六份文件均为LF，改后无混用；新增与修改行无尾随空白和制表符。这些文档未纳入git跟踪，`git diff --check`不覆盖，已用直接检查替代。来源证据：43个来源、88个下载文件的SHA-256见`artifacts/chipdeck-reference-candidates-20261206/source-manifest.json`，许可证与README保存在同目录`research/`下各自独立的子目录，只作为文本读取。本轮只做规格编辑与文档一致性检查，未运行本地编译器、Host、模型、UI或设备验收，不构成任何AP通过证据；语义覆盖与条件依赖调度未由该检查器验证。原始快照、状态与差异见`artifacts/chipdeck-reference-candidates-20261206/`。

## 2026-12-06：父子等待让槽、机器预置与验收状态闭合修订

用户同意落实本轮审查的两项规格矛盾与过时状态描述。本轮修改现有契约、任务步骤及AP子场景，不新增任务包或AP编号，不将规格修改计为运行时实现。

| 发现与修订 | 实现归属与必需反例 |
|---|---|
| 公共契约§18.2/18.3：等待原为未配对工具，而让槽禁止未配对工具，满16槽时无可行推进路径。新增持久TaskWaitBinding，仅纯调度等待可转交原WorkspaceService并豁免让槽限制；原toolCallId保持待配对，真实父进程退出与槽位释放持久后才重用 | S10-A步骤9/场景表、AP16.03。默认settle与task.await各验16父等子、原attempt恢复与一次配对；工程/设备claim不附带释放，其他在途工具/unknown不让槽；取消/模式失效/期限和各崩溃点均不重派发、不重置预算。schema沿§23新版本发布，不修改既有strict v1或重认证F04–F06 |
| 发行§3承诺无管理员干净首装，但apply依赖只有管理员可建立的固定机器信任。2026-12-06早期方案保留受保护机器存储，要求单独管理员预置后再普通用户安装；该历史方案由本页#92单一安装入口要求取代 | F06步骤3a/3b实现同源authority入口及服务；F13封装/首启；S16验安装。信任由受保护清单、SCM与实际token/映像/管道产生；原记录交接先flush并释放锁再由服务接管。当前方案由setup/bootstrap同会话请求一次受限UAC授权并自动返回原用户上下文；坏ACL/身份、并发、中断、重复ID及unknown claim保全。F06本地审阅摘要验证不依赖后期S12/S16，防形成前置环 |
| AP执行说明仍称新入口不存在、31组189项均未执行 | ACCEPTANCE将189项明确为历史扩展口径，当前205项及F03–F05限定子范围以HANDOFF为准；source/contracts/operations入口已存在，host公开执行受阻，product/未登记套件失败。既有历史证据保留 |

同步位置：公共契约、数据生命周期、发行专项、工程生命周期、总spec、INSTALL、命令手册、F06/F13/S10/S16详细包、完整阶段计划与验收矩阵。受影响AP为AP16.03（等待）、AP02.07（机器权威）、AP13.07/AP13.10（预置与普通用户首装），AP13.09的普通卸载沿发行专项保留机器组件。旧新文件完整摘要、基线快照、逐文件差异与检查日志位于artifacts/spec-closure-20261206-rLCdgs/，HANDOFF运行批次原样保留；执行中的F06在后续生产发现/预置步骤须消费新契约，既有隔离旧Worker/回滚证据不被重新认证。S10仍待实现。

独立复核：/root/spec_acceptance_audit检查等待及分期，/root/spec_contracts_audit交叉检查安装信任/交接；均未发现修订范围内剩余阻断。复核发现F13不应提前要求S16才提供的安装apply，已改为F13验Host准入、S16验安装apply；工程与发行首启顺序已统一先核机器前提。初审的终端核验投影疑点经反证未认定为确定性矛盾，本轮不扩改终端协议。

实际验证：node scripts/check-agent-context.mjs退出0，45份文档、559处链接、55个任务包（54活跃/1退出）、205项验收及205项活跃引用，33组范围映射一致、failures为空；node --test --test-reporter=tap tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs退出0，99/99、零失败/跳过。检查器不验证语义覆盖或条件调度，语义结论仅限上述人工复核。未运行产品构建、模型、GUI、机器预置、跨SID或硬件验收，未修改系统服务/ACL/运行包；所有新增运行行为仍为待实现，不关闭F06或全产品门禁。

## 本轮续查：Host退出回滚与Coordinator升级

用户要求继续检查spec。本轮对照F06最新回滚证据与机器预置、发行升级契约，找到两个可达缺口，并将补充要求归入现有F06、S12/S16和AP，不新增任务包或AP编号，也不把文档修改计作实现通过。

| 问题 | 具体反例 | 修订与归属 | 必需验证 |
|---|---|---|---|
| 88. Host退出后根回滚没有有权恢复者与持久屏障协议 | 测试进程释放Host对象后由测试手工删除owner/lock/marker并恢复schema 6。若真实Host异常退出，当前规范未规定服务怎样核对原Job、RootOwner、claims和旧包，再安全解除旧版本执行入口；只留下机器claim不能阻止不识别元数据的旧Worker | 数据生命周期§4.1增加原OperationId恢复、原记录内RootRecoveryIntent、Job查询/定向终止与OS排空证据、Coordinator不可用时新Host准入屏障、真实旧包fail-closed要求及顺序化legacy-only提交；F06步骤8d和AP02.07增加计划退出/强制终止/服务重启/各提交点崩溃 | 当前支持包和可追溯旧发行包分别执行monitor/run/resume；崩溃时旧入口与新Host均不能写，claim不丢；只在Job排空、副作用结算和身份/字节摘要全匹配时提交一次回滚；无旧包则该分支保持受阻 |
| 89. Coordinator服务payload没有管理员升级和回退流程 | 机器已预置v1服务，普通产品升级到要求v2协议的版本。普通升级不能改受保护SCM镜像，`repair`只续原预置阶段；新版本要么被旧服务拒绝，要么没有明确的服务安全更新路径 | 数据生命周期§4.1新增独立管理员service-upgrade计划和原authority/claims交接；发行§6、S12/S16、INSTALL和AP13.09/.10同步产品版本兼容、服务升级及失败恢复边界 | 隔离Windows执行v1→v2、协议不兼容、活动/unknown claim阻止、服务交接中断和目标健康失败；检查authorityId/epoch与claims保持，失败按原OperationId恢复精确旧payload/记录；普通升级和卸载不更改机器服务 |
| 90. 根回滚的claim提交条件与legacy-only保留状态冲突 | `rollback-commit-intent`前要求不存在held/unknown claim，`legacy-only`又要求原机器claims保持held；若两处指同一状态，安全回滚不可达 | 数据生命周期§4.1为SharedResourceClaim增加`claimClass`，区分须确定结算的execution claim与必须跨回滚提交点保留的resource-reservation claim；F06 8d和AP02.07明确held recovery-custody reservation | 注入活动/unknown execution claim时不得提交；全部execution与副作用结算后精确旧schema替换，原resource reservation保持held并阻止其他根重领；重复恢复不复活execution claim |
| 91. service-upgrade在handoff前中断没有同操作恢复路径 | apply持久化升级意图并关闭准入后才排空claims；若此时崩溃，重复apply只查回执，而原resume只允许handoff后的阶段，准入屏障无法继续处理 | 数据生命周期§4.1将resume扩展至任一已持久service-upgrade阶段，明确handoff前继续排空、execution claim仍held/unknown时保留屏障；F06 3a/3b与S12/S16增加handoff前各提交边界恢复。同一轮统一authority命令参数 | 在准入关闭、draining、handoff及目标启动各边界崩溃，均用原OperationId/计划摘要恢复；claim未结算时不handoff、不开放准入；验证旧服务精确回退与handoff nonce/SCM/payload身份 |
| 92. 安装流程要求用户手动预置机器服务或准备运行依赖 | 原手册要求另开管理员终端预置Coordinator，再返回标准账户安装；无开发环境仍可能被理解为需用户自行安装运行依赖，形成多次安装流程 | 用户明确要求单一安装入口。发行规格、INSTALL、AP13.07/.09/.10及S16改为setup/bootstrap内置依赖与机器payload，在同一会话显示范围并请求受限UAC授权，自动返回当前用户上下文继续；无TTY与授权拒绝边界保持明确 | 干净标准账户从单一setup/bootstrap完成首次机器预置和产品安装，无Node/.NET/业务CLI预装；UAC拒绝/组织策略限制时无半安装，给出操作ID；不得要求用户手动安装依赖、切账户或重跑安装 |

相关文件为数据生命周期、F06基础计划、发行规格、S12/S16执行计划、验收矩阵和安装手册。既有F06回滚子范围与公开门禁状态保持不变，旧发行包及Host退出恢复仍未验证；Coordinator机器服务升级仍待实现。

## 2026-12-07：硬件身份、提示词、性能与品牌交付闭合

本轮续查后累计100项编号发现，保留已有AP编号，不新增运行时通过记录。修订范围包括Target/目录身份合同、MemoryRecord和提示词schema版本、Agent性能可比性、构建/仿真身份绑定、品牌实际集成验收及阶段提交门槛。

| 编号与缺陷 | 修订 | 应有反例/后续验收 |
|---|---|---|
| 93. AP28.10仍要求新写MemoryRecord.v2 | 记忆专项新写版本为v3、v1/v2仅按各自原Schema历史只读后，AP28.10仍要求v2。矩阵已改为新写v3和HardwareTargetIdentity/HardwareCatalogSnapshot逐目标引用 | 旧v1/v2保持原字节且不能经自由文本升级为核实事实；核对后另建v3。验证归AP28.10及S17 |
| 94. PromptCompositionRequest历史v1被新指令策略字段污染，manifest/F09/S09新版本引用不一致 | PromptCompositionRequest.v1保持原schema；新request使用v2、manifest使用v3，F09、S09和foundation计划统一登记runtime DTO v1/v2、request v1/v2及manifest v1/v2/v3 | 旧digest不变且仅可历史读取；无策略、错runtime schema、遗漏policy的新写均拒绝。验证归AP21.05/F09/S09 |
| 95. Agent性能回合缺可复算的排队/上下文边界，任务类别、模型集合与未知缓存不足以形成公平配对 | AgentSpeedEvaluationProtocol升级为v2，固定task classification及各类别可用模型；计时事件支持重算入队/准入、context preparation、模型/工具区间和完整回合；缓存逐请求记录，unknown/unknown不视为匹配 | 配对因子漂移或缓存状态未知时记not-comparable/insufficient-evidence；失败/取消/预算耗尽和质量门槛保留。验证归AP09.11、AP21.03 |
| 96. HardwareCatalogEntry/board类型与Target命名分散，平行身份数组和反向board引用形成归属歧义或摘要环 | 公共契约统一HardwareTargetIdentity/HardwareBoardIdentity/HardwareCatalogSnapshot/entry及来源descriptor；entry manifest可寻址，target按逐目标绑定芯片、板卡和完整快照集合，依赖方向无环。Memory、SystemGraph、FPGA/CPLD、PLC和Knowledge均引用同一合同 | 两个目标交换板卡/目录、漏entry/来源、快照跨目标拼接、同域多payload或反向引用均应拒绝；旧Target v1不自动推身份。验证归AP23/AP29/AP32/AP33及各自任务包 |
| 97. 自定义/OEM/非标器件无公开目录时，精确身份与厂商核证容易混为一谈 | 用户提供的有出处铭牌、手册、BOM可生成user-local source-backed catalog snapshot和custom-unverified身份；该目录保留未知字段、版本与来源，但不产生厂商事实或操作支持 | MCU/CPLD/FPGA/PLC可登记非标型号；错封装/stepping、槽位/module或近似OEM alias仍阻断依赖操作。真实工具/目标组合另需操作支持证据。验证归AP23.01、AP29.01、AP32.01/.06、AP33.01/.04 |
| 98. Build/Simulation与性能基线仍可用自由文本chip/targetIdentity绕过统一型号绑定 | EnvironmentProfile、SimulationProfile、BaselineFingerprint现引用不可变HardwareTargetIdentity、可选board身份和完整HardwareCatalogSnapshot集合 | 改part后缀、封装、板卡BOM或catalog digest使旧计划/基线失效，不能按series或自由文本回退。验证归AP04.04、AP26.01、AP27.01 |
| 99. Logo规范要求真实OS集成，AP条目只检静态图或通用托盘行为 | AP12.04加入运行窗口/任务栏/浅深色托盘的同版品牌资源与无默认Electron图标核对；AP13.03/.07加入安装入口、快捷方式和回滚包ICO来源及摘要核对 | 静态预览/源稿/ICO导出不能关闭F12/S16应用窗口、快捷方式、任务栏和托盘实测。当前仅更新矢量与19个PNG、9帧ICO并做浏览器/导出验证，OS接入仍未验证 |
| 100. 阶段push流程没有区分CI pending/failed/success，也未保护共享脏文件中的既有hunk | 执行规则要求按派单基线审阅并只stage本阶段已验收hunk；只有CI success解锁下一阶段，pending保持当前阶段，failed修复当前阶段 | 留存冻结基线、allowlist、提交范围、commit、分支与CI运行状态；失败不得推进，工作树内其他变更不得搭带。本阶段已将94个规格/品牌交付文件提交为`b8d9290`并推送`merge/replacement-20261205`，PR #30的GitHub gate run `47671120045`以success结束；未相关工作树改动未搭带 |

本轮静态与资产验证证据：`node scripts/check-agent-context.mjs`退出0，覆盖45份文档、559个链接、55个任务包、205项验收及33组映射；`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs`为99/99，零跳过；`node scripts/check-product-identity.mjs`以`source-and-exports`退出0。品牌两次隔离MuPDF/Pillow导出19个RGBA PNG和9帧ICO共20项字节一致，渲染联系表及wordmark浏览器截图已目视检查。选定spec文件无制表符/尾随空白，`git diff --check`与暂存补丁检查无空白错误。GitHub `gate` run `47671120045`包含完整model/integration/WPF/prototype/browser门禁、Omp兼容、production package和真实Terminal检查，全部实际运行步骤为success，发行压缩步骤因非main push按工作流条件跳过。文档检查器不验证语义覆盖、条件依赖就绪、应用/安装/OS图标、模型或硬件行为；这些AP仍未因本轮spec/静态资源修改而通过。


## 2026-12-07 安装、卸载与机器退役补充审查

安装发行规格已定义自包含依赖、单一安装会话与受限UAC授权。此次继续补齐卸载收尾、数据擦除和机器服务退役的执行条件，累计106项编号发现。

| 编号与缺陷 | 修订及归属 | 应有反例与后续验收 |
|---|---|---|
| 101. 数据擦除仅有原则，应用卸载后缺可运行入口 | 数据生命周期§3.4明确整根受管数据DataErasePlan、域所有权清单、共享凭据引用、原authority根外恢复记录和擦除水位；发行§7、INSTALL、S13/S16要求随包维护闭包与固定运行时 | 完全移除产品payload后离线计划/擦除，删除根内Journal后崩溃恢复，删除与回执之间中断，路径替换、pin/未知操作阻塞、外部工程和备份保全。AP13.09/.10 |
| 102. 机器Coordinator退役缺全机盘点、交接和重新安装路径 | 数据生命周期§4.1、F06 3c增加ProductInstallRegistration及decommission action，冻结全SID/根/claim，服务向受信helper同锁交接，retirement tombstone保留根claim和删除水位，显式provision与逐根rebind | 先擦除根再退役的expectedAbsent路径、多SID/unknown阻断、SCM marked-for-delete、每个停服/清理/提交点中断及同操作恢复、退役后同authority重装。AP02.07/AP13.09/.10 |
| 103. Windows系统卸载入口未绑定共同事务 | 发行§7、INSTALL与S16将“已安装的应用”绑定安装ID、受信稳定维护入口与同一UninstallPlan | 系统实际启动卸载，入口损坏、安装ID/物理路径错配拒绝，进度与bootstrap原OperationId一致。AP13.09/.10 |
| 104. 卸载中断与取消缺持久阶段和提交顺序 | 发行§7定义准入关闭、排空、逐批删除、payload提交、OS注册收尾和终态；原回执提交与安装登记撤销原子完成，恢复入口独立保留 | 首项删除前取消恢复准入，删除后取消保留recovery-required；删除/回执、快捷方式/PATH/注册各边界崩溃续办，并发PATH更改和未知新文件保全。AP13.09 |
| 105. 便携版递归删除与用户工程保护冲突，外部删除后残留登记无出口 | 发行§7、INSTALL和S16采用冻结产品清单逐项移除，列明嵌套工程/备份/未知文件；bootstrap按原安装ID核对缺失文件、排空证据与登记并结算 | 便携目录嵌套工程/worktree/扩展/备份、重解析点替换、文件重现、外部删除目录后受管结算；身份未知仍保留恢复状态。AP13.09/.10 |
| 106. 用户扩展卸载重装的停用和授权作用域缺失 | 发行§7、S16及AP19.03按installId与数据根绑定撤销执行授权，最后一个同根安装移除后停用；新安装ID重新核验来源/API/schema和授权 | 同SID安装版与portable共用根时卸载一个不撤销另一绑定，最后一次卸载后重装默认停用，取消卸载也不复活已撤销授权。AP19.03/AP13.09 |

独立只读复核发现并修正了已擦除根无法退役、便携目录外部删除留下活动登记、同根多安装扩展撤权范围和卸载取消终态四处矛盾。续查补齐maintenance角色独立认证与构建顺序，以及先擦除根再卸载时消费根外撤权水位的路径。实现任务归F06 3c、S13数据擦除与S16发行卸载验证，沿用205项AP及55个任务包。当前F06实现证据继续按HANDOFF记录，新增规格须在后续对应步骤消费。此次未执行真实安装、卸载、数据删除、服务退役或重装验收。

本批静态验证通过，`node scripts/check-agent-context.mjs`核对45份文档、561个链接、55个任务包、205项AP及33组映射，`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs`为99/99、零失败/跳过，`git diff --check`退出0。命令与日志存于`artifacts/spec-install-uninstall-20261207/`，文件摘要与前后快照见同目录`file-hashes.json`。前态采用Git HEAD `0b3b0e4`，它是本批审查前已提交的规格版本；HANDOFF另外已有的三条本地实现记录保留于工作区，阶段补丁只包含本轮规格摘要。静态检查仅覆盖导航、无条件依赖与范围引用，真实安装生命周期仍待实现验收。

提交隔离复核发现已提交基线的AGENTS/README/DESIGN缺当前交接入口，工作区首次通过使用了本地预存导航修订。`ac39b97`隔离副本的范围/依赖测试仍99/99，但文档入口检查有6项失败，详见`committed-context.log`。后续只核验并纳入AGENTS精简入口、README交接导航行和DESIGN适用范围段，旧WPF细则已在已提交的`docs/development/legacy-wpf.md`保留。修正后的提交候选隔离文档检查退出0，见`committed-context-fixed.log`；其余本地README/DESIGN实现描述继续保留在工作区。


## 2026-12-07 常用Agent工具对照与README首页

本轮对照公开Kiro、Cursor、Codex、Claude Code、Cline、Aider及OpenCode资料，新增107–114共8项规格发现；本轮已把它们写入既有契约、F/S/E计划和AP场景。详细触发场景、原有覆盖、官方来源及落点见[常用Agent工具对照](research/agent-tools-gap-review-20261207.md)。累计114项发现，未增加AP编号。

| 编号 | 已补契约与计划 | 当前边界 |
|---|---|---|
| 107 | 工程生命周期§3.9；E02/E20；AP16.01 | spec修订、需求/设计确认、TaskMap草案和影响分析已定义；TaskMap创建实际Task仍由S10 TaskService消费 |
| 108 | 公共契约§16.7；F07/F09/F12；AP02.03、AP12.06、AP16.02 | SessionIndex、搜索与历史分支已定义；实际索引、UI/CLI和恢复行为待实现验收 |
| 109 | 工程生命周期§3.10；E01/E02/F11；AP25.03 | 精确stage/unstage/commit/revert与授权non-force push已定义；PR API/远端PR定位不在本轮范围，实际Git流程待验收 |
| 110 | 工程生命周期§3.11；E02/F12；AP03.02 | hunk摘要、组合字节、CAS和原ChangeSet恢复已定义；实现及语法/编码反例待验收 |
| 111 | 工程生命周期§3.12；E01/E02；AP01.03 | 清理计划、pin/claim/dirty阻断及分阶段恢复已定义；实际清理和崩溃恢复待验收 |
| 112 | 公共契约§16.6；F04/F07/S10/F12；AP12.07、AP16.03 | Question/Answer绑定、required/optional、CAS拒绝旧答已定义；Pi真实提问接入和多窗恢复待验收 |
| 113 | 模型配置§10.7.1；S05/S02/F11；AP19.06 | 用户触发的OAuth登录、凭据绑定、取消/轮换/撤销结果已定义；受支持协议和真实服务登录待验收 |
| 114 | 模型配置§10.7.2；S05/F09；AP02.06、AP19.06 | 目录revision、Schema摘要、stale、刷新与在途调用收尾已定义；真实server通知与断线重建待验收 |

工具按需Schema加载、有限事件Hooks列为两项评估候选，尚未写成必交付。上下文/排除规则、队列steer、委派、取消、模式、压缩血缘、通知和长期记忆已有专项；本轮保留这些覆盖事实。用户追加要求README参考GitHub常见格式，首页按现有品牌、安装状态、能力概览、快速开始及文档/贡献/许可组织，具体修改与验证随本轮提交记录。

本轮完成107–114的正式设计修订并把场景映射到既有AP；设计文件通过不代表运行时已实现或AP已通过。静态文档检查与规格验证结果记录在HANDOFF。公开资料只作机制研究，未执行第三方客户端、外部模型、硬件或ChipDeck安装测试。

## 2026-12-07：规格维护与当前F04/F06验证收口

用户同意小范围完善并继续推进实现。本轮不新增功能、AP编号或编号发现；此前114项复审记录保留。总spec开头移除过时的“累计87项”，改为引用本记录，同时将205项描述为验收总范围，实际完成情况仍以HANDOFF为准。

| 变更位置 | 影响范围与要求 |
|---|---|
| 公共契约§23.4、F04步骤7/9证据说明 | AP02.06及AP22.02协议子范围：缺历史schema原字节时记录预期摘要/来源与阻断范围；找回后核摘要并做双端验证，新版本通过不能替代历史兼容证据。未修改schema、旧输入摘要或历史通过记录 |
| F06步骤3a/3b后的首次预置验证矩阵 | AP02.07：将数据生命周期§4.1映射到目录创建、payload/SCM、flush/释放锁、启动结果未知、服务接管/回执与返回原用户安装六类边界。首次预置repair、升级resume和根回滚保持各自原契约，不扩大自动恢复权限 |

F06当前原锁/原记录上的首次apply编排仍按HANDOFF推进；本轮未实现该编排或补证历史data.json，不关闭F04历史兼容缺口、F06整包或F07前置。模型、设备和工具链的精确实例继续按原阶段输入表收集；工具按需加载与有限Hooks仍为评估候选。

实际检查：`node scripts/check-agent-context.mjs`退出0，45份文档、561个链接、55个任务包、205项验收引用一致；`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs`退出0，99/99、零失败/跳过；本轮修改文件`git diff --check`退出0。这些检查只验证文档结构、范围与无条件依赖，不验证恢复行为。子Agent `/root/spec_recovery_review` 在等待派单的初始回合即因模型网关HTTP404失败，未开展审查；本轮只有主Agent交叉核对，独立复审仍待补，未达到最终阶段验收/推送条件。未运行产品、管理员服务、跨SID、模型或硬件测试。

修改前完整快照、旧新摘要与本轮差异位于`artifacts/spec-tighten-20261207/`。本轮仅编辑总spec、公共契约、F计划及本记录，保留原工作树其他修改和HANDOFF执行进度；未提交/推送。该影响说明供下一执行者加载相关章节时核对，不能将新的测试要求投影到历史测试结果。

## 2026-12-07：专注ChipDeckAgent的四项执行闭环补正

用户同意上一轮四项审阅建议，并明确“要专注ChipDeckagent开发”。本轮只补现有执行准入、工程编辑/恢复和提示词合同，不增加旧产品能力、独立调度器、任务包或AP编号；现有四领域及ChipDeck自身模型/工作区范围继续沿已确认规格。旧包处理仅保留数据安全和安全回退边界，不能为兼容不受管旧包重建一套执行系统。

| 编号 | 修订位置与触发场景 | 修订后的执行和验收边界 |
|---|---|---|
| 115 | 数据生命周期§4.1、F06步骤8d、AP02.07：旧schema恢复后旧包本地调度可能绕过公共资源仲裁 | 回滚提交前核验冻结旧包在精确后态下零普通入口准入或既有受管桥接；不能约束的目标保持recovery-required和接入schema。legacy-only不授新执行权；新操作先完成显式重新接入，再逐次核当前authority/grants/fence/slot及资源。验证回滚后零普通准入、重新接入后与别根争新增工程/设备/最后槽位及authority不可用拒绝 |
| 116 | 工程生命周期§3.10、E01/E02、AP25.03：E01要求实际revert，但ChangeSet执行归依赖E01的E02 | E01交Git基础及只读撤销预览，完成不等待E02；E02交revert/discard ChangeSet执行、恢复及revert新提交。未交接时相关写动作不可用，不以checkout/reset/clean兜底，不新增反向dependsOn |
| 117 | 工程生命周期§2/§3.5/§3.12、E01、AP01.03：Git登记后物化失败，尚无available绑定或已集成manifest | 原创建Journal持久pending身份，按creationOperationId生成WorktreeIncomplete清理计划；只清理可核对的owned部分目录/登记残留，不要求尚不存在的集成manifest。后续编辑、未知身份和活动/unknown占用仍阻止删除；清理各阶段按原清理OperationId恢复 |
| 118 | F09步骤5/8、AP21.01：新请求要求manifest v3，执行步骤却只处理v1/v2 | runtime DTO v2、request v2、manifest v3分别严格校验；新派发冻结runtimeContext、逐段指令分类和instructionResolution。旧request/manifest仅原Schema历史读取，缺新字段/资源或尝试降级零请求，旧摘要不变 |

另将LEG-11两处已退出入口的失效源码链接改为历史文件名和原替代记录引用，未恢复功能。修改前快照及本轮检查证据位于`artifacts/spec-agent-focus-20261207-162736/`。这些是规格与未来行为断言，尚不证明相应产品实现或AP通过；当前F06及后续开发进度仍以HANDOFF为准。

本轮实际检查：`node scripts/check-agent-context.mjs artifacts/spec-agent-focus-20261207-162736/context-report.json`退出0，45份文档、565个链接、55个任务包及205项验收引用一致，failures为空；`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs`退出0，99/99、零失败/跳过；七份本轮文档的`git diff --check`退出0。日志、原文快照和本轮增量差异位于上述证据目录。检查仅覆盖文档结构/范围/无条件依赖；未运行产品、模型、设备、管理员部署或生产迁移，不关闭F06及相应AP运行验收。

独立只读复核`/root/review_release_spec`对照修改前快照检查七份差异，确认四项闭合，无必须修正项；核对E01候选不创建ChangeSet、E02执行重新批准、pending原Journal身份、已发布dirty树阻断及F09三个独立版本序列。按其措辞建议澄清：重新接入后的资源竞争失败不改变或释放当时仍有效的custody及合法claims，不否定先前已批准的rootClaim转交。本轮仅修改规格、计划、验收和追溯文档，未提交/推送。

## 2026-12-07：计划复审与Datasheet/PDF刚需澄清

用户本轮要求审查spec/计划，并明确芯片Datasheet PDF识别/OCR为刚需。按已有1–118项去重后，主审及两个实际完成的独立审查者记录五项待修订：F07文件恢复步骤依赖后置E02、F13完整安装验收依赖后置S16、E21静态图缺无硬件目标上下文、Host/UI性能计划强制硬件身份，以及MCP OAuth缺Egress用途。具体位置、触发反例、影响与最小建议在`artifacts/spec-plan-review-20261207-173916/review.md`。这些仍是开放发现，未将其计入已闭合编号或运行时通过；底座审查子Agent因代理网关400未执行，其范围由主审补查，前两项另由服务审查者独立确认。

本轮实际修订仅细化已有S07/AP15的PDF/OCR责任：总spec§7.2、S07、AP15.01–.04及UI§13加入文本/扫描/混合页与乱码文本层处理、区域/表格/跨页脚注/关键参数条件、原图跳转及人工纠正版本、本地CPU离线闭包、预先冻结的质量门槛和逐页取消恢复。S07自行选型，不再假定P0已验证OCR依赖；来源/许可与固定依赖仍走S12，S16核对最终本地闭包。图形、曲线和公式无法可靠结构化时保留原区域与限制，不猜数值或电气连线。新结果合同沿公共§23发布，不修改既有strict v1；AP编号与任务包数不变。未选定/安装引擎、下载模型、上传PDF或实现OCR运行时。

当前文档检查退出0：45份、565链接、55包（54活跃）、205项AP引用；范围/依赖测试99/99、失败/跳过均0，本轮文档空白检查退出0。命令和日志、修改前完整快照及摘要在上述目录；这些检查只证明文档结构/范围/无条件依赖规则，不能发现或关闭报告中的语义环，也不证明PDF识别质量。`/root/review_services`逐份对照before快照独立复核OCR规格增量，未发现必须修正的阻断项，结果在同目录`ocr-review.md`；该结论不关闭上述五项待修发现。产品、管理员/跨SID、真实模型和硬件验收均未执行；生产配置/运行包未切换。

## 2026-12-07：续接计划审查R1–R5设计修订

已修订五项开放设计发现：F07只交历史索引/读取/原回执，F09/F12接对话分支，E02/S10后接文件恢复；F13只验隔离包和机器组件合同，S16生产并验收完整setup/原用户安装；E21区分static/compiled上下文；Host性能基线绑定实际宿主身份，固件/仿真/实机仍核硬件身份；MCP增加mcp-auth及discovery/resolved-auth严格绑定，旧策略不默认授权。原报告保留历史，不回填旧证据，不增加AP。

独立审查见artifacts/spec-closure-20261207-175148/independent-review.md，其发现首次metadata绑定死锁已在本轮修为两分支。实际文档检查退出0（45文档/565链接/205 AP），范围/依赖99/99、零失败/跳过；均为静态检查，不证明产品、OAuth、安装、OCR质量或硬件通过。修改前快照及摘要在同目录before与baseline.json。受影响F07/F09/F12/F13/S02/S05/S16/E15/E21及AP02/AP12/AP13/AP19/AP27/AP30的新步骤须消费新合同；F03–F06历史证据不变。尚未取得本轮CI成功，不宣称阶段门禁完成。

## 2026-12-07：Linux单板目标与开源归属规格

用户确认沿Windows x64宿主优先，树莓派/Raspberry Pi与香橙派/Orange Pi作为E19/E20 Linux目标接入；后续Linux ARM64产品宿主另验，不承诺ARM32宿主。总spec§1、系统集成§1.1/§3.1/§8/§9、命令消费者、E19/E20与AP29.11同步，安装发行版应用部署/验证使用严格application-artifact来源分支，不伪造Yocto/Buildroot图。真实板型/系统/ABI/helper/外设逐项留证，缺设备不由fixture代过。独立审查发现验证DTO仍强制图的冲突，已同步修复并复审；报告artifacts/spec-linux-sbc-20261207/review.md。

用户追加要求开源引用声明：发行专项§2.1、S16、AP20.01要求参考/源码复用/运行依赖/随包资产分类，逐组件作者/来源/固定版本/摘要、版权/许可证/NOTICE/修改及适用再分发义务，最终包SBOM与同版GUI/CLI离线归属入口核对。Pi原NOTICE与vendor/pi/LICENSE版权及MIT已只读核对；没有声称完成全部依赖许可审计，未改写或移除上游版权。系统镜像/驱动/固件/权重单独核权，不把免费下载视为再分发许可。

静态文档检查45份/565链接/205 AP、范围与依赖99/99零失败/跳过、修改文件空白检查退出0。新严格DTO须由E19 owner沿公共§23发布精确版本，不回填旧schema。此前审查的F06退役消费后置擦除回执、Host性能BuildPlan及系统浏览器Egress保证三项仍开放，本轮不声称关闭。没有执行SSH、板卡、安装或模型请求，生产运行包/配置未切换。

## 2026-12-07：续接三项设计阻断与Tauri增量复核

本轮承接已有未提交规格，修订F06退役、Host性能与MCP浏览器边界，不增加任务包或AP编号。F06保留根/claim/tombstone/SCM及同锁恢复的基础验收不再要求后置S13的真实擦除回执；S13/S16仍必须消费实际DataEraseReceipt/根外删除水位完成expectedAbsent端到端集成。Host的PerformancePlan.candidate严格区分build与host-workload；后者消费F13已验证产品manifest/runtime闭包、runner/workload，不要求固件BuildPlan、E22 HostTaskPlan或伪BuildResult，E15/AP27同步分支。MCP认证仅核对获批初始authorize URL与应用自身请求，系统浏览器后续IdP/联邦流量不由应用逐跳控制；撤权作废pending login/state/callback并拒绝后续token exchange。

自查同时修复notifications/tools/list_changed断行、MCP目录权限措辞，以及公共Debug的subject.kind=cpu-firmware/programmable-logic与FPGA消费者使用不同字段/分支名的问题；logic simulation沿原设计快照而不要求尚不存在的bitstream。EnvironmentProfile跨MCU/FPGA/PLC领域的计划合同、Tauri薄壳/具名bridge、固定WebView2与Node闭包的职责沿既有owner交接，不把已通过的Electron源码probe回填为新壳产品证据。

独立只读复核由/root/spec_closure_review完成，限定三项原阻断与以上直接上下游，未发现必须再改的规格阻断；前两次因429限流未完成的尝试不算复核。本结论不覆盖14份规格的全部历史语义，也不代表新合同已经实现。静态门禁及本轮精确差异证据统一保存在artifacts/continue-chipdeck-20261207；产品、管理员/跨SID、真实OAuth、板卡、OCR质量与安装验收均未由本次规格复核执行，不关闭相关产品AP。

## 2026-12-07：CLI开箱与开源Agent交付链

用户确认修订Rust首版依赖、旧多Agent退出责任账和HANDOFF历史状态歧义，并要求CLI可供他人开箱即用、项目结构与发布流程达到完整开源Agent产品标准。命令专项§2.6和手册§7–8补交互终端/多轮、setup安全首配、对象发现、文本stdin/文件与typed JSON区分、单JSON/等待超时/断管/取消和原ID恢复；发行§5.1补仓库职责、固定源码与工具、开发入口、CI/版本/tag、同字节Release及包内chipdeck.cmd/离线手册。INSTALL修正Electron残留并补纯CLI路径，F11 A–D、S01/S02/S04/S16与AP22分期承接，不增加任务包/AP、不回写strict v1，真实首配不反向成为F13前置。README/CONTRIBUTING连接同一合同，不虚构当前可发行状态。

独立只读审查由/root/cli_spec_review完成，限定本轮CLI/发行/owner与直接上下游，未发现必须再改的规格阻断；不是全产品语义穷尽审查。文档入口检查退出0（45份/577链接/205 AP），范围与依赖99/99、失败/跳过0，git diff --check退出0。命令/结果、限定复核及文档差异存于artifacts/spec-cli-product-20261207-1796658386193；均为静态验证，不代表实际CLI、模型/工具、TTY、安装或公开下载验收。原apps/cli和scripts并发改动保留未接管，未切生产配置/运行包，未提交/推送或取得本轮CI。

## 2026-12-08：首发内置技能与新版提示词设计资产

用户同意补首发技能、精简系统提示词/模式/领域分层、CLI和有用性评测。新增docs/assets/chipdeck/skills五项原创SKILL.md及目录manifest、prompts/modes-v2的16模板与9mode单role映射、evaluations/builtin-skills-v1.json的15项技能正反/误触发及4组合设计场景。同步提示词§4.2/13、总spec、UI/命令/手册、F09/S06/S09及AP19.02/AP21.01/.03；配置动作load/unload/enable/disable先preview/execute，不增第二store/权限或任务包。v2 core从实际4222缩至2921 UTF-8字节，token/质量/时延未测；新资产全标design/not-run/零真实调用，builder/runner/严格runtime协议/真实模式接入仍按原owner分期，不关闭产品AP。

预检以skill-creator/skill-scout方法核对已有skill格式和本地code-review/fix方法；一次GitHub repositories查询“SKILL.md embedded datasheet”返回0个匹配，限定检索不等于互联网无此技能。本轮采用原创、领域专用短说明，没有引入第三方正文或脚本，不安装到用户技能目录。实际作者分工为/root/builtin_skill_assets（skills目录）、/root/prompt_v2_assets（modes-v2）、主Agent（规格/评测设计/集成）；/root/cli_spec_review独立只读两轮发现状态措辞与质量门槛歧义，两项修正后限定复核无新增阻断。

实际新资产核验退出0：5 skill/16模板逐文件hash/bytes/编码/变量、9mode映射、19设计题完整性通过，旧11文件相对HEAD未改。旧v1 core已有清单漂移单列失败（declared 4232字节/d732462e…，actual 4222字节/61acba67…，与HEAD相同），legacyIntegrityExitCode=1且allAssetIntegrityPassed=false；保留原字节/原manifest，拒绝不可信装载或作为有效基线，不重算历史摘要补绿。新v2 manifest记录legacySourceValidation，复用的旧role/domain逐文件有效，不宣称旧bundle全过。校验脚本首轮把明确的父目录provenance引用误按模板内部路径约束拒绝；修正为仅允许固定旧manifest引用后新资产通过，首轮报告保留。

node scripts/check-agent-context.mjs退出0（45份/580链接/205 AP）；范围与依赖99/99、零失败/跳过；git diff --check退出0。证据在artifacts/skills-prompts-20261208-1796659497421，包含可重跑静态核验、首/末报告、检查日志与限定独立复核。未运行真实模型、设备、TTY、安装或公开下载；并发apps/cli/scripts改动保留未接管，未切生产配置/运行包，本轮未提交/推送或取得CI。下一步由F09/S06/S09/F11 owner消费真实资源/动作/Schema与评测合同；S16再验最终包，不另开平行计划。
