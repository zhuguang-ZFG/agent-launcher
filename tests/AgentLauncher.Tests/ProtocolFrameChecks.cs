using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ProtocolFrameChecks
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

        test("ProtocolFrameService.ComputeCrc16Modbus matches standard Modbus RTU vector", () =>
        {
            byte[] frame = [0x01, 0x03, 0x00, 0x00, 0x00, 0x0A];
            var crc = ProtocolFrameService.ComputeCrc16Modbus(frame);
            Assert(crc == 0xCDC5, $"Expected 0xCDC5, got 0x{crc:X4}");

            var parsedValid = ProtocolFrameService.ParseHexFrame("01 03 00 00 00 0A C5 CD", checkTrailingModbusCrc: true);
            Assert(parsedValid.ModbusCrcValid == true, "Trailing little-endian Modbus CRC C5 CD should be valid");

            var parsedInvalid = ProtocolFrameService.ParseHexFrame("01 03 00 00 00 0A C5 CE", checkTrailingModbusCrc: true);
            Assert(parsedInvalid.ModbusCrcValid == false, "Corrupted trailing Modbus CRC should be invalid");

            var parsedShort = ProtocolFrameService.ParseHexFrame("01 03", checkTrailingModbusCrc: true);
            Assert(parsedShort.ModbusCrcValid is null, "Frames shorter than 3 bytes should leave ModbusCrcValid null");
        });

        test("ProtocolFrameService.ComputeCrc32 matches standard IEEE 802.3 vector", () =>
        {
            var data = Encoding.ASCII.GetBytes("123456789");
            var crc = ProtocolFrameService.ComputeCrc32(data);
            Assert(crc == 0xCBF43926u, $"Expected 0xCBF43926, got 0x{crc:X8}");
        });

        test("ProtocolFrameService.ParseHexFrame decodes BigEndian and LittleEndian values and strips delimiters", () =>
        {
            const string input = "0x12-0x34 0x56 0x78 9A";

            var big = ProtocolFrameService.ParseHexFrame(input, FrameEndianness.BigEndian);
            Assert(big.Bytes.SequenceEqual(new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A }), "Parsed bytes mismatch");
            Assert(big.UInt16Values.Count == 2, $"Expected 2 uint16 values, got {big.UInt16Values.Count}");
            Assert(big.UInt16Values[0] == 0x1234 && big.UInt16Values[1] == 0x5678, "BigEndian uint16 values mismatch");
            Assert(big.UInt32Values.Count == 1 && big.UInt32Values[0] == 0x12345678u, "BigEndian uint32 value mismatch");
            Assert(big.ModbusCrcValid is null, "ModbusCrcValid should be null when checkTrailingModbusCrc is false");

            var little = ProtocolFrameService.ParseHexFrame(input, FrameEndianness.LittleEndian);
            Assert(little.UInt16Values.Count == 2, $"Expected 2 uint16 values, got {little.UInt16Values.Count}");
            Assert(little.UInt16Values[0] == 0x3412 && little.UInt16Values[1] == 0x7856, "LittleEndian uint16 values mismatch");
            Assert(little.UInt32Values.Count == 1 && little.UInt32Values[0] == 0x78563412u, "LittleEndian uint32 value mismatch");
        });

        test("ProtocolFrameService.ParseHexFrame rejects invalid hex inputs", () =>
        {
            AssertThrows<ArgumentException>(() => ProtocolFrameService.ParseHexFrame(""), "Empty input should fail");
            AssertThrows<ArgumentException>(() => ProtocolFrameService.ParseHexFrame("   -  0x "), "Delimiter-only input should fail");
            AssertThrows<ArgumentException>(() => ProtocolFrameService.ParseHexFrame("01 03 A"), "Odd-length hex should fail");
            AssertThrows<ArgumentException>(() => ProtocolFrameService.ParseHexFrame("01 GG"), "Non-hex characters should fail");
            AssertThrows<ArgumentException>(() => ProtocolFrameService.ParseHexFrame("00x1"), "Malformed 0x prefix should fail");
        });

        test("SerialPortLeaseCoordinator enforces per-port exclusivity and releases on dispose", () =>
        {
            var coordinator = new SerialPortLeaseCoordinator();

            Assert(coordinator.TryAcquire("com7", "serial-monitor", out var firstLease) && firstLease is not null, "First COM7 acquire should succeed");
            Assert(firstLease!.PortName == "COM7", "Port name should normalize to COM7");
            Assert(coordinator.IsLeased("COM7"), "COM7 should report leased");
            Assert(coordinator.GetCurrentOwner("COM7") == "serial-monitor", "Owner should be recorded");

            Assert(!coordinator.TryAcquire("COM7", "firmware-flasher", out var secondLease) && secondLease is null, "Concurrent COM7 acquire should fail");
            Assert(coordinator.TryAcquire("COM8", "firmware-flasher", out var otherPortLease) && otherPortLease is not null, "Different port COM8 should succeed");

            var waitTask = coordinator.AcquireAsync("COM7", "firmware-flasher");
            Assert(!waitTask.IsCompleted, "AcquireAsync should wait while COM7 is leased");

            firstLease.Dispose();
            firstLease.Dispose();

            using var acquiredAfterYield = waitTask.GetAwaiter().GetResult();
            Assert(acquiredAfterYield.PortName == "COM7" && acquiredAfterYield.Owner == "firmware-flasher", "Waiting flasher should acquire COM7 after yield");
            Assert(coordinator.GetCurrentOwner("COM7") == "firmware-flasher", "Owner should update to firmware-flasher");

            acquiredAfterYield.Dispose();
            otherPortLease!.Dispose();

            Assert(!coordinator.IsLeased("COM7"), "COM7 should be free after dispose");
            Assert(coordinator.GetCurrentOwner("COM7") is null, "COM7 owner should be cleared after dispose");
        });
    }
}
