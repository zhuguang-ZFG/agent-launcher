using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed partial class WorkbenchCenterWindow : Window
{
    private readonly WorkspaceShell tabs = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? flashCancellation;
    private Task? flashTask;
    private ManagedToolProcess? proxyTool;
    private ClashRuntimeProfile? proxyRuntime;
    private bool closing;
    private bool closeReady;
    private LocalStaticFileServer? staticFileServer;
    private Win32SerialSession? serialSession;
    private System.Diagnostics.Process? proxyKernelProcess;
#if INTEGRATION_TESTS
    internal Action<Exception>? CloseFailedForChecks { get; set; }
    internal Action<IReadOnlyList<DeepCleanCandidate>>? SetCleanerCandidatesForChecks { get; private set; }
    internal Func<SecurityHygieneReport>? CleanerAuditForChecks { get; set; }
    internal Action<Window>? CleanerConfirmationOpenedForChecks { get; set; }
    internal Action<SystemProtectionStatus, SecurityHygieneReport>? SetSecuritySummaryForChecks { get; private set; }
#endif

    internal WorkbenchCenterWindow(Window owner)
    {
        Owner = owner;
        Title = "工程工具箱";
        Width = Math.Min(1100, SystemParameters.WorkArea.Width - 36);
        Height = Math.Min(780, SystemParameters.WorkArea.Height - 36);
        MinWidth = 640;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.Resources[typeof(Window)];
        var root = new DockPanel { Margin = new(16) };
        var header = new DockPanel { Margin = new(0, 0, 0, 12) };
        var theme = ActionBtn("切换主题", () =>
        {
            if (Owner is MainWindow main) main.ToggleThemeFromHub();
            else if (Owner is ApiHubWindow hub) hub.ToggleTheme();
        });
        DockPanel.SetDock(theme, Dock.Right); header.Children.Add(theme);
        var title = new TextBlock { Text = "工程工具箱", FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Ink"); header.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        tabs.AddPage("Agent 配置", "开发与协作", "检查配置文件与模型路由。", () => ScrollPage(BuildAgentConfigsPage));
        tabs.AddPage("GitHub 账号", "开发与协作", "管理 Git 身份与账号凭据。", () => ScrollPage(BuildGitHubPage));
        tabs.AddPage("开发工具", "开发与协作", "处理文本、项目上下文与本机服务。", () => ScrollPage(BuildToolboxPage));
        tabs.AddPage("代理", "网络与系统", "接管前核对配置；退出后恢复原有系统代理。", () => ScrollPage(BuildProxyPage));
        tabs.AddPage("安全", "网络与系统", "检查启动项、凭据与安全状态。", () => ScrollPage(BuildSecurityPage));
        tabs.AddPage("环境清理", "网络与系统", "先扫描与检查，再执行所选清理。", BuildCleanerPage);
        tabs.AddPage("串口与烧录", "硬件", "选择项目、工具与目标，确认后执行固件烧录。", () => ScrollPage(BuildEmbeddedPage));
        tabs.AddPage("电路图", "硬件", "解析器件与连接，验证后导出网表或硬件规则。", () => ScrollPage(BuildSchematicPage));
        tabs.AddPage("学习", "学习", "模型问答、复习卡片与学习路线。", () => ScrollPage(BuildLearningPage));
        root.Children.Add(tabs); Content = root;
        UiScale.Apply(this);
        Closing += async (_, e) =>
        {
            if (closeReady) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            lifetime.Cancel(); flashCancellation?.Cancel();
            try
            {
                if (flashTask is not null) { try { await flashTask; } catch (OperationCanceledException) { } }
                if (proxyTool is not null) { await proxyTool.DisposeAsync(); proxyTool = null; proxyKernelProcess = null; }
                proxyRuntime?.Dispose(); proxyRuntime = null;
                ClashProxyLease.RestoreOwned();
                serialSession?.Dispose(); serialSession = null;
                if (staticFileServer is not null) { await staticFileServer.DisposeAsync(); staticFileServer = null; }
                closeReady = true;
                // Even an idle window may finish cleanup synchronously. Let the original
                // Closing event return before asking WPF to close the window again.
                await Dispatcher.InvokeAsync(Close, System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                closing = false; closeReady = false;
#if INTEGRATION_TESTS
                Store.Save(Path.Combine(Store.Root, "workbench-close-error.json"), new { Error = ex.ToString(), AtUtc = DateTimeOffset.UtcNow });
                if (CloseFailedForChecks is { } failed) { failed(ex); return; }
#endif
                MessageBox.Show(this, "尚未完成工具退出，请重试关闭。" + ex.Message, "退出未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        Closed += async (_, _) =>
        {
            lifetime.Cancel(); flashCancellation?.Cancel(); serialSession?.Dispose();
            if (closeReady) return;
            // Closing is not raised when WPF closes an owned window with its owner.
            closing = true;
            try
            {
                if (flashTask is not null) { try { await flashTask; } catch (OperationCanceledException) { } }
                if (proxyTool is not null) await proxyTool.DisposeAsync();
                proxyRuntime?.Dispose(); proxyRuntime = null;
                ClashProxyLease.RestoreOwned();
                if (staticFileServer is not null) await staticFileServer.DisposeAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.TraceError("工具箱退出清理未完成：{0}", ex.GetType().Name);
            }
        };
    }

    internal void NavigateTo(string title) => tabs.NavigateTo(title);
    internal WorkspaceShell Shell => tabs;
    private static UIElement ScrollPage(Func<UIElement> factory) => new ScrollViewer
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Content = factory(), Padding = new(0, 0, 8, 8)
    };

    private static void AppendBounded(TextBox output, string text)
    {
        output.AppendText(text);
        if (output.Text.Length > ManagedToolProcess.MaxLogCharacters)
            output.Text = "[仅保留最近日志]\n" + output.Text[^ManagedToolProcess.MaxLogCharacters..];
        output.ScrollToEnd();
    }

    private UIElement BuildEmbeddedPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var output = OutputBox("嵌入式探测与崩溃日志摘要");
        output.Text = "选择项目与固件后，先预览烧录命令，再确认写入硬件。\n串口输出、执行进度和退出结果会显示在这里。";
        var top = SectionCard("按项目保存烧录配置。执行前核对目标与命令，取消后等待硬件工具完全退出。");
        var stack = (StackPanel)top.Child;
        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        row.Children.Add(ActionBtn("扫描串口", () =>
        {
            var ports = EmbeddedProbeAndFlasher.ListSerialPorts();
            output.Text = ports.Count == 0
                ? "未检测到活跃串口（HARDWARE\\DEVICEMAP\\SERIALCOMM）。"
                : string.Join(Environment.NewLine, ports.Select(p => $"{p.PortName} -> {p.DeviceHint}"));
        }));
        row.Children.Add(ActionBtn("检测工具链", () =>
        {
            var tools = EmbeddedProbeAndFlasher.DetectToolchains();
            output.Text = string.Join(Environment.NewLine, tools.Select(t => $"{t.ToolName}: {(t.Available ? $"可用 ({t.ExecutablePath}) {t.Version}" : "未检测到")}"));
        }));
        row.Children.Add(ActionBtn("示例崩溃日志分析", () =>
        {
            var sample = "HardFault_Handler at PC=0x08001234 LR=0x08001100\nGuru Meditation Error: Core  0 panic'ed (LoadProhibited)";
            var hits = EmbeddedProbeAndFlasher.ExtractCrashHighlights(sample);
            output.Text = hits.Count == 0 ? "未发现异常关键词。" : string.Join(Environment.NewLine, hits);
        }));
        row.Children.Add(ActionBtn("注入引脚图到项目规则", () =>
        {
            var schDialog = new OpenFileDialog
            {
                Filter = "电路图与BOM|*.kicad_sch;*.net;*.kicad_net;*.json;*.sch;*.csv|所有文件|*.*",
                Title = "选择电路图或 BOM 文件"
            };
            if (schDialog.ShowDialog(this) != true) return;
            var dirDialog = new OpenFolderDialog { Title = "选择要注入硬件上下文的项目根目录" };
            if (dirDialog.ShowDialog(this) != true) return;
            var parsed = SchematicParser.ParseFile(schDialog.FileName);
            parsed.RequireReliableConnectivity();
            var pinout = parsed.ToHardwarePinoutMarkdown();
            var targetPath = HardwareContextInjector.InjectToProjectRuleFile(dirDialog.FolderName, "AGENTS.md", pinout);
            output.Text = $"已安全写入硬件引脚上下文到：{targetPath}\n\n{pinout}";
        }));
        var hexInputBox = new TextBox { MinWidth = 240, Text = "01 03 00 00 00 0A C5 CD", Margin = new(0, 0, 8, 6) };
        Hint.SetText(hexInputBox, "输入 Hex 协议帧（空格分隔，支持校验 Modbus CRC16）");
        AutomationProperties.SetName(hexInputBox, "Hex 协议帧输入");
        row.Children.Add(hexInputBox);
        row.Children.Add(ActionBtn("解析 Hex 帧与 CRC", () =>
        {
            var rawHex = string.IsNullOrWhiteSpace(hexInputBox.Text) ? "01 03 00 00 00 0A C5 CD" : hexInputBox.Text.Trim();
            var parsed = ProtocolFrameService.ParseHexFrame(rawHex, FrameEndianness.BigEndian, checkTrailingModbusCrc: true);
            output.Text = $"输入帧：{rawHex}\n字节数：{parsed.Bytes.Length}\nModbus CRC16：0x{parsed.Crc16Modbus:X4}（尾字节校验：{(parsed.ModbusCrcValid == true ? "通过" : "未通过")}）\nIEEE CRC32：0x{parsed.Crc32:X8}\nUInt16 (BigEndian)：{string.Join(", ", parsed.UInt16Values.Select(v => $"0x{v:X4}"))}";
        }));
        stack.Children.Add(row);

        var serialBar = new WrapPanel { Margin = new(0, 4, 0, 0) };
        var portBox = new ComboBox { MinWidth = 120, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(portBox, "串口端口选择");
        portBox.IsEditable = true;

        var baudBox = new ComboBox { MinWidth = 96, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(baudBox, "波特率选择");
        foreach (var b in new[] { 9600, 115200, 460800, 921600 }) baudBox.Items.Add(b);
        baudBox.SelectedItem = 115200;

        var txBox = new TextBox { MinWidth = 180, Margin = new(0, 0, 8, 6), ToolTip = "输入要发送的 AT / 调试指令" };
        AutomationProperties.SetName(txBox, "串口发送指令");

        serialBar.Children.Add(portBox);
        serialBar.Children.Add(baudBox);
        serialBar.Children.Add(ActionBtn("刷新 COM", () =>
        {
            portBox.Items.Clear();
            foreach (var p in EmbeddedProbeAndFlasher.ListSerialPorts()) portBox.Items.Add(p.PortName);
            if (portBox.Items.Count > 0) portBox.SelectedIndex = 0;
            output.Text = portBox.Items.Count == 0 ? "未发现可用 COM 端口。" : $"已刷新串口列表：共 {portBox.Items.Count} 个。";
        }));
        serialBar.Children.Add(ActionBtn("打开 / 关闭串口", () =>
        {
            if (serialSession is not null)
            {
                serialSession.Dispose();
                serialSession = null;
                output.AppendText($"{Environment.NewLine}[串口已关闭]{Environment.NewLine}");
                return;
            }
            if (flashTask is { IsCompleted: false }) throw new InvalidOperationException("请先等待烧录退出。");
            var portName = portBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(portName))
            {
                output.Text = "请先扫描并选择一个可用的 COM 端口。";
                return;
            }
            var baud = baudBox.SelectedItem is int b ? b : 115200;
            var session = new Win32SerialSession(new SerialPortConfig { PortName = portName, BaudRate = baud });
            session.LineReceived += entry =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var prefix = entry.IsErrorHighlight ? "[CRASH!] " : "";
                    AppendBounded(output, $"{prefix}{entry.TimestampUtc:HH:mm:ss} [{entry.Direction}] {entry.Text}{Environment.NewLine}");
                    output.ScrollToEnd();
                });
            };
            session.Open();
            serialSession = session;
            output.Text = $"已打开串口 {portName} @ {baud} bps（实时监听中，再次点击关闭）。{Environment.NewLine}";
        }));
        serialBar.Children.Add(txBox);
        serialBar.Children.Add(ActionBtnAsync("发送指令", async () =>
        {
            if (serialSession is null || !serialSession.IsOpen)
            {
                output.Text = "请先打开串口。";
                return;
            }
            await serialSession.SendTextAsync(txBox.Text);
        }));
        serialBar.Children.Add(ActionBtnAsync("DTR/RTS 复位", async () =>
        {
            if (serialSession is null || !serialSession.IsOpen)
            {
                output.Text = "请先打开串口。";
                return;
            }
            await serialSession.PulseResetAsync();
        }));
        serialBar.Children.Add(ActionBtn("提取会话崩溃行", () =>
        {
            if (serialSession is null)
            {
                output.Text = "当前没有活跃串口会话。";
                return;
            }
            var crashes = serialSession.ExtractRecentCrashLines();
            output.Text = crashes.Count == 0
                ? "当前串口会话暂未捕获 HardFault / Guru Meditation / Panic 日志。"
                : string.Join(Environment.NewLine, crashes.Select(c => $"{c.TimestampUtc:HH:mm:ss} {c.Text}"));
        }));
        stack.Children.Add(serialBar);

        var project = new TextBox { MinWidth = 240, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(project, "烧录项目目录"); Hint.SetText(project, "项目目录（用于独立保存烧录配置）");
        var nameBox = new TextBox { MinWidth = 120, Text = "默认烧录配置", Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(nameBox, "烧录配置名称");
        var familyBox = new ComboBox { MinWidth = 100, Margin = new(0, 0, 8, 6), ItemsSource = Enum.GetValues<EmbeddedTargetFamily>(), SelectedItem = EmbeddedTargetFamily.Stm32 };
        AutomationProperties.SetName(familyBox, "烧录芯片家族");
        var chipBox = new TextBox { MinWidth = 160, Text = "STM32F407VET6", Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(chipBox, "烧录芯片型号");
        var toolBox = new TextBox { MinWidth = 240, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(toolBox, "烧录工具路径"); Hint.SetText(toolBox, "选择工具可执行文件，不会自动选首个工具");
        var fwPathBox = new TextBox { MinWidth = 240, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(fwPathBox, "固件路径"); Hint.SetText(fwPathBox, "固件文件路径 (.bin / .hex / .elf)");
        var ifaceBox = new ComboBox { MinWidth = 100, Margin = new(0, 0, 8, 6), ItemsSource = Enum.GetValues<EmbeddedInterface>(), SelectedItem = EmbeddedInterface.Swd };
        AutomationProperties.SetName(ifaceBox, "烧录接口");
        var baseAddrBox = new TextBox { MinWidth = 110, Text = "0x08000000", Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(baseAddrBox, "固件基地址");
        var adapterBox = new TextBox { MinWidth = 240, Text = "interface/stlink.cfg", Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(adapterBox, "OpenOCD 调试适配器配置");
        var reset = new CheckBox { Content = "烧录后复位", IsChecked = true, Margin = new(0, 6, 8, 6) };
        var projectRow = new WrapPanel(); projectRow.Children.Add(project);
        projectRow.Children.Add(ActionBtn("选择烧录项目", () => { var dialog = new OpenFolderDialog(); if (dialog.ShowDialog(this) == true) project.Text = dialog.FolderName; }));
        projectRow.Children.Add(nameBox); stack.Children.Add(projectRow);
        var targetRow = new WrapPanel(); targetRow.Children.Add(familyBox); targetRow.Children.Add(chipBox); targetRow.Children.Add(ifaceBox); targetRow.Children.Add(baseAddrBox); targetRow.Children.Add(adapterBox); targetRow.Children.Add(reset); stack.Children.Add(targetRow);
        var filesRow = new WrapPanel(); filesRow.Children.Add(toolBox);
        filesRow.Children.Add(ActionBtn("选择烧录工具", () => { var dialog = new OpenFileDialog { Filter = "烧录工具|*.exe", Title = "选择 STM32_Programmer_CLI、openocd、probe-rs 或 esptool" }; if (dialog.ShowDialog(this) == true) toolBox.Text = dialog.FileName; }));
        filesRow.Children.Add(fwPathBox);
        filesRow.Children.Add(ActionBtn("选择固件", () => { var dialog = new OpenFileDialog { Filter = "固件|*.bin;*.hex;*.elf" }; if (dialog.ShowDialog(this) == true) fwPathBox.Text = dialog.FileName; })); stack.Children.Add(filesRow);
        EmbeddedProjectSettings ReadFlashSettings() => new()
        {
            ProjectDirectory = project.Text.Trim(), ToolPath = toolBox.Text.Trim(), SerialPort = portBox.Text.Trim(),
            Profile = new EmbeddedFlashProfile { Name = nameBox.Text.Trim(), Family = (EmbeddedTargetFamily)familyBox.SelectedItem,
                ChipModel = chipBox.Text.Trim(), Interface = (EmbeddedInterface)ifaceBox.SelectedItem, FirmwarePath = fwPathBox.Text.Trim(),
                BaseAddress = baseAddrBox.Text.Trim(), BaudRate = baudBox.SelectedItem is int baud ? baud : 115200, ResetAfterFlash = reset.IsChecked == true, OpenOcdInterfaceConfig = adapterBox.Text.Trim() }
        };
        var actions = new WrapPanel();
        actions.Children.Add(ActionBtn("保存项目烧录配置", () => { EmbeddedProjectStore.Save(ReadFlashSettings()); output.Text = "已保存该项目的烧录工具、芯片、固件、端口和接口配置。"; }));
        actions.Children.Add(ActionBtn("载入项目烧录配置", () =>
        {
            var saved = EmbeddedProjectStore.Load(project.Text.Trim()) ?? throw new IOException("此项目尚未保存烧录配置。");
            nameBox.Text = saved.Profile.Name; familyBox.SelectedItem = saved.Profile.Family; chipBox.Text = saved.Profile.ChipModel;
            ifaceBox.SelectedItem = saved.Profile.Interface; fwPathBox.Text = saved.Profile.FirmwarePath; baseAddrBox.Text = saved.Profile.BaseAddress;
            adapterBox.Text = saved.Profile.OpenOcdInterfaceConfig; baudBox.SelectedItem = saved.Profile.BaudRate; reset.IsChecked = saved.Profile.ResetAfterFlash; toolBox.Text = saved.ToolPath; portBox.Text = saved.SerialPort;
            output.Text = "已载入配置。执行前请核对硬件和固件。";
        }));
        actions.Children.Add(ActionBtn("预览烧录命令", () =>
        {
            var settings = ReadFlashSettings();
            var args = EmbeddedProbeAndFlasher.BuildFlashCommand(settings.Profile, settings.ToolPath, settings.SerialPort);
            output.Text = settings.ToolPath + "\n" + string.Join("\n", args.Select((arg, i) => $"[{i}] {arg}"));
        }));
        var execute = ActionBtnAsync("确认并烧录", async () =>
        {
            if (flashTask is { IsCompleted: false }) throw new InvalidOperationException("另一个烧录仍在运行。");
            var settings = ReadFlashSettings();
            var args = EmbeddedProbeAndFlasher.BuildFlashCommand(settings.Profile, settings.ToolPath, settings.SerialPort);
            if (!File.Exists(settings.Profile.FirmwarePath) || !File.Exists(settings.ToolPath)) throw new FileNotFoundException("固件或烧录工具不存在。");
            if (MessageBox.Show(this, $"即将写入真实硬件，请核对：\n芯片：{settings.Profile.ChipModel}\n接口：{settings.Profile.Interface} / {settings.SerialPort}\n地址：{settings.Profile.BaseAddress}\n固件：{settings.Profile.FirmwarePath}\n工具：{settings.ToolPath}\n\n{string.Join(" ", args.Select(ProtectedProcess.Quote))}\n\n确认执行烧录？", "确认固件写入", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var previousSerial = serialSession?.Config.Copy();
            serialSession?.Dispose(); serialSession = null;
            flashCancellation?.Dispose(); flashCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            output.Text = "正在烧录；取消后会等待进程和子进程退出。\n";
            async Task RunFlash()
            {
                try
                {
                    var result = await EmbeddedProbeAndFlasher.ExecuteFlashAsync(settings.Profile, settings.ToolPath, settings.SerialPort,
                        text => Dispatcher.Invoke(() => AppendBounded(output, text)), flashCancellation.Token);
                    AppendBounded(output, $"\n[烧录{(result.Success ? "成功" : "失败")}] 退出码：{result.ExitCode}\n");
                }
                catch (OperationCanceledException) { AppendBounded(output, "\n[烧录已取消，进程已退出]\n"); }
                finally
                {
                    if (previousSerial is not null && !closing)
                    {
                        var restored = new Win32SerialSession(previousSerial);
                        try
                        {
                            restored.LineReceived += entry => Dispatcher.InvokeAsync(() => AppendBounded(output, $"{entry.TimestampUtc:HH:mm:ss} [{entry.Direction}] {entry.Text}\n"));
                            restored.Open(); serialSession = restored;
                            AppendBounded(output, $"[已恢复原串口 {previousSerial.PortName} @ {previousSerial.BaudRate}]\n");
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException) { restored.Dispose(); AppendBounded(output, "[串口恢复失败，请手动重开] " + ex.Message + "\n"); }
                    }
                }
            }
            flashTask = RunFlash();
            try { await flashTask; } finally { flashTask = null; }
        });
        execute.Style = (Style)Application.Current.FindResource("PrimaryButton"); actions.Children.Add(execute);
        actions.Children.Add(ActionBtn("取消烧录", () => { flashCancellation?.Cancel(); AppendBounded(output, "\n[正在取消，等待退出]\n"); }));
        stack.Children.Add(actions);
        // Keep the firmware task primary; serial and protocol helpers remain one tab away.
        targetRow.Children.Clear();
        foreach (var (label, control) in new (string, FrameworkElement)[] { ("芯片家族", familyBox), ("芯片型号", chipBox), ("接口", ifaceBox), ("基地址", baseAddrBox), ("OpenOCD 适配器", adapterBox) })
            targetRow.Children.Add(LabeledField(label, control));
        targetRow.Children.Add(reset);
        var flashPort = new TextBox { Text = portBox.Text, MinWidth = 100, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(flashPort, "烧录串口"); Hint.SetText(flashPort, "COM3");
        flashPort.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding("Text") { Source = portBox, Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
        targetRow.Children.Add(LabeledField("串口（UART / USB）", flashPort));
        var flashBaud = new ComboBox { ItemsSource = new[] { 9600, 115200, 460800, 921600 }, SelectedItem = 115200, MinWidth = 100, Margin = new(0, 0, 8, 6) };
        flashBaud.SelectionChanged += (_, _) => baudBox.SelectedItem = flashBaud.SelectedItem;
        baudBox.SelectionChanged += (_, _) => flashBaud.SelectedItem = baudBox.SelectedItem;
        targetRow.Children.Add(LabeledField("波特率", flashBaud));
        foreach (var element in new UIElement[] { row, serialBar, projectRow, targetRow, filesRow, actions }) stack.Children.Remove(element);
        var projectPicker = projectRow.Children.OfType<Button>().Single();
        var filePickers = filesRow.Children.OfType<Button>().ToArray();
        projectRow.Children.Clear(); filesRow.Children.Clear(); targetRow.Children.Clear();
        UIElement PathField(string label, TextBox input, Button choose)
        {
            input.MinWidth = 0; input.Margin = new(0, 0, 8, 0); choose.Margin = new(0);
            var grid = new Grid { Margin = new(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.Children.Add(input); Grid.SetColumn(choose, 1); grid.Children.Add(choose);
            return LabeledField(label, grid);
        }
        var flashPanel = new StackPanel { Margin = new(0, 10, 0, 0) };
        flashPanel.Children.Add(PathField("项目目录", project, projectPicker));
        var targetFields = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        foreach (var (label, control) in new (string, FrameworkElement)[] { ("配置名称", nameBox), ("芯片家族", familyBox), ("芯片型号", chipBox),
            ("接口", ifaceBox), ("基地址", baseAddrBox), ("OpenOCD 适配器", adapterBox), ("串口（UART / USB）", flashPort), ("波特率", flashBaud) })
        {
            // Controls previously lived in temporary label groups; detach before composing the aligned form.
            if (control.Parent is Panel parent) parent.Children.Remove(control);
            control.MinWidth = 0; control.Margin = new(0); targetFields.Children.Add(LabeledField(label, control));
        }
        targetFields.Children.Add(reset);
        flashPanel.SizeChanged += (_, _) => targetFields.Columns = flashPanel.ActualWidth < 650 ? 2 : 3;
        flashPanel.Children.Add(targetFields);
        flashPanel.Children.Add(PathField("烧录工具", toolBox, filePickers[0]));
        flashPanel.Children.Add(PathField("固件文件", fwPathBox, filePickers[1]));
        flashPanel.Children.Add(actions);
        var embeddedTabs = new TabControl();
        embeddedTabs.Items.Add(new TabItem { Header = "固件烧录", Content = flashPanel });
        embeddedTabs.Items.Add(new TabItem { Header = "串口终端", Content = serialBar });
        embeddedTabs.Items.Add(new TabItem { Header = "协议与诊断", Content = row });
        stack.Children.Add(embeddedTabs);


        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        panel.Children.Add(output);
        return panel;
    }

    private UIElement BuildSchematicPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var output = OutputBox("电路图解析结果（hardware-pinout.md）");
        SchematicSummary? currentSummary = null;
        var top = SectionCard("打开原理图或 KiCad 导出的 S-expression 网表 (.net)。只有已证明的物理引脚连接才能导出硬件规则与网表；BOM 仅作器件清单。");
        var stack = (StackPanel)top.Child;
        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        row.Children.Add(ActionBtn("选择电路图 / BOM 文件解析", () =>
        {
            var dialog = new OpenFileDialog
            {
                Filter = "电路图与BOM|*.kicad_sch;*.net;*.kicad_net;*.json;*.sch;*.csv|所有文件|*.*",
                Title = "选择电路图或 BOM 文件"
            };
            if (dialog.ShowDialog(this) != true) return;
            currentSummary = SchematicParser.ParseFile(dialog.FileName);
            output.Text = currentSummary.ToHardwarePinoutMarkdown();
        }));
        row.Children.Add(ActionBtn("复制解析结果", () =>
        {
            if (string.IsNullOrWhiteSpace(output.Text)) return;
            Clipboard.SetText(output.Text);
            MessageBox.Show(this, "已复制解析结果及连接可信度说明。", "复制成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }));
        row.Children.Add(ActionBtn("导出为 hardware-pinout.md", () =>
        {
            if (currentSummary is null) return;
            currentSummary.RequireReliableConnectivity();
            var save = new SaveFileDialog { FileName = "hardware-pinout.md", Filter = "Markdown|*.md|所有文件|*.*" };
            if (save.ShowDialog(this) != true) return;
            File.WriteAllText(save.FileName, currentSummary.ToHardwarePinoutMarkdown(), Encoding.UTF8);
        }));
        row.Children.Add(ActionBtn("导出 KiCad 网表", () =>
        {
            if (currentSummary is null) throw new InvalidOperationException("请先解析原理图或网表。");
            var netlist = currentSummary.ToKiCadNetlist();
            var save = new SaveFileDialog { FileName = "hardware.net", Filter = "KiCad S-expression 网表|*.net" };
            if (save.ShowDialog(this) == true) File.WriteAllText(save.FileName, netlist, new UTF8Encoding(false));
        }));
        row.Children.Add(ActionBtn("KiCad 导出步骤", () =>
        {
            output.Text = "在 KiCad 原理图编辑器中打开项目：\n1. 运行电气规则检查，修正连接错误。\n2. 文件 → 导出 → 网表，选择 KiCad 格式并保存 .net。\n3. 回到此页选择 .net，核对物理引脚与网络。\n4. 导出 hardware-pinout.md 或在串口与烧录页注入项目规则。\n\n也可使用：kicad-cli sch export netlist --format kicadsexpr -o hardware.net 项目.kicad_sch";
        }));
        stack.Children.Add(row);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        panel.Children.Add(output);
        return panel;
    }

    private bool ConfirmDeepClean(IReadOnlyList<DeepCleanCandidate> selected)
    {
        var dialog = new Window
        {
            Owner = this, Title = "确认深度清理", Width = Math.Min(760, SystemParameters.WorkArea.Width - 36),
            Height = Math.Min(580, SystemParameters.WorkArea.Height - 36), MinWidth = 440, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.Resources[typeof(Window)]
        };
        var root = new DockPanel { Margin = new(18) };
        var summary = new TextBlock
        {
            Text = $"将删除下列 {selected.Count} 项，预计释放 {selected.Sum(item => item.EstimatedBytes) / 1024.0 / 1024.0:F2} MB。请核对全部路径；删除后不能在此撤销。目录项会清理其扫描范围内的内容。",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12)
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        DockPanel.SetDock(summary, Dock.Top); root.Children.Add(summary);
        var footer = new StackPanel { Margin = new(0, 12, 0, 0) };
        var optional = selected.Where(item => !item.DefaultSelected).ToArray();
        var acknowledgment = new CheckBox
        {
            Content = new TextBlock { Text = "我已逐项核对默认未勾选项，确认删除。开发包缓存可能影响离线构建。", TextWrapping = TextWrapping.Wrap },
            IsChecked = false, Visibility = optional.Length > 0 ? Visibility.Visible : Visibility.Collapsed, Margin = new(0, 0, 0, 12)
        };
        AutomationProperties.SetName(acknowledgment, "确认删除默认未勾选项");
        footer.Children.Add(acknowledgment);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 88, Margin = new(0, 0, 8, 0) };
        var confirm = new Button { Content = "确认删除所列路径", IsEnabled = optional.Length == 0, MinWidth = 140, Style = (Style)Application.Current.FindResource("DangerButton") };
        acknowledgment.Checked += (_, _) => confirm.IsEnabled = true;
        acknowledgment.Unchecked += (_, _) => confirm.IsEnabled = optional.Length == 0;
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(confirm); footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var paths = OutputBox("待删除的完整路径");
        paths.MaxHeight = double.PositiveInfinity; paths.MinHeight = 100;
        paths.TextWrapping = TextWrapping.NoWrap;
        paths.Text = string.Join(Environment.NewLine + Environment.NewLine, selected.Select(item =>
            $"{(item.DefaultSelected ? "" : "[默认未勾选，需另行确认] ")}[{item.Category}] {item.Title}{Environment.NewLine}{item.Path}"
            + (string.IsNullOrWhiteSpace(item.RiskNote) ? "" : Environment.NewLine + item.RiskNote)));
        root.Children.Add(paths); dialog.Content = root; UiScale.Apply(dialog);
#if INTEGRATION_TESTS
        dialog.Loaded += (_, _) => CleanerConfirmationOpenedForChecks?.Invoke(dialog);
#endif
        return dialog.ShowDialog() == true;
    }

    private static string FirewallStateText(bool? enabled) => enabled switch { true => "开", false => "关", null => "未能读取" };

    private bool ConfirmProcessTermination(ProcessSummaryInfo process, TextBox output)
    {
        if (process.StartTimeUtc is not { } started)
        {
            output.Text = $"无法核对进程 {process.ProcessName} (PID {process.ProcessId}) 的启动时间，已拒绝结束；请刷新进程列表后重试。";
            return false;
        }
        return MessageBox.Show(this,
            $"确认仅结束此进程？其子进程不会随之结束。\n\n名称：{process.ProcessName}\nPID：{process.ProcessId}\n启动时间：{started.LocalDateTime:yyyy-MM-dd HH:mm:ss.fff}\n路径：{process.ExecutablePath}\n\n执行前会再次核对进程身份；未保存的数据可能丢失。",
            "确认结束所选进程", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private sealed record StartupTableRow(string Name, string StatusText, string Location, string Command, StartupEntryInfo Raw);
    private sealed record ProcessTableRow(int ProcessId, string ProcessName, string MemoryText, string FlagText, string ExecutablePath, ProcessSummaryInfo Raw);

    private static ListView StructuredTable(string name, params (string Label, string Property, double Width)[] columns)
    {
        var view = new GridView { ColumnHeaderContainerStyle = (Style)Application.Current.FindResource("ApiHubColumnHeader") };
        foreach (var col in columns)
            view.Columns.Add(new GridViewColumn { Header = col.Label, DisplayMemberBinding = new System.Windows.Data.Binding(col.Property), Width = col.Width });
        var list = new ListView
        {
            View = view,
            SelectionMode = SelectionMode.Single,
            BorderThickness = new(1),
            ItemContainerStyle = (Style)Application.Current.FindResource("ApiHubListItem")
        };
        list.SetResourceReference(BackgroundProperty, "Surface");
        list.SetResourceReference(ForegroundProperty, "Ink");
        list.SetResourceReference(BorderBrushProperty, "Line");
        AutomationProperties.SetName(list, name);
        return list;
    }

    private UIElement BuildSecurityPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var output = OutputBox("安全防护与体检详情");
        output.MinHeight = 110;
        var top = SectionCard("对标火绒日常防护：实时进程监控与结束、开机启动项管理（支持安全禁用与恢复）、Windows 防火墙与 Hosts 篡改检查。");
        var stack = (StackPanel)top.Child;

        var statusLine = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 8), Text = "点击「全面安全体检」或分别刷新进程与启动项列表。" };
        statusLine.SetResourceReference(TextBlock.ForegroundProperty, "TechAccent");
        var securityCardsHost = new WrapPanel { Margin = new(0, 0, 0, 8) };
        void RefreshSecurityCards(SystemProtectionStatus? prot = null, SecurityHygieneReport? audit = null)
        {
            prot ??= SystemDeepCleanerService.InspectSystemProtection();
            audit ??= SystemDeepCleanerService.RunSecurityHygieneAudit();
            securityCardsHost.Children.Clear();
            var fwOk = prot.DomainFirewallEnabled == true && prot.PrivateFirewallEnabled == true && prot.PublicFirewallEnabled == true;
            var fwUnknown = prot.DomainFirewallEnabled is null || prot.PrivateFirewallEnabled is null || prot.PublicFirewallEnabled is null;
            var fwCard = VisualControls.CreateInfoCard(
                "Windows 防火墙状态",
                $"域:{FirewallStateText(prot.DomainFirewallEnabled)} · 专用:{FirewallStateText(prot.PrivateFirewallEnabled)} · 公用:{FirewallStateText(prot.PublicFirewallEnabled)}",
                fwUnknown ? "未能读取全部状态" : fwOk ? "全开防护" : "部分关闭",
                fwOk ? "BannerOk" : "BannerWait",
                fwOk ? "StatusOk" : "StatusWait");
            fwCard.Width = 245;
            fwCard.Margin = new(0, 0, 10, 6);
            securityCardsHost.Children.Add(fwCard);

            var hostsCard = VisualControls.CreateInfoCard(
                "Hosts 文件审计",
                $"自定义条目 {prot.CustomHostsCount} · 非回环 {prot.NonLoopbackHosts.Count}",
                prot.NonLoopbackHosts.Count == 0 ? "纯净" : "需关注",
                prot.NonLoopbackHosts.Count == 0 ? "BannerOk" : "BannerWait",
                prot.NonLoopbackHosts.Count == 0 ? "StatusOk" : "StatusWait");
            hostsCard.Width = 235;
            hostsCard.Margin = new(0, 0, 10, 6);
            securityCardsHost.Children.Add(hostsCard);

            var memGauge = VisualControls.CreateGaugeBar(
                "实时内存负载",
                audit.MemoryUsedPercent,
                $"{audit.MemoryUsedPercent:F1}% · 可用 {audit.AvailableMemoryMb} MB",
                audit.MemoryUsedPercent >= 85 ? "StatusBad" : audit.MemoryUsedPercent >= 70 ? "StatusWait" : "StatusOk");
            memGauge.Width = 250;
            memGauge.Margin = new(0, 0, 0, 6);
            securityCardsHost.Children.Add(memGauge);
        }
#if INTEGRATION_TESTS
        SetSecuritySummaryForChecks = (protection, audit) => RefreshSecurityCards(protection, audit);
#endif

        var startupTable = StructuredTable("开机启动项列表", ("名称", "Name", 150), ("状态", "StatusText", 110), ("位置", "Location", 240), ("命令行", "Command", 320));
        startupTable.MaxHeight = 140;
        startupTable.MinHeight = 90;
        startupTable.Margin = new(0, 0, 0, 8);

        var procSearchBox = new TextBox { MinWidth = 220, Margin = new(0, 0, 8, 6) };
        Hint.SetText(procSearchBox, "搜索进程名、PID 或路径…");
        AutomationProperties.SetName(procSearchBox, "搜索进程");

        var processTable = StructuredTable("高占用与可疑进程列表", ("PID", "ProcessId", 68), ("进程名", "ProcessName", 150), ("内存", "MemoryText", 88), ("安全标记", "FlagText", 110), ("可执行路径", "ExecutablePath", 410));
        processTable.MaxHeight = 160;
        processTable.MinHeight = 100;
        processTable.Margin = new(0, 0, 0, 8);

        var allProcesses = Array.Empty<ProcessSummaryInfo>();

        void RenderStartups(IReadOnlyList<StartupEntryInfo> items)
        {
            startupTable.ItemsSource = items.Select(item => new StartupTableRow(
                item.Name,
                item.IsSuspicious ? $"⚠ {item.Reason}" : "✓ 正常",
                item.Location,
                item.Command,
                item)).ToArray();
        }

        void ApplyProcessFilter()
        {
            var query = procSearchBox.Text.Trim();
            IEnumerable<ProcessSummaryInfo> filtered = allProcesses;
            if (query.Length > 0)
                filtered = filtered.Where(p =>
                    p.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || p.ProcessId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                    || p.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase));
            processTable.ItemsSource = filtered.Select(p => new ProcessTableRow(
                p.ProcessId,
                p.ProcessName,
                $"{p.MemoryMb:F1} MB",
                p.IsSuspiciousTemp ? "⚠ 临时目录" : p.IsProtected ? "🛡 系统保护" : "正常",
                p.ExecutablePath,
                p)).ToArray();
        }

        void RenderProcesses(IReadOnlyList<ProcessSummaryInfo> items)
        {
            allProcesses = items.ToArray();
            ApplyProcessFilter();
        }

        procSearchBox.TextChanged += (_, _) => ApplyProcessFilter();

        var startupMenu = new ContextMenu();
        var miDisableStartup = new MenuItem { Header = "禁用此启动项" };
        miDisableStartup.Click += (_, _) =>
        {
            if (startupTable.SelectedItem is not StartupTableRow row) return;
            if (MessageBox.Show(this, $"确认禁用启动项「{row.Name}」？\n位置：{row.Location}", "禁用启动项", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var ok = SystemDeepCleanerService.DisableStartupItem(row.Raw, out var msg);
            output.Text = msg;
            if (ok) RenderStartups(SystemDeepCleanerService.InspectStartupItems());
        };
        var miCopyStartupCmd = new MenuItem { Header = "复制命令行" };
        miCopyStartupCmd.Click += (_, _) => { if (startupTable.SelectedItem is StartupTableRow row) Clipboard.SetText(row.Command); };
        startupMenu.Items.Add(miDisableStartup);
        startupMenu.Items.Add(miCopyStartupCmd);
        startupTable.ContextMenu = startupMenu;

        var procMenu = new ContextMenu();
        var miKillProc = new MenuItem { Header = "安全结束此进程" };
        miKillProc.Click += (_, _) =>
        {
            if (processTable.SelectedItem is not ProcessTableRow row) return;
            if (row.Raw.IsProtected) { output.Text = $"进程 {row.ProcessName} (PID {row.ProcessId}) 属于受保护系统进程，禁止结束。"; return; }
            if (!ConfirmProcessTermination(row.Raw, output)) return;
            var ok = SystemDeepCleanerService.TryTerminateProcessSafe(row.Raw, out var msg);
            output.Text = msg;
            if (ok) RenderProcesses(SystemDeepCleanerService.GetTopProcesses(50));
        };
        var miOpenProcFolder = new MenuItem { Header = "打开文件所在目录" };
        miOpenProcFolder.Click += (_, _) =>
        {
            if (processTable.SelectedItem is not ProcessTableRow row || !File.Exists(row.ExecutablePath)) return;
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{row.ExecutablePath}\"");
        };
        var miCopyProcPath = new MenuItem { Header = "复制可执行路径" };
        miCopyProcPath.Click += (_, _) => { if (processTable.SelectedItem is ProcessTableRow row) Clipboard.SetText(row.ExecutablePath); };
        procMenu.Items.Add(miKillProc);
        procMenu.Items.Add(miOpenProcFolder);
        procMenu.Items.Add(miCopyProcPath);
        processTable.ContextMenu = procMenu;

        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        var auditBtn = ActionBtnAsync("全面安全体检", async () =>
        {
            output.Text = "正在执行安全体检（内存、防火墙、Hosts、启动项、临时目录进程）...";
            var audit = await Task.Run(() => SystemDeepCleanerService.RunSecurityHygieneAudit());
            var prot = await Task.Run(() => SystemDeepCleanerService.InspectSystemProtection());
            var procs = await Task.Run(() => SystemDeepCleanerService.GetTopProcesses(50));
            RenderStartups(audit.StartupItems);
            RenderProcesses(procs);
            RefreshSecurityCards(prot, audit);

            var fwText = $"域:{FirewallStateText(prot.DomainFirewallEnabled)} 专用:{FirewallStateText(prot.PrivateFirewallEnabled)} 公用:{FirewallStateText(prot.PublicFirewallEnabled)}";
            statusLine.Text = $"内存 {audit.MemoryUsedPercent:F1}% ({audit.AvailableMemoryMb} MB 可用) · 防火墙 [{fwText}] · 启动项 {audit.StartupItems.Count} · 告警 {audit.Warnings.Count}";

            var sb = new StringBuilder();
            sb.AppendLine($"【系统防护状态】防火墙：{fwText} | Hosts 自定义条目：{prot.CustomHostsCount}（非回环：{prot.NonLoopbackHosts.Count}）");
            sb.AppendLine($"【内存状态】已用 {audit.MemoryUsedPercent:F1}%（可用 {audit.AvailableMemoryMb} MB / 总计 {audit.TotalMemoryMb} MB）");
            sb.AppendLine($"【启动项与进程】启动项 {audit.StartupItems.Count} 项（可疑 {audit.StartupItems.Count(static s => s.IsSuspicious)}），临时目录可疑进程 {audit.SuspiciousProcessCount} 个");
            if (prot.NonLoopbackHosts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【非回环 Hosts 记录】");
                foreach (var h in prot.NonLoopbackHosts.Take(20))
                    sb.AppendLine($"- {h.IpAddress} -> {h.HostName}");
            }
            if (audit.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【安全告警】");
                foreach (var w in audit.Warnings)
                    sb.AppendLine($"- {w}");
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine("未发现高风险启动项或临时目录可疑进程。");
            }
            output.Text = sb.ToString();
        });
        auditBtn.Style = (Style)Application.Current.FindResource("PrimaryButton");
        row.Children.Add(auditBtn);

        row.Children.Add(ActionBtnAsync("刷新启动项", async () =>
        {
            var items = await Task.Run(() => SystemDeepCleanerService.InspectStartupItems());
            RenderStartups(items);
            output.Text = $"已刷新开机启动项：共 {items.Count} 项。";
        }));

        row.Children.Add(ActionBtn("禁用所选启动项", () =>
        {
            if (startupTable.SelectedItem is not StartupTableRow selected)
            {
                output.Text = "请先在下方「开机启动项列表」中选择一项。";
                return;
            }
            if (MessageBox.Show(this, $"确认禁用启动项「{selected.Name}」？\n位置：{selected.Location}", "禁用启动项", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            var ok = SystemDeepCleanerService.DisableStartupItem(selected.Raw, out var msg);
            output.Text = msg;
            if (ok) RenderStartups(SystemDeepCleanerService.InspectStartupItems());
        }));

        row.Children.Add(ActionBtn("恢复已禁用启动项", () =>
        {
            SystemDeepCleanerService.RestoreAllDisabledStartupItems(out var msg);
            output.Text = msg;
            RenderStartups(SystemDeepCleanerService.InspectStartupItems());
        }));

        row.Children.Add(ActionBtnAsync("刷新进程监控", async () =>
        {
            var procs = await Task.Run(() => SystemDeepCleanerService.GetTopProcesses(50));
            RenderProcesses(procs);
            output.Text = $"已刷新内存占用 Top {procs.Count} 进程。";
        }));

        var killBtn = ActionBtn("结束所选进程", () =>
        {
            if (processTable.SelectedItem is not ProcessTableRow selected)
            {
                output.Text = "请先在下方「高占用与可疑进程列表」中选择一个进程。";
                return;
            }
            if (selected.Raw.IsProtected)
            {
                output.Text = $"进程 {selected.ProcessName} (PID {selected.ProcessId}) 属于受保护系统进程，禁止结束。";
                return;
            }
            if (!ConfirmProcessTermination(selected.Raw, output)) return;
            var ok = SystemDeepCleanerService.TryTerminateProcessSafe(selected.Raw, out var msg);
            output.Text = msg;
            if (ok) RenderProcesses(SystemDeepCleanerService.GetTopProcesses(50));
        });
        killBtn.Style = (Style)Application.Current.FindResource("DangerButton");
        row.Children.Add(killBtn);

        row.Children.Add(ActionBtn("打开 Hosts 文件", () =>
        {
            var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
            if (File.Exists(hostsPath))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{hostsPath}\"");
        }));

        row.Children.Add(ActionBtn("端口占用审计", () =>
        {
            var ports = DevToolboxService.GetListeningPorts();
            output.Text = ports.Count == 0
                ? "未检测到活跃监听端口。"
                : $"当前本机监听端口（共 {ports.Count} 个，显示前 40 项）：\n" + string.Join(Environment.NewLine, ports.Take(40).Select(p => $"{p.Protocol,-4} {p.LocalAddress}:{p.Port,-6} -> PID {p.ProcessId,-6} ({p.ProcessName ?? "unknown"})"));
        }));

        stack.Children.Add(row);
        stack.Children.Add(securityCardsHost);
        stack.Children.Add(statusLine);
        var startupHeader = new TextBlock { Text = "开机启动项（支持右键禁用 / 复制命令行）", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 4) };
        startupHeader.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        stack.Children.Add(startupHeader);
        stack.Children.Add(startupTable);
        var procHeaderDock = new DockPanel { Margin = new(0, 2, 0, 4) };
        DockPanel.SetDock(procSearchBox, Dock.Right);
        procHeaderDock.Children.Add(procSearchBox);
        var procHeader = new TextBlock { Text = "进程与内存监控（支持右键打开目录 / 安全结束）", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        procHeader.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        procHeaderDock.Children.Add(procHeader);
        stack.Children.Add(procHeaderDock);
        stack.Children.Add(processTable);

        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        panel.Children.Add(output);
        return panel;
    }

    private UIElement BuildAgentConfigsPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var top = SectionCard("实时解析本机 Claude Code、Codex、Gemini CLI、OpenCode 与 Antigravity 的配置文件（自动脱敏 API Key / Token），图形化展示当前端点、模型与 MCP 服务数量。");
        var topStack = (StackPanel)top.Child;

        var cardsPanel = new WrapPanel { Margin = new(0, 2, 0, 8) };
        var summaryHost = new ContentControl { Margin = new(0, 0, 0, 8) };

        void RefreshAgentCards()
        {
            var summaries = AgentConfigParserService.InspectAndParseAll();
            var configuredCount = summaries.Count(s => s.Exists && string.IsNullOrEmpty(s.ParseError));
            summaryHost.Content = VisualControls.CreateGaugeBar(
                "本机 Agent 配置覆盖率",
                summaries.Count == 0 ? 0 : configuredCount * 100.0 / summaries.Count,
                $"{configuredCount} / {summaries.Count} 已就绪",
                configuredCount > 0 ? "StatusOk" : "Muted");

            cardsPanel.Children.Clear();
            foreach (var item in summaries)
            {
                var (badgeText, badgeBg, badgeFg) = !item.Exists
                    ? ("未检测到", "HeaderSurface", "Muted")
                    : !string.IsNullOrEmpty(item.ParseError)
                        ? ("解析异常", "BannerBad", "StatusBad")
                        : ("已配置", "BannerOk", "StatusOk");

                var bodyStack = new StackPanel();
                void AddField(string key, string val)
                {
                    if (string.IsNullOrWhiteSpace(val)) return;
                    var row = new DockPanel { Margin = new(0, 2, 0, 2) };
                    var k = new TextBlock { Text = key + "：", FontSize = 11.5, FontWeight = FontWeights.SemiBold, MinWidth = 92 };
                    k.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    DockPanel.SetDock(k, Dock.Left);
                    var v = new TextBlock
                    {
                        Text = val,
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.FindResource("MonospaceText")
                    };
                    v.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                    row.Children.Add(k);
                    row.Children.Add(v);
                    bodyStack.Children.Add(row);
                }

                AddField("配置文件", item.ConfigPath);
                AddField("Endpoint", item.ActiveEndpoint);
                AddField("默认模型", item.ActiveModel);
                AddField("鉴权状态", item.AuthStatus);
                AddField("MCP 服务", $"{item.McpServerCount} 个");
                foreach (var kv in item.ParsedFields.Take(4))
                    AddField(kv.Key, kv.Value);
                if (!string.IsNullOrWhiteSpace(item.ParseError))
                    AddField("错误信息", item.ParseError);

                var btnRow = new WrapPanel { Margin = new(0, 8, 0, 0) };
                btnRow.Children.Add(ActionBtn("打开配置位置", () =>
                {
                    if (File.Exists(item.ConfigPath))
                        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{item.ConfigPath}\"");
                    else if (Path.GetDirectoryName(item.ConfigPath) is { } dir && Directory.Exists(dir))
                        System.Diagnostics.Process.Start("explorer.exe", dir);
                    else
                        MessageBox.Show(this, $"配置文件或目录尚不存在：{item.ConfigPath}", "未找到路径", MessageBoxButton.OK, MessageBoxImage.Information);
                }));
                btnRow.Children.Add(ActionBtn("复制脱敏摘要", () =>
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"[{item.DisplayName}] {(item.Exists ? "已配置" : "未配置")}");
                    sb.AppendLine($"Path: {item.ConfigPath}");
                    if (!string.IsNullOrWhiteSpace(item.ActiveEndpoint)) sb.AppendLine($"Endpoint: {item.ActiveEndpoint}");
                    if (!string.IsNullOrWhiteSpace(item.ActiveModel)) sb.AppendLine($"Model: {item.ActiveModel}");
                    if (!string.IsNullOrWhiteSpace(item.AuthStatus)) sb.AppendLine($"Auth: {item.AuthStatus}");
                    sb.AppendLine($"MCP Servers: {item.McpServerCount}");
                    foreach (var kv in item.ParsedFields) sb.AppendLine($"{kv.Key}: {kv.Value}");
                    Clipboard.SetText(sb.ToString());
                }));
                bodyStack.Children.Add(btnRow);

                var card = VisualControls.CreateInfoCard(item.DisplayName, $"Agent ID: {item.AgentId}", badgeText, badgeBg, badgeFg, bodyStack);
                card.Width = 390;
                card.Margin = new(0, 0, 12, 12);
                cardsPanel.Children.Add(card);
            }
        }

        var actionRow = new WrapPanel { Margin = new(0, 0, 0, 8) };
        var refreshBtn = ActionBtn("重新扫描全部 Agent 配置", RefreshAgentCards);
        refreshBtn.Style = (Style)Application.Current.FindResource("PrimaryButton");
        actionRow.Children.Add(refreshBtn);
        topStack.Children.Add(actionRow);
        topStack.Children.Add(summaryHost);

        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = cardsPanel };
        panel.Children.Add(scroll);
        return panel;
    }

    private UIElement BuildGitHubPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var top = SectionCard("GitHub 多账号管理与仓库工作台：支持 PAT 登录验证（Windows DPAPI 加密存储）、一键切换全局 Git 身份（user.name / user.email）、仓库搜索与一键 Clone。");
        var topStack = (StackPanel)top.Child;

        var labelBox = new TextBox { MinWidth = 120, Margin = new(0, 0, 8, 6) };
        Hint.SetText(labelBox, "账号别名（如 Work / Personal）");
        AutomationProperties.SetName(labelBox, "GitHub 账号别名");

        var patBox = new PasswordBox { MinWidth = 240, Margin = new(0, 0, 8, 6), Padding = new(8, 5, 8, 5) };
        AutomationProperties.SetName(patBox, "GitHub PAT Token");

        var repoFilterBox = new TextBox { MinWidth = 200, Margin = new(0, 0, 8, 6) };
        Hint.SetText(repoFilterBox, "筛选仓库名称、语言或描述…");
        AutomationProperties.SetName(repoFilterBox, "筛选 GitHub 仓库");

        var globalGitInfo = new TextBlock { FontSize = 11.5, Margin = new(0, 0, 0, 6) };
        globalGitInfo.SetResourceReference(TextBlock.ForegroundProperty, "TechAccent");
        async Task RefreshGitGlobalBanner()
        {
            var (gName, gEmail) = await Task.Run(() => GitHubIntegrationService.GetCurrentGlobalGitIdentity(), lifetime.Token);
            globalGitInfo.Text = string.IsNullOrWhiteSpace(gName) && string.IsNullOrWhiteSpace(gEmail)
                ? "当前全局 Git 身份：尚未配置 user.name / user.email"
                : $"当前全局 Git 身份：{gName} <{gEmail}>";
        }

        var statusText = new TextBlock { Text = "请添加或激活一个 GitHub 账号以浏览远程仓库。", FontSize = 12, Margin = new(0, 2, 0, 6) };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var accountsPanel = new WrapPanel { Margin = new(0, 0, 0, 10) };
        var reposPanel = new WrapPanel { Margin = new(0, 0, 0, 10) };

        async Task LoadReposForActiveAsync()
        {
            var state = GitHubIntegrationService.LoadState();
            var active = state.Accounts.FirstOrDefault(a => a.Id == state.ActiveAccountId) ?? state.Accounts.FirstOrDefault(a => a.IsActive);
            if (active is null)
            {
                reposPanel.Children.Clear();
                statusText.Text = "当前没有激活的 GitHub 账号。";
                return;
            }

            statusText.Text = $"正在拉取 @{active.Login} 的仓库列表...";
            var token = GitHubIntegrationService.UnprotectToken(active.EncryptedToken);
            var repos = await GitHubIntegrationService.ListRepositoriesAsync(token, repoFilterBox.Text);
            reposPanel.Children.Clear();
            statusText.Text = $"当前激活：@{active.Login} · 共加载 {repos.Count} 个仓库";
            foreach (var repo in repos.Take(30))
            {
                var repoBody = new StackPanel();
                if (!string.IsNullOrWhiteSpace(repo.Description))
                {
                    var desc = new TextBlock { Text = repo.Description, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) };
                    desc.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                    repoBody.Children.Add(desc);
                }
                var meta = new TextBlock
                {
                    Text = $"语言：{(string.IsNullOrWhiteSpace(repo.Language) ? "未知" : repo.Language)} · ★ {repo.StargazersCount} · 更新于 {repo.UpdatedAt.LocalDateTime:yyyy-MM-dd}",
                    FontSize = 11,
                    Margin = new(0, 0, 0, 8)
                };
                meta.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                repoBody.Children.Add(meta);

                var rRow = new WrapPanel();
                rRow.Children.Add(ActionBtnAsync("一键 Clone", async () =>
                {
                    var folder = new OpenFolderDialog { Title = $"选择将 {repo.Name} 克隆到的父目录" };
                    if (folder.ShowDialog(this) != true) return;
                    var dest = Path.Combine(folder.FolderName, repo.Name);
                    await GitHubIntegrationService.CloneRepositoryAsync(repo.CloneUrl, dest, token);
                    MessageBox.Show(this, $"已成功克隆 {repo.FullName} 到：\n{dest}", "Clone 完成", MessageBoxButton.OK, MessageBoxImage.Information);
                }));
                rRow.Children.Add(ActionBtn("复制 Clone URL", () => Clipboard.SetText(repo.CloneUrl)));
                rRow.Children.Add(ActionBtn("在浏览器打开", () => ApiHubBrowser.TryOpenInDefaultChromeProfile(repo.HtmlUrl, out _)));
                repoBody.Children.Add(rRow);

                var card = VisualControls.CreateInfoCard(
                    repo.FullName,
                    repo.HtmlUrl,
                    repo.Private ? "私有" : "公开",
                    repo.Private ? "BannerWait" : "BannerOk",
                    repo.Private ? "StatusWait" : "StatusOk",
                    repoBody);
                card.Width = 375;
                card.Margin = new(0, 0, 12, 12);
                reposPanel.Children.Add(card);
            }
        }

        void RenderAccounts()
        {
            var state = GitHubIntegrationService.LoadState();
            accountsPanel.Children.Clear();
            foreach (var acc in state.Accounts)
            {
                var isActive = acc.IsActive || state.ActiveAccountId == acc.Id;
                var accBody = new StackPanel();
                var info = new TextBlock
                {
                    Text = $"登录名：@{acc.Login}\n邮箱：{(string.IsNullOrWhiteSpace(acc.Email) ? "(未公开)" : acc.Email)}\n验证时间：{(acc.LastVerifiedUtc?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "--")}",
                    FontSize = 11.5,
                    Margin = new(0, 0, 0, 8)
                };
                info.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                accBody.Children.Add(info);

                var btnRow = new WrapPanel();
                btnRow.Children.Add(ActionBtnAsync("设为当前 Git 账号", async () =>
                {
                    await GitHubIntegrationService.SwitchActiveGitAccountAsync(acc, updateGlobalGitConfig: true, ct: lifetime.Token);
                    await RefreshGitGlobalBanner();
                    RenderAccounts();
                    await LoadReposForActiveAsync();
                }));
                btnRow.Children.Add(ActionBtn("在浏览器打开主页", () => ApiHubBrowser.TryOpenInDefaultChromeProfile(acc.HtmlUrl, out _)));
                btnRow.Children.Add(ActionBtn("移除", () =>
                {
                    var latest = GitHubIntegrationService.LoadState();
                    latest.Accounts.RemoveAll(a => a.Id == acc.Id);
                    if (latest.ActiveAccountId == acc.Id)
                        latest.ActiveAccountId = null;
                    foreach (var item in latest.Accounts) item.IsActive = item.Id == latest.ActiveAccountId;
                    GitHubIntegrationService.SaveState(latest);
                    RenderAccounts();
                }));
                accBody.Children.Add(btnRow);

                var card = VisualControls.CreateInfoCard(
                    string.IsNullOrWhiteSpace(acc.Label) ? acc.Login : acc.Label,
                    acc.HtmlUrl,
                    isActive ? "当前激活" : "待命",
                    isActive ? "BannerOk" : "HeaderSurface",
                    isActive ? "StatusOk" : "Muted",
                    accBody);
                card.Width = 375;
                card.Margin = new(0, 0, 12, 12);
                accountsPanel.Children.Add(card);
            }
        }

        var addBar = new WrapPanel { Margin = new(0, 0, 0, 6) };
        addBar.Children.Add(labelBox);
        addBar.Children.Add(patBox);
        var addBtn = ActionBtnAsync("验证并添加 GitHub 账号", async () =>
        {
            var token = patBox.Password.Trim();
            if (string.IsNullOrWhiteSpace(token)) { statusText.Text = "请输入 GitHub PAT Token（ghp_... 或 github_pat_...）。"; return; }
            statusText.Text = "正在连接 GitHub API 验证 Token...";
            var record = await GitHubIntegrationService.VerifyTokenAndFetchUserAsync(token);
            if (!string.IsNullOrWhiteSpace(labelBox.Text))
                record.Label = labelBox.Text.Trim();
            var state = GitHubIntegrationService.LoadState();
            record.IsActive = false;
            state.Accounts.Add(record);
            GitHubIntegrationService.SaveState(state);
            patBox.Clear();
            RenderAccounts();
            await LoadReposForActiveAsync();
        });
        addBtn.Style = (Style)Application.Current.FindResource("PrimaryButton");
        addBar.Children.Add(addBtn);
        topStack.Children.Add(addBar);

        var repoBar = new WrapPanel { Margin = new(0, 0, 0, 4) };
        repoBar.Children.Add(repoFilterBox);
        repoBar.Children.Add(ActionBtnAsync("刷新 Git 身份", RefreshGitGlobalBanner));
        repoBar.Children.Add(ActionBtnAsync("拉取 / 刷新仓库列表", LoadReposForActiveAsync));
        topStack.Children.Add(repoBar);
        topStack.Children.Add(globalGitInfo);
        topStack.Children.Add(statusText);
        globalGitInfo.Text = "点击刷新 Git 身份核对当前全局配置。";

        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var contentStack = new StackPanel();
        var accTitle = new TextBlock { Text = "已登录 GitHub 账号", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 6) };
        accTitle.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        contentStack.Children.Add(accTitle);
        contentStack.Children.Add(accountsPanel);

        var repoTitle = new TextBlock { Text = "远程仓库列表", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new(0, 4, 0, 6) };
        repoTitle.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        contentStack.Children.Add(repoTitle);
        contentStack.Children.Add(reposPanel);

        panel.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = contentStack });
        RenderAccounts();
        return panel;
    }

    private UIElement BuildProxyPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var top = SectionCard("管理本机 Mihomo / sing-box、订阅与 Controller。系统代理的恢复仅限本窗口写入且未被外部改动的设置。");
        var topStack = (StackPanel)top.Child;
        var savedSettings = ClashControllerService.LoadState();
        var mixedPort = new TextBox { Text = savedSettings.MixedPort.ToString(), MinWidth = 90, Margin = new(0, 0, 8, 6) };
        var controllerPort = new TextBox { Text = savedSettings.ControllerPort.ToString(), MinWidth = 90, Margin = new(0, 0, 8, 6) };
        var secret = new PasswordBox { MinWidth = 200, Margin = new(0, 0, 8, 6), ToolTip = "Controller secret（只在此窗口内保留；须与内核配置一致）" };
        AutomationProperties.SetName(mixedPort, "Mixed 代理端口"); AutomationProperties.SetName(controllerPort, "Controller 端口"); AutomationProperties.SetName(secret, "Controller secret");
        var settingsRow = new WrapPanel(); settingsRow.Children.Add(mixedPort); settingsRow.Children.Add(controllerPort); settingsRow.Children.Add(secret);
        settingsRow.Children.Add(ActionBtn("保存端口", () =>
        {
            if (!int.TryParse(mixedPort.Text, out var mixed) || mixed is < 1 or > 65535 || !int.TryParse(controllerPort.Text, out var control) || control is < 1 or > 65535)
                throw new InvalidDataException("端口必须在 1–65535 之间。");
            var state = ClashControllerService.LoadState(); state.MixedPort = mixed; state.ControllerPort = control; ClashControllerService.SaveState(state);
        }));
        topStack.Children.Add(settingsRow);

        var statusCardsHost = new WrapPanel { Margin = new(0, 0, 0, 8) };
        var profileBox = new ComboBox { MinWidth = 220, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(profileBox, "Clash 订阅配置列表");
        var subNameBox = new TextBox { MinWidth = 130, Margin = new(0, 0, 8, 6) };
        Hint.SetText(subNameBox, "订阅名称（如 主力机场）");
        AutomationProperties.SetName(subNameBox, "Clash 订阅名称");
        var subUrlBox = new TextBox { MinWidth = 260, Margin = new(0, 0, 8, 6) };
        Hint.SetText(subUrlBox, "https://... 订阅链接");
        AutomationProperties.SetName(subUrlBox, "Clash 订阅链接");

        var groupsPanel = new WrapPanel { Margin = new(0, 4, 0, 8) };
        var output = OutputBox("Clash 控制与节点测速日志");
        output.MinHeight = 120;

        void RefreshClashHeader()
        {
            var state = ClashControllerService.LoadState();
            var sys = ClashControllerService.GetSystemProxyStatus();
            var kernels = SystemOpsService.DiscoverProxyKernels();
            var activeProfile = state.Profiles.FirstOrDefault(p => p.Id == state.ActiveProfileId) ?? state.Profiles.FirstOrDefault(p => p.IsActive);

            profileBox.Items.Clear();
            foreach (var p in state.Profiles)
            {
                var item = new ComboBoxItem { Content = $"{p.Name} ({p.NodeCount} 节点)", Tag = p.Id };
                profileBox.Items.Add(item);
                if (activeProfile is not null && p.Id == activeProfile.Id)
                    profileBox.SelectedItem = item;
            }

            statusCardsHost.Children.Clear();
            var sysCard = VisualControls.CreateInfoCard(
                "Windows 系统代理",
                sys.Enabled ? sys.ProxyServer : "系统手动代理未开启",
                ClashProxyLease.IsOwned ? "本窗口接管" : "外部 / 原有设置",
                sys.Enabled ? "BannerOk" : "HeaderSurface",
                sys.Enabled ? "StatusOk" : "Muted");
            sysCard.Width = 250;
            sysCard.Margin = new(0, 0, 10, 8);
            statusCardsHost.Children.Add(sysCard);

            var kernelRunning = proxyKernelProcess is { HasExited: false };
            var kernelCard = VisualControls.CreateInfoCard(
                "代理内核 (Mihomo / sing-box)",
                kernelRunning ? $"运行中 (PID {proxyKernelProcess!.Id})" : (kernels.Count > 0 ? $"就绪：{kernels[0].Kind}" : "PATH 未检测到内核"),
                kernelRunning ? "运行中" : "未启动",
                kernelRunning ? "BannerOk" : "BannerWait",
                kernelRunning ? "StatusOk" : "StatusWait");
            kernelCard.Width = 250;
            kernelCard.Margin = new(0, 0, 10, 8);
            statusCardsHost.Children.Add(kernelCard);

            var modeCard = VisualControls.CreateInfoCard(
                "路由模式 & 端口",
                $"Mixed :{state.MixedPort} · API :{state.ControllerPort}",
                state.Mode.ToUpperInvariant(),
                "BannerOk",
                "Accent");
            modeCard.Width = 240;
            modeCard.Margin = new(0, 0, 0, 8);
            statusCardsHost.Children.Add(modeCard);
        }

        async Task RefreshProxyGroupsAsync()
        {
            var state = ClashControllerService.LoadState();
            var (groups, nodes) = await ClashControllerService.GetProxiesAsync(state.ControllerPort, lifetime.Token, secret.Password);
            var delayMap = nodes.ToDictionary(n => n.Name, n => n.DelayMs, StringComparer.Ordinal);
            groupsPanel.Children.Clear();
            foreach (var g in groups.Where(x => x.Type is "Selector" or "URLTest" or "Fallback"))
            {
                var gStack = new StackPanel();
                var combo = new ComboBox { MinWidth = 210, Margin = new(0, 0, 8, 6) };
                foreach (var n in g.AllNodes)
                    combo.Items.Add(n);
                if (!string.IsNullOrWhiteSpace(g.CurrentNode))
                    combo.SelectedItem = g.CurrentNode;

                var latencyHost = new ContentControl
                {
                    Margin = new(0, 2, 0, 6),
                    Content = VisualControls.CreateLatencyIndicator(delayMap.TryGetValue(g.CurrentNode, out var d) ? d : null)
                };

                var gRow = new WrapPanel();
                gRow.Children.Add(combo);
                gRow.Children.Add(ActionBtnAsync("切换节点", async () =>
                {
                    if (combo.SelectedItem is not string nodeName) return;
                    await ClashControllerService.SwitchProxyAsync(state.ControllerPort, g.Name, nodeName, lifetime.Token, secret.Password);
                    output.Text = $"已将策略组 [{g.Name}] 切换至节点：{nodeName}";
                    await RefreshProxyGroupsAsync();
                }));
                gRow.Children.Add(ActionBtnAsync("测速", async () =>
                {
                    var target = combo.SelectedItem as string ?? g.CurrentNode;
                    if (string.IsNullOrWhiteSpace(target)) return;
                    var ms = await ClashControllerService.TestProxyDelayAsync(state.ControllerPort, target, ct: lifetime.Token, secret: secret.Password);
                    latencyHost.Content = VisualControls.CreateLatencyIndicator(ms);
                    output.Text = ms is null ? $"节点 [{target}] 测速超时或不可达。" : $"节点 [{target}] 延迟：{ms} ms";
                }));
                gStack.Children.Add(latencyHost);
                gStack.Children.Add(gRow);

                var card = VisualControls.CreateInfoCard(g.Name, $"当前：{g.CurrentNode}", g.Type, "HeaderSurface", "TechAccent", gStack);
                card.Width = 375;
                card.Margin = new(0, 0, 10, 10);
                groupsPanel.Children.Add(card);
            }
            output.Text = $"已从 Clash Controller (127.0.0.1:{state.ControllerPort}) 同步 {groups.Count} 个策略组、{nodes.Count} 个节点。";
        }

        topStack.Children.Add(statusCardsHost);

        var ctrlRow = new WrapPanel { Margin = new(0, 0, 0, 6) };
        var toggleSysProxyBtn = ActionBtnAsync("接管 / 恢复系统代理", async () =>
        {
            var state = ClashControllerService.LoadState();
            if (ClashProxyLease.HasOwnedLease)
                output.Text = ClashProxyLease.RestoreOwned() ? "已恢复接管前的完整系统代理设置。" : "系统代理已被外部修改，保留现状。";
            else
            {
                // A successful authenticated Controller response proves that a configured local service is present.
                await ClashControllerService.GetProxiesAsync(state.ControllerPort, lifetime.Token, secret.Password);
                await ClashControllerService.EnableSystemProxyAsync(state.MixedPort, proxyKernelProcess, lifetime.Token);
                output.Text = $"已接管系统代理：127.0.0.1:{state.MixedPort}；退出或内核退出后自动恢复。";
            }
            RefreshClashHeader();
        });
        toggleSysProxyBtn.Style = (Style)Application.Current.FindResource("PrimaryButton");
        ctrlRow.Children.Add(toggleSysProxyBtn);
        ctrlRow.Children.Add(ActionBtn("刷新状态", RefreshClashHeader));
        ctrlRow.Children.Add(ActionBtnAsync("启动 / 停止内核", async () =>
        {
            if (proxyTool is not null)
            {
                var stopping = proxyTool;
                await stopping.DisposeAsync();
                if (ReferenceEquals(proxyTool, stopping)) { proxyTool = null; proxyKernelProcess = null; }
                proxyRuntime?.Dispose(); proxyRuntime = null;
                ClashProxyLease.RestoreOwned(); RefreshClashHeader();
                AppendBounded(output, "\n内核及子进程已退出，已核对系统代理恢复。\n"); return;
            }
            var kernelDialog = new OpenFileDialog { Filter = "代理内核|mihomo.exe;clash.exe;sing-box.exe", Title = "选择要运行的内核" };
            if (kernelDialog.ShowDialog(this) != true) return;
            var state = ClashControllerService.LoadState();
            var profile = state.Profiles.FirstOrDefault(p => p.Id == state.ActiveProfileId);
            if (profile is null)
            {
                var configDialog = new OpenFileDialog { Filter = "代理配置|*.yaml;*.yml;*.json" };
                if (configDialog.ShowDialog(this) != true) return;
                profile = ClashControllerService.ImportLocalProfile(Path.GetFileNameWithoutExtension(configDialog.FileName), configDialog.FileName);
            }
            var runtime = await ClashRuntimeProfile.PrepareAsync(profile, lifetime.Token);
            var psi = new System.Diagnostics.ProcessStartInfo(kernelDialog.FileName);
            if (Path.GetFileNameWithoutExtension(kernelDialog.FileName).Equals("sing-box", StringComparison.OrdinalIgnoreCase))
            { psi.ArgumentList.Add("run"); psi.ArgumentList.Add("-c"); }
            else psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(runtime.ConfigPath);
            psi.WorkingDirectory = runtime.DirectoryPath;
            ManagedToolProcess started;
            try { started = new ManagedToolProcess(psi); }
            catch { runtime.Dispose(); throw; }
            proxyRuntime = runtime;
            proxyTool = started; proxyKernelProcess = started.Process;
            output.Text = "已创建内核进程；请同步代理组验证 Controller 就绪。\n";
            _ = ObserveKernelAsync(started, runtime);
            RefreshClashHeader();
        }));
        async Task ObserveKernelAsync(ManagedToolProcess started, ClashRuntimeProfile runtime)
        {
            try
            {
                var exit = await started.Completion;
                runtime.Dispose(); if (ReferenceEquals(proxyRuntime, runtime)) proxyRuntime = null;
                ClashProxyLease.RestoreOwned();
                if (!closing) AppendBounded(output, SensitiveTextRedactor.Redact(started.Output).RedactedText + $"\n[内核已退出：{exit}；已核对系统代理恢复]\n");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { if (!closing) AppendBounded(output, "\n[内核退出检查失败] " + ex.Message); }
        }

        foreach (var (label, mode) in new[] { ("Rule 规则", "rule"), ("Global 全局", "global"), ("Direct 直连", "direct") })
        {
            ctrlRow.Children.Add(ActionBtnAsync(label, async () =>
            {
                var state = ClashControllerService.LoadState();
                state.Mode = mode;
                ClashControllerService.SaveState(state);
                RefreshClashHeader();
                try
                {
                    await ClashControllerService.SetModeAsync(state.ControllerPort, mode, lifetime.Token, secret.Password);
                    output.Text = $"已切换 Clash 路由模式为：{mode}";
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    output.Text = $"已保存默认模式为 {mode}（Controller 暂未连接：{ex.Message}）。";
                }
            }));
        }
        ctrlRow.Children.Add(ActionBtnAsync("同步代理组与节点", RefreshProxyGroupsAsync));
        topStack.Children.Add(ctrlRow);

        var subRow = new WrapPanel { Margin = new(0, 0, 0, 6) };
        subRow.Children.Add(subNameBox);
        subRow.Children.Add(subUrlBox);
        subRow.Children.Add(ActionBtnAsync("下载远程订阅", async () =>
        {
            var entry = await ClashControllerService.DownloadSubscriptionAsync(
                string.IsNullOrWhiteSpace(subNameBox.Text) ? "默认订阅" : subNameBox.Text.Trim(),
                subUrlBox.Text.Trim());
            RefreshClashHeader();
            output.Text = $"订阅 [{entry.Name}] 下载成功，共解析 {entry.NodeCount} 个节点，已使用当前 Windows 用户 DPAPI 加密保存";
        }));
        subRow.Children.Add(ActionBtn("迁移旧明文配置", () =>
        {
            if (MessageBox.Show(this, "将旧订阅链接与节点配置加密保存，替换旧状态备份并删除应用管理目录中的明文副本。你原先选择的外部源文件保留。继续迁移？", "迁移代理配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var migrated = ClashControllerService.MigrateLegacyProfiles();
            RefreshClashHeader(); output.Text = $"已迁移 {migrated.Profiles.Count} 个配置。加密数据只能由当前 Windows 用户解密。";
        }));
        subRow.Children.Add(ActionBtn("导入本地 YAML", () =>
        {
            var open = new OpenFileDialog { Filter = "Clash 配置|*.yaml;*.yml;*.txt;*.conf|所有文件|*.*", Title = "选择本地订阅或 Clash 配置" };
            if (open.ShowDialog(this) != true) return;
            var entry = ClashControllerService.ImportLocalProfile(Path.GetFileNameWithoutExtension(open.FileName), open.FileName);
            RefreshClashHeader();
            output.Text = $"已导入配置 [{entry.Name}]，包含 {entry.NodeCount} 个节点。";
        }));
        subRow.Children.Add(profileBox);
        subRow.Children.Add(ActionBtn("激活所选配置", () =>
        {
            if (profileBox.SelectedItem is not ComboBoxItem { Tag: Guid pid }) return;
            ClashControllerService.SetActiveProfile(pid);
            RefreshClashHeader();
            output.Text = "已切换激活的 Clash 配置文件（重启内核后生效）。";
        }));
        subRow.Children.Add(ActionBtnAsync("更新所选订阅", async () =>
        {
            if (profileBox.SelectedItem is not ComboBoxItem { Tag: Guid pid }) { output.Text = "请先选择一个订阅配置。"; return; }
            var updated = await ClashControllerService.RefreshSubscriptionAsync(pid);
            RefreshClashHeader();
            output.Text = $"订阅 [{updated.Name}] 已更新：共 {updated.NodeCount} 个节点。";
        }));
        subRow.Children.Add(ActionBtn("删除所选配置", () =>
        {
            if (profileBox.SelectedItem is not ComboBoxItem { Tag: Guid pid }) return;
            if (MessageBox.Show(this, "确认删除当前选中的 Clash 订阅配置？", "删除订阅", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            ClashControllerService.DeleteProfile(pid);
            RefreshClashHeader();
            output.Text = "已删除所选订阅配置。";
        }));
        subRow.Children.Add(ActionBtnAsync("活跃连接 & 流量", async () =>
        {
            var state = ClashControllerService.LoadState();
            var snap = await ClashControllerService.GetConnectionsAsync(state.ControllerPort, lifetime.Token, secret.Password);
            var sb = new StringBuilder();
            sb.AppendLine($"累计上传：{snap.UploadTotalBytes / 1024.0 / 1024.0:F2} MB | 累计下载：{snap.DownloadTotalBytes / 1024.0 / 1024.0:F2} MB | 当前活跃连接：{snap.Connections.Count}");
            foreach (var c in snap.Connections.Take(35))
                sb.AppendLine($"[{c.Network}/{c.Type}] {c.Host} | 规则:{c.Rule} | 链路:{c.Chain} | ↑{c.UploadBytes / 1024.0:F1}KB ↓{c.DownloadBytes / 1024.0:F1}KB");
            output.Text = sb.ToString();
        }));
        subRow.Children.Add(ActionBtnAsync("断开全部连接", async () =>
        {
            var state = ClashControllerService.LoadState();
            await ClashControllerService.CloseAllConnectionsAsync(state.ControllerPort, lifetime.Token, secret.Password);
            output.Text = "已断开 Clash 内核中的所有活跃连接。";
        }));
        topStack.Children.Add(subRow);

        var input = new TextBox { MinHeight = 72, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) };
        Hint.SetText(input, "粘贴 Clash YAML、Base64 订阅或单行节点链接进行快速离线解析 / TCP 测速…");
        AutomationProperties.SetName(input, "订阅内容或节点链接输入");
        topStack.Children.Add(input);

        var parseRow = new WrapPanel { Margin = new(0, 0, 0, 4) };
        parseRow.Children.Add(ActionBtn("离线解析节点", () =>
        {
            var nodes = ProxySubscriptionParser.Parse(input.Text);
            output.Text = nodes.Count == 0
                ? "未识别到有效节点。"
                : string.Join(Environment.NewLine, nodes.Select(n => $"[{n.Protocol}] {n.Name} -> {n.Server}:{n.Port}"));
        }));
        parseRow.Children.Add(ActionBtnAsync("TCP 测速全部节点", async () =>
        {
            var nodes = ProxySubscriptionParser.Parse(input.Text);
            if (nodes.Count == 0) { output.Text = "请先粘贴订阅或节点链接。"; return; }
            output.Text = $"正在并行测速 {nodes.Count} 个节点（超时 2500ms）...";
            var tasks = nodes.Take(60).Select(async n =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var tcp = new System.Net.Sockets.TcpClient();
                    using var cts = new CancellationTokenSource(2500);
                    await tcp.ConnectAsync(n.Server, n.Port, cts.Token);
                    sw.Stop();
                    return (Node: n, Ok: true, Ms: sw.ElapsedMilliseconds);
                }
                catch { return (Node: n, Ok: false, Ms: 9999L); }
            });
            var results = await Task.WhenAll(tasks);
            output.Text = string.Join(Environment.NewLine, results.OrderBy(r => r.Ok ? 0 : 1).ThenBy(r => r.Ms).Select(r =>
                r.Ok ? $"[OK {r.Ms,4}ms] [{r.Node.Protocol}] {r.Node.Name} ({r.Node.Server}:{r.Node.Port})"
                     : $"[FAIL     ] [{r.Node.Protocol}] {r.Node.Name} ({r.Node.Server}:{r.Node.Port})"));
        }));
        topStack.Children.Add(parseRow);

        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var lowerGrid = new Grid();
        lowerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        lowerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var groupsScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = groupsPanel };
        Grid.SetRow(groupsScroll, 0);
        Grid.SetRow(output, 1);
        lowerGrid.Children.Add(groupsScroll);
        lowerGrid.Children.Add(output);
        panel.Children.Add(lowerGrid);

        output.Text = "选择刷新状态或同步代理组开始。Controller secret 仅在本窗口内保存。";
        return panel;
    }

    private UIElement BuildToolboxPage()
    {
        var panel = new DockPanel { Margin = new(8) };
        var subTabs = new TabControl();
        subTabs.SetResourceReference(BackgroundProperty, "Surface");
        subTabs.SetResourceReference(ForegroundProperty, "Ink");

        // SubTab 1: 端口占用来查 & 环境体检 (Doctor)
        var diagPage = new DockPanel { Margin = new(8) };
        var diagOutput = OutputBox("环境体检与端口诊断结果");
        var diagTop = SectionCard("检查本机开发工具链 (git/dotnet/node/python/claude/codex/omp/pi)、监听端口占用与进程 PID，并支持一键结束开发占用进程。");
        var diagStack = (StackPanel)diagTop.Child;
        var diagRow = new WrapPanel { Margin = new(0, 0, 0, 4) };
        var portFilterBox = new TextBox { MinWidth = 140, Margin = new(0, 0, 8, 6) };
        Hint.SetText(portFilterBox, "过滤端口或进程名（如 8080 / node）");
        diagRow.Children.Add(ActionBtn("运行环境体检 (Doctor)", () =>
        {
            var items = DevToolboxService.RunEnvironmentDoctor();
            var sb = new StringBuilder();
            foreach (var i in items) sb.AppendLine($"[{i.Status}] {i.Name} ({i.Category}): {i.Detail}");
            var ompOk = Directory.Exists(AgentEcosystemExtendedService.OmpAgentDir());
            var piOk = Directory.Exists(AgentEcosystemExtendedService.PiAgentDir());
            sb.AppendLine($"[{(ompOk ? "Ok" : "Missing")}] omp (Agent): {(ompOk ? AgentEcosystemExtendedService.OmpAgentDir() : "未发现 ~/.omp/agent")}");
            sb.AppendLine($"[{(piOk ? "Ok" : "Missing")}] pi (Agent): {(piOk ? AgentEcosystemExtendedService.PiAgentDir() : "未发现 ~/.pi/agent")}");
            diagOutput.Text = sb.ToString();
        }));
        diagRow.Children.Add(portFilterBox);
        diagRow.Children.Add(ActionBtn("扫描监听端口", () =>
        {
            var ports = DevToolboxService.GetListeningPorts();
            var kw = portFilterBox.Text.Trim();
            var filtered = string.IsNullOrEmpty(kw)
                ? ports
                : ports.Where(p => p.Port.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (p.ProcessName ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || p.LocalAddress.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
            diagOutput.Text = filtered.Count == 0
                ? "未匹配到活跃监听端口。"
                : $"共检测到 {filtered.Count} 个监听端口（显示前 80 项）：\n" + string.Join(Environment.NewLine, filtered.Take(80).Select(p => $"{p.Protocol,-5} {p.LocalAddress}:{p.Port,-6} -> PID {p.ProcessId,-6} ({p.ProcessName ?? "unknown"})"));
        }));
        diagRow.Children.Add(ActionBtn("按端口终止进程", () =>
        {
            if (!int.TryParse(portFilterBox.Text.Trim(), out var targetPort) || targetPort is < 1 or > 65535)
            {
                diagOutput.Text = "请在左侧输入框填写要释放的监听端口号（如 3000 或 8080）。";
                return;
            }
            var hit = DevToolboxService.GetListeningPorts().FirstOrDefault(p => p.Port == targetPort);
            if (hit is null) { diagOutput.Text = $"端口 {targetPort} 当前未被占用。"; return; }
            if (hit.ProcessId <= 4) { diagOutput.Text = $"PID {hit.ProcessId} 为系统核心进程，已拒绝终止。"; return; }
            if (MessageBox.Show(this, $"确认结束占用端口 {targetPort} 的进程 {hit.ProcessName} (PID {hit.ProcessId})？", "释放端口", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            using var proc = System.Diagnostics.Process.GetProcessById(hit.ProcessId);
            proc.Kill(entireProcessTree: true);
            diagOutput.Text = $"已终止进程 {hit.ProcessName} (PID {hit.ProcessId})，端口 {targetPort} 已释放。";
        }));
        diagRow.Children.Add(ActionBtn("代理内核探测与调度看板", () =>
        {
            var kernels = SystemOpsService.DiscoverProxyKernels();
            var cleanerCount = EnvCleanerService.Scan().Candidates.Count;
            var sb = new StringBuilder();
            sb.AppendLine($"代理内核探测（{kernels.Count} 个）：");
            if (kernels.Count == 0) sb.AppendLine("- PATH 中未检测到 mihomo.exe 或 sing-box.exe");
            else foreach (var k in kernels) sb.AppendLine($"- [{k.Kind}] {k.ExecutablePath}");
            sb.AppendLine();
            sb.AppendLine($"可清理开发缓存目录数：{cleanerCount}");
            diagOutput.Text = sb.ToString();
        }));
        diagStack.Children.Add(diagRow);
        DockPanel.SetDock(diagTop, Dock.Top);
        diagPage.Children.Add(diagTop);
        diagPage.Children.Add(diagOutput);
        subTabs.Items.Add(new TabItem { Header = "端口与环境体检", Content = diagPage });

        // SubTab 2: 编解码 / JWT / Regex / Hash / 时间戳 / JSON
        var codecPage = new DockPanel { Margin = new(8) };
        var codecTop = SectionCard("双栏实时文本工具：支持 JSON 格式化/压缩、JWT Token 解码、正则匹配测试、Base64/URL 编解码、Unix 时间戳互转、SHA256 与 UUID 生成。");
        var codecStack = (StackPanel)codecTop.Child;
        var codecInput = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 120,
            MaxHeight = 190,
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 12.5,
            Padding = new(10, 8, 10, 8),
            Margin = new(0, 0, 0, 8)
        };
        Hint.SetText(codecInput, "输入待处理的 JSON / JWT / Base64 / URL / Unix 时间戳 / 正则测试文本…");
        AutomationProperties.SetName(codecInput, "编码与时间戳转换输入");
        codecInput.SetResourceReference(BackgroundProperty, "Surface");
        codecInput.SetResourceReference(ForegroundProperty, "Ink");
        codecInput.SetResourceReference(BorderBrushProperty, "Line");
        codecStack.Children.Add(codecInput);

        var regexBox = new TextBox { MinWidth = 200, Margin = new(0, 0, 8, 6) };
        Hint.SetText(regexBox, "正则表达式（用于正则匹配测试）");
        var codecOutput = OutputBox("工具箱诊断与编码结果");
        var codecRow = new WrapPanel { Margin = new(0, 0, 0, 4) };
        codecRow.Children.Add(ActionBtn("格式化 JSON", () =>
        {
            var raw = string.IsNullOrWhiteSpace(codecInput.Text) && Clipboard.ContainsText() ? Clipboard.GetText().Trim() : codecInput.Text.Trim();
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            codecOutput.Text = System.Text.Json.JsonSerializer.Serialize(doc.RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
        }));
        codecRow.Children.Add(ActionBtn("压缩 JSON", () =>
        {
            var raw = string.IsNullOrWhiteSpace(codecInput.Text) && Clipboard.ContainsText() ? Clipboard.GetText().Trim() : codecInput.Text.Trim();
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            codecOutput.Text = System.Text.Json.JsonSerializer.Serialize(doc.RootElement);
        }));
        codecRow.Children.Add(ActionBtn("解码 JWT", () =>
        {
            var raw = codecInput.Text.Trim();
            var parts = raw.Split('.');
            if (parts.Length < 2) { codecOutput.Text = "输入不是有效的三段式 JWT（header.payload.signature）。"; return; }
            static string DecodePart(string seg)
            {
                var padded = seg.Replace('-', '+').Replace('_', '/');
                padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
            }
            codecOutput.Text = $"=== Header ===\n{DecodePart(parts[0])}\n\n=== Payload ===\n{DecodePart(parts[1])}";
        }));
        codecRow.Children.Add(ActionBtn("Base64 编码", () => codecOutput.Text = Convert.ToBase64String(Encoding.UTF8.GetBytes(codecInput.Text))));
        codecRow.Children.Add(ActionBtn("Base64 解码", () => codecOutput.Text = Encoding.UTF8.GetString(Convert.FromBase64String(codecInput.Text.Trim()))));
        codecRow.Children.Add(ActionBtn("URL 编码", () => codecOutput.Text = Uri.EscapeDataString(codecInput.Text)));
        codecRow.Children.Add(ActionBtn("URL 解码", () => codecOutput.Text = Uri.UnescapeDataString(codecInput.Text.Trim())));
        codecRow.Children.Add(ActionBtn("Unix 时间戳转换", () =>
        {
            var raw = codecInput.Text.Trim();
            if (raw.Length == 0)
            {
                var now = DateTimeOffset.Now;
                codecOutput.Text = $"当前本地时间：{now:yyyy-MM-dd HH:mm:ss zzz}\nUnix 秒：{now.ToUnixTimeSeconds()}\nUnix 毫秒：{now.ToUnixTimeMilliseconds()}";
            }
            else if (long.TryParse(raw, out var num))
            {
                var dt = num > 9_999_999_999L ? DateTimeOffset.FromUnixTimeMilliseconds(num) : DateTimeOffset.FromUnixTimeSeconds(num);
                codecOutput.Text = $"输入：{num}\n本地时间：{dt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}\nUTC 时间：{dt.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z";
            }
            else if (DateTimeOffset.TryParse(raw, out var parsed))
            {
                codecOutput.Text = $"本地时间：{parsed.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}\nUnix 秒：{parsed.ToUnixTimeSeconds()}\nUnix 毫秒：{parsed.ToUnixTimeMilliseconds()}";
            }
            else
            {
                codecOutput.Text = "无法识别输入，请留空查看当前时间戳，或输入 Unix 秒/毫秒、ISO 日期字符串。";
            }
        }));
        codecRow.Children.Add(ActionBtn("计算 SHA256", () =>
        {
            var bytes = Encoding.UTF8.GetBytes(codecInput.Text);
            codecOutput.Text = $"SHA256 (UTF-8, {bytes.Length} 字节)：\n{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()}";
        }));
        codecRow.Children.Add(ActionBtn("生成 UUID", () =>
        {
            codecOutput.Text = "已生成 5 个 UUID v4：\n" + string.Join(Environment.NewLine, Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("D")));
        }));
        codecRow.Children.Add(ActionBtn("敏感文本脱敏", () =>
        {
            var text = string.IsNullOrWhiteSpace(codecInput.Text)
                ? (Clipboard.ContainsText() ? Clipboard.GetText() : "Authorization: Bearer sk-demo-1234567890abcdef")
                : codecInput.Text;
            var redacted = SensitiveTextRedactor.Redact(text);
            codecOutput.Text = $"已脱敏 {redacted.ReplacementCount} 处（类别：{string.Join(", ", redacted.MatchedCategories)}）\n\n{redacted.RedactedText}";
        }));
        codecStack.Children.Add(codecRow);

        var regexRow = new WrapPanel { Margin = new(0, 2, 0, 0) };
        regexRow.Children.Add(regexBox);
        regexRow.Children.Add(ActionBtn("测试正则匹配", () =>
        {
            if (string.IsNullOrEmpty(regexBox.Text)) { codecOutput.Text = "请先输入正则表达式。"; return; }
            var matches = System.Text.RegularExpressions.Regex.Matches(codecInput.Text, regexBox.Text, System.Text.RegularExpressions.RegexOptions.Multiline, TimeSpan.FromSeconds(1));
            codecOutput.Text = matches.Count == 0
                ? "未匹配到任何结果。"
                : $"共匹配 {matches.Count} 处：\n" + string.Join(Environment.NewLine, matches.Take(50).Select((m, idx) => $"[{idx + 1}] @Index {m.Index}: {m.Value}"));
        }));
        regexRow.Children.Add(ActionBtn("复制输出", () => { if (!string.IsNullOrWhiteSpace(codecOutput.Text)) Clipboard.SetText(codecOutput.Text); }));
        codecStack.Children.Add(regexRow);
        DockPanel.SetDock(codecTop, Dock.Top);
        codecPage.Children.Add(codecTop);
        codecPage.Children.Add(codecOutput);
        subTabs.Items.Add(new TabItem { Header = "文本 / JSON / JWT / 正则", Content = codecPage });

        // SubTab 3: Git Worktree、上下文胶囊、静态快传与 Agent MCP
        var projPage = new DockPanel { Margin = new(8) };
        var projOutput = OutputBox("项目工程与上下文工具输出");
        var projTop = SectionCard("面向项目仓库的工程辅助：Git Worktree / 技术栈探测、上下文胶囊打包、本地只读静态文件快传与 Agent MCP 桥接导出。");
        var projStack = (StackPanel)projTop.Child;
        var projRow = new WrapPanel { Margin = new(0, 0, 0, 4) };
        projRow.Children.Add(ActionBtnAsync("Git Worktree 与技术栈探测", async () =>
        {
            var dirDialog = new OpenFolderDialog { Title = "选择 Git 仓库或项目目录" };
            if (dirDialog.ShowDialog(this) != true) return;
            var stackResult = await Task.Run(() => GitWorkspaceService.DetectTechStack(dirDialog.FolderName));
            var sb = new StringBuilder();
            sb.AppendLine($"语言：{string.Join(", ", stackResult.Languages)}");
            sb.AppendLine($"框架：{string.Join(", ", stackResult.Frameworks)}");
            sb.AppendLine($"构建工具：{string.Join(", ", stackResult.BuildTools)}");
            try
            {
                var worktrees = await Task.Run(() => GitWorkspaceService.ListWorktrees(dirDialog.FolderName));
                sb.AppendLine($"Worktree ({worktrees.Count})：");
                foreach (var wt in worktrees) sb.AppendLine($"- [{wt.BranchName}] {wt.WorktreePath} ({wt.CommitHash})");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { sb.AppendLine($"Worktree 探测：{ex.Message}"); }
            projOutput.Text = sb.ToString();
        }));
        var contextProject = new TextBox { MinWidth = 260, Margin = new(0, 0, 8, 6) }; AutomationProperties.SetName(contextProject, "上下文项目目录"); Hint.SetText(contextProject, "项目或 Worktree 目录");
        var selectedLog = new TextBox { MinHeight = 80, MaxHeight = 180, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 0, 0, 8) };
        AutomationProperties.SetName(selectedLog, "胶囊串口或构建日志"); Hint.SetText(selectedLog, "选取日志文件、取当前串口日志，或粘贴需要的部分");
        string preparedContext = ""; string preparedTitle = "上下文胶囊";
        var contextInputs = new WrapPanel(); contextInputs.Children.Add(contextProject);
        contextInputs.Children.Add(ActionBtn("选择上下文项目", () => { var dialog = new OpenFolderDialog(); if (dialog.ShowDialog(this) == true) contextProject.Text = dialog.FolderName; }));
        contextInputs.Children.Add(ActionBtn("选择日志文件", () =>
        {
            var dialog = new OpenFileDialog { Filter = "日志与文本|*.log;*.txt;*.md|所有文件|*.*" };
            if (dialog.ShowDialog(this) == true) selectedLog.Text = ContextCapsuleService.ReadLogFile(dialog.FileName);
        }));
        contextInputs.Children.Add(ActionBtn("取当前串口日志", () =>
        {
            if (serialSession is null) throw new InvalidOperationException("请先在串口终端页打开串口并采集日志。");
            selectedLog.Text = SensitiveTextRedactor.Redact(string.Join(Environment.NewLine, serialSession.SnapshotRecentLines().Select(entry => $"{entry.TimestampUtc:O} [{entry.Direction}] {entry.Text}"))).RedactedText;
        }));
        projStack.Children.Add(contextInputs); projStack.Children.Add(selectedLog);
        projRow.Children.Add(ActionBtnAsync("预览上下文胶囊", async () =>
        {
            var projectDirectory = contextProject.Text.Trim(); if (!Directory.Exists(projectDirectory)) throw new InvalidDataException("请先选择有效项目目录。");
            var log = selectedLog.Text;
            var capsule = await Task.Run(() => ContextCapsuleService.BuildCapsule(new ContextCapsuleRequest { ProjectDirectory = projectDirectory, IncludeGitSummary = true, SerialOrBuildLog = log }), lifetime.Token);
            preparedContext = capsule.Markdown; preparedTitle = "项目上下文胶囊";
            projOutput.Text = $"上下文胶囊：{capsule.ByteCount} 字节 · {string.Join(", ", capsule.IncludedSections)}{(capsule.Truncated ? " · 已按大小上限截断" : "")}\n\n" + preparedContext;
        }));
        projRow.Children.Add(ActionBtn("预览 Builder → Reviewer 接力", () =>
        {
            var form = new FormWindow(this, "代码审查接力",
                [("builder", "Builder 名称", "Builder", false), ("reviewer", "Reviewer 名称", "Reviewer", false),
                 ("worktree", "隔离 Worktree 目录", contextProject.Text.Trim(), false), ("branch", "分支", "", false),
                 ("summary", "Builder 完成摘要", "", true), ("diff", "变更摘要", "", true), ("tests", "测试输出", selectedLog.Text, true)],
                "生成只读审查请求。先核对预览，再选择实际 Reviewer 窗格粘贴；此提示词本身不是系统写入权限隔离。", applyLabel: "生成接力预览");
            form.ApplyAsync = draft =>
            {
                var worktree = draft.ReadValue("worktree").Trim(); if (!Directory.Exists(worktree)) throw new InvalidDataException("Worktree 目录不存在。");
                var prompt = ContextCapsuleService.BuildReviewerHandoffPrompt(new AgentRelayHandoffRequest(draft.ReadValue("builder"), draft.ReadValue("reviewer"), worktree, draft.ReadValue("branch"), draft.ReadValue("summary"), draft.ReadValue("diff"), draft.ReadValue("tests")));
                if (Encoding.UTF8.GetByteCount(prompt) > 65536) throw new InvalidDataException("接力内容超过 64 KiB，请精简摘要或日志。");
                preparedContext = SensitiveTextRedactor.Redact(prompt).RedactedText; preparedTitle = "Builder → Reviewer 接力"; projOutput.Text = preparedContext; return Task.FromResult(true);
            }; form.ShowDialog();
        }));
        projRow.Children.Add(ActionBtn("复制预览", () => { if (preparedContext.Length == 0) throw new InvalidOperationException("请先生成胶囊或接力预览。"); Clipboard.SetText(preparedContext); }));
        projRow.Children.Add(ActionBtn("保存预览", () =>
        {
            if (preparedContext.Length == 0) throw new InvalidOperationException("请先生成预览。");
            var dialog = new SaveFileDialog { FileName = "agent-context.md", Filter = "Markdown|*.md" }; if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, preparedContext, new UTF8Encoding(false));
        }));
        projRow.Children.Add(ActionBtnAsync("粘贴到活跃 Agent", async () =>
        {
            if (preparedContext.Length == 0) throw new InvalidOperationException("请先生成预览并核对内容。");
            Window? ancestor = Owner; while (ancestor is not null && ancestor is not MainWindow) ancestor = ancestor.Owner;
            if (ancestor is not MainWindow main) throw new InvalidOperationException("请从主工作台打开工具箱后发送。");
            projOutput.Text = preparedContext;
            if (await main.SendWorkbenchContextAsync(preparedTitle, preparedContext)) AppendBounded(projOutput, "\n\n[已粘贴到所选活跃 Agent；未按回车，请检查后自行提交。]");
        }));
        projRow.Children.Add(ActionBtn("启动 / 停止本地静态快传", () =>
        {
            if (staticFileServer is not null)
            {
                var old = staticFileServer;
                staticFileServer = null;
                _ = old.DisposeAsync();
                projOutput.Text = "已停止本地只读静态文件快传。";
                return;
            }
            var dirDialog = new OpenFolderDialog { Title = "选择要只读共享的目录" };
            if (dirDialog.ShowDialog(this) != true) return;
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var server = new LocalStaticFileServer(new StaticShareOptions { RootDirectory = dirDialog.FolderName, Port = port, LoopbackOnly = true });
            server.Start();
            staticFileServer = server;
            projOutput.Text = $"本地只读静态文件快传已启动：{server.BaseUrl}\n目录：{dirDialog.FolderName}\n再次点击该按钮或关闭窗口将自动停止。";
        }));
        projRow.Children.Add(ActionBtn("导出 AI Agent MCP 配置", () =>
        {
            var snippet = WorkbenchAgentBridge.BuildMcpClientConfigSnippet();
            Clipboard.SetText(snippet);
            var tools = WorkbenchAgentBridge.GetToolDefinitions();
            var sb = new StringBuilder();
            sb.AppendLine("已复制 MCP 客户端配置 JSON 到剪贴板，可直接粘贴到 Claude Code / Codex / Pi / Antigravity 的 mcpServers 中：");
            sb.AppendLine(snippet);
            sb.AppendLine();
            sb.AppendLine($"已开放 {tools.Count} 个 AI Agent 可调用工具（同时支持 CLI: AgentLauncher.Worker.exe tool <名称> [JSON参数]）：");
            foreach (var t in tools) sb.AppendLine($"- {t.Name}: {t.Description}");
            projOutput.Text = sb.ToString();
        }));
        projStack.Children.Add(projRow);
        DockPanel.SetDock(projTop, Dock.Top);
        projPage.Children.Add(projTop);
        projPage.Children.Add(projOutput);
        subTabs.Items.Add(new TabItem { Header = "工程上下文与快传", Content = projPage });

        panel.Children.Add(subTabs);
        return panel;
    }

    private UIElement BuildLearningPage()
    {
        LearningDeckState deck;
        try { deck = LearningDeckStore.LoadOrCreateDefault(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new TextBlock { Text = ex.Message + "\n\n原文件未改动。修复后请重新打开工具箱。", TextWrapping = TextWrapping.Wrap, Margin = new(16) };
        }
        var panel = new DockPanel();
        var stats = new TextBlock { Margin = new(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        stats.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); DockPanel.SetDock(stats, Dock.Top); panel.Children.Add(stats);
        var pages = new TabControl();
        var deckList = new ListBox { MinHeight = 100, MaxHeight = 180, Margin = new(0, 8, 0, 8) };
        AutomationProperties.SetName(deckList, "复习卡片列表");
        var cardOutput = OutputBox("复习卡片内容");
        var tracks = new ComboBox { MinWidth = 240, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(tracks, "学习路线");
        var chapters = new ComboBox { MinWidth = 200, Margin = new(0, 0, 8, 6) };
        AutomationProperties.SetName(chapters, "学习章节");
        var trackOutput = OutputBox("学习路线章节详情");
        var revealed = false;
        Guid? CurrentCardId() => (deckList.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        Guid? CurrentTrackId() => (tracks.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        Guid? CurrentChapterId() => (chapters.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        void ShowCard()
        {
            var card = deck.Flashcards.FirstOrDefault(c => c.Id == CurrentCardId());
            cardOutput.Text = card is null ? "暂无卡片。新建卡片，或导入以前导出的学习库。" :
                $"{card.Topic}\n下次复习：{card.NextReviewUtc.LocalDateTime:g} · 间隔 {card.IntervalDays} 天\n\n{card.Question}\n\n" + (revealed ? card.Answer : "先回忆答案，再点击「显示答案」并评分。");
        }
        void ShowChapter()
        {
            var track = deck.Tracks.FirstOrDefault(t => t.Id == CurrentTrackId());
            var chapter = track?.Chapters.FirstOrDefault(c => c.Id == CurrentChapterId());
            trackOutput.Text = chapter is null ? "选择或新建路线，再选择章节。" :
                $"{track!.Topic} / {chapter.Title}\n技术栈：{track.TargetStack}\n状态：{(chapter.Completed ? "已完成" : "待学习")}\n\n学习目标：\n{string.Join("\n", chapter.Objectives)}\n\n笔记：\n{chapter.Notes}";
        }
        void RefreshChapters()
        {
            var selected = CurrentChapterId(); chapters.Items.Clear();
            foreach (var chapter in deck.Tracks.FirstOrDefault(t => t.Id == CurrentTrackId())?.Chapters ?? [])
            { var item = new ComboBoxItem { Content = (chapter.Completed ? "✓ " : "○ ") + chapter.Title, Tag = chapter.Id }; chapters.Items.Add(item); if (chapter.Id == selected) chapters.SelectedItem = item; }
            if (chapters.SelectedIndex < 0 && chapters.Items.Count > 0) chapters.SelectedIndex = 0;
            ShowChapter();
        }
        void Refresh(Guid? cardId = null)
        {
            var selectedCard = cardId ?? CurrentCardId(); var selectedTrack = CurrentTrackId(); var selectedChapter = CurrentChapterId();
            stats.Text = $"卡片 {deck.Flashcards.Count} · 到期 {LearningCenterManager.GetDueFlashcards(deck.Flashcards, DateTimeOffset.UtcNow).Count} · 累计复习 {deck.TotalReviews} · 路线 {deck.Tracks.Count}";
            deckList.Items.Clear();
            foreach (var card in deck.Flashcards)
            { var item = new ComboBoxItem { Content = (card.NextReviewUtc <= DateTimeOffset.UtcNow ? "[到期] " : "") + card.Topic + " · " + card.Question.Replace('\n', ' '), Tag = card.Id }; deckList.Items.Add(item); if (card.Id == selectedCard) deckList.SelectedItem = item; }
            if (deckList.SelectedIndex < 0 && deckList.Items.Count > 0) deckList.SelectedIndex = 0;
            tracks.Items.Clear();
            foreach (var track in deck.Tracks)
            { var item = new ComboBoxItem { Content = $"{track.Topic} ({track.Chapters.Count(c => c.Completed)}/{track.Chapters.Count})", Tag = track.Id }; tracks.Items.Add(item); if (track.Id == selectedTrack) tracks.SelectedItem = item; }
            if (tracks.SelectedIndex < 0 && tracks.Items.Count > 0) tracks.SelectedIndex = 0;
            RefreshChapters();
            if (selectedChapter is not null) chapters.SelectedItem = chapters.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selectedChapter));
            ShowCard();
        }
        void Mutate(Action<LearningDeckState> change, Guid? cardId = null)
        {
            var next = deck.Copy(); change(next); LearningDeckStore.Save(next); deck = next; Refresh(cardId);
        }
        deckList.SelectionChanged += (_, _) => { revealed = false; ShowCard(); };
        tracks.SelectionChanged += (_, _) => RefreshChapters(); chapters.SelectionChanged += (_, _) => ShowChapter();
        void EditCard(LearningFlashcard? card = null, string? question = null, string? answer = null)
        {
            var draftCard = card?.Copy() ?? new LearningFlashcard { Topic = "学习", Question = question ?? "", Answer = answer ?? "" };
            var form = new FormWindow(this, card is null ? "新建卡片" : "编辑卡片",
                [("topic", "主题", draftCard.Topic, false), ("question", "问题", draftCard.Question, true), ("answer", "参考答案", draftCard.Answer, true)], "保存问题与答案；编辑保留已有复习计划。", applyLabel: "保存卡片");
            form.ApplyAsync = draft =>
            {
                draftCard.Topic = draft.ReadValue("topic").Trim(); draftCard.Question = draft.ReadValue("question").Trim(); draftCard.Answer = draft.ReadValue("answer").Trim(); draftCard.Validate();
                Mutate(next => { var index = next.Flashcards.FindIndex(c => c.Id == draftCard.Id); if (index < 0) next.Flashcards.Add(draftCard); else next.Flashcards[index] = draftCard; }, draftCard.Id);
                return Task.FromResult(true);
            }; form.ShowDialog();
        }
        var promptPage = new DockPanel();
        var promptTop = SectionCard("选择主题生成提示词；填写模型地址与名称后发送。密钥只保留在窗口内，发送可能产生模型费用。");
        var promptStack = (StackPanel)promptTop.Child;
        var topic = new TextBox { MinWidth = 240, Text = "理解与练习当前项目的核心概念", Margin = new(0, 0, 8, 6) }; AutomationProperties.SetName(topic, "学习主题");
        var mode = new ComboBox { MinWidth = 130, ItemsSource = new[] { "socratic", "quiz", "guided" }, SelectedIndex = 0, Margin = new(0, 0, 8, 6) };
        var promptOutput = OutputBox("模型学习对话");
        var questionBox = new TextBox { MinHeight = 64, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }; AutomationProperties.SetName(questionBox, "发送给模型的问题");
        var endpoint = new TextBox { MinWidth = 230, Text = "http://127.0.0.1:18473/v1", Margin = new(0, 0, 8, 6) }; AutomationProperties.SetName(endpoint, "学习模型 API 地址");
        var model = new TextBox { MinWidth = 150, Margin = new(0, 0, 8, 6) }; AutomationProperties.SetName(model, "学习模型名称"); Hint.SetText(model, "填写网关中的实际模型名称");
        var apiKey = new PasswordBox { MinWidth = 150, Margin = new(0, 0, 8, 6), ToolTip = "模型 API Key（不会保存）" }; AutomationProperties.SetName(apiKey, "学习模型 API Key");
        var promptActions = new WrapPanel(); promptActions.Children.Add(topic); promptActions.Children.Add(mode);
        promptActions.Children.Add(ActionBtn("生成学习提示词", () => { questionBox.Text = LearningCenterManager.BuildStudyPrompt(topic.Text.Trim(), mode.SelectedItem as string ?? "socratic"); }));
        promptActions.Children.Add(ActionBtn("附带剪贴板上下文", () => { questionBox.Text = LearningCenterManager.BuildStudyPrompt(topic.Text.Trim(), mode.SelectedItem as string ?? "socratic", Clipboard.ContainsText() ? Clipboard.GetText() : null); }));
        promptActions.Children.Add(ActionBtn("复制问题", () => { if (questionBox.Text.Length > 0) Clipboard.SetText(questionBox.Text); }));
        promptStack.Children.Add(promptActions); promptStack.Children.Add(questionBox);
        var modelRow = new WrapPanel(); modelRow.Children.Add(endpoint); modelRow.Children.Add(model); modelRow.Children.Add(apiKey);
        var conversation = new List<LearningMessage>(); string lastQuestion = "", lastAnswer = "";
        CancellationTokenSource? studyCancellation = null;
        var send = ActionBtnAsync("发送给模型", async () =>
        {
            if (string.IsNullOrWhiteSpace(questionBox.Text)) throw new InvalidDataException("请生成或填写问题。");
            var question = questionBox.Text.Trim();
            studyCancellation?.Dispose(); studyCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); studyCancellation.CancelAfter(TimeSpan.FromMinutes(2));
            using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var next = conversation.Append(new LearningMessage("user", question)).ToArray();
            var answer = await LearningModelClient.SendAsync(client, endpoint.Text.Trim(), apiKey.Password, model.Text.Trim(), next, studyCancellation.Token);
            conversation.Add(new("user", question)); conversation.Add(new("assistant", answer)); lastQuestion = question; lastAnswer = answer;
            AppendBounded(promptOutput, $"你：{question}\n\n模型：{answer}\n\n"); if (questionBox.Text.Trim() == question) questionBox.Clear();
        }); send.Style = (Style)Application.Current.FindResource("PrimaryButton"); modelRow.Children.Add(send);
        modelRow.Children.Add(ActionBtn("取消回答", () => studyCancellation?.Cancel()));
        modelRow.Children.Add(ActionBtn("回答保存为卡片", () => { if (lastAnswer.Length == 0) throw new InvalidOperationException("尚未收到回答。"); EditCard(question: lastQuestion, answer: lastAnswer); }));
        modelRow.Children.Add(ActionBtn("清空对话", () => { if (!send.IsEnabled) throw new InvalidOperationException("请先取消并等待当前回答。"); conversation.Clear(); promptOutput.Clear(); lastQuestion = lastAnswer = ""; }));
        promptStack.Children.Add(modelRow); DockPanel.SetDock(promptTop, Dock.Top); promptPage.Children.Add(promptTop); promptPage.Children.Add(promptOutput);
        pages.Items.Add(new TabItem { Header = "模型问答", Content = promptPage });
        var cardPage = new DockPanel(); var cardTop = SectionCard("先回忆，再显示答案并评分。卡片、复习计划和学习路线保存在当前应用数据目录。"); var cardStack = (StackPanel)cardTop.Child;
        var cardActions = new WrapPanel();
        cardActions.Children.Add(ActionBtn("下一张到期卡", () => { var due = LearningCenterManager.GetDueFlashcards(deck.Flashcards, DateTimeOffset.UtcNow).FirstOrDefault(); if (due is null) cardOutput.Text = "本轮到期卡片已完成。"; else Refresh(due.Id); }));
        cardActions.Children.Add(ActionBtn("显示答案", () => { revealed = true; ShowCard(); }));
        foreach (var (label, grade) in new[] { ("重来", LearningReviewGrade.Again), ("困难", LearningReviewGrade.Hard), ("良好", LearningReviewGrade.Good), ("简单", LearningReviewGrade.Easy) })
            cardActions.Children.Add(ActionBtn(label, () =>
            {
                if (!revealed) throw new InvalidOperationException("请先显示答案，再根据实际回忆程度评分。");
                var id = CurrentCardId(); if (id is null) return;
                Mutate(next => { var index = next.Flashcards.FindIndex(c => c.Id == id); next.Flashcards[index] = LearningCenterManager.ScheduleNextReview(next.Flashcards[index], grade, DateTimeOffset.UtcNow); next.TotalReviews = checked(next.TotalReviews + 1); next.LastReviewedUtc = DateTimeOffset.UtcNow; }, id);
                revealed = false; ShowCard();
            }));
        cardActions.Children.Add(ActionBtn("新建闪卡", () => EditCard()));
        cardActions.Children.Add(ActionBtn("编辑当前卡", () => { var card = deck.Flashcards.FirstOrDefault(c => c.Id == CurrentCardId()); if (card is not null) EditCard(card); }));
        cardActions.Children.Add(ActionBtn("删除当前卡", () =>
        { var id = CurrentCardId(); if (id is not null && MessageBox.Show(this, "删除所选卡片及其复习计划？", "删除卡片", MessageBoxButton.YesNo) == MessageBoxResult.Yes) Mutate(next => next.Flashcards.RemoveAll(c => c.Id == id)); }));
        cardActions.Children.Add(ActionBtn("导出学习库", () => { var dialog = new SaveFileDialog { FileName = "learning-deck.json", Filter = "完整学习库（含复习计划）|*.json" }; if (dialog.ShowDialog(this) == true) LearningDeckStore.Export(deck, dialog.FileName); }));
        cardActions.Children.Add(ActionBtn("导入学习库", () =>
        {
            var dialog = new OpenFileDialog { Filter = "学习库|*.json" }; if (dialog.ShowDialog(this) != true) return;
            var imported = LearningDeckStore.Import(dialog.FileName);
            if (MessageBox.Show(this, $"将当前学习库替换为 {imported.Flashcards.Count} 张卡片、{imported.Tracks.Count} 条路线。复习记录一起导入；当前版本保留为 .bak。继续？", "导入学习库", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            imported.Revision = deck.Revision; LearningDeckStore.Save(imported); deck = imported; Refresh();
        }));
        cardActions.Children.Add(ActionBtn("导出 Markdown", () =>
        {
            var dialog = new SaveFileDialog { FileName = "learning-cards.md", Filter = "Markdown|*.md" }; if (dialog.ShowDialog(this) != true) return;
            File.WriteAllText(dialog.FileName, "# 复习卡片\n\n" + string.Join("\n\n", deck.Flashcards.Select(c => $"## {c.Topic}\n\n{c.Question}\n\n### 参考答案\n\n{c.Answer}")), new UTF8Encoding(false));
        }));
        cardStack.Children.Add(cardActions); cardStack.Children.Add(deckList); DockPanel.SetDock(cardTop, Dock.Top); cardPage.Children.Add(cardTop); cardPage.Children.Add(cardOutput);
        pages.Items.Add(new TabItem { Header = "复习卡片", Content = cardPage });
        var trackPage = new DockPanel(); var trackTop = SectionCard("按章节记录目标、完成状态与笔记。编辑路线保留同名章节的进度。"); var trackStack = (StackPanel)trackTop.Child;
        var trackActions = new WrapPanel(); trackActions.Children.Add(tracks); trackActions.Children.Add(chapters);
        void EditTrack(bool create)
        {
            var original = create ? null : deck.Tracks.FirstOrDefault(t => t.Id == CurrentTrackId());
            if (!create && original is null) return;
            var track = original?.Copy() ?? new LearningTrack();
            var form = new FormWindow(this, create ? "新建学习路线" : "编辑学习路线", [("topic", "路线主题", track.Topic, false), ("stack", "目标技术栈", track.TargetStack, false), ("chapters", "章节标题（每行一个）", string.Join("\n", track.Chapters.Select(c => c.Title)), true)], "删掉的章节及其笔记将从路线移除。", applyLabel: "保存路线");
            form.ApplyAsync = draft =>
            {
                track.Topic = draft.ReadValue("topic").Trim(); track.TargetStack = draft.ReadValue("stack").Trim();
                var names = draft.ReadValue("chapters").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (names.Distinct().Count() != names.Length) throw new InvalidDataException("章节标题不能重复。");
                track.Chapters = names.Select(name => track.Chapters.FirstOrDefault(c => c.Title == name)?.Copy() ?? new LearningChapter { Title = name }).ToList(); track.Validate();
                Mutate(next => { var index = next.Tracks.FindIndex(t => t.Id == track.Id); if (index < 0) next.Tracks.Add(track); else next.Tracks[index] = track; });
                tracks.SelectedItem = tracks.Items.Cast<ComboBoxItem>().First(i => Equals(i.Tag, track.Id)); return Task.FromResult(true);
            }; form.ShowDialog();
        }
        trackActions.Children.Add(ActionBtn("新建路线", () => EditTrack(true))); trackActions.Children.Add(ActionBtn("编辑路线", () => EditTrack(false)));
        trackActions.Children.Add(ActionBtn("删除路线", () => { var id = CurrentTrackId(); if (id is not null && MessageBox.Show(this, "删除路线及其所有章节笔记？", "删除路线", MessageBoxButton.YesNo) == MessageBoxResult.Yes) Mutate(next => next.Tracks.RemoveAll(t => t.Id == id)); }));
        trackActions.Children.Add(ActionBtn("切换章节完成状态", () => { var id = CurrentChapterId(); if (id is null) return; Mutate(next => { var chapter = next.Tracks.SelectMany(t => t.Chapters).Single(c => c.Id == id); chapter.Completed = !chapter.Completed; }); }));
        trackActions.Children.Add(ActionBtn("编辑章节笔记", () =>
        {
            var chapter = deck.Tracks.SelectMany(t => t.Chapters).FirstOrDefault(c => c.Id == CurrentChapterId()); if (chapter is null) return;
            var form = new FormWindow(this, "章节目标与笔记", [("objectives", "学习目标（每行一个）", string.Join("\n", chapter.Objectives), true), ("notes", "笔记", chapter.Notes, true)], "笔记随学习库导出和导入。", applyLabel: "保存笔记");
            form.ApplyAsync = draft => { Mutate(next => { var target = next.Tracks.SelectMany(t => t.Chapters).Single(c => c.Id == chapter.Id); target.Notes = draft.ReadValue("notes"); target.Objectives = draft.ReadValue("objectives").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(); }); return Task.FromResult(true); }; form.ShowDialog();
        }));
        trackStack.Children.Add(trackActions); DockPanel.SetDock(trackTop, Dock.Top); trackPage.Children.Add(trackTop); trackPage.Children.Add(trackOutput);
        pages.Items.Add(new TabItem { Header = "学习路线", Content = trackPage });
        panel.Children.Add(pages); Refresh(); return panel;
    }

    private static UIElement LabeledField(string label, FrameworkElement control)
    {
        var group = new StackPanel { Margin = new(0, 0, 8, 8) };
        var title = new TextBlock { Text = label, FontSize = 12, Margin = new(0, 0, 0, 4) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        group.Children.Add(title); group.Children.Add(control); return group;
    }

    private static Border SectionCard(string description)
    {
        var card = new Border
        {
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(0, 0, 0, 12),
            Margin = new(0, 0, 0, 12)
        };
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        var stack = new StackPanel();
        var note = new TextBlock { Text = description, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        stack.Children.Add(note);
        card.Child = stack;
        return card;
    }

    private static Button ActionBtn(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("ChipButton"),
            Margin = new(0, 0, 8, 6),
            Padding = new(12, 6, 12, 6)
        };
        AutomationProperties.SetName(btn, text);
        btn.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { MessageBox.Show(ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        return btn;
    }

    private static Button ActionBtnAsync(string text, Func<Task> onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("ChipButton"),
            Margin = new(0, 0, 8, 6),
            Padding = new(12, 6, 12, 6)
        };
        AutomationProperties.SetName(btn, text);
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await onClick(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException) { MessageBox.Show(ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    private static TextBox OutputBox(string name)
    {
        var box = new TextBox
        {
            IsReadOnly = true,
            MinHeight = 200,
            MaxHeight = 420,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 12.5,
            BorderThickness = new Thickness(1),
            Padding = new(12, 10, 12, 10),
            Margin = new(0, 2, 0, 0)
        };
        AutomationProperties.SetName(box, name);
        box.SetResourceReference(BackgroundProperty, "Surface");
        box.SetResourceReference(ForegroundProperty, "Ink");
        box.SetResourceReference(BorderBrushProperty, "Line");
        return box;
    }
}
