namespace AgentLauncher.Core;

public static class ToolRecovery
{
    // Older runners published a failed sample as a blocked tool. Keep the marker readable,
    // but neither marker is proof that the extension finally rejected the tool call.
    public const string BlockedMarker = "上次工具被内存检查拦截：";
    public const string CheckFailedMarker = "最近工具内存检查未通过：";
    public const string ContinuePrompt = "请先核对原终端：上次工具是否仍在等待、已经执行或明确被拒绝。启动器显示的是内存检查结果，不代表工具的最终结果；禁止重发仍在等待中的步骤。仅对明确在执行前被拒绝、且尚未执行的步骤串行重试一次；已执行或结果不明的步骤先核对，不能重复写入。若内存检查仍拒绝，请停止并说明原因，不要绕过保护或循环重试。";

    public static string DescribeCheck(Admission decision) => decision.Allowed
        ? "最近一次工具内存检查已通过；这不代表工具已执行或已完成"
        : CheckFailedMarker + decision.Reason + "；这是采样结果，工具可能仍在等待或已恢复，不代表工具的最终结果，请核对原终端。";

    // This offers a verification prompt only; callers must not infer a stopped tool or replay it.
    public static bool CanOffer(ControlEntry entry) => entry.State == "Started"
        && entry.Plan.AgentId == "chipdeck" && (entry.Detail.Contains(CheckFailedMarker, StringComparison.Ordinal)
            || entry.Detail.Contains(BlockedMarker, StringComparison.Ordinal));
}
