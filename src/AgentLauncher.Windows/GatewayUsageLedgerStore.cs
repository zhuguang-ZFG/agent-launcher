using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

// Independent of the 500-row diagnostics ring. Every submitted inference has a durable pending record.
public sealed class GatewayUsageLedgerStore
{
    private readonly string? path;
    private readonly string mutexName;
    private GatewayUsageLedger? memory;
    public bool IsPersistent => path is not null;

    public GatewayUsageLedgerStore(string root) : this(Path.Combine(Path.GetFullPath(root), "gateway-usage-ledger.json"), true) { }
    internal GatewayUsageLedgerStore() : this(null, false) { }
    private GatewayUsageLedgerStore(string? path, bool persistent)
    {
        this.path = persistent ? path : null;
        mutexName = @"Local\AgentLauncher-gateway-ledger-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path?.ToUpperInvariant() ?? Guid.NewGuid().ToString("N"))));
    }

    public GatewayBudgetStatus GetStatus(GatewayBudgetPolicy? policy, DateTimeOffset? now = null)
    {
        try
        {
            return WithLock(() =>
            {
                var ledger = Read();
                var today = DateOnly.FromDateTime((now ?? DateTimeOffset.Now).LocalDateTime);
                if (ledger is not null && today < ledger.LatestDate) throw new InvalidDataException("系统日期早于账本最近日期。");
                var day = ledger?.Days.SingleOrDefault(day => day.Date == today);
                var result = GatewayBudgetGuard.EvaluateTotals(checked((day?.InputTokens ?? 0) + (day?.OutputTokens ?? 0)), day?.KnownUsd ?? 0,
                    day?.UsageUnknown != true, day?.CostUnknown != true, ledger?.Pending.Count(item => item.Date == today) ?? 0, policy ?? new());
                return result with { ImagesToday = day?.Images ?? 0 };
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OverflowException)
        {
            return new(false, true, 0, 0, "日账本不可读或日期回退；请修复账本后重启网关，不能按零用量继续。", false, false, 0, "budget_ledger_unavailable");
        }
    }

    public Guid BeginRequest(string modelAlias, GatewayBudgetPolicy? policy, DateTimeOffset? now = null, long? expectedImages = null) => WithLock(() =>
    {
        policy?.Validate();
        var at = now ?? DateTimeOffset.Now;
        var ledger = Read() ?? NewLedger(at);
        var day = Day(ledger, at);
        var status = GatewayBudgetGuard.EvaluateTotals(checked(day.InputTokens + day.OutputTokens), day.KnownUsd,
            !day.UsageUnknown, !day.CostUnknown, ledger.Pending.Count(item => item.Date == day.Date), policy ?? new());
        if (!status.Allowed) throw new InvalidDataException(status.ErrorCode);
        var price = GatewayBudgetGuard.MatchPricing(modelAlias, policy?.Pricing ?? []);
        if (expectedImages is { } images)
        {
            if (policy?.DailyTokenLimit is not null) throw new InvalidDataException("budget_usage_unit_unsupported");
            var expectedCost = ApiHubAdminUsageAccounting.ImageReservation(price, images);
            if (policy?.DailyUsdLimit is { } limit && day.KnownUsd + expectedCost > limit) throw new InvalidDataException("budget_exceeded");
        }
        else if (price?.PerImageUsd is not null) throw new InvalidDataException("budget_price_unit_mismatch");
        if (policy?.DailyUsdLimit is not null && price is null) throw new InvalidDataException("budget_price_missing");
        if (ledger.Pending.Count >= 16) throw new InvalidDataException("budget_accounting_unknown");
        var id = Guid.NewGuid();
        ledger.Pending.Add(new() { Id = id, Date = day.Date, Pricing = price });
        Save(ledger);
        return id;
    });

    public void CompleteRequest(Guid id, HubUsageLogEntry? entry) => WithLock(() =>
    {
        var ledger = Read() ?? throw new InvalidDataException("日账本缺失。");
        var pending = ledger.Pending.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("日账本在途请求缺失。");
        var day = ledger.Days.SingleOrDefault(item => item.Date == pending.Date);
        if (day is null) throw new InvalidDataException("日账本在途日期缺失。");
        var unbilled = entry is { ErrorCode: not null, InputTokens: null, OutputTokens: null, ImageCount: null or 0 };
        if (!unbilled)
        {
            var input = entry?.InputTokens is >= 0 ? entry.InputTokens.Value : 0;
            var output = entry?.OutputTokens is >= 0 ? entry.OutputTokens.Value : 0;
            day.InputTokens = checked(day.InputTokens + input); day.OutputTokens = checked(day.OutputTokens + output);
            day.Images = checked(day.Images + (entry?.ImageCount ?? 0));
            var known = ApiHubAdminUsageAccounting.Known(entry); var cost = ApiHubAdminUsageAccounting.Cost(entry, pending.Pricing);
            day.UsageUnknown |= !known; day.CostUnknown |= cost is null;
            if (cost is { } knownCost) day.KnownUsd += knownCost;
        }
        ledger.Pending.Remove(pending);
        Save(ledger);
        return true;
    });

    internal void CancelBeforeSubmission(Guid id) => WithLock(() =>
    {
        var ledger = Read() ?? throw new InvalidDataException("日账本缺失。");
        var pending = ledger.Pending.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("日账本在途请求缺失。");
        ledger.Pending.Remove(pending); Save(ledger); return true;
    });

    public (GatewayUsageDay? Day, int PendingRequests, GatewayLedgerReview Review) ReadReconciliationReview(DateTimeOffset? now = null) => WithLock(() =>
    {
        var full = path ?? throw new InvalidOperationException("核对需要持久日账本。");
        var ledger = Read(captureRevision: true, out var revision);
        var today = DateOnly.FromDateTime((now ?? DateTimeOffset.Now).LocalDateTime);
        if (ledger is not null && today < ledger.LatestDate) throw new InvalidDataException("系统日期早于账本最近日期。");
        return (ledger?.Days.SingleOrDefault(day => day.Date == today), ledger?.Pending.Count(item => item.Date == today) ?? 0,
            new GatewayLedgerReview(full, today, revision, GatewayLedgerScope.Day));
    });

    // The application must stop its gateway before the operator enters verified upstream totals.
    public void ReconcileToday(long inputTokens, long outputTokens, decimal totalUsd, DateTimeOffset? now = null) =>
        ReconcileCore(inputTokens, outputTokens, totalUsd, now, null);

    public void ReconcileReviewedToday(GatewayLedgerReview review, long inputTokens, long outputTokens, decimal totalUsd, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        ReconcileCore(inputTokens, outputTokens, totalUsd, now, review);
    }

    private void ReconcileCore(long inputTokens, long outputTokens, decimal totalUsd, DateTimeOffset? now, GatewayLedgerReview? review) => WithLock(() =>
    {
        var ledger = Read(review is not null, out var revision);
        var at = now ?? DateTimeOffset.Now;
        review?.RequireCurrent(path, DateOnly.FromDateTime(at.LocalDateTime), revision, GatewayLedgerScope.Day);
        ledger ??= NewLedger(at);
        var day = Day(ledger, at);
        if (inputTokens < day.InputTokens || outputTokens < day.OutputTokens || totalUsd < day.KnownUsd
            || inputTokens > long.MaxValue - outputTokens || inputTokens < 0 || outputTokens < 0)
            throw new InvalidDataException("核对后的总额不得低于已记录用量或费用。");
        day.InputTokens = inputTokens; day.OutputTokens = outputTokens; day.KnownUsd = totalUsd;
        day.UsageUnknown = false; day.CostUnknown = false; day.ReconciledAt = at;
        ledger.Pending.RemoveAll(item => item.Date == day.Date); Save(ledger); return true;
    });

    private static GatewayUsageLedger NewLedger(DateTimeOffset now) => new() { SchemaVersion = 1, LatestDate = DateOnly.FromDateTime(now.LocalDateTime), Days = [], Pending = [] };
    private static GatewayUsageDay Day(GatewayUsageLedger ledger, DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.LocalDateTime);
        if (date < ledger.LatestDate) throw new InvalidDataException("系统日期早于账本最近日期，不能重置预算。");
        ledger.LatestDate = date;
        // Requests expire after 15 minutes. Older unresolved reservations become unknown history;
        // they are never interpreted as zero cost and cannot consume unbounded pending slots.
        foreach (var stale in ledger.Pending.Where(item => item.Date < date.AddDays(-1)).ToArray())
        {
            var previous = ledger.Days.Single(item => item.Date == stale.Date);
            previous.UsageUnknown = true; previous.CostUnknown = true; ledger.Pending.Remove(stale);
        }
        var day = ledger.Days.SingleOrDefault(item => item.Date == date);
        if (day is not null) return day;
        while (ledger.Days.Count >= 32)
        {
            var oldest = ledger.Days.Where(item => !ledger.Pending.Any(pending => pending.Date == item.Date)).OrderBy(item => item.Date).FirstOrDefault()
                ?? throw new InvalidDataException("未完成账本超出保留范围。");
            ledger.Days.Remove(oldest);
        }
        day = new() { Date = date, InputTokens = 0, OutputTokens = 0, KnownUsd = 0, UsageUnknown = false, CostUnknown = false };
        ledger.Days.Add(day); return day;
    }

    private GatewayUsageLedger? Read() => Read(captureRevision: false, out _);
    private GatewayUsageLedger? Read(bool captureRevision, out GatewayLedgerFileRevision? revision)
    {
        revision = null;
        if (path is null) return memory is null ? null : JsonSerializer.Deserialize<GatewayUsageLedger>(JsonSerializer.SerializeToUtf8Bytes(memory, Store.Json), Store.Json);
        var backup = File.Exists(path + ".bak");
        if (backup) _ = ReadFile(path + ".bak", captureRevision: false, out _);
        if (!File.Exists(path))
        {
            if (backup || Directory.Exists(path)) throw new InvalidDataException("日账本主文件缺失或不是文件。");
            return null;
        }
        return ReadFile(path, captureRevision, out revision);
    }
    private static GatewayUsageLedger ReadFile(string file, bool captureRevision, out GatewayLedgerFileRevision? revision)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, captureRevision ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 65536) throw new InvalidDataException("日账本超过大小边界。");
        revision = captureRevision ? GatewayLedgerFileRevision.Capture(stream) : null;
        try
        {
            using var document = JsonDocument.Parse(stream);
            ValidateUnique(document.RootElement);
            var ledger = document.RootElement.Deserialize<GatewayUsageLedger>(Store.Json) ?? throw new InvalidDataException("日账本为空。");
            ledger.Validate(); return ledger;
        }
        catch (JsonException error) { throw new InvalidDataException("日账本损坏或字段缺失。", error); }
    }
    private static void ValidateUnique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("日账本字段重复。");
                ValidateUnique(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) ValidateUnique(item);
    }
    private void Save(GatewayUsageLedger ledger)
    {
        ledger.Validate();
        if (path is null) memory = ledger;
        else Store.Save(path, ledger);
    }
    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, mutexName);
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("网关日账本正在写入。");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
