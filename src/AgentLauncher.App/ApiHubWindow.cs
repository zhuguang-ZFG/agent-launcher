using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow : Window
{
    private readonly ApiHubSession session;
    private readonly WorkspaceShell tabs = new();
    private readonly ListView accounts = Table("账号列表", ("账号", "Name", 160), ("站点", "BaseUrl", 240), ("登录身份", "UserName", 120), ("参与批量签到", "Enabled", 90), ("最近结果", "LastStatus", 250));
    private readonly TextBox accountQuickUrlBox = new() { MinWidth = 220, Margin = new(0, 0, 8, 0) };
    private readonly TextBox accountSearchBox = new() { MinWidth = 180, Margin = new(0, 0, 8, 0) };
    private readonly ComboBox accountFilterBox = new() { MinWidth = 120, Margin = new(0, 0, 8, 0) };
    private readonly ListView models = GatewayTable("模型列表");
    private readonly ListView tokens = GatewayTable("令牌列表");
    private readonly ListView channels = GatewayTable("渠道列表");
    private readonly ListView upstreams = Table("上游列表", ("优先顺序 / 名称", "Name", 180), ("协议", "Protocol", 95), ("地址", "BaseUrl", 250), ("认证", "AuthMode", 85), ("启用", "Enabled", 60), ("模型数量", "ModelCount", 80));
    private readonly TextBox upstreamSearchBox = new() { MinWidth = 190, Margin = new(0, 0, 8, 0) };
    private readonly ComboBox upstreamProtocolFilter = new() { MinWidth = 120, Margin = new(0, 0, 8, 0) };
    private readonly ListView upstreamHealth = Table("上游健康状态", ("上游名称", "Name", 180), ("状态", "State", 90), ("连续失败", "ConsecutiveFailures", 80), ("最近延迟(ms)", "LastLatencyMs", 105), ("冷却至", "CooldownText", 150), ("最近错误", "LastErrorCode", 160));
    private readonly ListView usageLogs = Table("用量日志", ("时间", "TimeText", 130), ("协议", "Protocol", 85), ("模型别名", "ModelAlias", 140), ("上游", "UpstreamName", 130), ("状态", "StatusCode", 65), ("延迟(ms)", "LatencyMs", 75), ("输入", "InputText", 70), ("输出", "OutputText", 70), ("错误码", "ErrorText", 120));
    private readonly TabControl localSections = new();
    private readonly TextBlock status = Text("添加站点后，在专用浏览器中登录，再确认账号。", 13);
    private readonly TextBlock gatewaySummary = Text("选择账号后，点击刷新网关。", 13);
    private readonly TextBlock localSummary = Text("", 13);
    private readonly Border headerGatewayPill = new();
    private readonly TextBlock headerGatewayPillText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button headerGatewayToggle = new() { Content = "启动网关", Margin = new(10, 0, 0, 0), MinHeight = 30, Padding = new(12, 4, 12, 4) };
    private readonly Button headerToolboxButton = new() { Content = "工程工具箱", Margin = new(8, 0, 0, 0), MinHeight = 30, Padding = new(12, 4, 12, 4) };
    private readonly Button headerThemeToggle = new() { Content = "切换深色/浅色", Margin = new(8, 0, 0, 0), MinHeight = 30, Padding = new(12, 4, 12, 4) };
    private readonly TextBlock kpiTotalValue = new() { FontSize = 20, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock kpiTotalSub = new() { FontSize = 11.5 };
    private readonly TextBlock kpiSucceededValue = new() { FontSize = 20, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock kpiSucceededSub = new() { FontSize = 11.5 };
    private readonly TextBlock kpiPendingValue = new() { FontSize = 20, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock kpiPendingSub = new() { FontSize = 11.5 };
    private readonly TextBlock kpiAutoValue = new() { FontSize = 14, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock kpiAutoSub = new() { FontSize = 11.5 };
    private readonly TextBlock localStateValue = new() { FontSize = 18, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock localStateSub = new() { FontSize = 11.5 };
    private readonly TextBlock localUpstreamValue = new() { FontSize = 18, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock localUpstreamSub = new() { FontSize = 11.5 };
    private readonly TextBlock localHealthValue = new() { FontSize = 18, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock localHealthSub = new() { FontSize = 11.5 };
    private readonly TextBlock localReqValue = new() { FontSize = 18, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock localReqSub = new() { FontSize = 11.5 };
    private readonly TextBlock localKpiSummary = new() { FontSize = 12, Margin = new(0, 6, 0, 0) };
    private readonly Button cancel = new() { Content = "取消当前操作", IsEnabled = false };
    private CancellationTokenSource? operation;
    private HubGatewaySnapshot? snapshot;
    private Guid? snapshotAccount;
    private bool closeAfterOperation;

    internal ApiHubWindow(Window owner, ApiHubSession session)
    {
        this.session = session; Owner = owner; Title = "账号与网关";
        Width = Math.Min(1160, SystemParameters.WorkArea.Width - 28); Height = Math.Min(820, SystemParameters.WorkArea.Height - 28);
        MinWidth = 640; MinHeight = 460; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.Resources[typeof(Window)];

        var root = new DockPanel { Margin = new(16) };

        // Top Header Bar
        DockTop(root, BuildHeaderBar());

        // Footer status bar
        var footer = new Border { BorderThickness = new(0, 1, 0, 0), Padding = new(0, 12, 0, 0), Margin = new(0, 12, 0, 0) };
        footer.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
        var footerDock = new DockPanel();
        DockPanel.SetDock(cancel, Dock.Right);
        footerDock.Children.Add(cancel);
        status.Margin = new(0, 0, 12, 0);
        status.VerticalAlignment = VerticalAlignment.Center;
        footerDock.Children.Add(status);
        footer.Child = footerDock;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var accountPage = AccountsPage(); var gatewayPage = GatewayPage();
        var localPage = LocalPage(); var clientsPage = ClientsPage();
        tabs.AddPage("公益站账号", "账号", "登录、签到与账号状态", () => accountPage);
        tabs.AddPage("已有网关", "账号", "查看所选账号的模型、令牌和渠道", () => gatewayPage);
        tabs.AddPage("本机聚合", "本机服务", "上游路由、请求记录与每日预算", () => localPage);
        tabs.AddPage("客户端接入", "本机服务", "配置客户端，并绑定到项目启动环境", () => clientsPage);
        tabs.SetResourceReference(BackgroundProperty, "Page");
        tabs.SetResourceReference(ForegroundProperty, "Ink");
        tabs.BorderThickness = new(0);
        root.Children.Add(tabs);
        Content = root;
        tabs.SelectedIndex = 0;
        UiScale.Apply(this);

        cancel.Click += (_, _) => { operation?.Cancel(); status.Text = "正在取消；已提交的签到请刷新确认结果。"; };
        accounts.SelectionChanged += (_, _) => ClearGateway();
        accounts.MouseDoubleClick += (_, _) => { if (accounts.SelectedItem is HubAccount acc) CreateAccountForm(acc).ShowDialog(); };
        upstreams.MouseDoubleClick += async (_, _) => { if (upstreams.SelectedItem is UpstreamRow) await RunAsync(() => EditUpstreamAsync(SelectedUpstream())); };
        AttachAccountContextMenu();
        AttachUpstreamContextMenu();
        headerGatewayToggle.Click += async (_, _) => await RunAsync(ToggleHeaderGatewayAsync);
        headerToolboxButton.Click += (_, _) => new WorkbenchCenterWindow(this).ShowDialog();
        headerThemeToggle.Click += (_, _) => ToggleTheme();
        session.SummaryUpdated += OnSessionSummaryUpdated;
        Closed += (_, _) => session.SummaryUpdated -= OnSessionSummaryUpdated;
        Closing += (_, e) =>
        {
            if (operation is null) return;
            e.Cancel = true; closeAfterOperation = true; operation.Cancel(); status.Text = "正在取消操作，完成后关闭。";
        };
        Render();
    }

    private UIElement BuildHeaderBar()
    {
        var card = new Border { BorderThickness = new(0, 0, 0, 1), Padding = new(0, 0, 0, 12), Margin = new(0, 0, 0, 4) };
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        var right = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new TextBlock { Text = "账号与网关", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new(0, 6, 24, 6), VerticalAlignment = VerticalAlignment.Center });
        headerGatewayPill.Style = (Style)Application.Current.FindResource("StatusPillOff");
        headerGatewayPill.VerticalAlignment = VerticalAlignment.Center;
        headerGatewayPill.Child = headerGatewayPillText;
        AutomationProperties.SetName(headerGatewayToggle, "本机聚合快捷开关");
        AutomationProperties.SetName(headerToolboxButton, "工程工具箱");
        AutomationProperties.SetName(headerThemeToggle, "切换深色/浅色");
        headerToolboxButton.Style = (Style)Application.Current.FindResource("ChipButton");
        headerThemeToggle.Style = (Style)Application.Current.FindResource("ChipButton");
        right.Children.Add(headerGatewayPill);
        right.Children.Add(headerGatewayToggle);
        right.Children.Add(headerToolboxButton);
        right.Children.Add(headerThemeToggle);
        card.Child = right;
        return card;
    }

    internal void ToggleTheme()
    {
        if (Owner is MainWindow main)
        {
            main.ToggleThemeFromHub();
        }
        else
        {
            var isDark = Application.Current.Resources["Page"] is SolidColorBrush b && b.Color == (Color)ColorConverter.ConvertFromString(ThemeTokens.Dark.Page);
            var palette = isDark ? ThemeTokens.Light : ThemeTokens.Dark;
            void Set(string key, string color) => Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            Set("Page", palette.Page);
            Set("Surface", palette.Surface);
            Set("HeaderSurface", palette.Header);
            Set("Line", palette.Line);
            Set("Ink", palette.Ink);
            Set("Muted", palette.Muted);
            Set("Accent", palette.Accent);
            Set("TechAccent", isDark ? "#0284C7" : "#38BDF8");
            Set("BannerOk", isDark ? "#DAFBE1" : "#122B1E");
            Set("BannerWait", isDark ? "#FFF8C5" : "#2C220E");
            Set("BannerBad", isDark ? "#FFEBE9" : "#2F1517");
        }
        Render();
    }

    private void OnSessionSummaryUpdated(HubAutoCheckInBatchResult batch)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(() =>
            {
                Render();
                status.Text = $"自动签到完成：尝试 {batch.Attempted} 个，成功 {batch.Succeeded} 个，待处理/异常 {batch.Failed} 个。";
            });
    }

    private async Task ToggleHeaderGatewayAsync()
    {
        if (session.IsRunning)
        {
            await session.StopAsync();
            Render();
            status.Text = "本机聚合已停止。";
        }
        else
        {
            await StartGatewayAsync();
        }
    }

    private UIElement AccountsPage()
    {
        var page = Page();

        // 4-tile Multi-Site Dashboard KPI Strip
        var kpiGrid = new Grid { Margin = new(0, 0, 0, 14) };
        for (var i = 0; i < 4; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.Children.Add(KpiTile("接入站点", kpiTotalValue, kpiTotalSub, "Ink", new(0, 0, 10, 0), column: 0));
        kpiGrid.Children.Add(KpiTile("今日已签", kpiSucceededValue, kpiSucceededSub, "StatusOkInk", new(0, 0, 10, 0), column: 1));
        kpiGrid.Children.Add(KpiTile("待处理 / 异常", kpiPendingValue, kpiPendingSub, "WarningInk", new(0, 0, 10, 0), column: 2));
        kpiGrid.Children.Add(KpiTile("自动签到", kpiAutoValue, kpiAutoSub, "TechAccent", new(0), column: 3, glow: true));
        DockTop(page, kpiGrid);

        var actionCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 14));
        actionCard.Padding = new(0); actionCard.BorderThickness = new(0); actionCard.Background = Brushes.Transparent;
        var stack = (StackPanel)actionCard.Child;

        // Row 1: Inline Quick-Add + Primary Batch Actions
        var quickRow = new StackPanel { Margin = new(0, 0, 0, 8) };
        var batchButtons = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 0, 8) };
        var checkAllBtn = new Button { Content = "一键签到全部", Style = (Style)Application.Current.FindResource("PrimaryButton"), MinHeight = 32, Padding = new(14, 5, 14, 5), Margin = new(0, 0, 8, 0) };
        checkAllBtn.Click += async (_, _) => await RunAsync(() => CheckInAsync(true));
        var batchImportBtn = new Button { Content = "批量导入站点", Style = (Style)Application.Current.FindResource("ChipButton"), MinHeight = 32, Padding = new(12, 5, 12, 5), Margin = new(0, 0, 8, 0) };
        batchImportBtn.Click += (_, _) => { CreateBatchImportForm().ShowDialog(); };
        var autoSettingBtn = new Button { Content = "自动签到设置", Style = (Style)Application.Current.FindResource("ChipButton"), MinHeight = 32, Padding = new(12, 5, 12, 5) };
        autoSettingBtn.Click += (_, _) => { CreateAutoCheckInForm().ShowDialog(); };
        batchButtons.Children.Add(checkAllBtn);
        batchButtons.Children.Add(batchImportBtn);
        batchButtons.Children.Add(autoSettingBtn);
        DockPanel.SetDock(batchButtons, Dock.Right);
        quickRow.Children.Add(batchButtons);

        var quickAddBar = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
        var quickAddBtn = new Button { Content = "添加并登录", Style = (Style)Application.Current.FindResource("ChipButton"), MinHeight = 34, Padding = new(12, 5, 12, 5), Margin = new(0, 0, 0, 0) };
        quickAddBtn.Click += async (_, _) => await RunAsync(QuickAddAccountFromBarAsync);
        DockPanel.SetDock(quickAddBtn, Dock.Right);
        Hint.SetText(accountQuickUrlBox, "输入站点域名或 URL（如 sub.example.com），回车极速添加并打开登录…");
        AutomationProperties.SetName(accountQuickUrlBox, "极速添加站点地址");
        accountQuickUrlBox.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; await RunAsync(QuickAddAccountFromBarAsync); } };
        quickAddBar.Children.Add(quickAddBtn);
        quickAddBar.Children.Add(accountQuickUrlBox);
        quickRow.Children.Add(quickAddBar);
        stack.Children.Add(quickRow);

        // Row 2: Primary Selected Account Actions + Overflow Menu (Primer-style clean toolbar)
        var selectedRow = Actions(
            ("浏览器登录", async () => { await session.Browser.OpenLoginAsync(SelectedAccount(), Token); status.Text = "已优先通过 Google Chrome 专用窗口打开登录页，完成后请点击「确认登录身份」。"; }),
            ("确认登录身份", BindIdentityAsync),
            ("签到所选", () => CheckInAsync(false)));
        var moreAccountBtn = new Button
        {
            Content = "更多操作 ▾",
            Style = (Style)Application.Current.FindResource("ChipButton"),
            MinHeight = 32,
            Padding = new(12, 5, 12, 5),
            Margin = new(0, 0, 8, 6)
        };
        var moreAccountMenu = new ContextMenu();
        MenuItem OverflowItem(string text, Func<Task> run)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += async (_, _) => await RunAsync(run);
            return mi;
        }
        moreAccountMenu.Items.Add(OverflowItem("仅补签今日未完成", CheckInPendingOnlyAsync));
        moreAccountMenu.Items.Add(OverflowItem("汇总账号余额", RefreshBalancesAsync));
        moreAccountMenu.Items.Add(OverflowItem("高级添加账号", () => { CreateAccountForm(null).ShowDialog(); return Task.CompletedTask; }));
        moreAccountMenu.Items.Add(OverflowItem("编辑账号", () => { CreateAccountForm(SelectedAccount()).ShowDialog(); return Task.CompletedTask; }));
        moreAccountMenu.Items.Add(OverflowItem("移除账号", RemoveAccountAsync));
        moreAccountMenu.Items.Add(OverflowItem("Chrome 默认配置打开", () => { ApiHubBrowser.TryOpenInDefaultChromeProfile(HubUrls.Normalize(SelectedAccount().BaseUrl), out var msg); status.Text = msg; return Task.CompletedTask; }));
        moreAccountMenu.Items.Add(new Separator());
        moreAccountMenu.Items.Add(OverflowItem("全站协议探测（自动识别站点类型）", ProbeAllAccountsAsync));
        moreAccountMenu.Items.Add(OverflowItem("引导登录全部未绑定站点（Chrome）", GuidedChromeLoginPendingAsync));
        moreAccountMenu.Items.Add(OverflowItem("从 Chrome/Edge 收藏夹导入站点", ImportFromBrowserBookmarksAsync));
        moreAccountMenu.Items.Add(OverflowItem("导出加密配置包", ExportBundleAsync));
        moreAccountMenu.Items.Add(OverflowItem("导入加密配置包", ImportBundleAsync));
        moreAccountMenu.Items.Add(new Separator());
        moreAccountMenu.Items.Add(OverflowItem("登出重登", async () => { await session.Browser.ClearSessionAndOpenLoginAsync(SelectedAccount(), Token); status.Text = "已清除原会话并打开登录页，请重新登录后点击「确认登录身份」。"; }));
        moreAccountMenu.Items.Add(OverflowItem("打开待补登站点", OpenPendingAccountAsync));
        moreAccountMenu.Items.Add(OverflowItem("兑换码充值", RedeemCodeAsync));
        moreAccountMenu.Items.Add(OverflowItem("启用 / 暂停", ToggleAccountAsync));
        moreAccountBtn.ContextMenu = moreAccountMenu;
        moreAccountBtn.Click += (_, _) => { moreAccountMenu.PlacementTarget = moreAccountBtn; moreAccountMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; moreAccountMenu.IsOpen = true; };
        selectedRow.Children.Add(moreAccountBtn);
        stack.Children.Add(selectedRow);
        DockTop(page, actionCard);

        // GitHub Primer Box: integrated Box-header (search & filter) + borderless table
        var tableContainer = new DockPanel();
        var boxHeader = new Border
        {
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(14, 10, 14, 10),
            CornerRadius = new(11, 11, 0, 0)
        };
        boxHeader.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
        boxHeader.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
        var filterBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        Hint.SetText(accountSearchBox, "搜索账号名称、站点域名或状态…");
        AutomationProperties.SetName(accountSearchBox, "搜索账号");
        accountSearchBox.TextChanged += (_, _) => ApplyAccountFilter();
        accountFilterBox.Items.Add(new ComboBoxItem { Content = "全部账号", Tag = "all" });
        accountFilterBox.Items.Add(new ComboBoxItem { Content = "仅已启用", Tag = "enabled" });
        accountFilterBox.Items.Add(new ComboBoxItem { Content = "待补登 / 异常", Tag = "pending" });
        accountFilterBox.Items.Add(new ComboBoxItem { Content = "今日已签到", Tag = "ok" });
        accountFilterBox.SelectedIndex = 0;
        AutomationProperties.SetName(accountFilterBox, "筛选账号状态");
        accountFilterBox.SelectionChanged += (_, _) => ApplyAccountFilter();
        var clearFilter = new Button { Content = "重置筛选", Style = (Style)Application.Current.FindResource("QuietButton"), MinHeight = 30, Padding = new(10, 4, 10, 4) };
        clearFilter.Click += (_, _) => { accountSearchBox.Text = ""; accountFilterBox.SelectedIndex = 0; ApplyAccountFilter(); };
        filterBar.Children.Add(accountSearchBox);
        filterBar.Children.Add(accountFilterBox);
        filterBar.Children.Add(clearFilter);
        boxHeader.Child = filterBar;
        DockTop(tableContainer, boxHeader);
        tableContainer.Children.Add(accounts);

        var tableCard = Card(tableContainer, section: false, margin: new(0));
        tableCard.Padding = new(0);
        page.Children.Add(tableCard);
        return page;
    }

    private static Border KpiTile(string label, TextBlock valueBlock, TextBlock subBlock, string valueBrushKey, Thickness margin, int column, bool glow = false)
    {
        var border = new Border
        {
            Style = (Style)Application.Current.FindResource("MetricTile"),
            Margin = margin
        };
        Grid.SetColumn(border, column);
        var stack = new StackPanel();
        var title = new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        valueBlock.SetResourceReference(TextBlock.ForegroundProperty, valueBrushKey);
        valueBlock.FontSize = 18;
        valueBlock.Margin = new(0, 2, 0, 0);
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        stack.Children.Add(title);
        stack.Children.Add(valueBlock);
        border.ToolTip = subBlock;
        border.Child = stack;
        return border;
    }

    internal FormWindow CreateAutoCheckInForm()
    {
        var current = session.State.AutoCheckIn;
        var form = new FormWindow(this, "自动签到设置",
            [("enabled", "开启定时自动签到", current.Enabled.ToString().ToLowerInvariant(), false),
             ("interval", "检查间隔（分钟，5–1440）", current.IntervalMinutes.ToString(CultureInfo.InvariantCulture), false),
             ("startup", "打开账号与网关时立即执行一次检查", current.CheckInOnStartup.ToString().ToLowerInvariant(), false),
             ("windowEnabled", "仅在指定 UTC 时间窗自动签到", (current.WindowPolicy is not null).ToString().ToLowerInvariant(), false),
             ("windowStart", "UTC 开始（HH:mm）", current.WindowPolicy?.WindowStart.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "00:00", false),
             ("windowEnd", "UTC 结束（HH:mm，支持 24:00）", current.WindowPolicy is { WindowEnd.TotalDays: 1 } ? "24:00" : current.WindowPolicy?.WindowEnd.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "02:00", false),
             ("jitter", "分散执行范围（0–60 分钟）", (current.WindowPolicy?.JitterMinutes ?? 15).ToString(CultureInfo.InvariantCulture), false)],
            "时间窗使用 UTC：中国标准时间为 UTC+8。结束早于开始表示跨午夜（如 22:00–02:00）；窗口内按账号分散执行，每个窗口成功后不再重复。启动检查也遵守时间窗，手动签到不受限制。关闭自动签到会取消后台等待。账号的最早签到小时仍按本机时间生效。",
            bools: ["enabled", "startup", "windowEnabled"],
            applyLabel: "保存设置");
        form.ApplyAsync = async draft =>
        {
            if (!int.TryParse(draft.ReadValue("interval").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
                throw new InvalidDataException("检查间隔必须是整数（5 到 1440 分钟）。");
            var next = new HubAutoCheckInSettings
            {
                Enabled = draft.ReadValue("enabled") == "true",
                IntervalMinutes = minutes,
                CheckInOnStartup = draft.ReadValue("startup") == "true"
            };
            if (draft.ReadValue("windowEnabled") == "true")
            {
                if (!TimeSpan.TryParseExact(draft.ReadValue("windowStart").Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var start))
                    throw new InvalidDataException("窗口开始使用 HH:mm，例如 00:00。");
                var endText = draft.ReadValue("windowEnd").Trim();
                var end = TimeSpan.FromDays(1);
                if (endText != "24:00" && !TimeSpan.TryParseExact(endText, @"hh\:mm", CultureInfo.InvariantCulture, out end))
                    throw new InvalidDataException("窗口结束使用 HH:mm，可填 24:00。");
                if (!int.TryParse(draft.ReadValue("jitter").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var jitter))
                    throw new InvalidDataException("分散执行范围必须是 0–60 的整数分钟。");
                next.WindowPolicy = new() { WindowStart = start, WindowEnd = end, JitterMinutes = jitter };
            }
            await session.UpdateAutoCheckInAsync(next);
            Render();
            status.Text = next.Enabled ? $"自动签到已开启：每 {next.IntervalMinutes} 分钟检查一次。" : "自动签到已关闭。";
            return true;
        };
        return form;
    }

    private async Task OpenPendingAccountAsync()
    {
        var summary = ApiHubAccountAggregator.Summarize(session.State.Accounts);
        var pending = summary.Sites.FirstOrDefault(s => s.Failed)
            ?? summary.Sites.FirstOrDefault(s => s.Enabled && !s.SucceededToday);
        if (pending is null)
        {
            status.Text = "当前没有待补登或异常站点。";
            return;
        }
        var target = session.State.Accounts.First(a => a.Id == pending.AccountId);
        accounts.SelectedItem = target;
        await session.Browser.OpenLoginAsync(target, Token);
        status.Text = $"已打开待补登站点「{target.Name}」，请在浏览器中完成登录或验证后点击「确认登录身份」。";
    }

    private async Task ProbeAllAccountsAsync()
    {
        var list = session.State.Accounts.Where(a => a.Enabled).ToArray();
        if (list.Length == 0)
        {
            status.Text = "当前没有已启用的公益站账号。";
            return;
        }
        status.Text = $"正在并发探测 {list.Length} 个站点的协议类型与连通性...";
        var results = await ApiHubSiteDiscovery.ProbeAllAsync(list, maxConcurrency: 8, Token);
        var map = results.ToDictionary(r => r.AccountId);
        var updatedFamilies = 0;
        var reachableCount = results.Count(r => r.Reachable);
        await session.SaveAsync(state =>
        {
            foreach (var acc in state.Accounts)
            {
                if (!map.TryGetValue(acc.Id, out var probe)) continue;
                if (acc.Family == "auto" && probe.DetectedFamily != "auto")
                {
                    acc.Family = probe.DetectedFamily;
                    updatedFamilies++;
                }
                if (string.IsNullOrWhiteSpace(acc.UserId) && (acc.LastStatus == "未检查" || acc.LastStatus.StartsWith("已识别", StringComparison.Ordinal) || acc.LastStatus.StartsWith("连接异常", StringComparison.Ordinal) || acc.LastStatus.StartsWith("需 Chrome", StringComparison.Ordinal) || acc.LastStatus.StartsWith("站点", StringComparison.Ordinal)))
                {
                    acc.LastStatus = probe.Summary;
                }
            }
        });
        Render();
        status.Text = $"全站协议探测完成：{reachableCount}/{results.Length} 个站点可达，自动识别更新 {updatedFamilies} 个站点类型。";
    }

    private async Task GuidedChromeLoginPendingAsync()
    {
        var pending = session.State.Accounts
            .Where(a => a.Enabled && string.IsNullOrWhiteSpace(a.UserId))
            .ToArray();
        if (pending.Length == 0)
        {
            status.Text = "所有已启用站点均已绑定登录身份，可直接点击「一键签到全部」。";
            return;
        }
        var batch = pending.Take(5).ToArray();
        var opened = 0;
        foreach (var acc in batch)
        {
            Token.ThrowIfCancellationRequested();
            if (ApiHubBrowser.TryOpenInDefaultChromeProfile(HubUrls.Normalize(acc.BaseUrl), out _))
                opened++;
        }
        accounts.SelectedItem = batch[0];
        status.Text = $"已通过 Google Chrome 默认配置打开前 {opened} 个未绑定站点（共 {pending.Length} 个待绑定）。若需隔离自动签到会话，请用「浏览器登录」后点「确认登录身份」。";
        await Task.CompletedTask;
    }

    private async Task ImportFromBrowserBookmarksAsync()
    {
        var entries = await Task.Run(ApiHubSiteDiscovery.ReadBrowserBookmarks, Token);
        if (entries.Length == 0)
        {
            status.Text = "未在本地 Chrome / Edge 收藏夹中发现可用 HTTPS 书签（Chrome Default 收藏夹当前为空）。";
            return;
        }
        var candidates = entries.Where(e =>
            !session.State.Accounts.Any(a => string.Equals(a.BaseUrl, e.Url, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (candidates.Length == 0)
        {
            status.Text = $"已扫描 {entries.Length} 条浏览器书签，均已在账号列表中。";
            return;
        }
        var lines = string.Join("\n", candidates.Select(c => $"{c.Title}|{c.Url}"));
        var form = CreateBatchImportForm();
        form.SetValue("urls", lines);
        form.SetNote($"从 Chrome / Edge 收藏夹扫描到 {candidates.Length} 个未导入书签站点；请删去不需要的非公益站后点击「批量导入」。");
        form.ShowDialog();
    }

    private UIElement GatewayPage()
    {
        var page = Page();
        var summaryCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var summaryStack = (StackPanel)summaryCard.Child;
        summaryStack.Children.Add(NoteText("使用「公益站账号」中当前选中的账号。支持的管理项由站点类型和账号权限决定。"));
        summaryStack.Children.Add(Actions(("刷新网关", RefreshGatewayAsync), ("打开原站管理", async () =>
        {
            await session.Browser.OpenPageAsync(SelectedAccount(), "/", Token);
            status.Text = "已打开所选账号的站点，可在原站完成完整管理。";
        })));
        gatewaySummary.Margin = new(0, 4, 0, 0);
        summaryStack.Children.Add(gatewaySummary);
        DockTop(page, summaryCard);

        var sections = new TabControl { BorderThickness = new(0), Padding = new(0, 8, 0, 0) };
        sections.SetResourceReference(BackgroundProperty, "Page");
        sections.SetResourceReference(ForegroundProperty, "Ink");
        sections.Items.Add(new TabItem { Header = "模型", Content = Card(models, section: false, margin: new(0, 4, 0, 0)) });

        var tokenPage = new DockPanel();
        DockTop(tokenPage, Actions(
            ("创建令牌", CreateTokenAsync),
            ("启用 / 禁用令牌", () => ToggleRemoteAsync(false)),
            ("删除令牌", DeleteTokenAsync)));
        tokenPage.Children.Add(tokens);
        sections.Items.Add(new TabItem { Header = "令牌", Content = Card(tokenPage, section: false, margin: new(0, 4, 0, 0)) });

        var channelPage = new DockPanel();
        DockTop(channelPage, Actions(
            ("启用 / 禁用渠道", () => ToggleRemoteAsync(true)),
            ("测试渠道", TestChannelAsync)));
        channelPage.Children.Add(channels);
        sections.Items.Add(new TabItem { Header = "渠道 / 上游账号", Content = Card(channelPage, section: false, margin: new(0, 4, 0, 0)) });

        page.Children.Add(sections);
        return page;
    }

    private UIElement LocalPage()
    {
        var page = Page();

        var localKpiGrid = new Grid { Margin = new(0, 0, 0, 12) };
        for (var i = 0; i < 4; i++) localKpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        localKpiGrid.Children.Add(KpiTile("网关状态", localStateValue, localStateSub, "StatusOkInk", new(0, 0, 10, 0), column: 0));
        localKpiGrid.Children.Add(KpiTile("已启用上游", localUpstreamValue, localUpstreamSub, "Ink", new(0, 0, 10, 0), column: 1));
        localKpiGrid.Children.Add(KpiTile("健康上游", localHealthValue, localHealthSub, "TechAccent", new(0, 0, 10, 0), column: 2));
        localKpiGrid.Children.Add(KpiTile("已记录请求", localReqValue, localReqSub, "Ink", new(0), column: 3, glow: true));
        DockTop(page, localKpiGrid);

        // Status & Endpoints Card
        var statusCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var statusStack = (StackPanel)statusCard.Child;
        statusCard.Padding = new(0); statusCard.BorderThickness = new(0); statusCard.Background = Brushes.Transparent;
        var gatewayActions = Actions(
            ("在线测试对话", TestLocalGatewayAsync),
            ("用户与访问令牌", () => { new ApiHubAdminWindow(this, session).Show(); return Task.CompletedTask; }),
            ("迁移本机 New API", () => { new ApiHubNewApiMigrationWindow(this, session).Show(); return Task.CompletedTask; }),
            ("迁移 CC Switch", () => { new CcSwitchMigrationWindow(this, session).Show(); return Task.CompletedTask; }),
            ("路由与预算策略", EditRoutingAndBudgetAsync),
            ("今日预算", CheckDailyBudgetAsync));
        var connectionMenu = new ContextMenu();
        var connectionButton = new Button { Content = "连接与配置 ▾", ContextMenu = connectionMenu, Margin = new(0, 0, 8, 6) };
        connectionButton.Click += (_, _) => { connectionMenu.PlacementTarget = connectionButton; connectionMenu.IsOpen = true; };
        foreach (var (label, run) in new (string, Func<Task>)[]
        {
            ("设置端口", EditPortAsync),
            ("生成 / 重置访问密钥", RotateKeyAsync),
            ("复制 OpenAI 地址", () => CopyAsync(session.Gateway?.BaseUrl ?? $"http://127.0.0.1:{session.State.LocalGateway.Port}/v1")),
            ("复制 Anthropic 地址", () => CopyAsync($"http://127.0.0.1:{session.State.LocalGateway.Port}")),
            ("复制 Gemini 地址", () => CopyAsync($"http://127.0.0.1:{session.State.LocalGateway.Port}/v1beta")),
            ("复制访问密钥", () => CopyAsync(session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey))),
            ("复制 Bash 环境", CopyBashEnvAsync),
            ("复制 PowerShell 环境", CopyPowerShellEnvAsync),
            ("复制 cURL 测试", CopyCurlTestAsync)
        })
        {
            var btn = new MenuItem { Header = label };
            AutomationProperties.SetName(btn, label);
            btn.Click += async (_, _) => await RunAsync(run);
            connectionMenu.Items.Add(btn);
        }
        gatewayActions.Children.Add(connectionButton);
        statusStack.Children.Add(gatewayActions);
        localKpiSummary.SetResourceReference(TextBlock.ForegroundProperty, "TechAccent");
        localSummary.Margin = new(0, 4, 0, 0);
        statusCard.ToolTip = localSummary;
        DockTop(page, statusCard);

        // Sub-tabs: Upstreams, Health Status, Usage Logs
        localSections.BorderThickness = new(0);
        localSections.Padding = new(0, 8, 0, 0);
        localSections.SetResourceReference(BackgroundProperty, "Page");
        localSections.SetResourceReference(ForegroundProperty, "Ink");

        var upstreamsPage = new DockPanel();
        DockTop(upstreamsPage, Actions(
            ("添加上游", () => EditUpstreamAsync(null)),
            ("编辑上游", () => EditUpstreamAsync(SelectedUpstream())),
            ("启用 / 停用上游", ToggleUpstreamEnabledAsync),
            ("探测上游", ProbeSelectedUpstreamAsync),
            ("批量探测全部", ProbeAllUpstreamsAsync),
            ("上移", () => MoveUpstreamAsync(-1)),
            ("下移", () => MoveUpstreamAsync(1)),
            ("移除上游", RemoveUpstreamAsync)));
        var upstreamHeader = new Border
        {
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(14, 10, 14, 10),
            CornerRadius = new(11, 11, 0, 0)
        };
        upstreamHeader.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
        upstreamHeader.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
        var upstreamFilterBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        Hint.SetText(upstreamSearchBox, "搜索上游名称或地址…");
        AutomationProperties.SetName(upstreamSearchBox, "搜索上游");
        upstreamSearchBox.TextChanged += (_, _) => ApplyUpstreamFilter();
        upstreamProtocolFilter.Items.Add(new ComboBoxItem { Content = "全部协议", Tag = "all" });
        upstreamProtocolFilter.Items.Add(new ComboBoxItem { Content = "OpenAI", Tag = "openai" });
        upstreamProtocolFilter.Items.Add(new ComboBoxItem { Content = "Anthropic", Tag = "anthropic" });
        upstreamProtocolFilter.Items.Add(new ComboBoxItem { Content = "Gemini", Tag = "gemini" });
        upstreamProtocolFilter.SelectedIndex = 0;
        AutomationProperties.SetName(upstreamProtocolFilter, "筛选上游协议");
        upstreamProtocolFilter.SelectionChanged += (_, _) => ApplyUpstreamFilter();
        var clearUpstreamFilter = new Button { Content = "重置", Style = (Style)Application.Current.FindResource("QuietButton"), MinHeight = 30, Padding = new(10, 4, 10, 4) };
        clearUpstreamFilter.Click += (_, _) => { upstreamSearchBox.Text = ""; upstreamProtocolFilter.SelectedIndex = 0; ApplyUpstreamFilter(); };
        upstreamFilterBar.Children.Add(upstreamSearchBox);
        upstreamFilterBar.Children.Add(upstreamProtocolFilter);
        upstreamFilterBar.Children.Add(clearUpstreamFilter);
        upstreamHeader.Child = upstreamFilterBar;
        DockTop(upstreamsPage, upstreamHeader);
        upstreamsPage.Children.Add(upstreams);
        var upstreamsCard = Card(upstreamsPage, section: false, margin: new(0, 4, 0, 0));
        upstreamsCard.Padding = new(0);
        localSections.Items.Add(new TabItem { Header = "上游列表", Content = upstreamsCard });

        var healthPage = new DockPanel();
        DockTop(healthPage, Actions(
            ("刷新健康状态", () => { RefreshLocalDiagnostics(); status.Text = "已刷新上游健康状态。"; return Task.CompletedTask; }),
            ("重置健康冷却", () => { session.Gateway?.ResetUpstreamHealth(); RefreshLocalDiagnostics(); status.Text = "已重置所有上游健康冷却状态。"; return Task.CompletedTask; })));
        healthPage.Children.Add(upstreamHealth);
        localSections.Items.Add(new TabItem { Header = "健康状态", Content = Card(healthPage, section: false, margin: new(0, 4, 0, 0)) });

        var logsPage = new DockPanel();
        DockTop(logsPage, Actions(
            ("刷新用量日志", () => { RefreshLocalDiagnostics(); status.Text = "已刷新用量日志。"; return Task.CompletedTask; }),
            ("用量汇总与费用估算", ShowUsageSummaryAsync),
            ("每日预算熔断评估", CheckDailyBudgetAsync),
            ("核对未知用量", ReconcileBudgetAsync),
            ("导出日志 CSV", ExportUsageLogsCsvAsync)));
        logsPage.Children.Add(usageLogs);
        localSections.Items.Add(new TabItem { Header = "用量日志", Content = Card(logsPage, section: false, margin: new(0, 4, 0, 0)) });

        page.Children.Add(localSections);
        return page;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (operation is not null) return;
        operation = new(); tabs.IsEnabled = false; headerGatewayToggle.IsEnabled = false; cancel.IsEnabled = true;
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "操作已取消；若已发送签到或管理请求，请刷新状态后再决定是否重试。"; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Protocol errors are already redacted; never show arbitrary upstream response or credentials.
            status.Text = error is InvalidDataException or InvalidOperationException or IOException ? error.Message : "操作未完成，请检查浏览器登录、站点连接或本机端口后重试。";
        }
        finally
        {
            operation.Dispose(); operation = null; tabs.IsEnabled = true; headerGatewayToggle.IsEnabled = true; cancel.IsEnabled = false;
            if (closeAfterOperation) Close();
        }
    }

    private CancellationToken Token => operation?.Token ?? CancellationToken.None;
    private HubAccount SelectedAccount() => accounts.SelectedItem as HubAccount ?? throw new InvalidOperationException("请先在公益站账号页选择一个账号。");
    private HubUpstream SelectedUpstream()
    {
        if (upstreams.SelectedItem is not UpstreamRow row) throw new InvalidOperationException("请先选择一个上游。");
        return session.State.LocalGateway.Upstreams.Single(item => item.Id == row.Id);
    }

    internal FormWindow CreateAccountForm(HubAccount? existing = null)
    {
        var editing = existing is not null;
        var form = new FormWindow(this, editing ? "编辑公益站账号" : "添加公益站账号",
            [("preset", "站点预设", "manual", false),
             ("url", "站点地址（支持直接输入域名，自动补全 https://）", existing?.BaseUrl ?? "https://", false),
             ("name", "账号备注（留空自动取站点域名）", existing?.Name ?? "", false),
             ("family", "站点类型", existing?.Family ?? "auto", false),
             ("earliestHour", "最早签到小时（0–23，留空不限）", existing?.EarliestCheckInHour?.ToString(CultureInfo.InvariantCulture) ?? "", false),
             ("relogin", "需登出后重新登录再签到", (existing?.RequireReloginBeforeCheckIn ?? false).ToString().ToLowerInvariant(), false),
             ("enabled", "参与批量与自动签到", (existing?.Enabled ?? true).ToString().ToLowerInvariant(), false),
             ("openLoginAfterSave", editing ? "保存后立即打开浏览器登录" : "添加后立即打开浏览器登录", (!editing).ToString().ToLowerInvariant(), false)],
            "同一站点的不同账号请分别添加。选择「站点预设」可自动填充常见站点类型与签到策略；站点地址支持直接输入域名（如 sub.example.com），账号备注留空时自动使用域名。", choices: new()
            {
                ["preset"] = [("manual", "手动填写 / 自定义站点"), ("agentrouter", "AgentRouter (https://agentrouter.org · 需登出重登)"), ("anyrouter", "AnyRouter (https://anyrouter.top · 8点后签到)"), ("sub-omniai", "Sub2API (https://sub.omniai.cc)"), ("new-api", "New API 标准站 (https://api.example.com)"), ("veloera", "Veloera 站点 (https://veloera.example.com)"), ("sub2api", "Sub2API 站点 (https://sub2.example.com)"), ("xiaobai", "小白侧车 (http://127.0.0.1:端口)")],
                ["family"] = [("auto", "自动识别"), ("new-api", "New API"), ("veloera", "Veloera"), ("sub2api", "Sub2API"), ("sub2api-pro", "Sub2API Pro"), ("sub2api-user", "Sub2API user/checkin 分支"), ("sub2api-chatflows", "ChatflowsAI（北京时间中午重置）"), ("xiaobai", "小白签到侧车")]
            }, bools: ["relogin", "enabled", "openLoginAfterSave"], applyLabel: editing ? "保存修改" : "添加账号");
        var presetCombo = Descendants(form).OfType<ComboBox>().FirstOrDefault();
        if (presetCombo is not null)
        {
            presetCombo.SelectionChanged += (_, _) =>
            {
                var preset = form.ReadValue("preset");
                if (preset == "agentrouter")
                {
                    if (string.IsNullOrWhiteSpace(form.ReadValue("url")) || form.ReadValue("url") == "https://") form.SetValue("url", "https://agentrouter.org");
                    if (string.IsNullOrWhiteSpace(form.ReadValue("name"))) form.SetValue("name", "agentrouter.org");
                    form.SetValue("family", "auto");
                    form.SetValue("earliestHour", "");
                    form.SetValue("relogin", "true");
                    form.SetNote("AgentRouter：会话过期后需先「登出重登」再签到，已自动填充地址与策略。");
                }
                else if (preset == "anyrouter")
                {
                    if (string.IsNullOrWhiteSpace(form.ReadValue("url")) || form.ReadValue("url") == "https://") form.SetValue("url", "https://anyrouter.top");
                    if (string.IsNullOrWhiteSpace(form.ReadValue("name"))) form.SetValue("name", "anyrouter.top");
                    form.SetValue("family", "auto");
                    form.SetValue("earliestHour", "8");
                    form.SetValue("relogin", "false");
                    form.SetNote("AnyRouter：每日 08:00 后才允许自动签到，已自动填充地址并设置最早签到小时为 8。");
                }
                else if (preset == "sub-omniai")
                {
                    form.SetValue("family", "sub2api");
                    if (string.IsNullOrWhiteSpace(form.ReadValue("name"))) form.SetValue("name", "sub.omniai.cc");
                    form.SetValue("url", "https://sub.omniai.cc");
                    form.SetValue("earliestHour", "");
                    form.SetValue("relogin", "false");
                    form.SetNote("Sub2API (sub.omniai.cc)：已自动填充地址与 Sub2API 类型；支持网关与令牌管理，若站点未开启签到接口将安全提示暂不支持。");
                }
                else if (preset == "new-api")
                {
                    form.SetValue("family", "new-api");
                    form.SetNote("New API 标准站：支持直接输入域名，支持 /api/user/checkin 与令牌/渠道管理。");
                }
                else if (preset == "veloera")
                {
                    form.SetValue("family", "veloera");
                    form.SetNote("Veloera 站点：支持直接输入域名，支持 /api/user/checkin 与兑换码。");
                }
                else if (preset == "sub2api")
                {
                    form.SetValue("family", "sub2api");
                    form.SetNote("Sub2API 站点：支持直接输入域名，支持签到与令牌创建。");
                }
                else if (preset == "xiaobai")
                {
                    form.SetValue("family", "xiaobai");
                    if (form.ReadValue("url") == "https://") form.SetValue("url", "http://127.0.0.1:8080");
                    form.SetNote("小白侧车：通常运行在本机回环地址 http://127.0.0.1:<端口>。");
                }
                else
                {
                    form.SetNote("同一站点的不同账号请分别添加。支持直接输入域名，账号备注留空时自动使用域名。");
                }
            };
        }
        form.ApplyAsync = async draft =>
        {
            var rawUrl = draft.ReadValue("url").Trim();
            if (rawUrl.Length > 0 && !rawUrl.Contains("://", StringComparison.Ordinal))
                rawUrl = (rawUrl.StartsWith("127.0.0.1", StringComparison.Ordinal) || rawUrl.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ? "http://" : "https://") + rawUrl;
            var normalizedUrl = HubUrls.Normalize(rawUrl);

            var name = draft.ReadValue("name").Trim();
            if (name.Length == 0 && Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var parsedUri) && !string.IsNullOrWhiteSpace(parsedUri.Host))
                name = parsedUri.Host;

            var family = draft.ReadValue("family");
            var preset = draft.ReadValue("preset");
            if (family == "auto" && preset is "new-api" or "veloera" or "sub2api" or "xiaobai")
                family = preset;
            else if (family == "auto" && preset == "sub-omniai")
                family = "sub2api";
            int? earliestHour = null;
            var earliestText = draft.ReadValue("earliestHour").Trim();
            if (earliestText.Length > 0)
            {
                if (!int.TryParse(earliestText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedHour) || parsedHour is < 0 or > 23)
                    throw new InvalidDataException("最早签到小时必须是 0 到 23 之间的整数，或留空。");
                earliestHour = parsedHour;
            }
            var account = existing?.Copy() ?? new HubAccount();
            account.Name = name;
            account.BaseUrl = normalizedUrl;
            account.Family = family;
            account.EarliestCheckInHour = earliestHour;
            account.RequireReloginBeforeCheckIn = draft.ReadValue("relogin") == "true";
            account.Enabled = draft.ReadValue("enabled") == "true";
            account.Validate();
            await session.SaveAsync(state =>
            {
                var idx = state.Accounts.FindIndex(item => item.Id == account.Id);
                if (idx >= 0) state.Accounts[idx] = account;
                else state.Accounts.Add(account);
            });
            Render(account.Id);
            if (draft.ReadValue("openLoginAfterSave") == "true")
            {
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        await session.Browser.OpenLoginAsync(account, CancellationToken.None);
                        status.Text = $"已保存并打开「{account.Name}」登录页，请完成登录后点击「确认登录身份」。";
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        status.Text = $"账号已保存，打开浏览器登录页失败：{ex.Message}";
                    }
                });
            }
            else
            {
                status.Text = editing ? $"已更新账号「{account.Name}」。" : $"已添加账号「{account.Name}」。";
            }
            return true;
        };
        return form;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var nested in Descendants(child))
                yield return nested;
    }

    private async Task BindIdentityAsync()
    {
        var account = SelectedAccount(); var identity = await session.Client.ReadIdentityAsync(account, Token);
        if (account.UserId.Length != 0 && account.UserId != identity.UserId && MessageBox.Show(this,
            $"此浏览器当前登录为 {identity.UserName}（{identity.UserId}），原绑定为 {account.UserName}（{account.UserId}）。是否替换绑定？", "确认更换账号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state =>
        {
            var updated = state.Accounts.Single(item => item.Id == account.Id);
            updated.UserId = identity.UserId; updated.UserName = identity.UserName;
            if (updated.Family == "auto") updated.Family = identity.Family;
            updated.LastStatus = "已确认登录身份";
        });
        Render(account.Id); status.Text = "身份已绑定：" + identity.UserName + "。可以签到或查看网关。";
    }

    private async Task CheckInPendingOnlyAsync()
    {
        var summary = ApiHubAccountAggregator.Summarize(session.State.Accounts);
        var pendingIds = summary.Sites.Where(s => s.Enabled && !s.SucceededToday).Select(s => s.AccountId).ToHashSet();
        var batch = session.State.Accounts.Where(a => pendingIds.Contains(a.Id)).Select(a => a.Copy()).ToArray();
        if (batch.Length == 0)
        {
            status.Text = "今日所有已启用账号均已完成签到，无需补签。";
            return;
        }
        var selected = accounts.SelectedItem as HubAccount;
        var done = 0; var success = 0;
        foreach (var account in batch)
        {
            Token.ThrowIfCancellationRequested(); status.Text = $"正在补签 {++done}/{batch.Length}：{account.Name}";
            HubCheckInResult result;
            try { result = await session.Client.CheckInAsync(account, Token); }
            catch (OperationCanceledException) { result = new(HubCheckInState.Uncertain, "已取消，请刷新确认是否签到成功"); }
            catch (Exception error) when (error is not OutOfMemoryException) { result = new(HubCheckInState.Failed, "连接失败，请检查登录或站点连接"); }
            if (result.State is HubCheckInState.Succeeded or HubCheckInState.AlreadyChecked) success++;
            var message = result.Message + (result.Reward is { Length: > 0 } ? " · " + result.Reward : "");
            await session.SaveAsync(state =>
            {
                var updated = state.Accounts.Single(item => item.Id == account.Id);
                updated.LastStatus = message.Length <= 500 ? message : message[..500]; updated.LastCheckedAt = DateTimeOffset.UtcNow; updated.CheckInPeriodEndsAt = result.PeriodEndsAt;
            });
            Render(selected?.Id); Token.ThrowIfCancellationRequested();
        }
        status.Text = $"补签完成：检查 {done} 个待处理账号，{success} 个已成功。";
    }

    private async Task CheckInAsync(bool all)
    {
        var selected = accounts.SelectedItem as HubAccount;
        var batch = all ? session.State.Accounts.Where(item => item.Enabled).Select(item => item.Copy()).ToArray() : [SelectedAccount().Copy()];
        if (batch.Length == 0) throw new InvalidOperationException("没有参与签到的账号。");
        var done = 0; var success = 0;
        foreach (var account in batch)
        {
            Token.ThrowIfCancellationRequested(); status.Text = $"正在检查 {++done}/{batch.Length}：{account.Name}";
            HubCheckInResult result;
            try { result = await session.Client.CheckInAsync(account, Token); }
            catch (OperationCanceledException) { result = new(HubCheckInState.Uncertain, "已取消，请刷新确认是否签到成功"); }
            catch (Exception error) when (error is not OutOfMemoryException) { result = new(HubCheckInState.Failed, "连接失败，请检查登录或站点连接"); }
            if (result.State is HubCheckInState.Succeeded or HubCheckInState.AlreadyChecked) success++;
            var message = result.Message + (result.Reward is { Length: > 0 } ? " · " + result.Reward : "");
            await session.SaveAsync(state =>
            {
                var updated = state.Accounts.Single(item => item.Id == account.Id);
                updated.LastStatus = message.Length <= 500 ? message : message[..500]; updated.LastCheckedAt = DateTimeOffset.UtcNow; updated.CheckInPeriodEndsAt = result.PeriodEndsAt;
            });
            Render(selected?.Id); Token.ThrowIfCancellationRequested();
        }
        status.Text = $"已检查 {done} 个账号，{success} 个已完成签到。各账号结果见列表。";
    }

    internal FormWindow CreateRedeemCodeForm(HubAccount account)
    {
        var form = new FormWindow(this, "兑换码充值",
            [("key", "兑换码", "", false)],
            $"将为账号「{account.Name}」提交兑换码充值（New API / Veloera 站点支持）。",
            applyLabel: "兑换");
        form.ApplyAsync = async draft =>
        {
            var result = await session.Client.RedeemCodeAsync(account, draft.ReadValue("key"), Token);
            await session.SaveAsync(state =>
            {
                var updated = state.Accounts.Single(item => item.Id == account.Id);
                updated.LastStatus = result;
                updated.LastCheckedAt = DateTimeOffset.UtcNow;
            });
            Render(account.Id);
            status.Text = result;
            return true;
        };
        return form;
    }

    private Task RedeemCodeAsync()
    {
        var account = SelectedAccount();
        CreateRedeemCodeForm(account).ShowDialog();
        return Task.CompletedTask;
    }

    private async Task ToggleAccountAsync()
    {
        var account = SelectedAccount(); await session.SaveAsync(state => state.Accounts.Single(item => item.Id == account.Id).Enabled = !account.Enabled); Render(account.Id);
    }

    private async Task RemoveAccountAsync()
    {
        var account = SelectedAccount();
        if (MessageBox.Show(this, $"移除账号「{account.Name}」？浏览器资料将保留在本机。", "移除账号", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.Accounts.RemoveAll(item => item.Id == account.Id)); Render();
    }

    private void ClearGateway()
    {
        snapshot = null; snapshotAccount = null; models.ItemsSource = null; tokens.ItemsSource = null; channels.ItemsSource = null;
        gatewaySummary.Text = accounts.SelectedItem is HubAccount account ? "当前账号：" + account.Name + "。点击刷新网关读取数据。" : "请先在公益站账号页选择一个账号。";
    }

    private async Task RefreshGatewayAsync()
    {
        var account = SelectedAccount(); ClearGateway();
        var loaded = await session.Client.ReadGatewayAsync(account, Token);
        snapshot = loaded; snapshotAccount = account.Id;
        models.ItemsSource = loaded.Models; tokens.ItemsSource = loaded.Tokens; channels.ItemsSource = loaded.Channels;
        gatewaySummary.Text = account.Name + " · " + loaded.Identity.UserName + "\n" + loaded.Summary + (loaded.Notices.Length > 0 ? "\n" + string.Join("\n", loaded.Notices) : "");
        status.Text = "网关数据已刷新。列表只显示摘要，令牌原值请在原站查看。";
    }

    internal FormWindow CreateTokenForm()
    {
        return new FormWindow(this, "创建令牌",
            [("name", "令牌名称", "Agent Launcher", false),
             ("unlimited", "无限额度", "true", false),
             ("remain", "限定额度（非无限时生效）", "0", false),
             ("expired", "过期时间 Unix 秒（-1 为永不过期）", "-1", false)],
            "支持设置无限额度或指定剩余额度与过期时间（Sub2API 站点仅使用名称）。创建后请在原站查看密钥。",
            bools: ["unlimited"],
            applyLabel: "创建");
    }

    internal async Task SubmitCreateTokenFormAsync(HubAccount account, FormWindow form)
    {
        var unlimited = form.ReadValue("unlimited") == "true";
        if (!long.TryParse(form.ReadValue("remain").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remainQuota))
            throw new InvalidDataException("剩余额度必须是整数。");
        if (!long.TryParse(form.ReadValue("expired").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var expiredTime))
            throw new InvalidDataException("过期时间必须是整数（-1 表示永不过期）。");
        var request = new HubTokenCreateRequest(form.ReadValue("name").Trim(), unlimited, remainQuota, expiredTime);
        request.Validate();
        ClearGateway();
        await session.Client.CreateTokenAsync(account, request, Token);
        await RefreshGatewayAsync();
    }

    private async Task CreateTokenAsync()
    {
        var account = SelectedAccount();
        if (snapshotAccount != account.Id || snapshot is null) throw new InvalidOperationException("请先刷新当前账号的网关数据。");
        var form = CreateTokenForm();
        // Close the draft before sending; an uncertain write never leaves a retry button on the same submission.
        if (form.ShowDialog() != true) return;
        await SubmitCreateTokenFormAsync(account, form);
    }

    private async Task DeleteTokenAsync()
    {
        var account = SelectedAccount();
        if (snapshotAccount != account.Id || snapshot is null) throw new InvalidOperationException("请先刷新当前账号的网关数据。");
        if (tokens.SelectedItem is not HubGatewayRow row) throw new InvalidOperationException("请先选择要删除的令牌。");
        if (MessageBox.Show(this, $"确认删除令牌「{row.Name}」？此操作不可撤销。", "删除令牌", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        ClearGateway();
        await session.Client.DeleteTokenAsync(account, row.Id, Token);
        await RefreshGatewayAsync();
        status.Text = $"已删除令牌「{row.Name}」。";
    }

    private async Task TestChannelAsync()
    {
        var account = SelectedAccount();
        if (snapshotAccount != account.Id || snapshot is null) throw new InvalidOperationException("请先刷新当前账号的网关数据。");
        if (channels.SelectedItem is not HubGatewayRow row) throw new InvalidOperationException("请先选择要测试的渠道。");
        var result = await session.Client.TestChannelAsync(account, row.Id, Token);
        status.Text = $"{row.Name} · {result}";
    }

    private async Task ToggleRemoteAsync(bool channel)
    {
        var account = SelectedAccount();
        if (snapshotAccount != account.Id || snapshot is null) throw new InvalidOperationException("请先刷新当前账号的网关数据。");
        if ((channel ? channels : tokens).SelectedItem is not HubGatewayRow row || row.Enabled is null) throw new InvalidOperationException("请选择可切换启用状态的条目。");
        if (MessageBox.Show(this, $"确认{(row.Enabled.Value ? "禁用" : "启用")}「{row.Name}」？", "更新网关", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        ClearGateway();
        if (channel) await session.Client.SetChannelEnabledAsync(account, row.Id, !row.Enabled.Value, Token);
        else await session.Client.SetTokenEnabledAsync(account, row.Id, !row.Enabled.Value, Token);
        await RefreshGatewayAsync();
    }

    private void RequireStopped()
    {
        if (session.IsRunning) throw new InvalidOperationException("请先停止本机聚合，再修改端口、密钥或上游配置。");
    }

    private async Task StartGatewayAsync()
    {
        if (session.State.LocalGateway.EncryptedAccessKey.Length == 0) await SaveNewKeyAsync();
        await session.StartAsync(Token); Render(); status.Text = "本机聚合已启动。关闭此窗口后仍运行，退出启动器后停止。";
    }

    private async Task RotateKeyAsync()
    {
        RequireStopped();
        if (session.State.LocalGateway.EncryptedAccessKey.Length > 0 && MessageBox.Show(this, "重置后，使用旧访问密钥的客户端需要更新配置。继续？", "重置访问密钥", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SaveNewKeyAsync(); Render(); status.Text = "新的访问密钥已加密保存。点击「复制访问密钥」供客户端使用。";
    }

    private Task SaveNewKeyAsync()
    {
        var encrypted = session.Store.Protect("agh-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        return session.SaveAsync(state => state.LocalGateway.EncryptedAccessKey = encrypted);
    }

    private static void SetClipboardSafe(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException)
        {
            Thread.Sleep(50);
            Clipboard.SetText(text);
        }
    }

    private Task CopyBashEnvAsync()
    {
        if (session.State.LocalGateway.EncryptedAccessKey.Length == 0)
            throw new InvalidOperationException("请先生成访问密钥或启动本机聚合。");
        var port = session.State.LocalGateway.Port;
        var key = session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey);
        var snippet = $"export OPENAI_BASE_URL=\"http://127.0.0.1:{port}/v1\"\nexport OPENAI_API_KEY=\"{key}\"\nexport ANTHROPIC_BASE_URL=\"http://127.0.0.1:{port}\"\nexport ANTHROPIC_AUTH_TOKEN=\"{key}\"";
        SetClipboardSafe(snippet);
        status.Text = "已复制 Bash 环境变量配置（OpenAI + Anthropic）到剪贴板。";
        return Task.CompletedTask;
    }

    private Task CopyPowerShellEnvAsync()
    {
        if (session.State.LocalGateway.EncryptedAccessKey.Length == 0)
            throw new InvalidOperationException("请先生成访问密钥或启动本机聚合。");
        var port = session.State.LocalGateway.Port;
        var key = session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey);
        var snippet = $"$env:OPENAI_BASE_URL=\"http://127.0.0.1:{port}/v1\"\n$env:OPENAI_API_KEY=\"{key}\"\n$env:ANTHROPIC_BASE_URL=\"http://127.0.0.1:{port}\"\n$env:ANTHROPIC_AUTH_TOKEN=\"{key}\"";
        SetClipboardSafe(snippet);
        status.Text = "已复制 PowerShell 环境变量配置（OpenAI + Anthropic）到剪贴板。";
        return Task.CompletedTask;
    }

    private Task CopyCurlTestAsync()
    {
        if (session.State.LocalGateway.EncryptedAccessKey.Length == 0)
            throw new InvalidOperationException("请先生成访问密钥或启动本机聚合。");
        var port = session.State.LocalGateway.Port;
        var key = session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey);
        var model = session.State.LocalGateway.Upstreams.SelectMany(u => u.Models.Keys).FirstOrDefault() ?? "gpt-4o-mini";
        var curl = $"curl http://127.0.0.1:{port}/v1/chat/completions -H \"Content-Type: application/json\" -H \"Authorization: Bearer {key}\" -d '{{\"model\":\"{model}\",\"messages\":[{{\"role\":\"user\",\"content\":\"ping\"}}]}}'";
        SetClipboardSafe(curl);
        status.Text = $"已复制 cURL 测试命令（模型：{model}）到剪贴板。";
        return Task.CompletedTask;
    }

    private async Task TestLocalGatewayAsync()
    {
        if (!session.IsRunning)
            throw new InvalidOperationException("请先启动本机聚合网关，再执行在线测试对话。");
        if (session.State.LocalGateway.EncryptedAccessKey.Length == 0)
            throw new InvalidOperationException("请先生成访问密钥。");

        var model = session.State.LocalGateway.Upstreams.Where(u => u.Enabled).SelectMany(u => u.Models.Keys).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("当前已启用上游尚未配置模型映射，请先在「上游列表」中配置别名。");

        var port = session.State.LocalGateway.Port;
        var key = session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey);
        status.Text = $"正在向本机聚合发送测试请求（模型：{model}）...";

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            model,
            max_tokens = 24,
            messages = new[] { new { role = "user", content = "Reply with OK only." } }
        });
        req.Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var resp = await http.SendAsync(req, Token);
        sw.Stop();
        var body = await resp.Content.ReadAsStringAsync(Token);
        RefreshLocalDiagnostics();
        var preview = body.Length > 260 ? body[..260] + "..." : body;
        status.Text = resp.IsSuccessStatusCode
            ? $"本机网关测试成功：HTTP {(int)resp.StatusCode}，耗时 {sw.ElapsedMilliseconds} ms（模型：{model}）。"
            : $"本机网关测试返回 HTTP {(int)resp.StatusCode}（{sw.ElapsedMilliseconds} ms）：{preview}";
    }

    private Task ExportUsageLogsCsvAsync()
    {
        var logs = session.Gateway?.GetUsageLogs() ?? [];
        if (!logs.Any())
        {
            status.Text = "当前暂无用量日志可导出。";
            return Task.CompletedTask;
        }
        var save = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"gateway-usage-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV 文件|*.csv|所有文件|*.*"
        };
        if (save.ShowDialog(this) != true) return Task.CompletedTask;
        var lines = new List<string> { "Timestamp,Protocol,ModelAlias,UpstreamName,StatusCode,LatencyMs,InputTokens,OutputTokens,ErrorCode" };
        foreach (var entry in logs)
            lines.Add($"\"{entry.Timestamp:O}\",\"{entry.Protocol}\",\"{entry.ModelAlias}\",\"{entry.UpstreamName}\",{entry.StatusCode},{entry.LatencyMs},{entry.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? ""},{entry.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? ""},\"{entry.ErrorCode}\"");
        File.WriteAllLines(save.FileName, lines, System.Text.Encoding.UTF8);
        status.Text = $"已导出 {logs.Count()} 条用量日志到：{save.FileName}";
        return Task.CompletedTask;
    }

    private Task EditPortAsync()
    {
        RequireStopped();
        var form = new FormWindow(this, "本机端口", [("port", "监听端口", session.State.LocalGateway.Port.ToString(), false)], "仅监听 127.0.0.1；端口范围 1024–65535。");
        form.ApplyAsync = async draft =>
        {
            if (!int.TryParse(draft.ReadValue("port"), out var port)) throw new InvalidDataException("请输入有效端口数字。");
            await session.SaveAsync(state => state.LocalGateway.Port = port); Render(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private Task EditRoutingAndBudgetAsync()
    {
        RequireStopped();
        var gw = session.State.LocalGateway;
        var form = new FormWindow(this, "路由与每日预算策略",
            [("strategy", "路由策略 (Sequential / LeastLatency / Weighted)", gw.RoutingStrategy.ToString(), false),
             ("tokenLimit", "每日 Token 上限（留空不限）", gw.BudgetPolicy?.DailyTokenLimit?.ToString(CultureInfo.InvariantCulture) ?? "", false),
             ("usdLimit", "每日费用上限 USD（留空不限）", gw.BudgetPolicy?.DailyUsdLimit?.ToString(CultureInfo.InvariantCulture) ?? "", false),
             ("pricing", "模型单价：别名=输入,输出[,每图]（Token 为 USD / 百万；图片为 USD / 张）", string.Join("\n", (gw.BudgetPolicy?.Pricing ?? []).Select(price => $"{price.ModelPattern}={price.InputPerMillionUsd.ToString(CultureInfo.InvariantCulture)},{price.OutputPerMillionUsd.ToString(CultureInfo.InvariantCulture)}" + (price.PerImageUsd is { } imagePrice ? "," + imagePrice.ToString(CultureInfo.InvariantCulture) : ""))), true)],
            "单价由你按上游账单填写，支持精确别名或末尾 *。每日累计跨重启保留；费用预算下，未知单价或未知用量会阻止继续推理。预算在请求开始前检查，单次请求可能超出剩余额度。",
            choices: new()
            {
                ["strategy"] = [("Sequential", "Sequential（按列表顺序）"), ("LeastLatency", "LeastLatency（最低延迟优先）"), ("Weighted", "Weighted（健康与延迟综合）")]
            });
        form.ApplyAsync = async draft =>
        {
            if (!Enum.TryParse<HubRoutingStrategy>(draft.ReadValue("strategy").Trim(), ignoreCase: true, out var strategy))
                throw new InvalidDataException("无效的路由策略。");
            var tokenText = draft.ReadValue("tokenLimit").Trim();
            var usdText = draft.ReadValue("usdLimit").Trim();
            long? tokenLimit = null;
            decimal? usdLimit = null;
            if (tokenText.Length > 0)
            {
                if (!long.TryParse(tokenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tl) || tl <= 0)
                    throw new InvalidDataException("每日 Token 上限必须是正整数。");
                tokenLimit = tl;
            }
            if (usdText.Length > 0)
            {
                if (!decimal.TryParse(usdText, NumberStyles.Number, CultureInfo.InvariantCulture, out var ul) || ul <= 0m)
                    throw new InvalidDataException("每日费用上限必须是正数。");
                usdLimit = ul;
            }
            var pricing = ParseBudgetPricing(draft.ReadValue("pricing"));
            var nextBudget = tokenLimit is null && usdLimit is null && pricing.Count == 0
                ? null
                : new GatewayBudgetPolicy { DailyTokenLimit = tokenLimit, DailyUsdLimit = usdLimit, Pricing = pricing };
            await session.SaveAsync(state =>
            {
                state.LocalGateway.RoutingStrategy = strategy;
                state.LocalGateway.BudgetPolicy = nextBudget;
            });
            Render();
            status.Text = $"已保存网关策略：{strategy}" + (nextBudget is null ? "（无每日预算限制）" : $"，Token 上限 {nextBudget.DailyTokenLimit?.ToString() ?? "不限"}，USD 上限 {nextBudget.DailyUsdLimit?.ToString() ?? "不限"}");
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private Task EditUpstreamAsync(HubUpstream? upstream)
    {
        RequireStopped(); CreateUpstreamForm(upstream).ShowDialog(); return Task.CompletedTask;
    }

    internal FormWindow CreateUpstreamForm(HubUpstream? upstream)
    {
        var form = new FormWindow(this, upstream is null ? "添加上游" : "编辑上游", [("name", "上游名称", upstream?.Name ?? "", false),
            ("protocol", "上游协议", upstream?.Protocol ?? "openai", false), ("auth", "上游认证方式", upstream?.AuthMode ?? "bearer", false),
            ("url", "API 地址（支持带 /v1 或 /v1beta）", upstream?.BaseUrl ?? "https://", false), ("key", upstream is null ? "API 密钥" : "API 密钥（留空保留现有密钥）", "", false),
            ("models", "模型映射：每行 客户端别名=上游模型", upstream is null ? "" : string.Join("\n", upstream.Models.Select(pair => pair.Key + "=" + pair.Value)), true),
            ("insecure", "允许此上游使用 HTTP（密钥未经传输加密）", (upstream?.AllowInsecureHttp ?? false).ToString().ToLowerInvariant(), false),
            ("enabled", "启用此上游", (upstream?.Enabled ?? true).ToString().ToLowerInvariant(), false)],
            "从上游站点获取 API 密钥。OpenAI 使用 Bearer；Anthropic 可选 Bearer 或 x-api-key；Gemini 可选 Bearer 或 x-goog-api-key（api-key）。相同协议和别名按列表顺序选择。", choices: new()
            {
                ["protocol"] = [("openai", "OpenAI（Responses / Chat）"), ("anthropic", "Anthropic（Messages）"), ("gemini", "Gemini（v1beta）")],
                ["auth"] = [("bearer", "Bearer Token"), ("api-key", "API Key（x-api-key / x-goog-api-key）")]
            }, bools: ["enabled", "insecure"], secrets: ["key"]);
        form.ApplyAsync = async draft =>
        {
            RequireStopped(); var updated = upstream?.Copy() ?? new HubUpstream();
            updated.AllowInsecureHttp = draft.ReadValue("insecure") == "true";
            updated.Name = draft.ReadValue("name").Trim(); updated.BaseUrl = HubUrls.NormalizeUpstream(draft.ReadValue("url"), updated.AllowInsecureHttp); updated.Enabled = draft.ReadValue("enabled") == "true";
            updated.Protocol = draft.ReadValue("protocol"); updated.AuthMode = draft.ReadValue("auth");
            var key = draft.ReadValue("key").Trim(); if (key.Length != 0) updated.EncryptedApiKey = session.Store.Protect(key);
            updated.Models = ParseModelMappings(draft.ReadValue("models")); updated.Validate();
            await session.SaveAsync(state =>
            {
                var index = state.LocalGateway.Upstreams.FindIndex(item => item.Id == updated.Id);
                if (index < 0) state.LocalGateway.Upstreams.Add(updated); else state.LocalGateway.Upstreams[index] = updated;
            }); Render(upstreamId: updated.Id); return true;
        };
        return form;
    }

    internal static Dictionary<string, string> ParseModelMappings(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace) || !result.TryAdd(pair[0], pair[1])) throw new InvalidDataException("模型映射需每行填写 别名=上游模型，别名不能重复。");
        }
        return result;
    }

    private async Task MoveUpstreamAsync(int offset)
    {
        RequireStopped(); var selected = SelectedUpstream();
        await session.SaveAsync(state =>
        {
            var list = state.LocalGateway.Upstreams; var from = list.FindIndex(item => item.Id == selected.Id); var to = from + offset;
            if (to >= 0 && to < list.Count) (list[from], list[to]) = (list[to], list[from]);
        }); Render(upstreamId: selected.Id);
    }

    private async Task RemoveUpstreamAsync()
    {
        RequireStopped(); var selected = SelectedUpstream();
        if (MessageBox.Show(this, $"移除上游「{selected.Name}」及其模型映射？", "移除上游", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.LocalGateway.Upstreams.RemoveAll(item => item.Id == selected.Id)); Render();
    }

    private Task CopyAsync(string text)
    {
        SetClipboardSafe(text); status.Text = "已复制到剪贴板。"; return Task.CompletedTask;
    }

    private void RefreshLocalDiagnostics()
    {
        var health = session.Gateway?.GetUpstreamHealth() ?? [];
        upstreamHealth.ItemsSource = health.Select(item => new HealthRow(
            item.UpstreamId,
            item.Name,
            item.State == "Healthy" ? "健康" : "冷却中",
            item.ConsecutiveFailures,
            item.LastLatencyMs,
            item.CooldownUntil?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—",
            string.IsNullOrEmpty(item.LastErrorCode) ? "—" : item.LastErrorCode)).ToArray();

        var logs = session.Gateway?.GetUsageLogs() ?? [];
        usageLogs.ItemsSource = logs.Reverse().Select(entry => new UsageLogRow(
            entry.Timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            entry.Protocol,
            entry.ModelAlias,
            entry.UpstreamName,
            entry.StatusCode,
            entry.LatencyMs,
            entry.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? "—",
            entry.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "—",
            string.IsNullOrEmpty(entry.ErrorCode) ? "—" : entry.ErrorCode)).ToArray();

        var totalUpstreams = session.State.LocalGateway.Upstreams.Count;
        var enabledUpstreams = session.State.LocalGateway.Upstreams.Count(u => u.Enabled);
        var healthyCount = session.IsRunning ? health.Count(h => h.State == "Healthy") : 0;
        var reqCount = logs.Count();
        var port = session.State.LocalGateway.Port;

        localStateValue.Text = session.IsRunning ? "运行中" : "已停止";
        localStateValue.SetResourceReference(TextBlock.ForegroundProperty, session.IsRunning ? "StatusOkInk" : "Muted");
        localStateSub.Text = $"127.0.0.1:{port}";
        localUpstreamValue.Text = $"{enabledUpstreams} / {totalUpstreams}";
        localUpstreamSub.Text = $"策略：{session.State.LocalGateway.RoutingStrategy}";
        localHealthValue.Text = session.IsRunning ? $"{healthyCount}" : "—";
        localHealthSub.Text = session.IsRunning ? "当前健康可用上游" : "启动网关后实时统计";
        localReqValue.Text = $"{reqCount}";
        localReqSub.Text = reqCount > 0 ? $"最近延迟 {logs.Last().LatencyMs} ms" : "支持跨协议转译";

        localKpiSummary.Text = $"已启用上游：{enabledUpstreams} / {totalUpstreams} · 健康上游：{healthyCount} · 已记录请求：{reqCount} · Anthropic (/v1/messages) 支持自动跨协议转译到同别名 OpenAI 上游";
    }

    private void ApplyAccountFilter(Guid? selectId = null)
    {
        var query = accountSearchBox.Text.Trim();
        var mode = (accountFilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var summary = ApiHubAccountAggregator.Summarize(session.State.Accounts);
        var siteLookup = summary.Sites.ToDictionary(s => s.AccountId);

        IEnumerable<HubAccount> filtered = session.State.Accounts;
        if (mode == "enabled")
            filtered = filtered.Where(a => a.Enabled);
        else if (mode == "pending")
            filtered = filtered.Where(a => siteLookup.TryGetValue(a.Id, out var s) && (s.Failed || (s.Enabled && !s.SucceededToday)));
        else if (mode == "ok")
            filtered = filtered.Where(a => siteLookup.TryGetValue(a.Id, out var s) && s.SucceededToday);

        if (query.Length > 0)
            filtered = filtered.Where(a =>
                a.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.BaseUrl.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.UserName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.LastStatus.Contains(query, StringComparison.OrdinalIgnoreCase));

        var list = filtered.ToList();
        var targetId = selectId ?? (accounts.SelectedItem as HubAccount)?.Id;
        accounts.ItemsSource = list;
        accounts.SelectedItem = list.FirstOrDefault(item => item.Id == targetId) ?? list.FirstOrDefault();
    }

    private void ApplyUpstreamFilter(Guid? selectId = null)
    {
        var query = upstreamSearchBox.Text.Trim();
        var proto = (upstreamProtocolFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var allRows = session.State.LocalGateway.Upstreams.Select((item, index) => (
            Item: item,
            Row: new UpstreamRow(
                item.Id,
                $"{index + 1}. {item.Name}" + (item.AllowInsecureHttp && item.BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? " · HTTP" : ""),
                item.Protocol switch { "anthropic" => "Anthropic", "gemini" => "Gemini", _ => "OpenAI" },
                item.BaseUrl,
                item.AuthMode,
                item.Enabled,
                item.Models.Count)));

        if (proto != "all")
            allRows = allRows.Where(x => string.Equals(x.Item.Protocol, proto, StringComparison.OrdinalIgnoreCase));

        if (query.Length > 0)
            allRows = allRows.Where(x =>
                x.Item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Item.BaseUrl.Contains(query, StringComparison.OrdinalIgnoreCase));

        var rows = allRows.Select(x => x.Row).ToArray();
        var targetId = selectId ?? (upstreams.SelectedItem as UpstreamRow)?.Id;
        upstreams.ItemsSource = rows;
        upstreams.SelectedItem = rows.FirstOrDefault(item => item.Id == targetId) ?? rows.FirstOrDefault();
    }

    private void Render(Guid? accountId = null, Guid? upstreamId = null)
    {
        accountId ??= (accounts.SelectedItem as HubAccount)?.Id;
        upstreamId ??= (upstreams.SelectedItem as UpstreamRow)?.Id;
        ApplyAccountFilter(accountId);

        var summary = ApiHubAccountAggregator.Summarize(session.State.Accounts);
        kpiTotalValue.Text = $"{summary.TotalAccounts}";
        kpiTotalSub.Text = $"已启用 {summary.EnabledAccounts} 个";
        kpiSucceededValue.Text = $"{summary.SucceededToday}";
        kpiSucceededSub.Text = $"今日已完成签到";
        kpiPendingValue.Text = $"{summary.FailedCount}";
        kpiPendingSub.Text = summary.FailedCount > 0 ? "建议点击「打开待补登站点」" : "所有站点状态正常";
        kpiAutoValue.Text = session.AutoCheckInStateText;
        kpiAutoSub.Text = session.State.AutoCheckIn.CheckInOnStartup ? "打开时自动检查" : "仅按间隔检查";

        ApplyUpstreamFilter(upstreamId);

        var port = session.State.LocalGateway.Port;
        localSummary.Text = $"{(session.IsRunning ? "运行中" : "已停止")} · OpenAI：http://127.0.0.1:{port}/v1 · Anthropic：http://127.0.0.1:{port} · Gemini：http://127.0.0.1:{port}/v1beta\n{(session.State.LocalGateway.EncryptedAccessKey.Length > 0 ? "访问密钥已配置" : "首次启动时生成访问密钥")}。关闭管理窗口不会停止服务；退出启动器会停止。修改配置前请先停止。";

        headerGatewayPill.Style = (Style)Application.Current.FindResource(session.IsRunning ? "StatusPillOk" : "StatusPillOff");
        headerGatewayPillText.SetResourceReference(TextBlock.ForegroundProperty, session.IsRunning ? "StatusOkInk" : "Muted");
        headerGatewayPillText.Text = session.IsRunning ? $"网关运行中 · :{port}" : $"网关已停止 · :{port}";
        headerGatewayToggle.Content = session.IsRunning ? "停止网关" : "启动网关";

        RefreshLocalDiagnostics();
        RenderClientProfiles();
    }

    private sealed record UpstreamRow(Guid Id, string Name, string Protocol, string BaseUrl, string AuthMode, bool Enabled, int ModelCount);
    private sealed record HealthRow(Guid UpstreamId, string Name, string State, int ConsecutiveFailures, long LastLatencyMs, string CooldownText, string LastErrorCode);
    private sealed record UsageLogRow(string TimeText, string Protocol, string ModelAlias, string UpstreamName, int StatusCode, long LatencyMs, string InputText, string OutputText, string ErrorText);

    private async Task QuickAddAccountFromBarAsync()
    {
        var raw = accountQuickUrlBox.Text.Trim();
        if (raw.Length == 0)
        {
            status.Text = "请输入站点域名或 URL（例如 sub.example.com），或点击「高级添加…」。";
            accountQuickUrlBox.Focus();
            return;
        }
        if (!raw.Contains("://", StringComparison.Ordinal))
            raw = (raw.StartsWith("127.0.0.1", StringComparison.Ordinal) || raw.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ? "http://" : "https://") + raw;
        var normalized = HubUrls.Normalize(raw);
        var host = Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host) ? uri.Host : normalized;
        var account = new HubAccount
        {
            Name = host,
            BaseUrl = normalized,
            Family = host.Contains("sub.", StringComparison.OrdinalIgnoreCase) ? "sub2api" : "auto",
            EarliestCheckInHour = host.Contains("anyrouter", StringComparison.OrdinalIgnoreCase) ? 8 : null,
            RequireReloginBeforeCheckIn = host.Contains("agentrouter", StringComparison.OrdinalIgnoreCase),
            Enabled = true
        };
        account.Validate();
        var probe = await ApiHubSiteDiscovery.ProbeSiteAsync(account, Token);
        if (account.Family == "auto" && probe.DetectedFamily != "auto")
            account.Family = probe.DetectedFamily;
        account.LastStatus = probe.Summary;
        await session.SaveAsync(state => state.Accounts.Add(account));
        accountQuickUrlBox.Text = "";
        Render(account.Id);
        await session.Browser.OpenLoginAsync(account, Token);
        status.Text = $"已极速添加「{account.Name}」（{probe.Summary}）并打开 Chrome 登录页，请完成后点击「确认登录身份」。";
    }

    internal FormWindow CreateBatchImportForm()
    {
        var form = new FormWindow(this, "批量导入公益站账号",
            [("urls", "每行一个站点地址或「备注|地址」（支持纯域名自动补全）", "https://sub.omniai.cc\nanyrouter.top\nagentrouter.org", true),
             ("family", "默认站点类型", "auto", false),
             ("enabled", "全部默认参与批量签到", "true", false)],
            "适合一次性导入多个公益站账号。支持纯域名（自动补全 https://），或使用「备注|地址」格式指定名称；已存在的同地址同名账号会自动跳过。",
            choices: new()
            {
                ["family"] = [("auto", "自动识别"), ("new-api", "New API"), ("veloera", "Veloera"), ("sub2api", "Sub2API"), ("xiaobai", "小白签到侧车")]
            },
            bools: ["enabled"],
            applyLabel: "批量导入");
        form.ApplyAsync = async draft =>
        {
            var rawLines = draft.ReadValue("urls").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (rawLines.Length == 0) throw new InvalidDataException("请至少输入一行站点地址。");
            var family = draft.ReadValue("family");
            var enabled = draft.ReadValue("enabled") == "true";
            var added = 0;
            Guid? lastId = null;
            await session.SaveAsync(state =>
            {
                foreach (var line in rawLines)
                {
                    var parts = line.Split('|', 2, StringSplitOptions.TrimEntries);
                    var customName = parts.Length == 2 ? parts[0] : "";
                    var urlInput = parts.Length == 2 ? parts[1] : parts[0];
                    if (string.IsNullOrWhiteSpace(urlInput)) continue;
                    if (!urlInput.Contains("://", StringComparison.Ordinal))
                        urlInput = (urlInput.StartsWith("127.0.0.1", StringComparison.Ordinal) || urlInput.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ? "http://" : "https://") + urlInput;
                    var normalized = HubUrls.Normalize(urlInput);
                    var host = Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host) ? uri.Host : normalized;
                    var name = string.IsNullOrWhiteSpace(customName) ? host : customName;
                    if (state.Accounts.Any(a => string.Equals(a.BaseUrl, normalized, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var account = new HubAccount
                    {
                        Name = name,
                        BaseUrl = normalized,
                        Family = family == "auto" && host.Contains("sub.", StringComparison.OrdinalIgnoreCase) ? "sub2api" : family,
                        EarliestCheckInHour = host.Contains("anyrouter", StringComparison.OrdinalIgnoreCase) ? 8 : null,
                        RequireReloginBeforeCheckIn = host.Contains("agentrouter", StringComparison.OrdinalIgnoreCase),
                        Enabled = enabled
                    };
                    account.Validate();
                    state.Accounts.Add(account);
                    lastId = account.Id;
                    added++;
                }
            });
            Render(lastId);
            status.Text = added == 0 ? "所有输入站点已存在，未新增重复账号。" : $"已批量导入 {added} 个公益站账号。";
            return true;
        };
        return form;
    }

    private void AttachAccountContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Func<Task> run)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += async (_, _) => await RunAsync(run);
            return mi;
        }
        menu.Items.Add(Item("浏览器登录", async () => { await session.Browser.OpenLoginAsync(SelectedAccount(), Token); status.Text = "请在浏览器中完成登录，然后点击「确认登录身份」。"; }));
        menu.Items.Add(Item("确认登录身份", BindIdentityAsync));
        menu.Items.Add(Item("立即签到", () => CheckInAsync(false)));
        menu.Items.Add(Item("登出重登", async () => { await session.Browser.ClearSessionAndOpenLoginAsync(SelectedAccount(), Token); status.Text = "已清除原会话并打开登录页，请重新登录后点击「确认登录身份」。"; }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("编辑账号…", () => { CreateAccountForm(SelectedAccount()).ShowDialog(); return Task.CompletedTask; }));
        menu.Items.Add(Item("复制站点地址", () => CopyAsync(SelectedAccount().BaseUrl)));
        menu.Items.Add(Item("启用 / 暂停参与签到", ToggleAccountAsync));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("移除账号", RemoveAccountAsync));
        accounts.ContextMenu = menu;
    }

    private void AttachUpstreamContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Func<Task> run)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += async (_, _) => await RunAsync(run);
            return mi;
        }
        menu.Items.Add(Item("探测此上游", ProbeSelectedUpstreamAsync));
        menu.Items.Add(Item("编辑上游…", () => EditUpstreamAsync(SelectedUpstream())));
        menu.Items.Add(Item("启用 / 停用此上游", ToggleUpstreamEnabledAsync));
        menu.Items.Add(Item("复制上游地址", () => CopyAsync(SelectedUpstream().BaseUrl)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("上移优先级", () => MoveUpstreamAsync(-1)));
        menu.Items.Add(Item("下移优先级", () => MoveUpstreamAsync(1)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("移除上游", RemoveUpstreamAsync));
        upstreams.ContextMenu = menu;
    }

    private async Task ProbeSelectedUpstreamAsync()
    {
        var upstream = SelectedUpstream();
        var apiKey = session.Store.Unprotect(upstream.EncryptedApiKey);
        status.Text = $"正在探测上游「{upstream.Name}」...";
        var result = await ApiHubAnalyticsService.ProbeUpstreamAsync(upstream, apiKey, Token);
        status.Text = result.Success
            ? $"上游「{result.Name}」探测成功：HTTP {result.StatusCode}，延迟 {result.LatencyMs} ms，发现 {result.DiscoveredModelCount} 个模型。"
            : $"上游「{result.Name}」探测失败：{result.ErrorMessage}";
    }

    private async Task ToggleUpstreamEnabledAsync()
    {
        RequireStopped();
        var selected = SelectedUpstream();
        await session.SaveAsync(state =>
        {
            var item = state.LocalGateway.Upstreams.Single(u => u.Id == selected.Id);
            item.Enabled = !item.Enabled;
        });
        Render(upstreamId: selected.Id);
        status.Text = $"已{(selected.Enabled ? "停用" : "启用")}上游「{selected.Name}」。";
    }

    private async Task ProbeAllUpstreamsAsync()
    {
        var enabled = session.State.LocalGateway.Upstreams.Where(u => u.Enabled).ToArray();
        if (enabled.Length == 0)
        {
            status.Text = "当前没有已启用的上游。";
            return;
        }
        var okCount = 0;
        var summaryLines = new List<string>();
        foreach (var upstream in enabled)
        {
            Token.ThrowIfCancellationRequested();
            status.Text = $"正在批量探测 ({summaryLines.Count + 1}/{enabled.Length})：{upstream.Name}";
            var apiKey = session.Store.Unprotect(upstream.EncryptedApiKey);
            var result = await ApiHubAnalyticsService.ProbeUpstreamAsync(upstream, apiKey, Token);
            if (result.Success) okCount++;
            summaryLines.Add(result.Success
                ? $"[OK] {result.Name} · HTTP {result.StatusCode} · {result.LatencyMs}ms · {result.DiscoveredModelCount} 模型"
                : $"[FAIL] {result.Name} · {result.ErrorMessage}");
        }
        status.Text = $"批量探测完成：{okCount}/{enabled.Length} 个上游可用。";
        ShowReportDialog($"上游探测结果（{okCount}/{enabled.Length}）", string.Join(Environment.NewLine, summaryLines));
    }

    private Task ShowUsageSummaryAsync()
    {
        var logs = session.Gateway?.GetUsageLogs() ?? [];
        var summaries = ApiHubAnalyticsService.SummarizeUsage(logs);
        if (summaries.Length == 0)
        {
            status.Text = "当前暂无本机网关用量记录。";
            return Task.CompletedTask;
        }
        var lines = summaries.Take(20).Select(s =>
            $"{s.ModelAlias}: 请求 {s.RequestCount} (成功 {s.SuccessCount}/失败 {s.ErrorCount}), Tokens {s.TotalInputTokens}/{s.TotalOutputTokens}, 均延迟 {s.AverageLatencyMs:F0}ms");
        ShowReportDialog("模型用量汇总", string.Join(Environment.NewLine, lines));
        return Task.CompletedTask;
    }

    private void ShowReportDialog(string title, string content)
    {
        var dlg = new Window
        {
            Owner = this,
            Title = title,
            Width = 640,
            Height = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.Resources[typeof(Window)]
        };
        var root = new DockPanel { Margin = new(18) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var copyBtn = new Button { Content = "复制全部", Style = (Style)Application.Current.FindResource("ChipButton"), Margin = new(0, 0, 8, 0), MinWidth = 90 };
        copyBtn.Click += (_, _) => SetClipboardSafe(content);
        var closeBtn = new Button { Content = "关闭", Style = (Style)Application.Current.FindResource("PrimaryButton"), IsDefault = true, IsCancel = true, MinWidth = 88, MinHeight = 34 };
        closeBtn.Click += (_, _) => dlg.Close();
        footer.Children.Add(copyBtn);
        footer.Children.Add(closeBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var box = new TextBox
        {
            Text = content,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 12.5,
            Padding = new(12, 10, 12, 10)
        };
        root.Children.Add(box);
        dlg.Content = root;
        UiScale.Apply(dlg);
        dlg.ShowDialog();
    }

    private Task CheckDailyBudgetAsync()
    {
        var result = session.Gateway?.GetBudgetStatus() ?? session.UsageLedger.GetStatus(session.State.LocalGateway.BudgetPolicy);
        status.Text = $"今日预算：{result.Reason}；Token {(result.IsUsageKnown ? result.UsedTokensToday.ToString(CultureInfo.InvariantCulture) : $"未知（已知至少 {result.UsedTokensToday}）")}；费用 {(result.IsCostKnown ? $"${result.EstimatedUsdToday:F4}" : $"未知（已知至少 ${result.EstimatedUsdToday:F4}）")}；待核对 {result.PendingRequests} 个请求。";
        return Task.CompletedTask;
    }

    private static List<HubModelPricing> ParseBudgetPricing(string text)
    {
        var prices = new List<HubModelPricing>();
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            var values = parts.Length == 2 ? parts[1].Split(',', StringSplitOptions.TrimEntries) : [];
            if (values.Length is not (2 or 3) || !decimal.TryParse(values[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var input)
                || !decimal.TryParse(values[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var output))
                throw new InvalidDataException("单价格式为 model=输入单价,输出单价；图片再加每张价格，例如 image=0,0,0.04。");
            decimal? perImage = null;
            if (values.Length == 3)
            {
                if (!decimal.TryParse(values[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var imagePrice))
                    throw new InvalidDataException("每张图片价格必须是有效非负数。");
                perImage = imagePrice;
            }
            prices.Add(new(parts[0], input, output, perImage));
        }
        new GatewayBudgetPolicy { Pricing = prices }.Validate();
        return prices;
    }

    private Task ReconcileBudgetAsync()
    {
        RequireStopped();
        var form = new FormWindow(this, "核对今日累计用量",
            [("input", "今日累计输入 Token", "", false), ("output", "今日累计输出 Token", "", false), ("usd", "今日累计费用 USD", "", false)],
            "先到上游账单核对今日全部请求，再填写累计总量（不是差额）。仅用于处理断流、崩溃或上游未返回用量；不能低于已知累计，核对后才恢复预算判断。", applyLabel: "保存核对结果");
        form.ApplyAsync = async draft =>
        {
            if (!long.TryParse(draft.ReadValue("input"), out var input) || input < 0 || !long.TryParse(draft.ReadValue("output"), out var output) || output < 0
                || !decimal.TryParse(draft.ReadValue("usd"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd) || usd < 0)
                throw new InvalidDataException("请填写非负 Token 整数和有效费用。");
            await session.ReconcileGatewayUsageAsync(input, output, usd);
            await CheckDailyBudgetAsync(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private WrapPanel Actions(params (string Label, Func<Task> Run)[] actions)
    {
        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        foreach (var action in actions)
        {
            var button = new Button { Content = action.Label, Margin = new(0, 0, 8, 6), Padding = new(12, 6, 12, 6) };
            if (action.Label is "一键签到全部" or "启动" or "添加账号" or "添加上游" or "创建令牌")
            {
                button.Style = (Style)Application.Current.FindResource("PrimaryButton");
                button.MinHeight = 32;
                button.Padding = new(14, 5, 14, 5);
            }
            else if (action.Label is "移除" or "移除上游" or "删除令牌")
            {
                button.Style = (Style)Application.Current.FindResource("DangerButton");
                button.MinHeight = 32;
                button.Padding = new(12, 5, 12, 5);
            }
            AutomationProperties.SetName(button, action.Label); button.Click += async (_, _) => await RunAsync(action.Run); row.Children.Add(button);
        }
        return row;
    }

    private static Border Card(UIElement child, bool section, Thickness margin)
    {
        var border = new Border
        {
            Style = (Style)Application.Current.FindResource(section ? "ApiHubSectionCard" : "ApiHubCard"),
            Margin = margin,
            Child = child
        };
        return border;
    }

    private static DockPanel Page() => new() { Margin = new(0) };
    private static TextBlock NoteText(string note) => new() { Text = note, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 8, 10) };
    private static void DockTop(DockPanel panel, UIElement child) { DockPanel.SetDock(child, Dock.Top); panel.Children.Add(child); }
    private static TextBlock Text(string value, double size) => new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 8, 12) };
    private static ListView GatewayTable(string name) => Table(name, ("名称", "Name", 210), ("标识", "Id", 100), ("摘要", "Detail", 490), ("启用", "Enabled", 65));
    private static ListView Table(string name, params (string Label, string Property, double Width)[] columns)
    {
        var view = new GridView { ColumnHeaderContainerStyle = (Style)Application.Current.FindResource("ApiHubColumnHeader") };
        foreach (var column in columns) view.Columns.Add(new() { Header = column.Label, DisplayMemberBinding = new Binding(column.Property) { Converter = column.Property is "Enabled" or "SyncClaude" or "SyncCodex" ? new HubEnabledTextConverter() : null }, Width = column.Width });
        var list = new ListView { View = view, SelectionMode = SelectionMode.Single, MinHeight = 100, BorderThickness = new(0), ItemContainerStyle = (Style)Application.Current.FindResource("ApiHubListItem") };
        list.SetResourceReference(BackgroundProperty, "Surface"); list.SetResourceReference(ForegroundProperty, "Ink"); list.SetResourceReference(BorderBrushProperty, "SubtleLine");
        AutomationProperties.SetName(list, name); return list;
    }
}

internal sealed class HubEnabledTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool enabled ? enabled ? "✓ 已启用" : "已暂停" : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
