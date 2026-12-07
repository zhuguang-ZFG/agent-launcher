using System.IO;
using AgentLauncher.Core;

namespace AgentLauncher.App;

// 本机启动界面的短句与项目列表操作。远程执行退场后从 Core 移入 App，并删除主机、同步相关文案。
internal static class LocalSurface
{
    public const string StartingButton = "正在启动…";
    public const string BackToStart = "回到起步页";
    public const string RestartPane = "重新启动";
    public const string CheckingCapacity = "正在检查";
    public const string UnknownCapacity = "暂不清楚";
    public const string NeedsRepair = "需要处理";
    public const string DirectoryMissing = "未设置项目文件夹";
    public const string DirectoryUnavailable = "项目目录不可用，请检查文件夹是否存在，或更换文件夹";
    public const string SharedDirectoryRisk = "大家在同一个文件夹里修改，能看到彼此的改动，也可能互相覆盖。";

    public static string CapDenied => "最多同时 " + WorkbenchLayout.MaxPanes + " 个";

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

// 本机项目列表：远程配置项只保留为历史记录，不参与本机启动与文件夹新增。
internal static class LocalProjectList
{
    public static IReadOnlyList<Slot> VisibleSlots(Draft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var visible = draft.Slots.Where(slot => slot.Enabled || HasConfiguration(slot)).ToArray();
        return visible.Length > 0 ? visible : draft.Slots.Take(1).ToArray();
    }

    public static IReadOnlyList<Slot> LocalSlotsForFolders(Draft draft, IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(folders);
        var selected = folders.Select(FolderKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ConfiguredLocalSlots(draft).Where(slot => selected.Contains(FolderKey(
            string.IsNullOrWhiteSpace(slot.Directory) ? draft.Project : slot.Directory))).ToArray();
    }

    public static Draft AddFolders(Draft source, IReadOnlyList<string> verifiedFolders, string preferredAgentId)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(verifiedFolders);
        source.Validate();
        if (!Agents.IsSupported(preferredAgentId)) throw new ArgumentException("请选择受支持的本机 Agent。", nameof(preferredAgentId));
        if (verifiedFolders.Any(folder => string.IsNullOrWhiteSpace(folder) || folder.Contains('\0') || !Path.IsPathFullyQualified(folder)))
            throw new ArgumentException("请选择有效的项目文件夹。", nameof(verifiedFolders));

        var known = ConfiguredLocalSlots(source)
            .Select(slot => string.IsNullOrWhiteSpace(slot.Directory) ? source.Project : slot.Directory)
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(FolderKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = verifiedFolders.Where(folder => known.Add(FolderKey(folder))).ToArray();
        var next = source.Copy();
        if (additions.Length == 0) return next;
        var reusable = next.Slots.Where(slot =>
                (!slot.Enabled && !HasConfiguration(slot))
                || (slot.Enabled && string.IsNullOrWhiteSpace(source.Project) && string.IsNullOrWhiteSpace(slot.Directory)
                    && !slot.RequiresDirectory && slot.RemoteHostId is null))
            .OrderByDescending(slot => slot.Enabled).ToArray();
        var reusedEnabled = reusable.Take(additions.Length).Count(slot => slot.Enabled);
        if (next.Slots.Count(slot => slot.Enabled) + additions.Length - reusedEnabled > WorkbenchLayout.MaxPanes)
            throw new InvalidOperationException($"最多同时运行 {WorkbenchLayout.MaxPanes} 个项目，请先取消部分项目。");
        if (next.Slots.Count + Math.Max(0, additions.Length - reusable.Length) > ResourcePolicy.MaxSlots)
            throw new InvalidOperationException("保存的项目配置已达到上限，请先移除不需要的项目。");

        var inherited = source.Slots
            .Where(slot => slot.RemoteHostId is null && slot.Profiles.ContainsKey(preferredAgentId))
            .OrderByDescending(slot => slot.Enabled && slot.AgentId == preferredAgentId)
            .ThenByDescending(slot => slot.AgentId == preferredAgentId)
            .ThenByDescending(slot => slot.Enabled)
            .Select(slot => slot.Profiles[preferredAgentId]).FirstOrDefault();
        for (var index = 0; index < additions.Length; index++)
        {
            var slot = index < reusable.Length ? reusable[index] : new Slot();
            if (index >= reusable.Length) next.Slots.Add(slot);
            var preserveConfiguration = HasConfiguration(slot);
            slot.Directory = additions[index];
            slot.RequiresDirectory = false;
            slot.Enabled = true;
            if (!preserveConfiguration)
            {
                slot.AgentId = preferredAgentId;
                if (inherited is not null) slot.Profiles[preferredAgentId] = inherited.Copy();
            }
        }
        next.Validate();
        return next;
    }

    private static bool HasConfiguration(Slot slot) =>
        slot.Directory.Length > 0 || slot.RequiresDirectory || slot.RemoteHostId is not null || slot.RemoteDirectory is not null
        || slot.CustomName is not null || slot.Note.Length > 0 || slot.Profiles.Count > 0;

    private static IEnumerable<Slot> ConfiguredLocalSlots(Draft draft) =>
        draft.Slots.Where(slot => slot.RemoteHostId is null && (slot.Enabled || HasConfiguration(slot)));

    private static string FolderKey(string folder) => folder.Replace('/', '\\').TrimEnd('\\');
}
