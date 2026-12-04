using System.Text.RegularExpressions;

namespace AgentLauncher.Core;

public enum SerialParity
{
    None = 0,
    Odd = 1,
    Even = 2
}

public enum SerialLineDirection
{
    Rx = 0,
    Tx = 1,
    System = 2
}

public sealed class SerialPortConfig
{
    public const int MinBaudRate = 1200;
    public const int MaxBaudRate = 4000000;

    public string PortName { get; set; } = "COM1";
    public int BaudRate { get; set; } = 115200;
    public int DataBits { get; set; } = 8;
    public int StopBits { get; set; } = 1;
    public SerialParity Parity { get; set; } = SerialParity.None;
    public bool DtrEnable { get; set; }
    public bool RtsEnable { get; set; }

    public SerialPortConfig Copy() => new()
    {
        PortName = PortName,
        BaudRate = BaudRate,
        DataBits = DataBits,
        StopBits = StopBits,
        Parity = Parity,
        DtrEnable = DtrEnable,
        RtsEnable = RtsEnable
    };

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(PortName) || PortName.Any(char.IsControl))
            throw new InvalidDataException("串口名称不能为空且不能包含控制字符。");

        var match = Regex.Match(PortName, @"^COM([1-9][0-9]{0,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var portNumber) || portNumber is < 1 or > 256)
            throw new InvalidDataException("串口名称必须为 COM1 至 COM256。");

        if (BaudRate is < MinBaudRate or > MaxBaudRate)
            throw new InvalidDataException($"波特率必须在 {MinBaudRate} 至 {MaxBaudRate} 之间。");

        if (DataBits is < 5 or > 8)
            throw new InvalidDataException("数据位必须在 5 至 8 之间。");

        if (StopBits is not (1 or 2))
            throw new InvalidDataException("停止位仅支持 1 或 2。");

        if (!Enum.IsDefined(Parity))
            throw new InvalidDataException("校验位仅支持 None、Odd 或 Even。");
    }
}

public sealed record SerialLineEntry(
    DateTime TimestampUtc,
    SerialLineDirection Direction,
    string Text,
    bool IsErrorHighlight = false);
