using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class SerialAndHardwareChecks
{
    public static void Run(Action<string, Action> test)
    {
        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AssertThrows<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }
            throw new Exception(message);
        }

        test("SerialPortConfig.Validate accepts valid COM/baud/framing and rejects invalid inputs", () =>
        {
            var validMin = new SerialPortConfig
            {
                PortName = "COM1",
                BaudRate = 1200,
                DataBits = 5,
                StopBits = 1,
                Parity = SerialParity.None
            };
            validMin.Validate();

            var validMax = new SerialPortConfig
            {
                PortName = "com256",
                BaudRate = 4000000,
                DataBits = 8,
                StopBits = 2,
                Parity = SerialParity.Even,
                DtrEnable = true,
                RtsEnable = true
            };
            validMax.Validate();

            AssertThrows<InvalidDataException>(() => new SerialPortConfig { PortName = "" }.Validate(), "Empty port should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { PortName = "COM0" }.Validate(), "COM0 should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { PortName = "COM257" }.Validate(), "COM257 should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { PortName = "COM1\n" }.Validate(), "Control char should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { PortName = @"\\.\COM1" }.Validate(), "Device path should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { BaudRate = 1199 }.Validate(), "Baud below 1200 should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { BaudRate = 4000001 }.Validate(), "Baud above 4000000 should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { DataBits = 4 }.Validate(), "DataBits 4 should fail");
            AssertThrows<InvalidDataException>(() => new SerialPortConfig { StopBits = 3 }.Validate(), "StopBits 3 should fail");
        });

        test("Win32SerialSession.ValidateComPortName normalizes COM1..COM256 and rejects unsafe names", () =>
        {
            Assert(Win32SerialSession.ValidateComPortName("COM1") == "COM1", "COM1 normalized");
            Assert(Win32SerialSession.ValidateComPortName("com42") == "COM42", "com42 normalized");
            Assert(Win32SerialSession.ValidateComPortName("COM256") == "COM256", "COM256 normalized");

            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName(""), "Empty name");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName("COM0"), "COM0");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName("COM257"), "COM257");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName("COM3 "), "Trailing space");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName("COM3\0"), "Null char");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName(@"\\.\COM3"), "Device prefix");
            AssertThrows<ArgumentException>(() => Win32SerialSession.ValidateComPortName("LPT1"), "Non-COM name");
        });

        test("Win32SerialSession restores disabled DTR low and rejects an invalid open or oversized send before touching the port", () =>
        {
            Assert(Win32SerialSession.SelectRestoreFunction(false, 5, 6) == 6, "disabled DTR/RTS must restore the clear function");
            Assert(Win32SerialSession.SelectRestoreFunction(true, 5, 6) == 5, "enabled DTR/RTS must restore the set function");

            using var session = new Win32SerialSession(new SerialPortConfig { PortName = "COM200", BaudRate = 115200 });
            session.Config.BaudRate = 1199;
            AssertThrows<InvalidDataException>(() => session.Open(), "Open must validate baud before creating the port");
            var oversized = new string('A', Win32SerialSession.MaxSendBytes);
            AssertThrows<InvalidDataException>(() => session.SendTextAsync(oversized).GetAwaiter().GetResult(), "Send must reject an oversized payload before the port is open");
        });

        test("Win32SerialSession.ExtractRecentCrashLines highlights and bounds crash output", () =>
        {
            var entries = new[]
            {
                new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, "Booting MCU..."),
                new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, "Guru Meditation Error: Core 0 panic'ed", true),
                new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, "Normal telemetry"),
                new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, "Backtrace: 0x400d1234:0x3ffb0000"),
                new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, "HardFault detected")
            };

            var recent = Win32SerialSession.ExtractRecentCrashLines(entries, 2);
            Assert(recent.Count == 2, $"Expected 2 crash lines, got {recent.Count}");
            Assert(recent[0].Text.Contains("Backtrace:"), "First kept crash line should be Backtrace");
            Assert(recent[1].Text.Contains("HardFault"), "Second kept crash line should be HardFault");
        });

        test("HardwareContextInjector inserts, updates idempotently, preserves Markdown, and rejects unsafe targets", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-hw-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var claudePath = Path.Combine(tempRoot, "CLAUDE.md");
                File.WriteAllText(claudePath, "# Project Rules\r\n\r\nKeep user notes.\r\n");

                var firstMd = "## MCU\n- STM32F407VET6";
                var written = HardwareContextInjector.InjectToProjectRuleFile(tempRoot, "CLAUDE.md", firstMd);
                Assert(string.Equals(written, claudePath, StringComparison.OrdinalIgnoreCase), "Returned path matches CLAUDE.md");

                var afterInsert = File.ReadAllText(claudePath);
                Assert(afterInsert.Contains("# Project Rules") && afterInsert.Contains("Keep user notes."), "User Markdown preserved");
                Assert(afterInsert.Contains(HardwareContextInjector.StartMarker) && afterInsert.Contains(HardwareContextInjector.EndMarker), "Markers inserted");
                Assert(afterInsert.Contains("STM32F407VET6"), "Pinout inserted");

                File.AppendAllText(claudePath, "\r\n## Tail Section\r\nUser footer.\r\n");
                var secondMd = "## MCU\n- ESP32-S3";
                HardwareContextInjector.InjectToProjectRuleFile(tempRoot, "CLAUDE.md", secondMd);

                var afterUpdate = File.ReadAllText(claudePath);
                Assert(!afterUpdate.Contains("STM32F407VET6"), "Old hardware block replaced");
                Assert(afterUpdate.Contains("ESP32-S3"), "New hardware block written");
                Assert(afterUpdate.Contains("Keep user notes.") && afterUpdate.Contains("User footer."), "Surrounding Markdown preserved");
                Assert(afterUpdate.Split(HardwareContextInjector.StartMarker).Length == 2, "Idempotent single start marker");

                var agentsPath = HardwareContextInjector.InjectToProjectRuleFile(tempRoot, "AGENTS.md", "## Board\n- Rev B");
                Assert(File.Exists(agentsPath) && File.ReadAllText(agentsPath).Contains("Rev B"), "AGENTS.md created");

                AssertThrows<ArgumentException>(() => HardwareContextInjector.InjectToProjectRuleFile(tempRoot, "README.md", "x"), "Unsafe filename rejected");
                AssertThrows<ArgumentException>(() => HardwareContextInjector.InjectToProjectRuleFile(tempRoot, @"..\CLAUDE.md", "x"), "Path traversal rejected");

                var junctionTarget = Path.Combine(tempRoot, "real-dir");
                var junctionPath = Path.Combine(tempRoot, "link-dir");
                Directory.CreateDirectory(junctionTarget);
                using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{junctionTarget}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }) ?? throw new InvalidOperationException("无法创建目录联接测试夹具。");
                proc.WaitForExit();
                if (proc.ExitCode == 0 && Directory.Exists(junctionPath))
                {
                    AssertThrows<IOException>(() => HardwareContextInjector.InjectToProjectRuleFile(junctionPath, "CLAUDE.md", "x"), "Reparse point directory rejected");
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                        Directory.Delete(tempRoot, recursive: true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            }
        });
    }
}
