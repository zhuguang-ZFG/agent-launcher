# 参与 ChipDeck 开发

先读[AGENTS](AGENTS.md)、[HANDOFF](docs/AGENT-PLATFORM-HANDOFF.md)与当前工作树。新平台尚在规格阶段，旧WPF代码和未提交改动需保留。当前优先批次只由HANDOFF维护，不从历史计划随机挑任务。

## 选择与执行任务

1. 从F/S/E任务包选择一个已具备前置实现/证据的工作单元，明确AP/LEG验收ID、文件范围和对外接口。
2. 使用subagent并行独立文件集，主Agent协调共享schema/lockfile/注册表与集成。详细规则见[并行编排](docs/AGENT-PLATFORM-PARALLEL.md)；不能只写角色名称代替实际委派。
3. 读取所改目录的规则和相关专项；旧C#/WPF遵守[旧开发细则](docs/development/legacy-wpf.md)，新模块按其目标架构。所有新增目录/API在实现前仅为规格，不可假设存在。
4. 实现可用路径和相应错误/取消/恢复；测试证明真实行为，不以空handler、静态演示或模型自述替代证据。
5. 更新[IMPLEMENTATION](docs/IMPLEMENTATION.md)中的实际命令/退出码/限制及对应AP状态。硬件、模型、仿真与夹具分别报告，缺外部条件的项保持受阻。

## 验证

文档入口：`node scripts/check-agent-context.mjs`。现有WPF构建/门禁分别为`powershell -NoProfile -File scripts/build.ps1`和`powershell -NoProfile -File scripts/test.ps1`；新平台脚本需先按F任务创建。不要运行不存在入口后把环境错误算行为红测，也不要把文档检查算应用通过。

.NET构建使用`-m:1`并保持无警告；GUI检查串行、使用隔离数据根。中文文件保持UTF-8，C#遵循四空格/file-scoped namespace/现有nullable约束。运行实际设备或生产迁移前核对目标及已有授权，未提供的型号/路径不能猜测。凭据不放在argv、截图、报告、issue或提交中。

## Pull Request 与问题说明

PR先说明具体问题及修改后的行为，关联AP/LEG和任务包，列出已运行检查、受阻或未运行内容；UI变动附真实截图/输入操作证据，说明是应用还是设计样张。源码和依赖固定版本，第三方复制保留许可/出处；未知许可材料只作为注明限制的研究，不纳入产品发行。

Bug报告提供运行包manifest/版本、操作步骤、期望与实际结果、脱敏日志及可复现工程条件。设备问题补芯片/板卡/探针/SDK版本和接线相关信息；不要提交真实密钥或完整私有工程。已有“点不了”的入口保留缺陷，不通过隐藏按钮关闭责任。

仓库的[gate工作流](.github/workflows/ci.yml)验证既有产品；CI通过范围以实际运行内容为准。不要自动提交、推送或切换用户生产包；在已授权范围内继续常规编辑和验证。
