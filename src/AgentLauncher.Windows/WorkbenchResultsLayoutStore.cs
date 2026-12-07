using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class WorkbenchResultsLayoutStore
{
    private readonly string path = Store.FilePath("workbench-results-layout.json");

    public WorkbenchResultsLayout Load() => Store.WithFileLock(path, () =>
    {
        var state = Store.Read<WorkbenchResultsLayout>(path);
        if (state is null && File.Exists(path)) throw new InvalidDataException("结果面板布局内容为空，已保留原文件。");
        state ??= new();state.Validate();return state;
    });

    public void Save(WorkbenchResultsLayout state)
    {
        state.Validate();
        Store.WithFileLock(path, () => { _ = Load();Store.Save(path, state);return true; });
    }
}
