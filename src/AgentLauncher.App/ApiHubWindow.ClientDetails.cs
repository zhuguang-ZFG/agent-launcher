using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private sealed class ClientDetailView
    {
        internal readonly TextBlock Title = Text("选择一个配置", 15);
        internal readonly TextBox Path = DetailValue("客户端目标文件");
        internal readonly TextBlock Connection = Text("", 12);
        internal readonly TextBlock State = Text("尚未核对目标文件。", 13);
        internal readonly TextBlock Next = Text("添加配置后，先预览变更，再确认写入。", 12);
        internal long Generation;
    }

    private readonly ClientDetailView claudeDetails = new();
    private readonly ClientDetailView codexDetails = new();
    private readonly ClientDetailView multiDetails = new();

    private UIElement ClientWorkspace(ListView list, ClientDetailView detail, TextBlock lastAction,
        (string Label, Func<Task> Run)[] primary, (string Label, Func<Task> Run)[] secondary)
    {
        var page = Page();
        var toolbar = Actions(primary);
        var menu = new ContextMenu();
        var more = new Button { Content = "配置管理 ▾", ContextMenu = menu, MinHeight = 32, Margin = new(0, 0, 0, 4), Padding = new(10, 4, 10, 4) };
        foreach (var (label, run) in secondary)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await RunAsync(run); menu.Items.Add(item);
        }
        more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; };
        toolbar.Children.Add(more); DockTop(page, toolbar);
        var actionPanel = new Border { Padding = new(0, 8, 0, 0), BorderThickness = new(0, 1, 0, 0), Margin = new(0, 8, 0, 0) };
        actionPanel.SetResourceReference(Border.BorderBrushProperty, "Line");
        lastAction.Margin = new(0); lastAction.MaxHeight = 54; lastAction.TextTrimming = TextTrimming.CharacterEllipsis;
        lastAction.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = lastAction });
        actionPanel.Child = lastAction; DockPanel.SetDock(actionPanel, Dock.Bottom); page.Children.Add(actionPanel);
        var details = DetailPanel("当前配置", detail.Title, detail.State, detail.Path, detail.Connection, detail.Next);
        page.Children.Add(ListDetailWorkspace(Card(list, section: false, margin: new(0)), details));
        return page;
    }

    private void AttachClientDetailSelection()
    {
        clientProfiles.SelectionChanged += async (_, _) => await RefreshClientDetailsAsync("claude");
        codexProfiles.SelectionChanged += async (_, _) => await RefreshClientDetailsAsync("codex");
        multiClientProfiles.SelectionChanged += async (_, _) => await RefreshClientDetailsAsync("multi");
    }

    // Each refresh owns the selection and target it captured; an older disk read cannot replace newer details.
    private async Task RefreshClientDetailsAsync(string kind)
    {
        var view = kind == "claude" ? claudeDetails : kind == "codex" ? codexDetails : multiDetails;
        var generation = ++view.Generation;
        view.Title.Text = "选择一个配置"; view.Path.Text = ""; view.Connection.Text = "";
        view.State.Text = "尚未核对目标文件。"; view.Next.Text = "添加或选择配置，预览变更后确认写入。";
        Func<(string State, string Message, bool CanRestore)> inspect;
        try
        {
            if (kind == "claude")
            {
                if (clientProfiles.SelectedItem is not ClientProfileRow) return;
                var profile = SelectedClientProfile().Copy(); var configuration = ClientConfiguration();
                view.Title.Text = profile.Name; view.Path.Text = Path.Combine(clientTargetDirectory, "settings.json");
                view.Connection.Text = $"来源：{(profile.UseLocalGateway ? "本机聚合" : profile.BaseUrl)}\n模型：{profile.Model}\n认证：{profile.AuthMode}（密钥隐藏）";
                inspect = () => { var result = configuration.Inspect(); return (result.State, result.Message, result.CanRestore); };
            }
            else if (kind == "codex")
            {
                if (codexProfiles.SelectedItem is not CodexProfileRow) return;
                var profile = SelectedCodexProfile().Copy(); var configuration = CodexSettings();
                view.Title.Text = profile.Name; view.Path.Text = Path.Combine(codexHomeDirectory, profile.ProfileName + ".config.toml");
                view.Connection.Text = $"Profile：{profile.ProfileName}\n来源：{(profile.UseLocalGateway ? "本机聚合" : profile.BaseUrl)}\n模型：{profile.Model}\n密钥变量：{(profile.ApiKeyEnvironmentVariable.Length == 0 ? "未配置" : profile.ApiKeyEnvironmentVariable)}";
                inspect = () => { var result = configuration.Inspect(profile.ProfileName); return (result.State, result.Message, result.CanRestore); };
            }
            else
            {
                if (multiClientProfiles.SelectedItem is not MultiClientRow) return;
                var profile = SelectedMultiClientProfile().Copy(); var settings = MultiClientSettings();
                view.Title.Text = profile.Name; view.Path.Text = settings.ResolveTargetPath(profile);
                view.Connection.Text = $"客户端：{profile.ClientKind}\n来源：{(profile.UseLocalGateway ? "本机聚合" : profile.BaseUrl)}\n模型：{profile.Model}\n认证：{profile.AuthMode}（密钥隐藏）";
                inspect = () => { var result = settings.Inspect(profile.ClientKind, profile.CustomConfigPath); return (result.State, result.Message, result.CanRestore); };
            }
            view.State.Text = "正在核对目标文件…";
            var state = await Task.Run(inspect);
            if (view.Generation != generation) return;
            view.State.Text = $"目标文件 · {ConfigurationStateLabel(state.State, state.CanRestore)}\n{state.Message}";
            view.Next.Text = state.State == "Blocked" || (state.State is "Applied" or "Prepared" or "Restoring") && !state.CanRestore
                ? "先处理文件或恢复记录冲突，再重新检查；当前文件已保留。"
                : state.CanRestore ? "可以恢复本程序接管前的状态。此处核对文件与备份，不代表当前模板已生效；切换配置请重新预览。"
                : "下一步：预览应用 → 核对目标与变更 → 确认写入。项目绑定在下次启动时生效。";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (view.Generation != generation) return;
            view.State.Text = "未能核对目标文件。";
            view.Next.Text = "请检查所选配置及目标目录，再点击检查状态。";
        }
    }

    private static string ConfigurationStateLabel(string state, bool canRestore) => state switch
    {
        "None" => "尚未接管",
        "Restored" => "已恢复",
        "Applied" when canRestore => "已接管，可恢复",
        "Prepared" when canRestore => "应用中断，可恢复",
        "Restoring" when canRestore => "恢复中断，可继续",
        _ => "需要核对"
    };
}
