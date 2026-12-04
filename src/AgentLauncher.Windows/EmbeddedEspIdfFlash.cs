using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record EspIdfFlashOptions(string Mode, string Size, string Frequency, bool ResetBefore, bool UseStub);

public static partial class EmbeddedProbeAndFlasher
{
    private const string EspIdfManifestName = "flasher_args.json";
    private const long EspIdfMaxFlashBytes = 128L * 1024 * 1024;
    private const long EspIdfSectorBytes = 4096;
    private static readonly char[] InvalidImageNameCharacters = Path.GetInvalidFileNameChars();

    public static bool IsEspIdfManifestPath(string? path) =>
        string.Equals(Path.GetFileName(path), EspIdfManifestName, StringComparison.OrdinalIgnoreCase);

    internal static (string Chip, string Port) ValidateEspIdfSetup(EmbeddedFlashProfile profile, string toolPath, string? serialPort)
    {
        if (profile.Family != EmbeddedTargetFamily.Esp32 || profile.Interface is not (EmbeddedInterface.Uart or EmbeddedInterface.UsbCdc))
            throw new InvalidDataException("ESP-IDF 清单需要 ESP32 家族和 UART 或 USB 接口。请核对板卡设置。");
        ValidateSafePath(profile.FirmwarePath, "ESP-IDF 清单路径", requireExtension: false);
        ValidateSafePath(toolPath, "烧录工具路径", requireExtension: false);
        if (!Path.IsPathFullyQualified(profile.FirmwarePath) || profile.FirmwarePath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("请选择本机构建目录中 flasher_args.json 的完整路径。");
        if (!Path.IsPathFullyQualified(toolPath) || toolPath.StartsWith(@"\\", StringComparison.Ordinal) || !Path.GetFileName(toolPath).Equals("esptool.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ESP-IDF 清单需要本机已安装的 esptool.exe，请选择它的完整路径。");
        return (NormalizeEspChip(profile.ChipModel), Win32SerialSession.ValidateComPortName(serialPort ?? ""));
    }

    private static async Task<EmbeddedFlashPlan> PrepareEspIdfFlashAsync(EmbeddedFlashProfile profile, string toolPath,
        string? serialPort, CancellationToken ct)
    {
        var (chip, port) = ValidateEspIdfSetup(profile, toolPath, serialPort);
        var path = Path.GetFullPath(profile.FirmwarePath);
        ct.ThrowIfCancellationRequested();
        await using var stream = FlashInput.Open(path, "ESP-IDF 清单", checkAncestors: true);
        if (stream.Length is < 1 or > 1024 * 1024)
            throw new InvalidDataException("ESP-IDF 清单为空或超过 1 MiB。");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var manifest = new FlashInput(path, "ESP-IDF 清单", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), true);
        using var document = ParseManifest(bytes);
        var root = ReadObject(document.RootElement, "ESP-IDF 清单");
        var extra = ReadObject(GetField(root, "extra_esptool_args"), "extra_esptool_args");
        if (!string.Equals(GetText(extra, "chip"), chip, StringComparison.Ordinal))
            throw new InvalidDataException($"清单芯片与所选型号「{profile.ChipModel}」不符。请核对板卡与构建产物。");
        var before = GetText(extra, "before").Replace('-', '_');
        var after = GetText(extra, "after").Replace('-', '_');
        var useStub = GetField(extra, "stub").ValueKind;
        if (extra.Count != 4 || before is not ("default_reset" or "no_reset") || after is not ("hard_reset" or "no_reset")
            || useStub is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("清单包含不支持的复位、stub 或额外 esptool 参数。");
        profile.ResetAfterFlash = after == "hard_reset";

        var (mode, size, frequency, flashBytes) = ReadFlashSettings(root);
        var fileMap = ReadObject(GetField(root, "flash_files"), "flash_files");
        if (fileMap.Count is < 1 or > 64) throw new InvalidDataException("清单须包含 1 至 64 个 BIN 镜像。");
        var files = new SortedDictionary<uint, string>();
        foreach (var (offset, file) in fileMap)
            if (!files.TryAdd(ReadOffset(offset), GetText(file, "flash_files")))
                throw new InvalidDataException($"清单的写入地址重复：{offset}。");
        ValidateImageEntries(root, files);

        var arguments = new List<string>(18 + 2 * files.Count)
        {
            "--chip", chip, "--port", port, "--baud", profile.BaudRate.ToString(CultureInfo.InvariantCulture),
            "--before", before, "--after", after
        };
        if (useStub == JsonValueKind.False) arguments.Add("--no-stub");
        // These verified v4 spellings are also accepted by esptool v5.
        arguments.AddRange(["write_flash", "--flash_mode", mode, "--flash_size", size, "--flash_freq", frequency]);

        var directory = Path.GetDirectoryName(path)!;
        var images = new EmbeddedFlashImage[files.Count];
        var index = 0;
        long previousEraseEnd = 0;
        foreach (var (offset, relativePath) in files)
        {
            var imagePath = ResolveIdfImagePath(directory, relativePath);
            var image = await FlashInput.ReadAsync(imagePath, $"镜像 0x{offset:X}「{relativePath}」", EspIdfMaxFlashBytes, ct, checkAncestors: true).ConfigureAwait(false);
            var end = offset + image.Length;
            if (offset / EspIdfSectorBytes * EspIdfSectorBytes < previousEraseEnd || end > flashBytes)
                throw new InvalidDataException($"镜像「{relativePath}」在 0x{offset:X} 的擦除区域重叠或超出清单 Flash 容量。");
            previousEraseEnd = (end + EspIdfSectorBytes - 1) / EspIdfSectorBytes * EspIdfSectorBytes;
            images[index++] = new(offset, image);
            arguments.Add($"0x{offset:X}");
            arguments.Add(image.Path);
        }

        var tool = await FlashInput.ReadAsync(toolPath, "烧录工具", 256L * 1024 * 1024, ct).ConfigureAwait(false);
        var plan = new EmbeddedFlashPlan(profile, tool, manifest, null, port, arguments, images,
            new EspIdfFlashOptions(mode, size, frequency, before == "default_reset", useStub == JsonValueKind.True));
        if (plan.CommandLine.Length >= 32767) throw new InvalidDataException("清单的烧录命令超出 Windows 长度限制，请缩短构建目录路径。");
        return plan;
    }

    private static JsonDocument ParseManifest(byte[] bytes)
    {
        try
        {
            var bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            return JsonDocument.Parse(bytes.AsMemory(bom), new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException ex) { throw new InvalidDataException("ESP-IDF 清单不是有效 JSON，请使用构建生成的 flasher_args.json。", ex); }
    }

    private static (string Mode, string Size, string Frequency, long Bytes) ReadFlashSettings(Dictionary<string, JsonElement> root)
    {
        var settings = ReadObject(GetField(root, "flash_settings"), "flash_settings");
        var mode = GetText(settings, "flash_mode");
        var size = GetText(settings, "flash_size");
        var frequency = GetText(settings, "flash_freq");
        var bytes = size switch
        {
            "256KB" => 256L * 1024, "512KB" => 512L * 1024, "1MB" => 1L << 20,
            "2MB" or "2MB-c1" => 2L << 20, "4MB" or "4MB-c1" => 4L << 20,
            "8MB" => 8L << 20, "16MB" => 16L << 20, "32MB" => 32L << 20, "64MB" => 64L << 20,
            "128MB" or "keep" or "detect" => EspIdfMaxFlashBytes, _ => 0
        };
        var args = GetField(root, "write_flash_args");
        if (settings.Count != 3 || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() != 6 || bytes == 0
            || mode is not ("keep" or "qio" or "qout" or "dio" or "dout")
            || frequency is not ("keep" or "80m" or "60m" or "48m" or "40m" or "30m" or "26m" or "24m" or "20m" or "16m" or "15m" or "12m"))
            throw new InvalidDataException("清单必须明确且只包含支持的 Flash 模式、容量和频率。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.GetArrayLength(); i += 2)
        {
            var option = GetText(args[i], "write_flash_args");
            var field = option switch
            {
                "--flash-mode" or "--flash_mode" => "flash_mode",
                "--flash-size" or "--flash_size" => "flash_size",
                "--flash-freq" or "--flash_freq" => "flash_freq",
                _ => throw new InvalidDataException("清单包含未支持的写入选项；不会转发额外参数。")
            };
            if (!seen.Add(field) || GetText(args[i + 1], "write_flash_args") != GetText(settings, field))
                throw new InvalidDataException("清单的 write_flash_args 与 flash_settings 不一致。");
        }
        return (mode, size, frequency, bytes);
    }

    private static void ValidateImageEntries(Dictionary<string, JsonElement> root, SortedDictionary<uint, string> files)
    {
        var seen = new HashSet<uint>();
        foreach (var (name, value) in root)
        {
            if (name is "flash_files" or "flash_settings" or "write_flash_args" or "extra_esptool_args") continue;
            var entry = ReadObject(value, "镜像条目");
            var offset = ReadOffset(GetText(entry, "offset"));
            var encrypted = GetField(entry, "encrypted");
            if (encrypted.ValueKind != JsonValueKind.False && !(encrypted.ValueKind == JsonValueKind.String && encrypted.GetString() == "false"))
                throw new InvalidDataException("不支持烧录要求加密的 ESP-IDF 镜像；请使用项目工具链执行相应流程。");
            if (entry.Count != 3 || !files.TryGetValue(offset, out var file) || file != GetText(entry, "file") || !seen.Add(offset))
                throw new InvalidDataException("镜像条目与 flash_files 的地址或文件不一致。");
        }
        if (seen.Count != files.Count) throw new InvalidDataException("清单缺少镜像的地址、文件或加密声明。");
    }

    private static string ResolveIdfImagePath(string directory, string relativePath)
    {
        if (relativePath.Length > 512 || Path.IsPathRooted(relativePath) || !Path.GetExtension(relativePath).Equals(".bin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ESP-IDF 镜像必须是构建目录内的相对 BIN 路径。");
        foreach (var part in relativePath.Split(['/', '\\']))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(InvalidImageNameCharacters) >= 0)
                throw new InvalidDataException("清单的镜像路径含遍历片段或非法文件名。");
            var stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'))
                throw new InvalidDataException("清单的镜像路径包含 Windows 设备名。");
        }
        var full = Path.GetFullPath(relativePath, directory);
        ValidateSafePath(full, "ESP-IDF 镜像路径", requireExtension: false);
        return full;
    }

    private static uint ReadOffset(string text)
    {
        if (text.Length is < 3 or > 10 || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || !uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException("清单写入地址须为 32 位十六进制偏移（例如 0x10000）。");
        return value;
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"清单的 {name} 必须是对象。");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!fields.TryAdd(property.Name, property.Value)) throw new InvalidDataException($"清单的 {name} 包含重复字段。");
        return fields;
    }

    private static JsonElement GetField(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) ? value : throw new InvalidDataException($"清单缺少 {name}。");

    private static string GetText(Dictionary<string, JsonElement> fields, string name) => GetText(GetField(fields, name), name);

    private static string GetText(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : throw new InvalidDataException($"清单的 {name} 必须是非空文本。");

    private sealed class EspIdfVerification(IReadOnlyList<EmbeddedFlashImage> images)
    {
        private const string WriteAddressMarker = " at 0x";
        private readonly HashSet<uint> remaining = new(images.Select(image => image.Address));
        private readonly char[] line = new char[1024];
        private int length;
        private bool overflow;
        private uint? pending;

        internal void Append(string chunk)
        {
            foreach (var c in chunk)
            {
                if (c is '\r' or '\n') FinishLine();
                else if (length == line.Length) overflow = true;
                else line[length++] = c;
            }
        }

        internal bool AllVerified()
        {
            FinishLine();
            return remaining.Count == 0;
        }

        private void FinishLine()
        {
            if (overflow) pending = null;
            else if (length != 0) Observe(line.AsSpan(0, length).Trim());
            length = 0;
            overflow = false;
        }

        private void Observe(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty || text.SequenceEqual("Verifying written data...")) return;
            if (text.SequenceEqual("Hash of data verified.") && pending is uint confirmed) remaining.Remove(confirmed);
            pending = null;
            if (!text.StartsWith("Wrote ", StringComparison.Ordinal)) return;
            var start = text.IndexOf(WriteAddressMarker, StringComparison.Ordinal);
            if (start < 0) return;
            var suffix = text[(start + WriteAddressMarker.Length)..];
            var end = suffix.IndexOf(' ');
            if (end > 0 && uint.TryParse(suffix[..end], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var address))
                pending = address;
        }
    }
}
