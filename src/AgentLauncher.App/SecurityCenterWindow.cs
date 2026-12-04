using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Globalization;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

public sealed class SecurityCenterWindow : Window
{
    private readonly SecurityCenterService service = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<Button> actions = [];
    private readonly WorkspaceShell shell = new();
    private Task initialRefresh = Task.CompletedTask;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly TextBlock protection = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
    private readonly TextBlock queryErrors = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly TextBox scanPath = new() { MinWidth = 240, MinHeight = 32 };
    private readonly TextBox scanOutput = Output(180);
    private readonly ProgressBar progress = new() { Height = 4, Visibility = Visibility.Collapsed, Margin = new(0, 8, 0, 8) };
    private readonly Button cancelScan = new() { Content = "请求取消扫描", IsEnabled = false, MinHeight = 32, Margin = new(0, 0, 8, 8) };
    private readonly TextBlock scanCancelStatus = Note("");
    private readonly DataGrid scanHistory = Grid(("结束时间", "FinishedAt"), ("扫描", "Kind"), ("结果", "Summary"), ("退出码", "ExitCode"));
    private readonly DataGrid detections = Grid(("检测时间", "DetectedAt"), ("威胁 ID", "ThreatId"), ("系统状态码", "Status"), ("处理成功", "ActionSucceeded"));
    private readonly TextBox detectionDetails = Output(120);
    private readonly TextBox quarantine = Output(240);
    private readonly DataGrid firewallProfiles = Grid(("配置", "Name"), ("开启", "Enabled"), ("默认入站", "InboundAction"), ("默认出站", "OutboundAction"));
    private readonly DataGrid rules = Grid(("应用", "DisplayName"), ("方向", "Direction"), ("操作", "Action"), ("配置", "Profile"), ("路径", "Program"));
    private readonly DataGrid firewallHistory = Grid(("时间", "At"), ("阶段", "Phase"), ("结果", "Message"));
    private readonly bool canChangeFirewall = SecurityCenterService.IsAdministrator();
    private readonly TextBlock effectiveState = Note("尚未读取生效策略。");
    private readonly TextBlock previewState = Note("先选择目标，再生成只读预览。");
    private readonly TextBox receiptDetails = Output(120);
    private readonly DispatcherTimer previewExpiry = new();
    private readonly TextBox rulePath = new() { MinWidth = 240, MinHeight = 32 };
    private readonly TextBox preview = Output(150);
    private readonly TextBox startup = Output(300);
    private SecurityFirewallPlan? pendingPlan;
    private long firewallInputRevision;
    private bool readingPreview;
    private Button? openPreview;
    private Button? execute;
    private Button? rollback;
    private bool busy;
    private Task<SecurityScanRecord>? activeScan;
    private Task? scanCancellation;
#if INTEGRATION_TESTS
    internal WorkspaceShell Shell => shell;
    internal bool IsBusy => busy;
    internal Task InitialRefresh => initialRefresh;
    internal string StatusText => status.Text;
#endif

    public SecurityCenterWindow()
    {
        Title = "安全中心 · Windows Defender";
        Width = 1060; Height = 800; MinWidth = 640; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Style = (Style)Application.Current.Resources[typeof(Window)];
        var root = new DockPanel { Margin = new(16) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "安全中心", FontSize = 20, Margin = new(0, 0, 0, 6) });
        var note = new TextBlock { Text = "使用 Windows Defender 防护引擎，查询系统实际状态并管理扫描与应用网络规则。", TextWrapping = TextWrapping.Wrap };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); header.Children.Add(note);
        var toolbar = new WrapPanel { Margin = new(0, 12, 0, 4) };
        toolbar.Children.Add(Action("刷新状态", RefreshAsync));
        if (!canChangeFirewall) toolbar.Children.Add(Action("以管理员身份打开", () => { SecurityCenterService.OpenAdministratorWindow(); return Task.CompletedTask; }));
        else toolbar.Children.Add(new TextBlock { Text = "管理员窗口", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 8) });
        toolbar.Children.Add(Action("打开 Windows 安全中心", () => OpenTool("defender")));
        header.Children.Add(toolbar);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); AutomationProperties.SetName(status, "安全操作状态");
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        shell.AddPage("防护与扫描", "安全", "查看引擎状态并开始扫描。", BuildScanPage);
        shell.AddPage("检测与隔离", "安全", "查看 Defender 检测历史和隔离列表。", BuildDetectionsPage);
        shell.AddPage("防火墙", "网络与系统", "预览、执行及回滚应用规则。", BuildFirewallPage);
        shell.AddPage("启动与系统", "网络与系统", "检查启动项并打开系统管理工具。", BuildToolsPage);
        root.Children.Add(shell); Content = root;
        shell.SelectedIndex = 0;
        cancelScan.Click += async (_, _) => await RequestScanCancellationAsync();
        scanHistory.SelectionChanged += (_, _) => { if (scanHistory.SelectedItem is SecurityScanRecord record) scanOutput.Text = record.Summary + "\n" + record.Output; };
        detections.SelectionChanged += (_, _) => { if (detections.SelectedItem is SecurityDetectionInfo item) detectionDetails.Text = $"检测 ID：{item.DetectionId}\n资源：\n" + string.Join("\n", item.Resources); };
        firewallHistory.SelectionChanged += (_, _) =>
        {
            receiptDetails.Text = firewallHistory.SelectedItem is SecurityFirewallReceipt receipt
                ? $"{receipt.Plan.Summary}\n{receipt.Phase} · {receipt.Message}\n原始配置：{receipt.Plan.ExpectedStateJson}\n执行结果：{receipt.ResultStateJson ?? "未取得"}"
                : "选择一条记录查看原状态及执行结果。";
            UpdateButtons();
        };
        previewExpiry.Tick += (_, _) => InvalidatePreview("预览已过期，请重新生成。未修改系统。");
        Loaded += (_, _) => initialRefresh = RunAsync(RefreshAsync);
        Closing += (_, e) =>
        {
            if (!busy && initialRefresh.IsCompleted) return;
            e.Cancel = true;
            status.Text = scanCancellation is { IsCompleted: false }
                ? "仍在等待本次扫描和 Defender 取消命令结束，暂不能关闭。"
                : activeScan is not null ? "扫描尚未结束。请等待 Defender 返回结果后关闭。" : "操作尚未结束，请等待系统返回结果后关闭。";
        };
        Closed += (_, _) => { previewExpiry.Stop(); lifetime.Cancel(); lifetime.Dispose(); };
    }

    private UIElement BuildScanPage()
    {
        var panel = Page(); panel.Children.Add(protection); panel.Children.Add(queryErrors);
        panel.Children.Add(Heading("按需扫描"));
        panel.Children.Add(Note("快速扫描按 Defender 现有策略处理检测项。自定义扫描只检测，不自动修复；请选择本机文件或文件夹。"));
        AutomationProperties.SetName(scanPath, "自定义扫描路径"); panel.Children.Add(scanPath);
        var bar = new WrapPanel { Margin = new(0, 8, 0, 0) };
        bar.Children.Add(Action("选择文件夹", () => { var dialog = new OpenFolderDialog { Title = "选择扫描文件夹" }; if (dialog.ShowDialog(this) == true) scanPath.Text = dialog.FolderName; return Task.CompletedTask; }));
        bar.Children.Add(Action("选择文件", () => { var dialog = new OpenFileDialog { Title = "选择扫描文件" }; if (dialog.ShowDialog(this) == true) scanPath.Text = dialog.FileName; return Task.CompletedTask; }));
        bar.Children.Add(Action("快速扫描", () => ScanAsync(SecurityScanKind.Quick)));
        bar.Children.Add(Action("扫描所选路径", () => ScanAsync(SecurityScanKind.Custom), primary: true));
        bar.Children.Add(cancelScan); panel.Children.Add(bar);
        AutomationProperties.SetName(scanCancelStatus, "扫描取消状态");
        AutomationProperties.SetLiveSetting(scanCancelStatus, AutomationLiveSetting.Polite);
        scanCancelStatus.Visibility = Visibility.Collapsed;
        panel.Children.Add(scanCancelStatus); panel.Children.Add(progress); panel.Children.Add(scanOutput);
        panel.Children.Add(Heading("本工具扫描记录（最近 100 条）")); panel.Children.Add(scanHistory);
        return Scroll(panel);
    }

    private UIElement BuildDetectionsPage()
    {
        var panel = Page(); panel.Children.Add(Note("检测历史来自 Get-MpThreatDetection，状态码保留系统原值。空列表不代表设备已通过扫描。选择一条可查看完整资源路径。"));
        panel.Children.Add(detections); panel.Children.Add(detectionDetails);
        panel.Children.Add(Heading("隔离列表"));
        panel.Children.Add(Action("读取 Defender 隔离列表", async () => { quarantine.Text = await service.ReadQuarantineAsync(lifetime.Token); status.Text = "隔离列表查询完成；内容为 Defender 原始返回。"; }));
        panel.Children.Add(quarantine);
        panel.Children.Add(Note("隔离项的恢复和删除在 Windows 安全中心中处理。"));
        return Scroll(panel);
    }

    private UIElement BuildFirewallPage()
    {
        var panel = Page();
        panel.Children.Add(Heading("实际生效策略 · 只读"));
        panel.Children.Add(effectiveState);
        panel.Children.Add(firewallProfiles);
        panel.Children.Add(Heading("本地策略变更"));
        panel.Children.Add(Note(canChangeFirewall
            ? "预览只读取本地策略；域策略可能覆盖本地变更。这里只能管理本工具创建的应用规则。"
            : "当前为只读模式，可查看状态与预览。要执行或回滚，请用上方「以管理员身份打开」，并重新预览。"));
        var previewSection = Heading("当前变更预览");
        openPreview = Action("查看当前预览", () => { preview.Focus(); previewSection.BringIntoView(); return Task.CompletedTask; });
        openPreview.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(openPreview);
        var profiles = Choice("要开启的本地防火墙配置", "Private", "Public", "Domain");
        panel.Children.Add(Note("开启本地配置：选择专用、公用或域网络。"));
        var profileBar = new WrapPanel { Margin = new(0, 2, 0, 0) }; profileBar.Children.Add(profiles);
        profileBar.Children.Add(Action("预览开启防火墙", () => PreviewAsync(() => service.PreviewEnableProfileAsync(Selected(profiles), lifetime.Token))));
        panel.Children.Add(profileBar);
        panel.Children.Add(Heading("应用规则 · 仅本工具创建的规则"));
        panel.Children.Add(Note("先选应用，再选择方向、允许或阻止，以及适用网络。"));
        AutomationProperties.SetName(rulePath, "防火墙应用程序路径"); panel.Children.Add(rulePath);
        var direction = Choice("应用规则方向", "Outbound", "Inbound"); var action = Choice("应用规则操作", "Block", "Allow"); var ruleProfile = Choice("应用规则适用网络", "Private", "Public", "Domain", "Any");
        foreach (var choice in new[] { profiles, direction, action, ruleProfile }) choice.SelectionChanged += (_, _) => OnFirewallInputChanged();
        rulePath.TextChanged += (_, _) => OnFirewallInputChanged();
        rules.SelectionChanged += (_, _) => OnFirewallInputChanged();
        var ruleBar = new WrapPanel { Margin = new(0, 8, 0, 0) };
        ruleBar.Children.Add(Action("选择应用", () => { var dialog = new OpenFileDialog { Title = "选择应用", Filter = "应用程序 (*.exe)|*.exe" }; if (dialog.ShowDialog(this) == true) rulePath.Text = dialog.FileName; return Task.CompletedTask; }));
        ruleBar.Children.Add(direction); ruleBar.Children.Add(action); ruleBar.Children.Add(ruleProfile);
        ruleBar.Children.Add(Action("预览新增规则", () => PreviewAsync(() => service.PreviewAddRuleAsync(rulePath.Text, Selected(direction), Selected(action), Selected(ruleProfile), lifetime.Token))));
        panel.Children.Add(ruleBar); panel.Children.Add(rules);
        panel.Children.Add(Action("预览删除所选规则", () => PreviewAsync(() =>
        {
            if (rules.SelectedItem is not SecurityFirewallRule rule) throw new InvalidOperationException("请先选择本工具的应用规则。");
            return service.PreviewRemoveRuleAsync(rule.Name, lifetime.Token);
        })));
        panel.Children.Add(previewSection); panel.Children.Add(previewState);
        AutomationProperties.SetName(previewState, "防火墙预览状态");
        AutomationProperties.SetLiveSetting(previewState, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(preview, "防火墙变更详情");
        panel.Children.Add(preview);
        execute = Action("确认执行预览", async () =>
        {
            var plan = pendingPlan ?? throw new InvalidOperationException("请先生成变更预览。");
            if (!canChangeFirewall) throw new UnauthorizedAccessException("请使用管理员窗口重新预览。");
            if (MessageBox.Show(this, plan.Summary, "执行防火墙变更", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (!ReferenceEquals(pendingPlan, plan) || DateTimeOffset.UtcNow >= plan.CreatedAt + SecurityCenterService.FirewallPreviewLifetime)
            {
                InvalidatePreview("预览已失效，请重新生成。未修改系统。");
                return;
            }
            InvalidatePreview("已提交已确认的本地变更，等待系统核对。若未确认完成，请查看操作记录。");
            await ShowFirewallResultAsync(await service.ExecuteFirewallPlanAsync(plan));
        }, primary: true); panel.Children.Add(execute);
        panel.Children.Add(Heading("历史与回滚 · 最近 100 条")); panel.Children.Add(firewallHistory);
        AutomationProperties.SetName(receiptDetails, "防火墙历史详情");
        receiptDetails.Text = "选择一条记录查看原状态及执行结果。";
        panel.Children.Add(receiptDetails);
        rollback = Action("回滚所选已执行记录", async () =>
        {
            if (firewallHistory.SelectedItem is not SecurityFirewallReceipt receipt) throw new InvalidOperationException("请先选择已执行记录。");
            if (!canChangeFirewall) throw new UnauthorizedAccessException("请在管理员窗口核对记录后回滚。");
            if (MessageBox.Show(this, "恢复这次操作之前的本地配置。若当前状态已变化将拒绝回滚。\n" + receipt.Plan.Summary + "\n恢复为：" + receipt.Plan.ExpectedStateJson,
                "回滚防火墙变更", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            InvalidatePreview("已提交回滚，请查看历史记录。");
            await ShowFirewallResultAsync(await service.RollbackFirewallAsync(receipt));
        }); panel.Children.Add(rollback);
        panel.Children.Add(Action("打开 Windows 高级防火墙", () => OpenTool("firewall")));
        UpdateButtons(); return Scroll(panel);
    }

    private UIElement BuildToolsPage()
    {
        var panel = Page(); panel.Children.Add(Note("查询当前启动项；修改启动设置和进程由 Windows 系统工具处理。"));
        var bar = new WrapPanel();
        bar.Children.Add(Action("检查启动项", async () =>
        {
            var entries = await Task.Run(() => SystemDeepCleanerService.InspectStartupItems());
            startup.Text = entries.Count == 0 ? "没有枚举到启动项。" : string.Join("\n\n", entries.Select(item => $"{item.Name}\n{item.Command}\n{item.Location}\n{item.Reason}"));
            status.Text = "启动项枚举完成。";
        }));
        bar.Children.Add(Action("打开启动应用设置", () => OpenTool("startup")));
        bar.Children.Add(Action("打开任务管理器", () => OpenTool("processes")));
        panel.Children.Add(bar); panel.Children.Add(startup); return Scroll(panel);
    }

    private async Task RefreshAsync()
    {
        if (pendingPlan is not null) InvalidatePreview("已刷新状态，请重新生成变更预览。");
        var snapshot = await service.ReadSnapshotAsync(lifetime.Token);
        var defender = snapshot.Defender;
        protection.Text = defender is null ? "Defender 状态未知；请查看查询错误。"
            : $"Defender：{defender.RunningMode}\n引擎服务：{Flag(defender.ServiceEnabled)}　病毒防护：{Flag(defender.AntivirusEnabled)}　实时保护：{Flag(defender.RealTimeProtectionEnabled)}\n病毒库：{(defender.SignatureVersion.Length == 0 ? "未知" : defender.SignatureVersion)}　更新：{(defender.SignatureUpdatedAt.Length == 0 ? "未知" : defender.SignatureUpdatedAt)}\n注册安全产品：{string.Join("、", snapshot.Products.Select(product => product.Name))}";
        queryErrors.Text = string.Join("\n", snapshot.Errors); queryErrors.SetResourceReference(TextBlock.ForegroundProperty, "ErrorInk");
        firewallProfiles.ItemsSource = snapshot.FirewallProfiles; rules.ItemsSource = snapshot.ManagedRules; detections.ItemsSource = snapshot.Detections;
        effectiveState.Text = snapshot.FirewallProfiles.Length == 0
            ? snapshot.Errors.FirstOrDefault(error => error.StartsWith("防火墙状态：", StringComparison.Ordinal)) ?? "未返回生效配置。不能据此判断防火墙是否开启。"
            : $"读取时间：{snapshot.ObservedAt.ToLocalTime():HH:mm:ss} · Windows ActiveStore。预览只读取本地策略。";
        scanHistory.ItemsSource = await Task.Run(service.ReadScanHistory);
        firewallHistory.ItemsSource = await Task.Run(service.ReadFirewallHistory);
        status.Text = $"已读取系统状态 · {snapshot.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}" + (snapshot.Errors.Length == 0 ? "" : " · 部分查询失败");
    }

    private async Task ScanAsync(SecurityScanKind kind)
    {
        if (kind == SecurityScanKind.Quick && MessageBox.Show(this, "快速扫描可能按 Defender 当前策略隔离或处理检测项。开始扫描？", "快速扫描", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        scanCancelStatus.Text = ""; scanCancelStatus.Visibility = Visibility.Collapsed;
        scanOutput.Clear(); progress.Visibility = Visibility.Visible; progress.IsIndeterminate = true;
        var startedAt = DateTimeOffset.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            var phase = scanCancellation is null ? "Defender 扫描中" : "等待 Defender 结束本次操作";
            status.Text = $"{phase} · 已用时 {(DateTimeOffset.UtcNow - startedAt).TotalSeconds:F0} 秒";
        };
        timer.Start();
        SecurityScanRecord record;
        try
        {
            Task<SecurityScanRecord>? scan = null;
            var output = new Progress<string>(text =>
            {
                if (scan is null || !ReferenceEquals(activeScan, scan)) return;
                if (scanOutput.Text.Length < 524288) scanOutput.AppendText(text);
                scanOutput.ScrollToEnd();
            });
            activeScan = scan = service.ScanAsync(kind, scanPath.Text, output);
            cancelScan.IsEnabled = !scan.IsCompleted;
            record = await scan;
        }
        finally
        {
            timer.Stop(); cancelScan.IsEnabled = false;
            if (scanCancellation is { } cancellation) await cancellation;
            activeScan = null; scanCancellation = null;
            progress.IsIndeterminate = false; progress.Visibility = Visibility.Collapsed;
        }
        scanOutput.Text = record.Summary + "\n" + record.Output;
        try { await RefreshAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            status.Text = $"{record.Summary} 状态刷新未完成：{error.Message}";
            return;
        }
        status.Text = record.Summary;
    }

    private async Task RequestScanCancellationAsync()
    {
        if (activeScan is not { IsCompleted: false } scan || scanCancellation is not null || !cancelScan.IsEnabled) return;
        cancelScan.IsEnabled = false;
        var answer = MessageBox.Show(this, "Defender 取消命令可能影响其他快速/完整扫描，自定义扫描可能继续运行。发送取消请求？",
            "取消扫描", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (!ReferenceEquals(activeScan, scan) || scan.IsCompleted) return;
        if (answer != MessageBoxResult.OK) { cancelScan.IsEnabled = true; return; }
        scanCancellation = RunCancelCommandAsync();
        await scanCancellation;
    }

    private async Task RunCancelCommandAsync()
    {
        scanCancelStatus.Text = "已请求取消，仍在等待 Defender 取消命令和本次扫描结束。";
        scanCancelStatus.Visibility = Visibility.Visible;
        try
        {
            scanCancelStatus.Text = CancelFeedback(await service.CancelScanAsync());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            scanCancelStatus.Text = CancelFeedback("取消未确认：" + error.Message);
        }
    }

    private static string CancelFeedback(string text)
    {
        const int maximum = 220;
        return text.Length <= maximum ? text.TrimEnd() : text[..maximum].TrimEnd() + "…";
    }

    private async Task PreviewAsync(Func<Task<SecurityFirewallPlan>> read)
    {
        InvalidatePreview("正在读取所选本地策略。这个步骤不会修改系统。");
        var revision = firewallInputRevision;
        readingPreview = true;
        try
        {
            var plan = await read();
            if (revision != firewallInputRevision)
            {
                status.Text = "输入在读取期间已变化，未发布预览。";
                return;
            }
            pendingPlan = plan;
            preview.Text = plan.Summary;
            var expires = plan.CreatedAt + SecurityCenterService.FirewallPreviewLifetime;
            var timeLeft = expires - DateTimeOffset.UtcNow;
            if (timeLeft <= TimeSpan.Zero)
            {
                InvalidatePreview("读取完成时预览已过期，请重新生成。未修改系统。");
                return;
            }
            previewExpiry.Interval = timeLeft;
            previewExpiry.Start();
            previewState.Text = canChangeFirewall
                ? $"尚未修改系统。预览有效至 {expires.ToLocalTime():HH:mm:ss}。"
                : "尚未修改系统。此窗口仅供预览；执行需在管理员窗口重新预览。";
            status.Text = "已生成只读预览，可选择「查看当前预览」核对对象与范围。";
        }
        catch
        {
            if (revision == firewallInputRevision) previewState.Text = "未生成预览，未修改系统。请核对所选目标和页面底部的错误。";
            throw;
        }
        finally { readingPreview = false; }
    }

    private void OnFirewallInputChanged()
    {
        if (!readingPreview && pendingPlan is null) return;
        const string message = "目标或选项已变化，旧预览已失效。请重新预览。";
        InvalidatePreview(message);
        status.Text = message;
    }

    private void InvalidatePreview(string message)
    {
        firewallInputRevision++;
        previewExpiry.Stop();
        pendingPlan = null;
        preview.Clear();
        previewState.Text = message;
        UpdateButtons();
    }

    private async Task ShowFirewallResultAsync(SecurityFirewallReceipt receipt)
    {
        receiptDetails.Text = receipt.Message;
        try { await RefreshAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            status.Text = $"{receipt.Message} 概览刷新未完成：{error.Message}";
            return;
        }
        firewallHistory.SelectedItem = firewallHistory.Items.OfType<SecurityFirewallReceipt>().FirstOrDefault(item => item.Plan.Id == receipt.Plan.Id);
        previewState.Text = "当前没有待执行的预览。操作详情与原状态见历史记录。";
        status.Text = receipt.Message;
    }
    private static string Flag(bool? value) => value.HasValue ? value.Value ? "开启" : "关闭" : "未知";
    private static string Selected(ComboBox choice) => (string)((ComboBoxItem)choice.SelectedItem).Tag;
    private static Task OpenTool(string tool) { SecurityCenterService.OpenSystemTool(tool); return Task.CompletedTask; }

    private Button Action(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = label, MinHeight = 32, Margin = new(0, 0, 8, 8), Padding = new(12, 5, 12, 5) };
        if (primary) button.Style = (Style)FindResource("PrimaryButton");
        AutomationProperties.SetName(button, label); button.Click += async (_, _) => await RunAsync(action);
        actions.Add(button); return button;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true; UpdateButtons(); status.Text = "正在等待系统返回…";
        try { await action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = ex is OperationCanceledException ? "查询超时或取消，状态未确认。可稍后刷新。" : ex.Message; }
        finally { busy = false; UpdateButtons(); }
    }

    private void UpdateButtons()
    {
        foreach (var button in actions) button.IsEnabled = !busy;
        if (openPreview is not null) openPreview.IsEnabled = !busy && pendingPlan is not null;
        if (execute is not null) execute.IsEnabled = !busy && canChangeFirewall && pendingPlan is not null;
        if (rollback is not null) rollback.IsEnabled = !busy && canChangeFirewall && firewallHistory.SelectedItem is SecurityFirewallReceipt { Phase: "Applied" or "RollingBack" };
    }

    private static StackPanel Page() => new() { Margin = new(0, 0, 8, 8) };
    private static ScrollViewer Scroll(UIElement child) => new() { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new(0, 16, 0, 8) };
    private static TextBlock Note(string text) { var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }; note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return note; }
    private static TextBox Output(double height) => new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = height, Margin = new(0, 0, 0, 8) };
    private static ComboBox Choice(string name, params string[] values)
    {
        var choice = new ComboBox { MinWidth = 100, MinHeight = 32, Margin = new(0, 0, 8, 8) };
        foreach (var value in values) choice.Items.Add(new ComboBoxItem { Tag = value, Content = value switch { "Outbound" => "出站", "Inbound" => "入站", "Block" => "阻止", "Allow" => "允许", "Private" => "专用网络", "Public" => "公用网络", "Domain" => "域网络", "Any" => "全部配置", _ => value } });
        choice.SelectedIndex = 0;
        AutomationProperties.SetName(choice, name); choice.ToolTip = name; return choice;
    }
    private static DataGrid Grid(params (string Header, string Path)[] columns)
    {
        var grid = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, Height = 160, SelectionMode = DataGridSelectionMode.Single, Margin = new(0, 0, 0, 8), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        ThemeGrid(grid);
        foreach (var column in columns) grid.Columns.Add(new DataGridTextColumn { Header = column.Header, Binding = new Binding(column.Path) { Converter = new SecurityValueConverter() }, Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 90 });
        return grid;
    }

    internal static void ThemeGrid(DataGrid grid)
    {
        grid.SetResourceReference(Control.BackgroundProperty, "Surface"); grid.SetResourceReference(Control.ForegroundProperty, "Ink");
        grid.SetResourceReference(Control.BorderBrushProperty, "Line"); grid.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Line");
        grid.SetResourceReference(DataGrid.VerticalGridLinesBrushProperty, "Line"); grid.SetResourceReference(DataGrid.RowBackgroundProperty, "Surface");
        grid.SetResourceReference(DataGrid.AlternatingRowBackgroundProperty, "Surface"); grid.BorderThickness = new(1); grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        grid.HeadersVisibility = DataGridHeadersVisibility.Column; grid.RowHeight = 34;
        var header = new Style(typeof(DataGridColumnHeader));
        header.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("HeaderSurface")));
        header.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Muted")));
        header.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("Line")));
        header.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
        header.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        grid.ColumnHeaderStyle = header;
        var row = new Style(typeof(DataGridRow));
        row.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Surface")));
        row.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Ink")));
        var selectedRow = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selectedRow.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Selected")));
        selectedRow.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("SelectionInk"))); row.Triggers.Add(selectedRow); grid.RowStyle = row;
        var cell = new Style(typeof(DataGridCell));
        cell.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Surface")));
        cell.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Ink")));
        cell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 4, 8, 4)));
        var selectedCell = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        selectedCell.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Selected")));
        selectedCell.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("SelectionInk"))); cell.Triggers.Add(selectedCell);
        var focusedCell = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focusedCell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        focusedCell.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("Accent"))); cell.Triggers.Add(focusedCell); grid.CellStyle = cell;
    }

    private sealed class SecurityValueConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
        {
            null => "未知", true => "是", false => "否", "True" => "开启", "False" => "关闭", "Allow" => "允许", "Block" => "阻止",
            "Domain" => "域网络", "Private" => "专用网络", "Public" => "公用网络", "Any" => "全部", "Inbound" => "入站", "Outbound" => "出站",
            "NotConfigured" => "未配置", "Prepared" => "已准备", "Applied" => "已执行", "Unconfirmed" => "未确认", "RollingBack" => "回滚待完成", "RolledBack" => "已回滚",
            SecurityScanKind.Quick => "快速", SecurityScanKind.Custom => "自定义", _ => value
        };
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
