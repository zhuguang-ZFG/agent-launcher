using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class WorkspaceNavigationStore
{
    private readonly string path;

    public WorkspaceNavigationStore(string key)
    {
        if (key.Length is < 1 or > 48 || key.Any(c => c is not (>= 'a' and <= 'z') and not '-'))
            throw new ArgumentException("工作区布局标识无效。", nameof(key));
        path = Store.FilePath("workspace-navigation-" + key + ".json");
    }

    public WorkspaceNavigationState Load() => Store.WithFileLock(path, () =>
    {
        var state = Store.Read<WorkspaceNavigationState>(path);
        if (state is null && File.Exists(path)) throw new InvalidDataException("工作区布局内容为空，已保留原文件。");
        state ??= new();
        state.Validate();
        return state;
    });

    public void Save(WorkspaceNavigationState state)
    {
        state.Validate();
        Store.WithFileLock(path, () =>
        {
            // Do not replace newer or damaged preferences written by another instance.
            _ = Load();
            Store.Save(path, state);
            return true;
        });
    }
}
