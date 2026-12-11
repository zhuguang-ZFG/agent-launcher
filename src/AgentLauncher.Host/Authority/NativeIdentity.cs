using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal static class NativeIdentity
{
    public static ProcessEvidence Current() => Inspect(Environment.ProcessId);

    public static ProcessEvidence Inspect(int pid)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
            throw new ContractError("HostAuthorityUnavailable", "A live Windows process identity is required.");
        try
        {
            // Retaining this handle prevents a recycled PID from changing the inspected object.
            using var process = OpenProcess(0x00101000, false, pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            return Inspect(process, pid);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            throw new ContractError("HostAuthorityUnavailable", "The operating system could not verify the process identity.");
        }
    }

    private static ProcessEvidence Inspect(SafeProcessHandle process, int pid)
    {
        RequireRunning(process);
        Check(GetProcessTimes(process, out var created, out _, out _, out _));
        var fileTime = ((long)created.High << 32) | created.Low;
        if (fileTime <= 0) throw new ContractError("HostAuthorityUnavailable", "Process creation identity is unavailable.");
        var image = ProcessImage(process);
        string digest;
        using (var executable = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read))
            digest = Convert.ToHexStringLower(SHA256.HashData(executable));

        Check(OpenProcessToken(process, 0x0008, out var token)); // TOKEN_QUERY
        using (token)
        {
            var sid = TokenUserSid(token);
            var authentication = AuthenticationId(token);
            var boot = BootIdentity();
            Check(GetProcessTimes(process, out var verified, out _, out _, out _));
            if (created.Low != verified.Low || created.High != verified.High ||
                !image.Equals(ProcessImage(process), StringComparison.OrdinalIgnoreCase))
                throw new ContractError("HostAuthorityUnavailable", "The process identity changed while inspected.");
            RequireRunning(process);
            return new(new(pid, DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), digest),
                fileTime.ToString(CultureInfo.InvariantCulture), sid, authentication, boot);
        }
    }

    public static void Verify(ProcessEvidence expected)
    {
        if (expected is null || expected.Identity is null || Inspect(expected.Identity.Pid) != expected)
            throw new ContractError("OwnerIdentityMismatch", "The operating system process identity differs from its trusted evidence.");
    }

    internal static SafeProcessHandle OpenVerifiedProcess(ProcessEvidence expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var pid = expected.Identity.Pid;
        var handle = OpenProcess(0x00101000, false, pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        try
        {
            if (handle.IsInvalid || Inspect(handle, pid) != expected)
                throw new ContractError("OwnerIdentityMismatch");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // Acquired while the original process is verifiably live; never reconstructed from a PID after exit.
    internal sealed class ExitWitness : IDisposable
    {
        private readonly SafeProcessHandle handle;
        private readonly ProcessEvidence identity;

        private ExitWitness(SafeProcessHandle handle, ProcessEvidence identity) =>
            (this.handle, this.identity) = (handle, identity);

        internal static ExitWitness Capture(ProcessEvidence expected)
        {
            var pid = expected.Identity.Pid;
            var handle = OpenProcess(0x00101000, false, pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            try
            {
                if (handle.IsInvalid || Inspect(handle, pid) != expected) throw HostAuthority.Recovery();
                return new(handle, expected);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal void RequireExited(ProcessEvidence expected)
        {
            if (identity != expected || handle.IsClosed || WaitForSingleObject(handle, 0) != 0) // WAIT_OBJECT_0
                throw HostAuthority.Recovery();
        }

        internal bool WaitUntilExited(CancellationToken cancel)
        {
            while (!cancel.IsCancellationRequested)
            {
                var waited = WaitForSingleObject(handle, 50);
                if (waited == 0) return true;
                if (waited != 0x00000102) Thread.Sleep(50);
            }
            return false;
        }

        public void Dispose() => handle.Dispose();
    }

    internal sealed class LegacyProcessWitness : IDisposable
    {
        private readonly SafeProcessHandle handle;
        private readonly ProcessEvidence identity;
        private LegacyProcessWitness(SafeProcessHandle handle, ProcessEvidence identity) => (this.handle, this.identity) = (handle, identity);
        internal static LegacyProcessWitness Capture(ProcessEvidence expected)
        {
            var handle = OpenProcess(0x00101040, false, expected.Identity.Pid);
            try
            {
                if (handle.IsInvalid || Inspect(handle, expected.Identity.Pid) != expected) throw HostAuthority.Recovery();
                return new(handle, expected);
            }
            catch { handle.Dispose(); throw; }
        }
        internal void RequireLive()
        {
            if (handle.IsClosed || Inspect(handle, identity.Identity.Pid) != identity) throw HostAuthority.Recovery();
        }
        internal AgentLauncher.Windows.Job DuplicateJob(long sourceHandle) => DuplicateJob(sourceHandle, 0, sameAccess: true);

        internal AgentLauncher.Windows.Job DuplicateJob(long sourceHandle, uint desiredAccess) =>
            DuplicateJob(sourceHandle, desiredAccess, sameAccess: false);

        private AgentLauncher.Windows.Job DuplicateJob(long sourceHandle, uint desiredAccess, bool sameAccess)
        {
            RequireLive();
            if (sourceHandle <= 0) throw HostAuthority.Recovery();
            Check(DuplicateHandle(handle, new IntPtr(sourceHandle), new IntPtr(-1), out var duplicate, desiredAccess,
                false, sameAccess ? 2u : 0u));
            try { RequireLive(); return new AgentLauncher.Windows.Job(duplicate); }
            catch { duplicate.Dispose(); throw; }
        }
        internal bool HasExited => !handle.IsClosed && WaitForSingleObject(handle, 0) == 0;
        internal void RequireExited() { if (!HasExited) throw HostAuthority.Recovery(); }
        public void Dispose() => handle.Dispose();
    }

    public static ProcessEvidence PipePeer(PipeStream pipe, bool serverSide)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        try
        {
            if (!pipe.IsConnected) throw new ContractError("HostAuthorityUnavailable", "The peer is not connected.");
            var peer = PeerPid(pipe.SafePipeHandle, serverSide);
            var evidence = Inspect(checked((int)peer));
            if (!pipe.IsConnected || PeerPid(pipe.SafePipeHandle, serverSide) != peer)
                throw new ContractError("OwnerIdentityMismatch", "The pipe peer changed during authentication.");
            return evidence;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or OverflowException)
        {
            throw new ContractError("HostAuthorityUnavailable", "The pipe peer could not be verified by the operating system.");
        }
    }

    internal static uint PipePeerProcessId(PipeStream pipe, bool serverSide)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        try
        {
            if (!pipe.IsConnected) throw new ContractError("HostAuthorityUnavailable", "The peer is not connected.");
            return PeerPid(pipe.SafePipeHandle, serverSide);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or OverflowException)
        {
            throw new ContractError("HostAuthorityUnavailable", "The pipe peer process ID could not be verified by the operating system.");
        }
    }

    private static uint PeerPid(SafePipeHandle pipe, bool serverSide)
    {
        uint pid;
        Check(serverSide ? GetNamedPipeClientProcessId(pipe, out pid) : GetNamedPipeServerProcessId(pipe, out pid));
        if (pid == 0) throw new ContractError("HostAuthorityUnavailable", "The pipe has no verifiable peer process.");
        return pid;
    }

    private static string ProcessImage(SafeProcessHandle process)
    {
        var text = new StringBuilder(32768);
        var size = text.Capacity;
        Check(QueryFullProcessImageName(process, 0, text, ref size));
        if (size == 0) throw new ContractError("HostAuthorityUnavailable", "The process image is unavailable.");
        return text.ToString();
    }

    private static void RequireRunning(SafeProcessHandle process)
    {
        if (WaitForSingleObject(process, 0) != 0x00000102) // WAIT_TIMEOUT, not signaled or failed
            throw new ContractError("HostAuthorityUnavailable", "The process has exited or cannot be inspected.");
    }

    private static string TokenUserSid(SafeAccessTokenHandle token)
    {
        var buffer = TokenInformation(token, 1, out var size); // TokenUser
        try
        {
            if (size < IntPtr.Size + sizeof(uint)) throw new ContractError("HostAuthorityUnavailable");
            var sid = Marshal.ReadIntPtr(buffer);
            if (!IsValidSid(sid)) throw new ContractError("HostAuthorityUnavailable", "The process token SID is invalid.");
            Check(ConvertSidToStringSid(sid, out var text));
            try { return Marshal.PtrToStringUni(text) ?? throw new ContractError("HostAuthorityUnavailable"); }
            finally { _ = LocalFree(text); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string AuthenticationId(SafeAccessTokenHandle token)
    {
        var buffer = TokenInformation(token, 10, out var size); // TokenStatistics
        try
        {
            // TOKEN_STATISTICS starts with two LUIDs. The second is AuthenticationId,
            // independent from the process's terminal-services session number.
            if (size < 56) throw new ContractError("HostAuthorityUnavailable");
            var low = unchecked((uint)Marshal.ReadInt32(buffer, 8));
            var high = unchecked((uint)Marshal.ReadInt32(buffer, 12));
            return ((ulong)high << 32 | low).ToString(CultureInfo.InvariantCulture);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IntPtr TokenInformation(SafeAccessTokenHandle token, int kind, out int size)
    {
        _ = GetTokenInformation(token, kind, IntPtr.Zero, 0, out size);
        if (Marshal.GetLastWin32Error() != 122 || size is <= 0 or > 65536)
            throw new ContractError("HostAuthorityUnavailable", "The process token could not be inspected.");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Check(GetTokenInformation(token, kind, buffer, size, out var returned));
            if (returned <= 0 || returned > size) throw new ContractError("HostAuthorityUnavailable");
            size = returned;
            return buffer;
        }
        catch { Marshal.FreeHGlobal(buffer); throw; }
    }

    private static string BootIdentity()
    {
        // SYSTEM_BOOT_ENVIRONMENT_INFORMATION begins with its native boot GUID.
        // This is the same OS information class used by the existing Windows layer,
        // without touching its Store or any production configuration initialization.
        var buffer = Marshal.AllocHGlobal(32);
        try
        {
            var status = NtQuerySystemInformation(90, buffer, 32, out var returned);
            if (status != 0 || returned < 16 || returned > 32)
                throw new ContractError("HostAuthorityUnavailable", "The native boot identity is unavailable.");
            var boot = Marshal.PtrToStructure<Guid>(buffer);
            if (boot == Guid.Empty) throw new ContractError("HostAuthorityUnavailable");
            return boot.ToString("D");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime created, out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(SafeProcessHandle source, IntPtr sourceHandle, IntPtr target,
        out SafeFileHandle targetHandle, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr information, int size, out int returned);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSid(IntPtr sid);
    [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int kind, IntPtr information, int size, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
