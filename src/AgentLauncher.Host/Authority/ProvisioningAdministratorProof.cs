using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

// A retained OS process token, never a caller-supplied administrator boolean.
// This proof cannot be reconstructed from a SID, PID or a serialized plan.
internal sealed class ProvisioningAdministratorProof : IDisposable
{
    private const uint TokenQuery = 0x0008;
    private const int ErrorNoToken = 1008;
    private readonly object sync = new();
    private readonly SafeAccessTokenHandle token;
    private readonly byte[] statistics;
    private readonly ProcessEvidence process;
    private readonly uint threadId;
    private bool disposed;

    private ProvisioningAdministratorProof(SafeAccessTokenHandle token, byte[] statistics, ProcessEvidence process, uint threadId)
        => (this.token, this.statistics, this.process, this.threadId) = (token, statistics, process, threadId);

    internal static ProvisioningAdministratorProof Capture()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw Denied();
        RejectThreadToken();
        SafeAccessTokenHandle? retained = null;
        var stage = "OpenProcessToken";
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out retained)) throw Unavailable(stage, Marshal.GetLastWin32Error());
            stage = "NativeIdentity.Current";
            var process = NativeIdentity.Current();
            stage = "InspectAdministrator";
            var statistics = InspectAdministrator(retained, process);
            var proof = new ProvisioningAdministratorProof(retained, statistics, process, GetCurrentThreadId());
            retained = null;
            try { proof.VerifyStillValid(); return proof; }
            catch { proof.Dispose(); throw; }
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Security.SecurityException or IOException)
        { throw Unavailable(stage + ":" + error.GetType().Name, error.HResult); }
        finally { retained?.Dispose(); }
    }

    internal void VerifyStillValid()
    {
        lock (sync)
        {
            if (disposed || token.IsClosed || token.IsInvalid || GetCurrentThreadId() != threadId) throw Denied();
            RejectThreadToken();
            NativeIdentity.Verify(process);
            if (!InspectAdministrator(token, process).AsSpan().SequenceEqual(statistics)) throw Denied();
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var current)) throw Unavailable();
            using (current)
                if (!InspectAdministrator(current, process).AsSpan().SequenceEqual(statistics)) throw Denied();
            RejectThreadToken();
        }
    }

    private static byte[] InspectAdministrator(SafeAccessTokenHandle token, ProcessEvidence process)
    {
        var statistics = Information(token, 10); // TOKEN_STATISTICS: original TokenId, AuthenticationId and ModifiedId.
        if (statistics.Length < 56 || BitConverter.ToUInt32(statistics, 24) != 1) throw Denied(); // TokenPrimary
        var authentication = BitConverter.ToUInt64(statistics, 8).ToString(CultureInfo.InvariantCulture);
        if (authentication != process.LogonSessionId) throw Denied();
        var elevation = Information(token, 20); // TokenElevation
        if (elevation.Length != sizeof(uint) || BitConverter.ToUInt32(elevation, 0) != 1) throw Denied();
        try
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            if (identity.User?.Value != process.UserSid || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw Denied();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { throw Unavailable("primary-token-administrator-membership:" + error.GetType().Name, error.HResult); }
        return statistics;
    }

    private static void RejectThreadToken()
    {
        if (OpenThreadToken(GetCurrentThread(), TokenQuery, true, out var existing))
        {
            existing.Dispose();
            throw Denied();
        }
        var error = Marshal.GetLastWin32Error();
        existing?.Dispose();
        if (error != ErrorNoToken) throw Unavailable("OpenThreadToken", error);
    }

    private static byte[] Information(SafeAccessTokenHandle token, int kind)
    {
        int length;
        if (kind == 20)
        {
            // TOKEN_ELEVATION is fixed-size. Some Windows token providers return
            // ERROR_BAD_LENGTH for its zero-buffer sizing call; read exactly the
            // native DWORD and require an actual successful four-byte response.
            length = sizeof(uint);
        }
        else
        {
            _ = GetTokenInformation(token, kind, IntPtr.Zero, 0, out length);
            var queryError = Marshal.GetLastWin32Error();
            if (queryError != 122 || length is <= 0 or > 131_072) throw Unavailable("GetTokenInformation.size:" + kind, queryError);
        }
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetTokenInformation(token, kind, buffer, length, out var returned) || returned <= 0 || returned > length ||
                kind == 20 && returned != sizeof(uint))
                throw Unavailable("GetTokenInformation.read:" + kind, Marshal.GetLastWin32Error());
            var bytes = new byte[returned];
            Marshal.Copy(buffer, bytes, 0, returned);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            token.Dispose();
        }
    }

    private static ContractError Denied() => new("AccessDenied", "机器预置需要未进行线程模拟的真实管理员进程 token。");
    private static ContractError Unavailable(string stage = "retained-token", int? code = null) => new("HostAuthorityUnavailable",
        "无法持续核验机器预置者的原始管理员进程 token（" + stage + (code is null ? "" : "; native-or-HRESULT=" + code.Value.ToString(CultureInfo.InvariantCulture)) + "）。");

    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetCurrentThreadId();
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
        out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr information, int size, out int returned);
}
