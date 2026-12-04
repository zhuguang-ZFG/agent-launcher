using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ProxyCenterWindow
{
    private readonly ListBox connections = new() { MinHeight = 140, MaxHeight = 320, DisplayMemberPath = nameof(ClashConnectionInfo.Host) };
    private readonly TextBlock connectionSummary = Note("请先启动内核并刷新连接。");
    private readonly TextBlock connectionDetails = Note("");
    private Button? closeConnection;
    private Button? closeAllConnections;

    private UIElement BuildConnections()
    {
        var panel = Stack();
        closeConnection = Button("关闭所选连接", () => CloseConnectionsAsync(all: false));
        closeAllConnections = Button("关闭全部连接", () => CloseConnectionsAsync(all: true));
        panel.Children.Add(Row(Button("刷新连接", RefreshConnectionsAsync), closeConnection, closeAllConnections));
        panel.Children.Add(connectionSummary);
        panel.Children.Add(connectionDetails);
        AutomationProperties.SetName(connections, "当前内核连接");
        panel.Children.Add(connections);
        panel.Children.Add(Note("关闭全部会请求内核关闭当时的所有连接；回读时，区分上次列表中的连接和此后出现的连接。"));
        connections.SelectionChanged += (_, _) => DescribeConnection();
        DescribeConnection();
        return panel;
    }

    private void DescribeConnection()
    {
        SyncConnectionActions();
        if (connections.SelectedItem is not ClashConnectionInfo item)
        {
            connectionDetails.Visibility = Visibility.Collapsed;
            return;
        }
        connectionDetails.Text = $"所选连接：{item.Host} · {item.Network} · {item.Type}\n"
            + $"规则：{item.Rule} · 路由：{item.Chain}\n上传 {item.UploadBytes:N0} B · 下载 {item.DownloadBytes:N0} B · ID：{item.Id}";
        connectionDetails.Visibility = Visibility.Visible;
    }

    private void SyncConnectionActions()
    {
        var canClose = !busy && !closing && session is { Completion.IsCompleted: false };
        if (closeConnection is not null) closeConnection.IsEnabled = canClose && connections.SelectedItem is ClashConnectionInfo;
        if (closeAllConnections is not null) closeAllConnections.IsEnabled = canClose && connections.Items.Count > 0;
    }

    private void ResetConnectionView(string message)
    {
        connections.ItemsSource = null;
        connectionSummary.Text = message;
        DescribeConnection();
    }

    private async Task RefreshConnectionsAsync()
    {
        var active = RequireSession();
        try { ShowConnections(await active.Controller.ConnectionsAsync(lifetime.Token)); }
        catch (Exception ex) when (ConnectionRequestFailed(ex))
        {
            ResetConnectionView("连接列表读取失败，请刷新后再操作。");
            throw new IOException("读取连接列表失败：" + ex.Message, ex);
        }
        status.Text = "已读取内核连接。";
    }

    private async Task CloseConnectionsAsync(bool all)
    {
        var active = RequireSession();
        if (connections.ItemsSource is not IReadOnlyList<ClashConnectionInfo> before || before.Count == 0)
            throw new InvalidOperationException("请先刷新连接。");
        var selected = connections.SelectedItem as ClashConnectionInfo;
        if (!all && selected is null) throw new InvalidOperationException("请选择连接。");
        var target = all ? "全部连接" : $"连接「{selected!.Host}」";
        try { await active.Controller.CloseConnectionAsync(all ? null : selected!.Id, lifetime.Token); }
        catch (Exception ex) when (ConnectionRequestFailed(ex))
        {
            ResetConnectionView("关闭请求未获确认，请刷新连接列表。");
            throw new IOException($"内核未确认关闭{target}的请求：{ex.Message}", ex);
        }

        ClashConnectionsSnapshot snapshot;
        try { snapshot = await active.Controller.ConnectionsAsync(lifetime.Token); }
        catch (Exception ex) when (ConnectionRequestFailed(ex))
        {
            ResetConnectionView("关闭结果未确认，请刷新连接列表。");
            throw new IOException($"内核已接收关闭{target}的请求，但无法核对结果：{ex.Message}", ex);
        }
        ShowConnections(snapshot);
        if (!all)
        {
            status.Text = snapshot.Connections.Any(c => c.Id == selected!.Id)
                ? $"{target}仍在列表中，未确认关闭。" : $"{target}已不在内核连接列表中。";
            return;
        }

        var originalIds = new HashSet<string>(before.Select(c => c.Id), StringComparer.Ordinal);
        var remaining = snapshot.Connections.Count(c => originalIds.Contains(c.Id));
        status.Text = $"回读：原有 {before.Count - remaining} 条已不在列表，仍有 {remaining} 条；另有 {snapshot.Connections.Count - remaining} 条不在原列表中。";
    }

    private void ShowConnections(ClashConnectionsSnapshot snapshot)
    {
        var selected = (connections.SelectedItem as ClashConnectionInfo)?.Id;
        connections.ItemsSource = snapshot.Connections;
        if (selected is not null) connections.SelectedItem = snapshot.Connections.FirstOrDefault(c => c.Id == selected);
        connectionSummary.Text = $"当前 {snapshot.Connections.Count} 条 · 累计上传 {snapshot.UploadTotalBytes:N0} B · 下载 {snapshot.DownloadTotalBytes:N0} B";
        DescribeConnection();
    }

    private static bool ConnectionRequestFailed(Exception ex) =>
        ex is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException;
}
