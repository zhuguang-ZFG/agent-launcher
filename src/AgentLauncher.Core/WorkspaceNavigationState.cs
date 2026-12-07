namespace AgentLauncher.Core;

public sealed record WorkspaceNavigationState
{
    public const double MinimumWidth = 160;
    public const double MaximumWidth = 320;
    public int SchemaVersion { get; init; } = 1;
    public double Width { get; init; } = 200;
    public bool Collapsed { get; init; }

    public void Validate()
    {
        if (SchemaVersion != 1 || !double.IsFinite(Width) || Width < MinimumWidth || Width > MaximumWidth)
            throw new InvalidOperationException("工作区布局版本或导航宽度无效，已保留原文件。");
    }
}
