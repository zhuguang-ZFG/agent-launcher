using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using AgentLauncher.Core;
using Microsoft.Win32;

namespace AgentLauncher.Windows;

public static class EmbeddedProbeAndFlasher
{
    private static readonly string[] KnownTools =
    [
        "openocd",
        "STM32_Programmer_CLI",
        "st-flash",
        "pyocd",
        "probe-rs",
        "esptool",
        "idf.py",
        "arm-none-eabi-gdb"
    ];

    private static readonly string[] AllowedFirmwareExtensions = [".elf", ".bin", ".hex"];

    private static readonly string[] CrashKeywords =
    [
        "HardFault",
        "Guru Meditation",
        "Backtrace",
        "assert failed",
        "ERROR"
    ];

    public static IReadOnlyList<SerialPortDescriptor> ListSerialPorts()
    {
        var results = new List<SerialPortDescriptor>();
        var seenPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false);
            if (key is null)
                return results;

            foreach (var valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is not string rawPort)
                    continue;
                var portName = rawPort.Trim();
                if (portName.Length == 0 || !seenPorts.Add(portName))
                    continue;
                results.Add(new SerialPortDescriptor(portName, FormatDeviceHint(valueName)));
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return results;
        }

        results.Sort((a, b) => ComparePortNames(a.PortName, b.PortName));
        return results;
    }

    public static IReadOnlyList<EmbeddedProbeInfo> DetectToolchains(IEnumerable<string>? extraSearchDirs = null)
    {
        var searchDirs = BuildSearchDirectories(extraSearchDirs);
        var probes = new List<EmbeddedProbeInfo>(KnownTools.Length);

        foreach (var tool in KnownTools)
        {
            var foundPath = FindToolExecutable(tool, searchDirs);
            if (foundPath is null)
            {
                probes.Add(new EmbeddedProbeInfo(tool, "", "", Available: false));
                continue;
            }

            var version = ReadSafeFileVersion(foundPath);
            probes.Add(new EmbeddedProbeInfo(tool, foundPath, version, Available: true));
        }

        return probes;
    }

    public static IReadOnlyList<string> BuildFlashCommand(
        EmbeddedFlashProfile profile,
        string toolPath,
        string? serialPort = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        ValidateSafePath(toolPath, "烧录工具路径", requireExtension: false);
        ValidateSafePath(profile.FirmwarePath, "固件文件路径", requireExtension: true);

        var ext = Path.GetExtension(profile.FirmwarePath).ToLowerInvariant();
        var toolName = Path.GetFileNameWithoutExtension(toolPath).Trim().ToLowerInvariant();
        var cleanPort = ValidateSerialPort(serialPort);

        if (toolName == "stm32_programmer_cli" && profile.Family != EmbeddedTargetFamily.Stm32
            || toolName is "openocd" or "probe-rs" && profile.Interface is not (EmbeddedInterface.Swd or EmbeddedInterface.Jtag)
            || toolName is "esptool" or "esptool.py" && (profile.Family != EmbeddedTargetFamily.Esp32 || profile.Interface is not (EmbeddedInterface.Uart or EmbeddedInterface.UsbCdc) || ext != ".bin"))
            throw new InvalidDataException("所选工具与芯片、接口或固件格式不兼容，请检查配置。");
        if (toolName == "openocd" && profile.FirmwarePath.IndexOfAny([';', '"', '[', ']', '$', '{', '}']) >= 0)
            throw new InvalidDataException("OpenOCD 固件路径包含 Tcl 特殊字符，请将文件移到普通路径。");

        return toolName switch
        {
            "stm32_programmer_cli" => BuildStm32ProgrammerArgs(profile, ext, cleanPort),
            "openocd" => BuildOpenOcdArgs(profile, ext),
            "probe-rs" => BuildProbeRsArgs(profile, ext),
            "esptool" or "esptool.py" => BuildEsptoolArgs(profile, cleanPort),
            _ => throw new InvalidDataException($"不支持的烧录工具：{Path.GetFileName(toolPath)}")
        };
    }

    public sealed record FlashExecutionResult(bool Success, int ExitCode, string CommandLine, string OutputLog);

    public static async Task<FlashExecutionResult> ExecuteFlashAsync(
        EmbeddedFlashProfile profile,
        string toolPath,
        string? serialPort = null,
        Action<string>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var args = BuildFlashCommand(profile, toolPath, serialPort);
        var psi = new ProcessStartInfo
        {
            FileName = toolPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var commandText = $"{Path.GetFileName(toolPath)} {string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}";
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(profile.FirmwarePath)) throw new FileNotFoundException("固件文件不存在。", profile.FirmwarePath);
        await using var tool = new ManagedToolProcess(psi, onOutputLine);
        using var reg = cancellationToken.Register(tool.RequestStop);
        var code = await tool.Completion.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (code == 0 && profile.ResetAfterFlash && Path.GetFileNameWithoutExtension(toolPath).Equals("probe-rs", StringComparison.OrdinalIgnoreCase))
        {
            var resetStart = new ProcessStartInfo(toolPath);
            foreach (var arg in new[] { "reset", "--chip", profile.ChipModel, "--protocol", profile.Interface == EmbeddedInterface.Jtag ? "jtag" : "swd" }) resetStart.ArgumentList.Add(arg);
            await using var reset = new ManagedToolProcess(resetStart, onOutputLine);
            using var resetReg = cancellationToken.Register(reset.RequestStop);
            var resetCode = await reset.Completion.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new FlashExecutionResult(resetCode == 0, resetCode, commandText + " ; probe-rs reset", (tool.Output + reset.Output)[^Math.Min(tool.Output.Length + reset.Output.Length, ManagedToolProcess.MaxLogCharacters)..]);
        }
        return new FlashExecutionResult(code == 0, code, commandText, tool.Output);
    }

    public static IReadOnlyList<string> ExtractCrashHighlights(string? serialLog)
    {
        if (string.IsNullOrWhiteSpace(serialLog))
            return [];

        var highlights = new List<string>();
        var lines = serialLog.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            foreach (var keyword in CrashKeywords)
            {
                if (line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    highlights.Add(line);
                    break;
                }
            }

            if (highlights.Count >= 200)
                break;
        }

        return highlights;
    }

    private static IReadOnlyList<string> BuildStm32ProgrammerArgs(
        EmbeddedFlashProfile profile,
        string ext,
        string? serialPort)
    {
        var args = new List<string> { "-c" };
        switch (profile.Interface)
        {
            case EmbeddedInterface.Swd:
                args.Add("port=SWD");
                break;
            case EmbeddedInterface.Jtag:
                args.Add("port=JTAG");
                break;
            case EmbeddedInterface.Uart:
                if (string.IsNullOrEmpty(serialPort))
                    throw new InvalidDataException("使用 UART 接口烧录 STM32 时必须指定串口号。");
                args.Add($"port={serialPort}");
                args.Add($"br={profile.BaudRate.ToString(CultureInfo.InvariantCulture)}");
                break;
            case EmbeddedInterface.UsbCdc:
                args.Add("port=USB1");
                break;
            default:
                throw new InvalidDataException("不支持的调试接口类型。");
        }

        args.Add("-w");
        args.Add(profile.FirmwarePath);
        if (ext == ".bin")
            args.Add(profile.BaseAddress);
        args.Add("-v");
        if (profile.ResetAfterFlash)
            args.Add("-rst");

        return args;
    }

    private static IReadOnlyList<string> BuildOpenOcdArgs(EmbeddedFlashProfile profile, string ext)
    {
        var interfaceCfg = profile.OpenOcdInterfaceConfig;
        if ((profile.Interface == EmbeddedInterface.Jtag || profile.Family == EmbeddedTargetFamily.Esp32) && interfaceCfg == "interface/stlink.cfg")
            throw new InvalidDataException("JTAG / ESP32 必须填写实际调试适配器的 OpenOCD 配置，不能使用默认 ST-Link SWD 配置。");

        var targetCfg = ResolveOpenOcdTargetConfig(profile);
        var normalizedFirmware = profile.FirmwarePath.Replace('\\', '/');
        var resetClause = profile.ResetAfterFlash ? " reset" : "";
        var programCmd = ext == ".bin"
            ? $"program \"{normalizedFirmware}\" {profile.BaseAddress} verify{resetClause} exit"
            : $"program \"{normalizedFirmware}\" verify{resetClause} exit";

        return
        [
            "-f", interfaceCfg,
            "-f", targetCfg,
            "-c", programCmd
        ];
    }

    private static IReadOnlyList<string> BuildProbeRsArgs(EmbeddedFlashProfile profile, string ext)
    {
        var args = new List<string>
        {
            "download",
            "--chip", profile.ChipModel
        };

        if (profile.Interface is EmbeddedInterface.Swd or EmbeddedInterface.Jtag)
        {
            args.Add("--protocol");
            args.Add(profile.Interface == EmbeddedInterface.Jtag ? "jtag" : "swd");
        }

        if (ext == ".bin")
        {
            args.Add("--binary-format");
            args.Add("bin");
            args.Add("--base-address");
            args.Add(profile.BaseAddress);
        }

        args.Add("--verify");
        args.Add(profile.FirmwarePath);
        return args;
    }

    private static IReadOnlyList<string> BuildEsptoolArgs(EmbeddedFlashProfile profile, string? serialPort)
    {
        if (string.IsNullOrEmpty(serialPort))
            throw new InvalidDataException("使用 esptool 烧录 ESP32 时必须指定串口号。");

        var chip = NormalizeEspChip(profile.ChipModel);
        return
        [
            "--chip", chip,
            "--port", serialPort,
            "--baud", profile.BaudRate.ToString(CultureInfo.InvariantCulture),
            "--after", profile.ResetAfterFlash ? "hard_reset" : "no_reset",
            "write_flash",
            profile.BaseAddress,
            profile.FirmwarePath
        ];
    }

    private static string ResolveOpenOcdTargetConfig(EmbeddedFlashProfile profile)
    {
        var chip = profile.ChipModel.ToUpperInvariant();
        if (profile.Family == EmbeddedTargetFamily.Esp32)
        {
            if (chip.Contains("S3", StringComparison.Ordinal)) return "target/esp32s3.cfg";
            if (chip.Contains("S2", StringComparison.Ordinal)) return "target/esp32s2.cfg";
            if (chip.Contains("C3", StringComparison.Ordinal)) return "target/esp32c3.cfg";
            if (chip.Contains("C6", StringComparison.Ordinal)) return "target/esp32c6.cfg";
            return "target/esp32.cfg";
        }

        if (chip.StartsWith("STM32F1", StringComparison.Ordinal)) return "target/stm32f1x.cfg";
        if (chip.StartsWith("STM32F4", StringComparison.Ordinal)) return "target/stm32f4x.cfg";
        if (chip.StartsWith("STM32F7", StringComparison.Ordinal)) return "target/stm32f7x.cfg";
        if (chip.StartsWith("STM32H7", StringComparison.Ordinal)) return "target/stm32h7x.cfg";
        if (chip.StartsWith("STM32L4", StringComparison.Ordinal)) return "target/stm32l4x.cfg";
        if (chip.StartsWith("STM32G4", StringComparison.Ordinal)) return "target/stm32g4x.cfg";
        throw new InvalidDataException("该 STM32 型号没有已验证的 OpenOCD target 配置，请选择 STM32_Programmer_CLI 或 probe-rs。");
    }

    private static string NormalizeEspChip(string chipModel)
    {
        var compact = chipModel.Trim().ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
        if (compact.StartsWith("esp32s3", StringComparison.Ordinal)) return "esp32s3";
        if (compact.StartsWith("esp32s2", StringComparison.Ordinal)) return "esp32s2";
        if (compact.StartsWith("esp32c3", StringComparison.Ordinal)) return "esp32c3";
        if (compact.StartsWith("esp32c6", StringComparison.Ordinal)) return "esp32c6";
        if (compact.StartsWith("esp32h2", StringComparison.Ordinal)) return "esp32h2";
        if (compact.StartsWith("esp32", StringComparison.Ordinal)) return "esp32";
        return "auto";
    }

    private static void ValidateSafePath(string? path, string label, bool requireExtension)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException($"{label}不能为空。");
        if (path.Length > 512 || path.Any(char.IsControl))
            throw new InvalidDataException($"{label}长度无效或包含非法控制字符。");

        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment == "..")
                throw new InvalidDataException($"{label}包含非法的上级目录遍历片段（..）。");
        }

        if (requireExtension)
        {
            var ext = Path.GetExtension(path);
            if (!AllowedFirmwareExtensions.Any(allowed => string.Equals(ext, allowed, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("固件文件仅支持 .elf、.bin 或 .hex 格式。");
        }
    }

    private static string? ValidateSerialPort(string? serialPort)
    {
        if (string.IsNullOrWhiteSpace(serialPort))
            return null;

        if (serialPort.Any(char.IsControl))
            throw new InvalidDataException("串口号格式无效或包含非法字符。");

        var trimmed = serialPort.Trim();
        if (trimmed.Length > 64 || trimmed.Any(char.IsWhiteSpace))
            throw new InvalidDataException("串口号格式无效或包含非法字符。");

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or '\\'))
                throw new InvalidDataException("串口号包含不被允许的字符。");
        }

        return trimmed;
    }

    private static List<string> BuildSearchDirectories(IEnumerable<string>? extraSearchDirs)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            var trimmed = candidate.Trim().Trim('"');
            if (trimmed.Length == 0 || trimmed.Any(char.IsControl))
                return;
            try
            {
                var full = Path.GetFullPath(trimmed);
                if (seen.Add(full) && Directory.Exists(full))
                    dirs.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
            {
            }
        }

        if (extraSearchDirs is not null)
        {
            foreach (var dir in extraSearchDirs)
                AddDir(dir);
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                AddDir(entry);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        AddDir(Path.Combine(programFiles, "STMicroelectronics", "STM32Cube", "STM32CubeProgrammer", "bin"));
        AddDir(Path.Combine(programFilesX86, "STMicroelectronics", "STM32Cube", "STM32CubeProgrammer", "bin"));
        AddDir(Path.Combine(programFiles, "OpenOCD", "bin"));
        AddDir(@"C:\OpenOCD\bin");
        AddDir(@"C:\Espressif\frameworks\esp-idf\tools");
        if (!string.IsNullOrEmpty(userProfile))
        {
            AddDir(Path.Combine(userProfile, ".cargo", "bin"));
            AddDir(Path.Combine(userProfile, ".local", "bin"));
        }

        return dirs;
    }

    private static string? FindToolExecutable(string toolName, IReadOnlyList<string> searchDirs)
    {
        var candidates = toolName.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
            ? new[] { toolName, toolName + ".exe", toolName + ".bat" }
            : new[] { toolName + ".exe", toolName, toolName + ".py" };

        foreach (var dir in searchDirs)
        {
            foreach (var candidate in candidates)
            {
                var fullPath = Path.Combine(dir, candidate);
                try
                {
                    if (File.Exists(fullPath))
                        return fullPath;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }
        }

        return null;
    }

    private static string ReadSafeFileVersion(string executablePath)
    {
        try
        {
            if (!executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return "已检测到";
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            var version = !string.IsNullOrWhiteSpace(info.ProductVersion)
                ? info.ProductVersion.Trim()
                : info.FileVersion?.Trim();
            return string.IsNullOrWhiteSpace(version) ? "已检测到" : version;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or SecurityException or IOException)
        {
            return "已检测到";
        }
    }

    private static string FormatDeviceHint(string registryValueName)
    {
        var trimmed = registryValueName.Trim();
        if (trimmed.Length == 0)
            return "串行端口";

        var leaf = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? trimmed;
        if (leaf.StartsWith("USBSER", StringComparison.OrdinalIgnoreCase))
            return $"USB 串口 ({leaf})";
        if (leaf.StartsWith("VCP", StringComparison.OrdinalIgnoreCase))
            return $"虚拟串口 ({leaf})";
        if (leaf.StartsWith("Serial", StringComparison.OrdinalIgnoreCase))
            return $"板载串口 ({leaf})";
        return leaf;
    }

    private static int ComparePortNames(string a, string b)
    {
        if (a.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && b.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(a.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var numA)
            && int.TryParse(b.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var numB))
        {
            return numA.CompareTo(numB);
        }
        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }
}
