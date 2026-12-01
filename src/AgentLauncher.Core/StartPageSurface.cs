namespace AgentLauncher.Core;

public static class StartPageSurface
{
    public static string CapDenied => "最多同时 " + WorkbenchLayout.MaxPanes + " 个";
    public const string StartingButton = "正在启动…";
    public const string BackToStart = "回到起步页";
    public const string RestartPane = "重新启动";
    public const string CheckingCapacity = "正在检查";
    public const string UnknownCapacity = "暂不清楚";
    public const string NeedsRepair = "需要处理";
    // Shown only when the CLI resolved; a CLI error keeps its own message and appends the directory problem.
    public const string DirectoryMissing = "未设置项目文件夹";
    public const string DirectoryUnavailable = "项目目录不可用，请检查文件夹是否存在，或更换文件夹";

    public static bool IsDirectoryProblem(string reason) => reason is DirectoryMissing or DirectoryUnavailable;

    public static bool CanSelect(int alreadySelected, bool ready) =>
        ready && alreadySelected < WorkbenchLayout.MaxPanes;

    public static string LaunchButtonText(int readyCount, bool starting) =>
        starting ? StartingButton : "启动所选 " + readyCount + " 个项目";

    public static string DisabledReason(bool hasProject, int readySelectedCount)
    {
        if (!hasProject) return "还没有选项目";
        if (readySelectedCount <= 0) return "勾选要运行的项目";
        return "";
    }

    public static string SelectionLine(int selected) => "已选 " + selected + " / 最多 " + WorkbenchLayout.MaxPanes;

    public static string CapacityLine(int? remaining) =>
        remaining is null ? UnknownCapacity : "还可再开 " + remaining.Value + " 个";

    public static string PartialLaunchLine(int running, int missing, string reason) =>
        "当前运行 " + running + " / 最多 " + WorkbenchLayout.MaxPanes + "，还差 " + missing + "，因为" + reason;

    // Names the most recent removal next to the list; the undo action restores that one first.
    public static string RemovalLine(string name, int pending) =>
        "已移除「" + name + "」" + (pending > 1 ? "等 " + pending + " 个项目" : "") + "，项目文件保留。";
}
