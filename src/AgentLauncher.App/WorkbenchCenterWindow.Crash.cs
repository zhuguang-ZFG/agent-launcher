using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed partial class WorkbenchCenterWindow
{
    private UIElement BuildCrashPage(out Action<string> importLog)
    {
        var page = new StackPanel { Margin = new(0, 8, 0, 0) };
        var status = new TextBlock { Text = "等待故障日志和 ELF", FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 4) };
        AutomationProperties.SetName(status, "崩溃定位状态");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var help = new TextBlock { Text = "用与板卡固件同一次构建的 ELF 定位源码。不连接板卡，也不能判断选中的 ELF 是否就是板上版本。", Margin = new(0, 0, 0, 8) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var decode = FirmwareButton("定位源码", primary: true);
        var cancel = FirmwareButton("取消定位"); cancel.IsEnabled = false;
        var resultsShortcut = FirmwareButton("查看定位结果"); resultsShortcut.IsEnabled = false;
        var actions = new WrapPanel(); actions.Children.Add(decode); actions.Children.Add(cancel); actions.Children.Add(resultsShortcut);
        page.Children.Add(status); page.Children.Add(help); page.Children.Add(actions);

        var fields = new StackPanel(); page.Children.Add(fields);
        var elf = Input("崩溃定位 ELF 路径", "选择含调试信息的 .elf 文件");
        var tool = Input("崩溃定位工具路径", "选择与 ELF 架构匹配的 addr2line.exe");
        var input = Input("故障寄存器和回溯日志", "粘贴 PC / LR、MEPC / RA 或 Backtrace: 地址对");
        input.AcceptsReturn = true;
        input.MaxLength = EmbeddedProbeAndFlasher.MaxCrashLogCharacters;
        input.MinHeight = 88;
        input.MaxHeight = 170;
        input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        input.TextWrapping = TextWrapping.Wrap;
        fields.Children.Add(FirmwareHeading("符号文件与工具"));
        fields.Children.Add(PathRow("固件 ELF", elf, ActionBtn("选择 ELF", () => Select(elf, "固件 ELF|*.elf"))));
        var toolActions = new WrapPanel();
        toolActions.Children.Add(ActionBtn("查找匹配工具", FindTool));
        toolActions.Children.Add(ActionBtn("选择工具", () => Select(tool, "GNU addr2line|*addr2line.exe")));
        fields.Children.Add(LabeledField("符号解析工具", tool)); fields.Children.Add(toolActions);
        fields.Children.Add(FirmwareHeading("故障日志")); fields.Children.Add(input);

        var report = OutputBox("崩溃源码定位结果"); report.MinHeight = 112; report.MaxHeight = 320;
        report.Text = "尚未定位。无法解析的地址会单独列出。";
        var reportArea = new StackPanel { Margin = new(0, 12, 0, 0) };
        reportArea.Children.Add(FirmwareHeading("最近一次定位结果")); reportArea.Children.Add(report); page.Children.Add(reportArea);
        resultsShortcut.Click += (_, _) => { reportArea.BringIntoView(); report.Focus(); };
        importLog = text =>
        {
            if (crashDecodeTask is not null) throw new InvalidOperationException("正在定位，取消或等待完成后可导入另一段日志。");
            if (input.Text.Length > 0 && input.Text != text && MessageBox.Show(this,
                    "用最近的串口接收记录替换当前日志？上一次定位结果会保留。", "载入串口日志", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            input.Text = text;
            status.Text = "已载入最近串口接收记录；核对对应版本的 ELF 后再定位。";
        };

        CancellationTokenSource? pending = null;
        cancel.Click += (_, _) => { cancel.IsEnabled = false; status.Text = "正在停止解析工具…"; pending?.Cancel(); };
        decode.Click += async (_, _) =>
        {
            if (closing || crashDecodeTask is not null) return;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            pending = cancellation;
            decode.IsEnabled = fields.IsEnabled = false; cancel.IsEnabled = true;
            crashDecodeTask = RunAsync(cancellation.Token);
            try { await crashDecodeTask; }
            finally { crashDecodeTask = null; pending = null; cancel.IsEnabled = false; fields.IsEnabled = decode.IsEnabled = !closing; }
        };
        return page;

        void Select(TextBox target, string filter)
        {
            var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) { target.Text = dialog.FileName; status.Text = "输入已更新；可开始新的源码定位。"; }
        }
        void FindTool()
        {
            try
            {
                var options = EmbeddedProbeAndFlasher.FindCrashTools(elf.Text.Trim());
                if (options.Count == 0)
                {
                    status.Text = "未找到匹配的 addr2line；请从已安装的工具链目录手动选择。";
                    return;
                }
                var choices = options.Select(item => (item.Path, item.Name)).ToArray();
                var selected = choices.Any(item => item.Path.Equals(tool.Text, StringComparison.OrdinalIgnoreCase)) ? tool.Text : choices[0].Path;
                var dialog = new FormWindow(this, "选择符号解析工具", [("tool", "兼容的本机工具", selected, false)],
                    "只列出匹配 ELF 架构的工具；选择不会运行程序。",
                    choices: new() { ["tool"] = choices }, applyLabel: "使用此工具");
                if (dialog.ShowDialog() == true) tool.Text = dialog.ReadValue("tool");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            { status.Text = "工具查找未完成：" + error.Message; }
        }
        async Task RunAsync(CancellationToken token)
        {
            var elfPath = elf.Text.Trim(); var toolPath = tool.Text.Trim();
            status.Text = "正在使用 ELF 的符号定位源码…";
            try
            {
                var locations = await EmbeddedProbeAndFlasher.DecodeCrashAsync(input.Text, elfPath, toolPath, token);
                var sourceCount = locations.Count(item => item.SourceLocation is not null);
                var functionCount = locations.Count(item => item.SourceLocation is null && item.Function is not null);
                var unresolved = locations.Count - sourceCount - functionCount;
                status.Text = $"源码 {sourceCount} · 仅函数 {functionCount} · 未解析 {unresolved}";
                var text = new StringBuilder().AppendLine("ELF：" + elfPath).AppendLine("工具：" + Path.GetFileName(toolPath)).AppendLine();
                foreach (var hit in locations)
                {
                    text.Append(hit.DisplayAddress).Append("  ").Append(hit.State);
                    if (hit.LookupAddress != hit.Address) text.Append($"（Thumb 查找 0x{hit.LookupAddress:X8}）");
                    text.AppendLine();
                    if (hit.Function is not null) text.AppendLine("  " + hit.Function);
                    if (hit.SourceLocation is not null) text.AppendLine("  " + hit.SourceLocation);
                }
                report.Text = text.ToString(); resultsShortcut.IsEnabled = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { status.Text = "定位已取消；保留上一次结果。"; }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException or TimeoutException or System.ComponentModel.Win32Exception)
            { status.Text = "未发布新的定位结果：" + error.Message; }
        }
    }

    private static string RecentSerialInput(IReadOnlyList<SerialLineEntry> lines)
    {
        var last = lines.Count - 1;
        var remaining = EmbeddedProbeAndFlasher.MaxCrashLogCharacters;
        var first = last + 1;
        for (var i = last; i >= 0; i--)
        {
            if (lines[i].Direction != SerialLineDirection.Rx) continue;
            var length = lines[i].Text.Length + Environment.NewLine.Length;
            if (length > remaining) break;
            remaining -= length; first = i;
        }
        if (first > last) throw new InvalidOperationException("当前串口没有可用的接收日志；也可直接粘贴已有日志。");
        var result = new StringBuilder(EmbeddedProbeAndFlasher.MaxCrashLogCharacters - remaining);
        for (var i = first; i <= last; i++)
            if (lines[i].Direction == SerialLineDirection.Rx) result.AppendLine(lines[i].Text);
        return result.ToString();
    }
}
