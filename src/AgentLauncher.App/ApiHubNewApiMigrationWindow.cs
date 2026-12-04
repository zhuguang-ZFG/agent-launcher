using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed class ApiHubNewApiMigrationWindow : Window
{
    private readonly ApiHubSession session;
    private readonly TextBox source = new() { MinWidth = 300, Margin = new(0, 4, 0, 12) };
    private readonly TextBox endpoint = new() { Text = "http://127.0.0.1:3002", Margin = new(0, 4, 0, 12) };
    private readonly TextBox result = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 200 };
    private readonly Button import = new() { Content = "导入当前工作区", IsEnabled = false, Margin = new(0, 0, 8, 8), Padding = new(12, 7, 12, 7) };
    private string? previewSource;
    private decimal quotaPerUnit;
    private bool busy;
    private int previewEpoch;

    internal ApiHubNewApiMigrationWindow(Window owner, ApiHubSession session)
    {
        this.session = session; Owner = owner; Title = "迁移本机 New API 配置"; Width = 940; Height = 740; MinWidth = 660; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Surface"); SetResourceReference(ForegroundProperty, "Ink");
        source.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".new-api-local", "new-api.db");
        AutomationProperties.SetName(source, "原 New API 数据库"); AutomationProperties.SetName(endpoint, "原 New API 本机地址");
        var root = new DockPanel { Margin = new(20) }; var form = new StackPanel(); DockPanel.SetDock(form, Dock.Top); root.Children.Add(form);
        form.Children.Add(new TextBlock { Text = "只读读取原服务，先预览，再导入", FontSize = 22, Margin = new(0, 0, 0, 12) });
        form.Children.Add(new TextBlock { Text = "渠道、令牌及其他配置会写入当前 Windows 用户可解密的归档。支持的渠道和授权导入本工作区，历史日志保留在原数据库。导入前请停止本机网关。", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12) });
        form.Children.Add(new TextBlock { Text = "原数据库文件" }); form.Children.Add(source);
        var browse = new Button { Content = "选择数据库", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 12), Padding = new(12, 6, 12, 6) };
        browse.Click += (_, _) => { if (busy) return; var dialog = new OpenFileDialog { Filter = "SQLite 数据库|*.db;*.sqlite;*.sqlite3|所有文件|*.*", CheckFileExists = true }; if (dialog.ShowDialog(this) == true) source.Text = dialog.FileName; }; form.Children.Add(browse);
        form.Children.Add(new TextBlock { Text = "原服务地址（仅本机；读取版本和额度单位）" }); form.Children.Add(endpoint);
        var actions = new WrapPanel(); form.Children.Add(actions);
        var preview = new Button { Content = "只读预览", Margin = new(0, 0, 8, 8), Padding = new(12, 7, 12, 7) };
        preview.Click += async (_, _) => await GuardAsync(PreviewAsync); actions.Children.Add(preview);
        import.Click += async (_, _) => await GuardAsync(ImportAsync); actions.Children.Add(import);
        var acceptance = new Button { Content = "用户与共享预算验收", Margin = new(0, 0, 8, 8), Padding = new(12, 7, 12, 7) };
        acceptance.Click += (_, _) => { if (!busy) new ApiHubAdminWindow(this, session).Show(); }; actions.Children.Add(acceptance);
        var restore = new Button { Content = "恢复迁移前配置", Margin = new(0, 0, 8, 8), Padding = new(12, 7, 12, 7) };
        restore.Click += async (_, _) => await GuardAsync(RestoreAsync); actions.Children.Add(restore);
        source.TextChanged += (_, _) => { previewEpoch++; previewSource = null; import.IsEnabled = false; };
        endpoint.TextChanged += (_, _) => { previewEpoch++; previewSource = null; import.IsEnabled = false; };
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        result.Text = "预览只显示数量、类型和迁移边界，不显示密钥。"; root.Children.Add(result); Content = root;
    }

    private async Task PreviewAsync()
    {
        import.IsEnabled = false; previewSource = null;
        var epoch = previewEpoch;
        var database = Path.GetFullPath(source.Text.Trim());
        if (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            throw new InvalidDataException("请输入仅含本机地址和端口的 HTTP(S) 地址。");
        var tables = await Task.Run(() => WindowsSqlite.ReadTables(database, ["channels", "tokens", "users", "options", "abilities"]));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
        var bytes = await client.GetByteArrayAsync(new Uri(uri, "/api/status"));
        using var document = JsonDocument.Parse(bytes);
        var data = document.RootElement.GetProperty("data");
        quotaPerUnit = data.GetProperty("quota_per_unit").GetDecimal();
        if (quotaPerUnit <= 0) throw new InvalidDataException("原服务额度换算单位无效。");
        var enabled = tables["channels"].Count(row => row.GetProperty("status").GetInt32() == 1);
        var types = string.Join("、", tables["channels"].GroupBy(row => row.GetProperty("type").GetInt32()).Select(group => $"类型 {group.Key}: {group.Count()}"));
        var version = data.TryGetProperty("version", out var value) ? value.GetString() : "未提供";
        if (epoch != previewEpoch) { result.Text = "来源已变化，请重新预览。"; return; }
        result.Text = $"原服务版本：{version}\n额度单位：{quotaPerUnit.ToString(CultureInfo.InvariantCulture)} / USD\n渠道：{tables["channels"].Length}（启用 {enabled}）\n{types}\n用户：{tables["users"].Length}；令牌：{tables["tokens"].Length}；选项：{tables["options"].Length}；能力记录：{tables["abilities"].Length}\n\n导入会保留原始配置加密归档。动态覆盖、特殊协议或其他不支持的配置将列出并保持禁用。导入令牌保留原密钥及分组边界，旧共享入口会关闭。迁移历史计费不会自动变成本机消费；须在「用户与共享预算验收」填写有界共享预算并核实模型价格后，才允许新推理。";
        previewSource = database; import.IsEnabled = true;
    }
    private async Task ImportAsync()
    {
        var database = previewSource ?? throw new InvalidOperationException("请先完成只读预览。");
        import.IsEnabled = false;
        var report = await session.ApplyMigrationAsync(store => ApiHubAdminMigration.Import(database, Path.GetDirectoryName(store.ProfilesDirectory)!, quotaPerUnit));
        result.Text = $"已导入渠道路由 {report.ImportedUpstreams}（启用 {report.EnabledUpstreams}），用户 {report.ImportedUsers}，令牌 {report.ImportedTokens}。\n加密归档：{report.ArchivePath}\n归档配置表：{report.ArchivedTables.Count}\n\n下一步：打开「用户与共享预算验收」，选中迁入用户、填写共享预算并确认本机计费。原先停用、过期或撤销的令牌仍然不可用；授权规则待核对的令牌继续阻止推理。\n\n迁移明细：\n" + string.Join("\n", report.Issues.Select(issue => $"{issue.Entity} #{issue.SourceId} · {issue.Code}"));
    }
    private async Task GuardAsync(Func<Task> action)
    {
        if (busy) return; busy = true; source.IsEnabled = false; endpoint.IsEnabled = false;
        try { await action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { result.Text = "操作未完成：" + error.Message; }
        finally { busy = false; source.IsEnabled = true; endpoint.IsEnabled = true; }
    }
    private async Task RestoreAsync()
    {
        var dialog = new OpenFileDialog { Filter = "New API 加密配置归档|configuration.aes.json", CheckFileExists = true,
            InitialDirectory = Path.Combine(Path.GetDirectoryName(session.Store.ProfilesDirectory)!, "new-api-migrations") };
        if (dialog.ShowDialog(this) != true) return;
        var archive = dialog.FileName;
        await session.ApplyMigrationAsync(store => ApiHubAdminMigration.Restore(Path.GetDirectoryName(store.ProfilesDirectory)!, archive));
        previewSource = null; import.IsEnabled = false;
        result.Text = "已恢复此次迁移前的网关和授权文件。恢复只在目标仍与迁移结果一致时执行；原数据库、配置归档和消费账本保留。";
    }
}
