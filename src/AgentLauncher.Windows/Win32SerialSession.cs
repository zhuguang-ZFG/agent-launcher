using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AgentLauncher.Core;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

public sealed class Win32SerialSession : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;

    private const uint SetRts = 3;
    private const uint ClrRts = 4;
    private const uint SetDtr = 5;
    private const uint ClrDtr = 6;
    private const uint PurgeTxAbort = 0x0001;
    private const uint PurgeRxAbort = 0x0002;
    private const uint PurgeTxClear = 0x0004;
    private const uint PurgeRxClear = 0x0008;

    public const int MaxSendBytes = 4096;
    private const int MaxBufferedLines = 500;

    private static readonly string[] CrashMarkers =
    [
        "guru meditation",
        "backtrace:",
        "panic",
        "hardfault",
        "busfault",
        "memmanage",
        "usagefault",
        "assert failed",
        "watchdog",
        "wdt",
        "stack smashing",
        "fatal",
        "exception",
        "error:"
    ];

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _bufferLock = new(1, 1);
    private readonly List<SerialLineEntry> _recentLines = [];
    private SafeFileHandle? _handle;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private bool _disposed;

    public Win32SerialSession(SerialPortConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        Config = config.Copy();
        Config.PortName = ValidateComPortName(Config.PortName);
    }

    public SerialPortConfig Config { get; }
    public bool IsOpen => !_disposed && _handle is { IsInvalid: false, IsClosed: false };

    public event Action<SerialLineEntry>? LineReceived;

    public static uint SelectRestoreFunction(bool enabled, uint whenEnabled, uint whenDisabled) =>
        enabled ? whenEnabled : whenDisabled;

    public static string ValidateComPortName(string portName)
    {
        if (string.IsNullOrEmpty(portName) || portName.Any(char.IsControl) || portName.Any(char.IsWhiteSpace))
            throw new ArgumentException("串口名称格式无效。", nameof(portName));

        var match = Regex.Match(portName, @"^COM([1-9][0-9]{0,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var number) || number is < 1 or > 256)
            throw new ArgumentException("串口名称必须为 COM1 至 COM256。", nameof(portName));

        return $"COM{number}";
    }

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsOpen) throw new InvalidOperationException("串口会话已经打开。");
        Config.Validate();

        var portName = ValidateComPortName(Config.PortName);
        var devicePath = $@"\\.\{portName}";
        var handle = CreateFileW(devicePath, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, FileAttributeNormal, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"无法打开串口 {portName}：{new Win32Exception(err).Message}");
        }

        try
        {
            ConfigureDcbAndTimeouts(handle, Config);
            PurgeComm(handle, PurgeTxAbort | PurgeRxAbort | PurgeTxClear | PurgeRxClear);
            _handle = handle;
            _readCts = new CancellationTokenSource();
            var ct = _readCts.Token;
            _readTask = Task.Run(() => ReadLoopAsync(ct), ct);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public async Task PulseResetAsync(int pulseMilliseconds = 100, CancellationToken ct = default)
    {
        EnsureOpen();
        var duration = Math.Clamp(pulseMilliseconds, 10, 2000);
        var handle = _handle!;

        if (!EscapeCommFunction(handle, ClrDtr) || !EscapeCommFunction(handle, ClrRts))
            throw new IOException($"无法拉低串口控制线：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        await Task.Delay(duration, ct).ConfigureAwait(false);
        EnsureOpen();

        var dtrFunc = SelectRestoreFunction(Config.DtrEnable, SetDtr, ClrDtr);
        var rtsFunc = SelectRestoreFunction(Config.RtsEnable, SetRts, ClrRts);
        if (!EscapeCommFunction(handle, dtrFunc) || !EscapeCommFunction(handle, rtsFunc))
            throw new IOException($"无法恢复串口控制线：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        EmitLine(new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.System, $"[已触发 DTR/RTS 复位脉冲 ({duration} ms)]"));
    }

    public async Task SendTextAsync(string text, bool appendNewLine = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        var payloadText = appendNewLine && !text.EndsWith('\n') ? text + "\r\n" : text;
        var bytes = Encoding.UTF8.GetBytes(payloadText);
        if (bytes.Length > MaxSendBytes)
            throw new InvalidDataException($"串口单次发送不能超过 {MaxSendBytes} 字节。");
        EnsureOpen();

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            var handle = _handle!;
            var offset = 0;
            while (offset < bytes.Length)
            {
                ct.ThrowIfCancellationRequested();
                var chunkLen = (uint)(bytes.Length - offset);
                var ptr = Marshal.AllocHGlobal((int)chunkLen);
                try
                {
                    Marshal.Copy(bytes, offset, ptr, (int)chunkLen);
                    if (!WriteFile(handle, ptr, chunkLen, out var written, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        throw new IOException($"串口写入失败：{new Win32Exception(err).Message}");
                    }
                    if (written == 0)
                        throw new IOException("串口写入超时，未发送任何字节。");
                    offset += (int)written;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }

        EmitLine(new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Tx, text.TrimEnd('\r', '\n')));
    }

    public IReadOnlyList<SerialLineEntry> ExtractRecentCrashLines(int maxLines = 20)
    {
        _bufferLock.Wait();
        try
        {
            return ExtractRecentCrashLines(_recentLines, maxLines);
        }
        finally
        {
            _bufferLock.Release();
        }
    }

    public IReadOnlyList<SerialLineEntry> SnapshotRecentLines()
    {
        _bufferLock.Wait();
        try { return _recentLines.ToArray(); }
        finally { _bufferLock.Release(); }
    }

    public static IReadOnlyList<SerialLineEntry> ExtractRecentCrashLines(IEnumerable<SerialLineEntry> lines, int maxLines = 20)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (maxLines <= 0) return [];

        var matches = lines
            .Where(entry => entry.IsErrorHighlight || IsCrashOrErrorLine(entry.Text))
            .ToList();

        return matches.Count <= maxLines ? matches : matches.GetRange(matches.Count - maxLines, maxLines);
    }

    public static bool IsCrashOrErrorLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lower = text.ToLowerInvariant();
        foreach (var marker in CrashMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        const int bufferSize = 4096;
        var unmanaged = Marshal.AllocHGlobal(bufferSize);
        var managed = new byte[bufferSize];
        var charBuffer = new char[bufferSize];
        var decoder = Encoding.UTF8.GetDecoder();
        var lineBuilder = new StringBuilder();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var handle = _handle;
                if (handle is null || handle.IsInvalid || handle.IsClosed) break;

                if (!ReadFile(handle, unmanaged, bufferSize, out var bytesRead, IntPtr.Zero))
                {
                    if (ct.IsCancellationRequested) break;
                    var err = Marshal.GetLastWin32Error();
                    EmitLine(new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.System, $"[串口读取中断：{new Win32Exception(err).Message}]", true));
                    break;
                }

                if (bytesRead == 0) continue;

                Marshal.Copy(unmanaged, managed, 0, (int)bytesRead);
                var charCount = decoder.GetChars(managed, 0, (int)bytesRead, charBuffer, 0, flush: false);
                for (var i = 0; i < charCount; i++)
                {
                    var ch = charBuffer[i];
                    if (ch == '\n')
                    {
                        var line = lineBuilder.ToString().TrimEnd('\r');
                        lineBuilder.Clear();
                        EmitLine(new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.Rx, line, IsCrashOrErrorLine(line)));
                    }
                    else if (lineBuilder.Length < 16384)
                    {
                        lineBuilder.Append(ch);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested)
                EmitLine(new SerialLineEntry(DateTime.UtcNow, SerialLineDirection.System, $"[串口读取异常：{ex.Message}]", true));
        }
        finally
        {
            Marshal.FreeHGlobal(unmanaged);
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    private void EmitLine(SerialLineEntry entry)
    {
        _bufferLock.Wait();
        try
        {
            _recentLines.Add(entry);
            if (_recentLines.Count > MaxBufferedLines)
                _recentLines.RemoveRange(0, _recentLines.Count - MaxBufferedLines);
        }
        finally
        {
            _bufferLock.Release();
        }

        LineReceived?.Invoke(entry);
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsOpen) throw new InvalidOperationException("串口尚未打开。");
    }

    private static void ConfigureDcbAndTimeouts(SafeFileHandle handle, SerialPortConfig config)
    {
        var dcb = new Dcb { DcbLength = (uint)Marshal.SizeOf<Dcb>() };
        if (!GetCommState(handle, ref dcb))
            throw new IOException($"读取串口参数失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        dcb.BaudRate = (uint)config.BaudRate;
        dcb.ByteSize = (byte)config.DataBits;
        dcb.Parity = (byte)config.Parity;
        dcb.StopBits = config.StopBits == 2 ? (byte)2 : (byte)0;

        uint flags = 0x00000001; // fBinary = 1
        if (config.Parity != SerialParity.None) flags |= 0x00000002; // fParity = 1
        if (config.DtrEnable) flags |= 0x00000010; // fDtrControl = DTR_CONTROL_ENABLE (1 << 4)
        if (config.RtsEnable) flags |= 0x00001000; // fRtsControl = RTS_CONTROL_ENABLE (1 << 12)
        dcb.Flags = flags;

        if (!SetCommState(handle, ref dcb))
            throw new IOException($"设置串口参数失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        var timeouts = new CommTimeouts
        {
            ReadIntervalTimeout = 50,
            ReadTotalTimeoutMultiplier = 0,
            ReadTotalTimeoutConstant = 100,
            WriteTotalTimeoutMultiplier = 0,
            WriteTotalTimeoutConstant = 1000
        };
        if (!SetCommTimeouts(handle, ref timeouts))
            throw new IOException($"设置串口超时失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _readCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _handle?.Dispose(); } catch (ObjectDisposedException) { }
        try { _readTask?.Wait(TimeSpan.FromMilliseconds(500)); } catch (Exception ex) when (ex is not OutOfMemoryException) { }

        _readCts?.Dispose();
        _writeLock.Dispose();
        _bufferLock.Dispose();
        _handle = null;
        _readCts = null;
        _readTask = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DcbLength;
        public uint BaudRate;
        public uint Flags;
        public ushort Reserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommState(SafeFileHandle file, ref Dcb dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommState(SafeFileHandle file, ref Dcb dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommTimeouts(SafeFileHandle file, ref CommTimeouts timeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EscapeCommFunction(SafeFileHandle file, uint func);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PurgeComm(SafeFileHandle file, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, uint numberOfBytesToRead, out uint numberOfBytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle file, IntPtr buffer, uint numberOfBytesToWrite, out uint numberOfBytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
