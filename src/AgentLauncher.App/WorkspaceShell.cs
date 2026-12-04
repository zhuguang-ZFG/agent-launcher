using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AgentLauncher.App;

// Navigation changes the view only. Page services own their lifecycle explicitly.
internal sealed class WorkspaceShell : ContentControl
{
    private sealed class WorkspacePage(string title, string group, string description, Func<UIElement> factory)
    {
        public string Title { get; } = title;
        public string Group { get; } = group;
        public string Description { get; } = description;
        public Func<UIElement> Factory { get; } = factory;
        public UIElement? View { get; set; }
        public ToggleButton? Button { get; set; }
        public override string ToString() => Title;
    }

    private readonly List<WorkspacePage> pages = [];
    private readonly Grid layout = new();
    private readonly StackPanel navigation = new();
    private readonly List<(string Group, TextBlock Label)> groupLabels = [];
    private readonly Border sidebar = new();
    private readonly TextBox pageSearch = new() { MinHeight = 32, Padding = new(8, 5, 8, 5), Margin = new(4, 0, 4, 16) };
    private readonly TextBlock noMatches = new() { Text = "没有匹配页面", FontSize = 12, Margin = new(12, 8, 8, 8), Visibility = Visibility.Collapsed };
    private readonly Button navigationToggle = new() { MinHeight = 28, Padding = new(8, 4, 8, 4), Margin = new(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly ComboBox selector = new() { MinHeight = 32, MinWidth = 160, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock heading = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock description = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private readonly TextBlock navigationError = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly DockPanel contentArea = new();
    private readonly bool compact;
    private int selectedIndex = -1;
    private bool selecting;
    private bool navigationCollapsed;

    public WorkspaceShell(bool compact = false)
    {
        this.compact = compact;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        layout.ColumnDefinitions.Add(new() { Width = new(180) });
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        sidebar.Padding = new(8, 16, 8, 12);
        sidebar.BorderThickness = new(0, 0, 1, 0);
        sidebar.SetResourceReference(Border.BackgroundProperty, "RailSurface");
        sidebar.SetResourceReference(Border.BorderBrushProperty, "Line");
        var navigationArea = new DockPanel();
        Hint.SetText(pageSearch, "查找页面");
        AutomationProperties.SetName(pageSearch, "查找工作页面");
        pageSearch.TextChanged += (_, _) => FilterNavigation();
        DockPanel.SetDock(pageSearch, Dock.Top); navigationArea.Children.Add(pageSearch);
        var navigationBody = new StackPanel(); navigationBody.Children.Add(navigation);
        noMatches.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); navigationBody.Children.Add(noMatches);
        navigationArea.Children.Add(new ScrollViewer { Content = navigationBody, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        sidebar.Child = navigationArea;
        layout.Children.Add(sidebar);
        Grid.SetColumn(contentArea, 1);
        contentArea.Margin = new(16, 12, 0, 0);
        var header = new StackPanel { Margin = new(0, 0, 0, 12) };
        selector.SelectionChanged += (_, _) => { if (!selecting && selector.SelectedIndex >= 0) TrySelectPage(selector.SelectedIndex); };
        AutomationProperties.SetName(selector, "选择工作页面");
        selector.Margin = new(0, 0, 0, 4);
        var titleRow = new DockPanel();
        navigationToggle.Style = (Style)Application.Current.FindResource("QuietButton");
        AutomationProperties.SetName(navigationToggle, "展开或收起工作页面导航");
        navigationToggle.Click += (_, _) => { navigationCollapsed = !navigationCollapsed; AdaptLayout(); };
        DockPanel.SetDock(navigationToggle, Dock.Right); titleRow.Children.Add(navigationToggle);
        var titles = new StackPanel(); titles.Children.Add(selector); titles.Children.Add(heading); titleRow.Children.Add(titles);
        header.Children.Add(titleRow);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        header.Children.Add(description);
        navigationError.SetResourceReference(TextBlock.ForegroundProperty, "ErrorInk");
        AutomationProperties.SetName(navigationError, "页面导航错误");
        AutomationProperties.SetLiveSetting(navigationError, AutomationLiveSetting.Assertive);
        header.Children.Add(navigationError);
        DockPanel.SetDock(header, Dock.Top);
        contentArea.Children.Add(header);
        contentArea.Children.Add(body);
        layout.Children.Add(contentArea);
        Content = layout;
        SizeChanged += (_, _) => AdaptLayout();
        Loaded += (_, _) => { AdaptLayout(); if (selectedIndex < 0 && pages.Count > 0) TrySelectPage(0); };
        AdaptLayout();
    }

    public int PageCount => pages.Count;
    public string[] PageTitles => pages.Select(page => page.Title).ToArray();
    public UIElement? SelectedContent => selectedIndex >= 0 ? pages[selectedIndex].View : null;
    public bool IsCompactNavigation => sidebar.Visibility != Visibility.Visible;
    public int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            if (value < 0 || value >= pages.Count) throw new ArgumentOutOfRangeException(nameof(value));
            if (selecting) return;
            var page = pages[value];
            // Create before publishing selection so failure leaves the previous page usable.
            page.View ??= page.Factory();
            selecting = true;
            try
            {
                selectedIndex = value;
                selector.SelectedIndex = value;
                heading.Text = page.Title;
                description.Text = page.Description;
                description.Visibility = page.Description.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                foreach (var candidate in pages) if (candidate.Button is { } button) button.IsChecked = ReferenceEquals(candidate, page);
                body.Content = page.View;
                navigationError.Text = ""; navigationError.Visibility = Visibility.Collapsed;
            }
            finally { selecting = false; }
        }
    }

    public void AddPage(string title, string group, string description, Func<UIElement> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (pages.Any(page => page.Title == title)) throw new ArgumentException("页面名称不能重复。", nameof(title));
        var page = new WorkspacePage(title, group, description, factory);
        if (pages.Count == 0 || pages[^1].Group != group)
        {
            var label = new TextBlock { Text = group, FontSize = 12, Margin = new(12, pages.Count == 0 ? 0 : 20, 8, 8) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            navigation.Children.Add(label);
            groupLabels.Add((group, label));
        }
        var index = pages.Count;
        var button = new ToggleButton
        {
            Content = new TextBlock { Text = title, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis },
            Style = (Style)Application.Current.FindResource("WorkspaceNavButton"),
            ToolTip = description,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36,
            Margin = new(0, 0, 0, 2)
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => TrySelectPage(index);
        page.Button = button;
        pages.Add(page);
        navigation.Children.Add(button);
        selector.Items.Add(page);
        FilterNavigation();
    }

    public void NavigateTo(string title)
    {
        var index = pages.FindIndex(page => page.Title == title);
        if (index < 0) throw new ArgumentException("未找到页面。", nameof(title));
        SelectedIndex = index;
    }

    private void TrySelectPage(int index)
    {
        try { SelectedIndex = index; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            selecting = true;
            try
            {
                selector.SelectedIndex = selectedIndex;
                for (var i = 0; i < pages.Count; i++) if (pages[i].Button is { } button) button.IsChecked = i == selectedIndex;
                navigationError.Text = $"无法打开「{pages[index].Title}」：{error.Message}。可继续使用当前页面，或重新选择后重试。";
                navigationError.Visibility = Visibility.Visible;
            }
            finally { selecting = false; }
        }
    }

    private void AdaptLayout()
    {
        var narrow = compact || ActualWidth < 860;
        var hideSidebar = narrow || navigationCollapsed;
        sidebar.Visibility = hideSidebar ? Visibility.Collapsed : Visibility.Visible;
        selector.Visibility = hideSidebar ? Visibility.Visible : Visibility.Collapsed;
        navigationToggle.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        navigationToggle.Content = navigationCollapsed ? "展开导航" : "收起导航";
        layout.ColumnDefinitions[0].Width = new(hideSidebar ? 0 : 180);
        contentArea.Margin = new(hideSidebar ? 0 : 16, compact ? 0 : 12, 0, 0);
        heading.Visibility = hideSidebar ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FilterNavigation()
    {
        var query = pageSearch.Text.Trim();
        foreach (var page in pages)
            if (page.Button is { } button) button.Visibility = query.Length == 0
                || page.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || page.Group.Contains(query, StringComparison.CurrentCultureIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (group, label) in groupLabels)
            label.Visibility = pages.Any(page => page.Group == group && page.Button?.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        noMatches.Visibility = pages.Count > 0 && pages.All(page => page.Button?.Visibility != Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
    }
}
