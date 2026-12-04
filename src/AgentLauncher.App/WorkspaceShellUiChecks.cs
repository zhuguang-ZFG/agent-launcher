#if INTEGRATION_TESTS
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunWorkspaceShellUiChecksAsync(Action<string, bool> check)
    {
        var shell = new WorkspaceShell(); var created = 0;
        var draft = new TextBox { Text = "尚未提交的配置", AcceptsReturn = true };
        shell.AddPage("项目", "工作区", "项目配置", () => { created++; return draft; });
        shell.AddPage("诊断", "工具", "运行诊断", () => { created++; return new TextBlock { Text = "尚未执行诊断" }; });
        shell.AddPage("错误夹具", "工具", "页面创建失败", () => throw new InvalidOperationException("fixture page unavailable"));
        var window = new Window { Owner = this, Width = 1040, Height = 620, Content = shell, ShowInTaskbar = false };
        try
        {
            window.Show(); await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("WS01 navigation initializes only the visible page", created == 1 && ReferenceEquals(shell.SelectedContent, draft) && !shell.IsCompactNavigation);
            var search = FindLogical(shell).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "查找工作页面");
            var toggle = FindLogical(shell).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "展开或收起工作页面导航");
            search.Text = "诊断"; window.UpdateLayout();
            check("WS01 searching navigation leaves draft and page services untouched", created == 1 && draft.Text == "尚未提交的配置"
                && ReferenceEquals(shell.SelectedContent, draft) && FindLogical(shell).OfType<ToggleButton>().Where(item => item.IsVisible).Count() == 1);
            search.Text = "不存在的页面"; window.UpdateLayout();
            check("WS01 empty navigation results preserve the current content", ReferenceEquals(shell.SelectedContent, draft)
                && FindLogical(shell).OfType<TextBlock>().Any(item => item.Text == "没有匹配页面" && item.IsVisible));
            search.Text = "";
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
            var selector = FindLogical(shell).OfType<ComboBox>().Single();
            check("WS02 collapsed navigation keeps a reachable selector and the same draft", shell.IsCompactNavigation && selector.IsVisible
                && selector.ActualHeight > 0 && ReferenceEquals(shell.SelectedContent, draft) && created == 1);
            window.Width = 680; await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("WS02 narrow window retains selection without recreating pages", shell.IsCompactNavigation && selector.SelectedIndex == 0 && created == 1);
            window.Width = 1040; await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("WS02 resize preserves deliberate navigation collapse", shell.IsCompactNavigation && toggle.IsVisible);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            shell.NavigateTo("诊断"); shell.NavigateTo("项目"); window.UpdateLayout();
            check("WS02 switching back restores the existing content instance", !shell.IsCompactNavigation && created == 2
                && ReferenceEquals(shell.SelectedContent, draft) && draft.Text == "尚未提交的配置");
            var failedPage = FindLogical(shell).OfType<ToggleButton>().Single(item => AutomationProperties.GetName(item) == "错误夹具");
            failedPage.IsChecked = true; failedPage.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); window.UpdateLayout();
            check("WS03 failed page click stays local and restores the working navigation", shell.SelectedIndex == 0 && ReferenceEquals(shell.SelectedContent, draft)
                && failedPage.IsChecked == false && window.IsVisible && FindLogical(shell).OfType<TextBlock>().Any(item => AutomationProperties.GetName(item) == "页面导航错误" && item.IsVisible));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); selector.SelectedIndex = 2; window.UpdateLayout();
            check("WS03 failed selector switch restores its previous value and draft", selector.SelectedIndex == 0 && shell.SelectedIndex == 0
                && ReferenceEquals(shell.SelectedContent, draft) && draft.Text == "尚未提交的配置");
            selector.SelectedIndex = 1; window.UpdateLayout();
            check("WS03 navigation remains usable after a failed page factory", shell.SelectedIndex == 1 && created == 2
                && FindLogical(shell).OfType<TextBlock>().Single(item => AutomationProperties.GetName(item) == "页面导航错误").Visibility == Visibility.Collapsed);
        }
        finally { window.Close(); }
    }
}
#endif
