#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunDesignUiChecksAsync(Action<string, bool> check, string folder)
    {
        await saveTask;await commandCheckTask;
        var previous = config;var previousStatus = status;var previousBook = taskBook;
        var previousReadOnly = readOnly;var previousManagement = showingManagement;var previousMode = windowMode;
        var previousWidth = Width;var previousHeight = Height;var previousState = WindowState;
        var previousTimer = timer.IsEnabled;var previousTaskTimer = taskTimer.IsEnabled;
        var previousError = ErrorText.Text;var previousProgress = ProgressText.Text;
        timer.Stop();taskTimer.Stop();
        Directory.CreateDirectory(folder);
        try
        {
            WindowState = WindowState.Normal;
            var project = Directory.CreateDirectory(Path.Combine(Store.Root, "项目", "前端工作台")).FullName;
            var longProject = Path.Combine(Store.Root, "项目", "客户管理与数据分析平台的多语言界面和自动化工作流项目");
            var ready = new Slot { Enabled = true, AgentId = "codex", Directory = project };
            var repair = new Slot { Enabled = false, AgentId = "claude", Directory = longProject };
            var running = new Slot { Enabled = true, AgentId = "omp", Directory = project };
            var uncertain = new Slot { Enabled = true, AgentId = "codex", Directory = longProject };
            ready.Current.Executable = Path.Combine(AppContext.BaseDirectory, "AgentLauncher.Tests.exe");
            var activePlan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "Omp", project,
                new(project, "design-running"), false, new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget,
                SourceSlotId: running.Id, AgentId: running.AgentId);
            var unknownPlan = activePlan with { Id = Guid.NewGuid(), Name = "Codex", Cwd = longProject, SourceSlotId = uncertain.Id, AgentId = uncertain.AgentId };
            config = new() { Draft = new() { Project = "", Slots = [ready, repair, running, uncertain] } };
            taskBook = new();readOnly = false;showingManagement = false;windowMode = MainWindowMode.StartPage;
            status = new(true, "design-fixture", [new() { Plan = activePlan, State = "Running" }, new() { Plan = unknownPlan, State = "Unknown" }], ReviewSample());
            Render();await commandCheckTask;
            const string repairReason = "未找到 Claude Code，请打开项目设置检查程序路径，或选择已安装的 Agent。";
            chipStatus[ready.Id] = (true, "程序与目录就绪");chipStatus[repair.Id] = (false, repairReason);
            ErrorText.Text = "";ProgressText.Text = "";
            bool Fits(FrameworkElement child, FrameworkElement parent)
            {
                var at = child.TranslatePoint(new Point(), parent);
                return child.ActualWidth > 0 && child.ActualHeight > 0 && at.X >= -1 && at.Y >= -1
                    && at.X + child.ActualWidth <= parent.ActualWidth + 1 && at.Y + child.ActualHeight <= parent.ActualHeight + 1;
            }
            foreach (var (theme, width, scale) in new[] { ("dark", 1440d, 100), ("dark", 920d, 100), ("light", 920d, 100), ("dark", 650d, 150), ("light", 560d, 150) })
            {
                config.Theme = theme;config.TextScalePercent = scale;ApplyTheme();Width = width;Height = 760;
                RenderProjectRows();runningProjectsSignature = "";RenderRunningProjects();UpdateLaunch();
                for (var step = 0; step < 4; step++)
                {
                    await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                    await Task.Delay(30);
                }
                StartPageScroll.ScrollToTop();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                var variant = $"{theme}-{width}-{scale}";
                double Luminance(Color color)
                {
                    double Linear(byte value) { var channel = value / 255d;return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4); }
                    return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
                }
                var ink = Luminance(((SolidColorBrush)LaunchButton.Foreground).Color);
                var contrasts = new[] { "PrimaryFill", "PrimaryHover", "PrimaryPressed" }.Select(key => Luminance(((SolidColorBrush)FindResource(key)).Color))
                    .Select(fill => (Math.Max(ink, fill) + 0.05) / (Math.Min(ink, fill) + 0.05));
                check("ACC-U07 " + variant + " primary action text contrast reaches 4.5 in every state", SystemParameters.HighContrast || contrasts.All(ratio => ratio >= 4.5));
                CaptureQuickActions(this, Path.Combine(folder, "projects-" + variant + ".png"));
                check("ACC-U07 " + variant + " launch button and full status fit the fixed footer", Fits(LaunchButton, StartPageActionRow) && Fits(LaunchHint, StartPageActionRow)
                    && StartPageActionRow.TranslatePoint(new Point(), this).Y >= StartPageScroll.TranslatePoint(new Point(0, StartPageScroll.ActualHeight), this).Y - 1);
                foreach (var row in AgentChipPanel.Children.OfType<Border>())
                {
                    var controls = FindLogical(row).OfType<Control>().Where(control => control.IsVisible).ToArray();
                    check("ACC-U07 " + variant + " project controls fit " + row.Tag, controls.Length >= 3 && controls.All(control => Fits(control, row)));
                }
                if (scale == 100)
                {
                    var readyRow = AgentChipPanel.Children.OfType<Border>().Single(row => Equals(row.Tag, ready.Id));
                    var selectors = FindLogical(AgentChipPanel).OfType<ComboBox>().ToArray();
                    check("ACC-U07 " + variant + " ready project stays compact and Agent columns align",
                        readyRow.ActualHeight <= 80 && selectors.Length == 2
                        && Math.Abs(selectors[0].TranslatePoint(new Point(), AgentChipPanel).X - selectors[1].TranslatePoint(new Point(), AgentChipPanel).X) < 1);
                    check("ACC-U07 " + variant + " project content uses the available width without an oversized reading measure",
                        StartPageColumn.ActualWidth >= Math.Min(StartPageScroll.ViewportWidth - 64, 1280) && StartPageColumn.ActualWidth <= 1280);
                }
                var reason = FindLogical(AgentChipPanel).OfType<TextBlock>().Single(text => text.Text == repairReason);
                var repairRow = AgentChipPanel.Children.OfType<Border>().Single(row => Equals(row.Tag, repair.Id));
                check("ACC-U10 " + variant + " complete repair reason wraps inside its project", Fits(reason, repairRow));
                foreach (var row in RunningProjectsList.Children.OfType<Border>())
                {
                    check("ACC-U10 " + variant + " running title and terminal action fit " + row.Tag,
                        FindLogical(row).OfType<TextBlock>().All(text => Fits(text, row)) && FindLogical(row).OfType<Button>().All(button => Fits(button, row)));
                }
                var unknownRow = RunningProjectsList.Children.OfType<Border>().Single(row => Equals(row.Tag, unknownPlan.Id));
                check("ACC-U10 " + variant + " unknown running evidence uses the waiting status color",
                    ((SolidColorBrush)FindLogical(unknownRow).OfType<Ellipse>().Single().Fill).Color == ((SolidColorBrush)FindResource("StatusWait")).Color
                    && FindLogical(unknownRow).OfType<TextBlock>().Any(text => text.Text.Contains("状态待确认")));
                var launchAt = LaunchButton.TranslatePoint(new Point(), this);
                StartPageScroll.ScrollToBottom();await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                CaptureQuickActions(this, Path.Combine(folder, "running-" + variant + ".png"));
                check("ACC-U07 " + variant + " scrolling preserves the launch action position", (LaunchButton.TranslatePoint(new Point(), this) - launchAt).Length < 1);
            }
        }
        finally
        {
            config = previous;status = previousStatus;taskBook = previousBook;readOnly = previousReadOnly;
            showingManagement = previousManagement;windowMode = previousMode;
            Width = previousWidth;Height = previousHeight;WindowState = previousState;
            ErrorText.Text = previousError;ProgressText.Text = previousProgress;
            runningProjectsSignature = "";ApplyTheme();Render();await commandCheckTask;
            if (previousTimer) timer.Start();if (previousTaskTimer) taskTimer.Start();
        }
    }

    private async Task RunDesignChecksOnlyAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var passed = new List<string>();
        void Check(string name, bool value)
        {
            if (!value) { Store.Save(Path.Combine(folder, "design-checks.json"), new { passed, failed = name });throw new InvalidOperationException(name); }
            passed.Add(name);
        }
        await RunDesignUiChecksAsync(Check, folder);
        await RunExternalProjectsUiChecksAsync(Check);
        await RunProjectInteractionUiChecksAsync(Check);
        await RunProjectFeedbackUiChecksAsync(Check);
        Store.Save(Path.Combine(folder, "design-checks.json"), new { passed });
        closing = true;Close();
    }
}
#endif
