# ChipDeck v1 协议实现

本页描述F04实现。执行状态以[HANDOFF](../AGENT-PLATFORM-HANDOFF.md)为准；协议样本通过不代表Host进程、模型、终端或硬件已经接入。

TypeScript入口为`packages/contracts/src/index.ts`：`decodeContract(name, frame)`解码并验证原始帧；`validateContract(name, value)`验证内存对象；失败抛出带稳定`code`的`ContractError`。C#生产实现位于`src/AgentLauncher.Host/Protocol/`，由.NET10协议控制台独立执行同一批样本，不调用Node代替校验。

| 边界 | 固定规则 |
|---|---|
| 传输 | UTF-8，单帧最多1,048,576字节，嵌套最多64层；拒绝畸形UTF-8、重复键、非有限数、非法Unicode与尾随内容 |
| 身份 | UUID为小写连字符形式；SHA256为64位小写十六进制；revision/sequence/epoch使用安全整数，起始值以具名schema为准 |
| 时间 | UTC毫秒格式`YYYY-MM-DDTHH:mm:ss.sssZ`，实际日期须有效 |
| 控制信封 | `protocolVersion=1`、`negotiationDigest`、operation/workspace身份、name/payload；未知字段和未知major拒绝 |
| 错误 | `InvalidJson`、`DuplicateJsonKey`、`FrameTooLarge`、`FrameTooDeep`、`InvalidContract`、`UnsupportedProtocolVersion`、`UnknownContract`、`InvalidSchema`；诊断走stderr，错误帧零派发 |
| 并发 | 每连接最多32条待答控制请求；达到上限拒绝，答复/失败后释放该传输名额；它不是活动Agent或操作终态计数 |
| 泛型正文 | 信封payload/回执result可携带领域JSON；执行前必须按已登记具名合同再验证，并核授权/实际资源，通用外壳通过不授予执行权 |

`packages/contracts/schemas/*.json`保存严格schema。采用有界JSON Schema子集：type/const/enum/properties/required/additionalProperties/items、数值/长度边界、pattern/format、oneOf/allOf/not及本地`#/$defs/Name`引用。未知关键字、重复定义、缺引用与循环引用拒绝。所有控制对象闭合；只有明确声明的参数/动作映射允许带类型的字典，不能借metadata接收未知执行选项。

会话的连接状态与权威运行phase分开。accepted不结案；工具settled只更新其operation；interrupted留在currentOperations，已确认succeeded/failed/cancelled才进入terminalReceipts。只有更高revision的ready/state改变phase或建立新attempt，旧attempt与重复事件不能覆盖当前状态。

接收器分别维护接收cursor和业务快照cursor。旧attempt或重复eventId可推进连续接收位置，但不更新业务投影；缺序列返回EventGap、换epoch/stream返回StreamReset，未知事件要求重新取快照。eventId去重有上限；耗尽或旧水位分页未加载时返回CursorExpired，不给旧page引用改水位。重新安装快照不得倒退revision/同代接收位置。实际分页读取、持久化与断线重连由F07实现。

`input-invalidated`按会话通知输入投影变化，payload为revision/admissionEpoch；无operationId/attemptId。接收器立即resyncing，保留最低水位/版本并要求新快照，期间新输入不可用、原草稿保留；不能因phase事件或迟到accepted重新开放。输入变化的真实原子发布由F07/S10实现，F04验证双端通知与旧快照拒绝。

输入投影含inputCapabilities、inputAccepting、admissionEpoch、inputEntries与submissions。P1仅immediate，queue/steer类型存在不表示可用；草稿仅在session/draftId/revision/content摘要全部匹配时清除。终端target固定root/restoreGeneration/terminalGeneration/processClaim，writer lease/序号/resize revision独立核对；partial/unknown写入不能当成命令成功或自动补发。

TerminalSnapshot必填lastInputSequence/resizeRevision/inputFrozen。计数按完整target持续，换writer lease不清零；移交推进lease epoch并返回同一水位的完整快照，下一写入用lastInputSequence+1，resize高于当前revision。换lease保留未知输入冻结；实际PTY和移交持久化在F06/F07验证。

`TerminalWriterTransferRequest{target,expectedWriterLeaseId,expectedWriterLeaseEpoch,nextWriterLease}`核完整target、旧lease与严格递增一次的epoch。`reserveTerminalWrite(state,clientId,operationId,request)`占号并保存原target/lease/operation/sequence/digest/length；随后`recordTerminalWrite(state,settlement)`按该预留身份结算，不能再次要求序号+1。移交后原预留仍可结算，pending写入拒绝新输入，partial/unknown继续冻结。安装会话快照持续禁止admissionEpoch回退，同revision/cursor的矛盾输入投影即使在resync水位清除后也拒绝。

摘要使用RFC8785/JCS规范字节：对象属性按UTF-16序、数组保留顺序、字符串不做Unicode归一化，有限IEEE754数按ECMAScript输出，负零为0。`canonical-vectors.json`同时供TS/C#执行。intentDigest/requestDigest覆盖字段、批准消费和持久化仍由F05负责。

测试通过公开入口`powershell -NoProfile -File scripts/test-platform.ps1 -Suite contracts -GateScope development -ArtifactDirectory <新artifacts目录>`运行。该入口先编译TS与独立C#，再运行明确登记的九份TS测试及Host原始报文/状态场景；零测试、缺样本或跳过不算通过。精确命令/退出码/计数和本次源码/夹具摘要落在该目录。SDK按`runtime/dotnet-host.json`固定，用`scripts/prepare-dotnet-host.ps1`从已核验官方ZIP安装到独立目录；不依赖全局.NET10或修改旧项目框架。
