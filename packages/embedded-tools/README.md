# Embedded tools

ChipDeck内置嵌入式工具的软件算法模块。当前提供固件结构检查，无第三方依赖，不读取磁盘、不启动进程、不连接网络或设备。

从仓库根目录使用Node 24.14.0：

```typescript
import { inspectFirmware } from "./packages/embedded-tools/src/index.ts";

const result = inspectFirmware(bytes); // Uint8Array；自动识别ELF或Intel HEX
const explicit = inspectFirmware(bytes, "elf"); // 显式格式不回退到其他解析器
```

ELF支持32/64位、大小端、LOAD段与文件/内存范围；64位地址输出十六进制字符串。Intel HEX支持00–05记录、校验和、EOF、扩展地址/入口及稀疏段合并；拒绝重叠记录。输入上限16MiB、输出段/ELF表项上限4096、HEX记录上限262144。ELF扩展编号、符号/DWARF/map及BIN不在本次范围内；错误以`FirmwareInspectionError.code`区分格式错误、格式不支持和资源超限，不回显载荷正文。

验证命令（仓库根目录）：

```text
npm test --workspace @chipdeck/embedded-tools
node node_modules/typescript/bin/tsc -p packages/embedded-tools/tsconfig.json
```

这是E11/E12的独立软件准备，尚未注册为模型可调用的`firmware.inspect`，也未接UI/CLI/Host。后续由原工具准入、Artifact来源和操作账本接入；不能绕过权限直接读用户文件。结构合法、HEX校验和正确或ELF架构字段均不能证明芯片/板卡兼容、安全烧录或Flash/RAM利用率。无真实模型或板卡验证。
