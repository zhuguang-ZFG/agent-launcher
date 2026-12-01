using AgentLauncher.Core;

namespace AgentLauncher.Tests;

internal static class StartPageSurfaceChecks
{
    public static void Run(Action<string, Action> Test)
    {
        void Assert(bool value, string message) { if (!value) throw new Exception(message); }

        Test("start page button is 启动所选 N 个项目 or 正在启动…", () =>
        {
            Assert(StartPageSurface.LaunchButtonText(3, false) == "启动所选 3 个项目", "idle");
            Assert(StartPageSurface.LaunchButtonText(0, false) == "启动所选 0 个项目", "zero still reports the count");
            Assert(StartPageSurface.LaunchButtonText(6, true) == "正在启动…", "starting");
        });

        Test("sixteen ready agents can be selected and overflow is refused", () =>
        {
            Assert(StartPageSurface.CanSelect(0, true), "first");
            Assert(StartPageSurface.CanSelect(5, true), "sixth");
            Assert(StartPageSurface.CanSelect(6, true)&&StartPageSurface.CanSelect(15,true), "seventh through sixteenth");
            Assert(!StartPageSurface.CanSelect(16,true),"seventeenth");
            Assert(!StartPageSurface.CanSelect(0, false), "unready");
            Assert(StartPageSurface.CapDenied == "最多同时 " + WorkbenchLayout.MaxPanes + " 个", "copy");
        });

        Test("disabled and capacity lines stay factual", () =>
        {
            Assert(StartPageSurface.DisabledReason(false, 0) == "还没有选项目", "project");
            Assert(StartPageSurface.DisabledReason(true, 0) == "勾选要运行的项目", "agents");
            Assert(StartPageSurface.DisabledReason(true, 2) == "", "ready");
            Assert(StartPageSurface.SelectionLine(3) == "已选 3 / 最多 " + WorkbenchLayout.MaxPanes, "selection");
            Assert(StartPageSurface.CapacityLine(2) == "还可再开 2 个", "remaining");
            Assert(StartPageSurface.CapacityLine(null) == "暂不清楚", "unknown");
            Assert(StartPageSurface.CheckingCapacity == "正在检查", "checking");
            Assert(StartPageSurface.PartialLaunchLine(4, 2, "内存不足") == "当前运行 4 / 最多 " + WorkbenchLayout.MaxPanes + "，还差 2，因为内存不足", "partial");
        });

        Test("UX removal line names the undone project and counts pending removals", () =>
        {
            Assert(StartPageSurface.RemovalLine("前端工作台", 1) == "已移除「前端工作台」，项目文件保留。", "single");
            Assert(StartPageSurface.RemovalLine("前端工作台", 3) == "已移除「前端工作台」等 3 个项目，项目文件保留。", "several");
            Assert(StartPageSurface.NeedsRepair == "需要处理", "repair badge");
        });

        Test("UX directory problems are recognised only by their exact reasons", () =>
        {
            Assert(StartPageSurface.IsDirectoryProblem(StartPageSurface.DirectoryMissing), "missing");
            Assert(StartPageSurface.IsDirectoryProblem(StartPageSurface.DirectoryUnavailable), "unavailable");
            Assert(StartPageSurface.DirectoryUnavailable.Contains("目录不可用"), "unavailable keeps the searchable phrase");
            Assert(!StartPageSurface.IsDirectoryProblem("未找到 Claude Code · 目录不可用"), "a CLI error keeps the program repair path");
        });
    }
}
