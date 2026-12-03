using System.Windows;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private void AgentDiscoveryDetailsClick(object sender, RoutedEventArgs e)
    {
        var expanded = AgentDiscoveryDetails.Visibility != Visibility.Visible;
        AgentDiscoveryDetails.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        AgentDiscoveryDetailsButton.Content = expanded ? "收起详情" : "检测详情";
        if (expanded) UpdateDiscoveryFeedback();
    }

    private void UpdateDiscoveryFeedback()
    {
        if (EnvironmentSummaryText is null) return;
        var expanded = AgentDiscoveryDetails.Visibility == Visibility.Visible;
        if (discoveredInstalls.Count == 0)
        {
            EnvironmentSummaryText.Text = discovering ? "正在查找本机 CLI…" : discoveryScanFailed ? "本机 CLI 查找未完成" : "自动识别本机 CLI";
            EnvironmentSummaryText.ToolTip = null;
            if (expanded) AgentDiscoveryDetailsText.Text = "尚无检测结果。可点击「重新查找」；查找不会运行 Agent。";
            return;
        }

        var found = new List<string>();
        List<string>? rejected = expanded ? [] : null;
        List<string>? missing = expanded ? [] : null;
        var rejectedCount = 0;
        foreach (var agent in Agents.Catalog(config.CustomAgents))
        {
            if (!discoveredInstalls.TryGetValue(agent.Id, out var result)) continue;
            if (result.UsablePaths.Count > 0) found.Add(agent.Name);
            else if (result.Rejection is { } reason)
            {
                rejectedCount++;
                rejected?.Add($"{agent.Name}：{reason}");
            }
            else missing?.Add(agent.Name);
        }

        var summary = found.Count > 0 ? $"已找到命令：{found.Count} 款" : "未找到可用命令";
        if (rejectedCount > 0) summary += $" · {rejectedCount} 款命令不可用";
        if (discovering) summary += " · 正在重新查找";
        else if (discoveryScanFailed) summary += " · 显示上次结果";
        EnvironmentSummaryText.Text = summary;
        const string notProbed = "版本与登录状态未验证。";
        var available = found.Count > 0 ? "已找到命令：" + string.Join("、", found) + " · " + notProbed : null;
        EnvironmentSummaryText.ToolTip = available;
        if (!expanded) return;

        var details = new List<string>();
        if (discoveryScanFailed && !discovering) details.Add("本次查找未完成，以下为上次结果。");
        if (available is not null) details.Add(available);
        if (rejected is { Count: > 0 }) details.Add("找到但不可用：\n" + string.Join("\n", rejected));
        if (missing is { Count: > 0 }) details.Add("未找到命令：" + string.Join("、", missing));
        details.Add("已安装但没找到时，可在项目的「程序与参数」中选择实际入口。安装或修复后，点击「重新查找」。");
        AgentDiscoveryDetailsText.Text = string.Join("\n\n", details);
    }
}
