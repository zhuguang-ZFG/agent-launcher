#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentLauncher.Core;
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
            void Capture(string name, Window? target = null)
            {
                target ??= window; target.UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(target);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(target.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(target.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(target); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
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
            var devTabs = WorkbenchDescendants<TabControl>(window).Single();
            var devHeaders = devTabs.Items.OfType<TabItem>().Select(t => t.Header?.ToString() ?? "").ToArray();
            check("WCUI19 开发工具包含全部三个子标签",
                devTabs.Items.Count == 3
                && devHeaders.SequenceEqual(["端口与环境体检", "文本 / JSON / JWT / 正则", "工程上下文与快传"]));
            devTabs.SelectedIndex = 0; window.UpdateLayout();
            check("WCUI19 开发工具子标签0端口与环境体检控件可达",
                new[] { "运行环境体检 (Doctor)", "扫描监听端口", "按端口终止进程", "代理内核探测与调度看板" }
                    .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
            devTabs.SelectedIndex = 1; window.UpdateLayout();
            var codecInput = WorkbenchDescendants<TextBox>(window).Single(b => AutomationProperties.GetName(b) == "编码与时间戳转换输入");
            var codecOutput = WorkbenchDescendants<TextBox>(window).Single(b => AutomationProperties.GetName(b) == "工具箱诊断与编码结果");
            codecInput.Text = "{\"b\":2,\"a\":1}";
            var formatJsonBtn = WorkbenchDescendants<Button>(window).Single(b => Equals(b.Content, "格式化 JSON"));
            formatJsonBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var formattedOk = codecOutput.Text.Contains("\"b\": 2", StringComparison.Ordinal) && codecOutput.Text.Contains('\n');
            codecInput.Text = "hello";
            var shaBtn = WorkbenchDescendants<Button>(window).Single(b => Equals(b.Content, "计算 SHA256"));
            shaBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var shaOk = codecOutput.Text.Contains("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", StringComparison.Ordinal);
            check("WCUI19 开发工具子标签1离线JSON与SHA256转换正确", formattedOk && shaOk);
            devTabs.SelectedIndex = 2; window.UpdateLayout();
            check("WCUI13 胶囊日志接力与发送入口可达", new[] { "选择日志文件", "取当前串口日志", "预览上下文胶囊", "预览 Builder → Reviewer 接力", "复制预览", "保存预览", "粘贴到活跃 Agent" }
                .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));

            Progress("navigate agent configs"); window.NavigateTo("Agent 配置"); window.UpdateLayout();
            check("WCUI15 Agent 配置页标题与刷新按钮可达",
                WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, "重新扫描全部 Agent 配置"))
                && WorkbenchDescendants<TextBlock>(window).Any(t => t.Text.Contains("实时解析本机 Claude Code", StringComparison.Ordinal)));

            Progress("navigate github"); window.NavigateTo("GitHub 账号"); window.UpdateLayout();
            check("WCUI16 GitHub 账号页输入与按钮可达",
                WorkbenchDescendants<TextBox>(window).Any(b => AutomationProperties.GetName(b) == "GitHub 账号别名")
                && WorkbenchDescendants<PasswordBox>(window).Any(b => AutomationProperties.GetName(b) == "GitHub PAT Token")
                && WorkbenchDescendants<TextBox>(window).Any(b => AutomationProperties.GetName(b) == "筛选 GitHub 仓库")
                && new[] { "验证并添加 GitHub 账号", "刷新 Git 身份", "拉取 / 刷新仓库列表" }
                    .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));

            Progress("navigate security"); window.NavigateTo("安全"); window.UpdateLayout();
            check("WCUI17 安全页进程与启动项监控控件可达",
                WorkbenchDescendants<TextBox>(window).Any(b => AutomationProperties.GetName(b) == "搜索进程")
                && WorkbenchDescendants<ListView>(window).Any(lv => AutomationProperties.GetName(lv) == "开机启动项列表")
                && WorkbenchDescendants<ListView>(window).Any(lv => AutomationProperties.GetName(lv) == "高占用与可疑进程列表")
                && new[] { "全面安全体检", "刷新启动项", "禁用所选启动项", "恢复已禁用启动项" }
                    .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
            window.SetSecuritySummaryForChecks!(new(null, true, false, 0, []), new(25, 12000, 16000, [], 0, []));
            window.UpdateLayout();
            var protectionLabels = WorkbenchDescendants<TextBlock>(window).Select(block => block.Text).ToArray();
            check("WCUI25 防火墙未知状态不会显示为全开防护", protectionLabels.Any(text => text.Contains("域:未能读取", StringComparison.Ordinal))
                && protectionLabels.Contains("未能读取全部状态") && !protectionLabels.Contains("全开防护"));

            var cleanerAuditCalls = 0;
            window.CleanerAuditForChecks = () => { cleanerAuditCalls++; return new(25, 12000, 16000, [], 0, []); };
            Progress("navigate cleaner"); window.NavigateTo("环境清理"); window.UpdateLayout();
            check("WCUI18 环境清理页筛选列表与扫描操作可达",
                WorkbenchDescendants<ComboBox>(window).Any(cb => AutomationProperties.GetName(cb) == "筛选清理类别")
                && WorkbenchDescendants<ListBox>(window).Any(lb => AutomationProperties.GetName(lb) == "深度清理候选项列表")
                && new[] { "深度垃圾扫描", "预演清理 (DryRun)", "一键安全清理" }
                    .All(text => WorkbenchDescendants<Button>(window).Any(b => Equals(b.Content, text))));
            var cleanerFilter = WorkbenchDescendants<ComboBox>(window).Single(cb => AutomationProperties.GetName(cb) == "筛选清理类别");
            var cleanerList = WorkbenchDescendants<ListBox>(window).Single(lb => AutomationProperties.GetName(lb) == "深度清理候选项列表");
            var scanRoot = Path.Combine(Store.Root, "cleaner-ui-fixture");
            var safeTemp = new DeepCleanCandidate("temp", DeepCleanCategory.SystemTemp, "临时文件", Path.Combine(scanRoot, "temporary.tmp"), 1024, 1, DateTimeOffset.UtcNow);
            var installer = new DeepCleanCandidate("installer", DeepCleanCategory.LargeInstallers, "安装包", Path.Combine(scanRoot, "keep-installer.zip"), 1024, 1, DateTimeOffset.UtcNow, Selected: false);
            var update = new DeepCleanCandidate("update", DeepCleanCategory.WindowsUpdateCache, "更新缓存", Path.Combine(scanRoot, "keep-update.cab"), 1024, 1, DateTimeOffset.UtcNow, Selected: false);
            var devCache = new DeepCleanCandidate("dev", DeepCleanCategory.DevPackageCache, "离线构建缓存", Path.Combine(scanRoot, "keep-packages"), 1024, 1, DateTimeOffset.UtcNow, Selected: false);
            window.SetCleanerCandidatesForChecks!([safeTemp, installer, update, devCache]);
            void FilterCleaner(string tag)
            {
                cleanerFilter.SelectedItem = cleanerFilter.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, tag));
                window.UpdateLayout();
            }
            void ClickCleaner(string label) => WorkbenchDescendants<Button>(window).Single(button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FilterCleaner(nameof(DeepCleanCategory.LargeInstallers));
            ClickCleaner("全选默认安全项");
            check("WCUI20 安装包分类全选保持默认未选且不更改隐藏项", !installer.Selected && !update.Selected && !devCache.Selected && safeTemp.Selected
                && cleanerList.Items.OfType<CheckBox>().All(box => box.IsChecked == false));
            safeTemp.Selected = true; update.Selected = true; devCache.Selected = true;
            FilterCleaner("sys");
            ClickCleaner("全不选");
            check("WCUI21 分类视图全不选清空全部扫描项", new[] { safeTemp, installer, update, devCache }.All(item => !item.Selected)
                && cleanerList.Items.OfType<CheckBox>().All(box => box.IsChecked == false));
            FilterCleaner(nameof(DeepCleanCategory.DevPackageCache));
            ClickCleaner("全选默认安全项");
            check("WCUI22 开发缓存默认未选不能被安全全选重新选中", !devCache.Selected && !safeTemp.Selected && !installer.Selected && !update.Selected);
            safeTemp.Selected = true; installer.Selected = true;
            window.SetCleanerCandidatesForChecks!([safeTemp, installer, update, devCache]);
            Directory.CreateDirectory(scanRoot);
            File.WriteAllText(safeTemp.Path, "keep temporary fixture"); File.WriteAllText(installer.Path, "keep installer fixture");
            var confirmedPaths = false; var explicitOptionalConfirmation = false;
            window.CleanerConfirmationOpenedForChecks = dialog =>
            {
                try
                {
                    dialog.UpdateLayout();
                    var paths = WorkbenchDescendants<TextBox>(dialog).Single(box => AutomationProperties.GetName(box) == "待删除的完整路径");
                    var confirm = WorkbenchDescendants<Button>(dialog).Single(button => Equals(button.Content, "确认删除所列路径"));
                    var acknowledgment = WorkbenchDescendants<CheckBox>(dialog).Single(box => AutomationProperties.GetName(box) == "确认删除默认未勾选项");
                    confirmedPaths = paths.IsReadOnly && paths.VerticalScrollBarVisibility == ScrollBarVisibility.Auto
                        && paths.Text.Contains(safeTemp.Path, StringComparison.Ordinal) && paths.Text.Contains(installer.Path, StringComparison.Ordinal)
                        && !paths.Text.Contains(update.Path, StringComparison.Ordinal) && !paths.Text.Contains(devCache.Path, StringComparison.Ordinal);
                    explicitOptionalConfirmation = acknowledgment.IsVisible && acknowledgment.IsChecked == false && !confirm.IsEnabled;
                    acknowledgment.IsChecked = true; explicitOptionalConfirmation &= confirm.IsEnabled;
                    acknowledgment.IsChecked = false; explicitOptionalConfirmation &= !confirm.IsEnabled;
                    Capture("cleaner-path-confirmation", dialog);
                }
                finally { dialog.DialogResult = false; }
            };
            ClickCleaner("一键安全清理");
            window.CleanerConfirmationOpenedForChecks = null;
            check("WCUI23 清理确认列出全部所选路径且取消不删除", confirmedPaths && File.Exists(safeTemp.Path) && File.Exists(installer.Path));
            check("WCUI24 默认未勾选项要求单独确认才能删除", explicitOptionalConfirmation);
            check("WCUI26 浏览筛选与勾选不触发系统体检", cleanerAuditCalls == 0);

            async Task WaitCleanerAsync(string label)
            {
                var button = WorkbenchDescendants<Button>(window).Single(item => Equals(item.Content, label));
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!button.IsEnabled && DateTime.UtcNow < deadline) await Task.Delay(20);
                window.UpdateLayout();
                if (!button.IsEnabled) throw new TimeoutException("Cleaner operation did not complete: " + label);
            }
            File.SetLastWriteTimeUtc(safeTemp.Path, DateTime.UtcNow.AddDays(-20));
            window.CleanerScanForChecks = () => SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
            {
                TempRoots = [scanRoot], CrashDumpRoots = [], WindowsUpdateRoots = [], ThumbnailCacheRoots = [],
                DevCacheRoots = [], BrowserCacheRoots = [], LargeFileRoots = [], EmptyDirRoots = [], MinAgeDays = 7
            });
            FilterCleaner("all"); ClickCleaner("深度垃圾扫描"); await WaitCleanerAsync("深度垃圾扫描");
            ClickCleaner("预演清理 (DryRun)"); await WaitCleanerAsync("深度垃圾扫描");
            var cleanerReport = WorkbenchDescendants<TextBox>(window).Single(box => AutomationProperties.GetName(box) == "环境清理与安全体检结果");
            var previewReport = cleanerReport.Text;
            check("WCUI27 预演显示逐路径结果且不删除文件", previewReport.Contains("[预演通过]", StringComparison.Ordinal)
                && previewReport.Contains(safeTemp.Path, StringComparison.Ordinal) && File.Exists(safeTemp.Path));
            ClickCleaner("深度垃圾扫描"); await WaitCleanerAsync("深度垃圾扫描");
            check("WCUI28 重新扫描保留上一轮路径报告", cleanerReport.Text == previewReport);
            ClickCleaner("安全体检与内存评估"); await WaitCleanerAsync("深度垃圾扫描");
            var currentBox = cleanerList.Items.OfType<CheckBox>().Single(); currentBox.IsChecked = false; currentBox.IsChecked = true;
            check("WCUI29 显式体检完成后勾选继续使用既有报告", cleanerAuditCalls == 1 && cleanerReport.Text == previewReport);
            window.CleanerConfirmationOpenedForChecks = dialog => dialog.DialogResult = true;
            ClickCleaner("一键安全清理"); await WaitCleanerAsync("深度垃圾扫描");
            window.CleanerConfirmationOpenedForChecks = null;
            check("WCUI30 清理结果按路径保留且再次执行前要求重扫", !File.Exists(safeTemp.Path)
                && cleanerReport.Text.Contains("[完成]", StringComparison.Ordinal) && cleanerReport.Text.Contains(safeTemp.Path, StringComparison.Ordinal)
                && !WorkbenchDescendants<Button>(window).Single(button => Equals(button.Content, "一键安全清理")).IsEnabled
                && !WorkbenchDescendants<Button>(window).Single(button => Equals(button.Content, "预演清理 (DryRun)")).IsEnabled);
            var completedReport = cleanerReport.Text;
            ClickCleaner("深度垃圾扫描"); await WaitCleanerAsync("深度垃圾扫描");
            check("WCUI31 空结果重扫不覆盖上一轮完成报告", cleanerList.Items.Count == 0 && cleanerReport.Text == completedReport);
            window.SetCleanerCandidatesForChecks!([safeTemp, installer, update, devCache]);
            var cleanerScroll = WorkbenchDescendants<ScrollViewer>(window).Single(view => AutomationProperties.GetName(view) == "环境清理页面滚动区");
            var reportSection = WorkbenchDescendants<Expander>(window).Single(section => AutomationProperties.GetName(section) == "最近清理报告展开区");
            var auditSection = WorkbenchDescendants<Expander>(window).Single(section => AutomationProperties.GetName(section) == "清理页体检展开区");
            var detailsSection = WorkbenchDescendants<Expander>(window).Single(section => AutomationProperties.GetName(section) == "清理项详情展开区");
            async Task<bool> CleanerControlReachableAsync(FrameworkElement control)
            {
                control.BringIntoView();
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                window.UpdateLayout();
                if (!control.IsVisible || control.ActualWidth < 1 || control.ActualHeight < 1) return false;
                var center = control.TranslatePoint(new Point(Math.Min(12, control.ActualWidth / 2), control.ActualHeight / 2), cleanerScroll);
                if (center.X < 0 || center.Y < 0 || center.X >= cleanerScroll.ActualWidth || center.Y >= cleanerScroll.ActualHeight) return false;
                var hit = cleanerScroll.InputHitTest(center) as DependencyObject;
                while (hit is not null && hit != control)
                    hit = hit is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit);
                return hit == control;
            }
            window.Width = 1100; window.Height = 760; config.Theme = "dark"; ApplyTheme(); window.UpdateLayout();
            reportSection.IsExpanded = true; auditSection.IsExpanded = true; detailsSection.IsExpanded = true; window.UpdateLayout();
            check("WCUI32 宽窗展开全部报告保留候选列表实际高度", cleanerList.ActualHeight >= 180 && cleanerList.ActualHeight <= 420
                && await CleanerControlReachableAsync(cleanerList.Items.OfType<CheckBox>().First()));
            cleanerScroll.ScrollToHome(); window.UpdateLayout(); Capture("cleaner-workspace-dark-wide");
            config.Theme = "light"; ApplyTheme(); window.UpdateLayout(); Capture("cleaner-workspace-light-wide");
            foreach (var height in new[] { 620, 500 })
            {
                window.Width = 660; window.Height = height; window.UpdateLayout();
                reportSection.IsExpanded = true; auditSection.IsExpanded = true; detailsSection.IsExpanded = true; window.UpdateLayout();
                var lastCandidate = cleanerList.Items.OfType<CheckBox>().Last();
                cleanerList.ScrollIntoView(lastCandidate);
                var candidateReachable = await CleanerControlReachableAsync(lastCandidate);
                var originalSelection = lastCandidate.IsChecked;
                lastCandidate.IsChecked = originalSelection != true;
                var selectionChanged = devCache.Selected == (originalSelection != true);
                lastCandidate.IsChecked = originalSelection;
                check($"WCUI33 {height}高窄窗报告展开后候选列表仍可见且勾选可用", cleanerList.ActualHeight >= 180 && cleanerList.ActualHeight <= 420
                    && cleanerScroll.ScrollableHeight > 0 && candidateReachable && selectionChanged);
                var pathDetail = WorkbenchDescendants<TextBox>(window).Single(box => AutomationProperties.GetName(box) == "清理候选项完整路径");
                check($"WCUI34 {height}高窄窗完整路径与清理操作可滚动到达", await CleanerControlReachableAsync(pathDetail)
                    && pathDetail.Text == devCache.Path && await CleanerControlReachableAsync(WorkbenchDescendants<Button>(window).Single(button => Equals(button.Content, "一键安全清理"))));
                check($"WCUI35 {height}高窄窗完整报告可滚动查看且不丢失内容", await CleanerControlReachableAsync(cleanerReport)
                    && cleanerReport.Text == completedReport && cleanerReport.ActualHeight >= 76 && cleanerReport.ActualHeight <= 164
                    && reportSection.IsExpanded && auditSection.IsExpanded);
                Capture($"cleaner-workspace-light-narrow-{height}-report");
                cleanerScroll.ScrollToHome(); window.UpdateLayout();
                Capture(height == 620 ? "cleaner-workspace-light-narrow" : "cleaner-workspace-light-min-height");
            }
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
