#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunMigrationUiChecksAsync(Action<string, bool> check, string folder, ApiHubSession session)
    {
        var admin = new ApiHubAdminWindow(this, session);
        try
        {
            admin.Show(); await Dispatcher.InvokeAsync(admin.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var shell = WorkbenchDescendants<WorkspaceShell>(admin).Single();
            check("MUI01 用户角色、下游令牌与审计导航可达", shell.PageCount == 3);
            check("MUI02 共享预算验收与账本核对可达", Has(admin, "验收迁移与共享预算") && Has(admin, "核对用户共享账本"));
            shell.NavigateTo("下游令牌"); admin.UpdateLayout();
            check("MUI03 令牌创建、限额、撤销和核对可达", new[] { "创建令牌", "编辑授权与限额", "撤销令牌", "核对未知账本" }.All(label => Has(admin, label)));
            admin.Width = 720; admin.UpdateLayout();
            CaptureQuickActions(admin, Path.Combine(folder, "gateway-token-management.png"));
        }
        finally { admin.Close(); }
        var newApi = new ApiHubNewApiMigrationWindow(this, session);
        try
        {
            newApi.Show(); await Dispatcher.InvokeAsync(newApi.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("MUI04 New API数据源和本机服务地址可配置", WorkbenchDescendants<TextBox>(newApi).Count(box => !box.IsReadOnly) == 2);
            check("MUI05 未预览时禁止 New API 导入", !WorkbenchDescendants<Button>(newApi).Single(button => Equals(button.Content, "导入当前工作区")).IsEnabled);
            CaptureQuickActions(newApi, Path.Combine(folder, "newapi-migration-preview.png"));
        }
        finally { newApi.Close(); }
        var cc = new CcSwitchMigrationWindow(this, session);
        try
        {
            cc.Show(); await Dispatcher.InvokeAsync(cc.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("MUI06 CC Switch预览、恢复与MCP应用入口可达", new[] { "读取迁移预览", "恢复所选迁移之前的配置", "预览 MCP 应用" }.All(label => Has(cc, label)));
            check("MUI07 未预览时禁止CC Switch导入", !WorkbenchDescendants<Button>(cc).Single(button => Equals(button.Content, "归档并导入")).IsEnabled);
            cc.Width = 720; cc.UpdateLayout();
            CaptureQuickActions(cc, Path.Combine(folder, "cc-switch-migration-narrow.png"));
        }
        finally { cc.Close(); }
        static bool Has(Window window, string label) => WorkbenchDescendants<Button>(window).Any(button => Equals(button.Content, label));
    }
}
#endif
