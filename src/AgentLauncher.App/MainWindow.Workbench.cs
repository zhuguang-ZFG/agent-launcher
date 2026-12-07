using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private sealed class WorkbenchPaneView
    {
        public required Guid Id;
        public required LaunchItem Plan;
        public required Border Root;
        public required TerminalCard Card;
        public WorkbenchPaneStatus Status = WorkbenchPaneStatus.Starting;
        public string ExitReason = "";
        public required FrameworkElement TitleBar;
        public required TextBlock TitleText;
        public required TextBlock TitleProjectText;
        public string GitBadge = "";
        public required TextBlock PlaceText;
        public required Ellipse StatusDot;
        public required Button StopButton;
        public required Button MenuButton;
        public required Button MaximizeButton;
        public required Button RestartButton;
        public required Border AttentionBadge;
        public bool NeedsAttention;
        public DateTimeOffset LastOutputAt;
        public bool PromptCheckedForCurrentIdle;
        public TerminalCard? BoundCard;
        public Action? OnCardAttention;
        public Action? OnCardInteract;
        public Action? OnCardViewport;
        public required TextBlock ExitReasonText;
        public required FrameworkElement ExitOverlay;
        public required Grid Body;
        public UIElement? TerminalContent;
    }

    private MainWindowMode windowMode = MainWindowMode.StartPage;
    private readonly Dictionary<Guid, (bool Ready, string Reason)> chipStatus = [];
    private readonly List<WorkbenchPaneView> workbenchPanes = [];
    private bool capDeniedSticky;
    private Guid? maximizedPaneId;
    private Guid? focusedPaneId;
    private readonly DispatcherTimer paneGitTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private bool paneGitRefreshRunning;
#if INTEGRATION_TESTS
    private Func<CancellationToken,Task>? workbenchLaunchPreparationForChecks;
#endif

    private void ApplyWindowMode()
    {
        var workbench = windowMode == MainWindowMode.Workbench;
        StartPagePanel.Visibility = workbench ? Visibility.Collapsed : Visibility.Visible;
        WorkbenchPanel.Visibility = workbench ? Visibility.Visible : Visibility.Collapsed;
        LegacyWorkspace.Visibility = Visibility.Collapsed;
        ReturnToProjectsButton.Visibility = Visibility.Collapsed;
        Rail.Visibility = Visibility.Collapsed;
        PreviewCard.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Collapsed;
        RefreshLaunchButton.Visibility = Visibility.Collapsed;
        LaunchOptionsExpander.Visibility = Visibility.Collapsed;
        ConfigurationToolsExpander.Visibility = Visibility.Collapsed;
        SessionExpander.Visibility = Visibility.Collapsed;
        QueueQuickButton.Visibility = Visibility.Collapsed;
        EmbeddedPanel.Visibility = Visibility.Collapsed;
        ShowTerminalsButton.Visibility = Visibility.Collapsed;
        if (!workbench) ChooseProjectButton.Visibility = Visibility.Visible;
        if (LaunchButton is not null) LaunchButton.IsDefault = !workbench;
        if (StartPageLaunchMessage is not null && LaunchButton is not null)
        {
            var compact = ActualWidth / UiScale.Value < 640;
            Grid.SetRow(LaunchButton, compact ? 1 : 0);
            Grid.SetColumn(LaunchButton, compact ? 0 : 1);
            Grid.SetColumnSpan(LaunchButton, compact ? 2 : 1);
            Grid.SetColumnSpan(StartPageLaunchMessage, compact ? 2 : 1);
            LaunchButton.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            LaunchButton.Margin = new Thickness(0, compact ? 12 : 0, 0, 0);
            StartPageLaunchMessage.Margin = new Thickness(0, 0, compact ? 0 : 16, 0);
        }
        ArrangeWorkbenchHeader();
        UpdateWorkbenchChrome();
        if (workbench) RelayoutWorkbench();
        RenderRunningProjects();
        if (showingManagement) ShowManagementSection(SessionExpander);
    }

    private void ArrangeWorkbenchHeader()
    {
        var compact = ActualWidth / UiScale.Value < 900;
        Grid.SetRow(WorkbenchActions, compact ? 1 : 0);
        Grid.SetColumn(WorkbenchActions, compact ? 0 : 1);
        Grid.SetColumnSpan(WorkbenchActions, compact ? 2 : 1);
        Grid.SetColumnSpan(WorkbenchSummary, compact ? 2 : 1);
        WorkbenchActions.Margin = new Thickness(0, compact ? 8 : 0, 0, 0);
        WorkbenchSummary.Margin = new Thickness(0, 0, compact ? 0 : 16, 0);
        foreach (var action in WorkbenchActions.Children.OfType<FrameworkElement>())
            action.Margin = new Thickness(0, compact ? 3 : 0, 8, compact ? 3 : 0);
    }

    private void PresentStartedPlans(IReadOnlyList<LaunchItem> started)
    {
        if (started.Count == 0) return;
        if (!config.EmbeddedTerminal) { PresentExternalPlans(started);return; }
        if (windowMode == MainWindowMode.StartPage) EnterWorkbench(started);
        else
        {
            foreach (var plan in started)
            {
                if (!embeddedViews.ContainsKey(plan.Id))
                {
                    var marker = Store.FilePath(System.IO.Path.Combine("attempts", plan.Id.ToString("N"), "embedded.json"));
                    OpenEmbedded(plan, EmbeddedHostAlive(marker));
                }
                AttachWorkbenchPane(plan);
            }
            RelayoutWorkbench();
            UpdateWorkbenchChrome();
        }
    }

    private void CompleteLaunchSurface(IReadOnlyList<LaunchItem> started, int requested, string? reason = null)
    {
        if (started.Count >= 1)
        {
            PresentStartedPlans(started);
            if (config.EmbeddedTerminal) ShowPartialLaunchNotice(started.Count, Math.Max(requested, started.Count), string.IsNullOrWhiteSpace(reason) ? "未能全部启动" : reason);
            else if (started.Count < requested) ProgressText.Text = $"已提交 {started.Count}/{requested} 个项目，请查看运行详情核对其余项目。";
            return;
        }
        ErrorText.Text = string.IsNullOrWhiteSpace(reason) ? "启动失败：没有启动任何 Agent" : reason;
        UpdateLaunch();
    }

    private void EnterWorkbench(IReadOnlyList<ControlEntry> entries)
    {
        EnterWorkbench(entries.Select(entry => entry.Plan).ToList());
        foreach (var entry in entries)
        {
            var pane = workbenchPanes.FirstOrDefault(item => item.Id == entry.Plan.Id);
            if (pane is not null) SetWorkbenchPaneStatus(pane, MapControlEntryStatus(entry), entry.Detail);
        }
    }

    private void EnterWorkbench(IReadOnlyList<LaunchItem> started)
    {
        showingManagement = false;
        var fromStart = windowMode == MainWindowMode.StartPage;
        if (fromStart) DetachStaleWorkbenchTiles(started);
        windowMode = WorkbenchLayout.AfterLaunchAttempt(started.Count);
        ApplyWindowMode();
        if (windowMode != MainWindowMode.Workbench) return;
        if (WorkbenchNotice is not null) WorkbenchNotice.Text = "";
        if (fromStart) FadeIntoWorkbench();
        foreach (var plan in started)
        {
            var marker = Store.FilePath(System.IO.Path.Combine("attempts", plan.Id.ToString("N"), "embedded.json"));
            OpenEmbedded(plan, EmbeddedHostAlive(marker));
            AttachWorkbenchPane(plan);
        }
        RelayoutWorkbench();
        UpdateWorkbenchChrome();
    }

    private void AttachWorkbenchPane(LaunchItem plan, WorkbenchPaneStatus status = WorkbenchPaneStatus.Starting)
    {
        if (workbenchPanes.Any(pane => pane.Id == plan.Id)) return;
        if (!embeddedViews.ContainsKey(plan.Id)) OpenEmbedded(plan, connect: false, attachPane: false);
        if (!embeddedViews.TryGetValue(plan.Id, out var view)) return;
        var pane = CreateWorkbenchPane(plan, view, status);
        WorkbenchHost.Children.Add(pane.Root);
        workbenchPanes.Add(pane);
        EmbeddedPanel.Visibility = Visibility.Collapsed;
        ShowTerminalsButton.Visibility = Visibility.Collapsed;
        RefreshPaneChrome();
        ApplyPaneFocusBorders();
    }

    private void ReplaceWorkbenchPane(WorkbenchPaneView pane, LaunchItem plan)
    {
        if (pane.Id != plan.Id) RemoveEmbedded(pane.Id, detachPane: false);
        if (!embeddedViews.ContainsKey(plan.Id))
        {
            var marker = Store.FilePath(System.IO.Path.Combine("attempts", plan.Id.ToString("N"), "embedded.json"));
            OpenEmbedded(plan, EmbeddedHostAlive(marker), attachPane: false);
        }
        if (!embeddedViews.TryGetValue(plan.Id, out var view)) return;
        if (pane.TerminalContent is not null) pane.Body.Children.Remove(pane.TerminalContent);
        if (maximizedPaneId == pane.Id) maximizedPaneId = plan.Id;
        pane.Id = plan.Id;
        pane.Plan = plan;
        pane.GitBadge = "";
        pane.Card = view.Card;
        pane.TerminalContent = TakeEmbeddedContent(view);
        if (pane.TerminalContent is not null) pane.Body.Children.Insert(0, pane.TerminalContent);
        BindWorkbenchPaneCard(pane);
        ClearPaneAttention(pane);
        AutomationProperties.SetName(pane.Root, plan.Name + " 窗格");
        AutomationProperties.SetName(pane.TitleBar, plan.Name + " 标题");
        SetWorkbenchPaneStatus(pane, WorkbenchPaneStatus.Starting, "");
        RefreshPaneChrome();
        RelayoutWorkbench();
        UpdateWorkbenchChrome();
    }

    private UIElement? TakeEmbeddedContent(PaneView view)
    {
        var content = view.Tab.Content as UIElement;
        view.Tab.Content = null;
        return content;
    }

    private WorkbenchPaneView CreateWorkbenchPane(LaunchItem plan, PaneView view, WorkbenchPaneStatus status)
    {
        var statusDot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 0, 0, 0)
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var titleSep = new TextBlock
        {
            Text = " · ",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleSep.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var titleProject = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 0, 8, 0)
        };
        titleProject.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var titleRow = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(titleSep, 1);
        Grid.SetColumn(titleProject, 2);
        titleRow.Children.Add(titleText);
        titleRow.Children.Add(titleSep);
        titleRow.Children.Add(titleProject);
        var placeText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        placeText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var attentionLabel = new TextBlock { Text = "待确认", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        attentionLabel.SetResourceReference(TextBlock.ForegroundProperty, "StatusWaitInk");
        var attentionBadge = new Border
        {
            Child = attentionLabel,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = "此窗格发出了提示或正在等待确认，点击聚焦处理"
        };
        attentionBadge.SetResourceReference(Border.BackgroundProperty, "StatusWaitBg");
        attentionBadge.SetResourceReference(Border.BorderBrushProperty, "StatusWait");
        // Title actions share the terminal toolbar style: Ink text and a visible edge stay readable on the header.
        var menuButton = new Button { Content = "⋯", Style = (Style)FindResource("ToolbarButton"), Padding = new Thickness(6, 0, 6, 1), MinHeight = 24, MinWidth = 28, FontSize = 13, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "终端操作、查看代码改动或管理窗格" };
        AutomationProperties.SetName(menuButton, plan.Name + " 菜单");
        var maximizeButton = new Button
        {
            Style = (Style)FindResource("ToolbarButton"), FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11,
            MinHeight = 24, MinWidth = 28, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        var stopButton = new Button { Content = "中断", ToolTip = "向 Agent 发送 Ctrl+C。是否退出由 Agent 决定，状态以后台确认为准。", Style = (Style)FindResource("ToolbarButton"), Padding = new Thickness(8, 1, 8, 1), MinHeight = 24, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(stopButton, plan.Name + " 中断");
        var titleDock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 6, 0) };
        var agentStripe = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 6, 0, 6) };
        AutomationProperties.SetAutomationId(agentStripe, "TerminalAgentColor");
        SetAgentColorReference(agentStripe, Border.BackgroundProperty, plan.AgentId ?? "");
        DockPanel.SetDock(agentStripe, Dock.Left);
        DockPanel.SetDock(statusDot, Dock.Left);
        DockPanel.SetDock(stopButton, Dock.Right);
        DockPanel.SetDock(menuButton, Dock.Right);
        DockPanel.SetDock(maximizeButton, Dock.Right);
        DockPanel.SetDock(attentionBadge, Dock.Right);
        DockPanel.SetDock(placeText, Dock.Right);
        titleDock.Children.Add(agentStripe);
        titleDock.Children.Add(statusDot);
        titleDock.Children.Add(stopButton);
        titleDock.Children.Add(menuButton);
        titleDock.Children.Add(maximizeButton);
        titleDock.Children.Add(attentionBadge);
        titleDock.Children.Add(placeText);
        titleDock.Children.Add(titleRow);
        var titleChrome = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = titleDock };
        titleChrome.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
        titleChrome.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");
        var titleBar = new ContentControl { Height = 32, Content = titleChrome, Focusable = false };
        AutomationProperties.SetName(titleBar, plan.Name + " 标题");
        var exitReason = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 10) };
        exitReason.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        var restartButton = new Button { Content = StartPageSurface.RestartPane, Style = (Style)FindResource("ChipButton"), MinHeight = 30, Padding = new Thickness(14, 4, 14, 4), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(restartButton, plan.Name + " 重新启动");
        var overlayStack = new StackPanel();
        overlayStack.Children.Add(exitReason);
        overlayStack.Children.Add(restartButton);
        var overlay = new Border
        {
            Child = overlayStack,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 14, 18, 14),
            MaxWidth = 360,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16),
            Visibility = Visibility.Collapsed
        };
        overlay.SetResourceReference(Border.BackgroundProperty, "Surface");
        overlay.SetResourceReference(Border.BorderBrushProperty, "Line");
        overlay.SetResourceReference(UIElement.EffectProperty, "CardShadow");
        var body = new Grid();
        var content = TakeEmbeddedContent(view);
        if (content is not null) body.Children.Add(content);
        body.Children.Add(overlay);
        var shell = new DockPanel();
        DockPanel.SetDock(titleBar, Dock.Top);
        shell.Children.Add(titleBar);
        shell.Children.Add(body);
        var root = new Border
        {
            Child = shell,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            ClipToBounds = true
        };
        AutomationProperties.SetName(root, plan.Name + " 窗格");
        root.SetResourceReference(Border.BackgroundProperty, "Surface");
        root.SetResourceReference(Border.BorderBrushProperty, "Line");
        var pane = new WorkbenchPaneView
        {
            Id = plan.Id,
            Plan = plan,
            Root = root,
            Card = view.Card,
            Status = status,
            TitleBar = titleBar,
            TitleText = titleText,
            TitleProjectText = titleProject,
            PlaceText = placeText,
            StatusDot = statusDot,
            StopButton = stopButton,
            MenuButton = menuButton,
            MaximizeButton = maximizeButton,
            RestartButton = restartButton,
            AttentionBadge = attentionBadge,
            ExitReasonText = exitReason,
            ExitOverlay = overlay,
            Body = body,
            TerminalContent = content
        };
        BindWorkbenchPaneCard(pane);
        // The exit overlay and scrollbar are siblings of the terminal card within this body.
        body.AllowDrop = true;
        body.PreviewDragOver += (_, e) => TerminalCard.HandleFileDragOver(e);
        body.PreviewDrop += (_, e) => { if (pane.Card.HandleFileDrop(e)) FocusWorkbenchPane(pane); };
        titleBar.MouseDoubleClick += (_, e) =>
        {
            var source = e.OriginalSource as DependencyObject;
            if (e.ChangedButton != MouseButton.Left || Within(source, stopButton)
                || Within(source, menuButton) || Within(source, maximizeButton)) return;
            ToggleMaximizeWorkbenchPane(pane);
        };
        titleBar.MouseLeftButtonDown += (_, _) => FocusWorkbenchPane(pane);
        root.PreviewMouseDown += (_, _) => FocusWorkbenchPane(pane);
        stopButton.Click += async (_, _) => await GuardAsync(() => InterruptWorkbenchPaneAsync(pane));
        menuButton.Click += (_, _) => OpenPaneMenu(pane, menuButton);
        maximizeButton.Click += (_, _) => ToggleMaximizeWorkbenchPane(pane);
        restartButton.Click += (_, _) => _ = GuardAsync(() => RestartWorkbenchPaneAsync(pane));
        SetWorkbenchPaneStatus(pane, status, pane.ExitReason);
        return pane;
    }

    private void DetachWorkbenchPane(Guid id)
    {
        var pane = workbenchPanes.FirstOrDefault(item => item.Id == id);
        if (pane is null) return;
        UnbindWorkbenchPaneCard(pane);
        workbenchPanes.Remove(pane);
        WorkbenchHost.Children.Remove(pane.Root);
        if (maximizedPaneId == id) maximizedPaneId = null;
        if (focusedPaneId == id) focusedPaneId = workbenchPanes.FirstOrDefault()?.Id;
        if (windowMode == MainWindowMode.Workbench) RelayoutWorkbench();
        UpdateWorkbenchChrome();
    }

    private (double Width, double Height) WorkbenchViewportSize() => (
        Math.Max(WorkbenchScroll?.ViewportWidth > 0 ? WorkbenchScroll.ViewportWidth : WorkbenchHost.ActualWidth, 1),
        Math.Max(WorkbenchScroll?.ViewportHeight > 0 ? WorkbenchScroll.ViewportHeight : WorkbenchHost.ActualHeight, 1));

    private void RelayoutWorkbench()
    {
        if (WorkbenchHost is null || windowMode != MainWindowMode.Workbench) return;
        var (width, height) = WorkbenchViewportSize();
        var split = workbenchPanes.Count > 1;
        if (!split) maximizedPaneId = null;
        foreach (var pane in workbenchPanes)
        {
            if (embeddedViews.TryGetValue(pane.Id, out var terminal))
                terminal.Toolbar.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
            pane.MaximizeButton.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
            var expanded = maximizedPaneId == pane.Id;
            var label = expanded ? "恢复分屏" : "放大窗格";
            pane.MaximizeButton.Content = expanded ? "\uE923" : "\uE922";
            pane.MaximizeButton.ToolTip = label;
            AutomationProperties.SetName(pane.MaximizeButton, label);
        }
        if (maximizedPaneId is { } maxId && workbenchPanes.Any(item => item.Id == maxId))
        {
            WorkbenchHost.Width = width;
            WorkbenchHost.Height = height;
            foreach (var view in workbenchPanes)
            {
                if (view.Id == maxId)
                {
                    view.Root.Visibility = Visibility.Visible;
                    Canvas.SetLeft(view.Root, 0);
                    Canvas.SetTop(view.Root, 0);
                    view.Root.Width = width;
                    view.Root.Height = height;
                }
                else view.Root.Visibility = Visibility.Collapsed;
            }
            return;
        }
        foreach (var view in workbenchPanes) view.Root.Visibility = Visibility.Visible;
        var layout = WorkbenchLayout.Layout(width, height, workbenchPanes.Count);
        var contentHeight = layout.Tiles.Count == 0 ? height : layout.Tiles.Max(tile => tile.Y + tile.Height);
        WorkbenchHost.Width = width;
        WorkbenchHost.Height = Math.Max(contentHeight, height);
        for (var i = 0; i < workbenchPanes.Count; i++)
        {
            var tile = layout.Tiles[i];
            var view = workbenchPanes[i];
            Canvas.SetLeft(view.Root, tile.X);
            Canvas.SetTop(view.Root, tile.Y);
            view.Root.Width = tile.Width;
            view.Root.Height = tile.Height;
        }
    }

    private void WorkbenchHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (windowMode == MainWindowMode.Workbench) RelayoutWorkbench();
    }

    private void WorkbenchViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        // Viewport metrics settle after SizeChanged, including when a status banner collapses.
        // Ignore offsets and extent-only changes so arranging the canvas cannot loop.
        if (ReferenceEquals(e.OriginalSource, WorkbenchScroll)
            && (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0)) RelayoutWorkbench();
    }

    private void FadeIntoWorkbench()
    {
        WorkbenchPanel.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => WorkbenchPanel.Opacity = 1;
        WorkbenchPanel.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdateWorkbenchChrome()
    {
        if (WorkbenchProjectTitle is null) return;
        var projects = workbenchPanes.Select(pane => pane.Plan.Cwd).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        WorkbenchProjectTitle.Text = projects.Length switch { 0 => "项目工作台", 1 => ProjectName(projects[0]), _ => projects.Length + " 个项目" };
        WorkbenchProjectTitle.ToolTip = projects.Length == 0 ? null : string.Join("\n", projects);
        WorkbenchCapacity.Text = "运行中 " + CountActiveWorkbenchPanes() + " / 最多 " + WorkbenchLayout.MaxPanes;
        WorkbenchResource.Text = ResourceObservationText();
        BackToStartButton.Content = StartPageSurface.BackToStart;
        BackToStartButton.Visibility = WorkbenchLayout.ShowBackToStart(windowMode, CountActiveWorkbenchPanes()) ? Visibility.Visible : Visibility.Collapsed;
        UpdateWorkbenchAddButton();
        UpdateAttentionJumpButton();
        RefreshPaneChrome();
        RefreshWorkbenchNavigation();
    }

    private int CountActiveWorkbenchPanes() =>
        workbenchPanes.Count(pane => pane.Status is WorkbenchPaneStatus.Starting or WorkbenchPaneStatus.Running or WorkbenchPaneStatus.Waiting or WorkbenchPaneStatus.Pressure);

    private static bool IsActiveWorkbenchStatus(WorkbenchPaneStatus status) =>
        status is WorkbenchPaneStatus.Starting or WorkbenchPaneStatus.Running or WorkbenchPaneStatus.Waiting or WorkbenchPaneStatus.Pressure;

    private static string PaneWorkingDirectory(LaunchItem plan) =>
        string.IsNullOrWhiteSpace(plan.Cwd) ? plan.Workspace.Path : plan.Cwd;

    private void InitializePaneGitRefresh()
    {
        paneGitTimer.Tick += async (_, _) => await RefreshPaneGitSummariesAsync();
        void SetTimer() => paneGitTimer.IsEnabled = WorkbenchPanel.IsVisible && WindowState != WindowState.Minimized;
        WorkbenchPanel.IsVisibleChanged += (_, _) => SetTimer();
        StateChanged += (_, _) => SetTimer();
        Closed += (_, _) => paneGitTimer.Stop();
    }

    private bool CanReadPaneGit(WorkbenchPaneView pane)
    {
        if (!paneGitTimer.IsEnabled || !pane.Root.IsVisible || !IsActiveWorkbenchStatus(pane.Status) || IsRemotePlan(pane.Plan))
            return false;
        var top = Canvas.GetTop(pane.Root);
        return top < WorkbenchScroll.VerticalOffset + WorkbenchScroll.ViewportHeight
            && top + pane.Root.ActualHeight > WorkbenchScroll.VerticalOffset;
    }

    private async Task RefreshPaneGitSummariesAsync()
    {
        if (paneGitRefreshRunning || !paneGitTimer.IsEnabled) return;
        paneGitRefreshRunning = true;
        try
        {
            // Git status covers the whole directory. Shared panes need one bounded read per refresh.
            var directories = workbenchPanes.Where(CanReadPaneGit)
                .Select(pane => PaneWorkingDirectory(pane.Plan)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var directory in directories)
            {
                var targets = workbenchPanes.Where(pane => CanReadPaneGit(pane)
                    && string.Equals(PaneWorkingDirectory(pane.Plan), directory, StringComparison.OrdinalIgnoreCase))
                    .Select(pane => (Pane: pane, pane.Id)).ToArray();
                if (targets.Length == 0) continue;
                string badge;
                try
                {
                    badge = await Task.Run(() => CodeEditors.FormatGitPaneBadge(WorkspaceInsights.ReadChanges(directory)));
                }
                catch (Exception e) when (e is System.IO.IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    badge = "";
                }
                foreach (var (pane, id) in targets)
                {
                    if (pane.Id != id || !CanReadPaneGit(pane)) continue;
                    pane.GitBadge = badge;
                    SetPaneProjectTitle(pane);
                }
            }
        }
        finally { paneGitRefreshRunning = false; }
    }

    private void ClearWorkbenchTiles() => DetachStaleWorkbenchTiles([]);

    private void DetachStaleWorkbenchTiles(IReadOnlyList<LaunchItem> keep)
    {
        maximizedPaneId = null;
        focusedPaneId = null;
        var keepIds = keep.Select(plan => plan.Id).ToHashSet();
        foreach (var id in workbenchPanes.Select(pane => pane.Id).Concat(embeddedViews.Keys).Distinct().ToArray())
        {
            if (!keepIds.Contains(id)) RemoveEmbedded(id);
        }
        foreach (var pane in workbenchPanes.Where(pane => !keepIds.Contains(pane.Id)).ToArray())
            UnbindWorkbenchPaneCard(pane);
        workbenchPanes.RemoveAll(pane => !keepIds.Contains(pane.Id));
        UpdateAttentionJumpButton();
        if (WorkbenchHost is not null)
        {
            foreach (var child in WorkbenchHost.Children.OfType<UIElement>().ToArray())
            {
                if (!workbenchPanes.Any(pane => ReferenceEquals(pane.Root, child)))
                    WorkbenchHost.Children.Remove(child);
            }
        }
        if (WorkbenchNotice is not null) WorkbenchNotice.Text = "";
    }

    private void BackToStartClick(object sender, RoutedEventArgs e)
    {
#if INTEGRATION_TESTS
        workbenchLaunchFailureForChecks = null;
#endif
        ClearWorkbenchTiles();
        windowMode = MainWindowMode.StartPage;
        ApplyWindowMode();
    }

    private void AddPaneClick(object sender, RoutedEventArgs e)
    {
        if (windowMode != MainWindowMode.Workbench) return;
        var full = workbenchPanes.Count >= WorkbenchLayout.MaxPanes;
        if (full && !CanBroadcastWorkbenchInput())
        {
            ErrorText.Text = StartPageSurface.CapDenied;
            UpdateWorkbenchAddButton();
            return;
        }
        var menu = new ContextMenu();
        var addProject = new MenuItem { Header = "添加项目文件夹并启动…", IsEnabled = !full && CanEditSlots };
        addProject.Click += (_, _) => _ = GuardAsync(() => ChooseProjectFoldersAsync(launchAfterAdding: true));
        menu.Items.Add(addProject);
        var openShellHere = new MenuItem { Header = "在当前窗格目录打开命令行", IsEnabled = !full && (workbenchPanes.Count > 0 || !string.IsNullOrWhiteSpace(config.Draft.Project)) };
        openShellHere.Click += (_, _) => OpenCompanionShell();
        menu.Items.Add(openShellHere);
        var broadcast = new MenuItem { Header = BroadcastActionTitle, IsEnabled = CanBroadcastWorkbenchInput() };
        broadcast.Click += async (_, _) => await GuardAsync(OpenWorkbenchBroadcastAsync);
        menu.Items.Add(broadcast);
        menu.Items.Add(new Separator());
        foreach (var slot in AddableWorkbenchSlots())
        {
            var item = new MenuItem { Header = ProjectName(ProjectDirectory(config.Draft, slot)) + " · " + slot.DisplayName, Tag = slot.Id, IsEnabled = !full };
            item.Click += (_, _) => _ = GuardAsync(() => AddOrRestartWorkbenchSlotAsync(slot));
            menu.Items.Add(item);
        }
        menu.PlacementTarget = AddPaneButton;
        menu.Placement = PlacementMode.Bottom;
        AddPaneButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private IEnumerable<Slot> AddableWorkbenchSlots()
    {
        var running = workbenchPanes.Where(pane => IsActiveWorkbenchStatus(pane.Status)).ToArray();
        var runningSlots = running.Select(pane => pane.Plan.SourceSlotId).OfType<Guid>().ToHashSet();
        foreach (var slot in config.Draft.Slots)
        {
            if (!IsSlotReady(slot)) continue;
            if (runningSlots.Contains(slot.Id)) continue;
            var directory = string.IsNullOrWhiteSpace(slot.Directory) ? config.Draft.Project : slot.Directory;
            if (running.Any(pane => string.Equals(pane.Plan.AgentId, slot.AgentId, StringComparison.Ordinal) && MatchesSlotDirectory(pane.Plan, directory))) continue;
            yield return slot;
        }
    }

    private WorkbenchPaneView? FindExitedWorkbenchPane(Slot slot)
    {
        var bySlot = workbenchPanes.Where(pane => !IsActiveWorkbenchStatus(pane.Status) && pane.Plan.SourceSlotId == slot.Id).ToArray();
        return bySlot.Length == 1 ? bySlot[0] : null;
    }

    private static bool MatchesSlotDirectory(LaunchItem plan, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        if (SameOrContainedPath(plan.Cwd, directory) || SameOrContainedPath(plan.Workspace.Path, directory)) return true;
        return false;
    }

    private static bool SameOrContainedPath(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory)) return false;
        var full = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        var root = directory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (root.Length == 0 || full.Length == 0) return false;
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
        if (full.Length <= root.Length) return false;
        return full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private async Task AddOrRestartWorkbenchSlotAsync(Slot slot)
    {
        var exited = FindExitedWorkbenchPane(slot);
        if (exited is not null) await RestartWorkbenchPaneAsync(exited, slot);
        else await LaunchSlotsOnWorkbenchAsync([slot]);
    }

    private void ToggleMaximizeWorkbenchPane(WorkbenchPaneView pane)
    {
        if (workbenchPanes.Count <= 1) return;
        maximizedPaneId = maximizedPaneId == pane.Id ? null : pane.Id;
        RelayoutWorkbench();
        FocusWorkbenchPane(pane);
    }

    private void RestoreWorkbenchGrid()
    {
        maximizedPaneId = null;
        RelayoutWorkbench();
        RefreshPaneChrome();
    }

    private void FocusWorkbenchPane(WorkbenchPaneView pane)
    {
        if (!WorkbenchResultsIsWide && workbenchResultsDrawer)
        {
            workbenchResultsDrawer = false;ArrangeWorkbenchResults();
        }
        if (!WorkbenchNavigationIsWide && workbenchNavigationDrawer)
        {
            workbenchNavigationDrawer = false;
            ArrangeWorkbenchNavigation();
        }
        if (maximizedPaneId is { } maximized && maximized != pane.Id)
        {
            maximizedPaneId = pane.Id;
            RelayoutWorkbench();
        }
        focusedPaneId = pane.Id;
        ClearPaneAttention(pane);
        ApplyPaneFocusBorders();
        pane.Card.Focus();
        pane.Root.BringIntoView();
    }

    private void CycleWorkbenchFocus(bool backward)
    {
        var visible = workbenchPanes.Where(pane => pane.Root.Visibility == Visibility.Visible).ToArray();
        if (visible.Length == 0) return;
        var index = focusedPaneId is { } id ? Array.FindIndex(visible, pane => pane.Id == id) : -1;
        if (index < 0) index = backward ? 0 : visible.Length - 1;
        var next = (index + (backward ? -1 : 1) + visible.Length) % visible.Length;
        FocusWorkbenchPane(visible[next]);
    }

    private bool TryHandleWorkbenchFocusKey(Key key, ModifierKeys modifiers, bool isRepeat)
    {
        if (windowMode != MainWindowMode.Workbench || showingManagement) return false;
        if (modifiers == ModifierKeys.Alt && key is >= Key.D1 and <= Key.D9)
        {
            var index = (int)key - (int)Key.D1;
            if (!isRepeat && index < workbenchPanes.Count) FocusWorkbenchPane(workbenchPanes[index]);
            return true;
        }
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            if (!isRepeat && workbenchPanes.Count > 0)
            {
                var (width, height) = WorkbenchViewportSize();
                var tiles = WorkbenchLayout.Layout(width, height, workbenchPanes.Count).Tiles;
                var currentId = maximizedPaneId ?? workbenchPanes.FirstOrDefault(pane => pane.Card.IsKeyboardFocusWithin)?.Id ?? focusedPaneId;
                var current = Math.Max(0, workbenchPanes.FindIndex(pane => pane.Id == currentId));
                var dx = key == Key.Left ? -1 : key == Key.Right ? 1 : 0;
                var dy = key == Key.Up ? -1 : key == Key.Down ? 1 : 0;
                FocusWorkbenchPane(workbenchPanes[WorkbenchLayout.NavigateSpatial(tiles, current, dx, dy)]);
            }
            return true;
        }
        if (key == Key.Tab && (modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            if (!isRepeat) CycleWorkbenchFocus(modifiers.HasFlag(ModifierKeys.Shift));
            return true;
        }
        return false;
    }

    private bool TryToggleStartPageChip(ToggleButton chip)
    {
        if (chip.Tag is not Guid id) return false;
        TrySetSlotEnabled(id, chip.IsChecked != true, chip);
        return true;
    }

    private bool TryHandleStartPageKey(Key key, ModifierKeys modifiers, bool isRepeat)
    {
        if (windowMode != MainWindowMode.StartPage || modifiers != ModifierKeys.None) return false;
        if (key == Key.Space)
        {
            if (Keyboard.FocusedElement is not ToggleButton chip || chip.Tag is not Guid || AgentChipPanel is null || !Within(chip, AgentChipPanel)) return false;
            if (!isRepeat) TryToggleStartPageChip(chip);
            return true;
        }
        if (key != Key.Enter) return false;
        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            for (var current = focused; current is not null; current = LogicalTreeHelper.GetParent(current) ?? (current is Visual visual ? VisualTreeHelper.GetParent(visual) : null))
            {
                var combo = current as ComboBox ?? (current is ComboBoxItem item ? ItemsControl.ItemsControlFromItemContainer(item) as ComboBox : null);
                if (combo is not null)
                {
                    // An unhandled Enter may invoke the default launch button after PreviewKeyDown.
                    // Accept the dropdown's highlighted choice before consuming the key.
                    if (!isRepeat && combo.IsDropDownOpen)
                    {
                        var highlighted = Enumerable.Range(0, combo.Items.Count).FirstOrDefault(index => combo.ItemContainerGenerator.ContainerFromIndex(index) is ComboBoxItem { IsHighlighted: true }, -1);
                        combo.IsDropDownOpen = false;
                        if (highlighted >= 0) combo.SelectedIndex = highlighted;
                    }
                    return true;
                }
                if (ReferenceEquals(current, ProjectHomeButton))
                {
                    // Navigation is a toggle, so consume Enter before the window's default launch action.
                    if (!isRepeat) ProjectHomeClick(ProjectHomeButton, new());
                    return true;
                }
                if (current is Button && !ReferenceEquals(current, LaunchButton)) return false;
            }
        }
        if (Keyboard.FocusedElement is TextBox box && !box.IsReadOnly) return false;
        if (!LaunchButton.IsEnabled) return false;
        if (!isRepeat) LaunchClick(this, new());
        return true;
    }

    private void ApplyPaneFocusBorders()
    {
        foreach (var pane in workbenchPanes)
        {
            var focused = pane.Id == focusedPaneId;
            var attention = !focused && pane.NeedsAttention;
            pane.Root.BorderThickness = new Thickness(focused || attention ? 2 : 1);
            pane.Root.SetResourceReference(Border.BorderBrushProperty, focused ? "Accent" : attention ? "StatusWait" : "Line");
        }
        RefreshWorkbenchNavigation();
    }

    private void BindWorkbenchPaneCard(WorkbenchPaneView pane)
    {
        UnbindWorkbenchPaneCard(pane);
        pane.BoundCard = pane.Card;
        pane.OnCardAttention = () =>
        {
            if (windowMode != MainWindowMode.Workbench || !IsActiveWorkbenchStatus(pane.Status) || focusedPaneId == pane.Id) return;
            SetPaneAttention(pane, true);
        };
        pane.OnCardInteract = () => ClearPaneAttention(pane);
        pane.OnCardViewport = () =>
        {
            pane.LastOutputAt = DateTimeOffset.UtcNow;
            pane.PromptCheckedForCurrentIdle = false;
        };
        pane.Card.AttentionSignaled += pane.OnCardAttention;
        pane.Card.UserInteracted += pane.OnCardInteract;
        pane.Card.ViewportChanged += pane.OnCardViewport;
    }

    private static void UnbindWorkbenchPaneCard(WorkbenchPaneView pane)
    {
        if (pane.BoundCard is not { } card) return;
        if (pane.OnCardAttention is { } onAttn) card.AttentionSignaled -= onAttn;
        if (pane.OnCardInteract is { } onInteract) card.UserInteracted -= onInteract;
        if (pane.OnCardViewport is { } onView) card.ViewportChanged -= onView;
        pane.BoundCard = null;
        pane.OnCardAttention = null;
        pane.OnCardInteract = null;
        pane.OnCardViewport = null;
    }

    private void SetPaneAttention(WorkbenchPaneView pane, bool needsAttention)
    {
        if (pane.NeedsAttention == needsAttention) return;
        pane.NeedsAttention = needsAttention;
        pane.AttentionBadge.Visibility = needsAttention ? Visibility.Visible : Visibility.Collapsed;
        ApplyPaneFocusBorders();
        UpdateAttentionJumpButton();
    }

    private void ClearPaneAttention(WorkbenchPaneView pane) => SetPaneAttention(pane, false);

    private void UpdateAttentionJumpButton()
    {
        if (AttentionJumpButton is null) return;
        var waiting = workbenchPanes.Where(p => p.NeedsAttention && IsActiveWorkbenchStatus(p.Status)).ToArray();
        if (windowMode != MainWindowMode.Workbench || waiting.Length == 0)
        {
            AttentionJumpButton.Visibility = Visibility.Collapsed;
            return;
        }
        AttentionJumpButton.Content = $"{waiting.Length} 个待确认";
        AttentionJumpButton.ToolTip = "点击聚焦待确认窗格：" + string.Join("、", waiting.Select(p => p.Plan.Name));
        AttentionJumpButton.SetResourceReference(Control.BackgroundProperty, "StatusWaitBg");
        AttentionJumpButton.SetResourceReference(Control.BorderBrushProperty, "StatusWait");
        AttentionJumpButton.SetResourceReference(Control.ForegroundProperty, "StatusWaitInk");
        AttentionJumpButton.Visibility = Visibility.Visible;
    }

    private void JumpToAttentionPaneClick(object sender, RoutedEventArgs e)
    {
        var target = workbenchPanes.FirstOrDefault(p => p.NeedsAttention && IsActiveWorkbenchStatus(p.Status));
        if (target is null) { UpdateAttentionJumpButton(); return; }
        FocusWorkbenchPane(target);
    }

    private void EvaluateIdlePanePrompts()
    {
        if (windowMode != MainWindowMode.Workbench) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var pane in workbenchPanes)
        {
            if (pane.NeedsAttention || pane.PromptCheckedForCurrentIdle || pane.LastOutputAt == default) continue;
            if (!IsActiveWorkbenchStatus(pane.Status) || focusedPaneId == pane.Id) continue;
            if (now - pane.LastOutputAt < TimeSpan.FromMilliseconds(1500)) continue;
            pane.PromptCheckedForCurrentIdle = true;
            if (pane.Card.Applied is { } applied && TerminalAttention.LooksLikePrompt(applied))
                SetPaneAttention(pane, true);
        }
    }

    private (CommandSpec Shell, string Cwd) ResolveCompanionShellSpec(WorkbenchPaneView? sourcePane = null)
    {
        var target = sourcePane
            ?? (focusedPaneId is { } fid ? workbenchPanes.FirstOrDefault(p => p.Id == fid) : null)
            ?? workbenchPanes.FirstOrDefault();
        var cwd = target is null ? config.Draft.Project : PaneWorkingDirectory(target.Plan);
        var exe = ResolveLocalShellExecutable();
        return (new CommandSpec(exe, [], "exe"), cwd);
    }

    private static string ResolveLocalShellExecutable()
    {
        var pwsh = Commands.DiscoverInstalls("pwsh", Commands.InstallSearchDirs()).FirstOrDefault(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(pwsh) && System.IO.File.Exists(pwsh)) return pwsh;
        var winPs = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (System.IO.File.Exists(winPs)) return winPs;
        var comSpec = Environment.GetEnvironmentVariable("ComSpec");
        if (!string.IsNullOrWhiteSpace(comSpec) && System.IO.File.Exists(comSpec)) return comSpec;
        return System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
    }

    private void OpenCompanionShellClick(object sender, RoutedEventArgs e) => OpenCompanionShell();

    private void OpenCompanionShell(WorkbenchPaneView? sourcePane = null)
    {
        try
        {
            var (shell, cwd) = ResolveCompanionShellSpec(sourcePane);
            if (string.IsNullOrWhiteSpace(cwd) || !System.IO.Directory.Exists(cwd))
                throw new System.IO.IOException("当前没有可用的工作目录，请先确认项目文件夹存在。");
            var wt = discoveredTerminals.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && System.IO.File.Exists(p));
            if (!string.IsNullOrWhiteSpace(wt))
            {
                var psi = new System.Diagnostics.ProcessStartInfo(wt) { UseShellExecute = false, WorkingDirectory = cwd };
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(cwd);
                System.Diagnostics.Process.Start(psi)?.Dispose();
            }
            else
            {
                var psi = new System.Diagnostics.ProcessStartInfo(shell.Executable) { UseShellExecute = true, WorkingDirectory = cwd };
                System.Diagnostics.Process.Start(psi)?.Dispose();
            }
            ErrorText.Text = "";
            ProgressText.Text = "已在工作目录打开命令行：" + ProjectName(cwd);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            ErrorText.Text = "无法打开命令行：" + ex.Message;
        }
    }

    private void SetWorkbenchPaneStatus(WorkbenchPaneView pane, WorkbenchPaneStatus status, string? reason = null)
    {
        pane.Status = status;
        if (reason is not null) pane.ExitReason = reason;
        var exited = status == WorkbenchPaneStatus.Exited;
        if (!IsActiveWorkbenchStatus(status)) ClearPaneAttention(pane);
        pane.StopButton.Visibility = exited ? Visibility.Collapsed : Visibility.Visible;
        pane.ExitOverlay.Visibility = exited ? Visibility.Visible : Visibility.Collapsed;
        if (exited && embeddedViews.TryGetValue(pane.Id, out var embedded)) SetConnectingHint(embedded, false);
        pane.ExitReasonText.Text = pane.ExitReason;
        pane.RestartButton.Content = StartPageSurface.RestartPane;
        var brush = status switch
        {
            WorkbenchPaneStatus.Running => "StatusOk",
            WorkbenchPaneStatus.Exited => "StatusBad",
            _ => "StatusWait"
        };
        pane.StatusDot.SetResourceReference(Shape.FillProperty, brush);
        RefreshPaneChrome();
        UpdateWorkbenchChrome();
    }

    private void RefreshPaneChrome()
    {
        for (var i = 0; i < workbenchPanes.Count; i++)
        {
            var pane = workbenchPanes[i];
            var remote = pane.Plan.RemoteExecution is not null;
            pane.TitleText.Text = pane.Plan.Name;
            SetPaneProjectTitle(pane);
            var tip = pane.Plan.Name + "\n" + PaneWorkingDirectory(pane.Plan);
            pane.TitleText.ToolTip = tip;
            pane.TitleProjectText.ToolTip = tip;
            pane.PlaceText.Text = remote ? "远程" : "本机";
            pane.PlaceText.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void SetPaneProjectTitle(WorkbenchPaneView pane)
    {
        var project = ProjectName(PaneWorkingDirectory(pane.Plan));
        pane.TitleProjectText.Text = pane.GitBadge.Length > 0 && IsActiveWorkbenchStatus(pane.Status)
            ? $"{project} · {pane.GitBadge}" : project;
    }

    private async Task InterruptWorkbenchPaneAsync(WorkbenchPaneView pane)
    {
        if (!IsActiveWorkbenchStatus(pane.Status)) return;
        if (embeddedViews.TryGetValue(pane.Id, out var view) && view.Client is { } client)
        {
            await client.SendInputAsync(new byte[] { 3 }, view.Stop.Token);
            ProgressText.Text = "已发送 Ctrl+C，正在等待 Agent 响应；任务状态仍由后台确认。";
        }
        else ErrorText.Text = "终端尚未连接，请先重新连接后再中断。";
    }

    private async void CloseWorkbenchPane(WorkbenchPaneView pane) => await GuardAsync(() => CloseProjectTerminalAsync(pane.Id));

    private void OpenPaneMenu(WorkbenchPaneView pane, Button owner)
    {
        var menu = new ContextMenu();
        var command = pane.Plan.Command.Executable + (pane.Plan.Command.Arguments.Length == 0 ? "" : " " + string.Join(" ", pane.Plan.Command.Arguments));
        var cwd = PaneWorkingDirectory(pane.Plan);
        menu.Items.Add(new MenuItem { Header = "命令：" + command, IsEnabled = false });
        menu.Items.Add(new MenuItem { Header = "路径：" + cwd, IsEnabled = false });
        menu.Items.Add(new Separator());
        var openShell = new MenuItem { Header = "在此目录打开命令行", IsEnabled = !string.IsNullOrWhiteSpace(cwd) };
        openShell.Click += (_, _) => OpenCompanionShell(pane);
        menu.Items.Add(openShell);
        var hasLocalDirectory = !IsRemotePlan(pane.Plan) && !string.IsNullOrWhiteSpace(cwd);
        var changes = new MenuItem { Header = "查看代码改动…", IsEnabled = hasLocalDirectory };
        changes.Click += async (_, _) => await GuardAsync(() => ShowDirectoryChangesAsync(pane.Plan.Name, cwd));
        menu.Items.Add(changes);
        var editor = new MenuItem { Header = "在编辑器中打开", IsEnabled = hasLocalDirectory, ToolTip = "在代码编辑器中打开工作目录，未安装编辑器时打开资源管理器" };
        editor.Click += async (_, _) => await GuardAsync(() => Task.Run(() =>
        {
            if (!System.IO.Directory.Exists(cwd)) throw new System.IO.DirectoryNotFoundException("工作目录不存在或无法访问：" + cwd);
            CodeEditors.LaunchEditorOrReveal(cwd);
        }));
        menu.Items.Add(editor);
        var openFolder = new MenuItem { Header = "打开所在文件夹", IsEnabled = !string.IsNullOrWhiteSpace(cwd) };
        openFolder.Click += async (_, _) => await GuardAsync(() => Task.Run(() => CodeEditors.OpenDirectoryInExplorer(cwd)));
        menu.Items.Add(openFolder);
        menu.Items.Add(new Separator());
        if (maximizedPaneId == pane.Id)
        {
            var restore = new MenuItem { Header = "回到网格" };
            restore.Click += (_, _) => RestoreWorkbenchGrid();
            menu.Items.Add(restore);
        }
        var close = new MenuItem { Header = "结束任务并关闭", ToolTip = "结束此项目的 Agent 和工具进程，保留项目文件与历史记录。" };
        var export = TranscriptMenuItem(pane.Id);
        export.IsEnabled = embeddedViews.TryGetValue(pane.Id, out var terminal) && terminal.Card.Applied is not null;
        if (terminal is not null && terminal.Toolbar.Visibility == Visibility.Collapsed)
        {
            var terminalActions = new MenuItem { Header = "终端操作" };
            terminal.AddTerminalCommands(terminalActions);
            menu.Items.Add(terminalActions);
        }
        menu.Items.Add(export);
        close.Click += (_, _) => CloseWorkbenchPane(pane);
        menu.Items.Add(close);
        menu.PlacementTarget = owner;
        menu.Placement = PlacementMode.Bottom;
        owner.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void SyncWorkbenchPanesFromStatus()
    {
        EvaluateIdlePanePrompts();
        if (workbenchPanes.Count == 0 || status?.Entries is not { Length: > 0 } entries) return;
        var changed = false;
        foreach (var pane in workbenchPanes)
        {
            var entry = entries.FirstOrDefault(item => item.Plan.Id == pane.Id);
            if (entry is null) continue;
            var mapped = MapControlEntryStatus(entry);
            var reason = mapped == WorkbenchPaneStatus.Exited
                ? (string.IsNullOrWhiteSpace(entry.Detail) ? (entry.ExitCode is { } code ? "退出码 " + code : "已退出") : entry.Detail)
                : pane.ExitReason;
            if (pane.Status == mapped && pane.ExitReason == reason) continue;
            pane.Status = mapped;
            pane.ExitReason = reason;
            changed = true;
        }
        if (!changed) return;
        foreach (var pane in workbenchPanes) SetWorkbenchPaneStatus(pane, pane.Status, pane.ExitReason);
    }

    private static WorkbenchPaneStatus MapControlEntryStatus(ControlEntry entry) => Store.IsTerminal(entry) ? WorkbenchPaneStatus.Exited : entry.State switch
    {
        "Pending" or "Creating" => WorkbenchPaneStatus.Starting,
        "Started" or "Running" => WorkbenchPaneStatus.Running,
        "Waiting" => WorkbenchPaneStatus.Waiting,
        "Pressure" => WorkbenchPaneStatus.Pressure,
        _ => WorkbenchPaneStatus.Waiting
    };

    private async Task RestartWorkbenchPaneAsync(WorkbenchPaneView pane, Slot? slot = null)
    {
        var draft = config.Draft;
        var target = draft.Slots.FirstOrDefault(item => item.Id == pane.Plan.SourceSlotId);
        if (target is null || slot is not null && slot.Id != target.Id
            || taskBook?.Attempts.Any(run => run.AttemptId == pane.Id) == true)
        {
            ErrorText.Text = "无法重新启动：原任务或项目配置不能准确对应。队列任务请从任务卡重新入队或续接；已删除的项目请从项目列表核对后启动。原窗格已保留。";
            return;
        }
        var source = target.Copy();
        var directory = string.IsNullOrWhiteSpace(source.Directory) ? draft.Project : source.Directory;
        var revision = draft.Revision;
        var customs = config.CustomAgents.ToArray();
        bool matches;
        try
        {
            matches = await Task.Run(() => !IsRemoteSlot(source) && source.AgentId == pane.Plan.AgentId
                && PhysicalDirectory.Resolve(directory).Key == PhysicalDirectory.Resolve(pane.Plan.Cwd).Key
                && PhysicalDirectory.Workspace(directory).Key == pane.Plan.Workspace.Key
                && SameCommand(Commands.Resolve(source.AgentId, source.Current, customs), pane.Plan.Command));
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorText.Text = "无法核对原目录或程序，请从任务卡或项目列表检查后重新启动。原窗格已保留。 " + e.Message;
            return;
        }
        if (!matches || !ReferenceEquals(draft, config.Draft) || draft.Revision != revision || !draft.Slots.Contains(target)
            || target.AgentId != source.AgentId || target.Directory != source.Directory || target.Current.Executable != source.Current.Executable
            || !target.Current.Arguments.SequenceEqual(source.Current.Arguments)
            || (string.IsNullOrWhiteSpace(target.Directory) ? draft.Project : target.Directory) != directory)
        {
            ErrorText.Text = "无法重新启动：原项目目录、Agent 或参数已变化，或原独立目录无法与当前配置对应。请从任务卡重新入队或续接，或到项目列表核对配置后启动。原窗格已保留。";
            return;
        }
        await LaunchSlotsOnWorkbenchAsync([target], pane);
    }

    private Task LaunchSlotsOnWorkbenchAsync(IReadOnlyList<Slot> slots, WorkbenchPaneView? replace = null)
    {
        if (slots.Count == 0) return Task.CompletedTask;
        if (closeRequested || busy || queuePumping || launchFinalizing || launchCancellation != null || !cancelTask.IsCompleted || readOnly || submittedAttempts.Length > 0)
        {
            ErrorText.Text = "当前不能启动新的窗格，请稍后再试。";
            return Task.CompletedTask;
        }
        if (config.EmbeddedTerminal && replace is null && workbenchPanes.Count + slots.Count > WorkbenchLayout.MaxPanes)
        {
            ErrorText.Text = StartPageSurface.CapDenied;
            UpdateWorkbenchChrome();
            return Task.CompletedTask;
        }
        launchCancellation = new();
        SetBusy(true);
        ErrorText.Text = "";
        return launchTask = LaunchSlotsOnWorkbenchCoreAsync(slots, replace, launchCancellation.Token);
    }

    private async Task LaunchSlotsOnWorkbenchCoreAsync(IReadOnlyList<Slot> slots, WorkbenchPaneView? replace, CancellationToken ct)
    {
        // The caller must publish ownership before preparation can show a modal dialog.
        await Task.Yield();
        try
        {
            ct.ThrowIfCancellationRequested();
            var draft = SelectedLaunchDraft();
            var ids = slots.Select(slot => slot.Id).ToHashSet();
            foreach (var item in draft.Slots) item.Enabled = ids.Contains(item.Id) && !SlotIsRunning(item.Id);
            if (!draft.Slots.Any(item => item.Enabled)) { ProgressText.Text = "所选项目已在运行，请打开已有终端。";return; }
#if INTEGRATION_TESTS
            if (workbenchLaunchPreparationForChecks is { } prepare) await prepare(ct);
            ct.ThrowIfCancellationRequested();
            if (workbenchLaunchFailureForChecks is { Length: > 0 } failure)
            {
                workbenchLaunchFailureForChecks = null;
                throw new InvalidOperationException(failure);
            }
#endif
            await LaunchPreparedDraftAsync(draft, slots.Count, replace);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PresentWorkbenchLaunchFailure(ex.Message);
            return;
        }
        finally { await FinishLaunchAsync(); }
    }

    private void PresentWorkbenchLaunchFailure(string reason)
    {
        ErrorText.Text = string.IsNullOrWhiteSpace(reason) ? "无法启动新的窗格。" : reason;
        UpdateWorkbenchChrome();
    }

    private void ShowPartialLaunchNotice(int started, int requested, string reason)
    {
        if (started < 1 || started >= requested) return;
        WorkbenchNotice.Text = StartPageSurface.PartialLaunchLine(started, requested - started, reason);
        WorkbenchNotice.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
    }

#if INTEGRATION_TESTS
    private string? workbenchLaunchFailureForChecks;
    private ModifierKeys? previewModifiersForChecks;
    private bool suppressLaunchForChecks;
    private int startPageLaunchClicksForChecks;

    private KeyEventArgs RaiseWindowPreviewKeyDownForChecks(Key key, ModifierKeys modifiers, bool imeProcessed = false)
    {
        var source = PresentationSource.FromVisual(this)
            ?? throw new InvalidOperationException("窗口尚未挂到 PresentationSource，无法触发 PreviewKeyDown。");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        if (imeProcessed)
        {
            // WPF exposes these input-manager transitions only internally. Produce the real Key/ImeProcessedKey pair.
            var mark = typeof(KeyEventArgs).GetMethod("MarkImeProcessed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("WPF 无法构造输入法处理后的按键。");
            mark.Invoke(args, null);
        }
        previewModifiersForChecks = modifiers;
        try
        {
            RaiseEvent(args);
        }
        finally
        {
            previewModifiersForChecks = null;
        }
        return args;
    }

    private async Task FocusElementForChecksAsync(IInputElement element)
    {
        if (!element.Focus()) throw new InvalidOperationException("无法把焦点放到目标控件。" + System.Text.Json.JsonSerializer.Serialize(new
        {
            Window = WindowDiagnosticsForChecks(), Target = element.GetType().Name,
            element.Focusable, Visible = (element as UIElement)?.IsVisible, element.IsEnabled, CurrentFocus = Keyboard.FocusedElement?.GetType().Name
        }));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
    }

    private void ResetWorkbenchForChecks()
    {
        workbenchLaunchFailureForChecks = null;
        previewModifiersForChecks = null;
        suppressLaunchForChecks = false;
        startPageLaunchClicksForChecks = 0;
        ClearWorkbenchTiles();
        windowMode = MainWindowMode.StartPage;
        WorkbenchPanel.BeginAnimation(OpacityProperty, null);
        WorkbenchPanel.Opacity = 1;
        ApplyWindowMode();
    }

    private void SetWorkbenchPaneStatusForChecks(Guid id, WorkbenchPaneStatus status, string? reason = null)
    {
        SetWorkbenchPaneStatus(workbenchPanes.Single(item => item.Id == id), status, reason);
        RelayoutWorkbench();
    }
#endif

    private int CountReadySelected() =>
        config.Draft.Slots.Count(slot => slot.Enabled && IsSlotReady(slot) && !SlotIsRunning(slot.Id));

    private bool IsSlotReady(Slot slot) =>
        !IsRemoteSlot(slot) && Agents.IsSupported(slot.AgentId, config.CustomAgents) && chipStatus.TryGetValue(slot.Id, out var status) && status.Ready;

    private string SlotChipReason(Slot slot) =>
        IsRemoteSlot(slot) ? LocalOnlyMessage : chipStatus.TryGetValue(slot.Id, out var status) ? status.Reason : (commandsChecking ? "正在检查" : "暂不清楚");

    private int? RemainingCapacity(int alreadySelected)
    {
        if(status?.Ok!=true)return null;
        var memory=status.Memory??MissingResourceSample();
        if(config.Draft.Resource.Mode!=ResourcePolicy.UnlimitedMode&&!ResourcePolicy.IsSampleValid(memory))return null;
        var active = status.Entries?.Count(entry => entry.Plan.Kind == "agent" && !IsRemotePlan(entry.Plan) && !Store.IsTerminal(entry)) ?? 0;
        var room = Math.Max(0, WorkbenchLayout.MaxPanes - active - alreadySelected);
        var remaining = 0;
        for (var extra = 1; extra <= room; extra++)
        {
            var draft = SelectedLaunchDraft();
            var enabled = draft.Slots.Count(slot => slot.Enabled);
            while (draft.Slots.Count(slot => slot.Enabled) < enabled + extra)
                draft.Slots.Add(new Slot { Enabled = true, AgentId = draft.Slots.FirstOrDefault()?.AgentId ?? "omp" });
            var decision = DecideAdmission(draft, memory, status.Entries, budgets: status.Budgets);
            if (!decision.Launchable) break;
            remaining = extra;
        }
        return remaining;
    }

    private void RenderAgentChips() => RenderProjectRows();

    private bool TrySetSlotEnabled(Guid id, bool enable, ToggleButton? chip)
    {
        var slot = config.Draft.Slots.FirstOrDefault(item => item.Id == id);
        if (slot is null) return false;
        if (enable)
        {
            if (!IsSlotReady(slot) || !StartPageSurface.CanSelect(config.Draft.Slots.Count(item => item.Enabled && item.Id != id && IsSlotReady(item)), IsSlotReady(slot)))
            {
                if (IsSlotReady(slot)) capDeniedSticky = true;
                if (chip is not null && chip.IsChecked != false)
                {
                    var previous = rendering;
                    rendering = true;
                    chip.IsChecked = false;
                    rendering = previous;
                }
                UpdateLaunch();
                return false;
            }
        }
        capDeniedSticky = false;
        return Edit(draft =>
        {
            var target = draft.Slots.Single(item => item.Id == id);
            if (string.IsNullOrWhiteSpace(target.Directory) && !string.IsNullOrWhiteSpace(draft.Project)) target.Directory = draft.Project;
            target.Enabled = enable;
        });
    }

#if INTEGRATION_TESTS
    private void TrySelectOverCapReadyAgent()
    {
        var candidate = config.Draft.Slots.FirstOrDefault(slot => !slot.Enabled && IsSlotReady(slot));
        if (candidate is null) return;
        var chip = FindLogical(AgentChipPanel).OfType<ToggleButton>().FirstOrDefault(button => button.Tag is Guid id && id == candidate.Id);
        if (chip is null) return;
        chip.IsChecked = true;
    }
#endif
}
