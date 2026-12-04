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
    private readonly TextBox summary = Details("导入预览详情", 104);
    private readonly TextBlock mappingDetail = Note("选择一项查看映射细节。");
    private readonly DataGrid providers = Grid(("来源", "AppType"), ("配置", "Name"), ("迁移状态", "Status"), ("模型数", "ModelCount"));
    private readonly DataGrid history = Grid(("时间", "At"), ("阶段", "Phase"), ("源配置摘要", "SourceFingerprint"));
    private readonly TextBlock historyDetail = Note("尚无可用的迁移记录。");
    private readonly TextBox mcpDetail = Details("MCP 预览详情", 118);
    private readonly TextBlock mcpSource = Note("先选择一条迁移记录。");
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    private readonly TextBox clientDirectory = new() { MinHeight = 32 };
    private readonly ComboBox client = new() { ItemsSource = new[] { "claude", "codex" }, SelectedIndex = 0, MinWidth = 110, Margin = new(0, 0, 8, 8) };
    private readonly List<Button> buttons = [];
    private readonly Button apply;
    private readonly Button restore;
    private readonly Button previewMcp;
    private readonly Button applyMcp;
    private readonly Button restoreMcp;
    private CcSwitchMigrationPlan? plan;
    private PendingMcp? mcpPlan;
    private long mcpRevision;
    private bool busy;

    private sealed record McpTarget(CcSwitchMigrationReceipt Receipt, string Client, string Directory, string File);
    private sealed record PendingMcp(McpTarget Target, CcSwitchMcpApplyPlan Plan);

    internal CcSwitchMigrationWindow(Window owner, ApiHubSession session)
    {
        Owner = owner; this.session = session;
        service = new(Path.GetDirectoryName(session.Store.ProfilesDirectory)!);
        Title = "迁移 CC Switch 配置"; Width = 1060; Height = 820; MinWidth = 640; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Style = (Style)Application.Current.Resources[typeof(Window)];
        source.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cc-switch", "cc-switch.db");
        AutomationProperties.SetName(source, "CC Switch 数据库路径"); AutomationProperties.SetName(clientDirectory, "MCP 客户端配置目录");
        AutomationProperties.SetName(status, "CC Switch 迁移状态");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        status.Text = "选择数据库后读取预览；不会自动写入。";
        summary.Text = "尚无待导入的预览。";
        mcpDetail.Text = "尚无可应用的 MCP 预览。";
        var root = new DockPanel { Margin = new(16) };
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        var body = new StackPanel { Margin = new(0, 0, 8, 8) };
        var importSection = new StackPanel();
        var historySection = new StackPanel();
        var mcpSection = new StackPanel();
        var steps = new WrapPanel { Margin = new(0, 0, 0, 8) };
        foreach (var (label, section) in new[] { ("导入配置", importSection), ("恢复记录", historySection), ("MCP 客户端", mcpSection) })
        {
            var jump = new Button { Content = label, Style = (Style)FindResource("ChipButton"), Margin = new(0, 0, 8, 6), Padding = new(12, 6, 12, 6) };
            AutomationProperties.SetName(jump, label);
            jump.Click += (_, _) => section.BringIntoView(new Rect(0, 0, section.ActualWidth, 36));
            steps.Children.Add(jump);
        }
        DockPanel.SetDock(steps, Dock.Top); root.Children.Add(steps);
        body.Children.Add(importSection); body.Children.Add(historySection); body.Children.Add(mcpSection);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;

        importSection.Children.Add(Heading("导入配置 · 先看结果，再归档"));
        importSection.Children.Add(Note("可适配的静态配置导入当前工作区。托管订阅登录仅加密归档，仍需原客户端或订阅代理；原 CC Switch 数据不会被改写。"));
        importSection.Children.Add(Note("目标工作区：" + service.TargetRoot));
        importSection.Children.Add(Note("源数据库（只读）"));
        importSection.Children.Add(source);
        var toolbar = new WrapPanel { Margin = new(0, 8, 0, 0) };
        toolbar.Children.Add(Button("选择数据库", () => { var picker = new OpenFileDialog { Filter = "SQLite 数据库 (*.db)|*.db|所有文件|*.*" }; if (picker.ShowDialog(this) == true) source.Text = picker.FileName; return Task.CompletedTask; }));
        toolbar.Children.Add(Button("读取迁移预览", async () =>
        {
            ClearImportPreview("正在读取源数据库，只预览不写入。");
            var requested = source.Text.Trim();
            var candidate = await service.PreviewAsync(requested);
            if (!string.Equals(requested, source.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            { candidate.Dispose(); status.Text = "数据库已变化，未显示旧预览。"; return; }
            plan = candidate;
            ShowSummary(candidate.Summary);
            status.Text = "预览已就绪，尚未导入。请核对可用项与仅归档项。";
        }, primary: true));
        apply = Button("归档并导入", async () =>
        {
            var selected = plan ?? throw new InvalidOperationException("请先读取迁移预览。");
            var confirmation = $"将归档 {selected.Summary.Providers.Length} 个提供商及关联配置。请核对预览中的可导入、仅归档及旧 Hub 配置变更。\n源：{selected.Summary.SourcePath}\n目标：{service.TargetRoot}\n不会修改源数据库或外部客户端文件。";
            if (MessageBox.Show(this, confirmation, "执行迁移", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (!ReferenceEquals(plan, selected)) throw new InvalidOperationException("迁移预览已变化，请重新核对。");
            plan = null;
            using (selected)
            {
                summary.Text = "已提交所选导入。完成后请核对恢复记录；再次导入需重新预览。";
                var receipt = await session.ApplyMigrationAsync(_ => service.Apply(selected));
                await RefreshHistoryAsync(receipt.Id);
            }
            status.Text = "已写入并核对 Hub 配置。尚未验证上游连接；原客户端文件保持不变。";
        });
        toolbar.Children.Add(apply); importSection.Children.Add(toolbar);
        importSection.Children.Add(summary);
        importSection.Children.Add(Heading("提供商映射与差异")); providers.Height = 170;
        AutomationProperties.SetName(providers, "提供商映射");
        importSection.Children.Add(providers); importSection.Children.Add(mappingDetail);
        providers.SelectionChanged += (_, _) => mappingDetail.Text = providers.SelectedItem is CcSwitchProviderMapping item
            ? $"{item.Name} · {item.Status}\n{item.Detail}" : "选择一项查看映射细节。";

        historySection.Children.Add(Heading("恢复记录 · 只影响当前 Hub"));
        historySection.Children.Add(Note("选择一条记录查看来源和阶段。恢复不会删除源归档，也不会恢复已单独写入的 MCP 文件。"));
        history.Height = 126; AutomationProperties.SetName(history, "CC Switch 迁移记录");
        historySection.Children.Add(history); historySection.Children.Add(historyDetail);
        restore = Button("恢复所选迁移之前的配置", async () =>
        {
            var selected = SelectedReceipt();
            if (MessageBox.Show(this, $"恢复此记录的导入前 Hub 配置？\n记录：{selected.At.ToLocalTime():g}\n源：{selected.Summary.SourcePath}\n目标：{service.TargetRoot}\n若 Hub 有后续修改，将拒绝覆盖。",
                    "恢复迁移前配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (!ReferenceEquals(history.SelectedItem, selected)) throw new InvalidOperationException("所选记录已变化，请重新确认。");
            await session.ApplyMigrationAsync(_ => service.Restore(selected.Id));
            ClearImportPreview("Hub 已恢复；再次导入需重新预览。");
            await RefreshHistoryAsync(selected.Id);
            status.Text = "已恢复并核对 Hub 配置；原归档和客户端 MCP 文件保留。";
        });
        historySection.Children.Add(restore);

        mcpSection.Children.Add(Heading("MCP 客户端 · 单独确认写入"));
        mcpSection.Children.Add(mcpSource);
        mcpSection.Children.Add(Note("Claude Code 默认写入所选目录上一级的 .claude.json，也可明确输入 JSON 文件；Codex 写入所选 CODEX_HOME 的 config.toml。确认框显示完整目标。"));
        clientDirectory.Text = Path.Combine(service.TargetRoot, "managed-clients", "claude");
        mcpSection.Children.Add(Note("客户端配置目录")); mcpSection.Children.Add(clientDirectory);
        var mcpBar = new WrapPanel { Margin = new(0, 8, 0, 0) }; mcpBar.Children.Add(client);
        mcpBar.Children.Add(Button("选择客户端目录", () => { var picker = new OpenFolderDialog(); if (picker.ShowDialog(this) == true) clientDirectory.Text = picker.FolderName; return Task.CompletedTask; }));
        previewMcp = Button("预览 MCP 应用", async () =>
        {
            var target = CurrentMcpTarget();
            ClearMcpPreview("正在核对归档中的 MCP 配置。未写入文件。");
            var revision = mcpRevision;
            var candidate = await Task.Run(() => service.PreviewMcp(target.Receipt.Id, target.Client, target.Directory));
            if (revision != mcpRevision)
            {
                candidate.Dispose(); status.Text = "恢复点或客户端目标已变化，已丢弃旧预览。"; return;
            }
            mcpPlan = new(target, candidate);
            mcpDetail.Text = $"记录：{target.Receipt.At.ToLocalTime():g}\n目标文件：{candidate.TargetPath}\n\n{candidate.Summary}";
            status.Text = "MCP 预览已就绪。文件未写入，命令未执行。";
        }, primary: true);
        mcpBar.Children.Add(previewMcp);
        applyMcp = Button("确认应用 MCP", async () =>
        {
            var selected = mcpPlan ?? throw new InvalidOperationException("请先预览 MCP 应用。");
            if (MessageBox.Show(this, $"迁移记录：{selected.Target.Receipt.At.ToLocalTime():g}\n目标文件：{selected.Plan.TargetPath}\n\n{selected.Plan.Summary}\n客户端文件会保存运行所需的凭据；本工具不会启动 MCP 命令。",
                    "应用 MCP 配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (!ReferenceEquals(mcpPlan, selected)) throw new InvalidOperationException("MCP 预览已变化，请重新核对。");
            mcpPlan = null;
            using (selected.Plan)
            {
                mcpDetail.Text = "正在写入经过确认的目标；再次应用需重新预览。";
                await Task.Run(selected.Plan.Apply);
            }
            mcpDetail.Text = $"已写入：{selected.Plan.TargetPath}\n未启动 MCP 命令。";
            status.Text = "已应用并核对客户端配置。";
        });
        mcpBar.Children.Add(applyMcp); mcpSection.Children.Add(mcpBar);
        mcpSection.Children.Add(mcpDetail);
        restoreMcp = Button("恢复客户端 MCP", async () =>
        {
            var target = CurrentMcpTarget();
            var revision = mcpRevision;
            var existing = await Task.Run(() => service.InspectMcp(target.Receipt.Id, target.Client, target.Directory));
            if (revision != mcpRevision) throw new InvalidOperationException("所选记录或文件已变化，请重新核对。");
            if (!existing.CanRestore) throw new InvalidOperationException(existing.Message);
            if (MessageBox.Show(this, $"恢复这条记录首次修改前的客户端文件？\n目标：{target.File}\n目标已被外部修改时会拒绝恢复。",
                    "恢复 MCP 配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (revision != mcpRevision) throw new InvalidOperationException("所选记录或文件已变化，请重新核对。");
            ClearMcpPreview("正在恢复经过确认的客户端文件。");
            await Task.Run(() => service.RestoreMcp(target.Receipt.Id, target.Client, target.Directory));
            mcpDetail.Text = $"已恢复：{target.File}";
            status.Text = "已恢复并核对客户端 MCP 文件；Hub 配置不变。";
        });
        mcpSection.Children.Add(restoreMcp);
        history.SelectionChanged += (_, _) =>
        {
            ClearMcpPreview("迁移记录已变化，请重新预览。");
            if (history.SelectedItem is CcSwitchMigrationReceipt receipt)
            {
                historyDetail.Text = $"{receipt.At.ToLocalTime():g} · {Phase(receipt.Phase)}\n来源：{receipt.Summary.SourcePath}";
                mcpSource.Text = $"来源：{receipt.Summary.SourcePath}\n{receipt.At.ToLocalTime():g} · {Phase(receipt.Phase)} · MCP 项 {receipt.Summary.McpCount}";
            }
            else
            {
                historyDetail.Text = history.Items.Count == 0 ? "尚无迁移记录。" : "选择一条记录查看状态。";
                mcpSource.Text = "先选择一条迁移记录。";
            }
            UpdateButtons();
        };
        client.SelectionChanged += (_, _) =>
        {
            clientDirectory.Text = Path.Combine(service.TargetRoot, "managed-clients", (string)client.SelectedItem);
            ClearMcpPreview("客户端已变化，请重新预览。"); UpdateButtons();
        };
        source.TextChanged += (_, _) => { ClearImportPreview("源数据库已变化，请重新预览。"); UpdateButtons(); };
        clientDirectory.TextChanged += (_, _) => { ClearMcpPreview("客户端目录已变化，请重新预览。"); UpdateButtons(); };
        Loaded += async (_, _) => await RunAsync(async () =>
        {
            await RefreshHistoryAsync();
            status.Text = "选择数据库读取预览；恢复记录与 MCP 操作互相独立。";
        });
        Closing += (_, e) => { if (busy) { e.Cancel = true; status.Text = "等待文件操作结束后再关闭。"; } };
        Closed += (_, _) => { plan?.Dispose(); mcpPlan?.Plan.Dispose(); };
        UiScale.Apply(this);
        UpdateButtons();
    }

    private async Task RefreshHistoryAsync(Guid? focus = null)
    {
        var selected = focus ?? (history.SelectedItem as CcSwitchMigrationReceipt)?.Id;
        var rows = await Task.Run(service.ReadHistory);
        history.ItemsSource = rows;
        history.SelectedItem = rows.FirstOrDefault(item => item.Id == selected);
    }

    private CcSwitchMigrationReceipt SelectedReceipt() => history.SelectedItem as CcSwitchMigrationReceipt ?? throw new InvalidOperationException("请先在恢复记录选择一条迁移记录。");

    private McpTarget CurrentMcpTarget()
    {
        var kind = (string)client.SelectedItem;
        var directory = clientDirectory.Text.Trim();
        return new(SelectedReceipt(), kind, directory, CcSwitchMigrationService.ResolveMcpTargetPath(kind, directory));
    }

    private void ClearImportPreview(string message)
    {
        plan?.Dispose(); plan = null;
        summary.Text = message; providers.ItemsSource = null;
    }

    private void ClearMcpPreview(string message)
    {
        mcpRevision++;
        mcpPlan?.Plan.Dispose(); mcpPlan = null;
        mcpDetail.Text = message;
    }
    private void ShowSummary(CcSwitchMigrationSummary value)
    {
        providers.ItemsSource = value.Providers;
        summary.Text = $"提供商 {value.Providers.Length} · 可导入 {value.Providers.Count(item => item.Status == "可导入")} · 已导入 {value.Providers.Count(item => item.Status == "已导入")} · 仅归档/冲突 {value.Providers.Count(item => item.Status is "仅归档" or "冲突，仅归档")}\n技能记录 {value.Skills.Length}，可复制 {value.Skills.Count(item => item.FileCount > 0)}；文件 {value.ArchivedFileCount}（{value.ArchivedBytes:N0} 字节）；MCP {value.McpCount}；提示词投影 {value.PromptCount}\n配置表：{string.Join("、", value.TableCounts.Select(pair => pair.Key + "=" + pair.Value))}\n" + string.Join("\n", value.Notices);
    }
    private Button Button(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = label, MinHeight = 32, Margin = new(0, 0, 8, 8), Padding = new(12, 5, 12, 5) };
        AutomationProperties.SetName(button, label);
        button.Style = (Style)FindResource(primary ? "PrimaryButton" : "ChipButton");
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
        if (previewMcp is not null) previewMcp.IsEnabled = !busy && history.SelectedItem is CcSwitchMigrationReceipt { Phase: "Applied", Summary.McpCount: > 0 };
        if (applyMcp is not null) applyMcp.IsEnabled = !busy && mcpPlan is not null;
        if (restoreMcp is not null) restoreMcp.IsEnabled = !busy && history.SelectedItem is CcSwitchMigrationReceipt;
    }

    private static string Phase(string phase) => phase switch
    {
        "Prepared" => "迁移待核对", "Applied" => "已导入", "Restoring" => "恢复待完成", "Restored" => "已恢复", _ => phase
    };

    private static TextBox Details(string name, double height)
    {
        var box = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = height, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(box, name);
        return box;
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
