# 嵌入式系统集成：MCU 栈、嵌入式 Linux 与整机验证

状态：正式范围，待实现与实例验证。Windows优先；Linux/Yocto/Buildroot与RT-Thread属于完整交付，不能降为文档入口或“以后支持”。本规范使用可执行code-spec深度，细化现有系统集成能力，不替代[公共契约](2026-12-05-agent-platform-contracts.md)、[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)及[构建专项](2026-12-05-commands-build-simulation-performance.md)。

## 1. 范围、触发条件与责任

目标是让用户从工程/BSP/板型及已有配置出发，理解系统组成、调整配置、验证资源与版本兼容、构建实际固件/镜像、按明确目标部署，并根据当前启动/运行证据排障。用户选择的每类系统均有独立支持矩阵、正反例和真实结果，不能用一个通用CMake示例覆盖所有OS。

| 系统分支 | 正式交付内容 | 明确边界 |
|---|---|---|
| 裸机 | 启动/vector table、BSP/HAL/driver、linker/memory map、pin/clock/IRQ与主循环配置及实际构建/启动 | 不假设所有MCU共用寄存器/时钟/启动文件 |
| FreeRTOS | 正确port/heap实现、FreeRTOSConfig、任务/中断优先级、tick/stack及driver/middleware集成 | 区分厂商SDK包装和上游内核；不将全部`volatile`或固定优先级数字当正确性证明 |
| ESP-IDF | 芯片/IDF锁版本、sdkconfig/defaults、组件管理、分区/NVS、任务/事件/驱动与产物布局 | IDF内含FreeRTOS并不替代独立FreeRTOS分支验收；构建不得隐式flash/联网安装 |
| RT-Thread | 选定BSP、SCons/Kconfig、`.config`/`rtconfig.h`、`rtconfig.py`、Env/packages、FinSH/driver/组件与线程资源 | Standard/Nano及BSP差异分别声明；包索引与包源码版本不混淆；不把导出IDE工程当SCons原生构建通过 |
| Zephyr | west workspace/module锁定、board qualifiers、Kconfig fragments、DTS overlays、sysbuild domains、driver与子镜像 | `west update`属于依赖获取；`west build`不等于flash；board/model支持不能泛化至任意板 |
| Yocto/OpenEmbedded | 固定BitBake/Poky/layers、MACHINE/DISTRO/image recipe、kernel/DTS/bootloader/rootfs/packages/services、SDK/manifest/许可证证据 | Layer兼容、宿主及target架构分别验证；不同Yocto release不可混用语法/recipe |
| Buildroot | 原生defconfig/`.config`、BR2_EXTERNAL、toolchain、kernel/U-Boot/BusyBox、rootfs overlay与post脚本、完整镜像/许可清单 | 非通用目标包管理器；移除包或ABI/工具链变化须正确判定完整重建，不把旧output残留当新镜像 |

系统图与配置由`SystemIntegrationService`持有；执行通过已有BuildService/BuildPlan、ChangeSet、ArtifactStore、OperationJournal、Host/claims、DeviceLease/Topology、Egress与Memory上下文入口。不能另建“系统权限”“远程已成功”或设备租约数据库。记忆可提供有来源的建议；跨项目记忆不能改变当前板型、版本、批准或已冻结配置。

OTA、安全启动、量产、密钥熔丝不因支持Linux/RTOS自动成为已实现能力。镜像/包部署、备份、当前启动验证和可恢复路径属于本规范；每种部署方法明确支持范围。需要签名/OTA时只调用已单独核验的产品能力，未具备则显示受阻，不静默使用危险替代命令。

### 1.1 Linux单板机：目标、构建执行器与产品宿主

树莓派（Raspberry Pi）和香橙派（Orange Pi）作为Linux目标板纳入E19连接/部署与E20运行验证范围；名称代表板卡系列，不是架构或整系列兼容保证。当前交付路线是Windows x64运行Embit，经受管SSH connector访问明确选定的目标。单板机也可在另有实际证据时作为Linux构建执行器，执行器支持不代表可在其上运行完整Embit。直接在板上运行Embit桌面/后台服务属于后续独立Linux ARM64产品宿主适配，需重验运行闭包、进程/资源保护、桌面与安装；当前未实现、不作为Windows首发前置，不承诺ARM32产品宿主。

支持矩阵逐组合冻结板卡型号/修订、SoC与CPU ISA、实际内核架构、用户态位宽/ABI/libc、系统镜像来源/版本/摘要、kernel/DTB与boot身份、SSH及helper/工具版本、权限和操作证据。64位SoC运行32位用户态时不能按SoC名称选择ARM64 helper；CPU架构、用户态ABI和实际可执行文件加载能力分别核验，缺兼容helper时拒绝相应托管执行，不自动安装或提权。身份未知只阻需要该身份的动作，已有授权的有界只读观察可保留明确unknown。

已安装Raspberry Pi OS、Ubuntu、Debian或厂商镜像的目标可先交付SSH身份核对、受控文件传输、限时/限量进程执行及status/cancel、日志和应用部署；不要求先生成Yocto/Buildroot镜像，也不把这些发行版冒充SystemFamily=yocto/buildroot。connector绑定原DeviceService目标身份与当前OS/runtime观察快照，独立于源构建SystemGraph/BuildSet；其操作继续由原Host/Journal/权限和claim协调，未有可靠进程树收尾能力时相应执行保持受阻。Yocto/Buildroot源码构建与完整镜像验收仍按各自原责任执行。

GPIO、UART、I²C、SPI、板端Wi-Fi配置、镜像写入及Debug按具体板卡/内核/驱动/adapter和操作分别声明能力；需固定实际引脚映射、电平、接线、设备节点权限、复用功能和DUT/资源claim。SSH连通不证明外设可用，Linux设备节点存在不证明电气连接或安全读写；不沿用别型号的pin号，不自动改overlay、载入驱动、开总线或写板。

## 2. 官方依据与版本基线

2026-12-05先用Context7核对RT-Thread、Zephyr与Yocto官方文档，再读取固定源码/版本页；本轮仅研究，不运行上游代码。以下版本是适配器起始参考，实施时须登记实际安装/目标版本并实测，不能将文档可读当运行通过。

| 来源 | 固定版本/已读位置 | 对实现的约束 |
|---|---|---|
| [RT-Thread](https://github.com/RT-Thread/rt-thread/tree/97893c004c65760c638fd7eb571a08fc987a55e5) | v5.2.1，提交`97893c004c65760c638fd7eb571a08fc987a55e5`；`documentation/env/env.md`、`documentation/4.tool/scons/scons.md`；Context7 `/rt-thread/rt-thread` | 官方文档明确SConstruct/SConscript为Python代码，rtconfig.py及RTT_CC/RTT_EXEC_PATH影响编译；menuconfig生成rtconfig.h，`pkgs --update`下载选中包且latest可更新。部分入口可能取得Env脚本，执行前检查该固定版本配置并在DependencyPlan纳入，不能当纯读取 |
| [Zephyr](https://github.com/zephyrproject-rtos/zephyr/tree/3568e1b6d5cdd51a6b964a2a1d6d29200fea2056) | v4.3.0，提交`3568e1b6d5cdd51a6b964a2a1d6d29200fea2056`；`doc/develop/west/manifest.rst`、`doc/build/sysbuild/index.rst`；Context7固定v4.3.0的build/manifest文档 | manifest branch/tag解析为提交，west update可联网；sysbuild含多个domain与各自conf/overlay，产物不可只取第一个zephyr.elf。具体argv按冻结west/board文档验证，不能猜新版本选项 |
| [Yocto 5.0.11](https://docs.yoctoproject.org/5.0.11/) / [Poky](https://github.com/yoctoproject/poky/tree/ae2d52758fc2fcb0ed996aa234430464ebf4b310) | Poky yocto-5.0.11提交`ae2d52758fc2fcb0ed996aa234430464ebf4b310`；Context7 `/websites/yoctoproject/5.0.11`的构建/许可/离线配置；另读固定版本`ref-manual/system-requirements.html` | BBLAYERS/MACHINE/DISTRO及SRCREV属于构建身份；BB_NO_NETWORK用于fetcher离线判定但不是任意recipe的OS网络沙箱。官方允许WSL2但该版未对WSL2宿主验证，本产品必须自行实测，不宣称官方保证 |
| [Buildroot](https://github.com/buildroot/buildroot/tree/52ee2f5644da5389634b2465f1dc31deb5a4807c) | 2026.02，提交`52ee2f5644da5389634b2465f1dc31deb5a4807c`；`docs/manual/customize-configuration.adoc`、`customize-outside-br.adoc`、`rebuilding-packages.adoc`、`legal-notice.adoc` | savedefconfig/BR2_DEFCONFIG、BR2_EXTERNAL和legal-info有原生语义；删除包/更换工具链/依赖变化不是都能增量重建。legal-info含host/target清单及可能缺失项，不是法律合规的自动保证 |

不要复制官方示例中的全局shell profile修改、sudo安装、自动下载或通用设备路径。新前端适配器在读取本地已固定帮助/官方接口后生成结构化步骤；源码脚本是可执行依赖，先说明执行、文件与网络范围。

## 3. 版本化系统图与可执行数据契约

以下是新增产品schema，实施落在`packages/contracts/src/system-integration.ts`及Host对应验证；不是上游SDK已存在的类型。复用现有ImmutableReference、ContentRef、ProjectRootBinding、EngineeringEvidenceSubject、BuildPlan、CommandEnvelope和OperationReceipt，不复制其定义。

```typescript
type SystemFamily = "baremetal" | "freertos" | "esp-idf" | "rt-thread"
  | "zephyr" | "yocto" | "buildroot";
type SystemNodeKind = "board" | "bsp" | "bootloader" | "kernel" | "rtos"
  | "driver" | "middleware" | "application" | "package" | "service"
  | "devicetree" | "rootfs" | "toolchain" | "config";
interface SystemComponent {
  id: string; kind: SystemNodeKind; name: string; version: string;
  sourceRef: ImmutableReference; licenseRefs: ContentRef[];
  targetIds: string[]; configRefs: ImmutableReference[];
  compatibility: { arch: string; abi?: string; endian?: string;
    floatAbi?: string; osApi?: string; toolchainRange?: string };
  origin: "user" | "vendor" | "generated" | "external-package";
  generatedBy?: { generatorRef: ImmutableReference; inputManifestDigest: string };
}
interface SystemInspectRequest extends Pick<EngineeringEvidenceSubject,
  "projectId" | "worktreeId" | "rootRevision" | "sourceRevision"> {
  sourceManifestRef: ImmutableReference;
  targetIds: string[];
}
interface SystemGraph extends SystemInspectRequest {
  schemaVersion: 2; id: string; revision: number; digest: string;
  family: SystemFamily; boardRevisionRefs: ImmutableReference[];
  targetBindings: Array<{ targetId: string; targetRevision: number;
    targetIdentityRef: ImmutableReference; boardIdentityRef?: ImmutableReference;
    catalogSnapshotRefs: ImmutableReference[] }>;
  nodes: SystemComponent[];
  edges: { from: string; to: string;
    kind: "build-requires" | "runs-on" | "uses-driver" | "boot-after"
      | "service-requires" | "provides-interface" | "shares-resource";
    constraintRef?: ImmutableReference }[];
  diagnosticsRef: string; completeness: "complete" | "partial";
}
interface SystemConfigurationPlan {
  id: string; digest: string; graphRef: ImmutableReference;
  phase: "generator-preview" | "change-preview";
  sourceManifestRef: ImmutableReference; environmentRef: ImmutableReference;
  generatorRef: ImmutableReference; requestedConfigRef: ImmutableReference;
  changeSetPreviewId?: string; dependencyPlanRefs: ImmutableReference[];
  effectiveConfigRef?: ImmutableReference; resourceReportRef?: ImmutableReference;
  outputOwnership: { path: string; kind: "generated" | "user" | "mixed";
    previousDigest?: string; generatorRegionRef?: ImmutableReference }[];
  networkMode: "verified-offline" | "approved-fetch";
}
interface SystemBuildTarget {
  id: string; componentIds: string[]; targetId: string; configuration: string;
}
interface SystemBuildSet {
  id: string; digest: string; graphRef: ImmutableReference;
  configurationPlanRef: ImmutableReference; executorRef: ImmutableReference;
  configurationAppliedReceiptRef: ImmutableReference;
  builds: { id: string; componentIds: string[]; buildPlanRef: ImmutableReference;
    dependsOnBuildIds: string[]; expectedArtifactKinds: string[] }[];
  deployOrderRef: ImmutableReference; sbomRequirementRef: ImmutableReference;
}
```

`targetIds`是WorkspaceService中既有Target记录的ID。inspect解析其v2 `identityRef`，按每个targetId/revision在SystemGraph.v2.targetBindings中冻结HardwareTargetIdentity、独立板卡身份及HardwareCatalogSnapshot引用。绑定集合与请求targetIds逐项对应且每ID唯一，不使用平行数组位置推断归属。每个binding的identity必须与该Target revision的identityRef完全相同，boardIdentityRef必须与其boardIdentityRef一致；catalogSnapshotRefs是该芯片身份和可选板卡身份所引用快照的去重完整集合，不接受遗漏、额外或跨target拼接的目录。E17/E18的MCU/板卡身份至少关联厂商原始型号和订货码、架构/core、封装/引脚映射、存储变体、硅修订/勘误及板卡revision/BOM；具体工具/SDK、BSP、调试探针与操作能力仍由各自环境和操作支持证据核验。unknown/ambiguous/custom-unverified档案可以继续不依赖缺失字段的分析和操作预览，实际生成配置、构建、器件操作或确定性参数结论各自校验所需字段、工具与证据。自定义来源经公共合同生成的user-local目录快照与商用目录一样可定位、冻结及验证。`SystemGraph.digest`含完整targetBindings，当前Target或板卡BOM改版使依赖其旧版本的计划过期；仅发布新目录快照保留旧工程pin，显式重绑后才生成新的当前计划。旧SystemGraph/Target按原Schema历史读取，新增v2字段不回填历史，旧自由文本不作为精确芯片元数据。

E17/E18的MCU与板卡型号目录通过可更新的来源清单维护，不靠手工维护一个宣称全球齐全的静态字符串表。至少分别登记厂商产品/订货信息、datasheet/reference manual与package/pinout、silicon revision/errata、官方开发板型号及原理图/BOM、SDK/BSP/device-pack/调试器工具实际支持清单；后两类表达工具兼容性，不能替代物理器件身份。每一来源固定具体文档/下载文件版次、hash、许可和覆盖产品线，导入记录总行数、成功/拒绝/歧义/未解析数及别名冲突。目录刷新只生成新快照与差异预览，停产/删除/重命名不改写旧Target或旧证据；无联网时沿用已固定快照并标示来源更新时间。厂商数据不可再分发时允许只保存来源标识、合法的规范字段与本地导入摘要；非标OEM/用户自制产品通过有来源的custom档案补齐，缺证字段不靠近似型号填充。

SystemInspectRequest直接投影既有EngineeringEvidenceSubject的工程版本字段；project/worktree及rootRevision仍由ProjectRootBinding权威解析，sourceRevision与sourceManifestRef沿E01/E03的选源/源码快照和ArtifactStore。manifest固定head/index/disk/buffer的明确选择、路径/字节/模式、排除项及SourceInputMaterialization引用，不能从UI当前目录、最近工作树或逻辑projectId推断位置。客户端通过原选源入口取得快照引用；缺少明确选择或匹配快照时返回缺失项，inspect不创建worktree、不保存dirty buffer、不以磁盘替换所选buffer。服务核对根身份、版本与manifest归属后只解析其中获授权的封存内容；读取期间内容/根变化使本次当前图准备失败，已有不可变图可按历史查看。同ProjectId下两工作树即使rootRevision/sourceRevision数值相同也互不等价，图摘要包含上述完整绑定。

图的边有不同语义：build-requires和boot-after分别检测各自有向环；资源共享图允许环，不能用一个DAG判定所有关系。发现工程时先解析声明文件/元数据，不import/执行rtconfig.py、SConstruct、recipe、post脚本来“识别”；需要执行求有效配置时生成已授权的configure BuildPlan。未知版本/来源填明确诊断，不自动补最新版或猜许可。

`effectiveConfigRef`保存实际Kconfig/编译器/生成器解析结果、输入覆盖顺序与告警；requested选择不一定生效。graph、config、BuildPlan、artifact和runtime证据都保留目标/board revision，切目标不会改历史对象。大型图/日志分块Artifact+分页，沿现有1MiB帧限制。

### 3.1 服务方法与结果

```typescript
interface SystemGraphValidationRequest { graphRef: ImmutableReference; }
interface SystemConfigurationRequest {
  graphRef: ImmutableReference; desiredConfigRef: ImmutableReference;
}
interface FrozenSystemBuildRequest { buildSetRef: ImmutableReference; }
interface LocalBuildEnvironmentBinding {
  buildId: string; environmentRef: ImmutableReference;
}
type LocalBuildEnvironmentSelection = { localEnvironmentRef: ImmutableReference }
  | { localEnvironmentBindings: LocalBuildEnvironmentBinding[] };
type SystemBuildRequest = FrozenSystemBuildRequest | ({
  configurationPlanRef: ImmutableReference;
  configurationAppliedReceiptRef: ImmutableReference;
} & ({ executorRef: ImmutableReference } | LocalBuildEnvironmentSelection));
interface SystemDiagnosisRequest {
  targetRef: ImmutableReference; evidenceRefs: ImmutableReference[];
}
interface SystemValidationRequest {
  provenance:
    | { kind: "source-built-system"; graphRef: ImmutableReference; buildSetRef: ImmutableReference }
    | { kind: "application-artifact"; deploymentPlanRef: ImmutableReference;
        sourceEvidenceRef: ImmutableReference; compatibilityEvidenceRef: ImmutableReference;
        artifactManifestRef: ImmutableReference; targetRuntimeSnapshotRef: ImmutableReference };
  targetBindings: { connectorRef: ImmutableReference;
    targetIdentityRef: ImmutableReference; deploymentRef?: ImmutableReference }[];
  ruleRefs: ImmutableReference[]; stimulusRefs: ImmutableReference[];
  evidenceKind: "fixture" | "host" | "simulation" | "real-device";
  timeoutMs: number; cleanupPolicyRef: ImmutableReference;
}
interface SystemValidationPlan extends SystemValidationRequest {
  id: string; digest: string; expectedGenerationRefs: ImmutableReference[];
  steps: { id: string; dependsOn: string[]; targetBindingIndex: number;
    operationKind: string; inputDigest: string; verificationRef: ImmutableReference;
    requiredCapabilityIds: string[] }[];
  leaseSetPreviewRef: ImmutableReference;
  expectedRuntimeIdentityRefs: ImmutableReference[];
}
interface SystemEvidenceExportRequest {
  evidenceRef: ImmutableReference;
  destination: { kind: "managed-artifact" }
    | ({ kind: "workspace-path"; relativePath: string }
      & Pick<ProjectRootBinding, "projectId" | "worktreeId" | "rootRevision">);
  includeRawArtifacts: boolean; format: "json" | "zip";
}
interface SystemEvidenceExportPlan extends SystemEvidenceExportRequest {
  id: string; digest: string; artifactRefs: ImmutableReference[];
  sourceScopeRefs: ImmutableReference[]; resolvedDestinationRef: ImmutableReference;
  expectedDestinationDigest?: string; estimatedBytes: number;
}
interface SystemIntegrationService {
  inspect(request: SystemInspectRequest): Promise<SystemGraph>;
  previewConfiguration(graphId: string, expectedRevision: number,
    desiredConfigRef: ImmutableReference): Promise<SystemConfigurationPlan>;
  generateConfiguration(command: CommandEnvelope<{ planRef: ImmutableReference }>):
    Promise<OperationReceipt<SystemConfigurationPlan>>;
  applyConfiguration(command: CommandEnvelope<{ planId: string; digest: string }>):
    Promise<OperationReceipt<{ changeSetId: string; graphRef: ImmutableReference;
      buildTargets: SystemBuildTarget[] }>>;
  validate(graphRef: ImmutableReference): Promise<SystemValidationReport>;
  resolveLocalExecutor(configPlanRef: ImmutableReference, appliedReceiptRef: ImmutableReference,
    selection: LocalBuildEnvironmentSelection): Promise<ImmutableReference>;
  freezeBuilds(configPlanRef: ImmutableReference, appliedReceiptRef: ImmutableReference,
    executorRef: ImmutableReference): Promise<SystemBuildSet>;
  runBuilds(command: CommandEnvelope<FrozenSystemBuildRequest>):
    Promise<OperationReceipt<{ childOperationIds: string[] }>>;
  previewDeployment(request: DeploymentRequest): Promise<SystemDeploymentPlan>;
  deploy(command: CommandEnvelope<{ planRef: ImmutableReference }>):
    Promise<OperationReceipt<{ deploymentId: string }>>;
  previewValidation(request: SystemValidationRequest): Promise<SystemValidationPlan>;
  runValidation(command: CommandEnvelope<{ validationPlanRef: ImmutableReference }>):
    Promise<OperationReceipt<{ evidenceRef: ImmutableReference }>>;
  diagnose(targetRef: ImmutableReference, evidenceRefs: ImmutableReference[]):
    Promise<SystemDiagnosisReport>;
  status(operationId: string): Promise<OperationReceipt<unknown>>;
  cancel(operationId: string): Promise<OperationReceipt<unknown>>;
  previewExport(request: SystemEvidenceExportRequest): Promise<SystemEvidenceExportPlan>;
  exportEvidence(command: CommandEnvelope<{ planRef: ImmutableReference }>):
    Promise<OperationReceipt<ArtifactManifest>>;
}
```

preview/validate可返回依赖缺失或待执行配置，不假称已经生成文件。phase为generator-preview时列输入/生成范围及依赖，不得填伪造ChangeSet；generateConfiguration通过已授权受管操作运行generator，返回**新ID/摘要**的change-preview，必需具有有效changeSetPreviewId/effectiveConfigRef/resourceReportRef，runtime schema按phase验证。apply只接受change-preview，freezeBuilds核对其已应用回执与应用后graph/source revision，不能继续拿旧图生成计划。纯preview函数不能暗中运行Python/BitBake命令。`SystemValidationReport`含graph/config摘要、规则版本、逐项`pass/fail/unknown/not-applicable`、严重性、sourceRefs、观察值/单位和阻塞的操作；`SystemDiagnosisReport`含当前boot/run身份、观察事实、候选原因、缺证据与建议操作预览，不能把推测写成已修复。

配置计划的graphRef固定应用前图，sourceManifestRef必须等于该图所选源码快照，不能覆盖其工程/worktree/root/source绑定。generateConfiguration的隔离staging与生成输入、change-preview中的ChangeSet均来自该绑定；派发与apply前重核当前根/源码及所选缓冲区版本。applyConfiguration只将已批准ChangeSet写回该工作树，成功后返回同project/worktree/root、实际推进sourceRevision和新源码manifest的graphRef；根重绑或非本计划修改须重新预览，不能改写旧图/计划使之看似仍有效。partial/unknown及未解除恢复屏障不产生可构建的成功应用回执。

freezeBuilds核验configPlan、真实应用回执与返回的新图之间的来源关系；SystemBuildSet.graphRef必须为应用后图，不要求其sourceRevision/manifest仍等于应用前计划。每个子BuildPlan固定相同project/worktree/root/source版本，此分支worktreeId必填；inputSnapshot.sourceManifestId/sourceDigest指向该应用后源码manifest及摘要，root/source版本通过原manifest与EngineeringEvidenceSubject核验。domain各自的完整消费清单可以不同，但须明确关联该源码快照、生成产物及所选依赖，不能按执行时cwd、同名BSP或默认主树补输入。runBuilds派发前逐子计划重核，任何混树/旧图/来源变化均拒绝对应旧预览。构建及系统验证复用EngineeringEvidenceSubject/ValidationEvidence：finalSourceManifestDigest等于实际所验源码摘要，各methodRef生成各自subjectDigest；应用或修复产生新最终源码后，旧通过结果只留历史，是否适用由原checkEngineeringEvidence判定，不新建系统通过账本。

请求DTO均须验证ID/摘要、当前读取范围、有限数组和正数时限上限；`targetBindingIndex`必须存在且每步骤仅引用其冻结目标，Plan不能追加任意command/argv。只读diagnose消费已封存证据，不自动连SSH、执行新查询或调用模型；需要获取新日志/测量时创建SystemValidationRequest并走带能力/权限的步骤，模型分析另走已有Context/Egress/预算操作。

previewExport只读冻结evidence与所选原始Artifact闭包、目的地身份/覆盖前态、来源范围及大小；不在预览时创建文件。workspace-path目的地使用明确的ProjectRootBinding投影，resolvedDestinationRef固定该worktree的真实根/父目录/最终路径；不能从源工程、当前页面或默认主树补worktreeId。源证据与目的地身份分别保存；明确授权导出到另一工作树允许，但不能重标源证据归属。实际exportEvidence属于workspace-write，经过外层CommandPreview后复用既有Artifact导出/容量/retention服务，派发前重验当前读取/撤权范围、目的地rootRevision/物理身份及已存在内容摘要；根重绑、缺文件/空间/权限不发布完整导出。导出包含project/worktree/root/source、source manifests与文件hash并可重读核对，不带凭据/运行权，不启动硬件或模型。历史证据可按原版本导出，不能因来源已推进而把它重新认证为当前通过。需要发送到外部服务时另走既有Egress具体目的地/用途，local导出计划不能夹带网络上传。

## 4. 多文件配置、资源与组件兼容

生成流程为读取冻结输入→隔离staging配置/生成→收集实际差异和effective config→ChangeSet预览→批准应用→重新核对图→BuildPlan。生成器在staging内运行，使用受管进程/输出根与容量预留；进入用户工程的修改全部通过E02，不能保存menuconfig后绕过ChangeSet直接覆盖源码。

| 内容 | 归属与保护 |
|---|---|
| `.config`、sdkconfig、prj.conf、defconfig等用户配置 | 保留注释/编码/未知键与来源；不把临时effective config无差别覆盖输入文件 |
| rtconfig.h、autoconf/生成DTS、linker输出 | 记录generator与输入摘要；重新生成只覆盖仍匹配上次生成摘要的区域/文件 |
| Cube生成代码或含USER CODE区域的文件 | 使用该版本已验证区域解析器；手工区外也可能被用户修改，预览必须展示并拒绝静默覆盖 |
| 多镜像/多domain配置 | 每组件拥有配置与生成清单，必要依赖作为批准集合；不允许只应用半组后继续关联构建 |
| recipe、SConscript、post-build/post-image脚本 | 视为可执行工程输入；授权范围和网络/输出影响可见，不能标作无副作用配置文本 |

dirty buffer、外部改动、生成失败/中途崩溃遵循ChangeSet逐项unknown/retained及屏障；系统集成不能用“重新生成即可”绕过恢复核对。批准后输入变化返回PreviewStale/SourceChanged。两轮相同配置允许生成非确定内容但必须暴露差异；不能伪造稳定hash认证。

资源规则从选定芯片/board/BSP/OS版本与已验证资料取得，至少覆盖：pin复用/电气功能、clock source/PLL/总线分频、DMA controller/channel/request、IRQ优先级与RTOS可调用范围、任务优先级/stack/heap策略、链接段/地址/对齐/重叠、tick/timebase、cache/DMA一致性、外设及服务的独占/共享。

规则记录`ruleId/version/sourceRef/resourceId/owners/requested/effective/constraint/observed/unit/result`。不同OS的优先级方向、可用位数、ISR API约束分别解释；未知时不套固定数字。静态内存/stack估计与runtime high-water分开；未知heap占用不填0，静态配置通过不证明最坏时延或电气正确。

中间件覆盖存储/文件系统、USB、网络/TLS、传感器、GUI等项目实际选择的类别：记录版本、内存/线程/时钟需求、OS/driver依赖、feature开关与许可证。解析约束冲突时定位组件与原声明；自动推荐仅生成候选图和Diff，不擅自升级/替换组件。每个分支至少验证一个实际driver与一个非空中间件依赖；范围矩阵保留更多组件的未验证状态，不宣称任意组合均兼容。

## 5. MCU 原生系统前端

E18新增system frontends，将系统输入翻译成E03的BuildPlan，并复用已验证编译器adapter；不复制六类编译器实现。裸机/FreeRTOS/ESP-IDF/RT-Thread/Zephyr分别登记`detect/configure/build/diagnostics/artifacts/deploy/debug`能力、固定工具/SDK/BSP与实际工程证据。

- RT-Thread：解析BSP的Kconfig、`.config`、rtconfig.h、rtconfig.py、SConstruct/SConscript与packages元数据；Python文件只静态提取明确支持字段，动态表达式标需执行解析。Env/packages与SCons原生构建分开；固定包索引、每包源码提交/校验和及许可证，`latest`只能在明确依赖刷新预览中解析，冻结后不能漂移。自动包更新/首次Env下载必须关掉或纳入已批准DependencyPlan，不能宣称menuconfig天然离线。
- Zephyr：固定manifest及imports、group filters、modules、west/SDK、board qualifiers和sysbuild版本；记录每项目实际提交而非只保存west.yml路径。prj.conf/CONF_FILE、DTS overlays与每domain配置顺序进入输入manifest，产物按domain关联bootloader/application及flash runner能力。west update/SDK安装单独计划；不能把west flash混入build步骤。
- FreeRTOS与裸机：冻结启动/port/heap/linker、厂商HAL/driver与所用编译器ABI，实际解析effective宏和链接段；配置移植不能同时编入两个heap实现或错误port。裸机中断vector/初始化顺序必须来自当前目标；RTOS切换是多文件ChangeSet，不是改一个下拉框。
- ESP-IDF：扩展E04已有adapter，复用目标/分区/flash manifest；组件依赖锁、IDF自带OS/工具版本与sdkconfig有效值进入图。E18不得另建idf.py执行器或把ESP-IDF内核验证算作独立FreeRTOS工程已经通过。

实际通过条件包含：原生配置→构建→本轮产物→相应运行环境的初始化/driver/线程或主循环证据；缺设备可先完成构建和仿真，但实板子项仍受阻。支持某芯片编译不等于该板所有driver已测试。

## 6. 本地 Host 与 WSL2/Linux 构建执行器

SystemBuildSet.executorRef引用按kind严格区分的BuildExecutorProfile，不是EnvironmentProfile的别名。MCU系统前端可使用已验证的Windows本地工具链，不以安装WSL、SSH或Linux helper为前置；Yocto/Buildroot仍必须选择实际Linux执行器，不从本地MCU构建通过推断其可用。

```typescript
type BuildExecutorProfile = LocalHostBuildExecutorProfile | LinuxBuildExecutorProfile;
interface LocalHostBuildExecutorProfile {
  id: string; revision: number; kind: "local-host";
  identity: { machineIdentity: string; bootIdentity: string;
    authorityId: string; authorityEpoch: string; userSid: string };
  graphRef: ImmutableReference; configurationAppliedReceiptRef: ImmutableReference;
  environmentBindings: LocalBuildEnvironmentBinding[];
  supportedFamilies: Exclude<SystemFamily, "yocto" | "buildroot">[];
  networkPolicyRef: ImmutableReference;
}
interface LinuxBuildExecutorProfile {
  id: string; revision: number; kind: "wsl2" | "linux-connector";
  identity: { hostId: string; bootId: string; distributionId?: string;
    wslVersion?: 2; sshHostKeyDigest?: string; userId: string };
  agentProtocolVersion: string; agentBinaryDigest: string;
  credentialRef?: string; remoteRoot: string;
  filesystem: { identity: string; caseSensitive: boolean; symlinks: boolean;
    unixModes: boolean; freeBytes: number };
  environmentRef: ImmutableReference; supportedFamilies: SystemFamily[];
  networkPolicyRef: ImmutableReference;
}
interface ExecutorRunBinding {
  executorProfileRef: ImmutableReference; parentOperationId: string;
  remoteRunId: string; executorBootId: string; processClaimId: string;
  authorityBinding: { rootId: string; restoreGeneration: string;
    authorityId: string; authorityEpoch: string; fencingToken: string };
  inputManifestRef: ImmutableReference; outputManifestRef?: ImmutableReference;
  executorReceiptRef?: ImmutableReference;
}
interface TargetConnectorProfile {
  id: string; revision: number; dutId: string; endpointIdentity: string;
  kind: "ssh" | "serial" | "probe" | "simulation";
  hostKeyDigest?: string; credentialRef?: string;
  allowedOperations: string[]; targetRootRefs: ImmutableReference[];
  helperProtocol?: string; helperDigest?: string;
}
```

### 6.1 本地执行器引用的生产与复验

applyConfiguration的成功回执同时公开buildTargets：原系统前端从该次已应用配置和新graph产生的完整构建单元目录，id在此回执内非空且唯一，并固定componentIds、targetId和configuration。组件可被多个单元共享，同一target也可有不同构建单元；每单元对应一个环境及一个子BuildPlan。此目录仅描述构建目标，不是执行授权或已冻结BuildPlan；UI和CLI都读取同一回执取得选择ID，无需UI私藏ID。完整单元目录在apply预检阶段从拟应用配置核对；无法确定时在写入前返回具体缺项，不伪造可构建回执。目录随成功应用结果持久关联，应用partial/unknown仍按原恢复规则阻塞；不能因结果持久化失败把已落盘修改记为未发生，也不能在构建预览或派发时运行脚本猜单元。

E18在原SystemIntegrationService实现resolveLocalExecutor：消费配置计划、成功应用回执及显式LocalBuildEnvironmentSelection，核验回执对应的新graph与buildTargets，通过原环境服务核对已有验证证据的EnvironmentProfile引用、通过当前认证Host读取身份，沿ArtifactStore封存LocalHostBuildExecutorProfile并返回ID/摘要引用。identity投影数据生命周期§4.1的HostAuthorityDescriptor与RootOwnerBinding实际machineIdentity/bootIdentity/authorityId/authorityEpoch/userSid，不接受客户端自报主机或据路径猜工具。environmentBindings以回执内的buildId冻结各自profile的id/revision/digest、ToolIdentity及SDK/依赖身份；同一Host允许不同构建单元选用不同adapter/target环境，supportedFamilies只来自这些已验证组合。解析仅读取授权范围及保留受控引用缓存，不启动版本探测、配置/构建、安装、联网或获取执行claim；缺可信环境/身份返回具体缺项，需新探测时另走原受管操作。

UI和纯CLI均可在SystemBuildRequest显式选择localEnvironmentRef单环境简写，或localEnvironmentBindings逐构建单元映射。预览先核验配置应用回执并取得应用后图/单元目录，再resolveLocalExecutor，将所得executorRef交freezeBuilds，最终仍只封存FrozenSystemBuildRequest。单环境简写仅在该环境适用于全部构建单元时展开为映射，不猜另一个默认profile；多环境映射必须完整覆盖该回执buildTargets[].id，未知/重复/漏项均拒绝。共享组件C分别出现在M7/M4两个构建单元时可绑定E7/E4，不按componentId合并或强迫不同子BuildPlan使用同一环境。executorRef、单环境简写、逐单元映射三选一，均不能与buildSetRef混用；直接提供executorRef必须解引用为合法BuildExecutorProfile，普通环境引用不能冒充执行器。预览不因远端缺失或失败自动退回本地，也不从当前UI选择/全局PATH自动补选环境。

freezeBuilds及每个子计划派发前重验执行器kind/摘要、当前Host身份、环境版本/工具平台及其与配置和子BuildPlan的对应关系。local-host的graphRef和configurationAppliedReceiptRef须匹配实际应用后图及本次回执；SystemBuildSet.builds[].id/componentIds与回执目录逐项一致，其buildPlanRef中的targetId/configuration须匹配该单元。每个子BuildPlan的environmentId/revision/digest匹配对应buildId的环境，而不是与其他子计划强制相同，steps[].toolId须属于该环境的已验证ToolIdentity；各环境均需适用于同一真实Host及对应目标。目录引用、映射与子BuildPlan一同进入集合摘要，派发只核验不重新选择。混用本地与远端字段、错回执单元/工具平台、环境变更、Host重启/authority换代或引用归属不符均拒绝旧计划，错误通过原InvalidInput/PreviewStale/SourceChanged或HostAuthority错误返回，不静默重新封存。配置使用的生成工具与构建工具不同须有原环境清单中的明确绑定，不能用同名工具替换。

local-host沿原BuildService→Host执行，继续使用原Journal、TaskRunTree、Job、SharedResourceClaim、输入/输出根及容量规则；root/restoreGeneration/operationId/fencingToken在原准入事务绑定，不由profile预授予。取消、崩溃、ACK丢失按原操作查询/收尾，unknown保留claim。local-host不具有remoteRoot、helper或remoteRunId，也不创建ExecutorRunBinding；该绑定只用于下节Linux代理。E18负责本地分支，E19负责远端分支，共享schema由原owner先冻结，E18不等待E19整包。

### 6.2 Windows 到 WSL2/Linux 执行

Yocto和Buildroot使用真实Linux构建环境；Windows仅提供产品UI/协调入口。WSL2与独立Linux connector均为正式执行器分支，各需实际工具运行/取消/恢复证据；缺某环境保持受阻，不能悄悄只交付其中一个。两种构建系统各需完整镜像实例，并在另一执行器至少验证同冻结输入的实际构建/产物身份；发布支持矩阵逐组合标结果。不能把WSL命令退出、SSH断线或Windows父进程消失当远端构建已停止。

**本机轻量与远端默认卸载（产品级约束）：** 当前四台项目 VPS 是 Agent 默认资源池的开发/验收节点；面向发行用户的默认资源池由 ChipDeck 产品托管控制面提供。四台开发 VPS 不自动成为生产节点，须逐台通过 E19 生产纳管与安全门禁后才可承载用户任务。GUI 与 CLI 对构建、仿真、资料批处理等已标记的重负载操作采用 `remote-preferred`，由产品控制面按节点能力、身份、工具链、许可、容量、租户配额和数据范围自动选择合格 executor。用户不需要逐任务选择 VPS、输入 SSH 密码或确认默认资源派发；已有有效账户/设备身份和长期默认策略后，服务端自动产生单次有界执行能力。该内部能力、HostAuthority、fencing 与 executor 验证仍是强制门禁，不等于逐任务用户确认。轻量只读检查、命令解析/预览、UI、工程/权限权威及结果查看留在本机。任务状态、目标节点、选择理由及最小数据传输清单应可回看，不通过弹窗阻断常规工作流。只物化该任务所需的冻结输入，不上传完整工作区或任何凭据；超出长期策略或工程范围的输入必须拒绝并解释具体缺项，不改为本机执行来掩盖。新内容生成/公众号发布工作流不因 VPS 属于默认资源池而自动获准，须另定产品范围。没有当前合格节点、身份/容量/隔离不可核验、租户配额耗尽、所需服务凭据不可用或节点失联时，CLI返回明确阻塞/等待状态，不自动回退本机或改派未合格节点。用户可显式选择“重新预览后本机执行”，但须核验本机资源并说明会增加本机负载；不得以一般 fallback 绕过。客户端空闲及轻量工作负载的CPU/内存目标和远端默认卸载效果需在产品性能专项记录基线与实测值，不能用“轻量”文案代替测量。

**四台 VPS 的开发环境分工见 §13。** `jdcloud` 是小型构建的首选开发候选，`us`、`lima` 和 `tencent-hermes`（SSH 别名 `hermes`）用于兼容性和轻量验证。它们当前是开发/验收节点，不是面向所有 ChipDeck 发行用户的生产共享池；生产控制面、租户隔离、配额/公平调度与每台节点的生产验收均须先完成 E19 门禁。每次传输按长期策略核对带宽和流量预算。四台均不作为本地大模型推理节点或完整 Yocto image 验收机。SSH 探针只证明相应操作的观测结果。生产纳管须另按 §6.2.1 验证，首阶段每个操作只选一台合格节点。

**公共 API 与预算约束：** 能用公开、可追溯且不需上传私有工程的接口取得器件元数据、官方手册索引、版本/漏洞信息或上游源码线索时，优先复用这些接口，避免复制数据服务或自建常驻服务。每个外部 API 接入必须登记用途、官方文档、认证方式、当前免费额度/速率限制、超额价格、许可/归属要求、发送字段、留存策略和降级行为；调用前按供应方当前条款实施限速、缓存、去重、字节/次数预算和退避，保留响应来源、获取时间、版本与内容摘要。搜索只发送完成查询所需的最少元数据；原理图、网表、源代码、凭据和私有构建产物不得发往公共搜索/API。外部结果是带来源的候选或资料，不直接升级为本地事实、验证结论或实测结果。达到限额、出现计费不确定、认证缺失或服务不可用时，返回可解释的 partial/blocked 状态或排队；禁止静默改用付费额度、代购服务、代理池、绕过限制的抓取或本机安装大型工具链。

目前不得假定存在可免费调用的通用 STM32 云编译 API。ST Edge AI Developer Cloud（现有 Model Bench/Edge AI 工作流）提供免费云端 AI 模型优化、量化、板级基准测试及 REST/Python 工作流接口，可为相容的 STM32 AI 子任务生成模型 C 代码或项目；它需要 ST 账户并上传模型/数据，不等同于接收任意 STM32 工程并编译用户完整固件。只有模型格式/目标受支持、当前 API/账户条款及数据保留要求核验通过、且模型/数据允许发送时，才可作为可选 AI 专项执行器；不发送完整私有工程，也不把云端基准结果当成用户实板实测。Compiler Explorer 等公开代码实验服务仅可用于明确适用的短代码片段验证，不得接收私有源码，也不能替代完整工程的配置、链接、固件产物清单与可复现回执。GitHub Actions REST `workflow_dispatch` 可触发仓库工作流，但需要 `Actions: write` 权限；标准 GitHub-hosted runner 在公开仓库适用免费规则，私有仓库受账户计划额度与超额计费约束。只有源码本就公开，或私有仓库的当期额度/费用、授权和披露范围经项目策略核验后，才可使用；不得为取得免费 runner 而擅自公开私有工程或把仓库写令牌交给构建脚本。完整固件构建优先复用通过 E19 验收且已计入用户现有成本的自有 VPS；未有合格节点时保持 blocked/排队，不自动开通新的云服务或退回本机装完整 SDK。

**ESP32 构建和本机交付。** 仅在通过 E19 验收且承担对应目标的节点部署 ESP-IDF、交叉工具链、Python 环境、CMake/Ninja、依赖和缓存。沿用 BuildService 和单节点 BuildPlan。客户端自动取回声明产物，按项目和构建版本展示并提供导出。断线后按原任务续传，校验失败不得覆盖已有固件。E11 在本机核对目标、工具版本、分区、各镜像地址与摘要，使用受控烧录工具。禁止直接执行远端脚本或调用可能重建工程的 idf.py flash。失败或取消且已确认终止的任务无需成功固件即可清理，先核对回执并保存必要诊断。未知状态仍须隔离对账。

#### 6.2.1 VPS 多节点池的后续集群设计

本节定义面向 ChipDeck 发行用户的产品托管共享执行池：ChipDeck 控制面运行在受管产品服务域，多个可独立失效的 Linux executor 通过主动出站安全通道接入，不预设它们位于同一私网、同一云厂商或互相可信。当前四台 VPS 只属于开发/验收资源；除非逐台通过 E19 生产门禁，否则不得把发行用户任务路由到这些节点。生产阶段首个可交付闭环仍是单次操作单节点；调度并行、跨租户公平排队和故障恢复能力只有在对应能力有真实验收后才开放。它服务于有界构建、测试、仿真和资料处理，不承载用户模型 API 代理、大模型推理、设备控制权或通用远程桌面。

CLI负载策略：构建、测试、仿真和资料批处理默认 `remote-preferred`；纯本地小型lint/解析等可由任务类型策略列入 `local-lightweight`。CLI无交互终端时与GUI使用同一长期默认资源策略及Host派发权威，不等待隐藏输入、不要求逐任务远端授权确认，也不擅自把重任务改成本地运行。长期策略和工程范围不涵盖该输入时，返回具体策略/范围拒绝；E19节点身份、能力、隔离或有效期核验失败时返回 `ExecutorUnavailable` 或 `HostAuthorityUnavailable`。`--executor local`是明确的本机覆盖选项，执行前核对峰值资源并记录policy override。重试仅重试状态查询/安全传输片段；运行中的构建不因CLI退出而自动切本机或另一节点。

**权威与组件边界。** 必须区分开发者私有执行器与面向分发用户的共享执行服务。前者可由本机 Host/HostAuthority 持有用户授权、父操作与OperationJournal、工程身份、密钥、预算、取消意图及最终状态；不得把该模式宣称为普通用户共享VPS池的产品架构。后者必须有产品控制面/任务网关作为租户身份、长期策略、配额、公平调度和任务路由的权威；客户端Host负责本地工程身份、输入冻结、既有OperationJournal/TaskRunTree生命周期与结果导入，服务端只接受带可信用户/tenant身份、项目范围、冻结输入摘要及短期能力的任务。不得让匿名客户端直接访问VPS，也不得将用户SSH私钥交给客户端或任务。服务端仅保留按既有operationId/runId索引的排队、路由、容量lease和receipt引用，不新建独立的每任务结果账本；执行状态与最终结果沿现有E19生命周期/Journal回到Host。身份、操作状态或恢复对账冲突时保留unknown，不自动重派。四台VPS仍是候选worker，不承载共享控制面或账本，节点间不得互相派单。该控制面属于未来产品分发架构，当前未实现；在其身份、账本兼容、策略、配额、公平调度和恢复合同验收前，普通分发用户的远端派发必须保持关闭。

**Connector 通道。** 开发者私有执行器可采用本机 Host 与节点直连；面向分发用户的共享池必须由产品控制面/任务网关承接用户任务并路由至主动出站连接的 VPS worker，不能要求每位用户暴露本机 relay 公网地址，也不能默认为用户私建控制面。通道只传递有界任务信封、心跳、状态与回执，源码/产物走单独固定的加密对象传输通道。服务到 worker 的节点身份须由运营方带外纳管并 pin；客户端通过受信产品身份与服务端建立认证。控制面不可达时拒绝新任务并保留在途任务状态待对账，不由 worker 自选其他队列。所有协议消息带版本、节点/authority epoch、nonce、序号、摘要及大小限制，拒绝重放、降级和未知字段。任务租约仅用于检测过期，不足以证明远端进程已停止或可安全重派。

**账户/设备身份与节点纳管。** 发行用户的远端资源池必须默认支持无交互使用：首次运行在后台生成不可导出的 OS/TPM 保护 device identity 并向产品控制面注册，用户不创建 ChipDeck 账户、不做设备授权、不配置 VPS，也不逐任务确认；服务端为该安装分配隔离的 device tenant、默认额度及短期 run capability。若平台安全能力不满足准入或配额策略，则远端资源功能显示 unavailable，不能弹 SSH 密码/授权任务或回退到客户端内置凭据。不同设备默认独立身份、任务空间与配额；跨设备恢复同一项目权限/任务视图为可选能力，只有此能力才要求账户或组织 identity 绑定，且不共享 SSH 私钥。为防匿名滥用、重装绕过和共享 VPS 成本失控，匿名 device identity 必须有每设备/每租户并发、CPU/内存/存储/网络/运行时/请求速率配额、滥用检测、重装/撤销处理和可信安装注册流程；该模式及滥用边界须在 E19 产品验收前验证。每台worker另由运营方独立纳管：稳定nodeId、云实例身份（可得时）、Linux machine-id摘要、OS/架构/ABI、helper manifest摘要、启动/运行代、资源和网络策略。生产worker通过受管service identity/mTLS证书连接控制面；其签发、轮换、吊销、身份变化隔离和helper摘要核验均须通过E19验收。控制面自动签发的单次短期run capability绑定account/tenant/device身份、root/restoreGeneration、父operationId、runId、nodeId、输入摘要、允许命令/输出根、资源上限、到期时间、fencing token及一次性nonce；跨tenant、重放、过期或撤权均拒绝。节点退役先停止新准入、结清/隔离在途run，再吊销service identity与缓存密钥。客户端不配置或持有VPS SSH私钥，不弹SSH密码框。

**资源发现、租户配额与公平调度。** 节点定期向产品控制面报告带采样时间的CPU/内存/磁盘/配额、负载、helper/工具链manifest、网络速率与月度流量水位；数值只是有时效的观察，不是租约。派发前控制面校验tenant身份和静态资源配额，再由节点本地原子reservation复核实际可用量，扣除运行中及暂时未知run的reservation并保留OS/服务余量。候选须满足任务的OS/架构/工具链/许可/网络和输入位置约束，再由tenant隔离的加权公平队列按能力满足、拥塞/成本及区域/数据边界选择；配额覆盖每tenant并发任务数、CPU/内存、磁盘、单任务时限、上传/下载字节与请求速率，并设全局预算和滥用速率限制，具体数值由生产运营策略配置。无合格节点返回 `NeedsCapacity`/`ExecutorUnavailable`，配额耗尽返回 `QuotaExceeded`，不自动扩大权限或切本机。计划冻结选择策略版本、容量估算与reservation摘要；控制面路由记录只关联既有operationId/runId，不建立新任务账本。实际run只使用冻结节点，不因负载变化暗中漂移；排队任务只有经原Host生命周期重新核验后才能重新排队。

**输入、缓存与隔离。** 远端编译需要让所选executor读取本次冻结源码；默认由Host只传输BuildSet/Task manifest列出的必要文件，按内容摘要物化到tenant/run独占staging，并计量传输字节。受支持的私有仓库拉取模式也必须固定不可变commit、纳入同一输入manifest，使用只读短期令牌代理；两种方式都不把SSH/Git凭据交给构建进程。客户端在长期默认策略覆盖的工程范围内不逐任务确认传输，但用户可回看目标节点、文件/hash/字节、执行区域与保留期；排除凭据、未跟踪私有文件和策略外文档。传输使用认证加密通道，远端staging按tenant/run隔离并执行磁盘/时限配额。只有原进程树已证实终止、状态已结清、输出manifest和产物已校验并导入本机既有ArtifactStore后，才能清理该run的源码暂存；清理要留摘要与结果回执。状态为unknown/recovery-required时隔离并保留原run数据供对账，不能为清理而提前删除，也不能向另一节点重派同一run。返回的固件文件（例如工程声明的ELF、HEX、BIN及映射/清单）作为带输入摘要、工具链版本、目标与SHA-256的Artifact交付给用户并保存到本机项目ArtifactStore；Host校验产物大小/摘要/类型后才允许导出或进入本机烧录流程。不同租户/项目/run使用经验证的强隔离执行单元；共享只读依赖缓存必须按租户/内容hash、许可和来源隔离，不能从路径名命中。节点输出必须来自声明目录，返回manifest、hash、大小、工具/环境摘要和日志引用；Host校验清单及结果与输入绑定后才导入既有ArtifactStore。公网包源、私有仓库访问和构建recipe网络按产品allowlist/长期策略约束；VPS不因具备公网而获得任意互联网访问。

**不可信构建代码与节点污染。** 构建脚本、依赖安装脚本、测试和用户自定义生成器视为可执行不可信代码；即使工程归用户所有，也可能因依赖或仓库内容被攻陷。任务执行身份不得读取connector/service身份凭据、其他run或tenant目录、云实例metadata或节点操作系统秘密。容器/目录权限隔离只减少误访问，不能单独宣称抵御内核逃逸或恶意root代码。面向发行用户的跨tenant共享节点必须有经验证的强隔离执行边界（例如一次性VM/微VM或同等隔离能力）、禁止任务访问宿主管理面、出站网络默认拒绝并按DependencyPlan开白名单、只读输入与独立输出卷、每run资源/进程/磁盘限额和可验证销毁。当前四台开发VPS若仅提供持久普通用户/cgroup而无强隔离，只能承载同一受信开发域的受控任务，不得接受互不信任的终端用户任务。检测到越权文件/网络访问、残留进程、篡改helper或隔离验证失败时立即cordon节点、冻结新派发、保存最小诊断证据、撤销该节点任务能力并标记其所有缓存/产物待重新验证；节点清洁状态无法证明时重建系统/执行环境后受管重新纳管，不能靠删除工作目录恢复可信。秘密不得作为环境变量、argv或普通文件传给构建任务；确需私有依赖时使用短期、只读、单源令牌代理，构建子进程不取得令牌本身。

**并行与共享资源。** 只有BuildSet已拆成互不写同一输出、具有独立operation/run身份的子计划时才允许多节点并行；父任务保存子计划清单、依赖边、合并规则和最终必要断言。产品控制面按tenant公平队列和冻结配额分派独立子计划，每个子任务只占一台节点；不同tenant之间不共享可变工作目录、执行进程或可写缓存。相同tenant/源码下可复用只读CAS缓存，不共享可变工作目录。多个客户端或恢复代对同一run的竞争由现有HostAuthority fencing与operation身份拒绝；控制面只按既有operationId/runId协调路由和lease，不另建平行任务真相。最终聚合逐子run保留pass/fail/unknown/cancelled，缺一项不能用多数成功覆盖；缓存命中也须核对完整输入/工具摘要并保留可复现来源。

**开发交付并行与进度（强约束）。** 本规格及其实现按依赖图推进：前置实现和接口证据已就绪、输入冻结且写入文件 owner 互斥的独立任务，必须并行派发以缩短关键路径；共享schema、注册入口和动态状态文件须指定唯一 owner，先冻结契约再并行消费。每个切片定义可观察的验收条件，交付后立即集成并运行相关回归、记录真实结果，再启动下一项；完整批次另运行组合门禁。HANDOFF 是唯一当前进度入口，逐项记录已验证完成、进行中、阻塞及下一项，并绑定代码路径、验收命令/退出码、未满足依赖和解除条件。仅验收通过且集成后的工作计作完成；派发数、Agent 数、代码量、静态文档或模拟结果都不算进度。不得为提速跳过依赖、契约冻结、独立审查、必要测试或产品验收门禁；所有并行须保留失败证据并避免重复实现、共享文件争写及未验证项被折算为完成。

**取消、失联和恢复。** 取消先在原Host OperationJournal记录并阻止未派发子任务，再经控制面向节点发送幂等cancel；只有helper确认所属进程树/cgroup已终止并释放claim/租户配额才结清。断连、ACK丢失、Host/控制面崩溃或helper重启时标unknown/recovery-required并保留reservation/claim，按原operationId查询节点持久回执、cgroup与输出manifest；不知道副作用是否结束时不得重派相同run或自动换机。只对明确声明纯函数、输入固定、无外部写入且原节点证实已终止的步骤，原Host生命周期才可创建新run并自动签发新的短期能力；不要求逐任务用户确认，但不得新建脱离原任务的重试。远端时钟仅用于诊断，不作为防重放依据，nonce/epoch/TTL由控制面和Host校验。

**容量与适用限制。** 当前四台候选资源有限且配置不完全一致，池化只提升可用的并行小任务容量，不把总CPU/磁盘视作单机容量；大内存、完整Yocto、需要长期工具链镜像或真实硬件连接的任务须明确阻塞/另配执行环境。每节点磁盘预留包括系统安全余量、活动staging、产物和受控缓存；达到水位暂停新接纳，清缓存仅删可重建且未被活动计划pin住的数据。网络传输预览纳入`tencent-hermes`已知限速/流量预算（实时数值仍需核验），其他节点未核实的带宽/流量不得假设无限。

**分阶段交付与退出条件。** G0：四节点独立登记/host key复核/只读盘点；G1：每次单节点、固定输入、受控build/回执/取消；G2：两个不同已纳管节点同时竞争同一受限容量与fencing、失联恢复、恶意/过期能力拒绝；单节点双请求只能覆盖本地原子reservation子范围，不满足G2；G3：拆分的无副作用子任务双节点并行、聚合与缓存一致性；G4：节点维护/排空/升级/退役和真实断电浸泡。阶段失败不阻塞单节点或本地轻量能力。升级helper需按节点逐个排空并固定版本，未知在途run不能被升级清除。四台不能形成可信身份、可靠reservation与恢复闭环时，产品明确呈现为“独立远程执行器”，不宣传集群调度或高可用。

实现参考（仅作为设计输入，不表示采用其控制面或已完成集成）：Buildbarn `bb-remote-execution` 将 scheduler、主动请求工作的 worker 与 runner 分离，并以不同权限边界保护worker缓存输入；其规模化存储/调度部署超出当前四台小VPS需求。Bazel Remote Execution API 可参考Action/Digest/执行结果等内容寻址契约；只有接入支持该协议的构建客户端时才考虑兼容，不为非Bazel工程强行改造成Bazel action。Nomad 的client注册资源/driver、server筛可行节点并排序的机制可参考，但其共识控制面需要3或5个server的建议形态不适合把四台执行候选直接改成Nomad server集群。GitHub Actions self-hosted runner的安全说明指出持久runner可能被不可信工作流代码持续攻陷；因此本节把隔离、污染cordon和重建纳入准入条件，不把“每任务删目录”当清洁证明。具体仓库/许可证与版本评估进入S12依赖审查；不复制代码或默认引入容器镜像。

Linux executor是Host委派的执行代理：Windows Host仍为父操作/授权/资源权威，Linux helper只持所属run的进程组/工作目录锁、受限执行接口和持久执行回执。代理必须独立验证已认证连接、目标/计划摘要及其允许范围；不能把“父端说已授权”变成无范围远程shell。helper及Linux运行时使用固定版本/摘要、独立安装位置与启动manifest，独立Windows包提供已验证的分发物或明确依赖计划，不能假定Linux已装全局Node或远端curl脚本即执行。

ExecutorRunBinding的authorityBinding复用公共RootOwner/HostAuthority的rootId、restoreGeneration、authorityId/epoch与claim fencing；字段是既有权威签发绑定，不另造helper授权权威。prepare与每个尚未派发step的run都核对当前连接/权威代际、root恢复代际、claim及取消状态。Host失联或租约失效即关闭新step准入；已派发的有界step按原run查询真实结果并保留claim。重新握手可核对/取消原run，但新authority不能把旧helper队列直接重新绑定后继续派发；需要恢复协议确认原操作状态及新的明确计划。测试换代前后排队step数量及实际进程创建数，证明旧epoch不能在重连时继续启动。

协议至少有`inspect/prepare/run/status/cancel/readArtifact`，使用结构化argv和已登记可执行文件，不把项目名/路径拼进`ssh ... sh -c`。首次helper安装、WSL创建、Linux系统包安装、ssh-key变更与提权分别形成DependencyPlan/明确目标操作；已有环境检查只读，不能安装到用户默认发行版或改全局PATH。凭据引用走S02，不进入图、命令行、构建日志或导出。

输入通过封存manifest传入隔离Linux工作根，保留执行位/符号链接/大小写；先核对Windows路径与Linux路径映射及root containment。ExecutorRunBinding.inputManifestRef关联原有子BuildPlan及SystemBuildSet的project/worktree/root/source和源码快照，remote根只是该run的物化位置，不成为另一套工程身份，也不按同名目录重新选择本地主树。WSL构建默认Linux文件系统内独立workspace，不在未验证语义的`/mnt/c`直接运行Yocto；允许显式选择其他位置时逐项验证case/symlink/mode与长路径，不默默复制回用户源码。两个域的容量分别预留，remote容量查询失效时阻止新增大生产者。

远端诊断复用[构建专项](2026-12-05-commands-build-simulation-performance.md)§3.3.1的BuildDiagnostic、BuildSourceMapping与sourceMappingRef，不在helper另造诊断schema或通用映射服务。原输入物化/路径映射阶段把已验证的执行路径、路径语义和原manifest entry/字节快照关系封存为Artifact，关联确切子BuildPlan、OperationId及ExecutorRunBinding；生成输入按原生成阶段另封存对应版本，依赖引用其原manifest/SourceInputMaterialization，不因同名文件存在就改指用户工作树。Linux区分大小写的路径不能在Windows投影时统一转小写；源端真实别名/符号链接及编译器路径重写只按受验证规则解析，映射不唯一或所需内容未物化时保留明确不可定位结果。

helper/构建适配器在归并日志前保留可证明的生产step/task及实际诊断路径基准，来源证据随原日志Artifact/cursor保留；相对reportedPath只相对此基准解析。Ninja/BitBake等一个父step内的多个编译器cwd可能不同，不能把父cwd、最近一条目录提示或交错日志的相邻行冒认为实际生产者。固定工具协议不能识别生产者或唯一映射时保留原始日志与unmapped/ambiguous原因，不猜当前工程文件或自动生成修复。两个cwd同时报告相同`../src/main.c:10`必须分别映到各自快照；生产者丢失的混合输出不能仅凭全工程sourceDigest恢复此区别。

诊断定位及导出保存原映射和可访问的来源快照，远端工作目录清理/重用后仍按Artifact跳转；快照已不可用则显示缺失，不重新读取远端同路径或替换为本地当前文件。当前工作树已修改时先显示历史版本，跳转当前文件须按构建专项重新核对文档与工程版本；修复另经原ChangeSet预览与执行。生成文件和依赖诊断只定位其真实来源，未建立显式生成关系不能反推为用户源码行。只读raw诊断不扩大文件/网络读取权，也不因无法定位而丢失构建失败事实。

helper握手返回host/boot/进程创建身份与能力；remoteRunId在派发前持久关联原OperationId。连接丢失只标本地disconnected，远端结果未知保持claim并按原run查询；不换主机重跑，不依PID猜进程归属。cancel优先于日志，核实整个Linux进程组/cgroup或等价经过测试的容器实例排空；测试必须包括后台孙进程、double-fork/setsid，单纯kill父PID或原进程组不能证明逃逸后代已停止。需要cgroup委派但当前用户未具备时给具体缺依赖，不自动sudo；没有可证明的进程树收尾能力则对应自动执行受阻。

同remote工作根/输出目录使用唯一remote锁，并绑定本平台authority/run身份；不同Windows客户端访问同目标必须验证同一协调域或远端唯一仲裁锁。无法证明跨机排他返回CoordinationUnavailable，不假设各本地Host的mutex等价。外部未受管工具不保证被平台锁约束，检测到占用/内容变化立即失效计划，不能声称全系统独占。

网络策略在DependencyPlan列出源码/包源、用途、摘要、缓存和允许范围。Yocto BB_NO_NETWORK、缓存镜像或Buildroot离线缓存只描述构建工具行为；执行任意recipe/post脚本时若需要保证零网络，必须具备经过验证的Linux网络隔离/代理策略，否则不能标verified-offline，返回NetworkIsolationUnavailable。未授权下载零连接，批准获取后冻结实际下载结果，再进入构建。

## 7. Yocto 与 Buildroot 原生构建

| 维度 | Yocto/OpenEmbedded | Buildroot |
|---|---|---|
| 冻结输入 | Poky/BitBake/layer实际提交与顺序、BBLAYERS、MACHINE/DISTRO、image recipe、local.conf、bbappend、SRCREV/源hash、kernel/DTS/bootloader与包配置 | Buildroot提交、defconfig与effective .config、BR2_EXTERNAL实际根/hash、toolchain、Linux/U-Boot/BusyBox配置、rootfs overlay、patch和post脚本 |
| 兼容检查 | layer series/依赖与优先级、recipe provider/override、架构/ABI、kernel module与内核版本、package ABI | toolchain/ABI与libc、BR2选项依赖、external tree名称/顺序、kernel module与内核配置、host/target包区别 |
| 构建边界 | 单独授权source fetch与recipe执行，构建固定image/SDK目标，保留task日志与实际失败依赖，不猜shell退出0就是镜像完成 | 原生make/configure目标、隔离O输出与DL cache；配置变化决策incremental/full-rebuild且说明依据，clean只删owned root |
| 产物 | bootloader、kernel、DTB/DTBO、rootfs/完整磁盘镜像、SDK、package manifest与实际许可证/SBOM输出分别关联 | images下具体镜像、kernel/DTB/bootloader、target package清单、host工具与legal-info清单分开；不把output/target当可部署rootfs镜像 |
| 缓存 | 下载与sstate缓存键绑定工具/配置/来源；有过期/损坏验证，不能从另一machine拿未核对产物 | dl/cache只复用hash匹配源码；删除包/换工具链/ABI时不靠增量output假装干净 |

BuildSet关联每组件BuildResult与实际ArtifactManifest。成功要求声明的所有必需产物存在、hash/类型/target/输入来源正确，镜像分区/启动配置可解析或明确能力不足；不以“生成了一个.bin”关闭整套系统。

SBOM与license结果包含生成器/版本/输入、组件来源/许可证表达式/文件及缺失项，保留upstream输出并映射到系统图；不能从组件名猜许可证。许可证未知不自动删除组件或宣布合规，分发门禁要求所有必需项有处理结论；构建研究和可分发包状态分开。以实际本轮构建生成的清单为依据，不用示例SBOM替代。

## 8. 部署、启动身份与中断恢复

```typescript
interface DeploymentRequest {
  provenance:
    | { kind: "source-built-system"; graphRef: ImmutableReference; buildSetRef: ImmutableReference }
    | { kind: "application-artifact"; sourceEvidenceRef: ImmutableReference;
        compatibilityEvidenceRef: ImmutableReference; artifactManifestRef: ImmutableReference };
  artifactRefs: ImmutableReference[]; connectorRef: ImmutableReference;
  targetIdentityRef: ImmutableReference; methodId: string;
}
interface SystemDeploymentPlan extends DeploymentRequest {
  id: string; digest: string; expectedDutGeneration: number;
  leasePurpose: string; stagingRootRef?: ImmutableReference;
  steps: { id: string; dependsOn: string[]; operationKind: string;
    payloadDigest: string; targetResourceIds: string[];
    verificationRef: ImmutableReference; recoveryRef?: ImmutableReference }[];
  backupArtifactRefs: ImmutableReference[];
  recoveryCapability: "verified-rollback" | "rescue-required" | "not-recoverable";
  expectedRuntimeIdentityRef: ImmutableReference; downtimePolicyRef: ImmutableReference;
}
```

provenance为严格判别联合：source-built-system继续核对原图/BuildSet/子BuildPlan及输入来源；application-artifact仅允许已验证的应用包/文件集服务更新，冻结ArtifactStore清单、来源与目标ABI/runtime适用证据，不要求目标发行版重建成Yocto/Buildroot。该分支不授权完整镜像/分区写入，不凭相同文件名或SSH成功认定兼容；缺来源或兼容证据则部署拒绝。外部包导入、依赖安装及许可验证仍由原来源/依赖服务完成，不能用此分支绕过Egress或直接执行用户任意脚本。E19发布新精确schema，E20/命令消费者按原公共§23协商，不改旧strict schema或历史计划字节。

部署方法至少区分MCU已有flash计划、Linux包/文件集服务更新、完整镜像/分区写入。真实target连接/部署复用E10的DUT身份/代际/DeviceLease；Linux分支无需依赖E11的MCU烧录，但不能自己新建SSH设备锁。每种都预览实际目标存储/路径/分区大小、被替换数据、停服务/重启、凭据/地址变化、备份与恢复前提；目标端root/块设备不是用户自由字符串，需由已验证身份与允许范围解析，拒绝指向开发主机盘或未指定挂载。

传输按内容hash、分块水位和远端校验恢复；只有封存完整staging才进入切换，传输重试不能自动重做写分区/重启。派发前持久子OperationId与副作用意图，复用现有Journal。发布/重启后断线不能判定成功或失败后重发；重新连接核对目标身份、bootId、实际固件/内核/rootfs/服务版本及原操作回执。

SSH host key变化默认IdentityMismatch，不用自动接受新key“修复连接”；合法重装须预先声明或由明确重新绑定流程核对。IP相同、hostname相同、SSH可登录或日志出现旧PASS均不足以证明目标/本次镜像。跨重启DUT generation与connector的boot身份建立明确映射，旧诊断/租约不能继续写新目标。

单板机实例正例至少逐系列选择一块实际可用板，记录上述精确支持组合与逐操作证据；缺某系列设备则该实例未执行，不能用另一系列或fixture关闭。正例从Windows工作台核对SSH身份、传输并校验文件、执行有界任务、读取本次日志、取消并证明原进程树排空，再用application-artifact计划部署兼容应用；不运行Yocto/Buildroot也能完成这条目标连接链。反例覆盖同IP换板/host key变化、ARM64 SoC配ARM32用户态、错误ABI或helper缺失、kernel/DTB变化使外设证据过期、无systemd/root权限、断线丢回执与取消未知；拒绝错架构执行和旧租约写入，未知保留原操作查询，不重发部署。外设与整机镜像/启动验证另留实际证据，不能由本例顺带计通过。

恢复按该方法实证能力执行：包/文件集有原摘要与备份时条件恢复；A/B镜像仅在目标实际支持并验证时提供rollback；原地块写未知或断电可能需外部rescue。`rescue-required/not-recoverable`必须在批准前显示，不能承诺自动回滚；受控自动部署只允许其既定恢复策略可执行，缺所需救援路径时阻止该模式但可继续构建/导出。不得擦除用户数据分区或自动操作secure boot/熔丝/OTA服务。

## 9. Bring-up、系统验证与运行诊断

SystemValidationPlan冻结实际适用的graph/build/deployment/目标组合、规则/工具版本、boot与service就绪门槛、时限、允许刺激、采样窗口、证据种类和cleanup策略。application-artifact分支引用原部署计划中的来源/兼容证据、应用Artifact清单及目标OS/runtime快照，不伪填SystemGraph或BuildSet；其结论仅覆盖该应用和已执行目标能力，不能关闭源构建整机镜像验收。多目标验证使用已有lease-set，目标间协议/电源/reset域来自明确拓扑；不因“系统测试”取得所有板卡权限。

source-built-system验证先核对图、BuildSet、子BuildPlan、部署产物和每项EngineeringEvidenceSubject的工程/worktree及实际源码来源连续；application-artifact按其封存来源、实际产物和适用目标快照核对。两者都不能用另一工作树相同target/revision的产物补足缺项。已封存版本的运行结果可以留证，但判定当前工程验收仍调用原checkEngineeringEvidence；当前源码已变则旧subject为stale，不能因为当前boot刚产生就复活旧源码的通过状态。

运行状态与公共OperationReceipt分开：领域阶段为`preflight/staging/deploying/boot-wait/runtime-validation/cleanup/completed`；失败事实包含`blocked/failed/partial/needs-recovery`并附当前公共回执。超时、cancel、断连仍按原操作/claim核对，不能新增自造“已取消所以设备已停止”的状态。

启动证据按时间域与当前boot身份串联：boot ROM/bootloader（可见时）、kernel/RTOS初始化、设备probe/driver、文件系统/网络、中间件与应用服务。保存原始串口/RTT/SSH命令输出、来源/时间及缺口，解析器输出只是附加诊断。Linux可用内核ring buffer、init/service日志、挂载/网络/进程状态等声明能力；不同init实现按实际选择适配，不假设所有目标有systemd/journalctl或root权限。

不自动读取可能有副作用的寄存器，不把日志建议的命令直接执行。Bootloop、panic/HardFault、driver probe失败、DTS资源冲突、rootfs挂载失败、服务依赖失败、协议版本/心跳错配分别产生有证据的候选原因和下一步；修复仍生成ChangeSet/配置预览，实际复位/输出/SSH写入走现有权限与lease。

多组件用例至少包含：MCU driver→RTOS任务→中间件→应用；Linux bootloader/kernel/DTS→rootfs→服务；Linux主控↔MCU外设的版本握手/启动顺序与故障隔离。UI显示已验证组合，不因单组件通过把整机标passed。以当前部署/boot/run的nonce或等价身份关联日志，旧日志不进入本轮有效断言。

fixture/source-runtime、host、simulation、real-device证据分栏。Host编译/协议测试不冒充MCU运行，仿真不能证明真实电气/时序；物理测量需E13及具体接线。缺外部设备保留正式实板子项受阻，继续其余实现与可复现软件流程。

## 10. 错误矩阵、正反例与错误实现对照

| 输入/触发 | 错误或结果 | 必须保持的事实 |
|---|---|---|
| 图来源/配置摘要或批准后源码变化 | SourceChanged / PreviewStale | 不执行旧生成/构建/部署；保留Diff与草稿 |
| 同project/target、相同revision但不同worktree混入图/子计划 | InvalidInput / PreviewStale | 完整绑定不一致即拒绝；不回退主树，未选择工作树零正文读写 |
| workspace-path缺工作树或导出前目的根重绑 | InvalidInput / PreviewStale | 不从当前页面补目的地，不写旧根/新根的同名路径 |
| 不兼容RTOS port/ABI/layer/模块版本 | ComponentIncompatible | 指定冲突节点/约束/来源，不自动升级或换编译器 |
| pin/DMA/IRQ/linker冲突或依据缺失 | ResourceConstraintViolation / ConstraintUnknown | 实际值与规则可查看；关键unknown阻止依赖动作，不填默认安全值 |
| 用户改过生成文件/生成一半失败 | GeneratedContentConflict / 原ChangeSet partial/unknown | 不覆盖用户修改，按逐文件回执恢复且未解屏障不构建 |
| 自动取Env/package/recipe联网但没有计划 | DependencyUnavailable / PermissionDenied | 零未授权下载，缺缓存不能用同名新版替代 |
| 要求离线但无执行层网络隔离证明 | NetworkIsolationUnavailable | 不把BB_NO_NETWORK当任意脚本沙箱 |
| WSL1/宿主不符/文件语义不符合 | ExecutorUnsupported / FilesystemSemanticsUnsupported | 给出具体系统版本/路径条件，不自动安装或迁移用户环境 |
| SSH key/host/boot/远端root改变 | ExecutorIdentityMismatch / TargetIdentityMismatch | 不重定向原run，不自动接受新key |
| 多机占同remote输出/同target但不能协调 | CoordinationUnavailable / ResourceBusy | 不各用本地锁并行覆盖；保留已有claim |
| 部署ACK丢失/重启后无法证明镜像 | 原回执interrupted + RuntimeIdentityUnverified | 查询原部署，不重刷；旧日志/SSH可达不变成成功 |
| 分区写中断且无可用恢复能力 | RecoveryUnavailable / needs-recovery | 明确救援要求，不声称回滚完成，保留占用及已写范围 |
| 缺SBOM来源/许可项/版本 | ProvenanceIncomplete | 可查看已构建结果，发行门禁不假通过 |

正常例：固定RT-Thread BSP选择一个driver与中间件，在staging得到rtconfig.h与源码清单，ChangeSet应用后SCons/GCC生成本轮ELF，指定板上启动日志和线程/driver自测关联同build-id。基础例：离线WSL2/Linux执行器使用已核对Yocto/Buildroot输入与缓存，得到镜像、manifest和SBOM；尚无板卡时如实只完成软件构建证据。故障例：Buildroot删除一个包后旧output仍留文件，必须完整重建或证明受支持清理，不允许把存在的旧镜像标新配置成功。

工作树反例：同工程P的main/W1与task/W2具有相同rootRevision/sourceRevision和targetIds，但prj.conf/overlay或rtconfig.h字节不同。UI与CLI明确选W2及其manifest后，inspect→generate→apply→freezeBuilds→每个子构建均保持W2来源，W1正文读取/写入计数为0；注入W1的图、配置回执或一个子计划必须拒绝。应用后验证新sourceRevision，保留应用前图与旧subject为历史；W2再次改源/重绑后，旧当前预览不可派发。导出目的地明确W2时只写其已冻结路径，预览后切UI到W1不改意图；目的根重绑则拒绝。另测显式选择W1作目的地，只改变获授权输出位置，导出内部来源仍为W2。该用例进入原AP29.01/.06/.14及AP03.06/AP12.06，不新增验收编号。

错误实现：把用户给的target/IP拼进通用SSH shell命令，断线即重发部署；把menuconfig结果直接覆盖工程，然后用日志含PASS判定系统通过。正确实现：冻结目标/配置/Artifact与结构化执行计划，持久子操作后派发，断线查询原claim；配置通过ChangeSet，运行证据核对本次boot/build身份与逐规则结果。

## 11. UI、CLI与15项验收

SystemBuildRequest本身也有互斥来源：已有buildSetRef，或configurationPlanRef/configurationAppliedReceiptRef齐备并显式选择executorRef、localEnvironmentRef或localEnvironmentBindings之一。本地环境分支仅在preview按§6.1调用resolveLocalExecutor取得真实执行器引用，再与直接executorRef分支一同调用freezeBuilds；核验已应用配置及当前图/执行器，产生冻结集合并归一为FrozenSystemBuildRequest。执行只能使用外层预览内已封存的buildSetRef，不能执行时重新解析环境或冻结。这样纯CLI也能从配置应用回执进入本地或远端多domain构建，无须UI隐藏生成ID。

`embedded.build`的inputSchema在E03单构建`{profile, configuration, intent}`分支外增加完整的互斥`SystemBuildRequest`预览输入分支，接受上段的已有buildSetRef或配置回执加执行器/环境选择，不能缩成只有buildSetRef。profile与任一系统分支字段混用均拒绝，也不能通过自由文本profile猜测系统图。`/build --input-file system-build.json --preview`解析新集合或核对已有冻结SystemBuildSet，归一后的执行载荷才是`FrozenSystemBuildRequest {buildSetRef}`，并生成包含所有子BuildPlan摘要的同一CommandPreview，随后仍只用preview-id/preview-digest执行；不能把领域buildSet直接当外层批准。共享CommandRegistry与CLI schema贡献由E18/E19协调单一owner写入，UI/Agent调用同服务。BuildSet中builds[].id必须非空且唯一，dependsOnBuildIds必须引用集合内存在的其他ID，整个构建依赖DAG有环/缺项均在预览拒绝。任一子输入或配置应用回执变化即失效外层预览，不能只核验第一domain；并发/失败/取消按真实子OperationId记录。

系统集成工作区包含组件图/版本来源、配置差异与生成归属、资源冲突、构建执行器、逐组件构建产物、部署预览与恢复、boot时间线、runtime/系统测试结果和原始证据。CLI与Agent使用同服务与CommandRegistry；唯一新增核心入口为`system.manage`及`/system --action inspect|validate|configure|deploy|diagnose|test|export`，复用统一结构化请求与冻结计划流程：`--input-file --preview`形成领域计划，`--plan/--digest --preview`形成外层CommandPreview，再以`--preview-id/--preview-digest`执行，不能绕过统一预览直接派发。配置generate/apply阶段来自计划判别字段而非客户端任意shell。构建仍走embedded.build，状态/取消沿公共命令；export action复用既有Artifact导出能力，不新增重复执行器。未实现分支显示原因，已支持必须有实际版本组合。

| action | `--input-file`的领域请求 | 行为与plan执行范围 |
|---|---|---|
| inspect | SystemInspectRequest | 明确project/worktree/root/source及sourceManifestRef→只读静态发现→SystemGraph；外层`--project/--worktree`若提供必须一致，不接`--plan/--digest` |
| validate | SystemGraphValidationRequest | 只读规则/兼容核对已有图→SystemValidationReport；缺求值数据返回unknown，不隐式跑配置 |
| configure | SystemConfigurationRequest | `--preview`返回SystemConfigurationPlan；使用plan/digest再预览外层命令，仅执行其固定generator-preview或change-preview阶段，新阶段新预览/摘要，不同一次执行连做生成与应用 |
| deploy | DeploymentRequest | `--preview`返回SystemDeploymentPlan；plan/digest形成外层预览，仅匹配预览/当前目标授权才派发 |
| diagnose | SystemDiagnosisRequest | 只读既有证据→SystemDiagnosisReport；不接plan，不隐式采集/复位/安装/付费模型 |
| test | SystemValidationRequest | `--preview`返回SystemValidationPlan；plan/digest形成外层预览后，执行仅运行已声明步骤/刺激/cleanup，能力缺失受阻 |
| export | SystemEvidenceExportRequest | `--preview`返回SystemEvidenceExportPlan；plan/digest形成外层预览后受控写入JSON/ZIP或Artifact，副作用workspace-write，不启动硬件/模型/默认网络 |

只有configure/deploy/test/export可使用计划执行参数；所有输入先经CommandRegistry参数schema与领域schema双重校验，不存在通用JSON反序列化后按字符串反射调用任意服务的入口。

| AP29 | 必须实例/断言 | 包 |
|---|---|---|
| .01 | 系统图project/worktree/root/source/manifest与target identity；同项目两树同revision不同配置不混合，同名不同BSP不可合并，build边成环拒绝 | E18/E19 |
| .02 | 独立裸机工程原生构建与当前板启动/driver证据；错误vector/linker不通过 | E18/E20 |
| .03 | 独立FreeRTOS与ESP-IDF各自实际工程；port/heap/优先级/组件错误被定位 | E18/E20 |
| .04 | RT-Thread原生SCons/Kconfig/Env/packages配置构建与启动；latest漂移/无网缺包拒绝 | E18/E20 |
| .05 | Zephyr west/module锁、Kconfig/DTS与至少一个sysbuild多domain实例；缺模块/overlay不假成功 | E18/E20 |
| .06 | generated/user/mixed文件、dirty buffer、外部修改及多文件生成中断；配置只应用所选树，新图/子BuildPlan绑定应用后源码，旧subject过期，无静默覆盖 | E18/E19 |
| .07 | pin/clock/DMA/IRQ/priority/heap/linker冲突与unknown，值有版本来源；实测与静态分开 | E18/E20 |
| .08 | driver/RTOS/middleware和Linux package/service依赖、ABI不符、许可证/SBOM缺项 | E18/E19/E20 |
| .09 | Windows经WSL2/Linux完成原生Yocto实际image；layer/host/cache/network故障及取消恢复；并行task相对诊断路径按真实生产者/映射定位，交错输出来源未知保留raw | E19 |
| .10 | Windows经WSL2/Linux完成原生Buildroot实际image；删包/工具链变化、BR2_EXTERNAL、legal-info；两cwd同relative path、Linux大小写差异、生成/依赖与未物化输入不误映到当前源码 | E19 |
| .11 | 包/镜像部署预览、hash/target不符、中断/ACK丢失、重新核对与已声明恢复；不重刷/误承诺rollback | E19/E20 |
| .12 | 当前boot/runtime诊断包含MCU与Linux失败、原始日志/缺证据，不用历史PASS | E20 |
| .13 | 实际多目标组合、依赖失败/掉线/重启/版本错配/取消及cleanup，兄弟目标不被误停 | E20 |
| .14 | 实际UI指针/键盘及CLI JSON贯通配置→构建→部署/诊断→导出，工作树/源码/目标身份可重读；远端目录删除后诊断仍可跳原快照，当前文件变化不重定位/自动修复，无映射只读raw；目的地显式绑定，切UI不改意图、根重绑拒绝旧导出 | E18/E19/E20 |
| .15 | 按 §6.2.1 的 G0–G4 逐阶段核对节点身份、授权及单节点取消、原子容量预留与失联恢复、隔离与污染处置、双节点聚合、维护与断电恢复。逐项断言见[AP29.15](../../AGENT-PLATFORM-ACCEPTANCE.md#ap29嵌入式系统集成)，证据分别归档 | E19 |

所有15项与原AP04/AP05/AP07/AP12/AP13/AP24/AP26等复用证据，但逐子场景保留状态；完成一种RTOS/一个Linux构建系统不关闭整组。固定模型请求仅在已授权来源/额度下运行，不为系统集成强制用户提供云模型。

## 12. E18–E20 依赖与分轮交付

E18依F13/E01/E02/E03；编译器分支按实际需要使用E04、E05或E06的已验证能力，不要求六类全部完成才能做本地系统图/配置。RT-Thread SCons与Zephyr west是E18系统前端；其工具链输入仍走现有EnvironmentProfile/BuildPlan。

E19依F13/E01/E02/E03，与E18可并行；离线WSL2/Linux构建不依板卡。真实SSH凭据/外发需S02，受管下载/安装及发行验证需S12相应能力；真实目标部署另需E10身份/lease，Linux构建执行器不要求E10。已有明确授权且本地完备依赖可先构建，不凭空等待真实模型账号。

E20逐分支依E18或E19的对应实现/证据，全包完成需要两者正式范围；MCU部署需E10/E11，Debug需E12，仿真需E08/E09，物理测量需E13，复用板上规则需E14，硬件图辅助需E17，均按实际用到能力启用。LinuxSSH部署通过E19 connector，无需先完成无关STM32烧录。S17记忆可补上下文，未完成不阻止确定性的本地系统流程。

E18 按 A 图与资源、B 裸机/FreeRTOS/IDF、C RT-Thread、D Zephyr 推进。E19-A 发布各分支所需的身份、传输与原操作查询/取消接口后，B Yocto、C Buildroot 和 D 现装 Linux 应用连接与部署可并行。D 须具备 §1 和本节规定的 S02、E10 等对应能力。部署自建镜像另等该镜像所属 B 或 C 的构建产物及来源证据。E19 整包仍需两类真实镜像和目标部署证据。E20 按 A 验证与诊断、B 各单系统 bring-up、C 跨目标与真实 UI 推进。各分支在 HANDOFF 按原包和 AP 子项记录。

<a id="13-三台-vps-的-e19-开发环境准备"></a>
## 13. 四台 VPS 的 E19 开发环境准备

本节定义经操作员明确授权的一次性开发环境基线，服务于后续 E19 Linux connector 开发和小型 Linux 构建验证。它不注册产品执行器、不创建 CI runner 服务、不替代 E19 helper 的固定分发物，也不关闭 S02/S12 或 E19/E20 的产品依赖。安装系统包时必须按每台目标分别执行并记录回执；不得升级整机、改系统仓库、SSH/防火墙/用户/服务配置或全局 PATH。

2026-12-12 已完成三台既有节点的只读盘点；新增 `tencent-hermes` 先依据操作员提供的腾讯云控制台通知登记，随后已完成只读登录核验（公钥登录），下表为当时的盘点快照，后续验证见表下回执。记录只使用项目别名，不保存网络地址、登录用户名或凭据。`jd` 是操作员对 `jdcloud` 机器的简称；本机 SSH 配置中没有 `Host jd` 条目，裸 `jd` 不解析，执行命令必须使用配置别名 `jdcloud`。`tencent-hermes` 是本项目标签，本机 SSH 配置别名为 `hermes`。

| 操作员/项目别名 | 系统与架构来源/核验状态 | vCPU / 内存 / 磁盘与网络额度 | 当前工具状态与建议用途 |
|---|---|---|---|
| `lima` | Alibaba Cloud Linux 3.2104 U12.3，x86_64 | 2 / 1.8 GiB / 40 GiB | Git、Python 3.11、GCC 10、CMake 3.26；作为 OpenAnolis/RHEL 系兼容性节点 |
| `us` | Ubuntu 24.04.4，x86_64 | 2 / 1.9 GiB / 40 GiB | Git、Node 22.23.5、Python 3.12、GCC 13；作为 Ubuntu 环境复测节点 |
| `jdcloud`（操作员简称 `jd`） | Ubuntu 24.04.2，x86_64 | 2 / 3.8 GiB / 59 GiB | Git、Node 22.22.1、Python 3.12、GCC 13、CMake 3.28；作为首个 Linux connector 开发试点候选 |
| `tencent-hermes`（本机 SSH 别名 `hermes`） | Ubuntu 24.04.4 LTS（已核验），x86_64；镜像标签 `Hermes Agent v0.23.0` | 2 / 1.9 GiB / 50 GiB（可用约 35 GiB）；5 Mbps / 400 GB 每月 | Git、Python 3.12、GCC 13、Make 4.3、Node 22.23、rsync、jq、zstd 已在；初次盘点时缺 CMake、Ninja、pkg-config，后续已补装 Node 24.14.0，bitbake 缺失；仅作为 Ubuntu 兼容性和轻量 smoke 候选，基线安装须另行审阅 DependencyPlan |

[基线安装回执](../../e19/E19-A1-BASELINE-RECEIPT.json)记录四个别名使用固定 Node 24.14.0 与未签名 helper 完成 inspect。[SSH 探针回执](../../e19/E19-A2-SSH-EVIDENCE.json)另记录四个别名经 prepare、run、status 获得成功终态。原[只读登记快照](../../e19/E19-A1-NODE-REGISTRY.json)保留采集时状态。`us` 和 `tencent-hermes` 在基线回执中的 `hostId` 相同，须结合独立核实的主机身份和带外 host key 消除歧义后再纳管。两份回执均不授予产品派发权，签名发布、受控取消与恢复另验。四台 x86_64 候选不能代替 ARM 目标板。

Yocto 容量按固定版本、目标和构建配置估算，不能把安装基础工具等同于全源码镜像构建。[5.0.11 系统要求](https://docs.yoctoproject.org/5.0.11/ref-manual/system-requirements.html)对 `core-image-sato` / `qemux86-64` 示例列出至少 90 Gbytes 可用盘；probe 将其明确按十进制 90 GB（90,000,000,000 字节）解释为默认构建容量预筛选，不能写成 90 GiB 或所有 Yocto 工程的统一硬门槛。该版官方内存示例为旧四核系统至少 8 Gbytes；probe 保留 8 GiB 的项目保守内存预筛选值，不将其声称为官方原文单位。容量通过也不代表宿主、依赖、Linux 文件系统、执行器或实际构建通过。[该版节省磁盘指南](https://docs.yoctoproject.org/5.0.11/dev-manual/disk-space.html)说明，在 Ubuntu 22.04 x86-64 上对同一示例使用 `INHERIT += "rm_work"` 可在 recipe 构建完成后清理其工作目录，最终占用约 22 Gbytes，但起始仍需 40 Gbytes 可用盘以容纳临时文件；这些数字不能泛化至任意镜像或 BSP。实际 DependencyPlan 须分别冻结源码/下载、工作目录峰值、缓存、镜像/SDK 和预留预算；采用清理策略或更小镜像时单独验证容量，不自动替换目标配置或清理既有缓存。

共同的开发基线为：

| 类别 | 目标版本/包 | 安装和验证要求 |
|---|---|---|
| Node.js/npm | Node.js `24.14.0`、npm `11.9.0`，与仓库 `package.json` 的 engines/packageManager 版本一致 | 使用官方 `node-v24.14.0-linux-x64.tar.xz`；Linux x64 开发环境 pin 的 SHA-256 为 `41cd79bb7877c81605a9e68ec4c91547774f46a40c67a17e34d7179ef11729df`，对应 Node 官方 `https://nodejs.org/dist/v24.14.0/SHASUMS256.txt`。此 Linux 归档摘要由本节独立固定；`runtime/dependencies.json` 目前只固定 Windows x64 Node 归档及摘要，不声称其中已有 Linux pin。安装前检查账号独立版本目录 `~/.local/opt/chipdeck/node-v24.14.0`：若不存在才可解包安装；若已存在，只读核验目录权限及其中 `node --version`、`npm --version`，两个版本均与 pin 一致则视为已满足，否则停止该主机，不覆盖、修复或删除未知内容；无法完成核验也停止该主机。用该目录下的 `node --version` 和在单次命令环境中将其 `bin` 目录前置后的 `npm --version` 验证新安装；不覆盖 Node 22，不持久修改 PATH/profile。 |
| 原生构建基础 | CMake、Ninja、pkg-config、GCC/G++、Make | 只补缺失项；使用发行版现有 apt/dnf 仓库，不增加第三方仓库。 |
| 执行与证据工具 | Git、Python 3、curl、ca-certificates、tar、xz、rsync、jq、zstd | 只补缺失项；保留发行版现有包管理器和证书配置。 |

本轮目标包名按发行版映射：Ubuntu 使用 `cmake ninja-build pkg-config rsync jq zstd curl ca-certificates`；Alibaba Cloud Linux 使用 `cmake ninja-build pkgconf rsync jq zstd curl ca-certificates`。Git、Python、GCC/G++、Make、tar、xz 已核实存在，不因统一列表重复重装；若任何一项在安装前复核中缺失，则该主机阻塞，本轮不扩展软件 allowlist。安装前逐台确认 SSH host identity、发行版、架构、包管理器、目标包现状、Node 目标目录现状、可用磁盘和提权方式（root 登录，或通过 `sudo -n`）。只检查 `curl` 与证书包后再决定是否补装。先生成并审阅包管理器事务预览；Ubuntu 使用现有 apt 源，关闭 Recommends，Alibaba Cloud Linux 使用现有 dnf 源并关闭 weak dependencies。只允许安装缺失的表列直接包，以及事务预览明确列出的必需依赖闭包；将直接包和依赖逐项区分、审阅并记录。若事务计划升级或移除已安装包、启用可选依赖、请求任何清单外直接包，或出现未在事务预览中审阅确认的依赖，则停止该主机，不执行事务。紧邻实际安装前，须使用相同仓库、选项与目标包再次生成事务预览，并逐项比较包名、版本和安装/升级/移除动作；与已审阅预览不完全一致时停止并重新审阅，不执行旧计划。若无关的已配置仓库或插件故障阻断事务预览，不改写其持久配置；可在确认缺失目标包仍来自发行版仓库后，仅对此次命令临时指定 `--disablerepo`/`--disableplugin` 并记入回执，否则阻塞该主机。仅在存在缺失包时刷新 Ubuntu apt 索引并执行预览过的指定包安装；不运行系统升级、不新增或持久禁用仓库。安装后必须逐台运行 `pkg-config --version`，确认原生命令可用；Alibaba Cloud Linux 若 `pkgconf` 未提供该命令，先查询发行版仓库 provider，若需补装当前直接包清单和已审阅必需依赖闭包之外的包，则停止并更新 allowlist/spec 后再执行。记录每台实际安装包及版本、依赖事务、临时排除项、退出码和安装后版本核验结果。Node 目标目录按上方规则处理；仅在其不存在且安装前磁盘空间预检通过时，才将 Node 归档下载到用户私有临时目录，先用 SHA-256 核对，再解包；完成后删除临时归档。npm 版本必须等于仓库锁定值。任何身份、摘要、权限、磁盘、包源或版本校验不符均停止该主机余下安装，不回退为系统全局版本。

此次基线不安装 Yocto、Buildroot、Zephyr/west、QEMU、Renode、ARM 交叉编译器、Docker/Podman 或 E19 Linux helper。具体目标工具链、网络源、许可证、缓存与容量应随 E19-B/E19-C 项目的 DependencyPlan 冻结；helper 要等产品分发物、固定摘要和启动 manifest 可用后，按 E19 §6.2 单独安装。开发基线安装成功只证明这些指定依赖可用，不证明受管远程执行、取消/恢复、隔离或完整目标构建已经实现。
