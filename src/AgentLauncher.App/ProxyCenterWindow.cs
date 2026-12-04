using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed class ProxyCenterWindow : Window
{
    private readonly WorkspaceShell pages = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBlock status = new() { Text = "尚未启动本应用代理", TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    private readonly ListBox profiles = new() { DisplayMemberPath = "Name", MinHeight = 80, MaxHeight = 160 };
    private readonly TextBlock runSummary = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
    private readonly TextBlock emptyProfiles = Note("还没有代理配置。请从 Clash Verge 迁移，或添加订阅 / 导入本地配置。");
    private readonly TextBox profileName = Input("订阅配置");
    private readonly PasswordBox subscriptionUrl = new() { MinHeight = 32, MaxWidth = 800, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox autoUpdate = new() { Content = "代理中心打开期间自动更新所选订阅", Margin = new(0, 8, 0, 8) };
    private readonly TextBox updateInterval = Input("1440");
    private readonly TextBlock refreshState = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 8) };
    private readonly TextBox corePath = Input(FindCore());
    private readonly TextBox mixedPort = Input("7890");
    private readonly TextBox controllerPort = Input("9090");
    private readonly ComboBox mode = new() { ItemsSource = new[] { "rule", "global", "direct" }, SelectedIndex = 0, MinWidth = 140 };
    private readonly ComboBox groups = new() { DisplayMemberPath = "Name", MinWidth = 220 };
    private readonly ComboBox nodes = new() { MinWidth = 220 };
    private readonly TextBlock currentNode = Note("请先启动内核并读取策略组。");
    private readonly TextBlock nodeDetails = Note("");
    private IReadOnlyList<ClashProxyNodeInfo> nodeSnapshot = [];
    private readonly TextBox delayUrl = Input("https://www.gstatic.com/generate_204");
    private readonly TextBox nodeOutput = Output();
    private readonly TextBox connectionOutput = Output();
    private readonly ListBox connections = new() { MinHeight = 180, MaxHeight = 320, DisplayMemberPath = "Host" };
    private readonly TextBox providerOutput = Output();
    private readonly ComboBox providerKind = new() { ItemsSource = new[] { "节点供应商", "规则供应商" }, SelectedIndex = 0, MinWidth = 180 };
    private readonly ComboBox providerNames = new() { MinWidth = 220 };
    private readonly TextBox dnsName = Input("example.com");
    private readonly ComboBox dnsType = new() { ItemsSource = new[] { "A", "AAAA", "HTTPS", "TXT", "MX" }, SelectedIndex = 0, MinWidth = 120 };
    private readonly TextBox dnsOutput = Output();
    private readonly TextBox logs = Output();
    private readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(2) };
    private ClashOwnedSession? session;
    private Task? operation;
    private CancellationTokenSource? refreshCancellation;
    private DateTimeOffset nextRefreshPoll = DateTimeOffset.UtcNow.AddSeconds(30);
    private bool busy;
    private bool closing;
    private bool closeReady;
    internal WorkspaceShell Shell => pages;

    internal ProxyCenterWindow(Window owner)
    {
        Owner = owner; Title = "代理中心"; Width = Math.Min(1100, SystemParameters.WorkArea.Width - 36); Height = Math.Min(800, SystemParameters.WorkArea.Height - 36);
        MinWidth = 640; MinHeight = 500; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.Resources[typeof(Window)];
        var root = new DockPanel { Margin = new(16) }; DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        pages.AddPage("配置与运行", "代理", "先验证配置，再启动专属内核。关闭本窗口会停止本应用内核。", () => Page(BuildProfiles));
        pages.AddPage("节点与模式", "代理", "切换策略组节点、测试延迟并选择运行模式。", () => Page(BuildNodes));
        pages.AddPage("连接", "运行情况", "查看连接、流量和路由链，关闭所选连接。", () => Page(BuildConnections));
        pages.AddPage("规则与供应商", "运行情况", "检查规则并更新节点或规则供应商。", () => Page(BuildProviders));
        pages.AddPage("DNS", "运行情况", "查询内核 DNS，清理 DNS 与 Fake-IP 缓存。", () => Page(BuildDns));
        pages.AddPage("日志与迁移", "维护", "查看脱敏内核日志、导入 Verge 配置并保留还原点。", () => Page(BuildMaintenance));
        root.Children.Add(pages); Content = root; UiScale.Apply(this);
        groups.SelectionChanged += (_, _) =>
        {
            var group = groups.SelectedItem as ClashProxyGroupInfo;
            nodes.ItemsSource = group?.AllNodes;
            nodes.SelectedItem = group?.CurrentNode;
            currentNode.Text = group is null ? "请选择策略组。" : $"内核上次报告：{(group.CurrentNode.Length > 0 ? group.CurrentNode : "未知")} · {group.Type}";
            UpdateNodeDetails();
        };
        nodes.SelectionChanged += (_, _) => UpdateNodeDetails();
        profiles.SelectionChanged += (_, _) =>
        {
            if (profiles.SelectedItem is not ClashProfileEntry profile) return;
            autoUpdate.IsChecked = profile.AutoUpdate; updateInterval.Text = profile.UpdateIntervalMinutes.ToString();
            refreshState.Text = $"上次成功更新：{profile.UpdatedAtUtc.ToLocalTime():g}" + (profile.LastRefreshError.Length == 0 ? "" : "\n上次更新失败：" + profile.LastRefreshError);
            UpdateRunSummary();
        };
        Loaded += (_, _) => { try { ReloadProfiles(); } catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = ex.Message; } monitor.Start(); };
        monitor.Tick += async (_, _) =>
        {
            if (busy || closing) return;
            if (session?.Completion.IsCompleted == true)
            { await RunAsync(async () => { await StopAsync(); status.Text = "内核已退出；已清理运行配置。可重新启动。"; }); return; }
            if (DateTimeOffset.UtcNow >= nextRefreshPoll)
            { nextRefreshPoll = DateTimeOffset.UtcNow.AddSeconds(30); await RunAsync(RunScheduledRefreshAsync); }
        };
        Closing += async (_, e) =>
        {
            if (closeReady) return; e.Cancel = true; if (closing) return; closing = true; lifetime.Cancel(); monitor.Stop();
            try { if (operation is not null) { try { await operation; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* RunAsync reports operation errors; shutdown still owns cleanup. */ } } await StopAsync(); closeReady = true; await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { closing = false; status.Text = "停止尚未完成，请重试关闭：" + ex.Message; }
        };
        Closed += async (_, _) =>
        {
            lifetime.Cancel(); monitor.Stop();
            if (closeReady) return;
            try { if (operation is not null) { try { await operation; } catch (Exception ex) when (ex is not OutOfMemoryException) { } } await StopAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.TraceError("代理中心退出未完成：{0}", ex.GetType().Name); }
        };
    }

    private UIElement BuildProfiles()
    {
        var panel = Stack(); var subscriptions = Stack(); var schedules = Stack(); var runtime = Stack();
        runSummary.SetResourceReference(TextBlock.ForegroundProperty, "Ink"); emptyProfiles.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        panel.Children.Add(runSummary);
        panel.Children.Add(Row(Button("验证并启动", StartAsync), Button("停止并恢复代理", StopAsync), Button("选择节点", async () =>
        { pages.NavigateTo("节点与模式"); if (session is not null && !session.Completion.IsCompleted) await RefreshNodesAsync(); })));
        panel.Children.Add(Row(Button("启用系统代理", async () =>
        {
            var active = RequireSession(); await ClashControllerService.EnableSystemProxyAsync(active.MixedPort, active.Process, lifetime.Token); status.Text = "系统代理已指向本应用；停止或退出时恢复原值。";
        }), Button("恢复原系统代理", async () => { var restored = ClashProxyLease.RestoreOwned(); status.Text = restored ? "已恢复原系统代理。" : "没有需恢复的本应用代理，或系统代理已由其它程序更改。"; await Task.CompletedTask; })));
        panel.Children.Add(emptyProfiles);
        panel.Children.Add(profiles);
        panel.Children.Add(Row(Button("从 Clash Verge 迁移", async () => { pages.NavigateTo("日志与迁移"); await Task.CompletedTask; }), Button("本地导入", async () =>
        {
            var dialog = new OpenFileDialog { Filter = "Mihomo 配置|*.yaml;*.yml;*.json|所有文件|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            var item = ClashControllerService.ImportLocalProfile(Path.GetFileNameWithoutExtension(dialog.FileName), dialog.FileName); ReloadProfiles(item.Id); await Task.CompletedTask;
        }), Button("使用所选配置", UseSelectedAsync), Button("更新所选订阅", RefreshSelectedAsync), Button("删除所选", async () =>
        {
            var selected = SelectedProfile(); if (session?.Profile.Id == selected.Id) throw new InvalidOperationException("请先停止正在使用的配置。");
            ClashControllerService.DeleteProfile(selected.Id); ReloadProfiles(); await Task.CompletedTask;
        })));
        subscriptions.Children.Add(Field("配置名称", profileName)); subscriptions.Children.Add(Field("订阅链接", subscriptionUrl));
        AutomationProperties.SetName(subscriptionUrl, "订阅链接");
        subscriptions.Children.Add(Row(Button("添加订阅", async () =>
        {
            var item = await ClashControllerService.DownloadSubscriptionAsync(profileName.Text, subscriptionUrl.Password, ct: lifetime.Token);
            subscriptionUrl.Clear(); ReloadProfiles(item.Id); status.Text = "订阅已加密保存；启动前将由 Mihomo 验证。";
        }), Button("重命名", async () =>
        {
            var selected = SelectedProfile(); if (string.IsNullOrWhiteSpace(profileName.Text)) throw new ArgumentException("名称不能为空。");
            var state = ClashControllerService.LoadState(); state.Profiles.Single(p => p.Id == selected.Id).Name = profileName.Text.Trim(); ClashControllerService.SaveState(state); ReloadProfiles(selected.Id); await Task.CompletedTask;
        })));
        schedules.Children.Add(autoUpdate); schedules.Children.Add(Field("自动更新间隔（分钟，5–10080）", updateInterval)); schedules.Children.Add(refreshState);
        var cancelRefresh = new Button { Content = "取消订阅更新", Margin = new(0, 0, 8, 8), Padding = new(12, 6, 12, 6) };
        cancelRefresh.Click += (_, _) => refreshCancellation?.Cancel();
        schedules.Children.Add(Row(Button("保存更新计划", async () =>
        {
            var selected = SelectedProfile();
            if (!int.TryParse(updateInterval.Text, out var minutes) || minutes is < 5 or > 10080) throw new ArgumentException("更新间隔须为 5–10080 分钟。");
            if (autoUpdate.IsChecked == true && selected.EncryptedSubscriptionUrl.Length == 0) throw new InvalidOperationException("本地配置没有订阅链接，无法自动更新。");
            var state = ClashControllerService.LoadState(); var profile = state.Profiles.Single(p => p.Id == selected.Id);
            profile.AutoUpdate = autoUpdate.IsChecked == true; profile.UpdateIntervalMinutes = minutes; ClashControllerService.SaveState(state); ReloadProfiles(selected.Id);
            status.Text = "更新计划已保存。仅在代理中心打开期间运行；每次更新先验证，失败保留旧配置。"; await Task.CompletedTask;
        })));
        panel.Children.Add(Row(cancelRefresh));
        runtime.Children.Add(Field("Mihomo 可执行文件", corePath));
        runtime.Children.Add(Row(Button("选择内核", async () => { var dialog = new OpenFileDialog { Filter = "Mihomo 可执行文件|*.exe" }; if (dialog.ShowDialog(this) == true) corePath.Text = dialog.FileName; await Task.CompletedTask; })));
        runtime.Children.Add(Field("HTTP / SOCKS 混合端口", mixedPort)); runtime.Children.Add(Field("Controller 端口", controllerPort));
        panel.Children.Add(Fold("添加订阅与名称", subscriptions)); panel.Children.Add(Fold("订阅自动更新计划", schedules));
        panel.Children.Add(Fold("内核与端口设置", runtime, string.IsNullOrWhiteSpace(corePath.Text)));
        panel.Children.Add(Note("配置与订阅链接加密保存；启动前验证配置。默认仅本机监听，TUN 关闭。"));
        UpdateRunSummary();
        return panel;
    }

    private UIElement BuildNodes()
    {
        var panel = Stack(); panel.Children.Add(Field("运行模式", mode));
        panel.Children.Add(Row(Button("应用模式", async () =>
        {
            var active = RequireSession(); await active.SetModeAsync((string)mode.SelectedItem, lifetime.Token);
            var state = ClashControllerService.LoadState(); state.Mode = active.Mode; ClashControllerService.SaveState(state); status.Text = "运行模式已更新。";
        }), Button("刷新节点", RefreshNodesAsync)));
        panel.Children.Add(Field("策略组", groups)); panel.Children.Add(currentNode);
        panel.Children.Add(Field("节点", nodes)); panel.Children.Add(nodeDetails);
        panel.Children.Add(Row(Button("切换节点", SelectNodeAsync)));
        panel.Children.Add(Field("延迟测试地址", delayUrl));
        panel.Children.Add(Row(Button("测试所选节点", async () =>
        {
            if (nodes.SelectedItem is not string node) throw new InvalidOperationException("请选择节点。");
            nodeOutput.Text = Pretty(await RequireSession().Controller.DelayAsync(node, delayUrl.Text, ct: lifetime.Token));
        }), Button("测试整组", async () =>
        {
            if (groups.SelectedItem is not ClashProxyGroupInfo group) throw new InvalidOperationException("请选择策略组。");
            nodeOutput.Text = Pretty(await RequireSession().Controller.DelayAsync(group.Name, delayUrl.Text, true, lifetime.Token));
        })));
        panel.Children.Add(Note("整组测试会清除自动策略组的固定选择；Selector 组可手动选定节点。")); panel.Children.Add(nodeOutput); return panel;
    }

    private UIElement BuildConnections()
    {
        var panel = Stack();
        panel.Children.Add(Row(Button("刷新连接", RefreshConnectionsAsync), Button("关闭所选连接", async () =>
        {
            if (connections.SelectedItem is not ClashConnectionInfo connection) throw new InvalidOperationException("请选择连接。");
            await RequireSession().Controller.CloseConnectionAsync(connection.Id, lifetime.Token); await RefreshConnectionsAsync();
        }), Button("关闭全部连接", async () => { await RequireSession().Controller.CloseConnectionAsync(ct: lifetime.Token); await RefreshConnectionsAsync(); })));
        panel.Children.Add(connections); panel.Children.Add(connectionOutput); return panel;
    }

    private UIElement BuildProviders()
    {
        var panel = Stack(); panel.Children.Add(Field("供应商类型", providerKind)); panel.Children.Add(Field("供应商", providerNames));
        panel.Children.Add(Row(Button("读取供应商", async () =>
        {
            var result = await RequireSession().Controller.ProvidersAsync(providerKind.SelectedIndex == 1, lifetime.Token);
            providerNames.ItemsSource = result.GetProperty("providers").EnumerateObject().Select(p => p.Name).ToArray(); providerOutput.Text = Pretty(result);
        }), Button("更新所选供应商", async () =>
        {
            if (providerNames.SelectedItem is not string name) throw new InvalidOperationException("请先读取并选择供应商。");
            await RequireSession().Controller.UpdateProviderAsync(providerKind.SelectedIndex == 1, name, lifetime.Token); status.Text = "供应商已更新。";
        }), Button("查看规则", async () => providerOutput.Text = Pretty(await RequireSession().Controller.RulesAsync(lifetime.Token))),
        Button("查看运行配置", async () => providerOutput.Text = Pretty(await RequireSession().Controller.ConfigsAsync(lifetime.Token)))));
        panel.Children.Add(providerOutput); return panel;
    }

    private UIElement BuildDns()
    {
        var panel = Stack(); panel.Children.Add(Field("域名", dnsName)); panel.Children.Add(Field("记录类型", dnsType));
        panel.Children.Add(Row(Button("查询 DNS", async () => dnsOutput.Text = Pretty(await RequireSession().Controller.QueryDnsAsync(dnsName.Text, (string)dnsType.SelectedItem, lifetime.Token))),
            Button("清理 DNS 缓存", async () => { await RequireSession().Controller.FlushDnsAsync(ct: lifetime.Token); status.Text = "DNS 缓存已清理。"; }),
            Button("清理 Fake-IP 缓存", async () => { await RequireSession().Controller.FlushDnsAsync(true, lifetime.Token); status.Text = "Fake-IP 缓存已清理。"; })));
        panel.Children.Add(dnsOutput); return panel;
    }

    private UIElement BuildMaintenance()
    {
        var panel = Stack();
        var source = new ComboBox { MinWidth = 300, MaxWidth = 800 };
        var directory = ClashMigrationService.FindVergeDirectory();
        if (directory is not null) source.ItemsSource = ClashMigrationService.FindVergeConfigs(directory);
        panel.Children.Add(Note("从 Verge 迁移订阅、更新计划、节点选择与常见增强附件，并创建还原点。原配置不变；导入后若已修改本应用配置，还原会拒绝覆盖，归档保留。identity 脚本无需执行，其他 JavaScript 和服务/TUN 设置仍需单独处理。"));
        panel.Children.Add(Field("发现的 Verge 配置", source));
        panel.Children.Add(Row(Button("迁移全部 Verge 订阅与归档", async () =>
        {
            if (directory is null) throw new InvalidOperationException("未找到本机 Verge 配置目录。");
            var result = await Task.Run(() => ClashMigrationService.ImportVergeProfiles(directory), lifetime.Token);
            ReloadProfiles(result.ActiveProfileId); status.Text = $"已迁移 {result.ProfilesImported} 份订阅，并加密归档 {result.FilesArchived} 个配置/脚本文件；原 Verge 未更改。";
        })));
        panel.Children.Add(Row(Button("导入并创建还原点", async () =>
        {
            if (source.SelectedItem is not string path) throw new InvalidOperationException("请选择 Verge 配置。");
            var item = ClashMigrationService.ImportWithCheckpoint("Verge · " + Path.GetFileNameWithoutExtension(path), path); ReloadProfiles(item.Id); status.Text = "已导入加密副本，原 Verge 配置未更改。"; await Task.CompletedTask;
        }), Button("还原导入前配置", async () =>
        {
            ClashMigrationService.CheckRestoreCheckpoint();
            await StopAsync(); ClashMigrationService.RestoreCheckpoint(); ReloadProfiles(); status.Text = "已还原导入前的本应用配置，迁移归档保留。";
        }), Button("保留导入并清除还原点", async () => { ClashMigrationService.DiscardCheckpoint(); status.Text = "已保留当前配置并清除还原点。"; await Task.CompletedTask; }),
        Button("迁移旧明文配置", async () => { ClashControllerService.MigrateLegacyProfiles(); ReloadProfiles(); await Task.CompletedTask; })));
        panel.Children.Add(Note("内核输出最多保留 128 KiB；链接和常见凭据字段会隐藏。支持普通 YAML / JSON；复杂 YAML 锚点和外部本地资源需先展开。"));
        panel.Children.Add(logs); panel.Children.Add(Row(Button("清空显示", async () => { logs.Clear(); await Task.CompletedTask; }))); return panel;
    }

    private async Task StartAsync()
    {
        if (session is not null) throw new InvalidOperationException("内核正在运行，请使用配置热切换或先停止。");
        var selected = SelectedProfile();
        if (!int.TryParse(mixedPort.Text, out var mixed) || !int.TryParse(controllerPort.Text, out var controller)) throw new ArgumentException("端口必须为数字。");
        session = await ClashOwnedSession.StartAsync(corePath.Text, selected, mixed, controller, (string)mode.SelectedItem,
            text => Dispatcher.BeginInvoke(() => AppendLog(text)), lifetime.Token);
        try
        {
            var state = ClashControllerService.SetActiveProfile(selected.Id); state.MixedPort = mixed; state.ControllerPort = controller; ClashControllerService.SaveState(state);
        }
        catch { await StopAsync(); throw; }
        status.Text = $"已就绪 · {selected.Name} · 127.0.0.1:{mixed} · 系统代理需手动启用";
        UpdateRunSummary();
        await RefreshNodesAsync();
    }
    private async Task StopAsync()
    {
        if (session is not null) { await session.DisposeAsync(); session = null; }
        ShowNodes([], []);
        UpdateRunSummary();
        status.Text = "本应用内核已停止。";
    }
    private async Task UseSelectedAsync()
    {
        var selected = SelectedProfile(); var previous = session?.Profile;
        if (session is not null) await session.SwitchProfileAsync(selected, lifetime.Token);
        try { ClashControllerService.SetActiveProfile(selected.Id); }
        catch { if (session is not null && previous is not null) await session.SwitchProfileAsync(previous); throw; }
        ReloadProfiles(selected.Id); if (session is not null) await RefreshNodesAsync(); status.Text = session is null ? "已选为下次启动配置。" : "配置已验证并热切换。";
    }
    private async Task RefreshSelectedAsync()
    {
        var selected = SelectedProfile();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); refreshCancellation = cancel;
        try { await RefreshOneAsync(selected.Id, cancel.Token); status.Text = "订阅已验证并更新；运行中的配置已热加载。"; }
        finally { refreshCancellation = null; ReloadProfiles(selected.Id); }
    }
    private async Task RefreshOneAsync(Guid id, CancellationToken ct)
    {
        var active = session?.Profile.Id == id ? session : null; var executable = corePath.Text;
        await ClashSubscriptionUpdateService.RefreshAsync(id,
            (candidate, token) => active is null ? ClashOwnedSession.ValidateProfileAsync(executable, candidate, token) : active.SwitchProfileAsync(candidate, token),
            active is null ? null : (previous, token) => active.SwitchProfileAsync(previous, token), ct: ct);
    }
    private async Task RunScheduledRefreshAsync()
    {
        var due = ClashSubscriptionUpdateService.DueProfiles(ClashControllerService.LoadState(), DateTimeOffset.UtcNow);
        if (due.Count == 0) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); refreshCancellation = cancel;
        var succeeded = 0; var failed = 0; var selected = (profiles.SelectedItem as ClashProfileEntry)?.Id;
        try
        {
            foreach (var id in due)
            {
                cancel.Token.ThrowIfCancellationRequested();
                try { await RefreshOneAsync(id, cancel.Token); succeeded++; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { failed++; AppendLog("订阅定时更新失败，已保留旧配置：" + ClashOwnedSession.SanitizeLog(ex.Message) + "\n"); }
            }
            status.Text = $"定时更新完成：成功 {succeeded}，失败 {failed}。失败详情保留在各订阅中。";
        }
        finally { refreshCancellation = null; ReloadProfiles(selected); }
    }
    private async Task SelectNodeAsync()
    {
        if (groups.SelectedItem is not ClashProxyGroupInfo group || nodes.SelectedItem is not string node)
            throw new InvalidOperationException("请选择策略组和节点。");
        var active = RequireSession();
        try { await active.Controller.SelectProxyAsync(group.Name, node, lifetime.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            throw new IOException("切换请求未获内核确认，未保存。请刷新节点后再试。" + ex.Message, ex);
        }

        (IReadOnlyList<ClashProxyGroupInfo> Groups, IReadOnlyList<ClashProxyNodeInfo> Nodes) observed;
        try { observed = await active.Controller.ProxiesAsync(lifetime.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            throw new IOException("内核已接收切换请求，但无法核对实际节点，未保存。请刷新节点。" + ex.Message, ex);
        }
        ShowNodes(observed.Groups, observed.Nodes);
        var actual = observed.Groups.FirstOrDefault(g => g.Name == group.Name)?.CurrentNode;
        if (string.IsNullOrEmpty(actual))
        {
            status.Text = $"内核未报告「{group.Name}」策略组的当前节点，未保存。请刷新节点。";
            return;
        }
        if (actual != node)
        {
            status.Text = $"内核报告「{group.Name}」使用「{actual}」，不是请求的「{node}」。未保存。";
            return;
        }

        try
        {
            var state = ClashControllerService.LoadState();
            var profile = state.Profiles.FirstOrDefault(p => p.Id == active.Profile.Id)
                ?? throw new InvalidDataException("正在运行的配置不在已保存列表中。");
            profile.SelectedNodes[group.Name] = node;
            ClashControllerService.SaveState(state);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            throw new IOException($"「{group.Name}」本次运行使用「{node}」，但未保存到配置。请核对配置后重试。{ex.Message}", ex);
        }
        active.Profile.SelectedNodes[group.Name] = node;
        status.Text = $"「{group.Name}」已切换并保存：{node}。";
    }

    private async Task RefreshNodesAsync()
    {
        var result = await RequireSession().Controller.ProxiesAsync(lifetime.Token);
        ShowNodes(result.Groups, result.Nodes);
    }

    private void ShowNodes(IReadOnlyList<ClashProxyGroupInfo> latestGroups, IReadOnlyList<ClashProxyNodeInfo> latestNodes)
    {
        var groupName = (groups.SelectedItem as ClashProxyGroupInfo)?.Name;
        var node = nodes.SelectedItem as string;
        nodeSnapshot = latestNodes;
        groups.ItemsSource = latestGroups;
        var selected = groupName is null ? latestGroups.FirstOrDefault() : latestGroups.FirstOrDefault(g => g.Name == groupName);
        groups.SelectedItem = selected;
        if (node is not null && selected?.AllNodes.Contains(node) == true) nodes.SelectedItem = node;
        if (selected is null) currentNode.Text = latestGroups.Count == 0 ? "暂无策略组。" : "请选择策略组。";
        UpdateNodeDetails();
        nodeOutput.Text = string.Join(Environment.NewLine, latestNodes.Select(n => $"{n.Name} · {DescribeNode(n)}"));
    }

    private void UpdateNodeDetails()
    {
        if (nodes.SelectedItem is not string selected)
        {
            nodeDetails.Text = "";
            nodeDetails.Visibility = Visibility.Collapsed;
            return;
        }
        var node = nodeSnapshot.FirstOrDefault(n => n.Name == selected);
        var group = node is null && groups.ItemsSource is IReadOnlyList<ClashProxyGroupInfo> loaded ? loaded.FirstOrDefault(g => g.Name == selected) : null;
        nodeDetails.Text = node is not null ? $"所选节点：{DescribeNode(node)}"
            : group is not null ? $"所选节点是策略组 · {group.Type} · 当前节点：{(group.CurrentNode.Length > 0 ? group.CurrentNode : "未知")}"
            : "内核未报告该节点的状态。";
        nodeDetails.Visibility = Visibility.Visible;
    }

    private static string DescribeNode(ClashProxyNodeInfo node) =>
        $"{node.Type} · 内核标记{(node.Alive ? "可用" : "不可用")} · 延迟：{(node.DelayMs is int delay ? $"{delay} ms" : "未测试")}";
    private async Task RefreshConnectionsAsync()
    {
        var result = await RequireSession().Controller.ConnectionsAsync(lifetime.Token); connections.ItemsSource = result.Connections;
        connectionOutput.Text = $"上传 {result.UploadTotalBytes:N0} B · 下载 {result.DownloadTotalBytes:N0} B\n" +
            string.Join('\n', result.Connections.Select(c => $"{c.Host} · {c.Network} · {c.Rule} · {c.Chain} · ↑{c.UploadBytes} ↓{c.DownloadBytes}"));
    }
    private void ReloadProfiles(Guid? selected = null)
    {
        var state = ClashControllerService.LoadState(); profiles.ItemsSource = state.Profiles;
        profiles.Visibility = state.Profiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible; emptyProfiles.Visibility = state.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        profiles.SelectedItem = state.Profiles.FirstOrDefault(p => p.Id == (selected ?? state.ActiveProfileId)) ?? state.Profiles.FirstOrDefault();
        if (session is null) { mixedPort.Text = state.MixedPort.ToString(); controllerPort.Text = state.ControllerPort.ToString(); mode.SelectedItem = state.Mode; }
        UpdateRunSummary();
    }
    private void UpdateRunSummary() => runSummary.Text = session is { Completion.IsCompleted: false }
        ? $"运行中 · {session.Profile.Name} · 127.0.0.1:{session.MixedPort}" : "内核未启动" + (profiles.SelectedItem is ClashProfileEntry profile ? " · 已选择 " + profile.Name : " · 请先添加配置");
    private ClashProfileEntry SelectedProfile() => profiles.SelectedItem as ClashProfileEntry ?? throw new InvalidOperationException("请先导入并选择配置。");
    private ClashOwnedSession RequireSession() => session is { Completion.IsCompleted: false } ? session : throw new InvalidOperationException("请先启动本应用的代理内核。");
    private Button Button(string title, Func<Task> action)
    {
        var button = new Button { Content = title, Margin = new(0, 0, 8, 8), Padding = new(12, 6, 12, 6), MinHeight = 34 }; AutomationProperties.SetName(button, title);
        button.Click += async (_, _) => await RunAsync(action); return button;
    }
    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closing) { status.Text = "上一项操作仍在进行。"; return; }
        busy = true;
        try { operation = action(); await operation; }
        catch (OperationCanceledException) { status.Text = "操作已取消或超时。"; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = ClashOwnedSession.SanitizeLog(ex.Message); }
        finally { operation = null; busy = false; }
    }
    private void AppendLog(string text)
    { if (closeReady) return; logs.AppendText(text); if (logs.Text.Length > 128 * 1024) logs.Text = logs.Text[^ (128 * 1024)..]; logs.ScrollToEnd(); }
    private static string Pretty(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? "操作已完成。" : ClashOwnedSession.SanitizeLog(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    private static string FindCore() => new[] { @"C:\Program Files\Clash Verge\verge-mihomo.exe", @"C:\Program Files\Clash Verge\mihomo.exe" }.FirstOrDefault(File.Exists) ?? "";
    private static TextBox Input(string text) => new() { Text = text, MinHeight = 32, MaxWidth = 800, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static TextBox Output() => new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 180, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private static StackPanel Stack() => new() { Margin = new(0, 0, 8, 8) };
    private static Expander Fold(string title, UIElement content, bool expanded = false)
    {
        var expander = new Expander { Header = title, Content = content, IsExpanded = expanded, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new(0, 10, 0, 8) };
        expander.SetResourceReference(Control.ForegroundProperty, "Ink"); return expander;
    }
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12) };
    private static UIElement Field(string title, FrameworkElement input)
    { var panel = new StackPanel { Margin = new(0, 4, 0, 10) }; panel.Children.Add(Note(title)); AutomationProperties.SetName(input, title); panel.Children.Add(input); return panel; }
    private static UIElement Row(params UIElement[] elements) { var panel = new WrapPanel { Margin = new(0, 8, 0, 0) }; foreach (var element in elements) panel.Children.Add(element); return panel; }
    private static UIElement Page(Func<UIElement> factory) => new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = factory() };
}
