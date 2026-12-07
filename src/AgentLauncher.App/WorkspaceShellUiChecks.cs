#if INTEGRATION_TESTS
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Input;
using System.IO;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunWorkspaceShellUiChecksAsync(Action<string, bool> check)
    {
        var shell = new WorkspaceShell(layoutKey: "shell-check"); var created = 0;
        var draft = new TextBox { Text = "尚未提交的配置", AcceptsReturn = true };
        shell.AddPage("项目", "工作区", "项目配置", () => { created++; return draft; });
        shell.AddPage("诊断", "工具", "运行诊断", () => { created++; return new TextBlock { Text = "尚未执行诊断" }; });
        shell.AddPage("错误夹具", "工具", "页面创建失败", () => throw new InvalidOperationException("fixture page unavailable"));
        var window = new Window { Owner = this, Width = 1040, Height = 620, Content = shell, ShowInTaskbar = false };
        try
        {
            window.Show(); await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            await shell.LayoutReady;
            check("WS01 navigation initializes only the visible page", created == 1 && ReferenceEquals(shell.SelectedContent, draft) && !shell.IsCompactNavigation);
            var divider = FindLogical(shell).OfType<GridSplitter>().SingleOrDefault();
            check("WS04 navigation has a reachable keyboard resize handle", divider is { IsVisible: true, Focusable: true }
                && divider.ActualWidth >= 4 && divider.ActualHeight > 100);
            var grid = (Grid)divider!.Parent;
            var initialWidth = grid.ColumnDefinitions[0].ActualWidth;
            divider.Focus();
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, Key.Right) { RoutedEvent = Keyboard.KeyDownEvent });
            window.UpdateLayout();
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(divider)!, 0, Key.Right) { RoutedEvent = Keyboard.KeyUpEvent });
            await shell.LayoutSaved;
            var adjustedWidth = grid.ColumnDefinitions[0].ActualWidth;
            check("WS04 focused resize handle has a visible indicator", divider.IsKeyboardFocusWithin
                && divider.Background is System.Windows.Media.SolidColorBrush { Color.A: > 0 });
            check("WS04 keyboard resizing changes actual sidebar geometry and persists", adjustedWidth > initialWidth
                && Math.Abs(new WorkspaceNavigationStore("shell-check").Load().Width - adjustedWidth) < 1);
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
            await shell.LayoutSaved;
            check("WS04 collapse saves the expanded width instead of zero", new WorkspaceNavigationStore("shell-check").Load() is { Collapsed: true } saved
                && Math.Abs(saved.Width - adjustedWidth) < 1 && !divider.IsVisible);
            var selector = FindLogical(shell).OfType<ComboBox>().Single();
            check("WS02 collapsed navigation keeps a reachable selector and the same draft", shell.IsCompactNavigation && selector.IsVisible
                && selector.ActualHeight > 0 && ReferenceEquals(shell.SelectedContent, draft) && created == 1);
            window.Width = 680; await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("WS02 narrow window retains selection without recreating pages", shell.IsCompactNavigation && selector.SelectedIndex == 0 && created == 1);
            window.Width = 1040; await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            check("WS02 resize preserves deliberate navigation collapse", shell.IsCompactNavigation && toggle.IsVisible);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            shell.NavigateTo("诊断"); shell.NavigateTo("项目"); window.UpdateLayout();
            check("WS04 resizing and collapsing preserve the user width", Math.Abs(grid.ColumnDefinitions[0].ActualWidth - adjustedWidth) < 1);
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
        await shell.LayoutSaved;
        var restored = new WorkspaceShell(layoutKey: "shell-check");
        restored.AddPage("项目", "工作区", "", () => new TextBox { Text = "新窗口" });
        var reopened = new Window { Owner = this, Width = 1040, Height = 620, Content = restored, ShowInTaskbar = false };
        try
        {
            reopened.Show(); await restored.LayoutReady; reopened.UpdateLayout();
            check("WS05 reopened workspace restores explicit collapsed navigation", restored.IsCompactNavigation);
            FindLogical(restored).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "展开或收起工作页面导航")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            reopened.UpdateLayout(); await restored.LayoutSaved;
            var restoredDivider = FindLogical(restored).OfType<GridSplitter>().Single();
            check("WS05 reopening retains the adjusted width", Math.Abs(((Grid)restoredDivider.Parent).ColumnDefinitions[0].ActualWidth
                - new WorkspaceNavigationStore("shell-check").Load().Width) < 1 && !restored.IsCompactNavigation);
        }
        finally { reopened.Close(); }

        foreach (var payload in new[] { "{broken", "null", "{\"SchemaVersion\":9,\"Width\":216}", "{\"SchemaVersion\":1,\"Width\":999999}" })
        {
            var path = Store.FilePath("workspace-navigation-shell-invalid.json");
            File.WriteAllText(path, payload);
            var invalid = new WorkspaceShell(layoutKey: "shell-invalid"); invalid.AddPage("可用页面", "工作区", "", () => new TextBox());
            var invalidWindow = new Window { Owner = this, Width = 1040, Height = 620, Content = invalid, ShowInTaskbar = false };
            try
            {
                invalidWindow.Show(); await invalid.LayoutReady; invalidWindow.UpdateLayout();
                FindLogical(invalid).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "展开或收起工作页面导航")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await invalid.LayoutSaved;
                check("WS05 invalid layout remains byte intact and navigation stays usable " + payload, File.ReadAllText(path) == payload
                    && invalid.SelectedContent is TextBox && invalid.IsCompactNavigation
                    && FindLogical(invalid).OfType<TextBlock>().Single(item => AutomationProperties.GetName(item) == "工作区布局保存状态").IsVisible);
            }
            finally { invalidWindow.Close(); }
        }
    }
}
#endif
