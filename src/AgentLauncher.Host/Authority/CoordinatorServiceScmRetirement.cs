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

internal sealed record ScmUpgradeResult(string State, string? Error, uint? NativeError)
{
    internal bool Succeeded => State is "configured" or "started" or "already-running" or "already-configured";
}

internal interface ICoordinatorServiceScmUpgradeBackend
{
    bool IsWindows { get; }
    bool HasAdministratorToken { get; }
    ScmMutationCall RejectExistingThreadImpersonation();
    ScmUpgradeResult ConfigureImagePath(string serviceName, string imagePath);
    ScmUpgradeResult StartService(string serviceName);
}

// Fixed-name SCM reconfiguration for an already provisioned service. It never
// creates, deletes or re-ACLs a service; the target image path is restricted to
// the fixed store's content-addressed bin before any SCM call.
internal static class CoordinatorServiceScmUpgrade
{
    internal static ScmUpgradeResult Configure(string storePath, string targetPayloadDigest, string imagePath) =>
        Configure(storePath, targetPayloadDigest, imagePath, new NativeCoordinatorServiceScmUpgradeBackend());

    internal static ScmUpgradeResult Configure(string storePath, string targetPayloadDigest, string imagePath,
        ICoordinatorServiceScmUpgradeBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(storePath), FixedCoordinationStore.ResolvePath()) ||
            !DigestLeaf(targetPayloadDigest) || imagePath != ProvisioningManifestContract.ImagePath(storePath, targetPayloadDigest))
            return new("invalid-plan", "InvalidUpgradeImage", null);
        return Run(backend, () => backend.ConfigureImagePath(AuthorityPlanning.ServiceName, imagePath));
    }

    internal static ScmUpgradeResult Start() => Start(new NativeCoordinatorServiceScmUpgradeBackend());

    internal static ScmUpgradeResult Start(ICoordinatorServiceScmUpgradeBackend backend) =>
        Run(backend, () => backend.StartService(AuthorityPlanning.ServiceName));

    private static ScmUpgradeResult Run(ICoordinatorServiceScmUpgradeBackend backend, Func<ScmUpgradeResult> action)
    {
        if (!backend.IsWindows) return new("platform-not-supported", "PlatformNotSupported", null);
        try
        {
            if (!backend.HasAdministratorToken) return new("access-denied", "AccessDenied", 5);
        }
        catch (Exception error) when (IsScmError(error))
        {
            return new("access-denied", "AccessDenied", 5);
        }
        ScmMutationCall preflight;
        try { preflight = backend.RejectExistingThreadImpersonation(); }
        catch (Exception error) when (IsScmError(error))
        {
            return new("access-denied", "ThreadImpersonationCheckFailed", 5);
        }
        if (!preflight.Succeeded)
            return new("access-denied", "ExistingThreadImpersonation", preflight.NativeError);
        try { return action(); }
        catch (Exception error) when (IsScmError(error))
        {
            return new("scm-call-failed", "ScmCallFailed", 1);
        }
    }

    private static bool DigestLeaf(string value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsScmError(Exception error) => error is Win32Exception or UnauthorizedAccessException or
        IOException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or OverflowException;
}

internal sealed class NativeCoordinatorServiceScmUpgradeBackend : ICoordinatorServiceScmUpgradeBackend
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ErrorServiceDoesNotExist = 1060;
    private const uint ErrorServiceAlreadyRunning = 1056;

    private readonly NativeCoordinatorServiceScmBackend identity = new();

    public bool IsWindows => OperatingSystem.IsWindows();
    public bool HasAdministratorToken => identity.HasAdministratorToken;
    public ScmMutationCall RejectExistingThreadImpersonation() => identity.RejectExistingThreadImpersonation();

    public ScmUpgradeResult ConfigureImagePath(string serviceName, string imagePath)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return Failure("open-manager", unchecked((uint)Marshal.GetLastWin32Error()));
        using var service = OpenServiceW(manager, serviceName, ServiceChangeConfig | ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            return error == ErrorServiceDoesNotExist ? new("absent", null, error) : Failure("open-service", error);
        }
        var state = QueryState(service, out var queryError);
        if (queryError != 0) return Failure("query-status", queryError);
        if (state != ServiceStopped) return new("service-running", "ServiceMustBeStopped", null);
        if (!ChangeServiceConfigW(service, ServiceNoChange, ServiceNoChange, ServiceNoChange, imagePath, null,
            IntPtr.Zero, null, null, null, null))
            return Failure("change-service-config", unchecked((uint)Marshal.GetLastWin32Error()));
        return new("configured", null, null);
    }

    public ScmUpgradeResult StartService(string serviceName)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return Failure("open-manager", unchecked((uint)Marshal.GetLastWin32Error()));
        using var service = OpenServiceW(manager, serviceName, ServiceStart | ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            return error == ErrorServiceDoesNotExist ? new("absent", null, error) : Failure("open-service", error);
        }
        if (!StartServiceW(service, 0, null))
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            if (error != ErrorServiceAlreadyRunning) return Failure("start-service", error);
        }
        for (var attempt = 0; attempt < 150; attempt++)
        {
            var state = QueryState(service, out var error);
            if (error == ErrorServiceDoesNotExist) return new("absent", null, error);
            if (error != 0) return Failure("query-status", error);
            if (state == ServiceRunning) return new("started", null, null);
            Thread.Sleep(100);
        }
        return new("start-outcome-unknown", "ServiceStartTimeout", null);
    }

    private static uint QueryState(SafeServiceHandle service, out uint error)
    {
        if (!QueryServiceStatus(service, out var status))
        {
            error = unchecked((uint)Marshal.GetLastWin32Error());
            return 0;
        }
        error = 0;
        return status.CurrentState;
    }

    private static ScmUpgradeResult Failure(string stage, uint error) =>
        new(stage + "-failed", "Win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture), error);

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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(SafeServiceHandle service, uint serviceType, uint startType,
        uint errorControl, string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? serviceStartName, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(SafeServiceHandle service, uint argumentCount, string[]? arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(SafeServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
