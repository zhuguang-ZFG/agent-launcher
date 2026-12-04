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
    private readonly Border sidebar = new();
    private readonly ComboBox selector = new() { MinHeight = 36, MinWidth = 160, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock heading = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock description = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private readonly DockPanel contentArea = new();
    private readonly bool compact;
    private int selectedIndex = -1;
    private bool selecting;

    public WorkspaceShell(bool compact = false)
    {
        this.compact = compact;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        layout.ColumnDefinitions.Add(new() { Width = new(180) });
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        sidebar.Padding = new(8, 12, 8, 12);
        sidebar.BorderThickness = new(0, 0, 1, 0);
        sidebar.SetResourceReference(Border.BackgroundProperty, "RailSurface");
        sidebar.SetResourceReference(Border.BorderBrushProperty, "Line");
        sidebar.Child = new ScrollViewer { Content = navigation, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        layout.Children.Add(sidebar);
        Grid.SetColumn(contentArea, 1);
        contentArea.Margin = new(16, 12, 0, 0);
        var header = new StackPanel { Margin = new(0, 0, 0, 16) };
        selector.SelectionChanged += (_, _) => { if (!selecting && selector.SelectedIndex >= 0) SelectedIndex = selector.SelectedIndex; };
        AutomationProperties.SetName(selector, "选择工作页面");
        selector.Margin = new(0, 0, 0, 12);
        header.Children.Add(selector);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        header.Children.Add(heading);
        header.Children.Add(description);
        DockPanel.SetDock(header, Dock.Top);
        contentArea.Children.Add(header);
        contentArea.Children.Add(body);
        layout.Children.Add(contentArea);
        Content = layout;
        SizeChanged += (_, _) => AdaptLayout();
        Loaded += (_, _) => { AdaptLayout(); if (selectedIndex < 0 && pages.Count > 0) SelectedIndex = 0; };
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
            var label = new TextBlock { Text = group, FontSize = 12, Margin = new(8, pages.Count == 0 ? 0 : 20, 8, 8) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            navigation.Children.Add(label);
        }
        var index = pages.Count;
        var button = new ToggleButton
        {
            Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            Style = (Style)Application.Current.FindResource("WorkspaceNavButton"),
            ToolTip = description,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36,
            Margin = new(0, 0, 0, 4)
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => SelectedIndex = index;
        page.Button = button;
        pages.Add(page);
        navigation.Children.Add(button);
        selector.Items.Add(page);
    }

    public void NavigateTo(string title)
    {
        var index = pages.FindIndex(page => page.Title == title);
        if (index < 0) throw new ArgumentException("未找到页面。", nameof(title));
        SelectedIndex = index;
    }

    private void AdaptLayout()
    {
        var narrow = compact || ActualWidth < 860;
        sidebar.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        selector.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        layout.ColumnDefinitions[0].Width = new(narrow ? 0 : 180);
        contentArea.Margin = new(narrow ? 0 : 16, compact ? 0 : 12, 0, 0);
        heading.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }
}
