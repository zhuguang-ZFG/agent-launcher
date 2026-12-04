namespace AgentLauncher.Core;

public enum FrameEndianness
{
    BigEndian = 0,
    LittleEndian = 1
}

public sealed record HexFrameParseResult(
    byte[] Bytes,
    IReadOnlyList<ushort> UInt16Values,
    IReadOnlyList<uint> UInt32Values,
    ushort Crc16Modbus,
    uint Crc32,
    bool? ModbusCrcValid);
