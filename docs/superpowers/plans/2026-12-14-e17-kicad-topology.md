# E17 KiCad 原理图拓扑与功能解释实施计划

> 执行约定：按平台逐包执行规则推进；contracts 与 `hardware-context` 服务由一个 owner 统一修改，避免并发改写协议。实施状态以 HANDOFF 为准；本文只定义实施步骤与验收证据。

**Goal:** 面向未来多用户分发的 Windows x64 客户端，将 KiCad 原生原理图与其导出网表解析为可重复、可定位来源的 `HardwareContext` 拓扑，并向 Agent 提供有边界的结构功能候选和未知项。拓扑解析在客户端轻量运行，不依赖网络、GPU 或 VPS；需要模型解释时只走平台既有 EgressPolicy 与模型端点策略。四台 VPS 是未来 Agent 共享默认远端资源池的目标，重型独立任务可由平台按能力自动选节点；当前四台开发节点在 E19 产品门禁通过前不得接收终端用户任务。

**Architecture:** 复用 `HardwareContext`、KiCad 网表 parser、source registry、digest、逐边 CAS review、coverage closure 和 Host 托管 parse worker。新增 KiCad schematic topology IR，保留稳定对象身份、sheet scope、pin mapping 和原文件定位；网表用于独立交叉检查，冲突不互相静默覆盖。功能解释先作为引用拓扑对象、规则版本、适用条件和缺项的候选；持久 `KnowledgeClaim/KnowledgeDerivation` 只能接入共用 KnowledgeService 合同，不在 E17 创建第二套 Claim 或账本。客户端不得直连共享 VPS 或携带其 SSH 私钥；产品远端任务经服务端控制面，以租户/任务身份隔离输入、运行、产物及配额，并复用既有任务生命周期/操作回执，不建立并行账本。

**Tech Stack:** 当前 contracts/schema、TypeScript/Node embedded-tools、既有 Host parse worker、平台测试 runner。首轮不增加运行时依赖、GPU 依赖、外部 API 或仿真引擎。

**Spec:** [电路深度理解与外部证据接入设计](../specs/2026-12-14-circuit-understanding-design.md)；既有[E17 任务包](2026-12-05-flash-engineering.md#e17-硬件工程解析引脚网络与有来源上下文)；[KnowledgeService/API 边界](../specs/2026-12-05-knowledge-maintenance-selection.md)；[Agent 平台合同](../specs/2026-12-05-agent-platform-contracts.md)。

**依赖与本计划边界:** E01、F13 和当前 `hardware-context` source/review/coverage 接口。原生 KiCad 文件路径不依赖 S07 OCR/PDF；扫描图、图片 OCR、EasyEDA/Eagle/BOM 导入、器件 API 选型、SPICE adapter、实测诊断及 VPS 节点纳管另立阶段。若 KnowledgeService 尚无可复用的 Claim producer 合同，则先完成拓扑和只读候选输出，并将 Claim 发布步骤标为 blocked；不得在 E17 私自建持久化替代层。KiCad ERC 是单独显式动作：复用 E19 远端 executor/OperationJournal，远端使用固定版本 `kicad-cli`，本机解析不变。符合长期默认资源/数据范围策略的任务自动选择节点，不要求逐任务用户确认或 SSH 密码；Host/服务仍需验证任务范围并为每次执行签发短时内部 capability。实施 ERC 合同与 fixture 时可先模拟验证；E19 manifest、服务/节点身份、租户隔离、并发/容量配额、停止/恢复及产品派发门禁未闭合前，真实 VPS 产品派发保持 blocked。固件构建遵循平台既有 `remote-preferred` 策略，复用 BuildService/BuildPlan/E19 executor；E17 不打包本地编译器/SDK、VPS 密钥，不新建平行构建账本或客户端 SSH 派发，也不允许远端不可用时静默本机回退。

**源清单进度（2026-12-15）** WorkspaceStore 写事务和 ContentStore 已支持 ProjectSourceAuthority.forWorkspace 发布、重启解析与撤权复验。每个实例绑定物理根、相对路径、摘要、大小、页 UUID、实例路径和当前 revision。正式项目调用方仍需注入实时授权，普通 JSON 不可自证。无受信清单时单页入口保留 partial/unresolved。

## 实施步骤

- [ ] 1. 冻结 KiCad 原生样例与真值。新增许可清楚的合成 KiCad 项目夹具，至少覆盖单页、层级 sheet、本地/全局/层级标签、跨页连接、多单元符号、同名但不同 scope 网络、缺少库符号和畸形/超限输入；保存配对导出网表、预期元件/pin/net/edge 清单、原始对象定位和输入 hash。统一放入现有 `tests/platform/embedded-tools/fixtures/hardware-context/`，不得引入未授权真实工程。
- [ ] 2. 扩展公共 HardwareContext 合同，表达 schematic source、project/sheet 身份、稳定 `objectId`、sourceRef 精度、TopologyRevision/digest、symbol/pin mapping、partial/unknown diagnostic 和覆盖状态；保留旧 KiCad netlist 输入兼容性，schema/runtime validation 一致。文件：`packages/contracts/src/hardware-context.ts`、`packages/contracts/schemas/hardware-context.json`、`tests/platform/contracts/hardware-context.test.ts`。
- [ ] 3. 实现受限的 KiCad 原生 schematic reader 与 topology IR。解析受支持版本中的 symbol instance、UUID、sheet path、pin number、wire/junction、label 与层级关系；稳定区分 refdes 相同 scope 下的对象，不能按网名或图形近似跨 sheet 合并。超出支持版本、缺页、未知对象或歧义连接保留诊断和 unknown，不以空 net 或猜测补齐。文件：新增 `packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts`、`schematic-topology.ts`，复用 `packages/embedded-tools/src/hardware-context/parsers/kicad.ts` 与 `sources.ts`；新增 `tests/platform/hardware-context/topology-ir.test.ts`、`schematic-routing.test.ts`、`topology-provenance.test.ts`。
- [ ] 4. 实现明确版本的 symbol/pin mapping。只使用工程内或随产品登记且 digest 固定的 KiCad symbol library 内容；将 symbol unit/pin number 映射与电气 pin type 分开记录。库缺失、版本不匹配、隐藏 pin 或多单元映射无法确认时返回 incomplete/unknown，不从封装、refdes 或网名推 pin 语义。文件：新增 `packages/embedded-tools/src/hardware-context/symbol-mapping.ts`、`tests/platform/hardware-context/symbol-mapping.test.ts`，并扩展本步骤 fixtures。
- [ ] 5. 已接入 Workspace 的受信工程清单，project-schematic.ts 按冻结页聚合为独立 HardwareContext，gate.ts 按清单中的独立 .net 复核，冲突与撤权阻止审核通过。node --test 下 source-manifest、project-schematic、schematic-netlist-comparison 分别通过 9、12、21 项。保留生产项目授权接入、失效与删除全链路验收。
- [ ] 6. 复用现有 review 与 coverage 门禁，不创建新审核库。每条可见连接保留 sourceRef 并走现有 CAS review；coverage 闭合覆盖所有应解析对象和 edge，未解析对象不能被审核动作补齐。验证 stale revision、摘要变化、并发 CAS、撤权与旧备份恢复。文件：`packages/embedded-tools/src/hardware-context/{review,review-store,gate,coverage}.ts`、`tests/platform/hardware-context/{review,review-store,gate,coverage}.test.ts`。
- [ ] 7. 增加少量保守的结构模式候选，例如上拉/下拉、分压、RC 和 I²C/SPI/UART 连接提示。候选必须只引用已解析的 component/pin/net objectId、规则版本和成立条件；数值缺失、方向不明或连接未审核时返回 unknown/候选，不声称电压、电路正确性或实测结论。KnowledgeService 合同可用时映射为共用 Claim/Derivation；不可用时仅返回非持久候选并记录阻塞，不另建知识模型或账本。文件：新增 `packages/embedded-tools/src/hardware-context/function-patterns.ts`、`tests/platform/hardware-context/function-patterns.test.ts`；合同确认任务归 KnowledgeService owner，不由此包复制实现。
- [ ] 8. 让 Agent/CLI 读取同一 revision 的有界结构摘要、功能候选和 unknown。解析及模式匹配由轻量本机工具完成；Agent 不常驻持有完整原理图/网表，也不因单次查询装载全项目。沿用现有 `hardware.inspect` 只读入口，输出 source/context digest、支持状态和来源引用；调用模型解释前构建字段白名单与字节预算受限的 ContextSnapshot，并按 `chat` purpose、EgressPolicy、预算与目的地复核，不把整个工程默认外发。无模型、断网或 VPS 不可用不阻断确定性解析。文件：`apps/cli/src/backends/hardware.mjs`、必要时 `apps/cli/src/main.mjs`、`apps/cli/test/main.test.mjs` 及对应 platform CLI 行为测试。
- [ ] 9. 实现显式 KiCad ERC 合同与 E19 远端执行适配：冻结 source-manifest/context digest、KiCad CLI 版本及工具摘要、规则/严重性/排除项、节点身份和长期默认资源/数据策略版本；由受信 Host/服务核验后为单次执行签发短时 capability，不向用户逐任务弹授权或 SSH 密码。校验回传操作/租户/节点/工具身份、输入 digest、输出大小并封存原始报告与未映射诊断。区分 clean、violations、blocked、unavailable、failed；ERC clean 仅表示该版本/配置未报告违规，不证明拓扑完整、功能正确、PCB DRC 或实测。覆盖工具缺失/错版、身份或源漂移、租户越界、并发配额耗尽、超时、输出上限、取消/回执未知、非零退出及 JSON 报告。未闭合 E19 时只跑合同/fixture/mock，不声称真实 VPS 可用。ERC 必须显式作为操作创建，不得由 `hardware.inspect` 隐式启动。复用既有 E19 Host/OperationJournal，不让客户端直接 SSH。
- [ ] 10. 将新增测试注册进现有 `embedded-tools` suite，并同步该 runner 的测试文件存在性检查、TAP 名称映射及必要的期望用例数；运行针对性与回归检查。文件：`scripts/lib/platform-test.mjs`。检查内容包括 fixture oracle、source/edge provenance、未知和跨页反例、review/coverage、worker timeout/output limits、断网成功的确定性解析、CLI 消费相同 digest；模型、S07 和 VPS 不可用时不影响结构解析。ERC 远端报告/门禁测试应覆盖；CI 不可用时不影响本机结构解析。

## 验证命令与完成条件

- `powershell -NoProfile -File scripts/test-platform.ps1 -Suite embedded-tools -ArtifactDirectory artifacts/flash-engineering/E17-kicad/check`
- `npm run platform:typecheck`
- `git diff --check`

通过条件：固定夹具的拓扑与人工真值一致，未解决对象显式呈现；同一输入、parser 和 symbol library digest 产生稳定 context digest；原理图与网表不一致时 fail-closed；coverage/review/current revision 缺一不可；Agent/CLI 输出能逐项追溯来源；关闭网络仍可完成 KiCad 结构解析；不以 mock 替代真实 KiCad 样例或 E19 产品派发证据。

**停止/继续:** 实际 `.kicad_sch` 语法/版本未被 fixture 覆盖、层级连接身份不明或 library license 不清时，只阻塞对应 parser/mapping 能力并保留 unknown；KnowledgeService producer 合同缺失时停止 Claim 持久化，继续拓扑和候选；S07、SPICE、API provider 或 E19 未就绪不阻塞本计划的本机结构切片。
