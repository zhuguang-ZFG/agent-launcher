#if INTEGRATION_TESTS
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Reflection;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private void RunTerminalThemeChecks(Action<string, bool> check, string folder)
    {
        static Color ColorOf(Brush? brush) => ((SolidColorBrush)brush!).Color;
        var original = config;
        var id = Guid.NewGuid();
        var card = new TerminalCard();
        var screen = new TerminalScreen(40, 4);
        for (var line = 0; line < 10; line++) screen.Feed($"history-{line}\r\n");
        card.Show(screen.Snapshot());
        card.ReadRequested += request => card.ShowReadback(screen.Readback(request));
        card.ScrollTo(0);
        card.Select(0, 9);
        card.SetZoomPercent(125);
        var snapshot = card.Applied;
        var selection = card.SelectionText;
        var input = 0;
        card.Input += _ => input++;
        embeddedViews.Add(id, new PaneView { Card = card, Tab = new TabItem(), Status = new TextBlock(), Toolbar = new Border() });
        try
        {
            config = new Configuration();
            var backgrounds = new HashSet<Color>();
            foreach (var theme in new[] { "slate", "light", "classic" })
            {
                config.TerminalTheme = theme;
                ApplyTheme();
                backgrounds.Add(ColorOf(card.Background));
            }
            check("ET39 切换三套终端配色立即重绘已打开窗格", backgrounds.Count == 3);
            foreach (var theme in new[] { "slate", "light", "classic" })
            {
                config.TerminalTheme = theme;
                ApplyTheme();
                var normal = ColorOf(card.ResolveCellBrushesForTest(new('A', 1, 7, 0, false)).Foreground);
                var background = ColorOf(card.Background);
                var inverse = card.ResolveCellBrushesForTest(new('A', 1, 7, 0, false, Style: TerminalStyle.Inverse));
                check("ET39 " + theme + " 反显交换当前主题正文和背景", ColorOf(inverse.Foreground) == background && ColorOf(inverse.Background) == normal);
                var ansi = card.ResolveCellBrushesForTest(new('A', 1, 1, 0, false));
                var indexed = card.ResolveCellBrushesForTest(new('A', 1, 7, 0, false, TerminalColor.FromIndex256(1)));
                check("ET39 " + theme + " 基础色与256色前16项使用同一色板", ColorOf(ansi.Foreground) == ColorOf(indexed.Foreground));
                var rgb = card.ResolveCellBrushesForTest(new('A', 1, 7, 0, false, TerminalColor.FromRgb(12, 34, 56), TerminalColor.FromIndex256(208)));
                check("ET39 " + theme + " 保留Agent真彩色及256色立方体", ColorOf(rgb.Foreground) == Color.FromRgb(12, 34, 56) && ColorOf(rgb.Background) == Color.FromRgb(255, 135, 0));
                var dim = ColorOf(card.ResolveCellBrushesForTest(new('A', 1, 7, 0, false, Style: TerminalStyle.Dim)).Foreground);
                check("ET39 " + theme + " 暗淡文字向当前背景收敛", theme == "light" ? dim.R > normal.R && dim.R < background.R : dim.R < normal.R && dim.R > background.R);
                check("ET39 " + theme + " 换色保留快照回看选区缩放且不发送输入", ReferenceEquals(card.Applied, snapshot) && card.IsReadingHistory && card.SelectionText == selection && card.ZoomPercent == 125 && input == 0);
            }
            config.TerminalTheme = "slate"; ApplyTheme();
            var fallback = ColorOf(card.Background);
            config.TerminalTheme = "unknown-future-theme"; ApplyTheme();
            check("ET39 未知终端配色安全回退墨蓝灰", ColorOf(card.Background) == fallback);
            var ownedCount = OwnedWindows.Count;
            var settings = CreateSettingsDialog();
            try
            {
                var picker = FindLogical(settings).OfType<ComboBox>().SingleOrDefault(item => AutomationProperties.GetName(item) == "终端配色");
                check("ET39 设置提供独立的三套终端配色", picker is { Items.Count: 3 } && settings.ReadValue("terminalTheme") == "slate");
            }
            finally { settings.Close(); }
            check("ET39 设置检查释放所属窗口供后续交互使用", OwnedWindows.Count == ownedCount);
            CaptureTerminalThemes(check, folder);
        }
        finally { embeddedViews.Remove(id); config = original; ApplyTheme(); }
    }

    private static void CaptureTerminalThemes(Action<string, bool> check, string folder)
    {
        var screen = new TerminalScreen(72, 16);
        screen.Feed("\u001b[1mAgent Launcher  /  终端配色预览\u001b[0m\r\n"
            + "\u001b[2m演示输出 · 同一份快照切换主题\u001b[0m\r\n\r\n"
            + "D:\\project> agent review\r\n"
            + "\u001b[34mINFO\u001b[0m  正在检查项目与工作目录\r\n"
            + "\u001b[32mPASS\u001b[0m  构建通过 · 0 warnings\r\n"
            + "\u001b[33mWARN\u001b[0m  有 2 处改动待确认\r\n"
            + "\u001b[31mFAIL\u001b[0m  示例：连接超时，请重试\r\n\r\n"
            + "\u001b[35msrc/App.cs\u001b[0m\r\n"
            + "\u001b[31m- return oldValue;\u001b[0m\r\n"
            + "\u001b[32m+ return newValue;\u001b[0m\r\n"
            + "\u001b[36m路径 / 代码 / 中文输入\u001b[0m\r\n"
            + "\u001b[38;2;130;130;130mRGB(130,130,130) · 保留 Agent 真彩色\u001b[0m\r\n"
            + "\u001b[7m Enter 确认 \u001b[0m   Esc 返回");
        var card = new TerminalCard();
        card.Show(screen.Snapshot());
        card.Measure(new Size(576, 288)); card.Arrange(new Rect(0, 0, 576, 288));
        var colors = new HashSet<Color>();
        foreach (var theme in new[] { TerminalThemes.Slate, TerminalThemes.Light, TerminalThemes.Classic })
        {
            card.SetTheme(theme.Id);
            var drawing = new DrawingGroup();
            using (var context = drawing.Open()) typeof(TerminalCard).GetMethod("OnRender", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(card, [context]);
            static IEnumerable<GlyphRunDrawing> Glyphs(Drawing drawing)
            {
                if (drawing is GlyphRunDrawing glyph) yield return glyph;
                if (drawing is DrawingGroup group) foreach (var child in group.Children) foreach (var item in Glyphs(child)) yield return item;
            }
            colors.Add(((SolidColorBrush)Glyphs(drawing).First().ForegroundBrush).Color);
            var panel = new DockPanel { Width = 600, Height = 350, Background = card.Background };
            var title = new TextBlock { Text = theme.Name + "  ·  原生终端渲染", Foreground = card.Foreground, FontSize = 15, Margin = new Thickness(12, 12, 12, 10) };
            DockPanel.SetDock(title, Dock.Top); panel.Children.Add(title);
            panel.Children.Add(new System.Windows.Controls.Image { Source = new DrawingImage(drawing), Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 12, 12) });
            panel.Measure(new Size(600, 350)); panel.Arrange(new Rect(0, 0, 600, 350)); panel.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1200, 700, 192, 192, PixelFormats.Pbgra32); bitmap.Render(panel);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(System.IO.Path.Combine(folder, "terminal-theme-" + theme.Id + ".png")); encoder.Save(output);
        }
        check("ET39 已缓存字形随主题切换重绘为各自文字色", colors.Count == 3);
    }
}
#endif
