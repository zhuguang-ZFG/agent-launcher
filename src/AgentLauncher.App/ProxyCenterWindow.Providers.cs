using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ProxyCenterWindow
{
    private readonly ComboBox providerKind = new() { ItemsSource = new[] { "节点供应商", "规则供应商" }, SelectedIndex = 0, MinWidth = 180 };
    private readonly ComboBox providerNames = new() { MinWidth = 220, IsEnabled = false };
    private readonly TextBlock providerDetails = Note("请先启动内核并读取供应商。");
    private readonly TextBox providerOutput = Output();
    private Button? providerUpdate;
    private ProviderSnapshot? providerSnapshot;
    private long providerRevision;

    private sealed record ProviderScope(ClashOwnedSession Session, ClashProfileEntry Profile, bool Rules, long Revision);
    private sealed record ProviderState(string Vehicle, int? Count, DateTimeOffset? UpdatedAt);
    private sealed record ProviderSnapshot(ProviderScope Scope, Dictionary<string, ProviderState> States);

    private UIElement BuildProviders()
    {
        var panel = Stack();
        panel.Children.Add(Field("供应商类型", providerKind));
        panel.Children.Add(Field("供应商", providerNames));
        panel.Children.Add(providerDetails);
        providerUpdate = Button("更新所选供应商", UpdateProviderAsync);
        panel.Children.Add(Row(Button("读取供应商", ReadProvidersAsync), providerUpdate));
        var diagnostics = Stack();
        diagnostics.Children.Add(Row(Button("查看规则", async () => providerOutput.Text = Pretty(await RequireSession().Controller.RulesAsync(lifetime.Token))),
            Button("查看运行配置", async () => providerOutput.Text = Pretty(await RequireSession().Controller.ConfigsAsync(lifetime.Token)))));
        diagnostics.Children.Add(providerOutput);
        panel.Children.Add(Fold("规则与运行配置详情", diagnostics, expanded: true));
        providerKind.SelectionChanged += (_, _) => ResetProviderView("供应商类型已切换，请重新读取。");
        providerNames.SelectionChanged += (_, _) => DescribeProviderSelection();
        SyncProviderAction();
        return panel;
    }

    private void ResetProviderView(string message)
    {
        providerRevision++;
        providerSnapshot = null;
        providerNames.ItemsSource = null;
        providerNames.IsEnabled = false;
        providerDetails.Text = message;
        providerOutput.Clear();
        SyncProviderAction();
    }

    private bool IsCurrent(ProviderScope scope) => providerRevision == scope.Revision && ProviderRuntimeMatches(scope);

    private void SyncProviderAction()
    {
        if (providerUpdate is not null)
            providerUpdate.IsEnabled = !busy && providerNames.SelectedItem is string name && providerSnapshot is { } snapshot
                && IsCurrent(snapshot.Scope) && snapshot.States.ContainsKey(name);
    }

    private void DescribeProviderSelection()
    {
        SyncProviderAction();
        if (providerSnapshot is not { } snapshot) return;
        var kind = snapshot.Scope.Rules ? "规则" : "节点";
        var profile = snapshot.Scope.Profile.Name;
        if (providerNames.SelectedItem is not string name || !snapshot.States.TryGetValue(name, out var state))
        {
            providerDetails.Text = snapshot.States.Count == 0 ? $"运行配置「{profile}」没有{kind}供应商。" : $"运行配置「{profile}」 · {snapshot.States.Count} 个{kind}供应商，请选择一项。";
            return;
        }
        var count = state.Count?.ToString("N0") ?? "未报告";
        var updated = state.UpdatedAt?.ToLocalTime().ToString("G") ?? "未报告";
        providerDetails.Text = ClashOwnedSession.SanitizeLog($"运行配置「{profile}」 · {state.Vehicle}\n{kind}数：{count} · 更新时间：{updated}");
    }

    private async Task ReadProvidersAsync()
    {
        var active = RequireSession();
        var selected = providerNames.SelectedItem as string;
        ResetProviderView("正在读取当前运行配置的供应商…");
        var scope = new ProviderScope(active, active.Profile, providerKind.SelectedIndex == 1, providerRevision);
        try
        {
            var states = await ReadProviderStatesAsync(scope);
            if (IsCurrent(scope)) PublishProviderStates(scope, states, selected);
        }
        catch (Exception ex) when (IsProviderRequestFailure(ex))
        {
            if (!IsCurrent(scope)) return;
            providerDetails.Text = "读取供应商失败，请重试。";
            throw new IOException("读取供应商失败：" + ex.Message, ex);
        }
    }

    private async Task UpdateProviderAsync()
    {
        if (providerSnapshot is not { } snapshot || !IsCurrent(snapshot.Scope) || providerNames.SelectedItem is not string name
            || !snapshot.States.TryGetValue(name, out var before))
            throw new InvalidOperationException("请重新读取当前类型的供应商并选择一项。");
        var scope = snapshot.Scope;
        var label = $"{(scope.Rules ? "规则" : "节点")}供应商「{name}」";
        status.Text = $"正在更新{label}…";
        try { await scope.Session.Controller.UpdateProviderAsync(scope.Rules, name, lifetime.Token); }
        catch (Exception ex) when (IsProviderRequestFailure(ex))
        {
            if (!ProviderRuntimeMatches(scope)) return;
            throw new IOException($"{label}更新请求未获确认：{ex.Message}", ex);
        }
        if (!ProviderRuntimeMatches(scope)) return;

        Dictionary<string, ProviderState> states;
        try { states = await ReadProviderStatesAsync(scope); }
        catch (Exception ex) when (IsProviderRequestFailure(ex))
        {
            if (!ProviderRuntimeMatches(scope)) return;
            if (IsCurrent(scope)) ResetProviderView("无法核对更新结果，请重新读取供应商。");
            throw new IOException($"内核已接收{label}的请求，但无法核对更新结果：{ex.Message}", ex);
        }
        if (!ProviderRuntimeMatches(scope)) return;
        if (IsCurrent(scope)) PublishProviderStates(scope, states, providerNames.SelectedItem as string);
        var result = !states.TryGetValue(name, out var after) ? "回读时已不在列表中，无法核对更新。"
            : before.UpdatedAt is not { } previous || after.UpdatedAt is not { } current ? "已回读，缺少可比较的更新时间，无法确认更新。"
            : current > previous ? "已核对更新时间。"
            : current == previous ? "已回读，更新时间未变化。"
            : "已回读，更新时间早于更新前，无法确认更新。";
        status.Text = ClashOwnedSession.SanitizeLog(label + result);
    }

    private bool ProviderRuntimeMatches(ProviderScope scope) => !closing && ReferenceEquals(session, scope.Session)
        && !scope.Session.Completion.IsCompleted && ReferenceEquals(scope.Session.Profile, scope.Profile);

    private async Task<Dictionary<string, ProviderState>> ReadProviderStatesAsync(ProviderScope scope)
    {
        var result = await scope.Session.Controller.ProvidersAsync(scope.Rules, lifetime.Token);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("内核返回的供应商列表无效。");
        var states = new Dictionary<string, ProviderState>(StringComparer.Ordinal);
        foreach (var provider in providers.EnumerateObject())
        {
            var item = provider.Value;
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("内核返回的供应商条目无效。");
            var vehicle = item.TryGetProperty("vehicleType", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() ?? "未报告来源" : "未报告来源";
            DateTimeOffset? updatedAt = item.TryGetProperty("updatedAt", out var date) && date.ValueKind == JsonValueKind.String
                && date.TryGetDateTimeOffset(out var parsed) && parsed != DateTimeOffset.MinValue ? parsed : null;
            int? count = scope.Rules
                ? item.TryGetProperty("ruleCount", out var rules) && rules.ValueKind == JsonValueKind.Number && rules.TryGetInt32(out var total) && total >= 0 ? total : null
                : item.TryGetProperty("proxies", out var proxies) && proxies.ValueKind == JsonValueKind.Array ? proxies.GetArrayLength() : null;
            if (!states.TryAdd(provider.Name, new(vehicle, count, updatedAt))) throw new InvalidDataException("内核返回了重复的供应商名称。");
        }
        return states;
    }

    private void PublishProviderStates(ProviderScope scope, Dictionary<string, ProviderState> states, string? selected)
    {
        providerSnapshot = new(scope, states);
        providerNames.ItemsSource = states.Keys;
        providerNames.IsEnabled = states.Count != 0;
        providerNames.SelectedItem = selected;
        DescribeProviderSelection();
    }

    private static bool IsProviderRequestFailure(Exception ex) => ex is HttpRequestException or JsonException or IOException or InvalidDataException or OperationCanceledException;
}
