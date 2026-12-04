using System.Security.Cryptography;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class EmbeddedProbeAndFlasher
{
    public sealed class EmbeddedFlashPlan
    {
        internal EmbeddedFlashProfile Profile { get; }
        internal FlashInput Firmware { get; }
        internal FlashInput Tool { get; }
        internal FlashInput? Adapter { get; }
        internal IReadOnlyList<string> Arguments { get; }
        internal bool IsEspSerialTool => Path.GetFileNameWithoutExtension(Tool.Path).Equals("esptool", StringComparison.OrdinalIgnoreCase);

        public string FirmwarePath => Firmware.Path;
        public long FirmwareBytes => Firmware.Length;
        public string FirmwareSha256 => Firmware.Digest;
        public string ToolPath => Tool.Path;
        public string ChipModel => Profile.ChipModel;
        public EmbeddedInterface Interface => Profile.Interface;
        public string BaseAddress => Profile.BaseAddress;
        public int BaudRate => Profile.BaudRate;
        public bool ResetAfterFlash => Profile.ResetAfterFlash;
        public string? SerialPort { get; }
        public string CommandLine { get; }
        public string VerificationSummary { get; }

        internal EmbeddedFlashPlan(EmbeddedFlashProfile profile, FlashInput tool, FlashInput firmware,
            FlashInput? adapter, string? serialPort, IReadOnlyList<string> arguments)
        {
            Profile = profile;
            Tool = tool;
            Firmware = firmware;
            Adapter = adapter;
            SerialPort = serialPort;
            Arguments = arguments;
            CommandLine = string.Join(" ", new[] { tool.Path }.Concat(arguments).Select(ProtectedProcess.Quote));
            if (profile.ResetAfterFlash && Path.GetFileNameWithoutExtension(tool.Path).Equals("probe-rs", StringComparison.OrdinalIgnoreCase))
                CommandLine += "\n" + string.Join(" ", new[] { tool.Path }.Concat(ProbeResetArguments(profile)).Select(ProtectedProcess.Quote));
            VerificationSummary = IsEspSerialTool ? "读取工具的哈希校验结果；无报告不等于校验通过。" : "下载命令包含写后校验；以工具的退出结果为准。";
        }
    }

    internal sealed record FlashInput(string Path, string Label, long Length, string Digest)
    {
        internal static async Task<FlashInput> ReadAsync(string path, string label, long maximumBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = Open(path, label);
            var length = stream.Length;
            if (length == 0 || length > maximumBytes)
                throw new InvalidDataException($"{label}为空或超过 {maximumBytes / (1024 * 1024)} MiB。请选择有效文件。");
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return new(path, label, length, Convert.ToHexString(hash));
        }

        internal async Task<FileStream> OpenVerifiedAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = Open(Path, Label);
            try
            {
                if (stream.Length != Length || Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)) != Digest)
                    throw new InvalidDataException($"{Label}在预检后已变化，未启动烧录。请重新预览。");
                return stream;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static FileStream Open(string path, string label)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"{label}不能是链接文件。请选择实际文件。");
                return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (FileNotFoundException) { throw new FileNotFoundException($"{label}不存在，请重新选择。", path); }
            catch (DirectoryNotFoundException) { throw new FileNotFoundException($"{label}所在目录不存在，请重新选择。", path); }
        }
    }
}
