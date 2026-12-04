using System.Windows;
using System.Windows.Controls;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private bool startPageNavigationExpanded = true;

    private void StartPageNavigationToggleClick(object sender, RoutedEventArgs e)
    {
        startPageNavigationExpanded = !startPageNavigationExpanded;
        StartPageLayoutChanged(this, new());
    }

    // Reflow the same controls so navigation identities, handlers and focus survive resizing.
    private void StartPageLayoutChanged(object sender, RoutedEventArgs e)
    {
        if (StartPageNavigation is null || StartPageScroll is null || StartPageBrandName is null) return;
        var wide = StartPagePanel.ActualWidth >= 1040;
        StartPageNavigationColumn.Width = new GridLength(wide && startPageNavigationExpanded ? 180 : 0);
        StartPageNavigation.Visibility = !wide || startPageNavigationExpanded ? Visibility.Visible : Visibility.Collapsed;
        StartPageNavigationToggle.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        StartPageNavigationToggle.Content = startPageNavigationExpanded ? "收起导航" : "展开导航";
        Grid.SetColumnSpan(StartPageNavigation, wide ? 1 : 2);
        Grid.SetRowSpan(StartPageNavigation, wide ? 2 : 1);
        Grid.SetColumn(StartPageScroll, wide ? 1 : 0);
        Grid.SetColumnSpan(StartPageScroll, wide ? 1 : 2);
        Grid.SetRow(StartPageScroll, wide ? 0 : 1);
        Grid.SetRowSpan(StartPageScroll, wide ? 2 : 1);
        StartPageNavigation.BorderThickness = wide ? new Thickness(0, 0, 1, 0) : new Thickness(0, 0, 0, 1);
        StartPageNavigation.Padding = wide ? new Thickness(8, 16, 8, 12) : new Thickness(12, 6, 12, 2);
        StartPageNavigationItems.Orientation = wide ? Orientation.Vertical : Orientation.Horizontal;
        StartPageNavigationLabel.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        StartPageNavigationFootnote.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        foreach (var control in StartPageNavigationItems.Children.OfType<Control>())
        {
            control.MinWidth = wide ? 162 : 0;
            control.Margin = wide ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 4, 4);
        }
        var compact = StartPagePanel.ActualWidth < 500;
        StartPageBrandMark.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        StartPageBrandName.Text = compact ? "Agent 启动器" : "多 Agent 启动器";
        StartPageColumn.Margin = compact ? new Thickness(12, 12, 12, 20) : new Thickness(20, 16, 20, 24);
    }

    private void ProjectHomeClick(object sender, RoutedEventArgs e)
    {
        ProjectHomeButton.IsChecked = true;
        StartPageScroll.ScrollToTop();
        ChooseProjectButton.Focus();
    }

    private void ProjectListLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (ProjectColumnsHeader is not null)
            ProjectColumnsHeader.Visibility = ProjectListFrame.ActualWidth >= 700 ? Visibility.Visible : Visibility.Collapsed;
    }
}
