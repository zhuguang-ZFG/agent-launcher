#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunSecurityCenterUiChecksAsync(Action<string, bool> check, string folder)
    {
        if (!Store.Root.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Isolated security UI root required.");
        var window = new SecurityCenterWindow { Owner = this, Width = 1060, Height = 800 };
        try
        {
            window.Show(); await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            check("SCUI01 安全中心四页导航可达", window.Shell.PageTitles.SequenceEqual(new[] { "防护与扫描", "检测与隔离", "防火墙", "启动与系统" }));
            check("SCUI02 扫描与取消操作可达但未触发", new[] { "快速扫描", "扫描所选路径", "请求取消扫描" }.All(HasButton));
            await window.InitialRefresh.WaitAsync(TimeSpan.FromSeconds(65));
            check("SCUI03 等待真实只读查询完成并显示结果或明确错误", !window.IsBusy && window.StatusText.Length > 0 && !window.StatusText.Contains("正在等待", StringComparison.Ordinal));
            window.UpdateLayout(); Capture("security-overview-wide");
            window.Shell.NavigateTo("检测与隔离"); window.UpdateLayout();
            check("SCUI04 隔离查询与系统安全入口可达", HasButton("读取 Defender 隔离列表") && HasButton("打开 Windows 安全中心"));
            window.Shell.NavigateTo("防火墙"); window.UpdateLayout();
            check("SCUI05 防火墙预览确认与回滚入口可达", new[] { "预览开启防火墙", "预览新增规则", "预览删除所选规则", "确认执行预览", "回滚所选已执行记录" }.All(HasButton));
            check("SCUI06 没有预览时执行按钮不可用", WorkbenchDescendants<Button>(window).Single(button => Equals(button.Content, "确认执行预览")).IsEnabled == false);
            window.Width = 680; window.UpdateLayout();
            check("SCUI07 窄窗口使用紧凑导航及可滚动页面", window.Shell.IsCompactNavigation && window.Shell.SelectedContent is ScrollViewer && window.ActualWidth <= 700);
            Capture("security-firewall-narrow");
            window.Shell.NavigateTo("启动与系统"); window.UpdateLayout();
            check("SCUI08 启动项及任务管理器入口可达", new[] { "检查启动项", "打开启动应用设置", "打开任务管理器" }.All(HasButton));
        }
        finally
        {
            await window.InitialRefresh.WaitAsync(TimeSpan.FromSeconds(65));
            window.Close();
        }
        check("SCUI09 只读任务结束后安全窗口可关闭", !window.IsVisible);
        bool HasButton(string text) => WorkbenchDescendants<Button>(window).Any(button => Equals(button.Content, text));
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
