namespace AgentLauncher.Core;

public sealed record WorkbenchResultsLayout
{
    public const double MinimumWidth = 240;
    public const double MaximumWidth = 560;
    public int SchemaVersion { get; init; } = 1;
    public double Width { get; init; } = 320;
    public bool Expanded { get; init; }

    public void Validate()
    {
        if (SchemaVersion != 1 || !double.IsFinite(Width) || Width < MinimumWidth || Width > MaximumWidth)
            throw new InvalidOperationException("结果面板布局版本或宽度无效，已保留原文件。");
    }
}
