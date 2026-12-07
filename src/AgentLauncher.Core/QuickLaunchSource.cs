namespace AgentLauncher.Core;

/// <summary>Frozen provenance of a retired quick-launch import; retained so existing task books still validate and load.</summary>
public sealed record QuickLaunchSource(string Key, Guid SlotId, int Position, string WorkspaceKey, string WorktreeRoot, bool IsolateWorkspace)
{
    public void Validate()
    {
        if (Key is null || Key.Length != 64 || !Key.All(Uri.IsHexDigit)) throw new InvalidDataException("快捷启动来源标识无效。");
        if (SlotId == Guid.Empty) throw new InvalidDataException("快捷启动来源缺少启动项身份。");
        if (Position is < 1 or > ResourcePolicy.MaxSlots) throw new InvalidDataException("快捷启动来源位置超出范围。");
        if (string.IsNullOrWhiteSpace(WorkspaceKey) || WorkspaceKey.Contains('\0')) throw new InvalidDataException("快捷启动来源工作目录标识无效。");
        if (WorktreeRoot is null || WorktreeRoot.Contains('\0')) throw new InvalidDataException("快捷启动来源工作目录根无效。");
    }
}
