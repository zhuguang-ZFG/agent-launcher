using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed class CcSwitchMigrationWindow : Window
{
    private readonly ApiHubSession session;
    private readonly CcSwitchMigrationService service;
    private readonly TextBox source = new() { MinHeight = 32 };
    private readonly TextBox summary = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly DataGrid providers = Grid(("来源类型", "AppType"), ("配置", "Name"), ("迁移状态", "Status"), ("模型数", "ModelCount"), ("差异说明", "Detail"));
    private readonly DataGrid history = Grid(("时间", "At"), ("阶段", "Phase"), ("源配置摘要", "SourceFingerprint"));
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    private readonly TextBox clientDirectory = new() { MinHeight = 32 };
    private readonly ComboBox client = new() { ItemsSource = new[] { "claude", "codex" }, SelectedIndex = 0, MinWidth = 110, Margin = new(0, 0, 8, 8) };
    private readonly List<Button> buttons = [];
    private readonly Button apply;
    private readonly Button restore;
    private readonly Button applyMcp;
    private CcSwitchMigrationPlan? plan;
    private CcSwitchMcpApplyPlan? mcpPlan;
    private bool busy;

    internal CcSwitchMigrationWindow(Window owner, ApiHubSession session)
    {
        Owner = owner; this.session = session;
        service = new(Path.GetDirectoryName(session.Store.ProfilesDirectory)!);
        Title = "迁移 CC Switch 配置"; Width = 1060; Height = 820; MinWidth = 640; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Style = (Style)Application.Current.Resources[typeof(Window)];
        source.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cc-switch", "cc-switch.db");
        AutomationProperties.SetName(source, "CC Switch 数据库路径"); AutomationProperties.SetName(clientDirectory, "MCP 客户端配置目录");
        var root = new DockPanel { Margin = new(16) };
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        var body = new StackPanel(); body.Children.Add(new TextBlock { Text = "迁移 CC Switch", FontSize = 20, Margin = new(0, 0, 0, 8) });
        body.Children.Add(Note("先读取预览，再将源配置完整加密归档。支持的连接写入 Hub；不能直接适配的字段保留在归档并列明差异。"));
        body.Children.Add(Note("目标配置目录：" + service.TargetRoot)); body.Children.Add(source);
        var toolbar = new WrapPanel { Margin = new(0, 8, 0, 0) };
        toolbar.Children.Add(Button("选择数据库", () => { var picker = new OpenFileDialog { Filter = "SQLite 数据库 (*.db)|*.db|所有文件|*.*" }; if (picker.ShowDialog(this) == true) source.Text = picker.FileName; return Task.CompletedTask; }));
        toolbar.Children.Add(Button("读取迁移预览", async () =>
        {
            plan?.Dispose(); plan = null; mcpPlan?.Dispose(); mcpPlan = null;
            plan = await service.PreviewAsync(source.Text); ShowSummary(plan.Summary); status.Text = "预览完成，尚未修改目标。所有未适配配置均保留原文加密归档。";
        }));
        apply = Button("归档并导入", async () =>
        {
            var selected = plan ?? throw new InvalidOperationException("请先读取迁移预览。");
            if (MessageBox.Show(this, $"将归档 {selected.Summary.Providers.Length} 个提供商及关联配置，并将可适配项导入此 Hub。不会修改源 CC Switch。\n目标：{service.TargetRoot}", "执行迁移", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            var receipt = await session.ApplyMigrationAsync(_ => service.Apply(selected));
            selected.Dispose(); plan = null; await RefreshHistoryAsync(); history.SelectedItem = ((IReadOnlyList<CcSwitchMigrationReceipt>)history.ItemsSource).FirstOrDefault(item => item.Id == receipt.Id);
            status.Text = "迁移写入并核对完成。连接尚未进行网络验证；原客户端文件保持原状。";
        }, primary: true); toolbar.Children.Add(apply); body.Children.Add(toolbar);
        body.Children.Add(summary); body.Children.Add(Heading("提供商映射与差异")); providers.Height = 220; body.Children.Add(providers);
        body.Children.Add(Heading("恢复点")); history.Height = 150; body.Children.Add(history);
        restore = Button("恢复所选迁移之前的配置", async () =>
        {
            var selected = SelectedReceipt();
            if (MessageBox.Show(this, "仅在 Hub 未被后续修改时恢复。加密归档和托管技能文件保留作为证据。MCP 外部应用由其独立恢复记录管理。", "恢复迁移前配置", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await session.ApplyMigrationAsync(_ => service.Restore(selected.Id)); await RefreshHistoryAsync(); status.Text = "已恢复并核对迁移前 Hub 配置。";
        }); body.Children.Add(restore);
        body.Children.Add(Heading("从加密归档应用 MCP"));
        body.Children.Add(Note("命令、参数和环境变量不会写入明文 Hub 配置。先选择恢复点和客户端目录，再单独预览；确认后由现有客户端事务保存恢复证据并应用。"));
        clientDirectory.Text = Path.Combine(service.TargetRoot, "managed-clients", "claude"); body.Children.Add(clientDirectory);
        var mcpBar = new WrapPanel { Margin = new(0, 8, 0, 0) }; mcpBar.Children.Add(client);
        mcpBar.Children.Add(Button("选择客户端目录", () => { var picker = new OpenFolderDialog(); if (picker.ShowDialog(this) == true) clientDirectory.Text = picker.FolderName; return Task.CompletedTask; }));
        mcpBar.Children.Add(Button("预览 MCP 应用", async () =>
        {
            var selected = SelectedReceipt(); var kind = (string)client.SelectedItem; var directory = clientDirectory.Text;
            mcpPlan?.Dispose(); mcpPlan = null; mcpPlan = await Task.Run(() => service.PreviewMcp(selected.Id, kind, directory));
            summary.Text = mcpPlan.Summary; status.Text = "MCP 预览已生成，客户端配置尚未写入。";
        }));
        applyMcp = Button("确认应用 MCP", async () =>
        {
            var selected = mcpPlan ?? throw new InvalidOperationException("请先预览 MCP 应用。");
            if (MessageBox.Show(this, selected.Summary + "\n客户端配置中会按协议保存运行所需的明文凭据。", "应用 MCP 配置", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await Task.Run(selected.Apply); selected.Dispose(); mcpPlan = null; status.Text = "MCP 客户端配置已应用，未启动任何 MCP 命令。";
        }); mcpBar.Children.Add(applyMcp); body.Children.Add(mcpBar);
        body.Children.Add(Button("恢复客户端 MCP", async () =>
        {
            var receipt = SelectedReceipt(); var kind = (string)client.SelectedItem; var directory = clientDirectory.Text;
            if (MessageBox.Show(this, "恢复此客户端最近一次受控 MCP 应用之前的配置。目标有外部修改时拒绝恢复。\n" + directory, "恢复 MCP 配置", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await Task.Run(() => service.RestoreMcp(receipt.Id, kind, directory)); mcpPlan?.Dispose(); mcpPlan = null; status.Text = "客户端 MCP 已恢复并核对。";
        }));
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); Content = root;
        history.SelectionChanged += (_, _) => { mcpPlan?.Dispose(); mcpPlan = null; if (history.SelectedItem is CcSwitchMigrationReceipt receipt) { plan?.Dispose(); plan = null; ShowSummary(receipt.Summary); } UpdateButtons(); };
        client.SelectionChanged += (_, _) => { mcpPlan?.Dispose(); mcpPlan = null; clientDirectory.Text = Path.Combine(service.TargetRoot, "managed-clients", (string)client.SelectedItem); UpdateButtons(); };
        source.TextChanged += (_, _) => { plan?.Dispose(); plan = null; UpdateButtons(); };
        clientDirectory.TextChanged += (_, _) => { mcpPlan?.Dispose(); mcpPlan = null; UpdateButtons(); };
        Loaded += async (_, _) => await RunAsync(RefreshHistoryAsync);
        Closing += (_, e) => { if (busy) { e.Cancel = true; status.Text = "操作进行中，等待文件和恢复记录核对完成后再关闭。"; } };
        Closed += (_, _) => { plan?.Dispose(); mcpPlan?.Dispose(); };
        UpdateButtons();
    }

    private async Task RefreshHistoryAsync() => history.ItemsSource = await Task.Run(service.ReadHistory);
    private CcSwitchMigrationReceipt SelectedReceipt() => history.SelectedItem as CcSwitchMigrationReceipt ?? throw new InvalidOperationException("请先选择迁移记录。");
    private void ShowSummary(CcSwitchMigrationSummary value)
    {
        providers.ItemsSource = value.Providers;
        summary.Text = $"提供商 {value.Providers.Length} · 可导入 {value.Providers.Count(item => item.Status == "可导入")} · 已导入 {value.Providers.Count(item => item.Status == "已导入")} · 仅归档/冲突 {value.Providers.Count(item => item.Status is "仅归档" or "冲突，仅归档")}\n技能记录 {value.Skills.Length}，可复制 {value.Skills.Count(item => item.FileCount > 0)}；文件 {value.ArchivedFileCount}（{value.ArchivedBytes:N0} 字节）；MCP {value.McpCount}；提示词投影 {value.PromptCount}\n配置表：{string.Join("、", value.TableCounts.Select(pair => pair.Key + "=" + pair.Value))}\n" + string.Join("\n", value.Notices);
    }
    private Button Button(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = label, MinHeight = 32, Margin = new(0, 0, 8, 8), Padding = new(12, 5, 12, 5) };
        if (primary) button.Style = (Style)FindResource("PrimaryButton");
        button.Click += async (_, _) => await RunAsync(action); buttons.Add(button); return button;
    }
    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return; busy = true; UpdateButtons(); status.Text = "正在读取并核对配置…";
        try { await action(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            status.Text = error is System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException
                ? "配置解析或解密失败；源文件和已有恢复点已保留。"
                : SensitiveTextRedactor.Redact(error.Message, new RedactionOptions(RedactPrivatePaths: false, RedactEmailsAndPhones: false)).RedactedText;
        }
        finally { busy = false; UpdateButtons(); }
    }
    private void UpdateButtons()
    {
        foreach (var button in buttons) button.IsEnabled = !busy;
        source.IsEnabled = !busy; client.IsEnabled = !busy; clientDirectory.IsEnabled = !busy;
        if (apply is not null) apply.IsEnabled = !busy && plan is not null;
        if (restore is not null) restore.IsEnabled = !busy && history.SelectedItem is CcSwitchMigrationReceipt { Phase: "Applied" or "Prepared" or "Restoring" };
        if (applyMcp is not null) applyMcp.IsEnabled = !busy && mcpPlan is not null;
    }
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new(0, 16, 0, 8) };
    private static DataGrid Grid(params (string Header, string Property)[] columns)
    {
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single };
        SecurityCenterWindow.ThemeGrid(grid);
        foreach (var column in columns) grid.Columns.Add(new DataGridTextColumn { Header = column.Header, Binding = new Binding(column.Property), MinWidth = 90, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        return grid;
    }
}
