# 安装、首次配置与升级

**当前还没有可公开下载的 Embit 正式安装包。** 仓库现有旧 .NET/WPF Agent Launcher 技术预览与新的 Embit 工作台分别记录能力。用户于2026-12-08确认完整采用 **Embit**：CLI为 `embit`，安装器、快捷方式和新默认目录均用新名称。已有旧数据根只按兼容读取或显式迁移流程处理，不因改名静默移动真实数据。

本页前半部分说明现在能做什么，后半部分规定未来 Release 的使用步骤。后半部分涉及的安装器、界面和命令尚未交付，不能据此认为已可下载运行。实际能力以所下载版本的 Release 说明为准。

## 1. 现在如何取得旧技术预览

源码仓库：[zhuguang-ZFG/agent-launcher](https://github.com/zhuguang-ZFG/agent-launcher)。不要把 GitHub 的“Download ZIP”或Release自动生成的“Source code”当成安装包。

现有 [gate 工作流](https://github.com/zhuguang-ZFG/agent-launcher/actions/workflows/ci.yml)会为通过检查的 main 提交上传 `agent-launcher-<提交前8位>.zip` 预览附件，保留30天。下载通常需要登录GitHub；只有对应run成功且附件未过期时才可取得。本轮没有确认某一个具体附件仍可下载，因此不提供猜测的直接下载地址。

如果取得该旧预览包：

1. 完整解压到独立目录，不在压缩包里直接运行。保留App、Worker、DLL、JSON、Launch.ps1、Start-AgentLauncher.cmd、LICENSE和NOTICE，不混合不同版本文件。
2. 安装微软的 **.NET 8 Desktop Runtime，Windows x64**。仅有普通.NET Runtime、x86版本或其他主版本不够；新项目的自包含Host设计并不改变旧预览这个要求。
3. 在64位PowerShell进入解压目录，先做只读检查：

   ```powershell
   powershell -NoProfile -File .\Launch.ps1 -CheckOnly
   ```

4. 检查通过后双击 `Start-AgentLauncher.cmd`。使用你已经安装并登录的Agent CLI；外置终端需要Windows Terminal，worktree需要Git。启动成功不等于CLI已登录或模型可用。
5. 详细操作和已知限制见[旧预览说明](development/legacy-readme.md)。旧配置默认在 `%LOCALAPPDATA%\AgentLauncher`，不要为试新版删除该目录。

如果附件不存在或已过期，可以从源码构建。开发机需要Windows x64、.NET 8 SDK和Git；Node.js用于文档/原型检查，浏览器/终端完整测试另有前提。

```powershell
git clone https://github.com/zhuguang-ZFG/agent-launcher.git
cd agent-launcher
powershell -NoProfile -File scripts/build.ps1
.\artifacts\preview\Start-AgentLauncher.cmd
```

源码构建不保证该提交所有功能已验收，查看[实现记录](IMPLEMENTATION.md)。不要把新平台的`embit`、`platform:*`或`build-platform.ps1`设计入口当成当前已有安装命令。

### 1.1 命令行预览包（embit）

`cli` 工作流会构建自包含的 `embit-<版本>-windows-x64-portable-preview.zip`。main 推送的构建作为 Actions 附件保留 30 天；推送 `embit-v*` 标签时同一构建创建**草稿** Release，需维护者核对后发布。附件下载通常需要登录 GitHub，过期后从源码重新构建。

解压到独立目录后：

```powershell
.\embit.cmd --version
.\embit.cmd doctor
```

包内自带固定 Node、Pi bundle 与自包含 Windows Host，不要求机器级 Node 或 .NET。当前预览尚未交付模型首配（`embit setup`）、Host 会话 prompt/取消/恢复和安装器；`doctor` 通过只证明包内依赖就绪，不代表模型可用或可以按正式安装包使用。

## 2. 正式 Embit 发布后怎样下载

以下步骤为待交付版本的使用约定。发布时维护者必须按真实安装界面核对本页并将它放进Release。

进入官方 [Releases 页面](https://github.com/zhuguang-ZFG/agent-launcher/releases)，查看版本、支持的Windows版本、架构、签名状态和已知限制。优先选稳定版；alpha/beta/rc是预发布，适合隔离试用。Windows首发架构为x64，macOS/Linux桌面及Windows ARM64支持不能从文件名自行推断。

在Assets中选择：

| 文件名模式 | 用法 |
|---|---|
| `Embit-版本号-windows-x64-setup.exe` | 完整离线图形安装器，创建开始菜单入口与可选桌面快捷方式 |
| `Embit-版本号-windows-x64-bootstrap.exe` | 独立命令行安装器；支持官方在线固定版本和本地离线包，新机器无需先装Embit |
| `Embit-版本号-windows-x64-portable.zip` | 免安装，完整解压后运行；数据仍保存在独立用户数据根 |
| `SHA256SUMS.txt` | 对照下载文件的SHA-256 |
| `embit-release-版本号.json` | 查看来源提交、包身份、运行时、兼容性和签名信息 |
| `embit-release-版本号.sig` | 命令行安装器核验可信发布清单的签名；离线安装与JSON清单一起保存 |
| `INSTALL-版本号.md` | 与该版本一致的安装说明 |

“版本号”是说明用占位文字，不是当前实际文件名。下载时以Release Assets里真实名称为准；不要从第三方网盘或评论中的未知安装器代替官方资产。

下载后用PowerShell核对。例如，先把路径替换为实际文件：

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath 'C:\Downloads\实际安装包文件名.exe'
```

将输出Hash与同一Release的SHA256SUMS对应行逐字比较。大小写可忽略，任何字符不同都停止安装并重新下载。校验hash证明文件与清单一致；发布者身份还要看官方来源、清单信任及代码签名，不能把hash当成证书。

若Release说明已签名，可另查看文件属性的“数字签名”，或运行：

```powershell
Get-AuthenticodeSignature -LiteralPath 'C:\Downloads\实际安装包文件名.exe' |
    Select-Object Status, StatusMessage, SignerCertificate
```

发布者和签名状态必须与该Release说明相符。预览若明确未签名，Windows可能显示“未知发布者”或SmartScreen提示；这不等于已验证安全。不要关闭系统防护或执行不明“解除限制”脚本，先核实来源和维护者给出的版本说明。组织策略不允许时使用受支持的内部审批路径。

## 3. 安装器与便携版

**图形安装器和bootstrap均为单一安装入口。** 安装包内置Embit运行所需的Tauri/固定WebView2、Node/Pi与自包含Windows Host、机器协调组件及验证材料。用户无需先安装运行时、SDK或业务CLI，也不需要另开管理员终端执行预置命令。机器尚未预置时，用户启动安装器后由安装器展示机器变更范围，并通过Windows UAC请求一次受限的协调组件授权；仅签名的预置辅助进程以管理员权限运行，工作台、模型、工具和当前用户安装始终在原用户上下文中继续。授权完成后安装器自动返回并完成当前用户安装，不要求用户切换账户或重新启动安装流程。已预置机器不会重复请求授权。

若用户拒绝UAC、账户无法取得组织授权或组织策略禁止预置，安装器不留下半安装状态，并明确说明缺少的机器前提及操作ID。可由组织部署流程预置机器组件；普通用户无需自行下载、安装或修复产品运行依赖。驱动、WSL、编译器、Git、SDK、许可证和测量仪器属于可选任务能力，不阻止Embit安装、启动、打开工程或查看帮助。

交互式安装在确实需要机器组件时，必须先说明范围再请求UAC授权；不得静默提权，也不得要求用户自行执行命令或创建目录。无TTY安装不得弹出UAC或等待隐藏输入，必须返回明确的管理员授权错误且不留下半安装状态。已有组件损坏或身份不符时，安装器保留原记录并提供同一安装流程可继续使用的受控修复入口，不能删除占用记录重新来过。此一键流程目前仍待交付。

完整离线`setup.exe`应在下载并核对来源后，仅带这一个文件到断网机器即可使用：它内置全部应用内容、运行依赖、最小机器预置组件及各自内容清单/可信签名。机器已预置时直接完成当前用户安装；尚未预置时，同一安装流程在用户明确授权后运行受限管理员辅助进程，随后自动继续当前用户安装。不能要求用户另行下载依赖或再次运行安装器。上述过程不需要联网寻找外层Release JSON，也不要求旁边放置其他文件。外层Release清单用于核对最终下载文件；安装器内部用签名验证携带的内容。内部签名或文件校验失败时应停止，不能通过断网或缺外层清单跳过验证。此承诺需要真实单文件断网演练通过，目前仍待交付。

默认应用程序目录为 `%LOCALAPPDATA%\Programs\Embit`，默认用户数据为 `%LOCALAPPDATA%\Embit`。只有机器协调组件使用受保护的固定ProgramData位置，不把用户应用、工程或模型移到那里。程序和数据分开，更新程序不能覆盖用户工程。可选CLI加入用户PATH时，安装器应明确显示该选择；不选也能从包目录运行CLI。准确按钮名称由发行前真实安装验收补齐。

图形安装器交付时应依次显示版本/来源、路径/选项、检查与计划、实际进度、结果。新安装默认不加用户PATH、不创建桌面快捷方式，开始菜单入口默认创建；用户可明确调整。计划页应列空间、数据保留与占用问题，返回修改不丢输入；安装失败提供错误码、操作ID和下一步。安装已提交、等待任务排空、需要重启和失败必须分别显示，不能看到进度100%就认定成功。取消可能需要等待当前提交完成，关闭窗口不等于后台已停止；安装器不会自动重启电脑、强杀其他任务或创建模型请求。

GUI帮助应能离线打开包内同版`docs/INSTALL.md`对应内容，Release提供`INSTALL-版本号.md`。键盘操作、中文输入、高DPI和错误恢复也属于发行验收；本页现在没有伪造完成截图，正式发行必须补上实际按钮与截图。

便携版目标流程：解压到独立、可访问目录，保留全部配套文件，运行包内 `Embit.exe`；不要把EXE单独复制出来。便携版无需安装应用，但不免除机器前提。新电脑尚未预置时，便携程序提供同包setup/bootstrap的一键准备入口，按前述范围显示并请求受限UAC授权，完成机器组件后返回便携启动；用户无需自行安装运行依赖。拒绝授权或组织策略限制时只提供明确受阻诊断/帮助。便携版不意味着凭据可以直接跨机器复制，也不默认把用户资料保存在U盘。与安装版使用同一数据根时会绑定同一个后台所有者，不应启动两套互相竞争的数据写者。

新Embit包应带齐运行所需Tauri/固定WebView2、Node/Pi与自包含Windows Host，普通用户无需预装Node、Pi、.NET SDK或业务CLI。编译器、Git、额外SDK、商业许可证、调试探针驱动、WSL/Linux执行器和测量仪器只影响对应的可选任务能力；缺少它们仍应能完成安装、打开工作台、查看帮助和打开工程，产品应清楚显示哪些能力可用。

### 3.1 命令行安装器（待交付）

独立文件名为`Embit-版本号-windows-x64-bootstrap.exe`。它负责当前用户安装、升级、修复和卸载，也在同一安装事务中协调受限的机器服务预置/升级；无需先运行工作台，也无需先安装`embit`业务CLI、Node、.NET或PowerShell 7。交互启动时，必要的机器变更通过可见的Windows UAC授权完成；无TTY模式不弹窗，须使用组织提供的管理员执行上下文或返回明确受阻结果。首发只支持经Release声明的Windows x64版本，可从Windows PowerShell 5.1、cmd和无TTY脚本启动EXE，不要求修改PowerShell执行策略。macOS/Linux安装命令尚未承诺交付。

先从第2节的官方Release下载并保存bootstrap，核对同一版本清单/hash及真实签名状态后再运行。不要把网上脚本直接通过`irm | iex`或其他管道执行；不要用不明“免校验”参数。正式受信命令行安装需要有效的发布清单签名；只有文件hash但未建立信任时，不应把自动安装当作可用能力。

**下面所有命令均是待交付接口，现在没有对应公开安装器，不能直接执行。** 将路径和`<版本号>`替换为实际Release值；`<实际预览ID>`等值只能从本次真实计划取得，不使用教程中的固定摘要。

先查看帮助与安装器版本，这两条不联网、不创建用户数据目录：

```powershell
$installerPath = '.\Embit-<版本号>-windows-x64-bootstrap.exe'
& $installerPath --help
& $installerPath --version
```

首次`--help`、`--version`及查询不存在的操作ID都不应初始化安装目录、产品数据根或安装元数据，也不会安装/启动产品后台。查不到操作会给明确错误，不会为回答状态先创建一个空工作台。

下面的安装命令由bootstrap统一处理产品安装、必需运行依赖和机器协调组件。正常用户不直接调用`authority`管理命令，不需要手工准备机器服务。bootstrap会先预览需要的机器变更，在用户明确同意后通过受限管理员辅助进程执行同源的`authority plan/apply/status/resume/repair`事务，再回到原用户上下文继续产品安装。普通产品升级不会隐式替换机器服务；确需服务协议升级时由同一安装流程展示独立授权范围，并在同一OperationId上恢复中断事务。组织管理员可通过受支持部署接口预先配置机器服务，无TTY部署须由组织明确提供管理员执行上下文。

在线安装先生成计划。`official`只指本仓库受信发行渠道，版本必须明确；此步骤读取来源与条件，不执行安装、不停后台任务：

```powershell
& $installerPath plan install --source official --target-version '<版本号>' --scope current-user --install-dir "$env:LOCALAPPDATA\Programs\Embit" --data-dir "$env:LOCALAPPDATA\Embit" --add-user-path false --desktop-shortcut false --json --progress none
if ($LASTEXITCODE -ne 0) { throw '安装计划未就绪，请按错误信息处理' }
```

阅读输出中的目标版本、程序/数据位置、来源、空间与保留范围。需要改变PATH或桌面快捷方式时，在plan阶段明确改为true，再核对新预览。确认范围后，以本次返回的预览ID和摘要执行；不加无人值守选项时，安装器应在终端再次显示范围并确认：

```powershell
& $installerPath apply --preview-id '<实际预览ID>' --preview-digest '<实际摘要>' --operation-id '<本次唯一ID>'
```

plan可在固定的`%LOCALAPPDATA%\Embit.Control\install-v1\`保存当前用户的有限预览与查找信息，供关窗、重开或重启后继续；该目录与选中的产品数据位置分开。plan不会创建目标程序/数据目录、预置机器服务或启动产品后台。固定位置检查确认机器协调服务尚未预置时，预览标记expectedAbsent，setup/bootstrap/portable的首次交互式apply在同一安装操作中展示机器计划、请求一次UAC授权，由受限helper预置后自动继续原用户安装或启动；不要求用户再找安装器或自行准备依赖。已安装应用若被直接启动且发现服务缺失，打开随包同版bootstrap继续这一流程，完成后返回本次启动。服务/目录/记录存在但身份、ACL、协议或权限不可核实时，预览保持受阻并提供同流程受控修复/诊断，不能创建私有authority；无TTY且未提供组织管理员执行上下文时不弹UAC、不产生安装变更。选择其他数据盘时仍使用同一安装记录定位原预览，不必改回默认路径。预览在有效期内且目标未变才可apply；只有明确执行后，安装服务才持久登记本次操作并开始创建目标。

不要删除上述元数据“重置安装”。未完成操作可能仍需其中的定位引用；元数据损坏、权限变化或找不到原记录时，应按诊断恢复，不重新猜目录或重复安装。GUI与CLI必须查询同一安装状态，不能因目标目录还没出现就认定安装从未开始。

自动化环境必须显式接受已核对的预览；无TTY时缺确认会直接失败，不弹出安装窗口或等待隐藏输入：

```powershell
& $installerPath apply --preview-id '<实际预览ID>' --preview-digest '<实际摘要>' --operation-id '<本次唯一ID>' --non-interactive --accept-plan --json --progress json
$installExitCode = $LASTEXITCODE
```

`--accept-plan`只接受这份计划，不授权删除数据、管理员提权、强杀占用或重启。计划过期、目标包/目录/配置变化时须重新plan；不能绕过检查继续。保存`operation-id`与返回状态，不要因为命令超时就生成新ID反复安装。

命令行离线安装先在可联网机器保存同一Release的bootstrap、portable ZIP、release JSON和SIG，核对后完整搬到目标机。bootstrap在同一安装事务中处理必需运行依赖和机器组件，无需用户另行安装Node/.NET或执行预置命令；离线入口不会联网补文件。这与前述单文件GUI setup是不同的下载组合，不能只拿ZIP或省略CLI要求的清单。创建计划的命令为：

```powershell
& $installerPath plan install --source offline --package '.\Embit-<版本号>-windows-x64-portable.zip' --manifest '.\embit-release-<版本号>.json' --manifest-signature '.\embit-release-<版本号>.sig' --scope current-user --install-dir "$env:LOCALAPPDATA\Programs\Embit" --data-dir "$env:LOCALAPPDATA\Embit" --add-user-path false --desktop-shortcut false --json --progress none
```

再按同样步骤审核并apply。版本、架构、签名或hash不一致时停止，不混合其他Release文件。在线模式的网络/代理问题可检查受支持的网络配置或改用完整离线包，不把代理密码写进命令参数。

查询、取消和继续原操作：

```powershell
& $installerPath status --operation-id '<同一操作ID>' --json --progress none
& $installerPath cancel --operation-id '<同一操作ID>' --json --progress none
& $installerPath resume --operation-id '<同一操作ID>' --json --progress json
```

三条展示各自用法，**不要无条件连续执行**。收到取消请求不代表已经取消；Ctrl+C也会请求取消并输出原操作ID。结果未知时先status，resume只核对/继续已知安全阶段，不重复未知迁移。断电、重启、更换终端或使用非默认数据根后，仍用同一操作ID查询；不要换ID重做安装。原服务尚未装好时，随安装器提供的恢复入口也必须能核对原记录；无法证明结果则明确待恢复，不假报成功。默认apply/resume最多等待900秒，可用`--wait-timeout 1`至`3600`调整；等待超时不自动停止后台操作。GUI重开和CLI查询应显示同一任务。

`--json`把唯一最终JSON对象写到stdout，进度/诊断写stderr；`--progress json`让stderr进度逐行JSON，`none`关闭进度。脚本解析`resultKind/state/exitCode`，不能只匹配中文“成功”。plan完成、取得status或取消请求已收取不代表程序已安装；apply只有安装提交完成才返回0。

| 退出码 | 需要处理的情况 |
|---|---|
| `0` | 当前命令完成；结合resultKind/state确认是计划、查询还是安装提交 |
| `2 / 3` | 参数错误，或缺确认/预览失效；看帮助或重新计划 |
| `10 / 11` | 系统、架构、安装范围不支持，或Windows管理员授权/组织部署策略阻止机器组件；查看错误中的操作ID并由组织部署流程处理，安装器不要求用户手工安装依赖 |
| `12` | 任务/目录占用或另一安装操作正在处理，先查询原操作 |
| `13 / 14` | 来源/签名/hash不可信，或下载/网络失败 |
| `15 / 16` | 磁盘/路径/权限问题，或schema/备份/迁移条件不满足 |
| `17` | 已确认取消 |
| `18 / 19` | 结果未知需恢复，或已知失败；保留操作ID与诊断 |
| `20` | 等待超时但操作仍在进行，继续status，不重复安装 |
| `3010` | 已确认需要重启；查看是否已提交和恢复步骤，不视为全部完成，程序不会自动重启 |

详细字段与退出码权威见[发行规格§3.2](superpowers/specs/2026-12-05-github-distribution.md#32-命令行安装器独立交付与操作契约)。实际Release的`--help`和手册须一致；有差异时按该版本问题反馈处理，不猜参数。

### 3.2 命令行升级、修复与卸载（待交付）

升级和修复同样先plan再apply：在线使用`plan upgrade`或`plan repair`加`--source official --target-version '<目标版本>'`，离线使用对应动作加前述package/manifest/signature参数，并显式绑定实际安装/数据目录。升级未改PATH/快捷方式时保留现值；repair只修受管程序文件与注册，不重置模型或删除项目。

Coordinator机器服务版本独立于每用户产品payload。若新版本需要更新服务协议，bootstrap在同一升级流程中预览独立的service-upgrade计划和影响范围，并通过受限的管理员辅助进程执行；普通产品升级和`repair`不会替换机器服务。服务升级受阻或中断时，bootstrap按原OperationId及计划摘要查询并恢复原事务，不能要求用户手工调用`authority resume`、删除机器记录或重建authority。

卸载计划无需联网和下载新包，例如：

```powershell
& $installerPath plan uninstall --scope current-user --install-dir "$env:LOCALAPPDATA\Programs\Embit" --data-dir "$env:LOCALAPPDATA\Embit" --json --progress none
```

核对本次返回的卸载范围后，再用其preview-id/digest和唯一operation-id执行apply；无人值守同样必须`--non-interactive --accept-plan`。卸载保留数据根、项目、备份及凭据引用，仅移除已确认属于本产品的安装内容；没有一键purge或强杀任务参数。程序目录包含数据、活动任务未排空或身份不明时，先解决具体冲突，不能用“强制”跳过。

Windows“已安装的应用”中的 Embit 卸载项会打开本产品受信维护入口，读取已登记安装ID并显示同一份卸载预览，不直接递归删除目录。安装目录部分移除后若操作中断，使用原卸载入口或同版bootstrap按原operation-id查询/继续，不能重装或换ID覆盖现场。便携版在应用菜单中选择“停止并移除本应用”，由随包bootstrap验证PackageManifest并移除产品文件；工程、备份、扩展和未知文件留在原目录，目录非空时只说明剩余内容，不整目录删除。不要在工作台仍运行时从资源管理器直接删除便携目录。

## 4. 第一次打开与模型配置

首次打开先查看版本和数据位置，再选择新建工作区、预览旧启动器工作区迁移或恢复 Embit 备份。旧启动器工作区位于 `%LOCALAPPDATA%\AgentLauncher` 时，先核对迁移预览，再按所列范围操作。New API 和 CCS 的配置及外部客户端绑定保留在原处。

模型配置目标步骤：

1. 在模型设置创建直连草稿，选择本版本提供的协议适配器，填写基础地址、模型 ID 和凭据引用。按所选协议填写基础地址。API 密钥通过凭据输入框保存。如需 HTTP/SOCKS 出站连接，在连接设置中填写地址。用户管理的服务可通过其兼容 API 地址接入。
2. 保存草稿并检查本地格式，再选择联网探测阶段和调用费用上限。列模型、文本、工具调用、流式、取消、图像和向量嵌入分别显示探测结果。
3. 核对探测结果后发布同一配置，按需绑定默认、项目和角色。为主 Agent、worker、reviewer、retriever 和 embedding 选择可用模型及预算。用公开示例任务核对实际模型、参数、流式结果和取消行为，再用于真实项目。

没有账号、离线或暂不希望付费时，可以先浏览工程、查看命令帮助和编辑配置草稿。工作台不应强制模型登录才能进入UI。详细参数、继承与能力说明见[模型配置规格](superpowers/specs/2026-12-05-model-configuration.md)；它描述待实现能力，实际按钮以对应发行版手册为准。

### 4.1 纯终端首次使用（待交付）

不打开图形工作台也应完成首次配置及Agent任务。安装/完整解压后在真实包目录运行`.\embit.cmd --help`、`.\embit.cmd --version`和`.\embit.cmd doctor`；它们使用同包固定Node/Pi/Host，无需用户另装Node、.NET SDK或全局Pi。未选择加入PATH也能这样使用；选择加入后可在其他目录调用`embit`。

运行`.\embit.cmd setup`按终端向导选择数据根/工作区、协议/endpoint/model与预算，隐藏输入凭据，检查草稿并显式选择联网探测后发布/绑定。无账号或断网可跳过联网阶段保留草稿，继续帮助和本地工程画像；不能标为模型健康。首次工作区及配置写入需展示原服务预览并确认，不要求用户手写内部JSON/ID/digest。已有配置不重置、不导入全局Pi凭据。

接着通过`project list`或`project inspect --path`发现工程，未登记时按提示预览并确认project.open；回执给出实际workspaceId/projectId。用`agent run`进入多轮终端，或通过UTF-8文本文件发起单次任务，再用返回operationId查询/取消；`agent sessions`列出可恢复会话。完整可替换模板、stdin/文件区别、JSON/退出码与恢复见[命令手册§5–8](CHIPDECK-COMMANDS.md#7-从下载到第一次终端任务)。源码开发和最终用户下载的路径分别按[发行专项§5.1](superpowers/specs/2026-12-05-github-distribution.md#51-开源agent式仓库与源码到发行的交付链)验收。

无人值守不得等待GUI/隐藏输入。首配非秘密JSON与已有CredentialRef可由`setup --input-file`提供，新秘密仅由显式`--credential-stdin`的独占stdin输入；不得在argv/普通JSON/日志放密钥。输入模板由同版help提供，预览/批准仍按原服务逐动作执行；业务CLI不弹UAC，缺机器组件回同版bootstrap安装流程。上述均为交付要求，需由最终包在PowerShell 5.1/cmd/重定向环境实际验证，不能把说明或开发源码当成已可开箱使用。

## 5. 第一个工程与硬件

先选择一个可分享的示例工程或自己的隔离副本，核对芯片完整型号、板卡修订、SDK和工具链。第一步只做识别与文件浏览；缺依赖时查看说明和安装计划，再决定是否下载或安装。

先运行构建并检查本次产物/诊断，再按需要仿真、调试、烧录或测量。板卡、探针、串口和仪器必须显式绑定，不能默认选第一个设备。烧录、擦除、复位、改变供电或总线刺激要查看目标与作用范围；编译成功不证明板上运行已验证，仿真也不代替实板时序和电气测量。

当前没有已验收Embit包，因此本页不提供虚构的“点击后必定成功”示例截图。S16发布前必须把一个真实无板示例和实际受支持硬件组合的步骤/结果链接加入Release。

## 6. 升级、工作区迁移与回退

升级前查看新版本的schema兼容和迁移说明，确认备份位置与可恢复范围。应用内备份必须显示已完成且通过校验；直接复制正在写入的数据目录不等于一致备份。备份默认不含所有外部源码、登录令牌或可复用执行授权，重要项目源码请按自己的版本管理/备份流程保留。

退出前查看后台任务。关闭窗口可能只是隐藏到托盘；选择明确的停止并退出，等待本产品的任务和写者确认结束。结果未知的烧录/部署/远端任务先核对，不为升级强杀进程或重复执行。新安装器应检查这些状态，不能直接覆盖运行中程序。

升级到新版本后核对版本、数据根、项目、会话、记忆与直连模型配置，先用无副作用任务验证。工作区导入、旧启动器 Host 接入或备份恢复从预览开始，在隔离目录验证并确认具体目标后再执行。预览标明跳过的旧网关、CCS 配置和原值位置。

普通用户产品升级不能直接改写`Embit.Coordinator.v1`的SCM配置或机器payload。若兼容检查要求更新Coordinator，bootstrap在同一升级流程中展示service-upgrade计划并请求一次受限UAC授权，完成受控交接后自动继续原用户升级；升级失败时保留旧服务、authority身份和claims。对应安装器能力尚未在发行版提供时，保持旧产品激活版本并报告受阻，不要求用户手工运行`authority`命令或覆盖服务文件。

回退程序和回退数据是两件事。旧程序不能读新schema时，不能强行启动、删除版本字段或清空数据；应保留新根，用匹配备份恢复到隔离根再核对。升级后的新会话与文件要另行保留，恢复旧备份可能不包含它们。换电脑或Windows用户后，旧DPAPI凭据可能无法解密，需要重新绑定账号。

## 7. 卸载和保留资料

安装版从Windows“已安装的应用”启动受管卸载，便携版从应用菜单选择“停止并移除本应用”。两者先排空本产品任务，再按同一UninstallPlan核验并移除受管程序文件和自身OS入口。卸载提交前保留恢复入口；遇到中断使用原operation-id查询或继续。便携目录中的工程、worktree、备份或未知文件均不得因整目录递归删除而丢失，目录留下非产品内容时由用户按预览查看，不自动清空。

默认保留独立数据目录、备份、用户项目/worktree、凭据引用及用户/项目scope扩展数据。卸载撤销当前安装的扩展执行绑定，最后一个共享该数据根的安装移除后扩展停用。重装时重新核对来源、版本和权限。完成页列出保留数据、机器服务及最小维护入口的位置。维护入口与所需运行时随包提供，可在应用移除后离线查询或清除数据，无需手工安装依赖。维护文件可在所有操作结算后从同版bootstrap按清单移除。

首次文件删除前取消卸载可恢复本安装准入；已有文件移除时会显示待恢复和残留范围，按原操作继续。便携目录已被外部删除时，可用同版bootstrap按原installation-id核对并结算安装登记，目录缺失本身不代表卸载成功。

### 显式清除本机 Embit 数据

卸载本身不清除数据。工作台可用时，从设置的数据管理页创建DataErasePlan；工作台已卸载或无法启动时，可保存同版官方bootstrap，从维护入口对精确数据根创建同一计划。首版计划清除所选根的全部受管数据，按数据域显示物理路径、扩展/凭据项和预计容量，并列出保留的用户工程、备份、未知文件、其他用户数据及机器Coordinator。共享凭据只解除本根引用。核对完整清单后，在交互终端或设置页再次确认不可逆范围，沿原operation-id apply。无TTY、目录身份变化、活动/未知任务或未完成恢复时拒绝擦除。分项中断沿原操作恢复，不会把删除范围扩展到后来出现的文件。

命令行计划只预览，不删除：

```powershell
& $installerPath plan erase-data --scope current-user --data-root "$env:LOCALAPPDATA\Embit" --json --progress none
```

审核实际预览后，在有TTY的同一维护入口按提示确认并apply。此操作不是卸载选项，也没有`uninstall --purge`。本机擦除不删除外部备份、版本库或云端副本，也不承诺SSD或备份介质的取证级安全擦除。

普通卸载保留公共Coordinator服务与预置记录。管理员如需完全退役机器组件，须用发行包提供的受信维护入口执行独立全机盘点。活动或unknown claim、运行任务、任一SID/根无法核验时阻止退役。退役不删除各用户数据，服务和payload移除后保留受保护retirement tombstone，阻止静默重建空authority。已完成擦除的数据根凭原回执核对，无需重建空目录。未来安装由同一维护流程展示重新预置计划，请求必要的管理员授权，并由各原用户重新绑定保留的数据根。

需要彻底清除资料时，先导出所需内容，再使用明确的数据清理流程核对实际路径和影响。不要通过删除未知账本/快照强迫应用重启，也不要把“卸载程序”当成“第三方已经收到的资料也被删除”。误把数据根放在安装目录时，应先做受控迁移，避免整目录删除。

## 8. 常见问题

| 现象 | 处理方式 |
|---|---|
| Releases没有Assets或只看到Source code | 当前可能还没有发行包；不要把源码ZIP当程序。旧预览按第1节或等待正式发布 |
| Actions附件过期/无权限 | 登录并确认run和保留期；附件不可得时从源码构建，不猜下载URL |
| SHA-256不一致、缺DLL或Host | 停止启动，完整重下同一版本；不要混搭其他版本文件 |
| 旧预览提示缺.NET | 安装.NET 8 Desktop Runtime x64；它与未来Embit自包含Host不同 |
| 未签名、未知发布者或组织拦截 | 对照官方Release签名说明和hash，按组织政策处理；不要关闭防护 |
| MachineProvisioningRequired、电脑未准备好 | 使用安装器内受控管理员授权继续同一安装流程；若UAC被拒绝或组织策略限制，交由组织部署流程处理。不要手动安装依赖、创建目录或修改ACL |
| 机器组件存在但身份不符、服务未就绪或恢复待核对 | 保留原记录及操作ID，用只读诊断核对；由setup/bootstrap启动同一受控repair入口，展示修复范围并在需要时请求受限UAC授权；用户不手工执行authority repair，不删除旧claim或重新建立空authority |
| 数据根无写权限或未来schema | 保留原根，用诊断/选择其他合法根/匹配版本恢复；不要清空配置 |
| 模型401/403 | 核对来源、凭据绑定与账号权限；不要把密钥发到问题单 |
| 模型429/预算耗尽 | 查看提供方限额和本地预算，等待或明确调整；不自动换账号重发未知请求 |
| 基础探测成功但工具/图像失败 | 查看该协议/模型对应能力和错误，分别测试；不能仅凭连接成功判断支持 |
| 更新提示任务占用、远端结果未知 | 在任务页按原操作查询/取消并核对结果，等待允许切换；不删除占用记录 |
| 首次安装中断，数据目录还没出现 | 用原操作ID查询/恢复；目录未出现不等于操作没登记，不删除安装元数据后重做 |
| 离线setup提示内部签名或内容损坏 | 保留错误码，重新核对同版本下载文件；不联网补未知内容或跳过验证 |
| 换机器后凭据打不开 | 重新绑定原账号，保留无法解密记录；不要用空密钥覆盖 |
| 没有硬件仍要试用 | 使用离线浏览/构建或已支持仿真；具体工具链另按依赖计划安装 |

反馈时提供版本/来源提交、安装器或ZIP类型、Windows版本与架构、失败阶段、错误码和脱敏诊断。不要上传整个数据根、API密钥、登录文件、私有源码或完整聊天。问题入口：[GitHub Issues](https://github.com/zhuguang-ZFG/agent-launcher/issues)。

详细发行要求与验收责任见[GitHub发行规格](superpowers/specs/2026-12-05-github-distribution.md)。本轮只写入安装文档，没有发布安装包或执行真实安装、升级与迁移。
