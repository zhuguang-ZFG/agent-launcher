# Agent 工作入口

## 当前主线

项目正在从既有 .NET/WPF 启动器演进为 **芯舟 · ChipDeck：基于 Pi 源码的嵌入式 Agent 平台**。Windows优先，预留macOS/Linux；新UI参考ZCode。按HANDOFF实施底座，源码通过不等于成品。New API/CCS替代、管理、迁移接管和全部模型反代已移出；此前移出的签到、机场、泛AI教程、杀毒/通用清理、Clash替代保持退出。保留自身模型直连、角色绑定、用量预算及必要HTTP/SOCKS出站连接，专注Agent与嵌入式开发。历史源码、配置、数据和证据保留。

**唯一执行入口：[docs/AGENT-PLATFORM-HANDOFF.md](docs/AGENT-PLATFORM-HANDOFF.md)。** 当前批次和下一步只在该入口维护；会话中新指令优先。先读入口与 git status，再按任务读取专题；不要从历史计划随机挑未勾选项执行。

执行模型使用 [逐包执行规则](docs/AGENT-PLATFORM-EXECUTION.md)和[并行编排](docs/AGENT-PLATFORM-PARALLEL.md)：必须使用subagent并行开发，主Agent调度与集成，每个子Agent一次只载入一个F/S/E任务包及必读章节；详细度放在任务内，不把全部规格塞进默认上下文。

## 开始一轮

1. 核对当前用户要求、HANDOFF 当前批次和工作树，选定对应 AP/LEG 验收 ID。
2. 仅加载该任务涉及的 spec 章节、实现文件和测试。文档导航见 [docs/README.md](docs/README.md)。
3. 修改旧 C#/WPF/Worker/脚本前，读取 [旧模块开发细则](docs/development/legacy-wpf.md)。新平台遵守当前平台 spec，不把旧“无 npm”限制套用到新目录。
4. 实现与相应失败路径验证完成后，更新实际结果。未运行/受阻必须如实记录；新增想法先检查已有契约，避免重复创建平行规划。

## 始终保留的边界

- 保留已有未提交修改；不为整理执行 reset/clean、批量移动或删除源码、配置、历史证据。并行 Agent 明确文件所有权，不覆盖他人工作。
- Core纯BCL，无UI/磁盘/进程访问；既有.NET项目不新增第三方NuGet、不升级目标框架。新Host/协议测试用隔离固定.NET10 LTS；旧项目仍.NET8。新npm依赖固定锁文件。
- argv 保持结构数组；凭据不进日志/普通配置/参数。配置原子保存，未来 schema 或损坏数据不能覆盖为空。
- Host/Worker 保留 Job、claim、真实目录身份和未知占用保护；UI 断开不代表任务结束。16-Agent 限制、CPU 默认不封顶/可选15–100%、无新内存硬限制继续有效。
- 操作状态以权威回执为准；未知副作用不重放、不释放占用。示例、夹具、模拟、实机结果明确区分。
- 测试使用隔离 TEMP/AgentLauncher-tests-* 和隔离 Pi 配置；不切用户生产配置/运行包，不结束其他进程。实际选中包只读核对 artifacts/current-preview.json，不能猜路径。
- 用户已授权目标内GitHub提交、合并及CI验证；生产切换需具体目标，不安装未知扩展。已有授权内常规编辑/验证持续执行。

## 命令与证据

- 旧构建：powershell -NoProfile -File scripts/build.ps1；旧门禁：powershell -NoProfile -File scripts/test.ps1。没有 dotnet test；.NET 构建串行 -m:1，GUI 测试串行。
- 新build-platform.ps1/test-platform.ps1已支持source；product及未登记suite明确失败。平台验收状态以HANDOFF及实际门禁为准。
- 文档入口检查：node scripts/check-agent-context.mjs。它只检查导航、状态与范围约束，不是应用验收。
- [IMPLEMENTATION](docs/IMPLEMENTATION.md)记录实际测量；按相关日期/章节定位，不默认全文加载。当前平台验收在 [AGENT-PLATFORM-ACCEPTANCE](docs/AGENT-PLATFORM-ACCEPTANCE.md)，旧测试继续关联旧验收。
- 默认搜索限定 src/tests/scripts 或本任务文档；artifacts、bin、obj、.worktrees、.superpowers、个人配置和依赖目录仅在有具体证据路径时进入。历史文档保留原路径，不等于当前执行指令。
