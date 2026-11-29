namespace AgentLauncher.Core;

public static class ProjectLaunchList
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
        if (!Agents.IsSupported(preferredAgentId)) throw new ArgumentException("请选择 Omp、Codex 或 Claude Code。", nameof(preferredAgentId));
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
