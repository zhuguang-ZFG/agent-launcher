using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using AgentLauncher.Core;

namespace AgentLauncher.App;

internal sealed class ApiHubAdminWindow : Window
{
    private readonly ApiHubSession session;
    private readonly ListView users = Grid("本机用户", ("名称", "Name", 200), ("角色", "Role", 100), ("启用", "Enabled", 80), ("共享总限额 USD", "SharedLimits.TotalUsd", 140), ("本机累计 USD", "SharedLifetime.KnownUsd", 140), ("迁入余额上界 USD", "MigrationMaximumUsd", 160));
    private readonly ListView tokens = Grid("下游令牌", ("名称", "Name", 176), ("所属用户", "UserName", 158), ("状态", "State", 125), ("模型数", "ModelCount", 66));
    private readonly TextBlock tokenHint = new() { Text = "正在读取令牌…", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
    private readonly TextBlock ledgerSummary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 4) };
    private readonly TextBox tokenDetails = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 150 };
    private readonly List<(Button Control, Func<bool>? Available)> controls = [];
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(12) };
    private ApiHubAdminSnapshot? snapshot;
    private bool migrationPending;
    private bool busy;

    internal ApiHubAdminWindow(Window owner, ApiHubSession session)
    {
        this.session = session; Owner = owner; Title = "本机用户与下游令牌";
        Width = 1140; Height = 740; MinWidth = 700; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Surface"); SetResourceReference(ForegroundProperty, "Ink");
        var root = new DockPanel(); status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetName(status, "网关管理操作状态");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        var shell = new WorkspaceShell(); root.Children.Add(shell);
        shell.AddPage("用户与角色", "本机服务", "Windows 当前操作者管理本机服务。Admin 令牌可访问 /admin/v1；User 令牌只能访问获准模型。", UsersPage);
        shell.AddPage("下游令牌", "本机服务", "密钥只在创建时显示一次。撤销和用户停用立即阻止新请求，已经发出的上游请求不会重放。", TokensPage);
        shell.AddPage("管理审计", "本机服务", "最近 500 条管理操作，不记录密钥或提示词。此控制面采用自有 /admin/v1 协议。", AuditPage);
        Content = root;
        UiScale.Apply(this);
        users.SelectionChanged += (_, _) => UpdateControls();
        tokens.SelectionChanged += (_, _) => UpdateTokenDetails();
        Activated += (_, _) => UpdateTokenDetails();
        Loaded += async (_, _) => await GuardAsync(RefreshAsync);
    }

    private UIElement UsersPage()
    {
        var panel = new DockPanel();
        var actions = Actions();
        actions.Children.Add(ActionButton("新增用户", CreateUserAsync, () => snapshot is not null, primary: true));
        actions.Children.Add(ActionButton("编辑角色与状态", EditUserAsync, () => users.SelectedItem is ApiHubAdminUser));
        actions.Children.Add(ActionButton("验收迁移与共享预算", AcceptMigrationAsync, () => session.Gateway is null && users.SelectedItem is ApiHubAdminUser { MigrationMaximumUsd: not null }));
        actions.Children.Add(ActionButton("核对用户共享账本", ReconcileUserAsync, () => session.Gateway is null && users.SelectedItem is ApiHubAdminUser));
        actions.Children.Add(ActionButton("刷新", RefreshAsync));
        DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions); panel.Children.Add(users); return panel;
    }
    private UIElement TokensPage()
    {
        var panel = new DockPanel();
        var actions = Actions();
        actions.Children.Add(ActionButton("创建令牌", CreateTokenAsync, () => snapshot?.Users.Any(user => user.Enabled) == true, primary: true));
        actions.Children.Add(ActionButton("编辑授权与限额", EditTokenAsync, () => tokens.SelectedItem is TokenRow { Token.Revoked: false }));
        actions.Children.Add(ActionButton("撤销令牌", RevokeTokenAsync, () => tokens.SelectedItem is TokenRow { Token.Revoked: false }));
        actions.Children.Add(ActionButton("核对未知账本", ReconcileAsync, () => session.Gateway is null && tokens.SelectedItem is TokenRow row && NeedsReconciliation(row.Token)));
        actions.Children.Add(ActionButton("旧共享入口", LegacyAsync, () => snapshot is not null));
        actions.Children.Add(ActionButton("刷新", RefreshAsync));
        DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions);
        tokenHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetName(tokenHint, "令牌列表提示");
        DockPanel.SetDock(tokenHint, Dock.Top); panel.Children.Add(tokenHint);
        AutomationProperties.SetName(tokenDetails, "所选令牌详情");
        var details = new DockPanel { Margin = new(0, 8, 0, 0) };
        var title = new TextBlock { Text = "所选令牌 · 授权与账本", Style = (Style)FindResource("Heading"), Margin = new(0, 0, 0, 4) };
        DockPanel.SetDock(title, Dock.Top); details.Children.Add(title);
        AutomationProperties.SetName(ledgerSummary, "所选令牌账本状态");
        DockPanel.SetDock(ledgerSummary, Dock.Top); details.Children.Add(ledgerSummary);
        details.Children.Add(tokenDetails);
        DockPanel.SetDock(details, Dock.Bottom); panel.Children.Add(details);
        panel.Children.Add(tokens);
        UpdateTokenDetails();
        return panel;
    }
    private UIElement AuditPage()
    {
        var panel = new DockPanel(); var refresh = Actions(("刷新审计", RefreshAsync)); DockPanel.SetDock(refresh, Dock.Top); panel.Children.Add(refresh);
        var list = new ListBox { Name = "AdminAudit", Margin = new(0, 0, 12, 0) };
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Tag") { Source = this }); panel.Children.Add(list); return panel;
    }

    private async Task RefreshAsync()
    {
        var (loaded, pending, observed) = await Task.Run(() =>
        {
            session.AdminStore.Initialize();
            var now = DateTimeOffset.Now;
            return (session.AdminStore.Snapshot(now: now), session.AdminStore.IsMigrationPending, now);
        });
        var selectedUser = (users.SelectedItem as ApiHubAdminUser)?.Id;
        var selectedToken = (tokens.SelectedItem as TokenRow)?.Id;
        snapshot = loaded;
        migrationPending = pending;
        users.ItemsSource = loaded.Users;
        var owners = loaded.Users.ToDictionary(user => user.Id);
        var rows = loaded.Tokens.Select(token =>
        {
            var owner = owners[token.UserId];
            return new TokenRow(token, owner, DescribeState(token, owner, pending, observed));
        }).ToArray();
        tokens.ItemsSource = rows;
        users.SelectedItem = loaded.Users.FirstOrDefault(user => user.Id == selectedUser);
        tokens.SelectedItem = rows.FirstOrDefault(row => row.Id == selectedToken);
        UpdateTokenDetails();
        Tag = snapshot.Audit.Reverse().Select(item => $"{item.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {item.Action}  {item.SubjectId}  操作者：{item.ActorTokenId?.ToString() ?? "Windows 本机操作者"}").ToArray();
        status.Text = $"读取于 {observed:HH:mm:ss} · 用户 {loaded.Users.Length} · 令牌 {loaded.Tokens.Length} · 旧共享入口{(loaded.LegacyAccessKeyEnabled ? "已开启，不受独立令牌限额约束" : "已关闭")}。";
    }

    private static string DescribeState(ApiHubAdminTokenView token, ApiHubAdminUser owner, bool pending, DateTimeOffset now)
    {
        if (token.Revoked) return "已撤销";
        if (!owner.Enabled) return "用户已停用";
        if (token.ExpiresAt <= now) return "已过期";
        if (pending) return "网关迁移未完成";
        if (token.InferenceBlockedReason.Length > 0) return token.InferenceBlockedReason switch
        {
            "migration_billing_acceptance_required" => "待验收迁移预算",
            "migration_authorization_review_required" => "待核对迁移授权",
            _ => "推理受限"
        };
        if (token.Models.Length == 0) return "未授权模型";
        if (token.AllowedUpstreamIds is { Length: 0 }) return "未授权上游";
        if (NeedsReconciliation(token)) return "账本待核对";
        return "已配置授权";
    }

    private static bool NeedsReconciliation(ApiHubAdminTokenView token) => token.PendingRequests > 0
        || token.Today.UsageUnknown || token.Today.CostUnknown || token.Lifetime.UsageUnknown || token.Lifetime.CostUnknown;

    private void UpdateTokenDetails()
    {
        tokenHint.Text = snapshot is null ? "尚未读取令牌。" : snapshot.Tokens.Length == 0
            ? "尚无下游令牌。先创建令牌，再选择允许的模型。"
            : migrationPending ? "网关迁移尚未完成；网关暂不接受请求。"
            : "选择一条令牌查看内容；密钥不会重新显示。";
        if (tokens.SelectedItem is not TokenRow row)
        {
            ledgerSummary.Text = "";
            tokenDetails.Text = "未选择令牌。";
            UpdateControls();
            return;
        }

        var token = row.Token;
        var models = token.Models.Length == 0 ? "未授权任何模型" : string.Join("、", token.Models);
        var routes = token.AllowedUpstreamIds is null ? "未限制渠道，仍须匹配授权模型" : token.AllowedUpstreamIds.Length == 0
            ? "未授权任何渠道" : string.Join("、", token.AllowedUpstreamIds.Select(id => session.State.LocalGateway.Upstreams.FirstOrDefault(route => route.Id == id) is { } route
                ? (route.Enabled ? route.Name : route.Name + "（停用）") : $"已不存在 ({id})"));
        var expiry = token.ExpiresAt is { } expires ? expires.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) : "不过期";
        var needsReview = NeedsReconciliation(token);
        var ledgerHint = needsReview && session.Gateway is not null ? " · 停止网关后可核对" : "";
        ledgerSummary.Text = needsReview ? $"账本待核对 · 在途 {token.PendingRequests}{ledgerHint}" : "账本没有待核对项";
        ledgerSummary.SetResourceReference(TextBlock.ForegroundProperty, needsReview ? "StatusWaitInk" : "Muted");
        tokenDetails.Text = $"{row.Name} · {row.State}\n所属用户：{row.UserName}（{row.Owner.Role}） · {expiry}\n模型：{models}\n渠道：{routes}\n"
            + $"今日已入账：{UsageText(token.Today)}\n累计已入账：{UsageText(token.Lifetime)} · 在途 {token.PendingRequests}\n"
            + $"令牌上限：{LimitsText(token.Limits)}\n用户共享上限：{LimitsText(row.Owner.SharedLimits)}\n"
            + "金额为本机估算，不含未结算请求。实际请求还取决于渠道、当前网关与预算。";
        UpdateControls();
    }

    private static string LimitsText(ApiHubAdminLimits limits) => $"每日 {DisplayLimit(limits.DailyTokens)} Token / {DisplayLimit(limits.DailyUsd)} USD；累计 {DisplayLimit(limits.TotalTokens)} Token / {DisplayLimit(limits.TotalUsd)} USD";
    private static string DisplayLimit<T>(T? limit) where T : struct => limit.HasValue ? Number(limit) : "不限";

    private static string UsageText(ApiHubAdminUsage usage) => $"{usage.InputTokens + usage.OutputTokens} Token{(usage.UsageUnknown ? "（已知下限）" : "")} / {usage.KnownUsd:0.######} USD{(usage.CostUnknown ? "（费用待核对）" : "")}"
        + (usage.Images > 0 ? $" / {usage.Images} 张图片" : "");
    private ApiHubAdminUser SelectedUser() => users.SelectedItem as ApiHubAdminUser ?? throw new InvalidOperationException("请选择一个用户。");
    private ApiHubAdminTokenView SelectedToken() => (tokens.SelectedItem as TokenRow)?.Token ?? throw new InvalidOperationException("请选择一个令牌。");

    private Task CreateUserAsync() => UserForm(null);
    private Task EditUserAsync() => UserForm(SelectedUser());
    private Task AcceptMigrationAsync()
    {
        var user = SelectedUser();
        if (user.MigrationMaximumUsd is not { } ceiling) throw new InvalidOperationException("此用户不是迁入用户。");
        if (session.Gateway is not null) throw new InvalidOperationException("请先停止网关，再验收迁移。");
        var form = new FormWindow(this, "切换为本机共享预算",
            [("dailyUsd", "每日共享 USD 上限（必须填写）", Number(user.SharedLimits.DailyUsd), false),
             ("totalUsd", "本机累计共享 USD 上限（必须填写）", Number(user.SharedLimits.TotalUsd), false),
             ("accepted", "确认按本机价格表估算新消费，并保留原始账单归档", "false", false)],
            $"原服务余额换算上界为 ${ceiling:0.######}。上限不得超过此值，不会复制或增加真实上游余额；此用户全部令牌共享预算。原始历史费用独立保留，当前表格累计仅记录迁移后的本机消费。请在网关预算页核实模型价格；缺价格、未知消费或未处理的授权规则继续阻止推理。最后一条请求可能超过剩余额度。", bools: ["accepted"]);
        form.ApplyAsync = async draft =>
        {
            if (draft.ReadValue("accepted") != "true") throw new InvalidDataException("请明确确认切换后的计费依据。");
            var limits = new ApiHubAdminLimits { DailyUsd = ParseDecimal(draft.ReadValue("dailyUsd")) ?? throw new InvalidDataException("请填写每日上限。"),
                TotalUsd = ParseDecimal(draft.ReadValue("totalUsd")) ?? throw new InvalidDataException("请填写累计上限。") };
            await session.AcceptMigratedUserAsync(new(user.Id, limits)); await RefreshAsync(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }
    private Task ReconcileUserAsync()
    {
        var user = SelectedUser();
        if (session.Gateway is not null) throw new InvalidOperationException("请先停止网关，再核对共享消费。");
        var day = user.SharedDays.SingleOrDefault(item => item.Date == DateOnly.FromDateTime(DateTime.Now))?.Usage ?? ApiHubAdminUsage.Empty();
        var form = new FormWindow(this, "核对用户共享累计",
            [("totalInput", "总输入 Token", Number(user.SharedLifetime.InputTokens), false), ("totalOutput", "总输出 Token", Number(user.SharedLifetime.OutputTokens), false), ("totalCost", "总费用 USD", Number(user.SharedLifetime.KnownUsd), false),
             ("dayInput", "今日输入 Token", Number(day.InputTokens), false), ("dayOutput", "今日输出 Token", Number(day.OutputTokens), false), ("dayCost", "今日费用 USD", Number(day.KnownUsd), false)],
            "先核对此用户每个令牌的在途消费，再核对共享账本。数值仅覆盖本机启用后的消费，不得低于已记录累计。全局网关账本仍须另行核对。");
        form.ApplyAsync = async draft =>
        {
            ApiHubAdminUsage Read(string prefix) => new() { InputTokens = ParseLong(draft.ReadValue(prefix + "Input")) ?? throw new InvalidDataException("请输入完整累计。"),
                OutputTokens = ParseLong(draft.ReadValue(prefix + "Output")) ?? throw new InvalidDataException("请输入完整累计。"),
                KnownUsd = ParseDecimal(draft.ReadValue(prefix + "Cost")) ?? throw new InvalidDataException("请输入完整费用。"), UsageUnknown = false, CostUnknown = false };
            await session.ReconcileUserUsageAsync(user.Id, Read("total"), Read("day")); await RefreshAsync(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }
    private Task UserForm(ApiHubAdminUser? user)
    {
        var form = new FormWindow(this, user is null ? "新增本机用户" : "编辑本机用户",
            [("name", "用户名称", user?.Name ?? "", false), ("role", "角色", user?.Role.ToString() ?? "User", false), ("enabled", "允许此用户的令牌发出请求", (user?.Enabled ?? true).ToString(), false)],
            "用户是本机网关的权限主体，不是 Windows 登录账号；至少保留一个已启用管理员。",
            choices: new() { ["role"] = [("User", "User · 模型请求"), ("Admin", "Admin · 令牌与用户管理")] }, bools: ["enabled"]);
        form.ApplyAsync = async draft =>
        {
            var name = draft.ReadValue("name").Trim(); var role = Enum.Parse<ApiHubAdminRole>(draft.ReadValue("role")); var isEnabled = draft.ReadValue("enabled") == "true";
            await Task.Run(() =>
            {
                if (user is null) _ = session.AdminStore.CreateUser(new(name, role, isEnabled));
                else session.AdminStore.UpdateUser(new(user.Id, name, role, isEnabled));
            });
            await RefreshAsync(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private Task CreateTokenAsync() => TokenForm(null);
    private Task EditTokenAsync() => TokenForm(SelectedToken());
    private Task TokenForm(ApiHubAdminTokenView? token)
    {
        var owners = snapshot is { } loaded ? loaded.Users.Where(user => token is null ? user.Enabled : user.Id == token.UserId).ToArray() : [];
        if (owners.Length == 0) throw new InvalidOperationException("未找到可用的所属用户，请刷新列表。");
        var choices = new Dictionary<string, (string Value, string Label)[]> { ["user"] = owners.Select(user => (user.Id.ToString(), user.Name + " · " + user.Role)).ToArray() };
        var limits = token?.Limits ?? new();
        var form = new FormWindow(this, token is null ? "创建独立下游令牌" : "编辑令牌授权",
            [("name", "令牌名称", token?.Name ?? "", false), ("user", "所属用户（已有令牌归属不可更换）", owners[0].Id.ToString(), false),
             ("models", "精确模型别名，每行一个；留空不授予模型", string.Join("\n", token?.Models ?? []), true),
             ("dailyTokens", "每日 Token 上限（留空不限）", Number(limits.DailyTokens), false), ("totalTokens", "总 Token 上限（留空不限）", Number(limits.TotalTokens), false),
             ("dailyUsd", "每日 USD 上限（留空不限）", Number(limits.DailyUsd), false), ("totalUsd", "总 USD 上限（留空不限）", Number(limits.TotalUsd), false),
             ("expires", "UTC 过期时间（yyyy-MM-dd HH:mm；留空不过期）", token?.ExpiresAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "", false)],
            "模型别名须已存在于网关映射。Admin 用户的令牌也受模型白名单约束。价格来自网关预算设置。新密钥只显示一次，请妥善保存。", choices: choices);
        ApiHubAdminIssuedToken? issued = null;
        form.ApplyAsync = async draft =>
        {
            var ownerId = Guid.Parse(draft.ReadValue("user"));
            if (token is not null && ownerId != token.UserId) throw new InvalidDataException("令牌归属不可更换，请创建新令牌。");
            var models = draft.ReadValue("models").Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var nextLimits = new ApiHubAdminLimits { DailyTokens = ParseLong(draft.ReadValue("dailyTokens")), TotalTokens = ParseLong(draft.ReadValue("totalTokens")), DailyUsd = ParseDecimal(draft.ReadValue("dailyUsd")), TotalUsd = ParseDecimal(draft.ReadValue("totalUsd")) };
            DateTimeOffset? expires = null;
            if (draft.ReadValue("expires").Trim() is { Length: > 0 } expiry)
            {
                if (!DateTimeOffset.TryParseExact(expiry, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    throw new InvalidDataException("过期时间请使用 yyyy-MM-dd HH:mm（UTC）。");
                expires = parsed;
            }
            var name = draft.ReadValue("name").Trim();
            await Task.Run(() =>
            {
                if (token is null) issued = session.AdminStore.CreateToken(new(ownerId, name, models, nextLimits, expires));
                else session.AdminStore.UpdateToken(new(token.Id, name, models, nextLimits, expires));
            });
            await RefreshAsync(); return true;
        };
        if (form.ShowDialog() == true && issued is not null) ShowIssued(issued);
        return Task.CompletedTask;
    }
    private void ShowIssued(ApiHubAdminIssuedToken issued)
    {
        var form = new FormWindow(this, "保存新令牌密钥", [("key", "仅本次显示的密钥", issued.Key, true)],
            "关闭后无法再次查看密钥；忘记时请撤销并新建。可选中复制给客户端，勿写入日志或提示词。", applyLabel: "已保存，关闭");
        form.ShowDialog(); form.Values.Clear();
    }
    private async Task RevokeTokenAsync()
    {
        var token = SelectedToken();
        if (MessageBox.Show(this, $"撤销「{token.Name}」？此密钥将永久失效。", "撤销令牌", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await Task.Run(() => session.AdminStore.RevokeToken(token.Id)); await RefreshAsync();
    }
    private Task LegacyAsync()
    {
        var form = new FormWindow(this, "旧共享入口", [("enabled", "允许旧本机共享访问密钥", (snapshot?.LegacyAccessKeyEnabled == true).ToString(), false)],
            "启用时旧客户端仍能请求全部模型，且不计入独立令牌限额。关闭前请为客户端创建独立令牌。旧共享密钥始终没有 /admin/v1 管理权限。", bools: ["enabled"]);
        form.ApplyAsync = async draft => { var enabled = draft.ReadValue("enabled") == "true"; await Task.Run(() => session.AdminStore.SetLegacyAccess(enabled)); await RefreshAsync(); return true; };
        form.ShowDialog(); return Task.CompletedTask;
    }
    private Task ReconcileAsync()
    {
        var token = SelectedToken();
        if (session.Gateway is not null) throw new InvalidOperationException("请先停止网关，再核对令牌消费。");
        var form = new FormWindow(this, "核对令牌累计",
            [("totalInput", "总输入 Token", Number(token.Lifetime.InputTokens), false), ("totalOutput", "总输出 Token", Number(token.Lifetime.OutputTokens), false), ("totalCost", "总费用 USD", Number(token.Lifetime.KnownUsd), false),
             ("dayInput", "今日输入 Token", Number(token.Today.InputTokens), false), ("dayOutput", "今日输出 Token", Number(token.Today.OutputTokens), false), ("dayCost", "今日费用 USD", Number(token.Today.KnownUsd), false)],
            "先对照上游账单。数值不得低于已记录累计；保存后将明确确认未知消费并解除在途记录。网关全局账本需要另行核对。");
        form.ApplyAsync = async draft =>
        {
            ApiHubAdminUsage Read(string prefix) => new() { InputTokens = ParseLong(draft.ReadValue(prefix + "Input")) ?? throw new InvalidDataException("请输入完整总额。"), OutputTokens = ParseLong(draft.ReadValue(prefix + "Output")) ?? throw new InvalidDataException("请输入完整总额。"), KnownUsd = ParseDecimal(draft.ReadValue(prefix + "Cost")) ?? throw new InvalidDataException("请输入完整费用。"), UsageUnknown = false, CostUnknown = false };
            await session.ReconcileTokenUsageAsync(token.Id, Read("total"), Read("day")); await RefreshAsync(); return true;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }
    private WrapPanel Actions(params (string Label, Func<Task> Action)[] items)
    {
        var panel = new WrapPanel { Margin = new(0, 0, 12, 12) };
        foreach (var item in items) panel.Children.Add(ActionButton(item.Label, item.Action));
        return panel;
    }

    private Button ActionButton(string label, Func<Task> action, Func<bool>? available = null, bool primary = false)
    {
        var button = new Button { Content = label, Margin = new(0, 0, 8, 6), Padding = new(12, 7, 12, 7), Style = (Style)FindResource(primary ? "PrimaryButton" : "ChipButton") };
        AutomationProperties.SetName(button, label);
        button.IsEnabled = !busy && (available?.Invoke() ?? true);
        button.Click += async (_, _) => { if (available?.Invoke() ?? true) await GuardAsync(action); };
        controls.Add((button, available));
        return button;
    }

    private void UpdateControls()
    {
        foreach (var item in controls) item.Control.IsEnabled = !busy && (item.Available?.Invoke() ?? true);
    }
    private async Task GuardAsync(Func<Task> action)
    {
        if (busy) return; busy = true; UpdateControls();
        try { await action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { status.Text = "操作未完成：" + error.Message; }
        finally { busy = false; UpdateTokenDetails(); }
    }
    private static ListView Grid(string name, params (string Label, string Property, double Width)[] columns)
    {
        var resources = Application.Current;
        var view = new GridView { ColumnHeaderContainerStyle = (Style)resources.FindResource("ApiHubColumnHeader") };
        foreach (var column in columns)
        {
            var cell = new FrameworkElementFactory(typeof(TextBlock));
            cell.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            cell.SetBinding(TextBlock.TextProperty, new Binding(column.Property));
            cell.SetBinding(ToolTipProperty, new Binding(column.Property));
            view.Columns.Add(new() { Header = column.Label, CellTemplate = new DataTemplate { VisualTree = cell }, Width = column.Width });
        }
        var list = new ListView { View = view, SelectionMode = SelectionMode.Single, Margin = new(0, 0, 8, 0), ItemContainerStyle = (Style)resources.FindResource("ApiHubListItem") };
        list.SetResourceReference(BackgroundProperty, "Surface"); list.SetResourceReference(ForegroundProperty, "Ink");
        AutomationProperties.SetName(list, name); return list;
    }
    private static string Number<T>(T? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static long? ParseLong(string value) => string.IsNullOrWhiteSpace(value) ? null : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InvalidDataException("Token 数量必须是非负整数。");
    private static decimal? ParseDecimal(string value) => string.IsNullOrWhiteSpace(value) ? null : decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InvalidDataException("费用必须是非负数字。");
    private sealed record TokenRow(ApiHubAdminTokenView Token, ApiHubAdminUser Owner, string State)
    {
        public Guid Id => Token.Id;
        public string Name => Token.Name;
        public string UserName => Owner.Name;
        public int ModelCount => Token.Models.Length;
    }
}
