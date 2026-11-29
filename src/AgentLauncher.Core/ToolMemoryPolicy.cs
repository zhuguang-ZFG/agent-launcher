namespace AgentLauncher.Core;

public enum ToolMemoryStatus { Ready, ReadingsUnavailable, GuardUnavailable, JobPressure, PoolPressure, SystemPressure }

public sealed record ToolMemoryDecision(bool Allowed, string Reason, ToolMemoryStatus Status)
{
    public bool Retryable => !Allowed && Status is ToolMemoryStatus.JobPressure or ToolMemoryStatus.PoolPressure or ToolMemoryStatus.SystemPressure;
}

/// <summary>Early backpressure, not a replacement for the kernel hard limit.</summary>
public static class ToolMemoryPolicy
{
    public static ToolMemoryDecision Check(MemorySnapshot sample, ulong limit, ulong? used, ulong? poolLimit,
        ulong? poolUsed, ulong physicalFloor, ulong commitFloor)
    {
        if (!ResourcePolicy.IsSampleValid(sample) || used is null || limit == 0 || (poolLimit.HasValue && (poolLimit == 0 || poolUsed is null)))
            return new(false, "内存读数暂不可用，暂停新增工具；稍后重试，已有工作继续运行。", ToolMemoryStatus.ReadingsUnavailable);
        var itemReserve = Math.Max(512 * ResourcePolicy.MiB, limit / 4);
        if (used >= limit || limit - used < itemReserve)
            return new(false, "该任务内存余量不足，已提前暂停新增工具，避免触及硬上限。请等待已有工具结束后串行重试；持续不足时保存会话，调高该项上限后续接。", ToolMemoryStatus.JobPressure);
        if (poolLimit is > 0 && (poolUsed >= poolLimit || poolLimit - poolUsed < Math.Max(itemReserve, poolLimit.Value / 4)))
            return new(false, "共享池内存余量不足，已暂停新增工具。请等待池内已有工具结束后重试。", ToolMemoryStatus.PoolPressure);
        // A fresh tool needs growth room above the system floor, not merely a sample that
        // has not crossed it yet. Subtract only after checking the floor to avoid overflow.
        // A larger task cap does not imply a larger next tool. This is a sample check,
        // not a reservation for concurrent tool allocations.
        const ulong systemGrowthReserve = 512 * ResourcePolicy.MiB;
        if (sample.Available < physicalFloor || sample.Available - physicalFloor < systemGrowthReserve
            || sample.CommitAvailable < commitFloor || sample.CommitAvailable - commitFloor < systemGrowthReserve)
            return new(false, "整机内存不足以在保留余量之上启动新工具，已提前暂停新增工具。请等待已有工作结束或释放内存后重试。", ToolMemoryStatus.SystemPressure);
        return new(true, "内存余量充足", ToolMemoryStatus.Ready);
    }
}
