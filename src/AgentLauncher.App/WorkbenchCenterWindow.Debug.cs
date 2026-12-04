using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed partial class WorkbenchCenterWindow
{
    private EmbeddedDebugSession? debugSession;
    private Task? debugTask;

    private UIElement BuildDebugPage(Action scrollToTop)
    {
        var page = new StackPanel { Margin = new(0, 8, 0, 0) };
        var status = new TextBlock { Text = "未连接", FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 4) };
        AutomationProperties.SetName(status, "在线调试状态");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var message = new TextBlock { Text = "先启动仅监听本机回环的 GDB Server，再选择同次构建的 ELF。连接时可能暂停目标。", Margin = new(0, 0, 0, 8) };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetName(message, "在线调试反馈");
        var position = new TextBlock { Text = "未获得目标位置", Margin = new(0, 0, 0, 8) };
        AutomationProperties.SetName(position, "当前执行位置");
        page.Children.Add(status); page.Children.Add(message); page.Children.Add(position);

        var controls = new WrapPanel(); page.Children.Add(controls);
        var connect = FirmwareButton("连接目标", primary: true);
        var pause = FirmwareButton("暂停目标");
        var resume = FirmwareButton("继续运行");
        var next = FirmwareButton("下一行");
        var step = FirmwareButton("单步指令");
        var disconnect = FirmwareButton("断开调试");
        foreach (var button in new[] { connect, pause, resume, next, step, disconnect }) controls.Children.Add(button);

        var connection = new Expander { Header = "连接设置", IsExpanded = true, Margin = new(0, 4, 0, 10) };
        var setup = new StackPanel { Margin = new(0, 8, 0, 0) }; connection.Content = setup; page.Children.Add(connection);
        var elf = Input("调试 ELF 路径", "选择含调试信息的 .elf");
        var tool = Input("GDB 工具路径", "选择与 ELF 架构匹配的 GDB 可执行文件");
        var port = Input("GDB Server 端口"); port.Text = "3333";
        setup.Children.Add(PathRow("固件 ELF（仅读取符号）", elf, ActionBtn("选择调试 ELF", () => SelectFile(elf, "固件 ELF|*.elf"))));
        setup.Children.Add(LabeledField("GDB 工具", tool));
        var toolActions = new WrapPanel();
        toolActions.Children.Add(ActionBtn("查找匹配 GDB", ChooseTool));
        toolActions.Children.Add(ActionBtn("选择 GDB", () => SelectFile(tool, "GNU GDB|*gdb.exe")));
        setup.Children.Add(toolActions);
        setup.Children.Add(LabeledField("本机 127.0.0.1 · 端口", port));

        page.Children.Add(FirmwareHeading("硬件断点"));
        var location = Input("硬件断点位置", "函数名，或 文件:行号");
        var add = FirmwareButton("添加硬件断点");
        page.Children.Add(PathRow("断点位置", location, add));
        var breaks = new ComboBox { DisplayMemberPath = nameof(EmbeddedDebugBreakpoint.Location), MinHeight = 32 };
        AutomationProperties.SetName(breaks, "当前会话断点");
        var remove = FirmwareButton("移除所选断点");
        page.Children.Add(PathRow("本次设置的断点", breaks, remove));
        page.Children.Add(FirmwareHeading("调用栈（目标停机时可读取）"));
        var readStack = FirmwareButton("读取调用栈"); readStack.HorizontalAlignment = HorizontalAlignment.Left;
        page.Children.Add(readStack);
        var frames = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, Height = 146, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(frames, "目标调用栈");
        SecurityCenterWindow.ThemeGrid(frames);
        foreach (var (name, property, width) in new[] { ("帧", nameof(DebugStackRow.Level), 44), ("函数", nameof(DebugStackRow.Function), 138), ("源码或地址", nameof(DebugStackRow.Source), 160) })
            frames.Columns.Add(new DataGridTextColumn { Header = name, Binding = new Binding(property), Width = new DataGridLength(width) });
        var selectedFrame = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 80,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 4, 0, 6) };
        AutomationProperties.SetName(selectedFrame, "所选栈帧的完整源码位置");
        frames.SelectionChanged += (_, _) => selectedFrame.Text = (frames.SelectedItem as DebugStackRow)?.FullSource ?? "";
        page.Children.Add(selectedFrame); page.Children.Add(frames);
        page.Children.Add(ActionBtn("返回调试操作", () =>
        {
            if (resume.IsEnabled) resume.Focus();
            else if (pause.IsEnabled) pause.Focus();
            else if (connect.IsEnabled) connect.Focus();
            scrollToTop();
        }));

        var busy = false;
        var stackRevision = -1L;
        connect.Click += async (_, _) => await RunAsync(ConnectAsync);
        pause.Click += async (_, _) => await RunAsync(() => debugSession!.PauseAsync());
        resume.Click += async (_, _) => await RunAsync(() => debugSession!.ContinueAsync());
        next.Click += async (_, _) => await RunAsync(() => debugSession!.NextAsync());
        step.Click += async (_, _) => await RunAsync(() => debugSession!.StepInstructionAsync());
        disconnect.Click += async (_, _) => await RunAsync(async () =>
        {
            message.Text = await CloseDebugSessionAsync() ? "已确认断开；本应用未关闭 GDB Server。" : "本应用的 GDB 已退出；目标是否恢复运行未确认，请在服务器端核对。";
            breaks.Items.Clear(); connection.IsExpanded = true;
        });
        add.Click += async (_, _) => await RunAsync(async () =>
        {
            var breakpoint = await debugSession!.AddBreakpointAsync(location.Text.Trim());
            breaks.SelectedIndex = breaks.Items.Add(breakpoint);
            message.Text = $"GDB 已登记硬件断点 #{breakpoint.Number}（{breakpoint.Address ?? "地址待定"}）。是否命中以停机事件为准。";
        });
        remove.Click += async (_, _) => await RunAsync(async () =>
        {
            if (breaks.SelectedItem is not EmbeddedDebugBreakpoint breakpoint) return;
            await debugSession!.RemoveBreakpointAsync(breakpoint.Number);
            breaks.Items.Remove(breakpoint);
            message.Text = $"已移除硬件断点 #{breakpoint.Number}。";
        });
        readStack.Click += async (_, _) => await RunAsync(async () =>
        {
            var current = debugSession!;
            stackRevision = current.Snapshot.Revision;
            var result = await current.ReadStackAsync();
            if (current.Snapshot.Revision != stackRevision) { message.Text = "目标状态已变化；未显示过期调用栈。"; return; }
            frames.ItemsSource = result.Select(frame => new DebugStackRow(frame.Level, frame.Function ?? "未知函数", ShortLocation(frame), frame.Location)).ToArray();
            if (result.Length > 0) frames.SelectedIndex = 0;
            message.Text = $"读取 {result.Length} 个调用帧（最多 16 帧）。";
        });
        breaks.SelectionChanged += (_, _) => Render();
        Render();
        return page;

        void SelectFile(TextBox field, string filter)
        {
            var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) field.Text = dialog.FileName;
        }
        void ChooseTool()
        {
            try
            {
                var compatible = EmbeddedProbeAndFlasher.FindDebugTools(elf.Text.Trim());
                if (compatible.Count == 0) { message.Text = "未找到匹配的 GDB；请从已安装工具链中选择。"; return; }
                var choices = compatible.Select(item => (item.Path, item.Name)).ToArray();
                var dialog = new FormWindow(this, "选择 GDB 工具", [("tool", "兼容的本机工具", choices.First().Path, false)],
                    "选择不会连接或启动目标。", choices: new() { ["tool"] = choices }, applyLabel: "使用此工具");
                if (dialog.ShowDialog() == true) tool.Text = dialog.ReadValue("tool");
            }
            catch (Exception error) when (IsDebugError(error)) { message.Text = error.Message; }
        }
        async Task ConnectAsync()
        {
            if (flashTask is not null) throw new InvalidOperationException("请等待固件烧录任务结束再连接调试。");
            if (!int.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
                throw new InvalidDataException("请输入 1–65535 的本机 GDB Server 端口。");
            if (string.IsNullOrWhiteSpace(elf.Text) || string.IsNullOrWhiteSpace(tool.Text))
                throw new InvalidDataException("请先选择固件 ELF 和匹配的 GDB 工具。");
            if (MessageBox.Show(this, $"连接 127.0.0.1:{number} 并加载所选 ELF 的符号？\n连接可能暂停目标，不会下载固件或发送复位命令。请先核对板卡接线和服务器所对应的目标。", "确认连接调试目标", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            message.Text = "正在加载符号并连接；等待 GDB 的目标报告。";
            var opened = await EmbeddedDebugSession.ConnectAsync(elf.Text.Trim(), tool.Text.Trim(), number, lifetime.Token);
            debugSession = opened;
            opened.Changed += () => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(debugSession, opened)) Render(); });
            message.Text = $"通过 127.0.0.1:{number} 接入 · {Path.GetFileName(elf.Text.Trim())}。";
            connection.IsExpanded = false;
        }
        async Task RunAsync(Func<Task> run)
        {
            if (closing || busy) return;
            busy = true; Render();
            debugTask = ExecuteAsync();
            try { await debugTask; }
            finally { debugTask = null; busy = false; Render(); }

            async Task ExecuteAsync()
            {
                try { await run(); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { message.Text = "操作停止；如未收到目标事件，状态未确认。"; }
                catch (Exception error) when (IsDebugError(error)) { message.Text = error.Message; }
            }
        }
        void Render()
        {
            var snapshot = debugSession?.Snapshot;
            var state = snapshot?.State;
            var stopped = state == EmbeddedDebugState.Stopped;
            var ready = !busy && !closing;
            connect.IsEnabled = ready && state is null;
            setup.IsEnabled = ready && state is null;
            pause.IsEnabled = ready && state is EmbeddedDebugState.Running or EmbeddedDebugState.Unknown;
            resume.IsEnabled = next.IsEnabled = step.IsEnabled = readStack.IsEnabled = add.IsEnabled = ready && stopped;
            remove.IsEnabled = ready && stopped && breaks.SelectedItem is not null;
            disconnect.IsEnabled = ready && state is not null;
            connect.Style = (Style)Application.Current.FindResource(state is null ? "PrimaryButton" : "ChipButton");
            pause.Style = (Style)Application.Current.FindResource(state is EmbeddedDebugState.Running or EmbeddedDebugState.Unknown ? "PrimaryButton" : "ChipButton");
            resume.Style = (Style)Application.Current.FindResource(stopped ? "PrimaryButton" : "ChipButton");
            status.Text = state switch
            {
                EmbeddedDebugState.Stopped => "目标已停机 · " + StopReason(snapshot!.Reason),
                EmbeddedDebugState.Running => "目标正在运行",
                EmbeddedDebugState.Unknown => "目标状态未确认",
                EmbeddedDebugState.Lost => "已失去调试连接",
                EmbeddedDebugState.Exited => "目标会话已结束",
                EmbeddedDebugState.Detached => "已断开",
                _ => busy ? "正在连接" : "未连接"
            };
            status.SetResourceReference(TextBlock.ForegroundProperty, state switch
            {
                EmbeddedDebugState.Stopped => "StatusOkInk",
                EmbeddedDebugState.Unknown => "WarningInk",
                EmbeddedDebugState.Lost => "ErrorInk",
                _ => "Ink"
            });
            position.Text = snapshot?.Frame is { } frame ? $"{frame.Function ?? "未知函数"} · {ShortLocation(frame)}" : snapshot?.Reason ?? "未获得目标位置";
            position.ToolTip = snapshot?.Frame?.Location;
            if (snapshot?.Revision != stackRevision && frames.ItemsSource is not null) frames.ItemsSource = null;
        }
    }

    private sealed record DebugStackRow(int? Level, string Function, string Source, string FullSource);

    private static string ShortLocation(EmbeddedDebugFrame frame) => frame.File is null ? frame.Address ?? "—"
        : frame.Line is { } number ? $"{Path.GetFileName(frame.File)}:{number}" : Path.GetFileName(frame.File);

    private async Task<bool> CloseDebugSessionAsync()
    {
        if (debugSession is not { } session) return true;
        var detached = session.Snapshot.State == EmbeddedDebugState.Detached;
        try
        {
            if (!detached && session.Snapshot.State != EmbeddedDebugState.Lost)
            {
                await session.DetachAsync();
                detached = true;
            }
        }
        catch (Exception error) when (IsDebugError(error)) { detached = session.Snapshot.State == EmbeddedDebugState.Detached; }
        finally
        {
            debugSession = null;
            await session.DisposeAsync();
        }
        return detached;
    }

    private static bool IsDebugError(Exception error) => error is IOException or InvalidDataException or ArgumentException
        or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception;

    private static string StopReason(string reason) => reason switch
    {
        "breakpoint-hit" => "命中断点",
        "end-stepping-range" => "单步完成",
        "signal-received" => "收到停止信号",
        "stopped" => "已收到停机报告",
        _ => reason
    };
}
