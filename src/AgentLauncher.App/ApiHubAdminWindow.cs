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
    private readonly ListView tokens = Grid("下游令牌", ("名称", "Name", 160), ("用户", "UserName", 150), ("状态", "State", 95), ("模型", "Models", 190), ("今日用量", "Today", 210), ("总用量", "Lifetime", 210));
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(12) };
    private ApiHubAdminSnapshot? snapshot;
    private bool busy;

    internal ApiHubAdminWindow(Window owner, ApiHubSession session)
    {
        this.session = session; Owner = owner; Title = "本机用户与下游令牌";
        Width = 1140; Height = 740; MinWidth = 700; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Surface"); SetResourceReference(ForegroundProperty, "Ink");
        var root = new DockPanel(); status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        var shell = new WorkspaceShell(); root.Children.Add(shell);
        shell.AddPage("用户与角色", "本机服务", "Windows 当前操作者管理本机服务。Admin 令牌可访问 /admin/v1；User 令牌只能访问获准模型。", UsersPage);
        shell.AddPage("下游令牌", "本机服务", "密钥只在创建时显示一次。撤销和用户停用立即阻止新请求，已经发出的上游请求不会重放。", TokensPage);
        shell.AddPage("管理审计", "本机服务", "最近 500 条管理操作，不记录密钥或提示词。此控制面采用自有 /admin/v1 协议。", AuditPage);
        Content = root; Loaded += async (_, _) => await GuardAsync(RefreshAsync);
    }

    private UIElement UsersPage()
    {
        var panel = new DockPanel();
        var actions = Actions(("新增用户", CreateUserAsync), ("编辑角色与状态", EditUserAsync), ("验收迁移与共享预算", AcceptMigrationAsync), ("核对用户共享账本", ReconcileUserAsync), ("刷新", RefreshAsync));
        DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions); panel.Children.Add(users); return panel;
    }
    private UIElement TokensPage()
    {
        var panel = new DockPanel();
        var actions = Actions(("创建令牌", CreateTokenAsync), ("编辑授权与限额", EditTokenAsync), ("撤销令牌", RevokeTokenAsync),
            ("核对未知账本", ReconcileAsync), ("旧共享入口", LegacyAsync), ("刷新", RefreshAsync));
        DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions);
        var note = new TextBlock { Text = "额度为响应后累计门槛，最后一条请求可能超过剩余额度。美元限额使用网关价格表的估算价；缺价格或未知消费会拒绝后续请求。空模型列表不授予任何模型。", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 12, 12) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); DockPanel.SetDock(note, Dock.Top); panel.Children.Add(note); panel.Children.Add(tokens); return panel;
    }
    private UIElement AuditPage()
    {
        var panel = new DockPanel(); var refresh = Actions(("刷新审计", RefreshAsync)); DockPanel.SetDock(refresh, Dock.Top); panel.Children.Add(refresh);
        var list = new ListBox { Name = "AdminAudit", Margin = new(0, 0, 12, 0) };
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Tag") { Source = this }); panel.Children.Add(list); return panel;
    }

    private async Task RefreshAsync()
    {
        snapshot = await Task.Run(() => { session.AdminStore.Initialize(); return session.AdminStore.Snapshot(); });
        users.ItemsSource = snapshot.Users;
        tokens.ItemsSource = snapshot.Tokens.Select(token => new TokenRow(token.Id, token.Name,
            snapshot.Users.Single(user => user.Id == token.UserId).Name,
            token.Revoked ? "已撤销" : token.ExpiresAt <= DateTimeOffset.UtcNow ? "已过期" : token.InferenceBlockedReason.Length > 0 ? "迁移待验收" : "有效",
            string.Join(", ", token.Models), UsageText(token.Today, token.PendingRequests), UsageText(token.Lifetime, token.PendingRequests))).ToArray();
        Tag = snapshot.Audit.Reverse().Select(item => $"{item.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {item.Action}  {item.SubjectId}  操作者：{item.ActorTokenId?.ToString() ?? "Windows 本机操作者"}").ToArray();
        status.Text = $"用户 {snapshot.Users.Length} · 令牌 {snapshot.Tokens.Length} · 旧共享入口{(snapshot.LegacyAccessKeyEnabled ? "启用（不受独立令牌授权限制）" : "关闭")}。";
    }
    private static string UsageText(ApiHubAdminUsage usage, int pending) => $"{usage.InputTokens + usage.OutputTokens} tokens / ${usage.KnownUsd:0.######}"
        + (usage.Images > 0 ? $" / {usage.Images} 张图片" : "")
        + (usage.UsageUnknown || usage.CostUnknown || pending > 0 ? $"（已知下限；待核对 {pending}）" : "");
    private ApiHubAdminUser SelectedUser() => users.SelectedItem as ApiHubAdminUser ?? throw new InvalidOperationException("请选择一个用户。");
    private ApiHubAdminTokenView SelectedToken()
    {
        if (tokens.SelectedItem is not TokenRow row) throw new InvalidOperationException("请选择一个令牌。");
        return snapshot!.Tokens.Single(token => token.Id == row.Id);
    }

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
        var enabled = snapshot?.Users.Where(user => user.Enabled).ToArray() ?? [];
        if (enabled.Length == 0) throw new InvalidOperationException("请先创建已启用用户。");
        var choices = new Dictionary<string, (string Value, string Label)[]> { ["user"] = enabled.Select(user => (user.Id.ToString(), user.Name + " · " + user.Role)).ToArray() };
        var limits = token?.Limits ?? new();
        var form = new FormWindow(this, token is null ? "创建独立下游令牌" : "编辑令牌授权",
            [("name", "令牌名称", token?.Name ?? "", false), ("user", "所属用户（已有令牌归属不可更换）", (token?.UserId ?? enabled[0].Id).ToString(), false),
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
        if (MessageBox.Show(this, $"撤销「{token.Name}」？此密钥将永久失效。", "撤销令牌", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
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
        foreach (var item in items)
        {
            var button = new Button { Content = item.Label, Margin = new(0, 0, 8, 6), Padding = new(12, 7, 12, 7) };
            AutomationProperties.SetName(button, item.Label); button.Click += async (_, _) => await GuardAsync(item.Action); panel.Children.Add(button);
        }
        return panel;
    }
    private async Task GuardAsync(Func<Task> action)
    {
        if (busy) return; busy = true;
        try { await action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { status.Text = "操作未完成：" + error.Message; }
        finally { busy = false; }
    }
    private static ListView Grid(string name, params (string Label, string Property, double Width)[] columns)
    {
        var view = new GridView(); foreach (var column in columns) view.Columns.Add(new() { Header = column.Label, DisplayMemberBinding = new Binding(column.Property), Width = column.Width });
        var list = new ListView { View = view, Margin = new(0, 0, 12, 0) }; AutomationProperties.SetName(list, name); return list;
    }
    private static string Number<T>(T? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static long? ParseLong(string value) => string.IsNullOrWhiteSpace(value) ? null : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InvalidDataException("Token 数量必须是非负整数。");
    private static decimal? ParseDecimal(string value) => string.IsNullOrWhiteSpace(value) ? null : decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InvalidDataException("费用必须是非负数字。");
    private sealed record TokenRow(Guid Id, string Name, string UserName, string State, string Models, string Today, string Lifetime);
}
