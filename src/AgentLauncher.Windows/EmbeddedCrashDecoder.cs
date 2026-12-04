using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentLauncher.Windows;

public static partial class EmbeddedProbeAndFlasher
{
    public const int MaxCrashLogCharacters = 64 * 1024;
    private const int MaxCrashAddresses = 64;
    private static readonly string[] ArmDecoders = ["arm-none-eabi-addr2line"];
    private static readonly string[] XtensaDecoders = ["xtensa-esp-elf-addr2line", "xtensa-esp32-elf-addr2line", "xtensa-esp32s2-elf-addr2line", "xtensa-esp32s3-elf-addr2line"];
    private static readonly string[] RiscVDecoders = ["riscv32-esp-elf-addr2line"];

    [GeneratedRegex(@"\b(?:PC|LR|MEPC|RA)\s*[:=]\s*(0x[0-9a-f]{1,8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrashRegister();

    [GeneratedRegex(@"\b(0x[0-9a-f]{1,8}):(0x[0-9a-f]{1,8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrashBacktraceFrame();

    public sealed record CrashLocation(uint Address, uint LookupAddress, string? Function, string? SourceLocation)
    {
        public string DisplayAddress => $"0x{Address:X8}";
        public string State => SourceLocation is not null ? "已定位源码" : Function is not null ? "仅有函数名" : "未解析";
    }

    public sealed record EmbeddedCrashTool(string Name, string Path);

    public static IReadOnlyList<EmbeddedCrashTool> FindCrashTools(string elfPath) => FindElfTools(elfPath, DecoderNames);
    public static IReadOnlyList<EmbeddedCrashTool> FindDebugTools(string elfPath) => FindElfTools(elfPath, DebuggerNames);

    private static IReadOnlyList<EmbeddedCrashTool> FindElfTools(string elfPath, Func<ushort, string[]> names)
    {
        using var elf = OpenLinkedElf(elfPath, out var machine);
        var dirs = BuildSearchDirectories(null);
        var tools = new List<EmbeddedCrashTool>();
        foreach (var name in names(machine))
        {
            var path = FindToolExecutable(name, dirs);
            if (path is not null && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                tools.Add(new(name, path));
        }
        return tools;
    }

    public static async Task<IReadOnlyList<CrashLocation>> DecodeCrashAsync(string log, string elfPath, string toolPath, CancellationToken cancellationToken = default)
    {
        var addresses = ExtractCrashAddresses(log);
        if (addresses.Count == 0) throw new InvalidDataException("没有找到 PC、LR、MEPC、RA 或 Backtrace 中的指令地址。请粘贴故障寄存器或完整回溯。");
        using var elf = OpenLinkedElf(elfPath, out var machine);
        RequireLocalFile(toolPath, ".exe", "符号解析工具");
        if (!DecoderNames(machine).Contains(Path.GetFileNameWithoutExtension(toolPath), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("符号解析工具与 ELF 架构不匹配，请查找或选择匹配的 addr2line.exe。");
        using var toolLease = File.Open(toolPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var lookup = addresses.Select(address => machine == 40 ? address & ~1u : address).ToArray();
        var unique = lookup.Distinct().ToArray();
        var start = new ProcessStartInfo(toolPath) { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["DEBUGINFOD_URLS"] = "";
        foreach (var arg in new[] { "-a", "-f", "-C", "-e", elfPath }) start.ArgumentList.Add(arg);
        foreach (var address in unique) start.ArgumentList.Add($"0x{address:X8}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        deadline.Token.ThrowIfCancellationRequested();
        await using var tool = new ManagedToolProcess(start);
        using var stop = deadline.Token.Register(tool.RequestStop);
        var exit = await tool.Completion.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) throw new TimeoutException("符号解析工具超时，已停止。请核对 ELF 是否可读后重试。");
        if (exit != 0) throw new IOException($"addr2line 退出码 {exit}；请核对 ELF 能否读取、且工具链与芯片匹配。");
        var resolved = ReadCrashLocations(tool.StandardOutput, unique);
        return addresses.Select((address, index) => resolved[lookup[index]] with { Address = address }).ToArray();
    }

    private static List<uint> ExtractCrashAddresses(string log)
    {
        if (log.Length > MaxCrashLogCharacters) throw new InvalidDataException("日志过长；请仅保留最近一次故障及回溯（最多 64 Ki 字符）。");
        var addresses = new List<uint>();
        var seen = new HashSet<uint>();
        using var lines = new StringReader(log);
        while (lines.ReadLine() is { } line)
        {
            foreach (Match match in CrashRegister().Matches(line)) Add(match);
            var backtrace = line.IndexOf("Backtrace:", StringComparison.OrdinalIgnoreCase);
            if (backtrace >= 0)
                foreach (Match match in CrashBacktraceFrame().Matches(line, backtrace + "Backtrace:".Length)) Add(match);
        }
        return addresses;

        void Add(Match match)
        {
            var address = uint.Parse(match.Groups[1].ValueSpan[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (!seen.Add(address)) return;
            if (addresses.Count == MaxCrashAddresses) throw new InvalidDataException("地址超过 64 项；请输入一次故障的日志。");
            addresses.Add(address);
        }
    }

    private static Dictionary<uint, CrashLocation> ReadCrashLocations(string output, uint[] addresses)
    {
        using var reader = new StringReader(output);
        var locations = new Dictionary<uint, CrashLocation>(addresses.Length);
        foreach (var address in addresses)
        {
            var prefix = reader.ReadLine()?.Trim();
            var function = reader.ReadLine()?.Trim();
            var source = reader.ReadLine()?.Trim();
            if (prefix is null || !prefix.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !uint.TryParse(prefix.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var found) || found != address ||
                string.IsNullOrEmpty(function) || string.IsNullOrEmpty(source))
                throw new InvalidDataException("addr2line 输出无法与请求地址一一对应，未发布定位结果。");
            var end = source.IndexOf(" (", StringComparison.Ordinal);
            var location = end < 0 ? source : source[..end];
            var colon = location.LastIndexOf(':');
            var hasLine = !location.StartsWith("??:", StringComparison.Ordinal) && colon >= 0 &&
                int.TryParse(location.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
            locations.Add(address, new(address, address, function == "??" ? null : function, hasLine ? source : null));
        }
        if (reader.ReadLine() is not null) throw new InvalidDataException("addr2line 返回了未请求的记录，未发布定位结果。");
        return locations;
    }

    private static string[] DecoderNames(ushort machine) => machine switch
    {
        40 => ArmDecoders,
        94 => XtensaDecoders,
        243 => RiscVDecoders,
        _ => throw new InvalidDataException("ELF 架构不是支持的 ARM、Xtensa 或 RISC-V。")
    };

    private static readonly string[] ArmDebuggers = ["arm-none-eabi-gdb"];
    private static readonly string[] XtensaDebuggers = ["xtensa-esp-elf-gdb", "xtensa-esp32-elf-gdb", "xtensa-esp32s2-elf-gdb", "xtensa-esp32s3-elf-gdb"];
    private static readonly string[] RiscVDebuggers = ["riscv32-esp-elf-gdb"];

    internal static string[] DebuggerNames(ushort machine) => machine switch
    {
        40 => ArmDebuggers,
        94 => XtensaDebuggers,
        243 => RiscVDebuggers,
        _ => throw new InvalidDataException("ELF 架构不是支持的 ARM、Xtensa 或 RISC-V。")
    };

    internal static FileStream OpenLinkedElf(string path, out ushort machine)
    {
        RequireLocalFile(path, ".elf", "固件 ELF");
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> header = stackalloc byte[20];
            if (stream.Length is < 52 or > 256L * 1024 * 1024) throw new InvalidDataException("ELF 文件为空、截断或超过 256 MiB。");
            stream.ReadExactly(header);
            if (header[0] != 0x7f || !header[1..4].SequenceEqual("ELF"u8) || header[4] != 1 || header[5] != 1 || header[6] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) != 2)
                throw new InvalidDataException("请选择 32 位小端、已链接的固件 ELF，不能使用 BIN、HEX 或对象文件。");
            machine = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
            _ = DecoderNames(machine);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static void RequireLocalFile(string path, string extension, string label)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 } || path[1] != ':' ||
            !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"请选择 {label} 的本机 {extension} 文件。");
        if (!File.Exists(path)) throw new FileNotFoundException($"{label}不存在，请重新选择。", path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException($"{label}不能是链接文件。");
    }
}
