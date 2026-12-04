namespace AgentLauncher.Core;

public enum EmbeddedTargetFamily
{
    Stm32,
    Esp32
}

public enum EmbeddedInterface
{
    Swd,
    Jtag,
    Uart,
    UsbCdc
}

public sealed class EmbeddedFlashProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public EmbeddedTargetFamily Family { get; set; } = EmbeddedTargetFamily.Stm32;
    public string ChipModel { get; set; } = "";
    public EmbeddedInterface Interface { get; set; } = EmbeddedInterface.Swd;
    public string FirmwarePath { get; set; } = "";
    public string BaseAddress { get; set; } = "0x08000000";
    public int BaudRate { get; set; } = 460800;
    public bool ResetAfterFlash { get; set; } = true;
    public string OpenOcdInterfaceConfig { get; set; } = "interface/stlink.cfg";

    public EmbeddedFlashProfile Copy() => (EmbeddedFlashProfile)MemberwiseClone();

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("烧录配置标识无效。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl))
            throw new InvalidDataException("配置名称无效或包含非法控制字符。");
        if (!Enum.IsDefined(Family) || !Enum.IsDefined(Interface))
            throw new InvalidDataException("目标芯片家族或调试接口类型不受支持。");
        if (!IsValidChipModel(ChipModel))
            throw new InvalidDataException("芯片型号格式无效（仅允许字母、数字、下划线和连字符）。");
        if (FirmwarePath is null || FirmwarePath.Length > 512 || FirmwarePath.Any(char.IsControl))
            throw new InvalidDataException("固件路径长度或格式无效。");
        if (!IsValidHexAddress(BaseAddress))
            throw new InvalidDataException("烧录基地址必须为有效的十六进制地址（例如 0x08000000）。");
        if (BaudRate is < 1200 or > 4_000_000)
            throw new InvalidDataException("串口波特率必须在 1200 至 4000000 之间。");
        if (string.IsNullOrWhiteSpace(OpenOcdInterfaceConfig) || OpenOcdInterfaceConfig.Length > 512 || OpenOcdInterfaceConfig.Any(char.IsControl)
            || !OpenOcdInterfaceConfig.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("OpenOCD 适配器配置必须是 .cfg 文件或其搜索路径中的配置名。");
    }

    public static bool IsValidHexAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var span = value.AsSpan().Trim();
        if (span.Length < 3 || span.Length > 18)
            return false;
        if (span[0] != '0' || (span[1] != 'x' && span[1] != 'X'))
            return false;
        for (var i = 2; i < span.Length; i++)
        {
            if (!Uri.IsHexDigit(span[i]))
                return false;
        }
        return true;
    }

    private static bool IsValidChipModel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64)
            return false;
        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                return false;
        }
        return true;
    }
}

public sealed record EmbeddedProbeInfo(string ToolName, string ExecutablePath, string Version, bool Available);

public sealed record SerialPortDescriptor(string PortName, string DeviceHint);
