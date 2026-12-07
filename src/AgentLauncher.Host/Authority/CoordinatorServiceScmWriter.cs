using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed record ScmMutationCall(bool Succeeded, uint NativeError, bool TerminalFailClosed = false)
{
    internal static ScmMutationCall Success { get; } = new(true, 0);
    internal static ScmMutationCall Failure(uint error, bool terminalFailClosed = false) => new(false, error, terminalFailClosed);
}

internal sealed record ScmServiceCreation(ScmMutationCall Result, ICoordinatorServiceScmHandle? Handle);
internal sealed record ScmPrivilegeActivation(ScmMutationCall Result, ICoordinatorServicePrivilegeLease? Lease);

internal sealed record CoordinatorServiceInstallResult(
    string State,
    string? Error,
    uint? NativeError,
    string? FailedStage,
    bool CreatedServiceMayRemain,
    bool TerminalFailClosed = false)
{
    [JsonIgnore]
    public CoordinatorServiceRegistrationProof? Proof { get; init; }
}

// This proof retains the exact object returned by CreateService, not a service
// reopened by name. Fixture backends can exercise its lifetime but never issue
// the native proof required by the production authority record writer.
internal sealed class CoordinatorServiceRegistrationProof : IDisposable
{
    private readonly object sync = new();
    private readonly ICoordinatorServiceScmBackend backend;
    private readonly ICoordinatorServiceScmHandle handle;
    private readonly InstallationSpec spec;
    private readonly byte[] observedBytes;
    private bool disposed;
    private bool startAttempted;

    private CoordinatorServiceRegistrationProof(string payloadDigest, ICoordinatorServiceScmBackend backend,
        ICoordinatorServiceScmHandle handle, InstallationSpec spec, ServiceObservation observed)
    {
        PayloadDigest = payloadDigest;
        this.backend = backend;
        this.handle = handle;
        this.spec = spec;
        observedBytes = WireJson.Canonicalize(AuthorityJson.Bytes(observed));
        IsNative = backend is NativeCoordinatorServiceScmBackend native && native.OwnsServiceHandle(handle, spec);
        ConfigurationDigest = WireJson.Digest(AuthorityJson.Bytes(new
        {
            payloadDigest, spec, observation = AuthorityJson.Read<ServiceObservation>(observedBytes),
        }));
    }

    internal string PayloadDigest { get; }
    internal string ConfigurationDigest { get; }
    internal bool IsNative { get; }

    internal static CoordinatorServiceRegistrationProof CaptureCreatedService(string payloadDigest,
        ICoordinatorServiceScmBackend backend, ICoordinatorServiceScmHandle handle, InstallationSpec spec)
    {
        var observed = backend.ObserveService(handle, spec);
        if (spec != CoordinatorServiceInstallation.BuildSpec(payloadDigest) ||
            !CoordinatorServiceScmWriter.MatchesInstalledStoppedService(observed, spec))
            throw Recovery("The created service registration did not match the fixed payload configuration.");
        return new(payloadDigest, backend, handle, spec, observed);
    }

    internal void VerifyStillValid()
    {
        lock (sync)
        {
            if (disposed || startAttempted) throw Recovery("The retained stopped service registration proof is closed.");
            ServiceObservation current;
            try { current = backend.ObserveService(handle, spec); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { throw Recovery("The retained service registration could not be queried."); }
            if (!CoordinatorServiceScmWriter.MatchesInstalledStoppedService(current, spec) ||
                !WireJson.Canonicalize(AuthorityJson.Bytes(current)).AsSpan().SequenceEqual(observedBytes))
                throw Recovery("The retained service registration changed after creation.");
        }
    }

    internal CoordinatorServiceStartResult StartCreatedServiceOnce(CoordinatorServiceStartLease startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        // Take the custody lock before the registration lock, matching Start.
        // Direct consumers cannot bypass the lease's durable handoff checks.
        startup.VerifyStartupCustody(this);
        lock (sync)
        {
            VerifyStillValid();
            if (backend is not ICoordinatorServiceScmStartBackend starter)
                throw Recovery("The retained SCM backend cannot start its created service.");
            if (!backend.HasAdministratorToken || !backend.RejectExistingThreadImpersonation().Succeeded)
                throw Recovery("Service startup requires the original administrator context without impersonation.");
            startAttempted = true;
            ScmMutationCall result;
            try { result = starter.StartCreatedService(handle); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { return new("recovery-required", "ServiceStartOutcomeUnknown", null, true); }
            return result.Succeeded
                ? new("start-requested", null, null, true)
                : new("recovery-required", "ServiceStartFailed", result.NativeError, true);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            handle.Dispose();
        }
    }

    private static ContractError Recovery(string message) => new("OwnerRecoveryRequired", message);
}

internal interface ICoordinatorServiceScmBackend
{
    bool IsWindows { get; }
    bool HasAdministratorToken { get; }
    ScmMutationCall RejectExistingThreadImpersonation();
    ScmServiceCreation CreateService(InstallationSpec spec);
    ScmPrivilegeActivation EnableRestorePrivilege();
    ScmMutationCall SetServiceSecurity(ICoordinatorServiceScmHandle handle, string sddl, uint securityInformation);
    ScmMutationCall RestorePrivilege(ICoordinatorServicePrivilegeLease lease);
    ScmMutationCall SetServiceSidType(ICoordinatorServiceScmHandle handle, uint serviceSidType);
    ServiceObservation ObserveService(ICoordinatorServiceScmHandle handle, InstallationSpec spec);
}

internal interface ICoordinatorServiceScmHandle : IDisposable { }
internal interface ICoordinatorServicePrivilegeLease : IDisposable { }
internal interface ICoordinatorServiceScmStartBackend
{
    ScmMutationCall StartCreatedService(ICoordinatorServiceScmHandle handle);
}

// This is only the fixed SCM registration primitive. It does not stage payloads,
// persist provisioning progress, transfer authority, or start the service.
internal static class CoordinatorServiceScmWriter
{
    internal const uint ProtectedOwnerGroupDaclInformation = 0x80000007;
    internal static CoordinatorServiceInstallResult Install(string payloadDigest) =>
        Install(payloadDigest, new NativeCoordinatorServiceScmBackend());

    internal static CoordinatorServiceInstallResult Install(string payloadDigest, ICoordinatorServiceScmBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (!backend.IsWindows) return Result("platform-not-supported", "PlatformNotSupported", null, null, false);
        try
        {
            if (!backend.HasAdministratorToken) return Result("access-denied", "AccessDenied", 5, null, false);
        }
        catch (Exception error) when (IsScmException(error))
        {
            return Result("access-denied", "AccessDenied", ErrorCode(error), "verify-administrator", false);
        }

        ScmMutationCall threadPreflight;
        try { threadPreflight = backend.RejectExistingThreadImpersonation(); }
        catch (Exception error) when (IsScmException(error))
        {
            return Result("access-denied", "ThreadImpersonationCheckFailed", ErrorCode(error), "verify-thread-impersonation", false);
        }
        if (!threadPreflight.Succeeded)
            return Result("access-denied", "ExistingThreadImpersonation", threadPreflight.NativeError,
                "verify-thread-impersonation", false, threadPreflight.TerminalFailClosed);

        InstallationSpec spec;
        try { spec = CoordinatorServiceInstallation.BuildSpec(payloadDigest); }
        catch (ArgumentException) { return Result("invalid-plan", "InvalidPayloadDigest", null, "validate-plan", false); }
        catch (ContractError error) { return Result("invalid-plan", error.Code, null, "validate-plan", false); }

        ScmServiceCreation creation;
        try { creation = backend.CreateService(spec); }
        catch (Exception error) when (IsScmException(error))
        {
            return MapCreateFailure(ErrorCode(error), "CreateService");
        }
        if (!creation.Result.Succeeded)
        {
            creation.Handle?.Dispose();
            return MapCreateFailure(creation.Result.NativeError, "CreateService");
        }
        if (creation.Handle is null)
            return Result("recovery-required", "CreatedServiceHandleUnavailable", null, "CreateService", true);

        var proofOwnsHandle = false;
        try
        {
            ScmPrivilegeActivation privilege;
            try { privilege = backend.EnableRestorePrivilege(); }
            catch (Exception error) when (IsScmException(error))
            {
                return PartialFailure("enable-se-restore-privilege", ErrorCode(error));
            }
            if (privilege.Lease is null)
                return PartialFailure("enable-se-restore-privilege", privilege.Result.NativeError);

            var privilegeEnabled = privilege.Result.Succeeded;
            ScmMutationCall security;
            ScmMutationCall restored;
            using (privilege.Lease)
            {
                if (!privilege.Result.Succeeded)
                {
                    restored = Call(() => backend.RestorePrivilege(privilege.Lease));
                    security = ScmMutationCall.Failure(privilege.Result.NativeError);
                }
                else
                {
                    security = Call(() => backend.SetServiceSecurity(creation.Handle,
                        CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl, ProtectedOwnerGroupDaclInformation));
                    restored = Call(() => backend.RestorePrivilege(privilege.Lease));
                }
            }
            if (!restored.Succeeded)
                return PartialFailure("restore-se-restore-privilege", restored.NativeError, restored.TerminalFailClosed);
            if (!privilegeEnabled) return PartialFailure("enable-se-restore-privilege", privilege.Result.NativeError);
            if (!security.Succeeded) return PartialFailure("set-service-security", security.NativeError);

            var sid = Call(() => backend.SetServiceSidType(creation.Handle, spec.ServiceSidType));
            if (!sid.Succeeded) return PartialFailure("set-service-sid-type", sid.NativeError);

            CoordinatorServiceRegistrationProof proof;
            try { proof = CoordinatorServiceRegistrationProof.CaptureCreatedService(payloadDigest, backend, creation.Handle, spec); }
            catch (Exception error) when (IsScmException(error))
            {
                return PartialFailure("verify-service", ErrorCode(error));
            }
            catch (ContractError)
            {
                return Result("recovery-required", "ServiceVerificationMismatch", null, "verify-service", true);
            }
            proofOwnsHandle = true;
            return Result("created-stopped", null, null, null, true) with { Proof = proof };
        }
        finally
        {
            if (!proofOwnsHandle) creation.Handle.Dispose();
        }
    }

    private static ScmMutationCall Call(Func<ScmMutationCall> call)
    {
        try { return call(); }
        catch (Exception error) when (IsScmException(error)) { return ScmMutationCall.Failure(ErrorCode(error)); }
    }

    private static CoordinatorServiceInstallResult MapCreateFailure(uint error, string stage) => error switch
    {
        5 => Result("access-denied", CoordinatorServiceInstallation.TranslateNativeError(error), error, stage, false),
        1072 => Result("marked-for-delete", CoordinatorServiceInstallation.TranslateNativeError(error), error, stage, false),
        1073 => Result("already-exists", CoordinatorServiceInstallation.TranslateNativeError(error), error, stage, false),
        _ => Result("failed", CoordinatorServiceInstallation.TranslateNativeError(error), error, stage, false),
    };

    private static CoordinatorServiceInstallResult PartialFailure(string stage, uint error, bool terminalFailClosed = false) =>
        Result("recovery-required", CoordinatorServiceInstallation.TranslateNativeError(error), error, stage, true, terminalFailClosed);

    internal static bool MatchesInstalledStoppedService(ServiceObservation observed, InstallationSpec spec) =>
        observed.State == "stopped" && observed.CurrentState == 1 && MatchesFixedServiceConfiguration(observed, spec);

    internal static bool MatchesFixedServiceConfiguration(ServiceObservation observed, InstallationSpec spec) =>
        observed.ServiceName == spec.ServiceName &&
        observed.AccountName == spec.AccountName && observed.ServiceSidType == spec.ServiceSidType &&
        observed.ImagePath == spec.ImagePath && observed.StartType == spec.StartType && observed.ServiceType == spec.ServiceType &&
        observed.ErrorControl == spec.ErrorControl && observed.DisplayName == spec.ServiceName && observed.TagId == 0 &&
        string.IsNullOrEmpty(observed.LoadOrderGroup) && observed.Dependencies is { Count: 0 } &&
        CoordinatorServiceInstallation.HasExactServiceSecurityDescriptor(observed.SecurityDescriptorSddl);

    private static CoordinatorServiceInstallResult Result(string state, string? error, uint? nativeError,
        string? stage, bool serviceMayExist, bool terminalFailClosed = false) =>
        new(state, error, nativeError, stage, serviceMayExist, terminalFailClosed);

    private static bool IsScmException(Exception error) => error is Win32Exception or UnauthorizedAccessException or
        IOException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException;

    private static uint ErrorCode(Exception error) => error is Win32Exception win32
        ? unchecked((uint)win32.NativeErrorCode) : error is UnauthorizedAccessException ? 5u : 1u;
}

internal sealed class NativeCoordinatorServiceScmBackend : ICoordinatorServiceScmBackend, ICoordinatorServiceScmStartBackend
{
    internal bool OwnsServiceHandle(ICoordinatorServiceScmHandle handle, InstallationSpec spec) =>
        handle is ServiceHandle service && !service.IsInvalid && !service.IsClosed && service.CreatedSpec == spec;
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerCreateService = 0x0002;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const uint ServiceAllAccess = 0x000F01FF;
    private const uint ServiceConfigSidInfo = 5;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ErrorNotAllAssigned = 1300;
    private const uint ErrorNoToken = 1008;
    private const uint ErrorAlreadyImpersonating = 170;
    private const int SecurityImpersonation = 2;
    private const string SeRestorePrivilege = "SeRestorePrivilege";

    public bool IsWindows => OperatingSystem.IsWindows();

    public bool HasAdministratorToken
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public ScmMutationCall RejectExistingThreadImpersonation()
    {
        if (OpenThreadToken(GetCurrentThread(), TokenQuery, true, out var existingThreadToken))
        {
            existingThreadToken.Dispose();
            return ScmMutationCall.Failure(ErrorAlreadyImpersonating);
        }
        var error = LastError();
        return error == ErrorNoToken ? ScmMutationCall.Success : ScmMutationCall.Failure(error);
    }

    public ScmServiceCreation CreateService(InstallationSpec spec)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect | ScManagerCreateService);
        if (manager.IsInvalid) return new(ScmMutationCall.Failure(LastError()), null);
        var service = CreateServiceW(manager, spec.ServiceName, spec.ServiceName, ServiceAllAccess,
            spec.ServiceType, spec.StartType, spec.ErrorControl, spec.ImagePath, null, IntPtr.Zero,
            null, spec.AccountName, null);
        if (service.IsInvalid)
        {
            var error = LastError();
            service.Dispose();
            return new(ScmMutationCall.Failure(error), null);
        }
        service.CreatedSpec = spec;
        return new(ScmMutationCall.Success, service);
    }

    public ScmMutationCall StartCreatedService(ICoordinatorServiceScmHandle handle)
    {
        var service = RequireHandle(handle);
        if (service.CreatedSpec is not { } spec || !OwnsServiceHandle(service, spec))
            throw new ArgumentException("Only the original created service handle may start.", nameof(handle));
        // SCM supplies the fixed ImagePath and account; no caller argv or path.
        return StartServiceW(service, 0, IntPtr.Zero)
            ? ScmMutationCall.Success : ScmMutationCall.Failure(LastError());
    }

    public ScmPrivilegeActivation EnableRestorePrivilege()
    {
        var thread = GetCurrentThread();
        if (OpenThreadToken(thread, TokenQuery, true, out var existingThreadToken))
        {
            existingThreadToken.Dispose();
            return new(ScmMutationCall.Failure(ErrorAlreadyImpersonating), null);
        }
        var threadTokenError = LastError();
        if (threadTokenError != ErrorNoToken)
            return new(ScmMutationCall.Failure(threadTokenError), null);
        if (!ImpersonateSelf(SecurityImpersonation))
            return new(ScmMutationCall.Failure(LastError()), null);

        SafeAccessTokenHandle? token = null;
        var ownsImpersonation = true;
        try
        {
            if (!OpenThreadToken(thread, TokenQuery | TokenAdjustPrivileges, true, out token))
                return new(ScmMutationCall.Failure(LastError()), null);
            if (!LookupPrivilegeValueW(null, SeRestorePrivilege, out var luid))
                return new(ScmMutationCall.Failure(LastError()), null);

            var enabled = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privilege = new LuidAndAttributes { Luid = luid, Attributes = SePrivilegeEnabled },
            };
            var previous = default(TokenPrivileges);
            if (!AdjustTokenPrivileges(token, false, ref enabled, checked((uint)Marshal.SizeOf<TokenPrivileges>()),
                    out previous, out _))
                return new(ScmMutationCall.Failure(LastError()), null);

            var adjustmentError = LastError();
            if (adjustmentError == ErrorNotAllAssigned)
            {
                if (previous.PrivilegeCount > 0)
                    _ = AdjustTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero);
                return new(ScmMutationCall.Failure(ErrorNotAllAssigned), null);
            }

            var lease = new RestorePrivilegeLease(token, previous);
            token = null!;
            ownsImpersonation = false;
            return new(ScmMutationCall.Success, lease);
        }
        finally
        {
            token?.Dispose();
            if (ownsImpersonation) RevertOrFailFast("SeRestorePrivilege setup failed before its lease was transferred.");
        }
    }

    public ScmMutationCall SetServiceSecurity(ICoordinatorServiceScmHandle handle, string sddl, uint securityInformation)
    {
        var service = RequireHandle(handle);
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return SetServiceObjectSecurity(service, securityInformation, buffer)
                ? ScmMutationCall.Success : ScmMutationCall.Failure(LastError());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public ScmMutationCall RestorePrivilege(ICoordinatorServicePrivilegeLease lease) => RequirePrivilegeLease(lease).Restore();

    public ScmMutationCall SetServiceSidType(ICoordinatorServiceScmHandle handle, uint serviceSidType)
    {
        var service = RequireHandle(handle);
        var info = new ServiceSidInfo { ServiceSidType = serviceSidType };
        return ChangeServiceConfig2W(service, ServiceConfigSidInfo, ref info)
            ? ScmMutationCall.Success : ScmMutationCall.Failure(LastError());
    }

    public ServiceObservation ObserveService(ICoordinatorServiceScmHandle handle, InstallationSpec spec)
    {
        var service = RequireHandle(handle);
        var observed = new ServiceObservation("unavailable") { ServiceName = spec.ServiceName };
        try
        {
            var config = QueryBuffer((IntPtr buffer, uint size, out uint needed) =>
                QueryServiceConfigW(service, buffer, size, out needed), 8192);
            try { observed = CoordinatorServiceInspection.ParseConfiguration(observed, config.Pointer, config.Length); }
            finally { Marshal.FreeHGlobal(config.Pointer); }

            var sid = QueryBuffer((IntPtr buffer, uint size, out uint needed) =>
                QueryServiceConfig2W(service, ServiceConfigSidInfo, buffer, size, out needed), 8192);
            try
            {
                if (sid.Length != sizeof(uint)) throw new InvalidDataException("SCM returned an incomplete service SID type.");
                observed = observed with { ServiceSidType = unchecked((uint)Marshal.ReadInt32(sid.Pointer)) };
            }
            finally { Marshal.FreeHGlobal(sid.Pointer); }

            var security = QueryBuffer((IntPtr buffer, uint size, out uint needed) =>
                QueryServiceObjectSecurity(service, 0x00000007, buffer, size, out needed), 131_072);
            try
            {
                var bytes = new byte[checked((int)security.Length)];
                Marshal.Copy(security.Pointer, bytes, 0, bytes.Length);
                observed = CoordinatorServiceInspection.ParseSecurity(observed, bytes);
            }
            finally { Marshal.FreeHGlobal(security.Pointer); }

            var status = QueryBuffer((IntPtr buffer, uint size, out uint needed) =>
                QueryServiceStatusEx(service, 0, buffer, size, out needed), 8192);
            try
            {
                var bytes = new byte[checked((int)status.Length)];
                Marshal.Copy(status.Pointer, bytes, 0, bytes.Length);
                observed = CoordinatorServiceInspection.ParseStatus(observed, bytes);
            }
            finally { Marshal.FreeHGlobal(status.Pointer); }
            return observed;
        }
        catch (Win32Exception error)
        {
            return CoordinatorServiceInspection.Failure(observed, error.NativeErrorCode, "read back created service");
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException or
            DllNotFoundException or EntryPointNotFoundException)
        {
            return observed with { State = "unavailable", Error = "InvalidServiceObservation", Detail = error.Message };
        }
    }

    private static ServiceHandle RequireHandle(ICoordinatorServiceScmHandle handle) => handle as ServiceHandle ??
        throw new ArgumentException("The SCM handle was not created by this backend.", nameof(handle));

    private static RestorePrivilegeLease RequirePrivilegeLease(ICoordinatorServicePrivilegeLease lease) =>
        lease as RestorePrivilegeLease ?? throw new ArgumentException("The privilege lease was not created by this backend.", nameof(lease));

    private static uint LastError() => unchecked((uint)Marshal.GetLastWin32Error());

    private delegate bool ServiceQuery(IntPtr buffer, uint size, out uint needed);

    private static (IntPtr Pointer, uint Length) QueryBuffer(ServiceQuery query, uint maximum)
    {
        if (query(IntPtr.Zero, 0, out var needed)) throw new InvalidDataException("SCM query unexpectedly accepted an empty buffer.");
        var error = LastError();
        if (error != ErrorInsufficientBuffer) throw new Win32Exception(unchecked((int)error));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (needed == 0 || needed > maximum) throw new InvalidDataException("SCM query buffer size is outside its limit.");
            var size = needed;
            var buffer = Marshal.AllocHGlobal(checked((int)size));
            var retained = false;
            try
            {
                if (query(buffer, size, out needed))
                {
                    if (needed == 0 || needed > size) throw new InvalidDataException("SCM query returned an invalid result size.");
                    retained = true;
                    return (buffer, needed);
                }
                error = LastError();
                if (error != ErrorInsufficientBuffer) throw new Win32Exception(unchecked((int)error));
            }
            finally { if (!retained) Marshal.FreeHGlobal(buffer); }
        }
        throw new InvalidDataException("SCM configuration kept changing during readback.");
    }

    private sealed class RestorePrivilegeLease(SafeAccessTokenHandle token, TokenPrivileges previous)
        : ICoordinatorServicePrivilegeLease
    {
        private bool reverted;
        private bool disposed;
        private ScmMutationCall restoreResult = ScmMutationCall.Success;

        internal ScmMutationCall Restore()
        {
            if (reverted) return restoreResult;
            if (disposed || token.IsClosed) return ScmMutationCall.Failure(6, terminalFailClosed: true);

            if (!AdjustTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero))
                restoreResult = ScmMutationCall.Failure(LastError());
            else
            {
                var error = LastError();
                if (error == ErrorNotAllAssigned) restoreResult = ScmMutationCall.Failure(error);
            }

            // The token is thread-scoped. Even if restoring its privilege state
            // failed, reverting the thread removes it from all subsequent work.
            if (!RevertToSelf())
            {
                var error = Marshal.GetLastWin32Error();
                Environment.FailFast("TerminalFailClosed: SeRestorePrivilege impersonation could not be reverted; terminating helper. Win32:" +
                    error.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            reverted = true;
            return restoreResult;
        }

        public void Dispose()
        {
            if (disposed) return;
            _ = Restore();
            disposed = true;
            token.Dispose();
        }
    }

    private static void RevertOrFailFast(string message)
    {
        if (!RevertToSelf())
        {
            var error = Marshal.GetLastWin32Error();
            Environment.FailFast("TerminalFailClosed: " + message + " Win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        internal uint LowPart;
        internal int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes
    {
        internal Luid Luid;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        internal uint PrivilegeCount;
        internal LuidAndAttributes Privilege;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceSidInfo
    {
        internal uint ServiceSidType;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid, ICoordinatorServiceScmHandle
    {
        internal InstallationSpec? CreatedSpec { get; set; }
        internal ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
        out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateSelf(int impersonationLevel);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, out TokenPrivileges previousState, out uint returnLength);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle CreateServiceW(ServiceHandle manager, string serviceName, string displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl, string binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string serviceStartName, string? password);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(ServiceHandle service, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig2W(ServiceHandle service, uint infoLevel, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceObjectSecurity(ServiceHandle service, uint information, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, uint level, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceObjectSecurity(ServiceHandle service, uint securityInformation, IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(ServiceHandle service, uint infoLevel, ref ServiceSidInfo info);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(ServiceHandle service, uint argumentCount, IntPtr arguments);
}
