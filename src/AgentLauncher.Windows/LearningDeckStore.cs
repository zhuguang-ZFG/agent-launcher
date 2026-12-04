using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class LearningDeckState
{
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; }

    public LearningDeckState Copy() => new() { SchemaVersion = SchemaVersion, Revision = Revision, Flashcards = Flashcards.Select(c => c.Copy()).ToList(), Tracks = Tracks.Select(t => t.Copy()).ToList(), TotalReviews = TotalReviews, LastReviewedUtc = LastReviewedUtc };
    public List<LearningFlashcard> Flashcards { get; set; } = [];
    public List<LearningTrack> Tracks { get; set; } = [];
    public int TotalReviews { get; set; }
    public DateTimeOffset? LastReviewedUtc { get; set; }
}

public static class LearningDeckStore
{
    public static string DefaultStorePath() => Path.Combine(Store.Root, "learning-deck.json");

    public static LearningDeckState LoadOrCreateDefault(string? path = null)
    {
        var target = Path.GetFullPath(path ?? DefaultStorePath());
        return WithDeckLock(target, () => ReadExisting(target) ?? CreateDefaultState());
    }

    private static LearningDeckState? ReadExisting(string target)
    {
        try
        {
            var state = Store.Read<LearningDeckState>(target);
            if (state is not null) Validate(state);
            return state;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"学习库无法读取，已保留原文件。请备份并修复 {target}，或从已验证的备份恢复。", ex);
        }
    }

    public static void Validate(LearningDeckState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.SchemaVersion != 1 || state.Revision < 0 || state.TotalReviews < 0)
            throw new InvalidDataException("学习库版本或复习统计无效。");
        if (state.Flashcards is null || state.Tracks is null || state.Flashcards.Count > 10000 || state.Tracks.Count > 500
            || state.Flashcards.Any(c => c is null) || state.Tracks.Any(t => t is null))
            throw new InvalidDataException("学习库列表无效或超出容量（10000 张卡片 / 500 条路线）。");
        if (state.Flashcards.Select(c => c.Id).Distinct().Count() != state.Flashcards.Count
            || state.Tracks.Select(t => t.Id).Distinct().Count() != state.Tracks.Count)
            throw new InvalidDataException("学习库包含重复标识。");
        foreach (var card in state.Flashcards) card.Validate();
        foreach (var track in state.Tracks) track.Validate();
    }

    public static void Save(LearningDeckState state, string? path = null)
    {
        Validate(state);
        var target = Path.GetFullPath(path ?? DefaultStorePath());
        WithDeckLock(target, () =>
        {
            var previous = ReadExisting(target);
            if (previous is not null && previous.Revision != state.Revision)
                throw new IOException("学习库已在另一个窗口更新。请重新打开学习中心再操作。");
            var next = state.Copy();
            next.Revision = checked(state.Revision + 1);
            if (JsonSerializer.SerializeToUtf8Bytes(next, Store.Json).Length > 8 * 1024 * 1024)
                throw new InvalidDataException("学习库超过 8 MiB，请先导出并精简内容。");
            Store.Save(target, next);
            state.Revision = next.Revision;
            return true;
        });
    }

    public static LearningDeckState Import(string path)
    {
        return ReadExisting(Path.GetFullPath(path)) ?? throw new FileNotFoundException("学习库导入文件不存在。", path);
    }

    public static void Export(LearningDeckState state, string path)
    {
        Validate(state);
        if (Path.GetFullPath(path).Equals(Path.GetFullPath(DefaultStorePath()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("导出目标不能覆盖正在使用的学习库。");
        Store.Save(Path.GetFullPath(path), state);
    }

    private static T WithDeckLock<T>(string path, Func<T> operation)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\AgentLauncher-learning-" + hash);
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(2)); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("学习库正在更新，请稍后重试。");
        try { return operation(); } finally { mutex.ReleaseMutex(); }
    }

    public static LearningDeckState CreateDefaultState() => new()
    {
        Flashcards =
        [
            new() { Topic = "OMP / Pi 架构", Question = "OMP config.yml 中的 modelRoles（slow/plan/commit/task）有什么作用？", Answer = "按任务复杂度将不同阶段自动路由到最合适的模型与思考深度（如 plan 用高推理模型，commit/smol 用低延迟高性价比模型）。" },
            new() { Topic = "MCP 协议", Question = "MCP 的 stdio 与 Streamable HTTP (http/sse) 两种传输方式有什么区别？", Answer = "stdio 通过本地子进程标准输入输出通信，适合本机工具；http/sse 通过 HTTP 端点通信，适合远程服务或守护进程。" },
            new() { Topic = "STM32 DMA", Question = "双缓冲模式下如何避免 CPU 读取与 DMA 写入竞争同一块内存？", Answer = "使用 HT (Half-Transfer) 和 TC (Transfer-Complete) 中断交替处理前半/后半缓冲区，或配置 M0AR/M1AR 双目标地址。" },
            new() { Topic = "Modbus CRC16", Question = "Modbus RTU 帧末尾 2 字节 CRC16 的字节序是什么？", Answer = "低字节在前，高字节在后（Little-Endian），多项式 0xA001（0x8005 反转）。" }
        ],
        Tracks =
        [
            new()
            {
                Topic = "AI Agent 工程化与提示词架构",
                TargetStack = "OMP / Pi / Claude Code / MCP",
                Chapters =
                [
                    new() { Title = "1. 多模型角色路由 (modelRoles)", Objectives = ["理解 slow/plan/smol/commit 角色拆分", "配置 fallback 与思考强度"], Completed = true },
                    new() { Title = "2. MCP 工具生态与安全隔离", Objectives = ["编写 stdio MCP Server", "管理敏感环境变量与只读权限"], Completed = false },
                    new() { Title = "3. Skills 与 Hooks 工作流", Objectives = ["编写标准 SKILL.md", "利用 Hook 做质量门禁与上下文压缩"], Completed = false }
                ]
            },
            new()
            {
                Topic = "嵌入式 RTOS 与底层通信",
                TargetStack = "STM32 / FreeRTOS / Modbus",
                Chapters =
                [
                    new() { Title = "1. DMA 双缓冲与环形队列", Objectives = ["掌握空闲中断 + DMA 不定长接收"], Completed = false },
                    new() { Title = "2. 协议帧校验与 HardFault 定位", Objectives = ["解析 LR/PC 栈帧", "验证 Modbus CRC16"], Completed = false }
                ]
            }
        ]
    };
}
