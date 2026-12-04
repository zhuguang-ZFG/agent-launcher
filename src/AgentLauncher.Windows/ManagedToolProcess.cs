using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

// A tool invocation owns its descendants. The Job closes if the launcher crashes.
public sealed class ManagedToolProcess : IAsyncDisposable
{
    public const int MaxLogCharacters = 128 * 1024;
    private readonly Job job;
    private readonly StringBuilder stdout = new();
    private readonly StringBuilder stderr = new();
    private readonly StreamReader outputReader;
    private readonly StreamReader errorReader;
    private readonly StreamWriter? inputWriter;
    public Process Process { get; }
    public Task<int> Completion { get; }
    public string Output => stdout.ToString() + stderr;
    internal string StandardOutput => stdout.ToString();

    public ManagedToolProcess(ProcessStartInfo start, Action<string>? onOutput = null)
        : this(start, onOutput, onStandardOutput: null) { }

    internal ManagedToolProcess(ProcessStartInfo start, Action<string>? onOutput, Action<string>? onStandardOutput)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        job = new Job(@"Local\AgentLauncher-tool-" + Guid.NewGuid().ToString("N"));
        var limits = new Native.ExtendedLimits { Basic = new Native.BasicLimits { Flags = 0x2000 } };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<Native.ExtendedLimits>());
        try
        {
            Marshal.StructureToPtr(limits, memory, false);
            Native.Check(Native.SetInformationJobObject(job.Handle, 9, memory, (uint)Marshal.SizeOf<Native.ExtendedLimits>()));
            (Process, outputReader, errorReader, inputWriter) = StartInsideJob(start, job);
            Completion = MonitorAsync(onOutput, onStandardOutput);
        }
        catch { job.Dispose(); throw; }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static (Process Process, StreamReader Output, StreamReader Error, StreamWriter? Input) StartInsideJob(ProcessStartInfo start, Job job)
    {
        if (!Path.IsPathFullyQualified(start.FileName) || start.Arguments.Length != 0)
            throw new ArgumentException("工具必须使用完整可执行文件路径及结构化参数。");
        var security = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), InheritHandle = 1 };
        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero, errRead = IntPtr.Zero, errWrite = IntPtr.Zero, inRead = IntPtr.Zero, inWrite = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero, jobs = IntPtr.Zero, handles = IntPtr.Zero, environment = IntPtr.Zero;
        var initialized = false; var success = false; Native.ProcessInfo info = default;
        StreamReader? output = null, error = null; Process? process = null;
        StreamWriter? input = null;
        static void Close(ref IntPtr handle) { if (handle != IntPtr.Zero) { Native.CloseHandle(handle); handle = IntPtr.Zero; } }
        try
        {
            Native.Check(Native.CreatePipe(out outRead, out outWrite, ref security, 0));
            Native.Check(Native.CreatePipe(out errRead, out errWrite, ref security, 0));
            Native.Check(Native.CreatePipe(out inRead, out inWrite, ref security, 0));
            Native.Check(Native.SetHandleInformation(outRead, 1, 0)); Native.Check(Native.SetHandleInformation(errRead, 1, 0)); Native.Check(Native.SetHandleInformation(inWrite, 1, 0));
            UIntPtr size = UIntPtr.Zero; Native.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attributes = Marshal.AllocHGlobal(checked((int)size)); jobs = Marshal.AllocHGlobal(IntPtr.Size); handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
            Native.Check(Native.InitializeProcThreadAttributeList(attributes, 2, 0, ref size)); initialized = true;
            Marshal.WriteIntPtr(jobs, job.Handle.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, 0, inRead); Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite); Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, errWrite);
            Native.Check(Native.UpdateProcThreadAttribute(attributes, 0, (UIntPtr)0x0002000D, jobs, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            Native.Check(Native.UpdateProcThreadAttribute(attributes, 0, (UIntPtr)0x00020002, handles, (UIntPtr)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero));
            var startup = new Native.StartupInfoEx { Info = new() { Size = Marshal.SizeOf<Native.StartupInfoEx>(), Flags = 0x100, StdInput = inRead, StdOutput = outWrite, StdError = errWrite }, Attributes = attributes };
            var line = new StringBuilder(string.Join(" ", new[] { start.FileName }.Concat(start.ArgumentList).Select(ProtectedProcess.Quote)));
            environment = Marshal.StringToHGlobalUni(string.Join('\0', start.Environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value)) + "\0\0");
            Native.Check(Native.CreateProcess(start.FileName, line, IntPtr.Zero, IntPtr.Zero, true, 0x00080000 | 0x4 | 0x08000000 | 0x400, environment,
                string.IsNullOrWhiteSpace(start.WorkingDirectory) ? Environment.CurrentDirectory : start.WorkingDirectory, ref startup, out info));
            process = Process.GetProcessById((int)info.Pid); _ = process.Handle;
            Close(ref outWrite); Close(ref errWrite); Close(ref inRead);
            if (start.RedirectStandardInput)
            {
                var handle = new SafeFileHandle(inWrite, true); inWrite = IntPtr.Zero;
                try { input = new StreamWriter(new FileStream(handle, FileAccess.Write), new UTF8Encoding(false)) { NewLine = "\n" }; }
                catch { handle.Dispose(); throw; }
            }
            else Close(ref inWrite);
            output = new StreamReader(new FileStream(new SafeFileHandle(outRead, true), FileAccess.Read), start.StandardOutputEncoding ?? Encoding.UTF8); outRead = IntPtr.Zero;
            error = new StreamReader(new FileStream(new SafeFileHandle(errRead, true), FileAccess.Read), start.StandardErrorEncoding ?? Encoding.UTF8); errRead = IntPtr.Zero;
            Native.Check(Native.ResumeThread(info.Thread) != uint.MaxValue);
            success = true; return (process, output, error, input);
        }
        finally
        {
            if (!success) { Native.TerminateJobObject(job.Handle, 1); process?.Dispose(); output?.Dispose(); error?.Dispose(); input?.Dispose(); }
            Close(ref outRead); Close(ref outWrite); Close(ref errRead); Close(ref errWrite); Close(ref inRead); Close(ref inWrite);
            Close(ref info.Thread); Close(ref info.Process);
            if (initialized) Native.DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (jobs != IntPtr.Zero) Marshal.FreeHGlobal(jobs);
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }
    }

    internal async Task WriteInputAsync(string line, CancellationToken cancellationToken)
    {
        var writer = inputWriter ?? throw new InvalidOperationException("工具未打开输入通道。");
        await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> MonitorAsync(Action<string>? onOutput, Action<string>? onStandardOutput)
    {
        async Task Drain(StreamReader reader, StringBuilder tail, Action<string>? observer)
        {
            var chars = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(chars).ConfigureAwait(false)) > 0)
            {
                tail.Append(chars, 0, count);
                if (tail.Length > MaxLogCharacters / 2) tail.Remove(0, tail.Length - MaxLogCharacters / 2);
                try { observer?.Invoke(new string(chars, 0, count)); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* A closed view must not block pipe drainage. */ }
            }
        }
        var drains = Task.WhenAll(Drain(outputReader, stdout, onOutput + onStandardOutput), Drain(errorReader, stderr, onOutput));
        await Process.WaitForExitAsync().ConfigureAwait(false);
        var exitCode = Process.ExitCode;
        // A finished tool may leave a child holding the redirected pipe open.
        Native.Check(Native.TerminateJobObject(job.Handle, 1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (job.Members().Length != 0) await Task.Delay(10, deadline.Token).ConfigureAwait(false);
        await drains.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return exitCode;
    }

    public void RequestStop() => Native.Check(Native.TerminateJobObject(job.Handle, 1));

    public async Task StopAsync()
    {
        if (!Completion.IsCompleted) RequestStop();
        await Completion.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally { job.Dispose(); Process.Dispose(); outputReader.Dispose(); errorReader.Dispose(); inputWriter?.BaseStream.Dispose(); }
    }
}
