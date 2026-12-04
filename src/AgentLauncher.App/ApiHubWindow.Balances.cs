using System.Globalization;
using AgentLauncher.Core;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private Task RefreshBalancesAsync() => RefreshBalancesAsync(showDialog: true);

    internal async Task<HubQuotaBalanceSummary?> RefreshBalancesAsync(bool showDialog)
    {
        var accountsToRead = session.State.Accounts.Where(account => account.Enabled).Select(account => account.Copy()).ToArray();
        if (accountsToRead.Length == 0)
        {
            status.Text = "没有已启用账号；请先添加账号、登录并确认身份。";
            return null;
        }
        var items = new List<HubQuotaBalanceItem>();
        var rows = new List<string>();
        for (var index = 0; index < accountsToRead.Length; index++)
        {
            var account = accountsToRead[index];
            status.Text = $"正在读取余额 {index + 1}/{accountsToRead.Length}：{account.Name}";
            try
            {
                var item = await session.Client.ReadBalanceAsync(account, Token);
                items.Add(item);
                var remaining = item.Unlimited ? "不限额（不计入有限余额合计）" : FormatBalance(item.RemainingUsd);
                var used = item.UsedUsd is { } value ? FormatBalance(value) : "未知（站点未提供可识别字段）";
                rows.Add($"{item.Name} · {(item.IsReferenceEstimate ? "默认折算参考" : "站点金额")}\n  剩余：{remaining}；已用：{used}\n  {item.Basis}");
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
                rows.Add(account.Name + " · 已取消，未取得余额");
                foreach (var pending in accountsToRead.Skip(index + 1)) rows.Add(pending.Name + " · 未读取（已取消）");
                break;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Client errors are redacted. Failed accounts contribute no numeric value.
                rows.Add(account.Name + " · 读取失败\n  " + (error is System.IO.IOException or System.IO.InvalidDataException
                    ? error.Message : "无法读取，请检查浏览器登录、账号身份或原站接口。"));
            }
        }
        var summary = new HubQuotaBalanceSummary(accountsToRead.Length, items.Count,
            items.Where(item => !item.Unlimited).Sum(item => item.RemainingUsd), items.Where(item => item.UsedUsd is not null).Sum(item => item.UsedUsd!.Value), items.ToArray());
        var missing = summary.TotalAccounts - summary.AccountsWithQuota;
        var unknownUsed = items.Count(item => item.UsedUsd is null);
        var remainingTotal = items.Any(item => !item.Unlimited) ? FormatBalance(summary.TotalRemainingQuotaUsd) : "未知（没有可汇总的有限余额）";
        var usedTotal = items.Any(item => item.UsedUsd is not null) ? FormatBalance(summary.TotalUsedQuotaUsd) : "未知（没有已用金额）";
        var heading = $"已读取 {summary.AccountsWithQuota}/{summary.TotalAccounts} 个启用账号；失败或未完成 {missing} 个。\n已读取的有限余额参考合计：{remainingTotal}；已知已用参考合计：{usedTotal}。\n已用未知 {unknownUsed} 个；失败/未知/不限额不会折成 0 加入对应合计。\n\nNew API 默认按 500000 quota = 1 USD 折算，仅作参考，站点倍率可能不同。Sub2API 读取 balance。各站余额不可互相转移，此处不是可直接消费的钱包总额。\n\n";
        if (showDialog) ShowReportDialog("账号余额汇总", heading + string.Join("\n\n", rows));
        status.Text = $"余额已读取 {items.Count}/{accountsToRead.Length} 个账号；失败或未完成 {missing} 个，明细中列出原因。";
        return summary;
    }

    private static string FormatBalance(decimal amount) => "$" + amount.ToString("0.######", CultureInfo.InvariantCulture);
}
