using System.Text;

namespace AgentLauncher.Core;

/// <summary>User-facing task text and ordering. Delivery adapters opt in explicitly to using the brief as one argv value.</summary>
public static class TaskUsability
{
    public static string StateLabel(string state) => state switch
    {
        "Running" => "运行中", "Review" => "等待验收", "Completed" => "已完成", "Failed" => "失败", "Cancelled" => "已取消",
        "Pending" => "等待终端领取", "Creating" => "正在创建进程", "Started" => "已启动", "Exited" => "主进程已退出，等待核对", "NeedsReconciliation" => "需要核对占用",
        "Settled" => "全部进程已退出", "Revoked" => "未启动，预约已撤销", "FailedBeforeStart" => "启动前失败",
        "Disconnected" => "连接断开（远程进程可能仍运行）", "Reattaching" => "正在重新挂接（占用保留）", _ => state
    };

    public static QueueEntry[] OrderedQueue(TaskBook book) => book.Queue.OrderByDescending(entry => entry.Priority).ThenBy(entry => entry.Sequence).ToArray();

    public static string Brief(TaskCard task)
    {
        var text = new StringBuilder().AppendLine("任务：" + task.Name).AppendLine("项目：" + task.Project);
        if (task.Description.Length > 0) text.AppendLine().AppendLine(task.Description);
        if (task.Acceptance.Count > 0)
        {
            text.AppendLine().AppendLine("验收要求：");
            foreach (var item in task.Acceptance) text.AppendLine("- " + item.Text);
        }
        return text.ToString().TrimEnd();
    }

    public static string CloseQueueNotice(int waiting, bool dispatching) => waiting > 0
        ? $"还有 {waiting} 项等待执行。关闭启动器会暂停后续排队并结束已运行的 Agent 和工具进程；项目文件与历史保留。重新打开后需要点「继续执行」。\n选择“否”可继续运行；如需稍后退出并保留任务，请先选择「后台运行」。\n\n关闭启动器并结束任务？"
        : dispatching ? "当前正在处理启动。关闭启动器会停止后续准备并结束已运行的 Agent 和工具进程；项目文件与历史保留。\n选择“否”可继续运行；如需稍后退出并保留任务，请先选择「后台运行」。\n\n关闭启动器并结束任务？" : "";

    public static string SessionGuide(string agentId) => agentId switch
    {
        "chipdeck" => "1. 回到本次任务原来的 ChipDeck 终端，查看退出时给出的会话标识或会话文件。\n2. 核对项目目录和对话内容，复制完整会话标识；如果产品提示的是会话文件路径，请复制完整路径。\n3. 仅粘贴会话标识或路径，不粘贴整条启动命令。任务编号不是会话 ID。",
        _ => "请从原 Agent 的会话信息或保存记录中取得会话标识，核对项目和对话后再填写。不要填写任务编号，也不要粘贴整条启动命令。"
    };
}
