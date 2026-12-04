#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunProxyCenterUiChecksAsync(Action<string, bool> check, string folder)
    {
        if (!Store.Root.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Isolated UI root required.");
        var window = new ProxyCenterWindow(this) { Width = 1100, Height = 780 };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show(); window.UpdateLayout();
            check("PCUI01 代理中心六页导航可达", window.Shell.PageCount == 6);
            var subscriptionSection = WorkbenchDescendants<Expander>(window).Single(e => Equals(e.Header, "添加订阅与名称"));
            subscriptionSection.IsExpanded = true; window.UpdateLayout();
            check("PCUI02 订阅链接使用密码输入", WorkbenchDescendants<PasswordBox>(window).Any(p => AutomationProperties.GetName(p) == "订阅链接"));
            subscriptionSection.IsExpanded = false; window.UpdateLayout();
            check("PCUI03 启动停止与热切换操作可达", new[] { "验证并启动", "停止并恢复代理", "使用所选配置" }.All(HasButton));
            check("PCUI11 空配置有明确导入指引且启动节点操作在首屏", WorkbenchDescendants<TextBlock>(window).Any(t => t.Text.Contains("还没有代理配置", StringComparison.Ordinal)) && HasButton("选择节点") && HasButton("从 Clash Verge 迁移"));
            Capture("proxy-profiles-wide");
            window.Shell.NavigateTo("节点与模式"); window.UpdateLayout();
            check("PCUI04 节点切换与两类延迟测试可达", new[] { "切换节点", "测试所选节点", "测试整组" }.All(HasButton));
            window.Shell.NavigateTo("连接"); window.UpdateLayout(); check("PCUI05 单连接与全部连接关闭可达", HasButton("关闭所选连接") && HasButton("关闭全部连接"));
            window.Shell.NavigateTo("规则与供应商"); window.UpdateLayout(); check("PCUI06 供应商更新与规则查看可达", HasButton("更新所选供应商") && HasButton("查看规则"));
            window.Shell.NavigateTo("DNS"); window.UpdateLayout(); check("PCUI07 DNS查询与两种缓存清理可达", new[] { "查询 DNS", "清理 DNS 缓存", "清理 Fake-IP 缓存" }.All(HasButton));
            window.Shell.NavigateTo("日志与迁移"); window.Width = 680; window.UpdateLayout();
            check("PCUI08 真实Verge批量迁移与还原入口可达", HasButton("迁移全部 Verge 订阅与归档") && HasButton("还原导入前配置"));
            check("PCUI09 窄窗口切换紧凑导航且可滚动", window.Shell.IsCompactNavigation && window.Shell.SelectedContent is ScrollViewer);
            Capture("proxy-migration-narrow");
        }
        finally { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        check("PCUI10 空闲代理中心异步关闭完成", !window.IsVisible);
        bool HasButton(string text) => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text));
        void Capture(string name)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(folder); using var file = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(file);
        }
    }
}
#endif
