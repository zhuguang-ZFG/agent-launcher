using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed partial class WorkbenchCenterWindow
{
    private UIElement BuildFirmwarePage(Func<string?, SerialPortConfig?> pauseSerial, Action<SerialPortConfig> reopenSerial)
    {
        var panel = new StackPanel { Margin = new(0, 8, 0, 0) };
        var status = new TextBlock { Margin = new(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetName(status, "烧录状态");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var progress = new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        var action = FirmwareButton("预检固件", primary: true);
        var execute = FirmwareButton("确认并烧录");
        execute.IsEnabled = false;
        var cancel = FirmwareButton("取消烧录");
        cancel.IsEnabled = false;
        var actions = new WrapPanel(); actions.Children.Add(action); actions.Children.Add(execute); actions.Children.Add(cancel);
        panel.Children.Add(status); panel.Children.Add(hint); panel.Children.Add(actions); panel.Children.Add(progress);

        var fields = new StackPanel(); panel.Children.Add(fields);
        var project = Input("烧录项目目录", "可选；用于保存本项目配置");
        var firmware = Input("固件路径", "选择 BIN、HEX、ELF 或 flasher_args.json");
        var tool = Input("烧录工具路径", "选择本机烧录工具的 EXE");
        var name = Input("烧录配置名称"); name.Text = "默认烧录配置";
        var chip = Input("烧录芯片型号", "例如 STM32F407VET6");
        var address = Input("固件基地址", "例如 0x08000000"); address.Text = "0x08000000";
        var adapter = Input("OpenOCD 调试适配器配置", "OpenOCD 搜索路径或 CFG 文件"); adapter.Text = "interface/stlink.cfg";
        var port = new ComboBox { IsEditable = true, IsTextSearchEnabled = false };
        AutomationProperties.SetName(port, "烧录串口");
        var baud = Input("烧录波特率"); baud.Text = "460800";
        var family = Choice("烧录芯片家族", (EmbeddedTargetFamily.Stm32, "STM32"), (EmbeddedTargetFamily.Esp32, "ESP32"));
        family.SelectedValue = EmbeddedTargetFamily.Stm32;
        var connection = Choice("烧录接口", (EmbeddedInterface.Swd, "SWD"), (EmbeddedInterface.Jtag, "JTAG"), (EmbeddedInterface.Uart, "UART"), (EmbeddedInterface.UsbCdc, "USB"));
        connection.SelectedValue = EmbeddedInterface.Swd;
        var reset = new CheckBox { Content = "校验后复位", IsChecked = true, Margin = new(0, 2, 8, 8) };

        fields.Children.Add(FirmwareHeading("固件与工具"));
        fields.Children.Add(PathRow("固件或 ESP-IDF 清单", firmware, ActionBtn("选择固件", () =>
        {
            var dialog = new OpenFileDialog { Filter = "固件与 ESP-IDF 清单|*.bin;*.hex;*.elf;flasher_args.json|ESP-IDF 清单|flasher_args.json|单个固件|*.bin;*.hex;*.elf", Title = "选择固件或 ESP-IDF 构建目录中的 flasher_args.json" };
            if (dialog.ShowDialog(this) == true) firmware.Text = dialog.FileName;
        })));
        fields.Children.Add(PathRow("烧录工具", tool, ActionBtn("选择烧录工具", () =>
        {
            var dialog = new OpenFileDialog { Filter = "烧录工具|*.exe", Title = "选择 STM32CubeProgrammer、OpenOCD、probe-rs 或 esptool" };
            if (dialog.ShowDialog(this) == true) tool.Text = dialog.FileName;
        })));
        fields.Children.Add(FirmwareHeading("目标芯片与写入方式"));
        var targets = new UniformGrid { Columns = 3 };
        fields.SizeChanged += (_, _) => targets.Columns = fields.ActualWidth >= 650 ? 3 : 2;
        targets.Children.Add(LabeledField("芯片家族", family));
        targets.Children.Add(LabeledField("芯片型号", chip));
        targets.Children.Add(LabeledField("接口", connection));
        targets.Children.Add(LabeledField("BIN 起始地址", address));
        var baudField = LabeledField("烧录波特率", baud); targets.Children.Add(baudField);
        var portField = PathRow("烧录串口", port, ActionBtn("刷新", () =>
        {
            var selected = port.Text;
            var scanned = EmbeddedProbeAndFlasher.ListSerialPorts();
            port.ItemsSource = scanned.Select(p => p.PortName).ToArray();
            port.Text = selected;
            hint.Text = scanned.Count == 0 ? "Windows 未枚举到串口，请检查设备和驱动。" : $"找到 {scanned.Count} 个 COM 口；请按实际设备选择，不会自动选中。";
            if (scanned.Count > 0) port.IsDropDownOpen = true;
        }));
        targets.Children.Add(portField); fields.Children.Add(targets);
        var adapterField = LabeledField("OpenOCD 适配器配置", adapter); fields.Children.Add(adapterField);
        fields.Children.Add(reset);

        var projectGroup = new Expander { Header = "按项目保存配置", Margin = new(0, 4, 0, 10) };
        var projectFields = new StackPanel { Margin = new(0, 8, 0, 0) };
        fields.Children.Add(PathRow("项目目录", project, ActionBtn("选择烧录项目", () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择保存烧录配置的项目" };
            if (dialog.ShowDialog(this) == true) project.Text = dialog.FolderName;
        })));
        projectFields.Children.Add(LabeledField("配置名称", name));
        var projectActions = new WrapPanel(); projectFields.Children.Add(projectActions); projectGroup.Content = projectFields;
        fields.Children.Add(projectGroup);

        var details = new Expander { Header = "预检详情与烧录日志" };
        var logPanel = new StackPanel { Margin = new(0, 8, 0, 0) };
        var summary = OutputBox("固件预检详情"); summary.MinHeight = 0; summary.MaxHeight = 176;
        summary.Text = "预检只读取本机文件，不连接或写入板卡。";
        var log = OutputBox("固件烧录日志"); log.MinHeight = 92; log.MaxHeight = 260;
        log.Text = "尚未启动烧录工具。";
        logPanel.Children.Add(summary); logPanel.Children.Add(log);
        var saveLog = ActionBtn("保存烧录日志", () =>
        {
            var dialog = new SaveFileDialog { Filter = "文本日志|*.log", FileName = "firmware-flash.log" };
            if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, log.Text, new UTF8Encoding(false));
        });
        saveLog.HorizontalAlignment = HorizontalAlignment.Left; saveLog.IsEnabled = false; logPanel.Children.Add(saveLog);
        details.Content = logPanel; panel.Children.Add(details);
        var showDetails = ActionBtn("查看预检与日志", () =>
        {
            details.IsExpanded = true;
            details.BringIntoView();
            details.Focus();
        });
        actions.Children.Add(showDetails);

        EmbeddedProbeAndFlasher.EmbeddedFlashPlan? plan = null;
        var loading = false;
        var profileId = Guid.NewGuid();
        EmbeddedTargetFamily SelectedFamily() => (EmbeddedTargetFamily)family.SelectedValue;
        EmbeddedInterface SelectedConnection() => (EmbeddedInterface)connection.SelectedValue;
        bool NeedsPort() => EmbeddedProbeAndFlasher.UsesFlashSerialPort(SelectedFamily(), SelectedConnection());
        bool IsBin() => firmware.Text.Trim().EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
        bool IsManifest() => EmbeddedProbeAndFlasher.IsEspIdfManifestPath(firmware.Text.Trim());
        bool IsOpenOcd() => Path.GetFileNameWithoutExtension(tool.Text.Trim()).Equals("openocd", StringComparison.OrdinalIgnoreCase);
        EmbeddedProjectSettings ReadSettings() => new()
        {
            ProjectDirectory = project.Text.Trim(), ToolPath = tool.Text.Trim(), SerialPort = NeedsPort() ? port.Text.Trim() : "",
            Profile = new EmbeddedFlashProfile
            {
                Id = profileId, Name = name.Text.Trim(), Family = SelectedFamily(), ChipModel = chip.Text.Trim(),
                Interface = SelectedConnection(), FirmwarePath = firmware.Text.Trim(),
                BaseAddress = IsBin() || EmbeddedFlashProfile.IsValidHexAddress(address.Text) ? address.Text.Trim() : "0x00000000",
                BaudRate = NeedsPort() ? int.TryParse(baud.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var speed) ? speed : 0 : 460800,
                ResetAfterFlash = reset.IsChecked == true,
                OpenOcdInterfaceConfig = IsOpenOcd() ? adapter.Text.Trim() : "interface/stlink.cfg"
            }
        };
        projectActions.Children.Add(ActionBtn("保存项目烧录配置", () =>
        {
            var settings = ReadSettings();
            if (!Directory.Exists(settings.ProjectDirectory)) throw new InvalidDataException("请选择已存在的项目目录。");
            EmbeddedProjectStore.Save(settings); hint.Text = "已保存当前项目的烧录配置。";
        }));
        projectActions.Children.Add(ActionBtn("载入项目烧录配置", () =>
        {
            var directory = project.Text.Trim();
            if (!Directory.Exists(directory)) throw new InvalidDataException("请先选择项目目录。");
            var saved = EmbeddedProjectStore.Load(directory) ?? throw new IOException("此项目尚未保存烧录配置。");
            loading = true;
            try
            {
                profileId = saved.Profile.Id; name.Text = saved.Profile.Name; family.SelectedValue = saved.Profile.Family; chip.Text = saved.Profile.ChipModel;
                connection.SelectedValue = saved.Profile.Interface; firmware.Text = saved.Profile.FirmwarePath; address.Text = saved.Profile.BaseAddress;
                adapter.Text = saved.Profile.OpenOcdInterfaceConfig; baud.Text = saved.Profile.BaudRate.ToString(CultureInfo.InvariantCulture);
                reset.IsChecked = saved.Profile.ResetAfterFlash; tool.Text = saved.ToolPath; port.Text = saved.SerialPort;
            }
            finally { loading = false; ResetReview(); }
            hint.Text = "已载入项目配置。请预检当前固件和工具。";
        }));

        void Status(string label, string guidance, string brush = "Ink")
        {
            status.Text = label; status.SetResourceReference(TextBlock.ForegroundProperty, brush); hint.Text = guidance;
        }
        void UpdateActions()
        {
            execute.IsEnabled = !closing && plan is not null;
            execute.Style = (Style)Application.Current.FindResource(plan is null ? "ChipButton" : "PrimaryButton");
            action.Style = (Style)Application.Current.FindResource(plan is null ? "PrimaryButton" : "ChipButton");
        }
        void ResetReview()
        {
            if (loading) return;
            var invalidated = plan is not null;
            plan = null;
            UpdateActions();
            address.IsEnabled = IsBin() || firmware.Text.Length == 0;
            reset.Visibility = IsManifest() ? Visibility.Collapsed : Visibility.Visible;
            adapterField.Visibility = IsOpenOcd() ? Visibility.Visible : Visibility.Collapsed;
            portField.Visibility = baudField.Visibility = NeedsPort() ? Visibility.Visible : Visibility.Collapsed;
            var connectionHint = IsManifest()
                ? "选择 ESP32、实际板卡型号和 COM 口，以及 esptool.exe。镜像地址、Flash 参数和复位取自清单。"
                : SelectedFamily() == EmbeddedTargetFamily.Esp32 && NeedsPort()
                    ? "选择板卡的 COM 口和实际 BIN 写入地址。应用 BIN 与整片镜像地址不同。"
                    : "先核对板卡型号和接口，选择固件与工具；预检不会连接板卡。";
            Status(invalidated ? "配置已变化，须重新预检" : "等待预检", connectionHint);
            summary.Text = "尚未核对固件和工具。";
        }
        foreach (var input in new[] { project, firmware, tool, name, chip, address, adapter, baud })
            input.TextChanged += (_, _) => ResetReview();
        port.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => ResetReview()));
        port.SelectionChanged += (_, _) => ResetReview();
        connection.SelectionChanged += (_, _) => ResetReview();
        reset.Checked += (_, _) => ResetReview(); reset.Unchecked += (_, _) => ResetReview();
        family.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            loading = true;
            var esp = SelectedFamily() == EmbeddedTargetFamily.Esp32;
            connection.SelectedValue = esp ? EmbeddedInterface.Uart : EmbeddedInterface.Swd;
            chip.Text = ""; Hint.SetText(chip, esp ? "例如 ESP32-S3" : "例如 STM32F407VET6");
            address.Text = esp ? "" : "0x08000000";
            loading = false; ResetReview();
        };
        ResetReview();

        cancel.Click += (_, _) =>
        {
            cancel.IsEnabled = false;
            Status("正在取消", "正在等待工具及其子进程退出。", "WarningInk");
            flashCancellation?.Cancel();
        };
        action.Click += async (_, _) => await RunAsync(null);
        execute.Click += async (_, _) => { if (plan is { } reviewed) await RunAsync(reviewed); };

        async Task RunAsync(EmbeddedProbeAndFlasher.EmbeddedFlashPlan? reviewed)
        {
            if (closing || flashTask is not null) return;
            if (reviewed is not null && (debugSession is not null || debugTask is not null))
            {
                Status("未启动烧录", "请先从在线调试页断开目标，再执行固件烧录。", "WarningInk");
                return;
            }
            if (reviewed is not null && !ConfirmFirmwareWrite(reviewed)) return;

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            flashCancellation = cancellation;
            flashSerialReservation = reviewed?.SerialPort;
            fields.IsEnabled = action.IsEnabled = execute.IsEnabled = false;
            cancel.IsEnabled = true; progress.Visibility = Visibility.Visible;
            flashTask = reviewed is null ? PrepareAsync(cancellation.Token) : ExecuteAsync(reviewed, cancellation.Token);
            try { await flashTask; }
            finally
            {
                flashCancellation = null; flashTask = null; flashSerialReservation = null;
                fields.IsEnabled = action.IsEnabled = !closing; cancel.IsEnabled = false; progress.Visibility = Visibility.Collapsed;
                UpdateActions();
            }
        }
        async Task PrepareAsync(CancellationToken token)
        {
            plan = null;
            summary.Text = "正在核对固件和工具。";
            Status("正在预检", "读取文件并核对烧录参数；不会写入板卡。");
            try
            {
                var settings = ReadSettings();
                var prepared = await EmbeddedProbeAndFlasher.PrepareFlashAsync(settings.Profile, settings.ToolPath, settings.SerialPort, token);
                plan = prepared;
                summary.Text = Describe(prepared) + "\n\n命令\n" + prepared.CommandLine;
                var input = prepared.Images.Count == 0 ? Path.GetFileName(prepared.FirmwarePath) : $"ESP-IDF · {prepared.Images.Count} 个镜像";
                Status("预检通过 · 尚未写入", $"{prepared.ChipModel} · {prepared.SerialPort ?? prepared.Interface.ToString().ToUpperInvariant()} · {input}\n核对后选择「确认并烧录」。", "StatusOkInk");
                details.IsExpanded = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { summary.Text = "未完成预检。"; Status("已取消预检", "未启动工具，板卡未被写入。", "WarningInk"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            { summary.Text = "预检未通过；没有可执行的固件预览。"; Status("预检未通过", ex.Message, "ErrorInk"); }
        }
        async Task ExecuteAsync(EmbeddedProbeAndFlasher.EmbeddedFlashPlan reviewed, CancellationToken token)
        {
            plan = null;
            SerialPortConfig? previousSerial = null;
            var started = false;
            Status("重新核对预检文件", "核对通过之前不会启动烧录工具。");
            log.Text = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 确认烧录\n{Describe(reviewed)}\n\n";
            details.IsExpanded = true; saveLog.IsEnabled = true;
            try
            {
                var result = await EmbeddedProbeAndFlasher.ExecuteFlashAsync(reviewed,
                    text => Dispatcher.Invoke(() => AppendBounded(log, text)), token,
                    beforeStart: () => Dispatcher.InvokeAsync(() => previousSerial = pauseSerial(reviewed.SerialPort)).Task,
                    onStarted: () =>
                    {
                        started = true;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!token.IsCancellationRequested) Status("工具运行中", "写入与校验结果以工具日志为准；不要拔下设备。");
                        });
                    });
                if (result.ResetFailed) Status("已写入并校验 · 复位失败", $"工具退出码 {result.ExitCode}；请手动复位，不要重复写入。", "WarningInk");
                else if (!result.Success) Status("工具返回失败", $"退出码 {result.ExitCode}。检查日志，再核对接线与目标；不会自动重试。", "ErrorInk");
                else if (!result.VerificationReported) Status("工具退出成功 · 未确认校验", reviewed.Images.Count == 0
                    ? "日志未报告哈希校验通过。核对设备后再使用固件。" : "没有收到全部镜像地址的校验回执。核对日志和设备后再使用固件。", "WarningInk");
                else Status("写入与校验通过", reviewed.ResetAfterFlash ? "工具完成了写后校验与所选复位流程。" : "工具完成了写后校验；未请求复位。", "StatusOkInk");
                AppendBounded(log, $"\n[{status.Text}] 退出码 {result.ExitCode}\n");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Status("已取消", started ? "工具已退出，但可能已写入部分数据。请重新确认板卡状态，再预检。" : "工具尚未启动；未执行写入。", "WarningInk");
                AppendBounded(log, "\n[已取消] " + hint.Text + "\n");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Status(started ? "烧录结果未确认" : "未启动烧录", ex.Message, "ErrorInk");
                AppendBounded(log, "\n[" + status.Text + "] " + ex.Message + "\n");
            }
            finally
            {
                if (previousSerial is not null && !closing)
                {
                    try { reopenSerial(previousSerial); AppendBounded(log, $"\n[已恢复串口监视 {previousSerial.PortName}]\n"); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        hint.Text += " " + ex.Message;
                        AppendBounded(log, "\n[未恢复原串口监视] " + ex.Message + "\n");
                    }
                }
            }
        }

        return panel;
    }

    private static TextBox Input(string accessibleName, string placeholder = "")
    {
        var field = new TextBox(); AutomationProperties.SetName(field, accessibleName);
        if (placeholder.Length != 0) Hint.SetText(field, placeholder);
        return field;
    }

    private static ComboBox Choice<T>(string accessibleName, params (T Value, string Label)[] items) where T : struct, Enum
    {
        var box = new ComboBox { SelectedValuePath = "Tag" };
        AutomationProperties.SetName(box, accessibleName);
        foreach (var item in items) box.Items.Add(new ComboBoxItem { Content = item.Label, Tag = item.Value });
        return box;
    }

    private static UIElement PathRow(string label, Control input, Button choose)
    {
        input.Margin = new(0, 0, 6, 0); choose.Margin = new(0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(input); Grid.SetColumn(choose, 1); grid.Children.Add(choose);
        return LabeledField(label, grid);
    }

    private static TextBlock FirmwareHeading(string text) => new()
    {
        Text = text, Style = (Style)Application.Current.FindResource("Heading"), Margin = new(0, 4, 0, 6)
    };

    private static Button FirmwareButton(string label, bool primary = false)
    {
        var button = new Button { Content = label, Style = (Style)Application.Current.FindResource(primary ? "PrimaryButton" : "ChipButton"), Margin = new(0, 0, 8, 6), Padding = new(12, 6, 12, 6) };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private bool ConfirmFirmwareWrite(EmbeddedProbeAndFlasher.EmbeddedFlashPlan plan)
    {
        const string title = "确认固件写入";
        const string warning = "预检未连接板卡。请核对实际接线与设备；此步骤会写入真实硬件。";
        if (plan.Images.Count == 0)
            return MessageBox.Show(this, Describe(plan) + "\n\n" + warning, title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        var dialog = new Window
        {
            Owner = this, Title = title, Width = Math.Min(660, SystemParameters.WorkArea.Width - 32),
            Height = Math.Min(620, SystemParameters.WorkArea.Height - 32), ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Style = (Style)Application.Current.Resources[typeof(Window)]
        };
        var root = new DockPanel { Margin = new(20) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var cancel = FirmwareButton("取消"); cancel.IsCancel = cancel.IsDefault = true;
        var write = FirmwareButton("写入全部镜像", primary: true);
        cancel.Click += (_, _) => dialog.DialogResult = false;
        write.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel); actions.Children.Add(write);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var caution = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12) };
        caution.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        DockPanel.SetDock(caution, Dock.Top); root.Children.Add(caution);
        var manifest = OutputBox("确认写入的 ESP-IDF 镜像"); manifest.MinHeight = 0; manifest.MaxHeight = double.PositiveInfinity;
        manifest.Text = Describe(plan) + "\n\n命令\n" + plan.CommandLine;
        root.Children.Add(manifest); dialog.Content = root;
        UiScale.Apply(dialog);
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    private static string Describe(EmbeddedProbeAndFlasher.EmbeddedFlashPlan plan)
    {
        var target = plan.SerialPort is null ? plan.Interface.ToString().ToUpperInvariant() : $"{plan.Interface.ToString().ToUpperInvariant()} · {plan.SerialPort} · {plan.BaudRate} bps";
        if (plan.EspIdfOptions is { } options)
        {
            var directory = Path.GetDirectoryName(plan.FirmwarePath)!;
            var rows = string.Join("\n\n", plan.Images.Select(image =>
                $"0x{image.Address:X} · {Path.GetRelativePath(directory, image.Path)} · {image.Bytes:N0} 字节\nSHA-256：{image.Sha256}"));
            return $"目标：{plan.ChipModel} · {target}\nFlash：{options.Mode} · {options.Size} · {options.Frequency}\n写前进入下载模式：{(options.ResetBefore ? "自动复位" : "手动准备")} · Stub：{(options.UseStub ? "启用" : "禁用")}\n写后复位：{(plan.ResetAfterFlash ? "是" : "否")}\nESP-IDF 清单：{plan.FirmwarePath}\n工具：{plan.ToolPath}\n校验：{plan.VerificationSummary}\n\n写入 {plan.Images.Count} 个镜像\n{rows}";
        }
        var address = Path.GetExtension(plan.FirmwarePath).Equals(".bin", StringComparison.OrdinalIgnoreCase) ? plan.BaseAddress : "由固件记录决定";
        return $"目标：{plan.ChipModel} · {target}\n固件：{plan.FirmwarePath}\n大小：{plan.FirmwareBytes:N0} 字节 · 地址：{address}\nSHA-256：{plan.FirmwareSha256}\n工具：{plan.ToolPath}\n校验：{plan.VerificationSummary}\n写后复位：{(plan.ResetAfterFlash ? "是" : "否")}";
    }
}
