namespace AgentLauncher.Core;

public static class ExecutionSupport
{
    public const string LocalOnlyMessage = "远程 Agent 已停用；当前仅支持本机 Agent。原远程历史保留，请添加本机项目并选择本地文件夹。";

    public static void RequireLocal(LaunchItem? plan)
    {
        if (plan?.RemoteExecution is not null || plan?.Command?.Adapter == "remote")
            throw new InvalidDataException(LocalOnlyMessage);
    }
}
