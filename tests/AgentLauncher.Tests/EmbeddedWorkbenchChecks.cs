using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class EmbeddedWorkbenchChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("E01 EmbeddedFlashProfile validates hex addresses, chip models, baud rates, and copies independently", () =>
        {
            var stm32 = new EmbeddedFlashProfile
            {
                Name = "STM32 主控",
                Family = EmbeddedTargetFamily.Stm32,
                ChipModel = "STM32F407VET6",
                Interface = EmbeddedInterface.Swd,
                FirmwarePath = @"C:\firmware\app.bin",
                BaseAddress = "0x08000000",
                BaudRate = 460800,
                ResetAfterFlash = true
            };
            stm32.Validate();

            var esp32 = new EmbeddedFlashProfile
            {
                Name = "ESP32-S3 节点",
                Family = EmbeddedTargetFamily.Esp32,
                ChipModel = "ESP32-S3",
                Interface = EmbeddedInterface.Uart,
                FirmwarePath = @"C:\firmware\node.bin",
                BaseAddress = "0x10000",
                BaudRate = 921600,
                ResetAfterFlash = false
            };
            esp32.Validate();

            var copy = stm32.Copy();
            copy.Name = "已修改";
            copy.BaseAddress = "0x08004000";
            copy.BaudRate = 115200;
            Require(stm32.Name == "STM32 主控", "original name unchanged");
            Require(stm32.BaseAddress == "0x08000000", "original address unchanged");
            Require(stm32.BaudRate == 460800, "original baud unchanged");

            foreach (var badAddress in new[] { "", "08000000", "0x", "0xZZZZ", "0x12345678901234567" })
            {
                var p = stm32.Copy();
                p.BaseAddress = badAddress;
                Reject(p.Validate);
            }

            foreach (var badChip in new[] { "", "   ", "STM32/F4", "ESP32\nS3" })
            {
                var p = stm32.Copy();
                p.ChipModel = badChip;
                Reject(p.Validate);
            }

            foreach (var badBaud in new[] { 0, -1, 300, 5_000_000 })
            {
                var p = stm32.Copy();
                p.BaudRate = badBaud;
                Reject(p.Validate);
            }
        });

        test("E02 BuildFlashCommand builds safe arguments for STM32 and ESP32 tools", () =>
        {
            var stm32Profile = new EmbeddedFlashProfile
            {
                Name = "STM32",
                Family = EmbeddedTargetFamily.Stm32,
                ChipModel = "STM32F407VET6",
                Interface = EmbeddedInterface.Swd,
                FirmwarePath = @"D:\fw\build\app.bin",
                BaseAddress = "0x08000000",
                ResetAfterFlash = true
            };

            var cubeArgs = EmbeddedProbeAndFlasher.BuildFlashCommand(
                stm32Profile,
                @"C:\Program Files\STMicroelectronics\STM32Cube\STM32CubeProgrammer\bin\STM32_Programmer_CLI.exe");
            Require(cubeArgs.Contains("port=SWD"), "stm32cube swd port");
            Require(cubeArgs.Contains(@"D:\fw\build\app.bin"), "stm32cube firmware");
            Require(cubeArgs.Contains("0x08000000"), "stm32cube bin address");
            Require(cubeArgs.Contains("-rst"), "stm32cube reset flag");

            var openOcdArgs = EmbeddedProbeAndFlasher.BuildFlashCommand(stm32Profile, @"C:\OpenOCD\bin\openocd.exe");
            Require(openOcdArgs.Contains("interface/stlink.cfg"), "openocd interface");
            Require(openOcdArgs.Contains("target/stm32f4x.cfg"), "openocd target");
            Require(openOcdArgs.Any(a => a.Contains("program \"D:/fw/build/app.bin\" 0x08000000 verify reset exit", StringComparison.Ordinal)), "openocd program cmd");

            var probeRsArgs = EmbeddedProbeAndFlasher.BuildFlashCommand(stm32Profile, @"C:\Users\dev\.cargo\bin\probe-rs.exe");
            Require(probeRsArgs.SequenceEqual(["download", "--chip", "STM32F407VET6", "--protocol", "swd", "--binary-format", "bin", "--base-address", "0x08000000", "--verify", @"D:\fw\build\app.bin"]), "probe-rs args");

            var espProfile = new EmbeddedFlashProfile
            {
                Name = "ESP32",
                Family = EmbeddedTargetFamily.Esp32,
                ChipModel = "ESP32-S3",
                Interface = EmbeddedInterface.Uart,
                FirmwarePath = @"D:\fw\esp32\firmware.bin",
                BaseAddress = "0x10000",
                BaudRate = 460800,
                ResetAfterFlash = true
            };
            var espArgs = EmbeddedProbeAndFlasher.BuildFlashCommand(espProfile, @"C:\Espressif\esptool.exe", "COM5");
            Require(espArgs.SequenceEqual(["--chip", "esp32s3", "--port", "COM5", "--baud", "460800", "--after", "hard_reset", "write_flash", "0x10000", @"D:\fw\esp32\firmware.bin"]), "esptool args");
        });

        test("E03 BuildFlashCommand rejects bad extensions, traversal paths, control chars, and missing port", () =>
        {
            var profile = new EmbeddedFlashProfile
            {
                Name = "Validation",
                Family = EmbeddedTargetFamily.Stm32,
                ChipModel = "STM32F407VET6",
                FirmwarePath = @"D:\fw\app.txt",
                BaseAddress = "0x08000000"
            };
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, @"C:\tools\openocd.exe"));

            profile.FirmwarePath = @"D:\fw\..\secret.bin";
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, @"C:\tools\openocd.exe"));

            profile.FirmwarePath = "D:\\fw\\app\n.bin";
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, @"C:\tools\openocd.exe"));

            profile.FirmwarePath = @"D:\fw\app.elf";
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, "C:\\tools\\openocd\0.exe"));

            var espProfile = new EmbeddedFlashProfile
            {
                Name = "ESP32",
                Family = EmbeddedTargetFamily.Esp32,
                ChipModel = "ESP32-S3",
                Interface = EmbeddedInterface.Uart,
                FirmwarePath = @"D:\fw\app.bin",
                BaseAddress = "0x10000"
            };
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(espProfile, @"C:\tools\esptool.exe", null));
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(espProfile, @"C:\tools\esptool.exe", "COM3\r\n"));
        });

        test("E04 DetectToolchains discovers tools in isolated temp dir without executing them", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-embedded-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var expectedTools = new[] { "openocd.exe", "STM32_Programmer_CLI.exe", "probe-rs.exe", "esptool.exe" };
                foreach (var file in expectedTools)
                    File.WriteAllText(Path.Combine(tempDir, file), "stub");

                var detected = EmbeddedProbeAndFlasher.DetectToolchains([tempDir]);
                Require(detected.Count == 8, "all known tools reported");
                foreach (var toolName in new[] { "openocd", "STM32_Programmer_CLI", "probe-rs", "esptool" })
                {
                    var probe = detected.FirstOrDefault(p => p.ToolName == toolName);
                    Require(probe is not null && probe.Available, $"tool {toolName} available");
                    Require(probe!.ExecutablePath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase), $"tool {toolName} resolved from temp dir");
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });

        test("E05 ListSerialPorts does not throw and ExtractCrashHighlights isolates fault lines", () =>
        {
            var ports = EmbeddedProbeAndFlasher.ListSerialPorts();
            Require(ports is not null, "serial ports non-null");
            foreach (var port in ports!)
                Require(!string.IsNullOrWhiteSpace(port.PortName), "port name non-empty");

            const string sampleLog = """
                I (120) boot: ESP-IDF v5.1 starting
                Guru Meditation Error: Core  0 panic'ed (LoadProhibited). Exception was unhandled.
                Backtrace: 0x400d1234:0x3ffb1230 0x400d5678:0x3ffb1250
                [HardFault_Handler] PC=0x08001234 LR=0x08005678
                assert failed: xQueueGenericSend queue.c:832 (pxQueue)
                E (450) wifi: ERROR initializing driver
                I (500) app: normal heartbeat
                """;

            var highlights = EmbeddedProbeAndFlasher.ExtractCrashHighlights(sampleLog);
            Require(highlights.Count == 5, "extracted 5 crash lines");
            Require(highlights[0].Contains("Guru Meditation", StringComparison.Ordinal), "guru meditation");
            Require(highlights[1].Contains("Backtrace", StringComparison.Ordinal), "backtrace");
            Require(highlights[2].Contains("HardFault", StringComparison.Ordinal), "hardfault");
            Require(highlights[3].Contains("assert failed", StringComparison.Ordinal), "assert failed");
            Require(highlights[4].Contains("ERROR", StringComparison.Ordinal), "error line");
            Require(EmbeddedProbeAndFlasher.ExtractCrashHighlights("   \r\n ").Count == 0, "empty log returns empty");
        });
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("Expected InvalidDataException was not thrown.");
    }
}
