# Embit：GitHub 下载、安装与升级交付规格

日期：2026-12-05。状态：**待实现的发行契约**。归属S16，复用S12下载/更新信任、S13备份/恢复、S15接管及F12品牌打包；不新增任务包，不创建另一套更新权限或数据所有者。验收AP13.08–.10，联动AP13.03/.05/.06/.07、AP20.01/.02/.04。

用户手册：[INSTALL](../../INSTALL.md)。关联：[公共契约](2026-12-05-agent-platform-contracts.md)§7/§12/§14，[数据生命周期](2026-12-05-agent-platform-data-lifecycle.md)§2/§4，[工程首启](2026-12-05-agent-platform-project-lifecycle.md)§1/§3.1，[模型配置](2026-12-05-model-configuration.md)，[S16](../plans/2026-12-05-flash-services-release.md)。当前状态只在HANDOFF维护；本文的“必须”是交付要求，不是已完成结果。

## 1. 本轮查到的现状

2026-12-05只读请求公开API `https://api.github.com/repos/zhuguang-ZFG/agent-launcher/releases`成功返回`[]`，响应留在`artifacts/chipdeck-distribution-review-20261205/releases.json`。即本次查询未发现公开Release；不能证明未来没有Release，也不判断维护者私有draft。未下载、验证或发布任何GitHub安装包。

`.github/workflows/ci.yml`的gate在main push通过检查后生成`agent-launcher-<sha8>.zip`，使用upload-artifact保存30天；注释虽称Release，实际没有create-release/upload-release-asset。Actions artifact与GitHub Releases资产是两条渠道，前者需要可用run/未过期附件且下载通常需要GitHub登录，不是永久下载链接。当前未核实某个具体run附件仍可下载，不提供猜测的asset URL。

旧`scripts/build.ps1`能生成WPF App/Worker配套目录及`distribution.json`，`Launch.ps1 -CheckOnly`核对文件hash和.NET 8 Desktop Runtime x64。旧包仍依赖用户安装桌面运行时、所选Agent CLI；外部Terminal/worktree场景另需Windows Terminal/Git。它不是Pi派生Embit，也不是本规格的安装器。

## 2. 正式下载渠道与文件名

唯一首发仓库为[zhuguang-ZFG/agent-launcher](https://github.com/zhuguang-ZFG/agent-launcher)，用户进入[Releases](https://github.com/zhuguang-ZFG/agent-launcher/releases)选版本。目标产物如下，`${version}`是发布时替换的SemVer，当前不代表这些文件已存在：

| 产物 | 用途 |
|---|---|
| `Embit-${version}-windows-x64-setup.exe` | 完整离线GUI安装器；同一安装流程内置受限管理员helper并自动继续当前用户安装 |
| `Embit-${version}-windows-x64-bootstrap.exe` | 独立命令行安装器，内置机器预置组件；在线取得固定官方版本或安装已下载离线包，无需先安装Embit |
| `Embit-${version}-windows-x64-portable.zip` | 完整目录便携包，内含同版bootstrap与机器payload；首次运行缺服务时由受控helper预览授权并继续启动 |
| `embit-release-${version}.json` | 发行源身份、资产hash/大小、兼容性、签名与验证索引 |
| `SHA256SUMS.txt` | 对GUI安装器、命令行安装器、ZIP、发行清单、SBOM、用户说明的最终下载字节列SHA-256；不包含自身 |
| `embit-release-${version}.sig` | 受信发布清单的分离签名；若未建立签名能力则不伪造，自动更新保持禁用 |
| `chipdeck-sbom-${version}.json` | 固定schema与生成器版本的SPDX/CycloneDX实际组件清单 |
| `INSTALL-${version}.md`、`RELEASE-NOTES-${version}.md` | 与该包一致的完整安装步骤、支持矩阵、变更与限制 |
| `chipdeck-evidence-${version}.json` | 可公开的构建/门禁/干净机安装证据索引，不含工程秘密/凭据/用户路径 |

GitHub自动生成的Source code ZIP/tar.gz仅为源码，不是安装包；README和Release正文必须说明。校验清单及应用包携带LICENSE、NOTICE、第三方许可；私有工具链/付费SDK、无再分发许可芯片手册和驱动不混入发行包。

版本标签用`embit-v<SemVer>`区分旧Launcher预览；阶段预发布用`-alpha.N/-beta.N/-rc.N`并设GitHub prerelease。最终发行候选也可使用预定最终SemVer，但公开时仍设prerelease=true；只有同一资产完成发布后下载验证及full-product后才移除该标记并进入stable。已带版本后缀的包不能只改标签伪装最终SemVer。stable只由稳定标签与完整晋级证据指向，不能把latest指针当作版本校验。阶段包的标题/首段明确“哪些已实现、哪些未支持”；foundation门禁只支持底座阶段预览，不能使S16/full-product通过。全产品验收未闭合不能发布“全功能已完成”的表述。full-product 要求 2026-12-06 冻结范围内的 `core-required` 能力全部通过，并在同一候选包完成 `user-removed` 的排除检查。AP10/AP11 核对 New API、CCS、模型反代及其支付、商业订阅、媒体运营和通用管理已退出，候选包无对应入口、后台任务和恢复激活。冻结范围见[总 spec §1.1](2026-12-05-embedded-agent-workbench-design.md)。相同版本与资产名一经公开不允许换字节；修复必须新版本，撤回版本留说明和替代版本。

### 2.1 开源来源、署名与再分发声明

S12维护原来源清单，S16核对最终运行/安装闭包；第三方归属记录与SBOM关联，不由SBOM代替许可证正文或NOTICE。逐组件固定原作者/项目、仓库或官方来源URL、精确版本/commit与内容摘要、实际许可证及其文件来源、使用方式（仅设计参考/源码复制或修改/链接或运行依赖/随包资源）、本地路径和修改说明。引用文章、UI设计、提示词、图标、字体、模型/OCR权重、目录数据与源码分别核权，源码许可证不自动覆盖同仓库的其他资产。仅设计参考写明参考机制与原创边界，不把它列为已复用实现或宣称获得额外授权。

源码复用保留适用的版权、许可证和上游NOTICE，修改标记按实际许可证履行；最终setup/bootstrap/portable与维护闭包携带自身LICENSE/NOTICE和逐组件第三方许可证，GUI关于/许可页、CLI帮助或licenses入口、离线说明可达同一同版清单。具有源码提供、修改公开、重新链接材料或对应源码获取要求的组件，须核对具体版本/组合/分发方式，并随该发行提供所需材料或合规获取方式；无法满足的组件不进入分发候选，不因写一句致谢就放行。许可证未知/缺文件或权属无法核对时保持blocked，不猜MIT/Apache或用仓库星标、免费下载、公开可读代替许可。

树莓派/香橙派的系统镜像、内核/BSP、bootloader、固件二进制、驱动和厂商工具各有独立来源与条款。连接用户现有系统不表示本产品分发该镜像；只有明确列入包闭包的内容才按实际再分发核验，目标端预存组件在支持矩阵注明来源与前提。品牌/型号名称仅用于兼容性识别，不宣称厂商认证、背书或借用其标志作为产品标志。

S16在AP20.01/.02既有来源与包闭包子场景核对最终包文件清单与来源/许可证/版权/NOTICE/SBOM逐项对应、缺声明/错版本/资源另许可的拒绝，以及离线GUI/CLI许可入口实际可达。固定来源和静态清单不证明全部许可证义务已履行；报告记录实际审查范围、材料与未决项，不伪造法律结论。实现沿既有S12/S16与F12帮助/关于页，不另建安装或授权服务。

## 3. 包闭包、安装路径与首启

新Windows x64包包含Tauri 2 + React应用与随产品闭包固定版本的WebView2 Fixed Version runtime、共用CLI、后台工作区服务、固定Pi派生构建与补丁清单、匹配Node运行时、.NET 10 LTS win-x64自包含Host、已许可默认资源、原创提示词与品牌资源。不要求系统预装WebView2、全局Node/Pi/.NET SDK或旧WPF Desktop Runtime。Tauri sidecar/Pi Node是固定Node依赖清单的一部分；不得fallback到用户PATH里的任意node。

WebView2运行闭包选择Tauri Windows bundler的`fixedVersion`模式：从Microsoft官方固定版本runtime来源取得与产品target匹配的归档，先固定精确版本、架构、来源、SHA-256、许可文本和文件清单，再将runtime放入产品拥有的受保护/只读payload子目录，由Tauri打包配置固定其相对路径。系统已安装的Evergreen WebView2不作为满足条件的替代，也不允许系统/网络自动下载补齐；应用只从当前已验签产品目录加载runtime。每个setup/bootstrap/portable都包含该目录及逐文件manifest，单文件setup脱网安装不访问Microsoft网络。runtime缺项、摘要/目录错误、体系结构不符或文件被替换时在创建用户数据根/服务/快捷方式前拒绝。

Windows版本基线按实际Tauri、.NET Host和固定WebView2组合在干净环境验证，不从Electron最低版本推导。WebView2安全更新以新的产品依赖锁/闭包、app/runtime兼容摘要和完整安装/回滚事务发布；升级过程中旧版本应用与其WebView运行闭包保留到新组合首启健康确认。固定runtime增大包体，按实际压缩/安装峰值报告；不为缩包偷偷回退到联网系统runtime。无法启动、策略拦截或迁移后回滚时保留原数据/旧包及OperationId，runtime更新失败不新建第二份RootOwner/Host authority。

固定Pi源码仍不足以确定运行内容：该版本普通build会实时读取模型目录，providers/data也未随源码提交。发行闭包沿F03的`runtime/pi-model-data.lock.json`、受许可原始快照、生成器适配及生成输出摘要；`prepare-pi-model-data`只读锁定快照，再执行`check:model-data`和`build:offline`。禁止发行构建隐式fetch最新目录，缺快照/hash不符/许可未核时停止。包内只带已许可必要生成资源；原始目录响应是否可再分发单独核对，不因上游源码MIT就默认第三方响应同许可。

图形setup、bootstrap和portable首启必须提供同一受控安装流程。安装包内置产品运行所需Tauri/WebView2固定runtime、Node/Pi、自包含Windows Host、机器协调payload及验证材料，不要求用户先安装运行时/SDK/业务CLI或另行下载依赖。首次运行缺机器协调服务时，安装器说明受影响范围并由Windows UAC请求授权，随后仅以管理员权限启动签名的最小预置辅助进程；应用、模型、工具和用户数据仍在原标准用户上下文安装或启动。授权完成后安装器自动返回原流程并继续，不要求用户另开终端、切换账户或再次安装。UAC拒绝或组织策略阻止授权时，安装器不留下半安装状态并返回可供组织部署的错误与OperationId。无TTY流程不得弹出UAC或等待输入，应要求调用者提供受支持的组织管理员执行上下文。应用运行依赖不得留给用户手工安装；Git、编译器、SDK、WSL、驱动和仪器仅影响各自的可选任务能力，不阻止产品安装/启动。应用二进制根为`%LOCALAPPDATA%\Programs\Embit`，数据默认`%LOCALAPPDATA%\Embit`；仅最小机器协调组件放入受保护的ProgramData固定位置。用户选其他数据根必须沿既有物理根身份与RootOwner预检。二进制根与数据根分离；普通ZIP便携仍将应用留在解压目录，首次启动可调用同版bootstrap准备机器服务，不承诺把凭据和数据放到U盘随处可用。便携包仍使用已选用户数据根，换机器/用户需要核对预置授权、迁移及凭据重绑。旧`%LOCALAPPDATA%\AgentLauncher`只通过S14/S15明确迁移，不因改名自动搬走。

安装容器由S16的独立C# bootstrap与Tauri Windows打包产物共同编排，使用唯一安装事务；Tauri默认安装钩子不得另开依赖安装、卸载或更新权威。具体Tauri CLI/bundler、Rust crates及所用NSIS工具若实际采用，须按精确版本写锁文件与runtime/dependencies.json，核对来源/hash/许可。安装器显式per-user及真实卸载保数流程仍必需，不从任何打包器默认选项推定安全。Electron-builder/NSIS的旧研究保留在历史参考，不作为Tauri安装配置或证据。GitHub来源证明与产品功能验收分开。

安装目录含受管稳定入口及版本payload，旧payload在更新成功前保留。任何自定义安装钩子只执行受控本地安装逻辑，不自动登录、安装工具链/驱动、启动模型或运行项目脚本。开始菜单入口默认创建，桌面快捷方式可选；CLI入口随包提供，是否加入当前用户PATH为显式选项，安装/卸载仅修改自己的路径项，不覆盖整个PATH或系统PATH。包内CLI可直接运行，不依赖选PATH才能诊断。

首发支持Windows x64，具体最低Windows版本/构建号由固定Tauri/WebView2/Node与Host组合实际干净机验证写入manifest；没有证据不得宣称Windows 10、ARM64模拟、macOS或Linux桌面已支持。Release必须给已测Windows版本、架构、所需磁盘与内存条件，不能只写“Windows通用”。磁盘预检计算下载/解包/新旧payload/备份峰值，不填未经测量的2GB等常量。

首启顺序继续是包完整性→只读核对机器预置与实际协调服务身份→数据根/schema→用户Host→唯一RootOwner→可交互首屏。setup、bootstrap或portable首次入口若确认机器组件`expectedAbsent`，在同一启动流程中展示变更计划、取得一次可见UAC授权、完成受限预置后自动回到原标准用户流程继续安装/启动；不得先进入“受阻诊断”后要求用户另找安装器或手工准备依赖。已安装应用被直接启动且发现组件缺失时，打开同版内置bootstrap的上述流程，结束后继续本次启动。机器前提已满足且没有模型/网络/编译器时可查看UI、帮助、工程和配置，不自动下载或发模型请求。只有固定机器位置存在但服务身份/协议/ACL不可核验，或UAC/组织策略拒绝必要授权时，才进入明确受阻/受控修复诊断；此时不创建产品数据根、不执行任务，保留操作ID及同流程恢复入口。其他失败进入repairRequired并保留旧根。独立包不能读取开发仓库的node_modules、源码路径、用户Pi或测试环境变量来补依赖。

**一次性机器预置与每用户安装分权执行、同一流程完成。** setup、bootstrap和portable内同版bootstrap都内置F06同源`authority plan|apply|status|resume|repair`入口、最小自包含机器payload及其认证材料，不要求已安装Embit，也不需联网下载机器前提。固定服务名为`Embit.Coordinator.v1`，使用受限虚拟服务账户，仅承载原HostAuthority；应用/模型/工具不得运行在管理员或服务账户下。内部管理员入口仍要求管理员计划和精确授权：`authority plan --action provision`或`authority plan --action service-upgrade`只读输出精确机器范围，随后`authority apply --plan <file> --plan-digest <sha256> --operation-id <id> --accept-plan`；已持久化的service-upgrade任一阶段可按原参数运行`authority resume --operation-id <id> --plan-digest <sha256> --accept-plan`。`authority repair`也要求同一组plan/digest/operation-id/accept参数，且计划必须为action=repair。普通业务命令不隐式触发UAC；由用户主动启动的setup/bootstrap/portable可显示计划并请求Windows UAC，再在同一安装会话中调用受限管理员辅助进程。机器组件完成后安装器自动返回原非管理员用户流程，不能把应用安装到管理员账户。

预置/修复/首次发现/重启的权威协议归数据生命周期§4.1：SYSTEM/Administrators所有的固定目录、受保护payload/清单/SCM配置、从SCM和实际进程token/映像取得ProcessEvidence、原机器记录中的初始化和中断恢复。管理员授权不能使已有不明或用户可写目录自动可信。`authority status`只读，`authority repair`仅在内部受限管理员入口接受独立action=repair计划，并使用`--plan <file> --plan-digest <sha256> --operation-id <id> --accept-plan`；它只续可证明的原阶段，不清除held/unknown claim或另造安装账本。setup/bootstrap可编排同一计划与帮助流程，但不能绕过校验。所有预置命令有同版中文帮助、稳定错误/JSON输出，不进入业务CommandRegistry、Agent工具或自动任务授权。F06先交本地管理员审阅摘要的隔离验证，F13封装最小入口，S12/S16增加正式发行信任及整机演练；前者不反向依赖后者已交付。

干净机器上用户启动图形setup/bootstrap时，安装器在取得Windows管理员授权后须一次性完成受控预置和当前用户安装；验收同时证明应用/数据目录、快捷方式和机器服务只有按冻结计划创建。用户拒绝授权或组织策略禁用提权时，安装器返回`MachineProvisioningRequired`并保持无半安装状态，可由组织管理员部署同一受信机器组件后重试。无TTY调用不得弹窗，apply返回11且目标程序/数据目录、快捷方式、PATH、SCM和机器存储零变更，除非调用者显式处于受支持的组织管理员部署上下文。只有目录存在、只读诊断可达或辅助进程退出0不能代替实际服务身份与authority握手。便携ZIP首次使用仍需要完成机器服务准备，可由用户从包内受信入口发起同样的受限授权流程。

### 3.1 GUI安装器的交互质量与同版帮助

GUI安装器、独立命令行安装器和应用内更新是三个一等入口，共用同一安装/更新执行服务、PackageManifest/发行信任、物理安装/数据根身份及操作回执。GUI的NSIS壳负责呈现与引导，不自行复制目录、改激活指针或维护另一份迁移数据库。界面沿Embit品牌与UI spec组件/焦点/可访问性约束，流程至少包含来源与版本→安装范围/路径→检查与具体计划→进度→结果；升级/修复/卸载复用相同状态，不退化为无说明系统弹窗。

首屏同时显示实际候选/稳定状态、当前/目标版本、已核验来源与真实签名状态、已测Windows范围；不得以图标暗示未经验证的发布者。路径页区分程序与数据、显示物理解析后的目标、所需峰值空间和可用空间，能处理中文/空格/长路径与权限错误。用户PATH、桌面快捷方式、完成后启动均独立可选，变更前显示范围；恢复上一步不丢选择，失败后保留仍有效的输入。安装/数据根重叠、其他产品/不明目录、占用冲突须给具体原因与可执行下一步，禁止只显示“安装失败”。

进度显示真实阶段、已完成/总字节及校验/排空/备份/激活状态；未知时用不确定进度，不填伪百分比或ETA。取消按钮标明当前能停止的边界：下载可取消，切换提交期间请求被记录并等原操作结算，副作用未知保留恢复提示；窗口关闭不能强制终止后台迁移。错误页提供错误码/操作ID、脱敏详情复制、重试适用条件、继续原操作/恢复的明确入口。成功页分别显示安装已提交、待重启、仍待模型/工具配置，不能在启动器仍缺文件时亮成功；不自动重启系统或启动模型请求。

安装器须验证100%/125%/150%/200%缩放、Windows高对比度、键盘Tab/Shift+Tab/Enter/Esc、屏幕阅读器名称与状态播报、中文输入和窄屏文字换行。无焦点陷阱、裁切按钮、遮挡、后台静默弹窗或重复点击双派发。GUI关闭/重开与CLI查询看到同一操作及占用状态；实际指针/键盘记录和真实截图随AP13.09/.10保存，静态安装页面图不作为验收。

Release固定提供`INSTALL-${version}.md`，安装包内放同版`docs/INSTALL.md`和从同源生成的离线帮助；GUI“安装帮助”、失败页与CLI `--help`指向对应版本章节，在线链接固定tag，离线没有网络也能读。按实际参数生成CLI帮助、补全及文档检查样本，未知参数报明确错误和相关帮助，不静默忽略。版本号/命令/按钮/输出改变时同一次发行更新手册和真实演练，不能链接主分支最新说明替代旧包说明。

### 3.2 命令行安装器：独立交付与操作契约

首发为Windows x64的自包含.NET 10 LTS控制台程序`Embit-${version}-windows-x64-bootstrap.exe`，内置匹配的最小Host安装/机器预置入口、可信来源/公钥与帮助；不要求Node、PowerShell 7、.NET SDK、已安装chipdeck业务CLI或先打开GUI。产品业务CLI仍由TypeScript实现，bootstrap沿C#/.NET Host边界，不增加Rust/Go或通用脚本执行器。其安装执行组件与GUI/应用内更新从同一源码和版本构建；机器预置成功后已有安装绑定原HostAuthority/RootOwner，新装只在该公共authority下建立新根身份，不另建机器authority。不得在临时目录创建第二套全局安装权威、批准/OperationJournal或绕过活动设备claim。自包含引导运行时缺失或被策略阻止时报告缺项，不能借用户PATH下载执行别的runtime。

在线来源只接受`--source official`与显式`--target-version <SemVer>`，解析固定仓库/tag/资产与受信签名清单；不默认latest、不接受任意URL/镜像脚本或降级HTTPS。官方GitHub资产的必要重定向按固定来源策略核对，网络/代理使用显式且脱敏的受控配置，不将代理凭据放argv；连接/总时限、字节上限、断点下载与缓存hash由S12同一服务管理。没有可信发布清单时bootstrap不执行在线或离线安装；Authenticode未签名但发布清单可信的人工预览仍按§4明确告知，不能伪称代码已签名，不提供跳过校验参数。分发页让用户先保存bootstrap、查看签名/hash再运行，官方不提供`irm | iex`或下载后直接管道执行的安装指令。

离线入口用`--source offline --package <portable.zip> --manifest <release.json> --manifest-signature <release.sig>`，核对固定版本、目标架构、原始资产hash、内部认证信封及PackageManifest；离线模式禁止后台联网补依赖或遥测。完整离线setup独立包含同一受信应用payload、最小机器预置payload、§4内部认证信封与签名；机器前提已满足时由标准用户直接安装，尚未预置时安装器在同一流程中请求受限UAC授权、部署机器组件并继续当前用户安装。文件齐全不代替Windows管理员授权；UAC被拒绝或组织策略限制时明确受阻且不留下半安装。setup不内嵌含自身最终hash的外层release manifest。独立bootstrap安装ZIP仍要求上述同版外层JSON/SIG；不能把setup单文件流程的条件套到ZIP入口。在线与离线最终安装结果采用同一payload与服务，manifest不能被文件扩展名或同目录名代替。

**首次安装的预览保存与操作定位。** 按[数据生命周期§4](2026-12-05-agent-platform-data-lifecycle.md#4-后台服务的发现选主与接管)的机器公共HostAuthority/原子claim和[公共契约§10.1](2026-12-05-agent-platform-contracts.md#101-副作用前的唯一持久化边界)的rootId/restoreGeneration/OperationId定位执行，安装器不能要求目标数据根或已安装Host先存在才能plan。首发固定用户元数据位置为`%LOCALAPPDATA%\Embit.Control\install-v1\`，由Windows KnownFolder解析当前SID的LocalAppData并核对物理路径/ACL，不接受`--metadata-dir`、环境变量注入、当前目录或TEMP fallback。该位置独立于默认和自选dataRoot，属于现有HostAuthority安装入口的SID隔离预览/定位投影，**不是另一份公共authority、资源claim或OperationJournal**；机器公共协调存储仍由HostAuthorityDescriptor.coordinationStoreIdentity指向F03/Host冻结的同一位置。元数据目录被重定向/替换、ACL不符或未来schema时返回具体错误并保留原记录，不清空重建。

`plan`只在此受控位置原子保存有期限的预览正文/摘要及查找引用。每条预览至少绑定previewId/digest、ownerSid、machineIdentity、预期hostAuthorityId/协议、安装动作/版本/包与内部信封摘要、授权范围、目标安装/dataRoot意向、过期时间；已有dataRoot记录经核对的rootId/restoreGeneration/物理身份，尚不存在的根记录待绑定身份及“最近已存在祖先的卷/目录身份+剩余规范相对路径”，不能假造已存在目录的fileId。正常GUI退出或CLI结束后可从同一入口重开该预览，非默认根无需再次猜路径。计划阶段不创建目标程序/数据目录、不登记活动RootOwner、不启动或激活产品后台服务、不拿执行slot或消费安装批准；仅创建上述有限元数据，读取现有安装事实以及明确来源的必要元数据。无已装Host时，随bootstrap/setup交付的同源最小安装入口使用原HostAuthority发现与命名空间处理预览；不能按exe所在目录另造authority，固定机器存储的身份/ACL检查明确证明服务尚未预置时，预览标记expectedAbsent；用户通过交互apply确认后，setup/bootstrap才可在同一安装操作中请求一次可见UAC授权并调用受限预置helper，随后自动继续原用户安装。机器目录、服务或记录存在但身份、ACL、协议或权限不可核实时保持受阻并禁止apply，不能创建私有authority；无TTY且没有组织管理员执行上下文时不请求UAC、不产生安装变更。

`apply`先鉴权发现原公共HostAuthority，复查预览和目标祖先/物理身份，再按既有持久边界原子登记/确认该安装根绑定（新根分配稳定rootId/restoreGeneration；已有根沿原值）、消费预览授权、登记原OperationId/requestDigest及安装操作定位引用，持久成功后才创建目标目录和执行安装。创建后核对实际物理目录与已冻结意向，不能把中途出现的联接点或别人新建的目标当原批准对象。目录创建、备份、迁移、激活各阶段仍在同一原操作记录；RootOwner只能在取得原公共root claim且对应初始化/握手条件满足后发布，不在plan阶段抢占。尚未装好服务的安装操作由同源Host安装入口继续核对，安装成功后只是增加产品服务可查投影，不复制或“搬家”生成第二份权威操作。

定位索引记录`ownerSid + previewId/operationId → hostAuthorityId + rootId/restoreGeneration + journalRef`；索引是可重建投影，原子操作登记中的映射才是权威。副作用发生前若映射不能持久则不得派发；索引写出中断时从原协调记录重建，不重做安装或按最近目录猜根。GUI和CLI重开、断电重启、不同bootstrap版本和非默认dataRoot都先以当前SID/同一公共authority查询该原ID，再核对访问权/协议/实际claim，不能换SID读取他人结果、换opId绕过未知或因目标目录尚未出现就宣布未执行。取消/恢复沿原回执；找不到或无法信任定位时返回OperationNotFound/RecoveryRequired和诊断，不创建空根。卸载保留仍活动/未知操作所需定位与恢复证据，不能删除元数据来使正在进行的操作消失。

`--help`/`--version`无需发现或创建任何协调/元数据/数据根；`status`对不存在ID、元数据目录尚不存在或无安装记录的查询是只读，不触发EnsureDirectory、RootOwner或Host安装。已有ID但Host不在运行时，可读取经核对的持久结果/启动同域的只读恢复入口；无法确定当前副作用则返回未知，绝不把读状态变成新安装。必须测试同一机器首次帮助/不存在状态查询后，目标程序/数据根、受控安装元数据及持久产品进程无新增；不把被测EXE本次进程与系统加载缓存算成产品服务。

| 命令/选项 | 必须行为 |
|---|---|
| `--help`、`--version`、`help <command>` | 不联网、不初始化数据根；显示自身/协议版本、支持OS、用法、默认值、数据保留、退出码及同版帮助；未知参数失败 |
| `plan install\|upgrade\|repair\|uninstall` | 创建有期限的可审阅预览，列实际当前/目标包、物理根、来源、PATH/快捷方式、磁盘/备份、数据保留、冲突与重启条件；不执行安装或停任务。已有操作可查询，计划元数据沿同一服务记录 |
| `--install-kind managed\|portable --installation-id <id>` | managed安装ID与Windows卸载注册、安装根及HostAuthority ProductInstallRegistration一一绑定；portable ID与包内PackageManifest和解压根绑定。状态/卸载入口按ID回查，不接受可变路径替代身份；数据根仍使用当前SID的既有root身份 |
| `plan erase-data --scope current-user --data-root <path>` | 独立创建DataErasePlan，列root/祖先物理身份、逐域清单、所有权、预估字节、明确排除项和恢复条件；不与uninstall合并，不删除任何内容。产品已卸载时使用签名bootstrap维护入口仍调用同一DataLifecycleService |
| `--scope current-user --install-dir <path> --data-dir <path>` | 明确每用户范围与两根；默认路径按§3，但回显物理解析值。应用保持每用户范围；setup/bootstrap只在显示计划并获得UAC同意后调用受限机器辅助入口，不将整个应用转为管理员安装 |
| `--add-user-path true\|false --desktop-shortcut true\|false` | 安装/升级预览冻结两项变更；默认新安装均false，开始菜单入口默认创建。升级未显式指定则保留已核对现值；不改系统PATH或其他产品路径 |
| `apply --preview-id <id> --preview-digest <sha256> --operation-id <id>` | 执行冻结预览；交互模式再次显示精确范围。预览过期、包/物理根/权限/配置变化则返回stale并要求新预览，不悄悄重新计划后执行 |
| `--non-interactive --accept-plan` | apply的无人值守显式范围确认，仍必须preview-id/digest/operation-id；不授权提权、重启、强杀、数据删除或接管其他产品。输入/授权缺失立即失败，无TTY不弹GUI、不等待隐藏提问。erase-data不接受无TTY执行 |
| `status --operation-id <id>`、`resume --operation-id <id>` | 查询/核对同一持久操作。resume只继续已知安全阶段或核对原提交，未知副作用不重派发；重复apply同OperationId/摘要查原回执，ID相同摘要不同拒绝 |
| `cancel --operation-id <id>`、Ctrl+C | 通过同一控制通道请求取消；取消收到不等于取消完成。Ctrl+C后等待有界确认并输出原操作ID；未知/超时保留可恢复状态，不杀整个进程树或释放未知占用 |
| `--json --progress auto\|none\|json` | stdout仅一个最终UTF-8 JSON对象，无banner/ANSI；进度和诊断走stderr，json进度为逐行JSON，none不输出进度。人类默认auto仅TTY显示可刷新进度，重定向输出不含光标控制符 |
| `--wait-timeout <seconds>` | apply/resume有界等待，默认900秒，允许1–3600；超过返回仍进行/未知状态及操作ID，不因CLI结束而取消后台任务。status/cancel控制请求另有固定短超时，报告超时不能伪造最终状态 |

计划/执行沿S12 DependencyPlan、S15 CutoverPlan及公共preview/intentDigest/requestDigest；安装类preview引用同一安装计划，UninstallPlan为其卸载动作的持久投影；erase-data则引用数据生命周期§3.4的DataErasePlan，沿相同批准和操作定位边界。安装器不得接受`--force`清数据/杀占用、任意远程脚本、`--skip-verify`、`--allow-insecure`、`--reboot`或凭据参数。repair仅恢复受管程序文件/注册，仍先计划，不覆盖项目、模型凭据或重置数据schema。uninstall只移除已证明属于本产品的安装内容，保留数据/项目/备份/凭据引用；数据清除由独立DataErasePlan处理，不存在uninstall --purge；CLI的--accept-plan不能代替交互式破坏性确认。

最终JSON至少含`schemaVersion/command/resultKind/exitCode/operationId?/previewId?/previewDigest?/state?/phase?/currentVersion?/targetVersion?/packageManifestDigest?/installRootId?/dataRootId?/restartRequired/error?/nextActions[]/diagnosticRef?`；错误含稳定code和可读message，不含环境全文/密钥。计划、状态查询或取消请求的命令成功不能显示安装已完成；只有权威`committed`才是apply成功。进度记录带operationId/sequence/phase、已知字节及可取消状态；不得把载入百分比当迁移提交。机器字段/退出码版本化，stdout可直接解析且不依赖中文文案。

| 退出码 | 含义与下一步 |
|---|---|
| `0` | 当前命令成功；plan为preview-ready、status为已取得权威快照、cancel为请求回执，apply/resume仅在committed时为0，必须结合resultKind/state |
| `2` | 参数/用法错误，不派发 |
| `3` | 缺范围确认、无TTY交互或预览过期/变化，需要补齐或重新plan |
| `10` | 不支持OS/架构/安装范围 |
| `11` | 安装引导组件/策略前提不满足；UAC拒绝或组织策略阻止预置时返回MachineProvisioningRequired且不留半安装；既有预置损坏或服务身份不可核对给原HostAuthorityUnavailable/恢复诊断 |
| `12` | 活动任务、占用、其他所有者或待排空阻止操作 |
| `13` | 来源/签名/hash/版本身份校验失败 |
| `14` | 下载/网络/代理失败，已核对的本地缓存保留 |
| `15` | 磁盘/路径/权限不足，未提交旧状态保持 |
| `16` | schema/备份/迁移不兼容或不完整 |
| `17` | 权威确认已取消 |
| `18` | 结果未知或recovery-required，需要按原OperationId核对，禁止重放 |
| `19` | 已知失败，详细错误码与诊断可查 |
| `20` | 等待超时但权威仍运行/等待，不等于失败或取消；继续status |
| `3010` | 已有权威记录的重启要求，返回是否已提交及下一步；不得当安装全部完成，不自动重启 |

原生installer或OS错误映射为上述稳定码，并保留脱敏nativeCode。绝不传递未解释的NSIS退出码。正常安装不应要求重启；确实遇到文件锁/系统条件时使用受测的待重启状态，保留旧可运行入口和恢复记录；重启后核对原操作并完成激活，不靠开机脚本重做迁移。两安装器、GUI+CLI及两用户争同一物理目标只允许一名所有者，第二入口显示原操作并可只读观察；用户PATH变更报告仅新终端可见，不自动改当前其他进程环境。

### 3.3 待交付命令样例与发布门槛

以下是将实现的真实命令形态，目前bootstrap/Release尚不存在，不在本轮执行。用户先从官方Release保存同版bootstrap和相关资产并完成来源/签名/hash核对；安装手册提供在线与离线完整样例，动态值必须来自真实plan结果，不填示例digest骗过确认：

```powershell
$installerPath = '.\Embit-<版本号>-windows-x64-bootstrap.exe'
& $installerPath --help
& $installerPath --version
& $installerPath plan install --source official --target-version '<版本号>' --scope current-user --install-dir "$env:LOCALAPPDATA\Programs\Embit" --data-dir "$env:LOCALAPPDATA\Embit" --add-user-path false --desktop-shortcut false --json --progress none
# 读取上述真实预览的范围与previewId/previewDigest后，才填入实际值：
& $installerPath apply --preview-id '<实际预览ID>' --preview-digest '<实际摘要>' --operation-id '<本次唯一ID>' --non-interactive --accept-plan --json --progress json
& $installerPath status --operation-id '<同一操作ID>' --json --progress none
```

S16须新增独立bootstrap源码/构建目标与真实CLI安装行为用例，接入同一发行资产/签名/SBOM/门禁；拟文件为`src/AgentLauncher.Installer/`（C#入口）、Host既有安装服务的共享实现/协议、`tests/platform/release/installer-cli.test.ts`和同版help样本。共用代码放已有Windows/Host允许IO与进程的层，Core继续纯BCL无IO；具体现有入口以实施时定位为准，不另起通用installer平台。未实现命令行安装器时，功能列表必须标未交付，GUI安装成功或业务CLI能运行都不能使该项通过。

## 4. 两级清单、内部认证与可信发布

包内`package-manifest.json`描述实际运行payload；另有`payload-envelope.json`与`payload-envelope.sig`用S12同一可信发布根及轮换规则认证它，供单文件离线setup在没有外层Release清单时验证内容。认证信封不是新更新信任库，最小字段为`schemaVersion/kind=ChipDeckPayload/payloadRole/product/version/sourceCommit/target/packageManifestDigest/installerProtocolVersion/minimumBootstrapVersion/keyId`；`payloadRole`固定为`product`、`machine-coordinator`或`maintenance`，按同一格式分别认证完整应用、最小机器组件及独立维护闭包。签名覆盖规范UTF-8信封原字节，核对角色/版本/OS/架构/协议后再验内部所有文件，跨角色替换必须拒绝，maintenance子集不能充当完整product。PackageManifest只列实际payload，不包含自身、信封或信封签名；信封不包含其自身hash、setup/ZIP最终hash、外层release manifest、下载证据或ReleaseEvidence，避免任何反向依赖。

机器payload单独使用`coordinator-package-manifest.json`、`coordinator-payload-envelope.json/.sig`，仍是同一清单/信封规则和信任根，内部列自包含协调服务及其全部运行依赖，不含用户应用/模型/工具。setup、bootstrap及portable内同版bootstrap均携带相同机器payload及这三份同字节认证材料，产品包同时绑定该机器清单摘要和兼容协议；先冻结机器闭包再绑定产品闭包，机器清单不反向引用产品、setup或bootstrap。安装器的受限管理员辅助进程先核对该独立角色与完整文件再部署，离线不依赖外层Release清单，也不要求用户另行安装依赖。F06的人工摘要隔离验证仅为基础实现证据，不能使缺少正式认证材料的发行安装器通过本节。

维护payload使用`maintenance-package-manifest.json`、`maintenance-payload-envelope.json/.sig`，列明固定Node/Host、编译后的DataLifecycleService、域适配器及离线帮助。其闭包不依赖待卸载应用目录、待擦除数据根或开发环境，也不包含外层bootstrap容器。维护清单和机器清单分别先冻结，产品清单绑定二者摘要与协议范围；setup/bootstrap内置维护payload及认证材料，portable携带同版bootstrap。维护组件每次独立启动前按该角色与清单核验，移除/替换任一依赖均拒绝，禁止从PATH补依赖。

同一内部信封可装入setup和portable ZIP，认证的是内部版本/内容而非容器字节；外层GitHubReleaseManifest再引用信封摘要、信封签名文件摘要及已封装/签名的最终setup/bootstrap/ZIP资产hash。setup必须把验证所需信封/签名/公钥链及完整payload内置，portable ZIP须包含能启动同版bootstrap的闭包；断网且只有setup一文件时不查远端release manifest、不寻找相邻JSON，不因缺外层文件跳过内部校验。信封/签名缺失或损坏、内部文件变动、版本/架构/协议不匹配和未知/撤销key均拒绝。离线时按受信包内及本机既有更高版本的信任/撤销状态核对，不能声称已联网确认最新撤销；不得以旧setup覆盖已知撤销记录。内部认证不证明外层程序签名或stable晋级，界面继续如实显示来源/候选/签名状态。

```typescript
interface GitHubReleaseManifest {
  schemaVersion: 1; product: "Embit"; version: string;
  channel: "alpha" | "beta" | "rc" | "stable";
  tag: string; sourceCommit: string; sourceDirty: false;
  workflow: { repository: string; workflowPath: string;
    runId: string; runAttempt: number; ref: string; commit: string };
  target: { os: "windows"; arch: "x64"; testedOsBuilds: string[] };
  runtime: { electronVersion: string; nodeVersion: string;
    hostVersion: string; dotnetRuntimeVersion: string;
    piCommit: string; piPatchDigest: string; lockfileDigest: string;
    piModelDataLockDigest: string; dependencyManifestDigest: string };
  assets: { name: string; size: number; sha256: string; kind: string }[];
  schemas: { domain: string; minReadable: number; maxReadable: number;
    writeVersion: number; migrationId?: string; rollbackMode: string }[];
  sourceManifestDigest: string; packageManifestDigest: string;
  payloadEnvelopeDigest: string; payloadEnvelopeSignatureDigest: string;
  coordinatorPayloadEnvelopeDigest: string; coordinatorPayloadEnvelopeSignatureDigest: string;
  maintenancePayloadEnvelopeDigest: string; maintenancePayloadEnvelopeSignatureDigest: string;
  releaseEvidenceDigest: string;
  signing: { authenticode: "verified" | "unsigned";
    publisher?: string; certificateThumbprint?: string;
    timestamp?: string; manifestKeyId?: string };
  installedBytes: number; peakUpgradeBytes: number;
  limitations: string[]; licenseManifestRef: string; sbomRef: string;
}
```

复用已有生产PackageManifest，包内记录组件相对路径/size/hash与product/Pi/Host/protocol/schema；发行清单是下载资产外层索引，不替代运行清单、更新信任或ReleaseEvidence。assets只包含下载payload/说明/SBOM/evidence，不包含发行清单自身或其分离签名，避免摘要自环；SHA256SUMS在最终清单和签名后生成。签名覆盖规范UTF-8发行清单字节，发布后逐字不可变；提取目录遍历、绝对路径、联接点逃逸、重复文件名/大小写碰撞拒绝。

清单channel为目标渠道，不能单独证明已晋级。最终SemVer候选的目标可为stable，但GitHub仍为prerelease，UI/手册仍明确候选状态；S12仅在可信清单与同信任根认证的full-product/晋级证据一致后投放stable，不能凭目标channel提前激活。原发行清单、SHA256SUMS和随包evidence保持不可变；发布后验证写新的唯一runId证据，引用原release manifest/package/下载资产摘要和先前证据摘要，有签名链时沿同一信任根认证。Release正文增加该不可变证据链接，不回写旧evidence、重签原清单或重建包。

`source-manifest.json`证明Pi/模型数据与兼容探测的source阶段身份，不能替代含`phase: product`的`package-manifest.json`。发行证据绑定两者最终原字节摘要，并记录gateScope、版本化gate requirements摘要、必需suite/AP子场景及实际执行差异。stage标签、文件名和已发现测试数均不能代替阶段身份与验收范围。

SHA-256只证明下载与给定摘要一致，包和摘要一起被替换时不能证明发布者。S12自动更新必须核对固定可信公钥/认证清单及key轮换/撤销、同版本摘要、目标平台、schema/协议兼容；GitHub链接或同页hash不能充当产品签名信任根。支持GitHub build attestation时生成并关联精确下载资产，注明当前可验证状态；attestation不替代安装器代码签名或功能验收。

有Authenticode时对installer及自己控制的EXE/DLL按实际范围签名和时间戳，记录证书发布者/指纹并验证最终字节；第三方已有签名保留其来源。没有证书时安装器/Release/用户手册明确“未签名”，不能伪显示已认证发布者，也不指导用户关闭杀毒或系统保护。未签名人工预览可提供完整来源/hash/限制；可信自动更新链未建立前不启用自动下载执行。

签名私钥不入仓库、安装包、日志、备份或PR artifact；签名任务只在受保护发行环境中取得最小权限秘密或硬件/托管签名权限。fork/PR构建不能读发行密钥。密钥轮换保留旧合法版本验证路径并禁止已撤销密钥签新包；实际轮换策略归S12，不在installer另造密钥数据库。

## 5. GitHub工作流与构建可重现性

S16拟新增`.github/workflows/release.yml`与`scripts/{package-platform,verify-release,smoke-install}.ps1`、`apps/desktop/build/installer.nsh`、`src/AgentLauncher.Installer/`、`docs/contracts/release-manifest-v1.schema.json`、`tests/platform/release/{distribution,install-lifecycle,installer-cli,install-guide}.test.ts`；同职责现有脚本优先扩展，主锁文件/生产manifest由原owner集成。GUI壳、bootstrap和应用内更新共用安装服务；不可因新增入口拆出第二套计划/信任/恢复实现。root负责把这些接入S16；本轮不创建工作流、不运行发布。

1. 手动workflow_dispatch选择已提交tag/SHA与channel；预检tag解析到同一不可变commit、产品版本一致、工作树干净。普通main push继续CI预览，不自动对外变成稳定Release。
2. 在全新Windows runner按固定checkout/action commit、SDK/Node版本、依赖锁与来源摘要构建；安装依赖使用锁定模式，缺下载或hash不符停止。Pi生成输入与输出均按模型数据锁校验，受控离线生成和build:offline不得联网补齐目录；保存source-manifest身份。正式组件由`build-platform.ps1 -Phase product -OutputDirectory <本次隔离目录>`构建，缺Host/runtime/服务/UI/CLI任一必需组件失败，source产物不能冒充产品包。既有gate仍保留，不能用新检查替代旧WPF责任门禁。
3. 对精确source/lock/模型数据/Pi patch/Host版本完成对应新旧门禁与生产测试钩子扫描；打包后检查所有组件闭包、中文路径、只读安装目录、缺全局runtime的启动及CLI。包测试必须显式传`test-platform.ps1 -Suite all -GateScope full-product -PackageDirectory <本次产品目录> -PackageManifestDigest <该package-manifest.json最终原字节SHA256> -ArtifactDirectory <本次证据目录>`；阶段预览用foundation并如实标明。公开下载前，full-product包含post-publication待验项，结果仍未通过；候选发布资格另外核对固定pre-publication子清单全过和唯一允许的待验项，不能把非零门禁退出码改成成功。不得推测current-preview/最近包、在测试入口重建替换包或仅运行development all后声称完整门禁通过。输入或包字节变化使前证据失效，必要重跑相关验证。
4. 未签payload摘要只进入可重现性证据。固定顺序为：内部EXE/DLL最终资源处理与签名→分别按最终机器/维护payload生成其PackageManifest并签machine-coordinator/maintenance信封→生成绑定机器与维护清单摘要的产品PackageManifest并签product信封→将对应payload/清单/信封/签名封装到setup与ZIP并生成含最小机器与维护闭包的bootstrap→签setup/bootstrap→冻结三种最终资产hash→对精确资产完成预置及标准账户安装/升级/卸载→生成绑定这些hash的ReleaseEvidence→生成外层release manifest（含三种内部信封摘要、最终资产hash及证据）并分离签名→生成SHA256SUMS。任何外层清单/证据不得再嵌回setup，否则改变资产hash或形成自环。单文件setup的断网测试只依赖已签内部信封；CLI的外层受信校验使用同一不可变版本/资产集合的候选清单，最终外层清单装配/签名后另做只读信任与引用闭包验证，不回写payload/旧证据。三种PackageManifest均不包含自身或信封/签名，机器/维护清单不反向引用产品清单或外层容器，信封不包含容器/外层清单，外层不含自身摘要；包内清单也不得引用未签EXE/DLL字节。验收后任何payload变更都重新完成相关门禁，不可先验旧包后发布新包。
5. 发布job只消费通过候选资格核对的固定run资产与摘要，不重新checkout latest或重建另一个包。候选资格必须验证全部pre-publication项通过，且pending只来自冻结清单中AP13.08/.10的真实公开下载子场景；其他失败/受阻/未执行均拒绝候选发布。普通build job仅contents:read；发布job才contents:write，生成attestation另需对应id-token/attestations权限，具体权限按已选动作官方版本核验。不得pull_request_target执行不可信变更且同时暴露密钥。
6. 先建立draft Release，上传全部资产并核对GitHub返回size/hash或下载重算。正文写支持矩阵、签名、安装/升级/已知问题、该commit的证据和post-publication待验项。维护者按已有授权公开为prerelease候选；草稿不等同用户已可下载，候选公开也不等同最终S16通过。
7. 公开后通过真实Releases入口下载setup/bootstrap/ZIP，核对最终字节并执行下载与手册对应smoke；CLI还须走真实official固定版本来源及离线包入口，保存实际命令、JSON/退出码。保存新不可变证据，绑定原发行清单及资产摘要，核对全部full-product项后再晋级同字节最终版本。既有有效证据仅能在源码/包/环境绑定匹配时复用，不能重跑测试时换包。404、损坏、缺资产或下载安装失败时保持候选/撤回并显示实际失败，不晋级、不改同版本文件掩盖问题。发布检查不得将测试账号/模型密钥打进下载包。

`tests/platform/gate-requirements.json`是独立版本化必需suite/AP子场景清单；F03/F13维护foundation，S16对照全AP和范围内LEG维护full-product，禁止从实际发现测试倒推出必需范围。每子场景记录`evidencePhase: pre-publication | post-publication`及owner；post只允许AP13.08/.10中确实需要公开URL的下载/手册路径，其余功能、包、安装和迁移用例必须在pre完成，不得为放行把任意阻断移到post。foundation/full-product只接受Suite all，缺登记、缺断言、全skip、必需项未执行或受阻均失败，post待验也不能使full-product成功；候选资格与最终门禁结果分开记录，不新增GateScope。最终签名/资源处理改变payload后，更新PackageManifest并对最终目录重跑受影响的包检查；最终发行证据不能引用前一个未签manifest摘要。不得提前将尚不可公开访问的draft URL记为AP13.08/.10成功。

构建可重现要求分层：同commit/锁/工具/来源与模型数据输入在两个干净工作目录断网重建，比较内部未签名payload及规范文件清单；时间戳/Authenticode/压缩元数据不同单列。未达到逐字一致时写“来源可重建，差异已列明”，不能宣传bit-for-bit reproducible。源码压缩包必须含构建所需受许可派生源码/补丁与锁文件；模型数据快照、生成输出和原始响应各自的许可及取得方式入来源清单，未随源码分发的必要对象必须固定、可取得且已验证，缺对象不能声称可重建。Git LFS/submodule等外部对象必须固定并验证完整，不发布pointer冒充源码。构建时间、测试报告、签名和最终下载hash各有不同身份，不能互相代替。

### 5.1 开源Agent式仓库与源码到发行的交付链

2026-12-07用户明确要求项目架构和发布流程达到可供他人开箱即用的开源Agent产品标准。沿已选Pi源码派生、TypeScript workspace、CLI/桌面共用服务与.NET Host实施；不为模仿项目外观新增第二执行引擎。Pi的源码/许可参考仍见总spec§3与参考专题；其他开源Agent的终端首用、贡献与发布方式作为设计对照，未核验的第三方版本/命令不直接照搬为已验证接口。

| 仓库区域 | 职责与可交付边界 |
|---|---|
| `apps/cli/` | 可直接面向终端用户的交互/单次/脚本入口、可执行映射和中文帮助；不私建任务/配置/凭据数据库，不绕过Host调用全局Pi |
| `apps/desktop/`、`packages/ui/` | Tauri薄壳、React工作台与共享视图组件；CLI基本使用不依赖启动桌面或WebView |
| `packages/agent-runtime/`、`workspace-service/`、`contracts/` | Pi adapter、会话/工具/命令协调、严格协议和公开Schema；模型、扩展、知识、工程能力按现有package边界接入，两个客户端共用同一后台权威 |
| `src/AgentLauncher.Host/`、Installer及旧.NET模块 | Windows进程/资源/凭据与安装边界；Host/协议使用固定.NET10，旧模块保持.NET8，不为了结构一致批量改名/升级 |
| `vendor/pi/`、`runtime/` | 固定上游源码与派生补丁、产品版本唯一源、工具/runtime来源/hash/许可锁；不把开发机全局安装当运行依赖 |
| `tests/`、`scripts/`、`.github/workflows/` | 可复现开发/构建/测试/打包/发行入口与CI；基础/产品门禁分别留证，发布消费已验同字节资产 |
| 根README/CONTRIBUTING/LICENSE/NOTICE与`docs/` | 清晰介绍、安装和五分钟首次任务路径、架构/支持矩阵、源码开发、测试/贡献、故障报告/版本恢复和第三方署名；待交付能力明确标注 |

F03/F11/F12/F13与S16沿原owner交接以下交付链，不新增包级前置：

1. **从源码开发：** CONTRIBUTING给一次clone后的精确固定工具版本、锁定依赖安装、开发CLI/桌面命令、源码构建及最小相关测试。F11登记根workspace的CLI开发/构建/测试脚本和真实bin映射；F12登记桌面开发/构建；旧/新.NET入口明确SDK隔离。示例必须由干净checkout按固定工具实际执行，不把伪命令或开发机PATH当说明。源码开发可以需要工具链；最终用户安装不能需要开发工具链。
2. **常规CI：** PR/主干按固定版本执行构建、类型/协议、CLI实际子进程、回归与包闭包检查，继续维护适用旧门禁。帮助与文档示例需纯解析/schema验证；失败/跳过和未接服务不能靠“帮助有条目”变通过。GUI/真实终端测试保留独立环境/证据；凭据与设备不足只阻具体实例。CLI package版本/bin/runtime不能脱离runtime/product.json及固定Node锁。
3. **版本与变更说明：** runtime/product.json维护产品SemVer，packages可有独立协议版本；变更说明逐版写新增/修复/不兼容变化、迁移/回滚、支持范围和已知限制，链接同SHA证据。tag、源提交、依赖锁、最终产品身份一致，不把app内硬编码版本当第二版本源。
4. **最终用户取得：** 首发Windows x64的setup/bootstrap/portable既有资产均包含真实CLI入口及固定Node/Pi/Host。包内统一提供`embit.cmd`作为PowerShell 5.1/cmd可直接调用的入口，使用脚本自身目录定位已验Node与CLI，不调用用户PATH上的node/npm/pi；开发bin是源码入口，不代替该发行入口。入口路径和hash进产品清单并在同版INSTALL写明。未选加入PATH时从包目录`.\embit.cmd`可运行；选择加入PATH只增加本产品受管项，回滚/卸载不删他人的值。发行命令示例应写`.\embit.cmd`；加入PATH后`embit`是同一入口。
5. **正式Release：** 使用本节既有手动tag/SHA→固定构建→签名/清单→精确包门禁→draft→prerelease下载实装→同字节晋级流程。Release同时带同版INSTALL、CLI命令手册、变更说明、来源/许可/SBOM及hash/签名材料；bootstrap的安装语法与业务CLI帮助分开。GitHub自动Source ZIP不能冒充运行包，不能把过期CI artifact当长期下载渠道。
6. **独立终端验收：** 从公开资产获取、校验、安装或完整解压后，不打开桌面、不安装开发运行时，按同版手册完成命令专项§2.6流程。CLI首次启动可连接/启动同包后台服务，经过原身份/authority握手；不要求GUI先写某个配置文件。缺机器服务回原bootstrap安装流程，不自行提权；缺模型不阻本地帮助/工程检查。Windows x64终端客户端仍按声明的Windows宿主基线验证，不由“无GUI”推断Windows Server/Core或Linux已支持。

首发不额外承诺npm全局安装、curl安装脚本、Homebrew、容器或其他OS资产；将来新增渠道须复用同版可信manifest、完整Host/运行闭包与升级/卸载语义，实际安装通过后再写进下载页。产品能独立用CLI与是否另发瘦身CLI资产是两项决定；本轮以既有三种Windows资产完成开箱即用，不另增未验证发行渠道。

S16按AP13.08/.10、AP20.01/.02与AP22现有子场景核对上述交付链；pre/post-publication分界沿本节原规则。任何仅源码启动、npm link、维护者手改JSON、手装Node或先开GUI才可运行的结果均不能关闭最终CLI开箱验收。

## 6. 升级、迁移与回滚状态

复用S12既有DependencyPlan及下载/验证/激活服务、S15 CutoverPlan：`downloaded → verified → staged → waiting-for-drain → backup-committed → schema-preflight → activate → verify → committed`，错误进入blocked/failed/recovery-required。这是现有回执串联的发行阶段视图，不新增独立UpdatePlan权威。安装器、应用内更新及手工便携换包共用此协调流程；不能让NSIS直接覆盖运行中的服务来绕过RootOwner。

机器Coordinator是独立受保护payload，不随每用户产品版本切换。更新机器服务必须执行数据生命周期§4.1的显式管理员`service-upgrade`计划；计划固定服务/SCM身份、旧/新payload摘要、协议兼容范围、authorityId/epoch和受影响claims。普通产品升级不能改SCM ImagePath或替换机器payload。若新产品要求尚未安装的服务协议，安装器在同一升级流程中展示机器变更并请求受限UAC授权，成功后再激活新产品；拒绝或失败时保留旧产品激活入口并给出操作ID。服务切换/回退失败按原操作恢复，claims和旧记录保持可核对。交互安装由安装器编排，用户不需手动运行`authority`命令。

更新可在旧版运行时下载到隔离staging；切换前关闭新任务准入并列明仍活动/未知任务，等待受控排空或用户取消其任务。窗口关闭不代表后台Host已停；设备输出/远端run未知时保留claim并阻止冲突切换，不强杀、重发或假完成。两实例/用户争同根时仍使用HostAuthority与物理根排他。

迁移前通过S13获得一致BackupManifest/Receipt，确认committed及可恢复范围，再核对各域schema兼容。备份默认不包含外部工程正文、令牌或活动授权；原源码是否备份需明确选择。恢复到新根/staging并核对当前撤权与ForgetLedger，旧备份不复活已遗忘信息。新机器/用户的DPAPI凭据可能需重绑，不能填空后继续请求。

切换只更改受管当前版本入口，旧payload与原数据保留到验证成功。应用版本回退与数据回退分开：旧包能读当前schema则可受控切回；不能读则拒绝开旧根，先恢复匹配备份到隔离根再核对。升级后新产生的会话/工程变更不能静默丢弃，应保留新根并显示差异/后续导出范围；不能为回退删除新数据。

断电/磁盘满/安装取消时，staging不伪成完整版本；旧入口能用则仍指旧包，旧数据保持。无法证明激活指针和schema一致时进入修复页而不是创建空根。下载未完可重新下载已验证来源；副作用迁移中断须按原OperationId恢复，不重新跑整个迁移。

## 7. 卸载、数据和诊断

卸载停止新增任务，核对本产品所属进程及数据写者排空；失败/未知时阻止删其在用payload并给诊断，不按进程名杀其他工具。执行使用持久UninstallPlan和原HostAuthority OperationId，状态为preview-ready、admission-closed、draining、removing-owned-files、payload-committed、finalizing-registration、committed或blocked/recovery-required。只有清单内payload已移除且本安装的OS入口/注册最终清理完成才报告卸载成功。

Windows“已安装的应用”入口必须登记本产品专属的current-user安装ID和受信控制入口，不直接调用NSIS递归删除。系统启动该入口时只凭安装ID读取并核验原安装记录、包摘要及物理程序/数据根，显示与bootstrap相同的卸载预览和进度，再调用同一安装服务与operation journal。路径/注册记录不匹配或控制入口损坏时失败关闭，保留原注册和恢复定位，不猜目录。卸载注册项与恢复定位须保留到payload-committed；随后进入finalizing-registration，按原操作移除该安装自己的注册、开始菜单/桌面快捷方式和显式加入的用户PATH项，PATH采用精确原值比较，绝不覆盖其他应用的并发更改。失败/重启可由原入口或官方同版bootstrap按同一OperationId查询、续办终态清理。

GUI安装器、bootstrap、应用内更新和portable自带的停止/移除入口均调用同一UninstallPlan。portable移除按冻结PackageManifest逐项删除已验证属于Embit的payload。计划列出其中登记的用户工程/worktree、备份、扩展包和未知文件并排除。发现非产品文件时保留非空目录并说明残留；发现dataRoot与payload交叠、未知重解析点或身份变化时受阻，先走对应迁移/恢复。便携目录应通过受管入口移除。目录已被用户或外部工具删除时，同SID可由bootstrap以原installation-id进入卸载结算，核对原ProductInstallRegistration、保存的PackageManifest、原根/祖先身份与缺失状态、原进程/Job排空及claims，结算剩余OS入口和原安装登记。缺失文件逐项记already-absent，重现的不同对象保留并报告冲突。原登记或身份无法验证时保留RecoveryRequired。

卸载先关闭被移除installId的新准入，排空其Host、扩展进程、任务及writer；共享根和其他安装的运行引用纳入预览，仍被使用的payload保持受阻。removing-owned-files前先持久记录每批删除意图和文件身份，删除后核验并保存回执。逐项删除使用经核验的祖先/对象句柄，路径或内容替换时保留冲突对象。全部产品payload核验移除后提交payload-committed，再进入finalizing-registration清理本安装的快捷方式、PATH及卸载注册，最后提交committed并撤销ProductInstallRegistration。机器记录中的终态与撤销安装登记原子提交。用户控制投影和维护入口保留至committed可查，随后清理可重建投影，清理中断不丢失原权威回执。

首项不可逆删除前取消，待已开始步骤结算后可撤销本操作的准入屏障并记录cancelled；已有其他屏障仍按原状态生效。首项删除后取消请求只暂停在已记录的批次边界，状态为recovery-required且列出已移除/残留范围，使用原OperationId继续卸载。此时apply/resume返回18而非17或成功。重启和重复调用均查询原回执后续办，文件已不存在且原删除意图匹配时可补记完成。

恢复组件独立于待删除的应用目录与数据根。setup/bootstrap内置同版、按内部信封核验的维护闭包，含Host安装入口、编译后的DataLifecycleService及匹配Node运行时和必要域适配器，按当前SID解包到固定控制目录的受管maintenance子目录。卸载开始前验证该闭包和离线帮助可独立运行，并把系统卸载入口绑定到稳定维护入口。维护进程以原SID在原HostAuthority/Job下运行，仅处理所选维护计划，全部依赖随包提供。此目录是可核验运行文件与定位投影，操作权威仍在原HostAuthority。最终应用移除后保留最小维护入口供数据擦除/状态查询；用户选择移除维护文件时，由同版bootstrap列清单核验原操作全部结算后清理，正在执行的恢复组件最后由独立受信收尾进程退出后处理。控制目录存在时重装须核对并复用兼容闭包或按清单更新。卸载帮助和完成页明确列出维护文件、数据和机器服务的保留位置。

普通卸载只删除安装文件和本安装拥有的快捷方式/卸载注册/显式加的用户PATH项，**保留数据根、备份、用户项目/worktree、模型来源配置、凭据引用及用户/项目scope扩展内容**。产品自带扩展随payload移除。每个安装记录与rootId/restoreGeneration的绑定一并登记；开始卸载时持久撤销该installId的扩展执行绑定、批准和会话令牌。相同根仍有其他有效安装时，保留其已核验绑定。最后一个安装绑定移除时，在根的原权限记录持久写入扩展disabled及撤权水位，项目内声明只读留存。重装生成新installId，先核验扩展来源、版本、摘要、API/schema兼容，再由用户启用和授权。删除前取消卸载后，已撤销的批准仍须重新授权。若用户先在设置页擦除整根再卸载，原安装绑定按同authority已提交的DataErasePlan/tombstone、expectedAbsent或retained身份及根外撤权水位核对并结算；无需写入已删除的根内权限记录。缺少原擦除回执的根缺失仍进入RecoveryRequired。删除数据由独立DataErasePlan处理，显示路径/范围/依赖与不可恢复项；已卸载或不能启动工作台时由同版维护闭包执行。卸载默认保留全部用户资料，数据擦除有独立计划和确认。

数据根误放安装目录时预检拒绝危险卸载，先提供受控迁移。每用户卸载保留公共机器协调服务/存储及根/claim，机器级退役使用数据生命周期§4.1定义的管理员decommission计划，不能由单用户卸载隐式触发。退役在保留用户数据且所有非根claim均已核清后移除机器payload与SCM服务，将每个data-root rootClaim及rebind-required身份写入受保护retirement tombstone以阻止静默新建空authority；未来安装须显式重新provision并rebind旧根。服务卸载仅针对该方案中实际安装的本产品组件，不卸载Git、.NET共享运行时、用户编译器、驱动或第三方Agent。

安装/启动/升级诊断必须包含product/source/version、包hash、操作ID、OS/架构、失败阶段和具体缺项，默认脱敏。用户可导出有限诊断，不自动上传；不包含密钥、完整环境、聊天、项目源码或原始仪器数据。问题单模板索取版本/阶段/错误码与复现，不能要求用户上传整个数据根。

## 8. 实例验证与验收

所有检查须针对同一最终发行资产，记录安装前后文件/注册/进程/数据摘要与实际UI指针，不能仅解析NSIS配置当安装成功。

| 验收 | 正常与反例、必须证据 |
|---|---|
| AP13.08 GitHub下载与安装渠道 | 从公开Release下载setup、独立bootstrap和portable，校验清单/来源/最终hash；版本/架构/资产说明正确。CLI在线只解析官方固定版本，离线入口断网可用；伪checksum、包和manifest同时替换、错版本/架构、非官方URL/越界重定向、同版换字节、截断/缺组件拒绝。Actions过期附件不能成为永久地址，旧业务CLI不能冒充bootstrap。保存真实URL/时间/响应/asset hash |
| AP13.09 升级、回退、卸载保护 | GUI、Windows“已安装的应用”、CLI bootstrap、应用内更新及portable自带移除入口共用当前根/包身份/操作回执；老版本含工程/记忆/模型配置/历史时升级成功后可追。覆盖双安装器争用、GUI+CLI重试同op、预览变化、活动/未知任务、取消/断管/重启/磁盘满/文件锁；未知不重放，错误/3010不假完成。安装登记/locator/目录创建/索引写出各边界断电可按原op恢复。卸载另覆盖停止准入、排空、每个owned-file删除批次、OS快捷方式/PATH/注册收尾的断电与重复调用；恢复入口保留到payload提交，未知不扩大删除清单。portable目录含登记工程、worktree、备份、扩展和未知文件时逐项保全，不能递归删整目录。未来schema降级拒绝，备份恢复成功；Coordinator服务升级覆盖同一安装会话内的受限UAC授权、服务停启/同一authority及claims交接、协议不兼容、准入关闭后handoff前崩溃、每个提交点中断和原OperationId精确恢复/回退。显式数据擦除另测DataErasePlan的确认、writer/RetentionPin阻塞、分项删除中断恢复、root tombstone、防旧备份复活和“不删除外部备份/项目/其他SID”边界；卸载后用签名bootstrap仍可plan/apply。同根多安装仅撤销被移除installId绑定，最后一个绑定移除后扩展disabled；重装新ID需重新核验与授权，旧grant/令牌不复活。普通repair只修受管应用文件，普通卸载保留数据及待恢复定位与机器服务；最后一位用户移除应用后，管理员通过decommission计划核验全机安装登记与roots/claims，再安全退役Coordinator |
| AP13.10 按手册完成安装 | 未参与开发的人按同版INSTALL，在无chipdeck/Node/.NET开发环境的干净Windows x64运行单一setup/bootstrap，校验包内运行依赖无需用户另装；机器服务未预置时，在安装器同一流程中完成预览、一次可见UAC授权、受限预置和返回标准用户上下文后的安装。UAC拒绝/组织策略限制时无半安装且给出错误与操作ID。中文/空格路径分别完成GUI、交互CLI、无TTY脚本及离线包的下载→校验→plan/apply或安装器计划→首启→示例→升级/卸载；Windows系统卸载入口和portable内置移除入口都按同版指南完成同一受管流程。无TTY脚本拒绝擦除资料。首次help/version/不存在status后根/元数据/产品进程无新增，plan只产生限定元数据且未建目标根/RootOwner；stdout JSON可解析，stderr进度/退出码一致，缺确认无弹窗，Ctrl+C状态真实。仅携带setup一文件且禁网时，按内部签名完成机器组件和标准用户安装，不要求用户另行下载/安装依赖；无管理员授权时不得把受阻诊断计成功。移除/改动任一产品/机器信封或payload必须拒绝；缺外层release manifest不得触发联网或跳验证，构建依赖图无自环。GUI键盘/DPI/错误恢复及同版离线帮助可用，无模型仍可打开UI。保存预置与用户安装分别的文件/SCM/ACL/token/进程差异、命令/截图/日志并复验 |

环境矩阵至少包含：固定受支持Windows基线和当前更新版；无chipdeck/开发Node/.NET/global Pi；标准账户首次安装通过一次可见UAC授权的成功分支、UAC拒绝/组织策略限制的零半安装分支；离线/受支持代理/网络中断；非默认数据根；标准/中文/空格路径；GUI安装器、独立bootstrap和ZIP；PowerShell 5.1/cmd/重定向无TTY调用bootstrap；同机两包争同根；杀毒导致文件锁；不足空间；未签名与有签名的实际可交付分支。机器前提另验伪目录/用户可写payload、错误SCM身份、仅建目录未有authority、预置各阶段中断、未授权SID、已有unknown claim、服务/OS重启及每用户卸载保留机器基础；实例须记录原claim字节和实际非管理员token，未决恢复不计通过。bootstrap不依赖PS脚本执行策略，不要求用户设ExecutionPolicy Bypass，产品运行依赖不得要求用户手工安装。没有可信清单的预览不能假测可信自动安装成功；缺签名证书不伪测代码签名成功；缺真实模型仅阻模型探测实例，不影响离线安装验收，但完整S16模型门禁仍保持开放。CLI解析/JSON/退出码/取消、预置和本地离线安装均为pre-publication，只有实际公开URL路径归post，不得把命令行安装器实现推迟为发布后待补。

发行手册必须随同包发布并按实际按钮/参数校对；截图来自真实打包应用，静态品牌页不作安装图。README仅提供入口和当前状态，详细步骤归INSTALL；Release正文链接固定tag版本的文档，防主分支更新导致旧包说明不匹配。

卸载环境还必须包含Windows“已安装的应用”真实启动的标准用户入口、删除注册/快捷方式/PATH各阶段崩溃与恢复、便携目录中嵌套或被引用的用户工程/worktree/未知文件、已卸载后的DataErasePlan入口，以及多SID机器Coordinator退役。退役必须分别验证全机盘点完整、held/unknown claim阻断、目标服务/SCM移除中断与原操作恢复、用户数据未被删除、受保护tombstone阻止静默空authority。至少一个产品包重装旧扩展并验证默认disabled和旧授权失效。数据擦除无TTY、预览摘要变化或用户确认不足时须拒绝执行。另验应用payload完全移除后维护闭包离线运行、删除根内Journal后中断恢复、完整擦除后的expectedAbsent根参与退役、SCM marked-for-delete和退役后同authority重新预置、同根双安装扩展绑定、便携目录外部删除后的登记结算，以及卸载首项删除前/后取消的不同终态。先在设置页擦除根再经Windows卸载时，消费原擦除回执并保持根缺失；维护信封角色替换、依赖缺失或内容变化须拒绝。

本轮完成的是现状核对与规格，没有创建或发布Release、实现installer、签名、安装/迁移生产配置或执行上述验收。
