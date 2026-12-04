using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class WorkbenchCenterWindow
{
#if INTEGRATION_TESTS
    internal Func<DeepCleanScanResult>? CleanerScanForChecks { get; set; }
#endif

    private static string CleanerCategoryText(DeepCleanCategory category) => category switch
    {
        DeepCleanCategory.SystemTemp => "系统临时",
        DeepCleanCategory.CrashDumpsAndWer => "崩溃转储",
        DeepCleanCategory.WindowsUpdateCache => "Windows 更新",
        DeepCleanCategory.ThumbnailCache => "缩略图",
        DeepCleanCategory.DevPackageCache => "开发包缓存",
        DeepCleanCategory.BrowserCache => "浏览器缓存",
        DeepCleanCategory.LargeInstallers => "大安装包",
        DeepCleanCategory.EmptyDirectories => "空目录",
        _ => category.ToString()
    };

    private static string CleanerStatusText(DeepCleanItemStatus status) => status switch
    {
        DeepCleanItemStatus.Completed => "完成",
        DeepCleanItemStatus.Previewed => "预演通过",
        DeepCleanItemStatus.PreviewPartial => "部分预演",
        DeepCleanItemStatus.Partial => "部分完成",
        DeepCleanItemStatus.Protected => "保护跳过",
        DeepCleanItemStatus.InUse => "占用跳过",
        DeepCleanItemStatus.Failed => "失败",
        _ => "路径不存在"
    };

    private UIElement BuildCleanerPage()
    {
        var panel = new Grid { Margin = new(0, 0, 0, 4) };
        // Keep a useful candidate viewport when reports or wrapped toolbars exceed the
        // window height. The page scrolls as a whole; each result/list stays bounded.
        var pageScroll = new ScrollViewer
        {
            Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false
        };
        AutomationProperties.SetName(pageScroll, "环境清理页面滚动区");
        panel.SetBinding(MinHeightProperty, new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportHeight)) { Source = pageScroll });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var status = CleanerLabel("尚未扫描。扫描后可按类别检查文件，再预演或清理。", "Muted");
        status.TextWrapping = TextWrapping.Wrap;
        var summary = CleanerLabel("待清理项", "Ink");
        summary.FontWeight = FontWeights.SemiBold;
        var summaryRow = new StackPanel { Margin = new(0, 2, 0, 10) };
        summaryRow.Children.Add(summary); summaryRow.Children.Add(status);
        Grid.SetRow(summaryRow, 1); panel.Children.Add(summaryRow);

        var categoryFilter = new ComboBox { MinWidth = 138, MinHeight = 32, Margin = new(0, 0, 8, 6) };
        foreach (var (label, tag) in new[] { ("全部类别", "all"), ("系统临时", nameof(DeepCleanCategory.SystemTemp)),
            ("开发缓存", nameof(DeepCleanCategory.DevPackageCache)), ("浏览器缓存", nameof(DeepCleanCategory.BrowserCache)),
            ("大安装包", nameof(DeepCleanCategory.LargeInstallers)), ("更新与转储", "sys"), ("空目录", nameof(DeepCleanCategory.EmptyDirectories)) })
            categoryFilter.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        categoryFilter.SelectedIndex = 0;
        AutomationProperties.SetName(categoryFilter, "筛选清理类别");

        var candidates = new ListBox { BorderThickness = new(0), MinHeight = 180, MaxHeight = 420, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        candidates.SetResourceReference(BackgroundProperty, "Surface");
        candidates.SetResourceReference(ForegroundProperty, "Ink");
        ScrollViewer.SetHorizontalScrollBarVisibility(candidates, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(candidates, "深度清理候选项列表");
        var empty = CleanerLabel("扫描临时文件、缓存和安装包\n扫描只读取文件信息。", "Muted");
        empty.TextWrapping = TextWrapping.Wrap; empty.Margin = new(20); empty.VerticalAlignment = VerticalAlignment.Center;
        var listHost = new Grid(); listHost.Children.Add(candidates); listHost.Children.Add(empty);
        var listBorder = new Border { BorderThickness = new(1), Child = listHost };
        listBorder.SetResourceReference(Border.BorderBrushProperty, "Line");

        var detailsTitle = CleanerLabel("所选项详情", "Ink"); detailsTitle.FontWeight = FontWeights.SemiBold;
        var detailsMeta = CleanerLabel("选择一行查看完整路径与清理范围。", "Muted"); detailsMeta.TextWrapping = TextWrapping.Wrap;
        var detailsPath = OutputBox("清理候选项完整路径");
        detailsPath.MinHeight = 54; detailsPath.MaxHeight = 100; detailsPath.Padding = new(8);
        var detailsRisk = CleanerLabel("更新缓存、安装包和开发包缓存需要逐项勾选。", "Muted"); detailsRisk.TextWrapping = TextWrapping.Wrap;
        detailsRisk.Margin = new(0, 10, 0, 0);
        var detailActions = new WrapPanel { Margin = new(0, 8, 0, 0) };
        DeepCleanCandidate? ActiveCandidate() => (candidates.SelectedItem as CheckBox)?.Tag as DeepCleanCandidate;
        void CopyPath() { if (ActiveCandidate() is { } item) Clipboard.SetText(item.Path); }
        void OpenPath()
        {
            if (ActiveCandidate() is not { } item) return;
            var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            if (Directory.Exists(item.Path)) start.ArgumentList.Add(item.Path);
            else if (File.Exists(item.Path)) { start.ArgumentList.Add("/select,"); start.ArgumentList.Add(item.Path); }
            else { status.Text = "该路径已不存在，请重新扫描。"; return; }
            System.Diagnostics.Process.Start(start);
        }
        detailActions.Children.Add(ActionBtn("复制路径", CopyPath));
        detailActions.Children.Add(ActionBtn("打开位置", OpenPath));
        var details = new StackPanel();
        details.Children.Add(detailsTitle); details.Children.Add(detailsMeta); details.Children.Add(detailsPath);
        details.Children.Add(detailsRisk); details.Children.Add(detailActions);
        var detailExpander = new Expander { Header = "路径与清理说明", IsExpanded = true, Content = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Padding = new(12, 4, 0, 0) };
        AutomationProperties.SetName(detailExpander, "清理项详情展开区");
        var body = new Grid(); body.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); body.ColumnDefinitions.Add(new() { Width = new(268) });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) }); body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.Children.Add(listBorder); Grid.SetColumn(detailExpander, 1); body.Children.Add(detailExpander);
        Grid.SetRow(body, 2); panel.Children.Add(body);
        bool? compact = null;
        panel.SizeChanged += (_, _) =>
        {
            var narrow = panel.ActualWidth < 720;
            if (compact == narrow) return;
            compact = narrow; body.ColumnDefinitions[1].Width = new(narrow ? 0 : 268);
            Grid.SetColumn(detailExpander, narrow ? 0 : 1); Grid.SetRow(detailExpander, narrow ? 1 : 0);
            detailExpander.IsExpanded = !narrow; detailExpander.MaxHeight = narrow ? 120 : double.PositiveInfinity;
            detailExpander.Padding = narrow ? new(0, 6, 0, 0) : new(12, 4, 0, 0);
        };

        var reportOutput = OutputBox("环境清理与安全体检结果");
        reportOutput.MinHeight = 76; reportOutput.MaxHeight = 164;
        reportOutput.Text = "尚未执行预演或清理。执行后会按路径保留结果，再次扫描不会覆盖此报告。";
        var reportExpander = new Expander { Header = "最近清理报告 · 尚无结果", Content = reportOutput, Margin = new(0, 4, 0, 0) };
        AutomationProperties.SetName(reportExpander, "最近清理报告展开区");
        var auditOutput = OutputBox("清理页安全体检报告"); auditOutput.MinHeight = 76; auditOutput.MaxHeight = 164;
        var auditExpander = new Expander { Header = "安全体检 · 尚未检查", Content = auditOutput, Margin = new(0, 4, 0, 0) };
        AutomationProperties.SetName(auditExpander, "清理页体检展开区");
        var reports = new StackPanel(); reports.Children.Add(reportExpander); reports.Children.Add(auditExpander);
        Grid.SetRow(reports, 4); panel.Children.Add(reports);

        IReadOnlyList<DeepCleanCandidate> currentCandidates = [];
        IReadOnlyList<DeepCleanCandidate> visibleCandidates = [];
        var scanned = false; var fresh = false; var busy = false;
        var operationButtons = new List<Button>();
        Button? preview = null; Button? clean = null;
        void RefreshSummary()
        {
            var count = currentCandidates.Count(item => item.Selected);
            var bytes = currentCandidates.Where(item => item.Selected).Sum(item => item.EstimatedBytes);
            summary.Text = scanned ? $"发现 {currentCandidates.Count} 项  ·  显示 {visibleCandidates.Count} 项  ·  已勾选 {count} 项 / {bytes / 1024.0 / 1024.0:F2} MB" : "待清理项";
            foreach (var button in operationButtons) button.IsEnabled = !busy;
            if (preview is not null) preview.IsEnabled = !busy && fresh && count > 0;
            if (clean is not null) clean.IsEnabled = !busy && fresh && count > 0;
            categoryFilter.IsEnabled = !busy; candidates.IsEnabled = !busy;
        }
        void RefreshDetails()
        {
            var item = ActiveCandidate();
            detailsTitle.Text = item?.Title ?? "所选项详情";
            detailsPath.Text = item?.Path ?? "";
            detailsMeta.Text = item is null ? "选择一行查看完整路径与清理范围。"
                : $"{CleanerCategoryText(item.Category)} · {item.EstimatedBytes / 1024.0 / 1024.0:F2} MB · {item.FileCount} 个文件\n最后修改 {item.LastModifiedUtc.LocalDateTime:yyyy-MM-dd HH:mm}";
            detailsRisk.Text = item is null ? "更新缓存、安装包和开发包缓存需要逐项勾选。"
                : (item.DefaultSelected ? "默认安全项；执行前仍会核对扫描范围与文件身份。" : "默认未勾选；删除前需要额外确认。开发包缓存可能用于离线构建。")
                    + (string.IsNullOrWhiteSpace(item.RiskNote) ? "" : "\n\n" + item.RiskNote);
        }
        void RenderVisibleCandidates()
        {
            var activeId = ActiveCandidate()?.Id;
            var tag = (categoryFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
            visibleCandidates = tag switch
            {
                "sys" => currentCandidates.Where(item => item.Category is DeepCleanCategory.WindowsUpdateCache or DeepCleanCategory.CrashDumpsAndWer or DeepCleanCategory.ThumbnailCache).ToArray(),
                "all" => currentCandidates,
                _ => currentCandidates.Where(item => item.Category.ToString() == tag).ToArray()
            };
            candidates.Items.Clear();
            foreach (var item in visibleCandidates)
            {
                var text = new StackPanel();
                text.Children.Add(CleanerLabel($"{item.Title}  ·  {item.EstimatedBytes / 1024.0 / 1024.0:F2} MB", "Ink"));
                var path = CleanerLabel($"{CleanerCategoryText(item.Category)} · {(item.DefaultSelected ? "默认安全" : "需确认")} · {item.Path}", "Muted");
                path.TextTrimming = TextTrimming.CharacterEllipsis; path.ToolTip = item.Path; text.Children.Add(path);
                var box = new CheckBox { Tag = item, IsChecked = item.Selected, Content = text, Margin = new(8, 5, 8, 5), HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(box, $"{item.Title}，{item.Path}");
                box.Checked += (_, _) => { item.Selected = true; candidates.SelectedItem = box; RefreshSummary(); };
                box.Unchecked += (_, _) => { item.Selected = false; candidates.SelectedItem = box; RefreshSummary(); };
                candidates.Items.Add(box);
                if (item.Id == activeId) candidates.SelectedItem = box;
            }
            if (candidates.SelectedIndex < 0 && candidates.Items.Count > 0) candidates.SelectedIndex = 0;
            empty.Visibility = visibleCandidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = !scanned ? "扫描临时文件、缓存和安装包\n扫描只读取文件信息。"
                : currentCandidates.Count == 0 ? "未发现符合清理条件的文件。" : "此类别没有候选项，可切换其他类别。";
            RefreshDetails(); RefreshSummary();
        }
        void RenderCandidates(IReadOnlyList<DeepCleanCandidate> items)
        {
            currentCandidates = items; scanned = true; fresh = true; RenderVisibleCandidates();
        }
#if INTEGRATION_TESTS
        SetCleanerCandidatesForChecks = RenderCandidates;
#endif
        candidates.SelectionChanged += (_, _) => RefreshDetails();
        categoryFilter.SelectionChanged += (_, _) => RenderVisibleCandidates();
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "在资源管理器中打开" }; open.Click += (_, _) => OpenPath(); menu.Items.Add(open);
        var copy = new MenuItem { Header = "复制路径" }; copy.Click += (_, _) => CopyPath(); menu.Items.Add(copy); candidates.ContextMenu = menu;

        void RenderReport(CleanerExecuteResult report)
        {
            var text = new StringBuilder();
            text.AppendLine($"{(report.DryRun ? "预演" : "清理")} · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
            text.AppendLine($"{(report.DryRun ? "预计释放" : "已释放")} {report.FreedBytes / 1024.0 / 1024.0:F2} MB · 文件 {report.DeletedFiles} · 保护跳过 {report.SkippedProtected} · 占用 {report.SkippedInUse} · 错误 {report.Errors.Count}");
            foreach (var item in report.Items)
            {
                text.AppendLine(); text.AppendLine($"[{CleanerStatusText(item.Status)}] {item.Title} · {item.FreedBytes / 1024.0 / 1024.0:F2} MB");
                text.AppendLine(item.Path); text.AppendLine(item.Message);
                foreach (var error in item.Errors) text.AppendLine(error);
            }
            reportOutput.Text = text.ToString();
            reportExpander.Header = $"最近{(report.DryRun ? "预演" : "清理")} · {report.Items.Count} 项 · {DateTimeOffset.Now:HH:mm:ss}";
            reportExpander.IsExpanded = true; auditExpander.IsExpanded = false;
        }
        async Task RunOperation(Func<Task> action)
        {
            if (busy) return;
            busy = true; RefreshSummary();
            try { await action(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                status.Text = "操作未完成：" + error.Message;
            }
            finally { busy = false; RefreshSummary(); }
        }
        Button Operation(string label, Func<Task> action)
        {
            var button = new Button { Content = label, Style = (Style)Application.Current.FindResource("ChipButton"), MinHeight = 32, Margin = new(0, 0, 8, 6), Padding = new(10, 5, 10, 5) };
            AutomationProperties.SetName(button, label); button.Click += async (_, _) => await RunOperation(action);
            operationButtons.Add(button); return button;
        }
        var toolbar = new WrapPanel();
        var scan = Operation("深度垃圾扫描", async () =>
        {
            status.Text = "正在扫描，请稍候…";
            fresh = false;
            var result = await Task.Run(() =>
            {
#if INTEGRATION_TESTS
                if (CleanerScanForChecks is { } scanForChecks) return scanForChecks();
#endif
                return SystemDeepCleanerService.ScanDeep();
            });
            RenderCandidates(result.Candidates);
            status.Text = $"扫描于 {result.ScannedAt.LocalDateTime:HH:mm:ss} · 更新缓存、安装包与开发包缓存默认未勾选。";
        });
        scan.Style = (Style)Application.Current.FindResource("PrimaryButton"); toolbar.Children.Add(scan);
        toolbar.Children.Add(categoryFilter);
        var select = ActionBtn("全选默认安全项", () => { if (busy) return; foreach (var item in visibleCandidates) item.Selected = item.DefaultSelected; RenderVisibleCandidates(); });
        var deselect = ActionBtn("全不选", () => { if (busy) return; foreach (var item in currentCandidates) item.Selected = false; RenderVisibleCandidates(); });
        operationButtons.Add(select); operationButtons.Add(deselect); toolbar.Children.Add(select); toolbar.Children.Add(deselect);
        panel.Children.Add(toolbar);

        var footer = new WrapPanel { Margin = new(0, 10, 0, 0) };
        preview = Operation("预演清理 (DryRun)", async () =>
        {
            var selected = currentCandidates.Where(item => item.Selected).ToArray();
            if (!fresh || selected.Length == 0) return;
            status.Text = "正在预演，核对路径与保护规则…";
            var report = await Task.Run(() => SystemDeepCleanerService.ExecuteDeepClean(selected, dryRun: true));
            RenderReport(report); status.Text = "预演完成，未删除文件。可展开报告核对每条路径。";
        });
        clean = Operation("一键安全清理", async () =>
        {
            var selected = currentCandidates.Where(item => item.Selected).ToArray();
            if (!fresh || selected.Length == 0 || !ConfirmDeepClean(selected)) return;
            status.Text = "正在清理所选路径…";
            fresh = false;
            var report = await Task.Run(() => SystemDeepCleanerService.ExecuteDeepClean(selected, dryRun: false));
            RenderReport(report);
            status.Text = "本次执行已结束。请核对报告；继续清理前需要重新扫描。";
        });
        clean.Style = (Style)Application.Current.FindResource("DangerButton");
        footer.Children.Add(preview); footer.Children.Add(clean);
        footer.Children.Add(Operation("安全体检与内存评估", async () =>
        {
            status.Text = "正在检查启动项、进程与内存…";
            var audit = await Task.Run(() =>
            {
#if INTEGRATION_TESTS
                if (CleanerAuditForChecks is { } auditForChecks) return auditForChecks();
#endif
                return SystemDeepCleanerService.RunSecurityHygieneAudit();
            });
            var text = new StringBuilder();
            text.AppendLine($"物理内存 {audit.MemoryUsedPercent:F1}% · 可用 {audit.AvailableMemoryMb} / {audit.TotalMemoryMb} MB");
            text.AppendLine($"启动项 {audit.StartupItems.Count} · 可疑 {audit.StartupItems.Count(item => item.IsSuspicious)} · 临时目录进程 {audit.SuspiciousProcessCount}");
            foreach (var warning in audit.Warnings) text.AppendLine("提示：" + warning);
            foreach (var item in audit.StartupItems) text.AppendLine($"{(item.IsSuspicious ? "[待核对] " : "")}{item.Name} · {item.Location}\n{item.Command}");
            auditOutput.Text = text.ToString(); auditExpander.Header = $"安全体检 · {DateTimeOffset.Now:HH:mm:ss} · 内存 {audit.MemoryUsedPercent:F1}%";
            auditExpander.IsExpanded = true; reportExpander.IsExpanded = false;
            status.Text = "体检完成。报告已保留，可再次点击体检更新系统状态。";
        }));
        Grid.SetRow(footer, 3); panel.Children.Add(footer);
        RefreshSummary();
        return pageScroll;
    }

    private static TextBlock CleanerLabel(string text, string brush)
    {
        var label = new TextBlock { Text = text, FontSize = 12, Margin = new(0, 2, 0, 2) };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush); return label;
    }
}
