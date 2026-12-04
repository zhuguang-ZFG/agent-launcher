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
    private async Task RunWorkbenchCenterUiChecksAsync(Action<string, bool> check, string folder)
    {
        if (!Store.Root.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Isolated UI root required");
        Directory.CreateDirectory(folder);
        void Progress(string stage) => Store.Save(Path.Combine(folder, "workbench-ui-progress.json"), new { Stage = stage, AtUtc = DateTimeOffset.UtcNow });
        var reportCheck = check;
        check = (name, passed) => { Progress(name + (passed ? " PASS" : " FAIL")); reportCheck(name, passed); };
        Progress("construct workbench");
        var previousTheme = config.Theme;
        var window = new WorkbenchCenterWindow(this) { Width = 1100, Height = 760 };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.CloseFailedForChecks = error => closed.TrySetException(error);
        try
        {
            check("WCUI01 工具箱构造不初始化学习库", !File.Exists(LearningDeckStore.DefaultStorePath()));
            window.NavigateTo("串口与烧录"); window.Show(); window.UpdateLayout();
            check("WCUI02 九个工具页面保留且宽窗口使用侧栏", window.Shell.PageCount == 9 && !window.Shell.IsCompactNavigation);
            var inputs = WorkbenchDescendants<TextBox>(window).Select(AutomationProperties.GetName).ToArray();
            check("WCUI03 烧录具备项目工具芯片固件必填表单", new[] { "烧录项目目录", "烧录芯片型号", "烧录工具路径", "固件路径", "固件基地址" }.All(inputs.Contains));
            check("WCUI04 硬件执行按钮要求确认且有取消", WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "确认并烧录")) && WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "取消烧录")));
            void Capture(string name)
            {
                window.UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(window);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                Directory.CreateDirectory(folder); using var file = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(file);
            }
            config.Theme = "light"; ApplyTheme(); Capture("workbench-light-wide");
            config.Theme = "dark"; ApplyTheme(); Capture("workbench-dark-wide");
            window.Width = 660; window.Height = 700; window.UpdateLayout();
            check("WCUI05 窄窗口使用顶部选择器且表单可滚动", window.Shell.IsCompactNavigation && window.Shell.SelectedContent is ScrollViewer { VerticalScrollBarVisibility: ScrollBarVisibility.Auto });
            Capture("workbench-dark-narrow");
            window.NavigateTo("学习"); window.UpdateLayout();
            check("WCUI06 学习模型地址密钥和发送操作可达", WorkbenchDescendants<PasswordBox>(window).Any(b => AutomationProperties.GetName(b) == "学习模型 API Key")
                && WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "发送给模型")));
            check("WCUI07 浏览学习页不写磁盘样本", !File.Exists(LearningDeckStore.DefaultStorePath()));
            var learningTabs = WorkbenchDescendants<TabControl>(window).Single(); learningTabs.SelectedIndex = 1; window.UpdateLayout();
            check("WCUI08 复习库可编辑和导入导出", new[] { "编辑当前卡", "导入学习库", "导出学习库" }.All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
            learningTabs.SelectedIndex = 2; window.UpdateLayout();
            check("WCUI09 路线章节可编辑删除和写笔记", new[] { "编辑路线", "删除路线", "编辑章节笔记" }.All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
            window.NavigateTo("电路图"); config.Theme = "light"; ApplyTheme(); window.UpdateLayout();
            check("WCUI10 电路图具有可执行网表出口和导出步骤", WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "导出 KiCad 网表")) && WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "KiCad 导出步骤")));
            Capture("workbench-light-narrow");
            Progress("navigate proxy"); window.NavigateTo("代理"); window.UpdateLayout();
            check("WCUI11 代理页提供统一代理中心入口与只读摘要", WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "打开代理中心"))
                && WorkbenchDescendants<TextBlock>(window).Any(b => AutomationProperties.GetName(b) == "代理配置只读摘要"));
            check("WCUI12 代理页不保留绕过验证的旧控制", !WorkbenchDescendants<TextBox>(window.Shell.SelectedContent!).Any()
                && !WorkbenchDescendants<PasswordBox>(window.Shell.SelectedContent!).Any()
                && WorkbenchDescendants<Button>(window.Shell.SelectedContent!).Select(b => b.Content as string).Order().SequenceEqual(new[] { "刷新摘要", "打开代理中心" }.Order()));
            Progress("navigate developer tools"); window.NavigateTo("开发工具"); window.UpdateLayout();
            WorkbenchDescendants<TabControl>(window).Single().SelectedIndex = 2; window.UpdateLayout();
            check("WCUI13 胶囊日志接力与发送入口可达", new[] { "选择日志文件", "取当前串口日志", "预览上下文胶囊", "预览 Builder → Reviewer 接力", "复制预览", "保存预览", "粘贴到活跃 Agent" }
                .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Store.Save(Path.Combine(folder, "workbench-ui-error.json"), new { Error = error.ToString(), AtUtc = DateTimeOffset.UtcNow }); throw;
        }
        finally
        {
            try
            {
                Progress("close workbench"); window.Close(); Progress("workbench close returned; waiting for Closed");
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                check("WCUI14 空闲工具箱异步完成关闭且无重入错误", !window.IsVisible && !OwnedWindows.Cast<Window>().Contains(window));
                Progress("workbench checks complete");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Store.Save(Path.Combine(folder, "workbench-ui-error.json"), new { Error = error.ToString(), AtUtc = DateTimeOffset.UtcNow }); throw;
            }
            finally { config.Theme = previousTheme; ApplyTheme(); }
        }
    }

    private static IEnumerable<T> WorkbenchDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var descendant in WorkbenchDescendants<T>(VisualTreeHelper.GetChild(root, index))) yield return descendant;
    }
}
#endif
