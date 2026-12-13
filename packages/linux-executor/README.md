# Linux executor

Embit Linux 执行代理（helper）。运行于被授权的 Linux 环境，只持有所属 run 的进程组与工作目录，提供受限结构化接口，不提供任意 shell，不自创授权权威；父 Host 仍是授权、资源与回执权威。平台级产品身份见冻结契约 `packages/contracts/src/system-integration.ts` 的 `LinuxBuildExecutorProfile` 与 `ExecutorRunBinding`。

已实现 `inspect/prepare/run/status/cancel/readArtifact`：inspect 返回 host/boot/user/发行版身份、文件系统事实与能力列表（仅在目标工作根写删一个大小写探针文件）；prepare 在工作根建目录、取唯一锁并持久运行记录；run 以结构化 argv、固定 PATH、无 shell 方式拉起独立进程组并记录退出；status 读持久记录（进程无记录消失时为 `unknown`）；cancel 对进程组 SIGTERM 并在超时后 SIGKILL，排空后落终态；readArtifact 只读该 run 输出目录内的文件（相对路径经 realpath 围堵、8 MiB 上限，返回 sha256 与 base64 内容，符号链接逃逸拒绝）。inspect 结果不能证明 SSH 身份、目标板兼容或构建能力。

执行能力由启动 manifest 限定：只有 `tools` 中登记且摘要仍匹配的可执行文件能被 `prepare/run` 拉起。未设置 `EMBIT_EXECUTOR_MANIFEST`、路径未登记、或启动后字节变化时，helper 返回 `ManifestInvalid` / `ExecutorUnsupported` / `ExecutorIdentityMismatch` 且零派发；`prepare` 记录 `toolId` 与摘要，`run` 在 spawn 前复核同一代工具。远程 run 锁被另一个活 authority 持有时返回公共契约的 `ResourceBusy`，不抢占或删除该锁。空的 `tools` 只允许只读 inspect。摘要按路径 + mtime + size 缓存，因此替换后首次使用即复核；校验与 spawn 之间仍有 TOCTOU 窗口，正式分发需配合固定包摘要与 Host 侧回执核对。

```json
{
  "schemaVersion": 1,
  "helper": {
    "version": "0.1.0-1",
    "platform": "linux-x64",
    "abi": "glibc-2.39",
    "installRoot": "/opt/embit/helper",
    "entry": "/opt/embit/helper/main.mjs",
    "sha256": "<helper entry sha256>"
  },
  "tools": [
    { "toolId": "cmake", "path": "/usr/bin/cmake", "sha256": "<cmake sha256>" }
  ]
}
```

从仓库根目录使用 Node 24.14.0（先设置 `EMBIT_EXECUTOR_MANIFEST` 指向上述文件）：

```text
node packages/linux-executor/src/main.ts
```

固定分发、签名与安装（本地构建，尚未发布）：

```text
node scripts/e19/build-helper.mjs --output artifacts/e19-helper/<version> --platform linux-x64 --node-version 24.14.0
node scripts/e19/sign-helper.mjs --distribution artifacts/e19-helper/<version> --private-key <ed25519-pkcs8.pem>
node scripts/e19/install-helper.mjs --distribution artifacts/e19-helper/<version> --target /opt/embit/helper --abi glibc-2.39 --tool cmake=/usr/bin/cmake@<sha256> --public-key <ed25519-spki.pem> --require-signature
```

build 复制 `package.json`、`README.md`、`tsconfig.json` 与 `src/**/*.ts`，生成无时间戳的 `distribution.json`（逐文件 SHA-256/大小与 `bundleDigest`）；同一源码重复构建得到相同摘要，已存在的输出目录拒绝覆盖。sign 用 Ed25519 对固定元数据与 `bundleDigest` 生成签名并写回 `distribution.json`；install 在存在 `--public-key` 时校验签名，`--require-signature` 同时拒绝未签名分发。install 要求目标目录不存在，在旁路 staging 写入并校验后原子改名，生成绝对 `installRoot`/`entry` 的 `executor-manifest.json`；`--tool` 是允许列表，安装时逐项核对路径与 SHA-256。密钥生成、保管、信任根发布和发布审批仍是运维步骤，本工具不生成或分发生产密钥；manifest 发布与 Host/SSH 接线仍需后续步骤。

每行一个请求 JSON：`{"id":"1","method":"inspect","params":{"remoteRoot":"/srv/chipdeck/runs/run-1"}}`，回应一行 JSON（成功 `ok:true` 带 `result`，失败 `ok:false` 带 `error.code`）。

验证命令（仓库根目录）：

```text
npm test --workspace @embit/linux-executor
node node_modules/typescript/bin/tsc -p packages/linux-executor/tsconfig.json
```

已有本地确定性分发物与安装/manifest 生成工具；仍未接 Host 桥接、发布通道与密码学签名验证、WSL2 分支实证、跨机工作根锁与取消进程树排空。不能假定目标机已装全局 Node 作为正式分发方式（开发冒烟可用账号独立 pin 的 Node 24.14.0 运行同一入口）。
