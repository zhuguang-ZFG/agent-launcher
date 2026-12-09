using System.ComponentModel;
using System.Runtime.InteropServices;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed record ScmRetirementResult(string State, string? Error, uint? NativeError, bool ServiceMayRemain)
{
    internal bool Succeeded => State is "stopped" or "deleted" or "absent" or "marked-for-delete";
}

internal interface ICoordinatorServiceScmRetirementBackend
{
    bool IsWindows { get; }
    bool HasAdministratorToken { get; }
    ScmMutationCall RejectExistingThreadImpersonation();
    ScmRetirementResult StopService(InstallationSpec spec);
    ScmRetirementResult DeleteService(InstallationSpec spec);
}

// Fixed-name SCM retirement separated from creation. It opens only the frozen
// service name, never accepts a caller image path, and treats 1060 as absent.
internal static class CoordinatorServiceScmRetirement
{
    internal static ScmRetirementResult Stop(string payloadDigest) =>
        Stop(payloadDigest, new NativeCoordinatorServiceScmRetirementBackend());

    internal static ScmRetirementResult Stop(string payloadDigest, ICoordinatorServiceScmRetirementBackend backend) =>
        Run("stop", payloadDigest, backend, backend.StopService);

    internal static ScmRetirementResult Delete(string payloadDigest) =>
        Delete(payloadDigest, new NativeCoordinatorServiceScmRetirementBackend());

    internal static ScmRetirementResult Delete(string payloadDigest, ICoordinatorServiceScmRetirementBackend backend) =>
        Run("delete", payloadDigest, backend, backend.DeleteService);

    private static ScmRetirementResult Run(string stage, string payloadDigest,
        ICoordinatorServiceScmRetirementBackend backend, Func<InstallationSpec, ScmRetirementResult> action)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (!backend.IsWindows) return new("platform-not-supported", "PlatformNotSupported", null, true);
        try
        {
            if (!backend.HasAdministratorToken) return new("access-denied", "AccessDenied", 5, true);
        }
        catch (Exception error) when (IsScmError(error))
        {
            return new("access-denied", "AccessDenied", 5, true);
        }
        ScmMutationCall preflight;
        try { preflight = backend.RejectExistingThreadImpersonation(); }
        catch (Exception error) when (IsScmError(error))
        {
            return new("access-denied", "ThreadImpersonationCheckFailed", 5, true);
        }
        if (!preflight.Succeeded)
            return new("access-denied", "ExistingThreadImpersonation", preflight.NativeError, true);
        InstallationSpec spec;
        try { spec = CoordinatorServiceInstallation.BuildSpec(payloadDigest); }
        catch (Exception error) when (error is ArgumentException or ContractError)
        {
            return new("invalid-plan", "InvalidPayloadDigest", null, true);
        }
        try { return action(spec); }
        catch (Exception error) when (IsScmError(error))
        {
            return new(stage + "-failed", "ScmCallFailed", 1, true);
        }
    }

    private static bool IsScmError(Exception error) => error is Win32Exception or UnauthorizedAccessException or
        IOException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or OverflowException;
}

internal sealed class NativeCoordinatorServiceScmRetirementBackend : ICoordinatorServiceScmRetirementBackend
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceDelete = 0x00010000;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ErrorServiceDoesNotExist = 1060;
    private const uint ErrorServiceNotActive = 1062;
    private const uint ErrorServiceMarkedForDelete = 1072;

    private readonly NativeCoordinatorServiceScmBackend identity = new();

    public bool IsWindows => OperatingSystem.IsWindows();
    public bool HasAdministratorToken => identity.HasAdministratorToken;
    public ScmMutationCall RejectExistingThreadImpersonation() => identity.RejectExistingThreadImpersonation();

    public ScmRetirementResult StopService(InstallationSpec spec)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return Failure("open-manager", unchecked((uint)Marshal.GetLastWin32Error()));
        using var service = OpenServiceW(manager, spec.ServiceName, ServiceStop | ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorServiceDoesNotExist ? new("absent", null, unchecked((uint)error), false) : Failure("open-service", unchecked((uint)error));
        }
        var state = QueryState(service, out var status, out var queryError);
        if (queryError != 0) return Failure("query-status", queryError);
        if (state == ServiceStopped) return new("stopped", null, null, false);
        if (!ControlService(service, ServiceControlStop, ref status))
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            if (error == ErrorServiceNotActive) return new("stopped", null, error, false);
            if (error == ErrorServiceDoesNotExist) return new("absent", null, error, false);
            return Failure("stop-service", error);
        }
        for (var attempt = 0; attempt < 150; attempt++)
        {
            Thread.Sleep(100);
            var current = QueryState(service, out _, out var error);
            if (error == ErrorServiceDoesNotExist) return new("absent", null, error, false);
            if (error != 0) return Failure("query-status", error);
            if (current == ServiceStopped) return new("stopped", null, null, false);
        }
        return new("stop-outcome-unknown", "ServiceStopTimeout", null, true);
    }

    public ScmRetirementResult DeleteService(InstallationSpec spec)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return Failure("open-manager", unchecked((uint)Marshal.GetLastWin32Error()));
        using var service = OpenServiceW(manager, spec.ServiceName, ServiceDelete | ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorServiceDoesNotExist ? new("absent", null, unchecked((uint)error), false) : Failure("open-service", unchecked((uint)error));
        }
        var state = QueryState(service, out _, out var queryError);
        if (queryError != 0) return Failure("query-status", queryError);
        if (state == ServiceRunning) return new("delete-failed", "ServiceStillRunning", null, true);
        if (!DeleteService(service))
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            if (error == ErrorServiceMarkedForDelete) return new("marked-for-delete", null, error, false);
            if (error == ErrorServiceDoesNotExist) return new("absent", null, error, false);
            return Failure("delete-service", error);
        }
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var probe = OpenServiceW(manager, spec.ServiceName, ServiceQueryStatus);
            if (probe.IsInvalid && unchecked((uint)Marshal.GetLastWin32Error()) == ErrorServiceDoesNotExist)
                return new("absent", null, null, false);
            Thread.Sleep(100);
        }
        return new("marked-for-delete", null, null, false);
    }

    private static uint QueryState(SafeServiceHandle service, out ServiceStatus status, out uint error)
    {
        if (!QueryServiceStatus(service, out status))
        {
            error = unchecked((uint)Marshal.GetLastWin32Error());
            return 0;
        }
        error = 0;
        return status.CurrentState;
    }

    private static ScmRetirementResult Failure(string stage, uint error) =>
        new(stage + "-failed", "Win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture),
            error, true);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint ServiceType;
        internal uint CurrentState;
        internal uint ControlsAccepted;
        internal uint Win32ExitCode;
        internal uint ServiceSpecificExitCode;
        internal uint CheckPoint;
        internal uint WaitHint;
        internal uint ProcessId;
        internal uint ServiceFlags;
    }

    private sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenServiceW(SafeServiceHandle manager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(SafeServiceHandle service, uint control, ref ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(SafeServiceHandle service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(SafeServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
