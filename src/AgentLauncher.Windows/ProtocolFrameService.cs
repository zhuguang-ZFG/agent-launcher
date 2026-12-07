using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ProtocolFrameService
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static ushort ComputeCrc16Modbus(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                if ((crc & 0x0001) != 0)
                    crc = (ushort)((crc >> 1) ^ 0xA001);
                else
                    crc >>= 1;
            }
        }

        return crc;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    public static HexFrameParseResult ParseHexFrame(
        string hexInput,
        FrameEndianness endianness = FrameEndianness.BigEndian,
        bool checkTrailingModbusCrc = false)
    {
        ArgumentNullException.ThrowIfNull(hexInput);
        if (!Enum.IsDefined(endianness))
            throw new ArgumentOutOfRangeException(nameof(endianness), endianness, "不支持的字节序。");

        var bytes = ParseHexBytes(hexInput);

        var uint16Count = bytes.Length / 2;
        var uint16Values = new ushort[uint16Count];
        for (var i = 0; i < uint16Count; i++)
        {
            var slice = bytes.AsSpan(i * 2, 2);
            uint16Values[i] = endianness == FrameEndianness.BigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(slice)
                : BinaryPrimitives.ReadUInt16LittleEndian(slice);
        }

        var uint32Count = bytes.Length / 4;
        var uint32Values = new uint[uint32Count];
        for (var i = 0; i < uint32Count; i++)
        {
            var slice = bytes.AsSpan(i * 4, 4);
            uint32Values[i] = endianness == FrameEndianness.BigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(slice)
                : BinaryPrimitives.ReadUInt32LittleEndian(slice);
        }

        var crc16 = ComputeCrc16Modbus(bytes);
        var crc32 = ComputeCrc32(bytes);

        bool? modbusCrcValid = null;
        if (checkTrailingModbusCrc && bytes.Length >= 3)
        {
            var expectedCrc = ComputeCrc16Modbus(bytes.AsSpan(0, bytes.Length - 2));
            var trailingCrc = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(bytes.Length - 2, 2));
            modbusCrcValid = expectedCrc == trailingCrc;
        }

        return new HexFrameParseResult(
            bytes,
            uint16Values,
            uint32Values,
            crc16,
            crc32,
            modbusCrcValid);
    }

    private static byte[] ParseHexBytes(string hexInput)
    {
        var sb = new StringBuilder(hexInput.Length);
        var tokens = hexInput.Split([' ', '\t', '\r', '\n', '-'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawToken in tokens)
        {
            var token = rawToken;
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                token = token[2..];

            if (token.Length == 0)
                continue;

            foreach (var ch in token)
            {
                if (!char.IsAsciiHexDigit(ch))
                    throw new ArgumentException($"包含无效的十六进制字符：'{ch}'。", nameof(hexInput));

                sb.Append(ch);
            }
        }

        if (sb.Length == 0)
            throw new ArgumentException("十六进制帧输入不能为空。", nameof(hexInput));

        if ((sb.Length & 1) != 0)
            throw new ArgumentException("十六进制帧字符长度必须为偶数。", nameof(hexInput));

        return Convert.FromHexString(sb.ToString());
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }
}

public sealed class SerialPortLeaseCoordinator
{
    private sealed class PortSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? CurrentOwner { get; set; }
    }

    public static SerialPortLeaseCoordinator Shared { get; } = new();

    private readonly ConcurrentDictionary<string, PortSlot> _slots = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAcquire(string portName, string owner, out SerialPortLease? lease)
    {
        var normalizedPort = NormalizeComPortName(portName);
        var normalizedOwner = ValidateOwner(owner);

        var slot = _slots.GetOrAdd(normalizedPort, static _ => new PortSlot());
        if (!slot.Gate.Wait(0))
        {
            lease = null;
            return false;
        }

        slot.CurrentOwner = normalizedOwner;
        lease = new SerialPortLease(normalizedPort, normalizedOwner, () => ReleaseSlot(slot));
        return true;
    }

    public async Task<SerialPortLease> AcquireAsync(string portName, string owner, CancellationToken ct = default)
    {
        var normalizedPort = NormalizeComPortName(portName);
        var normalizedOwner = ValidateOwner(owner);

        var slot = _slots.GetOrAdd(normalizedPort, static _ => new PortSlot());
        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);

        slot.CurrentOwner = normalizedOwner;
        return new SerialPortLease(normalizedPort, normalizedOwner, () => ReleaseSlot(slot));
    }

    public bool IsLeased(string portName)
    {
        var normalizedPort = NormalizeComPortName(portName);
        return _slots.TryGetValue(normalizedPort, out var slot) && slot.Gate.CurrentCount == 0;
    }

    public string? GetCurrentOwner(string portName)
    {
        var normalizedPort = NormalizeComPortName(portName);
        return _slots.TryGetValue(normalizedPort, out var slot) ? slot.CurrentOwner : null;
    }

    private static string NormalizeComPortName(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
            throw new ArgumentException("串口号不能为空，例如 COM3。", nameof(portName));
        var trimmed = portName.Trim();
        if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal)) trimmed = trimmed[4..];
        if (!trimmed.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || trimmed.Length is < 4 or > 7 ||
            !trimmed[3..].All(char.IsAsciiDigit))
            throw new ArgumentException($"无效串口号：{portName}；仅支持 COM 加数字。", nameof(portName));
        return "COM" + trimmed[3..];
    }

    private static string ValidateOwner(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("串口租约持有者标识不能为空。", nameof(owner));

        return owner.Trim();
    }

    private static void ReleaseSlot(PortSlot slot)
    {
        slot.CurrentOwner = null;
        slot.Gate.Release();
    }
}

public sealed class SerialPortLease : IDisposable
{
    private readonly Action _releaseAction;
    private int _disposed;

    internal SerialPortLease(string portName, string owner, Action releaseAction)
    {
        PortName = portName;
        Owner = owner;
        AcquiredAtUtc = DateTime.UtcNow;
        _releaseAction = releaseAction;
    }

    public string PortName { get; }
    public string Owner { get; }
    public DateTime AcquiredAtUtc { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _releaseAction();
    }
}
