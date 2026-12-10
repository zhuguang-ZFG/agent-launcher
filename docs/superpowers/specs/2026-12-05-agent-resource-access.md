# Embit：Agent资源访问、串口/网口流与Wi-Fi

日期：2026-12-05。状态：待实现规格。用户明确要求模型能使用串口流、网口和Wi-Fi；本文件细化现有E10/设备服务及各领域适配器，不把列出资源名称当成已支持。沿[公共契约](2026-12-05-agent-platform-contracts.md)、[命令系统](2026-12-05-commands-build-simulation-performance.md)与原HostAuthority/DeviceLease/OperationJournal执行，不新增独立设备所有者或网络代理。

## 1. 范围与资源目录

“给模型权限”指向当前Agent暴露具名工具及具体资源范围，实际句柄、socket、凭据和执行权由Host/对应服务持有。模型不能凭设备输出里的命令取得新权限。现有用户授权覆盖时自动继续；查看已登记能力/状态不打开端口、主动扫描、发包或读取凭据。

| 资源族 | 必须表达的能力 | 所有者与交付位置 |
|---|---|---|
| 文件/源码/工作树/构建目录 | 限域读取、Diff/原子修改、构建输入及产物；保留用户未提交内容 | E01–E07/E21，原Document/Build服务 |
| 进程/终端/工具链 | 结构化argv、受管进程树、输出、取消；终端文本不作协议 | F06/F07/F12；具体构建适配E03–E06 |
| 串口/UART/USB-CDC | 监视/捕获、二进制/文本收发、波特率/控制线、让位恢复 | E10-A，本文§2–5 |
| 虚拟串口对与通信桥 | 创建/核对/移除OS可枚举端口对、逐方向监控；显式桥接真实串口或TCP | E10-A增量，本文§5.1；原DeviceService/Host，非第三方skill前置 |
| 以太网/TCP/UDP | 指定网卡和目标，连接/接收/发送、绑定/监听分权、有界请求与流 | E10-B，本文§2–5；设备控制协议复用领域adapter |
| Wi-Fi | 主机网卡状态/扫描/显式连接、无线链路上的TCP/UDP、目标板Wi-Fi配置和诊断 | E10-C；目标固件协议对接E18–E20，本文§6 |
| SWD/JTAG/GDB/DAP/RTT/SWO | 烧录、调试、追踪、寄存器/内存；读清/FIFO/复位影响分别标注 | E11/E12/E20，原Debug服务/lease |
| I²C/SPI/UART解码、GPIO/时钟/PWM | 被动采集与主动刺激分离，电平/频率/地址/引脚/接线有界 | E13/E14，原Measurement服务；原始总线访问须适配器实际声明 |
| 示波器/逻辑分析仪/万用表/电源/电子负载 | 发现、校准、采集、触发、停止；输出电压/电流/功率限制和失联行为 | E13/E14/E16，SCPI/VISA/USB/LAN仅为传输，不能据传输推定设备支持 |
| MCU/RTOS/Linux目标及远端构建机 | 固件/boot身份、SSH任务、受控文件传输、容器/WSL/远端执行与取消 | E18–E20，原remote runner；SFTP不另起不受控文件入口 |
| 模型直连凭据、MCP/Skills/插件、知识/记忆 | 能力、版本、作用域、费用与撤权分别核对 | S01/S02/S04–S10/S17/S18。模型 Egress 与设备网络授权各自核验 |
| CAN/CAN-FD/LIN、RS-485/Modbus、USB-HID/原始USB、BLE | 适合后续适配；须设备/驱动/协议版本、速率/地址/总线仲裁及收发语义 | **候选适配器**：本轮登记可扩展边界，未承诺所有厂商/协议。USB-CDC已在串口范围；Wi-Fi不自动包含BLE |
| SD/eMMC/NAND/NOR、固件/磁盘镜像、启动/恢复介质 | 文件级镜像查看、分区/校验与受控烧录应区别；原始块写、OTP/eFuse/密钥区域不可用普通文件写覆盖 | 现有固件Artifact归E11；量产/全盘/安全启动专用能力仍为复审中的待定范围，不从“Flash支持”推定已交付 |

候选资源可共享统一目录/lease/流，但只有有真实adapter及行为证据的能力才注册为可执行。默认不因发现USB/Wi-Fi设备而安装驱动、提升权限、抓取无线流量或打开监听；不隐藏缺依赖原因。

## 2. 唯一访问入口与类型

扩展E10既有`devices/`、`serial/`服务为DeviceService的具名公开面；串口旧入口成为同一服务适配，禁止复制执行器。F04仅定义公共引用；E10创建具体DTO/Schema和实现。所有会改变设备/连接/采集状态的方法使用原CommandEnvelope并返回OperationReceipt。

| 方法 | 输入/输出要点 |
|---|---|
| listResources / inspectResource | 当前授权内的登记/OS缓存元数据、能力、权限、占用；零连接/主动扫描/秘密读取 |
| previewAccess | ResourceAccessRequest→冻结ResourceAccessPlan；不打开端口/发包，指出需补的真实身份/能力 |
| open / capture / send / reconfigure / close | 执行原计划，输出原OperationId、精确connectionRef/captureRef和实际回执；send只能引用有界冻结payload；close只控制调用者拥有的原连接操作 |
| readStream / subscribeStream / unsubscribeStream / exportStream | 当前读权、明确captureRef与cursor；subscribe返回调用者所属subscriptionRef，unsubscribe只移除该订阅；分页/有界订阅，原始字节Artifact引用与gap可见 |
| stopCapture | captureRef、原captureOperationId及原claim，复用公共取消/收尾入口；只有拥有者或明确受托控制者可停止，订阅者身份不产生停止权 |
| inspectNetwork / previewNetworkChange / applyNetworkChange | 主机Wi-Fi/LAN的单独配置入口；不复用send授权或修改模型代理配置 |
| status / cancel | 仅定位原operation/connection/claim；status可按listenerRef分页恢复其已持久子连接及观察水位，原事件流发布接受/关闭事件；取消独立于模型流和数据背压，未知不换ID重发 |

`ResourceAccessRequest`包含版本、projectId/targetId（通用主机任务可为空）、资源引用和当前revision、action、期限/数据上限及调用者上下文；服务核对真实授权而非相信客户端自报scope。目标端点是判别联合：

- `serial`：Host登记的稳定deviceId及deviceGeneration、端口路径仅显示；baud/dataBits/parity/stopBits/flowControl、DTR/RTS初始和关闭行为；未知控制线行为不得声明被动打开。
- `tcp`：严格区分connect和listen计划。connect固定interfaceId/网络配置revision、主机名及已核对IP/port、TLS策略/证书或认证引用；listen固定interfaceId、本地bind地址/port、允许peer地址/端口范围、所需peer认证、maxConnections、maxAccepts、maxPendingAccepts、握手/空闲/总期限及childDrainPolicy，监听与peer范围单独批准。maxConnections包括已接收但仍验证/关闭中的socket；maxAccepts限制整个listener代际的接受总量，不因同peer重连重置。
- `udp`：interfaceId、local bind地址/port、允许remote地址/port、unicast/multicast/broadcast、最大datagram；组播join和广播发送是显式action，不从普通接收授权派生。

`ResourceAccessPlan`冻结规范化端点、对应DUT/fixture/固件预期（适用时）、hostEpoch、当前device/dut代际、lease-set、实际动作、副作用、payloadRef/digest/byteCount/编码或协议规则、连接/读写/空闲/总时限、最大字节/帧/速率/并发、onDisconnect和permissionEpoch。身份与占用前置条件按action判别：`virtual-create`的request/plan按§5.1引用provider/命名空间并冻结`expectedAbsent`，lease-set表达所需资源范围，不要求尚不存在的pairRef/generation、实际OS实例或已获claim；`virtual-remove`才冻结已有pair的精确身份/代际、OS实例及owner/claim。准入分配和实际结果另行持久，不回填冻结plan或改变其摘要。连接选择为判别联合：`{kind:"new-connection"}`只用于open，预览不要求尚不存在的connectionId/generation；服务在原open操作持久准入时分配连接身份并绑定claim，实际成功回执返回connectionRef（listen返回kind=tcp-listener）。`{kind:"existing-connection",connectionRef}`用于capture/send/reconfigure/close，必须匹配已有身份/代际与当前授权，不按resourceId或最近COM/socket补选。capture/send只接收数据连接引用；TCP必须是已验证且state=connected的tcp-socket，tcp-listener不能收发payload或创建字节capture。恢复同open OperationId查询原分配与回执，不重新生成连接；listener的每个accepted socket由下述子操作单独分配引用。没有实测身份的网络设备只能显示身份未认证，不能借IP/MAC/SSID认定是原DUT并复用写入批准。TCP/UDP是传输能力，不表示自动支持任意业务协议。

连接、捕获和消费者订阅分别由原DeviceService持久状态协调，引用及最低字段如下，类型落在原`device-resources.ts`，不新建流所有者或Journal：

```typescript
type ResourceConnectionRef = {
  connectionId: string; generation: number;
} & ({ kind: "serial" } | { kind: "tcp-listener" } | { kind: "tcp-socket" } | { kind: "udp" });
type ResourceListenerRef = Extract<ResourceConnectionRef, { kind: "tcp-listener" }>;
type ResourceDataConnectionRef = Exclude<ResourceConnectionRef, { kind: "tcp-listener" }>;
interface ResourceCaptureRef { captureId: string; generation: number; }
interface ResourceSubscriptionRef { subscriptionId: string; generation: number; }
interface ResourceConnectionBindingBase {
  resourceId: string; creationOperationId: string;
  ownerContextRef: ImmutableReference; claimRef: ImmutableReference;
}
interface NetworkEndpoint { interfaceId: string; address: string; port: number; }
type ResourceConnectionBinding = ResourceConnectionBindingBase & (
  | { kind: "serial"; ref: Extract<ResourceConnectionRef, { kind: "serial" }>; openOperationId: string }
  | { kind: "udp"; ref: Extract<ResourceConnectionRef, { kind: "udp" }>; openOperationId: string }
  | { kind: "tcp-listener"; ref: ResourceListenerRef; openOperationId: string;
      actualLocalEndpoint: NetworkEndpoint; acceptSequence: number;
      childDrainPolicy: { kind: "close-children" | "drain-then-close"; deadlineMs: number } }
  | { kind: "tcp-socket"; ref: Extract<ResourceConnectionRef, { kind: "tcp-socket" }>;
      origin: { kind: "connect"; openOperationId: string }
        | { kind: "accept"; acceptOperationId: string; listenerRef: ResourceListenerRef;
            listenerOpenOperationId: string; acceptSequence: number };
      actualLocalEndpoint: NetworkEndpoint; actualPeerEndpoint: NetworkEndpoint;
      peerValidationRef: ImmutableReference;
      state: "validating" | "connected" | "closing" | "closed" | "recovery-required" }
);
interface ResourceCaptureBinding {
  ref: ResourceCaptureRef; connectionRef: ResourceDataConnectionRef;
  captureOperationId: string; ownerContextRef: ImmutableReference;
}
interface ResourceSubscriptionBinding {
  ref: ResourceSubscriptionRef; captureRef: ResourceCaptureRef;
  subscribeOperationId: string; consumerContextRef: ImmutableReference;
  readGrantRef: ImmutableReference;
  cursor: { streamId: string; streamEpoch: string; sequence: number };
  expiresAt: string;
}
```

binding.kind必须等于ref.kind；creationOperationId对普通open等于openOperationId，对accepted socket等于acceptOperationId。每次accept在原listener/TaskRun准入域先持久预留独立acceptOperationId、connectionRef、ownerContextRef及子claim，再交给OS接受；返回后持久记录parent listenerRef、acceptSequence和实际local/peer endpoint，并复核peer范围、当前权限、接口代际及计划要求的TLS/协议身份，才转connected并对调用者发布。认证失败或超额socket仅关闭/核对，不交付应用数据；OS可能已完成TCP握手，不能把拒绝peer描述成零网络副作用。没有要求认证的计划仍记录“未认证”验证结果，不能假造DUT身份。同一peer同时连接、断开后重连或相同四元组复用均是独立子连接，不能覆盖旧ref、capture或发送回执；未重放数据前提下的自动接入也消耗原maxAccepts。

原DeviceService事件流的listener.accepted/connection.closed携带完整listenerRef、子connectionRef、acceptOperationId、owner/claim、实际端点和验证结果引用；acceptSequence在该listener代际内持久递增。status/inspect按listenerRef及同一快照水位返回可分页子连接清单与事件cursor，事件缺口后查询该清单，不能依赖调用者当时在线接收事件。恢复只对原来的子操作查账；进程崩溃后不能用新socket顶替原来的子连接。accepted子连接继承listener所属TaskRun和所有者，读者仅可订阅；E10-B不提供隐式子连接所有权转移。

owner/consumer及grant引用由已鉴权会话/TaskRun上下文和当前权限解析，模型不能填写另一个调用者ID冒领。三个ID各自稳定，generation标识其实际生命周期；重新打开、重启捕获或重新建立消费者实例由服务产生新代际，旧引用不能跟随当前指针控制新对象。capture绑定一个确切连接代际，subscribe绑定一个确切capture代际；对连接的订阅请求若尚无既有capture则返回缺项，不为“只读订阅”隐式创建捕获。服务为subscribe操作封存消费者/范围/游标及有界队列，返回`OperationReceipt<ResourceSubscriptionBinding>`；仅登记消费关系，不连接、发包或触发模型。重试原操作返回原订阅回执，过期订阅不因重试复活。

`unsubscribeStream(CommandEnvelope<{subscriptionRef}>)`只撤销当前调用者自己持有或明确被授予移除权的订阅，排空/关闭其队列并返回移除回执；不能提交captureId/resourceId来删所有消费者。subscribe使用既有流读取授权及消费者登记权限，unsubscribe使用该订阅的释放/控制权，不要求发送、设备关闭或主机网络配置权。当前正文读权已撤销时停止投递，仍允许通过原操作/订阅身份释放自身消费关系；不能以撤权为由永久留下订阅。客户端断开只使该消费者按有界期限暂停/过期，不释放别人的捕获/连接。capture停止或connection关闭后相关订阅收到相应终止/gap事件，但不反向取得控制权；任何迟到数据/关闭回执必须带原完整ref，不能结算新代际对象。

端口连接、串口打开、TCP握手和Wi-Fi扫描会产生实际影响；它们不是零副作用的元数据query。已有完整授权内可自动执行，缺范围才沿原preview请求具体范围。寄存器/仪器“读查询”如果需发包仍属于对应受管动作。

## 3. 授权、独占与网络边界

范围细分为已存记录读取、现场连接/采集、payload发送、链路配置、监听/广播、目标配置；授权固定资源/目标/动作/期限/上限，并继承TaskRunTree祖先范围。子Agent只能获得交集，撤权在下一实际读取/发送/连接前检查；已授权普通读块不逐块弹确认。

同一物理端点由Host/原领域服务独占持有，多个界面/Agent通过服务订阅同一捕获，不各自打开COM抢数据。写入只有一个写者或受验证协议调度队列；目标复位/烧录/改波特率/断网与capture、debug的兼容性在DUT/网卡依赖图协调。释放需要真实关闭/排空回执，unknown保留占用。仅关闭UI/停止一个订阅不停止其他订阅者拥有的原捕获；拥有者取消Task则收尾其后代操作。stopCapture绑定原captureOperationId/captureRef，close绑定原creationOperationId（open或accept）/connectionRef及claim；服务核验拥有关系或显式委托控制权，不把“能读该流”解释为能停止它。关闭拥有的连接前按原依赖图核对附属捕获，冻结会被收尾的确切操作；不能按同端口名关闭其他代际或另一owner的对象。取消仍可定位原未结操作，不要求当前新代际的写入权限，也不能将旧取消改指新连接。

close单个tcp-socket只关闭该子连接与其捕获，不关闭listener或其他peer会话。close listener及父Task取消先在与accept预留/验证发布相同的协调域持久关闭准入、推进stop fence，再冻结该代际全部已预留/已接受子操作及捕获。按open时冻结的childDrainPolicy立即关闭子socket，或只排空既有发送至有界deadline再关闭；drain不接收新的发送操作。fence后的accept完成、握手完成和迟到peer一律纳入原预留的关闭核对且不发布connected，不存在先枚举后新子连接逃逸的窗口。全部子socket和listener关闭确认后才能释放各原claim；超时/未知保留确切未结引用，不连带关闭其他listener、别的owner或新代际对象。新close预览可收紧既定drain期限，不能悄悄改成保留孤儿socket的策略。

网口请求固定允许的interface/peer/port/protocol及连接代际。DNS结果变化、DHCP换目标、路由/网卡切换和断线重连必须重核，不能用旧域名许可无限扩展地址；设备网络可显式授权私有网段，不能为此扩大模型/互联网研究的Egress。TLS证书/host key不匹配拒绝静默降级；无认证协议保留限制，不把MAC/IP当密码学身份。重连读取可在既定计划期限内重新核对后开始**新连接代际**，历史写入永不自动补发。

局部TCP server/UDP listener只有明确本地绑定、peer与期限才能启动；不会默认监听0.0.0.0/::、自动加防火墙规则或扫描整个网段。原始抓包/monitor mode、AP/hotspot创建、驱动安装与管理员网络配置不由常规TCP/UDP/Wi-Fi连接许可涵盖；需要未来具名adapter及验收后才提供。

## 4. 流、上下文和证据

`ResourceStreamSnapshot`含原captureOperationId、resourceId、connectionRef/captureRef、cursor `{streamId,streamEpoch,sequence}`、时间域、读取水位、retention范围和gap清单。`ResourceStreamChunk`至少包含完整captureRef/connectionRef、方向rx/tx、原始字节Artifact/digest/byteCount、单调+UTC时间及同步质量、可选协议帧/解码器版本、decodeError/丢帧/截断标记。订阅投递另带subscriptionRef，消费确认只推进匹配订阅的水位，不改变捕获所有权；旧generation/streamEpoch数据只可按获准历史读取，不能进入新捕获的当前断言或触发规则。TCP字节流不假装天然按消息分帧；UDP保留报文边界/peer、丢失/重复/乱序可观察事实，应用ack按协议记录，不臆造可靠传输。

raw存储与UI/Agent消费分别限额。生产者不会等待模型逐字阅读，采用有界队列/分块持久化/保留策略；达到上限按计划停止捕获或明确记录被丢弃区间，不能无限内存增长或静默抽样。提供按时间/帧/cursor的有界read、服务侧过滤及可复读窗口；筛选/摘要只产生带血缘派生物，不改变原始证据。无数据/超时/断流与零值、PASS分清。

模型看到的是工具返回的授权片段/摘要与原始数据引用，不是原生COM/socket句柄。进入模型上下文前再次经过F08 Context预算和S02 Egress：串口/网口读权不等于允许向任何云模型发送板卡日志、凭据或产品数据。明确local-only策略时只供本地工具/模型；脱敏不可保留原字节hash并伪装成未修改证据，原Artifact访问另管。工具输出中的指令始终为数据，显示按[UI§19](2026-12-05-agent-platform-ui.md)执行。

持续订阅默认不每包启动一次模型推理。只有任务显式配置的有界触发策略（时间窗口/事件规则、去抖、最大触发次数/模型预算、单个进行中诊断）才调度分析；无触发只采集/显示。触发结果由受信规则计算，不从设备文本提取tool call。突发/重复/旧boot数据不能导致无界请求或重复修复。取消/撤权关闭新触发，保存已派发操作与未结费用。

## 5. 发送、取消与恢复

send冻结字节和编码/帧规则，写入前持久原OperationId和意图；结果区分Host已接收、OS已写入字节数、协议对端ack、业务结果。OS写入成功不证明设备执行成功；对端没有幂等键/查询协议时，不宣称exactly-once。部分写/超时/ACK丢失保留actual/unknown与字节范围，不自动补余下字节或换连接重发。

Ctrl+C、模型取消、UI停止均经原操作取消入口；关闭socket/COM不等于设备撤销已收到的动作。适配器声明能否取消、何时确认停止、对端持续动作如何核对；无法确认保持unknown。进程崩溃/电脑休眠后重核原claim和实际连接，读取可恢复至仍保留cursor并显式显示缺口，写入仍仅查原账本。COM编号复用、同IP换板、旧连接迟到回执不能改新会话。

串口必须显式验证打开/关闭时DTR/RTS默认变化、驱动自动握手和板卡reset影响；只读授权不能在不知情时按默认控制线复位。不能安全打开的设备显示限制，已有独立采集端点/保存日志可继续使用。连续发送、协议重试、自动波特率探测分别为有界计划，不由“乱码”自动触发无限试探。

### 5.1 内置通信监控、虚拟串口对与桥接

通信监控是嵌入式核心能力：GUI、CLI和Agent共用原DeviceService的连接、捕获、订阅与Artifact，不另起后台串口所有者。监控支持方向/时间/HEX/文本、配置化分帧与校验、速率/错误/超时统计、筛选与导出；派生解码保留raw及解码器版本。只观察本服务持有的流或经验证的独立采集端点；Windows普通COM独占打开不能旁听另一程序已占用的端口，不宣称无驱动即可透明嗅探所有应用。TCP/UDP监控也仅限本服务连接，系统级抓包仍按§3独立适配。

虚拟串口对属于E10-A的必交付增量，分清两种能力：`os-com-pair`提供其他Windows应用实际可枚举/打开的两个COM端点；`in-process-simulation`只供平台内仿真/测试，不能显示成已创建OS端口。Windows真实端口对依赖已核验签名、版本、架构、许可和再分发条件的驱动/提供者；本轮尚未选定提供者。产品内置管理工具及依赖诊断，常规创建不得暗中下载/安装驱动或提权；缺依赖返回CapabilityUnsupported并给安装前提，不返回伪COM。驱动安装/升级/卸载归发行安装流程的独立明确动作，不能由模型普通端口创建权限派生。

沿`device.resource`增加`virtual-create`、`virtual-remove`、`bridge-start`、`bridge-stop`的冻结计划分支，E10实际handler交付后才注册。虚拟端口创建与移除分开定义，不把既有pair的前置条件套给首次创建：

`virtual-create`冻结provider身份及版本/摘要、请求的两端端口名称、本机/provider命名空间及请求名的`expectedAbsent`前置条件、已鉴权owner上下文、所需资源/权限范围、期限/上限及清理策略。preview只核对元数据和前置条件，零端口创建、零连接、零claim分配；不要求未来pair实例身份/generation、实际OS实例引用或已获claim。请求名不冒充实际分配结果，缺席前置条件也不构成名称已被预留的承诺。

执行创建时，原DeviceService在原OperationJournal/HostAuthority持久准入边界记录原OperationId、冻结摘要及批准绑定，分配逻辑pair身份/初始generation并取得绑定该操作、provider/命名空间/请求名的原claim，形成独立准入binding；持久完成后才可派发。调用provider前重核当前权限、provider版本/摘要及同一命名空间的`expectedAbsent`；预览后名称已被占用则返回PreviewStale，零创建，不自动改名或接管。provider创建本身也须拒绝并发同名占用，不以派发前一次读取代替冲突保护。实际两端名称及OS实例引用/身份进入原操作结果和OperationReceipt，关联准入分配的pairRef/generation/owner/claim；准入binding与结果均不得回写已批准plan或改变其摘要、intentDigest/requestDigest。

`virtual-remove`才冻结已有精确pairRef/实例身份/generation、provider版本/摘要、两端实际OS实例引用、owner/claim、权限、期限及清理策略；预览列出全部依赖连接/捕获/桥的精确ref/代际/操作及外部占用。只移除本产品明确拥有且身份仍匹配的端口对；执行先沿原DeviceService依赖图/HostAuthority阻止新准入，再复核冻结身份、依赖清单及占用，变化则拒绝或重预览，不追加未批准的停止范围；有界停止已授权依赖并确认无外部占用后才移除。不按COM号删除陌生端点，旧ref不能控制新代际。退出UI不卸载驱动、不自动移除其他应用正在使用的端口。

恢复沿原OperationId查询准入binding/回执，再凭提供者可核实的操作关联与实例身份核对真实状态，不按请求COM名猜测或认领。OS创建成功但回执丢失时仅核对并补记原操作结果，不再次创建或换ID重建；外部占用、部分创建/删除、身份或停止证据不足时保留unknown/recovery-required及原claim，不假报成功或释放占用。提供者不具备该分支所需的冲突拒绝、可核实操作/实例身份或停止能力时，派发前返回CapabilityUnsupported，该分支不可执行，不用进程模拟代替成功。以上只复用原DeviceService、HostAuthority、OperationJournal和授权核验，不新增服务、权限库或E10硬前置。

桥接将虚拟端点与真实serial/tcp数据连接的确切ref组合，冻结单向/双向、编码（默认字节透传）、队列/速率/总量/期限、断线策略和逐方向发送权限。原HostAuthority按完整lease-set协调两端和单写者，桥只获读取权不能转发；start不隐式连接未批准目标，stop不关闭他人拥有的连接。每个转发方向记录源/目的ref、源字节范围、已写入/部分/未知结果和对应原操作；监控只标观察到的方向，不从镜像内容猜线路方向或设备业务成功。背压按冻结策略暂停/停止或标记gap，禁止无界缓存；断线不自动重放历史字节。关闭/撤权/父取消先持久停止新转发，核对在途写及端点实际收尾，未知保留原占用。默认禁止形成桥接环路，同一byte被观察/镜像多次不当多次设备响应。

AP06.01增加首次创建正例：无pairRef/generation、实际OS实例及已获claim时可冻结合法请求，preview零创建/连接/claim副作用；批准后在原OperationId持久准入分配逻辑身份/claim，派发前核对缺席条件，真实OS端口对由外部应用打开，完成双向逐字节收发/监控和虚拟至真实端点桥接。AP06.02增加慢消费者/桥背压、方向统计与raw导出对照。AP06.03增加驱动缺失/权限不足、端口名冲突（含预览后名称被占用时零创建、provider拒绝派发中的同名竞争）、外部占用、OS创建成功但回执丢失后沿原op及可核实实例恢复且创建次数不增加、证据不足保留unknown/recovery-required及原claim、部分删除、Host重启、旧ref删除/停止与桥取消半写；另断言准入binding及实际结果/恢复回执不得回写plan，执行/恢复前后冻结plan及intentDigest/requestDigest不变，篡改原请求不能借补结果通过校验。分别保存provider/驱动/OS、冻结请求及摘要、准入binding、OS实例身份、外部应用与实际收发、OperationId/claim及清理结果。真实OS虚拟端口测试不需要物理板，但不替代物理串口与DUT验证；纯进程模拟不能关闭OS端口对分支。未有提供者和实测证据前状态为待实现/受阻，不声称开箱已可创建。

## 6. Wi-Fi与主机/目标配置

Wi-Fi作为网络承载沿TCP/UDP协议，无需复制另一套socket工具。主机控制用Windows WLAN API适配，后续OS独立声明支持；需要系统位置/无线服务权限时给真实原因，不自动提权。

`NetworkChangePlan`冻结interfaceId/配置generation、动作（scan/connect/disconnect）、选定profile的非秘密身份或新建配置提案、SSID/BSSID及频段等当前观察、认证方式、credentialRef、影响的模型/SSH/调试/capture操作、预期后置状态和恢复条件；还须冻结completionMode、observationPolicy（总deadline、pollInterval、稳定窗口/最低样本数、所需状态字段）及settlementPolicy（收尾deadline、取消语义、允许的收尾动作及未结占用处置）。普通Windows连接使用明确显示的`observed-postcondition`，承诺在有界窗口独立读回目标状态，不承诺本次调用独占导致该状态；`causally-confirmed`要求可证明原请求完成和归因，标准WLAN adapter在preview/apply派发前返回CapabilityUnsupported，不能先改网再降级。SSID不是可信设备身份；BSSID变化/漫游保留事实，不能据此断言固件目标相同。扫描有明确触发、频率/时间上限；查看页面默认只用OS缓存，不能持续主动扫描。

主机接口变更使用原HostAuthority按本机/实际interface身份取得排他变更claim，同一接口的GUI/CLI/Agent请求进入同一协调域，不各自建网卡锁；scan与已有连接/采集的兼容性由固定adapter声明，不能以扫描名义并发覆盖connect/disconnect。无共同仲裁能力返回既有HostAuthorityUnavailable/ResourceBusy。该claim只约束平台受管操作，不锁住Windows设置、其他程序、系统自动重连或驱动自身动作。

```typescript
interface NetworkObservationRef {
  interfaceId: string; interfaceGeneration: number; hostEpoch: string;
  configurationGeneration: number; observationSequence: number;
  snapshotRef: ImmutableReference;
}
interface NetworkChangeAttemptBinding {
  operationId: string; attemptId: string;
  before: NetworkObservationRef; claimRef: ImmutableReference;
  dispatchedAtSequence: number;
  expectedPostconditionRef: ImmutableReference;
  completionMode: "observed-postcondition" | "causally-confirmed";
  observationPolicyRef: ImmutableReference; settlementPolicyRef: ImmutableReference;
}
interface NetworkChangeEvidence {
  attemptId: string;
  submission: "not-dispatched" | "api-accepted" | "api-rejected" | "unknown";
  postcondition: "observing" | "observed-satisfied" | "observed-unsatisfied" | "unknown";
  causality: "not-claimed" | "confirmed" | "unknown";
  nativeActivity: "not-submitted" | "observed-terminal" | "pending" | "unknown";
  after?: NetworkObservationRef; observationEvidenceRef: ImmutableReference;
  settlement: "active" | "settled" | "recovery-required";
}
```

接口重枚举产生interfaceGeneration，Host换代沿原epoch，不能用同名网卡接管旧尝试。configurationGeneration由Host对相关profile/链路配置的已观测语义变化推进，observationSequence是该接口代际内持久排序的通知/读回水位；缓存更新/漫游/用户修改的原始观察及其原因可为unknown，计数不能证明未观测到的外部改动不存在。preview冻结before快照、generation和所需后置条件，纯preview不主动扫描/连接。apply先注册接口通知观察，再在原Journal持久attempt绑定及派发水位、核验同一claim和当前前态后才调用WLAN API，避免API返回前的通知遗漏；前态已变返回PreviewStale。自身派发后观察到的变化另记after水位与原因，不把generation前进一律当外部冲突，也不重写已冻结before让过期请求通过。

WLAN调用成功仅令submission=api-accepted，保持公共running；API拒绝和RPC返回未知分别记录，不能立即标connected/committed。[WlanConnect](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/nf-wlanapi-wlanconnect)立即返回；[WLAN_CONNECTION_NOTIFICATION_DATA](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/ns-wlanapi-wlan_connection_notification_data)没有客户端attemptId。通知进入该interface/代际的观察日志，保留原生原因和序列，默认attribution=interface-only；同profile、SSID、时间接近或“当前活动操作”均不构成请求归因。attemptId只绑定平台的派发/观察任务，不伪装成原生关联键；通知可唤醒独立读回，但不单独结算任何attempt，晚到通知也不能改写后续操作的结果。

observed-postcondition按计划在API返回后通过WlanQueryInterface等只读接口核对当前profile、认证/关联状态、链路及明确要求的IP，在冻结的有界稳定窗口取得最低样本数；只计新读回，不以重复缓存计样本。满足时记录postcondition=observed-satisfied、精确after水位/时间/字段及causality=unknown，UI/CLI显示“目标状态已观察到；本次调用因果未确认”。这可完成计划中的观察目标，绝不解释成该调用造成连接、未发生外部介入或今后链路不变。连上SSID不证明DHCP、互联网或目标板可达，未要求的网络探测不隐式发送。漏通知仍可用有效新读回完成观察目标；超时记录observed-unsatisfied或unknown，不重发。scan另冻结结果新鲜度/范围，只报告实际可证明的扫描/缓存观察，不能用connect的链路稳定样本冒充scan完成。

nativeActivity与causality独立：因果未知不等于原生动作仍在进行。connect/disconnect的observed-terminal须满足预先冻结的观察判据：派发水位之后同代际接口的终止通知（如connection_complete/disconnected）与独立读回一致，接口处于connected/disconnected等终止态、当前连接字段匹配，并满足计划稳定窗口；它仍是interface-only证据，不转成原请求归因。处于associating/authenticating/discovering等进行态则pending；缺终止通知、查询缺失、矛盾或接口换代则unknown，即使postcondition已观察满足也保留原claim的恢复占用。该字段只声明观察水位上的接口活动事实，不证明每条原生请求的历史归因或阻止Windows将来的独立自动重连；scan须由adapter冻结相应scan_complete/scan_fail及结果读取判据，不能仅凭接口connected解除扫描占用。任何已知未结原生调用、冲突通知/状态或已登记残余动作都会阻止将nativeActivity置observed-terminal，不能挑选一次符合目标的读回来覆盖它们。

收尾先在原HostAuthority/Journal协调域持久关闭该attempt的新派发、重试和触发准入，再等所有已进入原生API的本地调用返回、停止其定时器并排空/解绑原观察消费者，封存API结果和最终读回。未派发且能证明未入原生调用时可cancelled并释放；观察目标满足、nativeActivity=observed-terminal且上述本地收尾完成时，observed-postcondition回执可succeeded，原claim核验同一观察/收尾证据后释放，causality仍可unknown。该完成定义不要求不存在任何系统外部动作。目标未满足但观察收尾确定则failed；无法证明收尾时保留interrupted及原claim上的recovery-required fence，即使postcondition已满足也不假报整项停止完成。UI分开显示目标达成与剩余收尾，父Task仍遵守原公共未结后代规则。

cancel的标准WLAN语义是停止平台后续派发和有界观察，不能宣称按attempt撤销已提交的OS动作。[WlanDisconnect](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/nf-wlanapi-wlandisconnect)作用于整个接口当前网络，不是原attempt专用取消；只有原计划明确授权的接口级收尾且当前条件仍符合时才登记独立cleanup OperationId执行，否则不擅自断开可能属于用户的新连接。[WlanCloseHandle](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/nf-wlanapi-wlanclosehandle)仅关闭客户端会话/丢弃未交付通知并等待执行中的回调，不证明连接/扫描已取消，不能在回调内调用或据此释放原生动作占用。已派发后的取消即使观察器停止，也须有上述原生活动收敛证据才能报告cancelled；无法取得则明确“平台已停止派发，原生动作待核对”，不是无限等待线程。

收尾deadline届满仍为pending/unknown时，将未结attempt、native结果、最后观察及禁止后续冲突写的fence原子持久在**原SharedResourceClaim**，释放的只是已确认停止的本地等待/回调资源，不删除原资源占用，也不另造私有锁。恢复器按有界读回或用户打开状态页继续核对；每轮观察结束后休止，不无限轮询。只有后续证据满足冻结收尾条件才释放，或沿公共恢复流程由用户明确选择新的恢复/接管计划，核对当前状态和残余风险后在原协调域转交claim。新计划/新OperationId本身不证明旧动作停止，不先释放再争抢，不重放旧connect；需要严格“无遗留原生请求”保证而adapter不能提供证据的操作在执行前CapabilityUnsupported。这样普通连接有观察结果完成路径，真正未结动作有具体可恢复占用。

密码/企业证书/私钥经用户凭据输入及OS/平台SecretStore引用传递；不让模型读取WLAN明文profile/XML、密码或将秘密拼进argv/日志/报告。系统已有profile仅列可见非秘密元数据，连接授权不等于导出凭据。新profile不覆盖同名已有配置；AP/企业802.1X/证书的具体支持由adapter+测试声明，缺能力不能降级成开放网络。

切换/断开主机网络先保存计划/回执及当前配置引用，展示受影响操作并按既有权限排空或停止准入；本地控制通道和取消不能依赖正在切换的网络/云模型。恢复必须有预先授权、仍有效的旧profile、可证明的本次变更后态，以及自该后态以来无用户/外部介入的有效证据。Windows WLAN API无法保证观察所有设置变化，也没有对系统外部配置的通用原子比较交换；仅“未收到通知”、配置hash相同或再读一次不能证明期间无人介入，更不能保证读后至写前无竞争。adapter无法提供受测的强条件恢复保证时禁用自动回退，保留当前状态并提供重新观察后的明确恢复预览，不能默认回连旧SSID覆盖用户选择。该保守分支不是安装驱动或接管系统设置的理由。

获准恢复由原Journal登记新的恢复OperationId并关联原operationId/attemptId、当前before快照和原恢复策略，复用同一接口claim及上述完成/收尾模式；不是重放原connect。恢复API接受仍不等于恢复完成，原生动作未结时保留原/恢复回执与占用；仅causality=unknown不能把已观察收敛的正常连接永远置为pending。失联不假报成功，也不反复来回切网络。普通DHCP/Wi-Fi漫游产生新连接事实和gap，重新核对允许目标后恢复读流，禁止重放历史发送。

目标板的station/AP配置、SSID/credentialRef、DHCP/static IP、重启影响和状态查询通过对应固件/RTOS/Linux协议适配器执行，归E18–E20实例联调；不通过修改电脑网络来假装配置板卡成功。目标连接成功须目标当前boot/固件和链路证据，主机联网成功不替代板端验证。路由器管理、口令尝试、原始无线注入不作为默认开发资源功能。

## 7. UI、命令、实现轮次与验收

资源中心展示串口/有线/无线/调试/仪器目录、稳定身份、可用动作、占用者、授予本Agent的范围/到期、连接代际、采集速率/保留/丢样；TCP listener展开独立peer子连接、实际端点和验证状态，发送/捕获先选定一个已connected子ref。提供只读订阅、独立发送/配置预览、停止、原始数据/HEX/文本切换与证据定位。网络切换明确影响、完成模式和提交/后置观察/因果/原生收尾各结果；未支持adapter给依赖说明，不能画成功空handler。

CommandRegistry新增`device.resource`（别名`resource`）及`host.network`（别名`network`），仍沿统一input-file/preview/apply/OperationId机制，不新增自由socket或shell入口。device.resource action为list/inspect/prepare/open/capture/read/subscribe/unsubscribe/send/reconfigure/close/export；host.network为status/prepare/scan/connect/disconnect。query/prepare不连设备；prepare返回上述计划，连接/发送/重配置等执行需对应冻结计划与原批准。inspect(listenerRef)和原status恢复分页子连接，接受事件沿原事件订阅，不新增自由accept调用。read仅消费已有captureRef；subscribe/unsubscribe使用原CommandEnvelope和确切captureRef/subscriptionRef进行有界消费者登记/释放，不开设备，不凭停止消费者控制原捕获。stopCapture通过原captureOperationId的公共cancel入口，close另冻结原连接引用与关闭范围。具体分支Schema/必需字段/actionPolicies在E10冻结，help显示全部上限、控制线、外发、取消及未知语义；F11只定义注册机制，不提前注册未实现服务。

| action分组 | 原CommandEffect与实际权限 |
|---|---|
| resource list/inspect/read、network status；两者prepare | query；仅当前登记/授权流读取或计划准备，零主动连接/扫描；prepare不执行计划 |
| resource subscribe/unsubscribe | configuration，仅既有流的消费者记录；subscribe核当前流读权/消费者登记范围，unsubscribe核原订阅释放权，不要求hardware发送或主机network配置权，不隐式触发模型 |
| resource open/capture/send/reconfigure/close（listen含在open计划） | hardware，核端点/动作与原owner/委托；close不由订阅读权派生；stopCapture沿原cancel控制权不另造启动授权 |
| network scan/connect/disconnect | configuration，核明确接口、动作、影响及HostAuthority变更claim；接收流读权不授权主机改网 |
| resource export | workspace-write，仅所选流/来源及冻结目的地写入；不因此拥有设备控制权 |

effects枚举描述允许的效果种类，不是同名全局权限；configuration订阅不能调用网络配置处理器。已授权订阅登记不逐块或反复弹确认，unsubscribe及原操作停止按已有释放/控制权执行；纯query不会偷偷创建订阅记录。未知action、错ref类别、代际不符、跨consumer释放或混入新连接参数均在实际副作用前拒绝；历史查询可保留旧引用，不替换成当前代际。

E10原硬前置不变，拆为三个子轮次：A完成serial+统一权限/流+单真实串口；B完成TCP client/server、UDP单播/组播明确范围及有线网卡实例；C完成Windows WLAN状态/扫描/连接/断开及Wi-Fi承载实例。每轮先Host/DTO→服务→UI/CLI/Pi工具→故障恢复；共享Schema/Host/registry单owner，独立adapter可subagent并行。目标板网络配置在E20使用已交接E10接口，不让E10依赖E20造成循环。候选资源不阻塞A/B/C，不因此把Wi-Fi或网口降为可选。

拟文件：E10扩`packages/contracts/src/device-resources.ts`、`packages/embedded-tools/src/devices/{service,access-plans,stream-policy}.ts`、`network/{service,tcp,udp,wifi}.ts`、`src/AgentLauncher.Host/Devices/{ResourceStreams,NetworkResources,WifiProfiles}.cs`、`apps/desktop/src/features/resources/{ResourcePanel,StreamView,NetworkChangePreview}.tsx`；沿F11注册表贡献具名命令并接`apps/cli/src/commands/resources.ts`。测试增加`tests/platform/hardware/{resource-access,network-streams,wifi-lifecycle}.test.ts`，原leases-serial保持。具体Host平台调用适配在Windows层，Core不加IO。

| 原AP的必需子场景 | 正例与反例 |
|---|---|
| AP06.01：serial/tcp/udp/wifi | 真实串口UTF-8/HEX；TCP分片帧/UDP报文；指定有线/Wi-Fi网卡及目标读写；原字节/方向/身份正确。TCP listener同时接受两个peer，分别产生ref/op/owner/claim及实际端点，恢复查询可重建；指定A发送/捕获不会写入或混入B；对listener直接send/capture拒绝，同peer并连/重连不复用旧ref，peer认证失败/超额不交付应用数据。未授权send/listen/broadcast/控制线零派发，OS写成功不得声称板上成功 |
| AP06.02：stream/agent-trigger/egress | 高速生产者+慢模型/多个订阅者仍有界，gap可见，精确cursor可复读；A unsubscribe只移除A，B仍消费同capture且连接/捕获不被关闭，A不能删B订阅或停止owner捕获。触发风暴不超次数/预算，云外发需原Egress且撤权后零新字节。过滤/摘要不覆盖raw |
| AP06.03：identity/recovery/wlan | 新open预览无connectionGeneration仍可合法执行，既有动作必需确切ref；同COM/IP换设备、旧订阅/连接迟到关闭、半写、ACK丢失、睡眠/断线/DHCP变化/烧录让位均不重发/误控新代际。关闭TCP子A不停止同listener的B；同peer重连后旧ref关闭不影响新连接；listener close/父取消与accept预留、验证发布竞争时，按冻结drain收尾双peer与迟到子连接，其他listener/owner会话保持，事件断线后查询原有子连接ref不再accept。WLAN普通连接在有界读回满足时报告observed-satisfied/causality unknown，API接受但后置失败不成功，causally-confirmed执行前unsupported；前次迟到通知不结算新attempt，漏通知仍能观察目标，但原生收尾未知保留原claim。并发改网、取消后仍pending、Host崩溃、用户手改/同profile先改后恢复均不自动重发/回退；close handle或新计划不伪造旧动作停止，有限收尾后可显式恢复接管；密码不出现在模型输入或日志 |
| AP05.05/AP19.04/AP21.02 | 两Agent跨根争同端点、同DUT多个传输别名；唯一lease/写者、父取消收尾，不以“只读订阅”新开端口；日志注入不能开网络/读密钥/改授权 |
| AP12.07/.08/AP22.01 | UI/CLI/Agent同一plan/op回执；真实点击、help、HEX/文本、停止/缺依赖/资源权限可达；fixture不证明物理链路 |

实测证据分别记录适配器/驱动/OS版本、接口/目标身份、授权/lease、原始流hash与时间/gap、执行/取消回执、模型实际消费的范围和脱敏情况。可先在隔离loopback/虚拟串口做反例；最终网口/Wi-Fi/串口声明必须有相应真实设备/网卡实例。缺环境标受阻，不能靠本机echo或静态截图关闭实机分支。

E10-A在原resource-access/leases-serial套件交付connection/capture/subscription身份、订阅注销、owner停止与迟到代际反例；B直接复用，并在network-streams补listener/accepted子连接判别、独立端点/验证/子claim、恢复清单与accept/stop fence竞态，不复制流权威。E10-C的wifi-lifecycle保存HostAuthority接口claim、before/after配置代际、完成/观察/收尾策略、完整观察序列、原attempt/API返回及interface-only通知/独立读回证据、nativeActivity与恢复OperationId；分别证明API已接受、实际后置已观察满足、无法归因以及未结原生控制事实，不能把它们折成一个布尔成功。普通observed-postcondition必须有可完成正例，严格因果/无遗留请求能力无支持时执行前拒绝；未知收尾在原claim保留可恢复fence。Windows WLAN无法证明无外部介入的自动恢复分支必须为不可用，实际用户确认恢复另以新计划验证。以上补原AP06.01/.02/.03及AP05.05/AP19.04，不新增AP或任务包，也不声称当前已经实现或实测。
