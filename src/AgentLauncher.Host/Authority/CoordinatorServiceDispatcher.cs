using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentLauncher.Host.Authority;

internal readonly record struct CoordinatorServiceStatus(uint ServiceType, uint CurrentState, uint ControlsAccepted,
    uint Win32ExitCode, uint ServiceSpecificExitCode, uint CheckPoint, uint WaitHint);

// The isolated test kernel can replace only the SCM boundary. Production always
// constructs the private native backend, with no selectable service or console mode.
internal interface ICoordinatorServiceDispatcherBackend
{
    uint Dispatch(string serviceName, Action serviceMain);
    uint Register(string serviceName, Func<uint, uint> controlHandler, out IntPtr statusHandle);
    uint Publish(IntPtr statusHandle, CoordinatorServiceStatus status);
}

internal static class CoordinatorServiceDispatcher
{
    // These local exits are also reported through SERVICE_SPECIFIC_ERROR (1066).
    private const int DispatcherFailure = 20;
    private const int RegistrationFailure = 21;
    private const int StatusFailure = 22;
    private const int ActivationFailure = 23;
    private const int TeardownFailure = 24;
    private const int VerificationFailure = 25;
    private const int CallbackFailure = 26;

    internal static int Run(Func<CancellationToken, IDisposable> activate, Action<IDisposable>? verify = null)
    {
        ArgumentNullException.ThrowIfNull(activate);
        if (!OperatingSystem.IsWindows()) return DispatcherFailure;
        return Run(activate, new NativeBackend(), verify);
    }

    internal static int Run(Func<CancellationToken, IDisposable> activate, ICoordinatorServiceDispatcherBackend backend,
        Action<IDisposable>? verify = null)
    {
        ArgumentNullException.ThrowIfNull(activate);
        ArgumentNullException.ThrowIfNull(backend);
        using var lifetime = new Lifetime(activate, verify, backend);
        try
        {
            var error = backend.Dispatch(CoordinatorServiceInspection.ServiceName, lifetime.ServiceMain);
            // In particular, ERROR_FAILED_SERVICE_CONTROLLER_CONNECT (1063)
            // never causes activation outside SCM or an interactive fallback.
            return error == 0 && lifetime.Entered ? lifetime.ExitCode : DispatcherFailure;
        }
        catch (Exception) { return DispatcherFailure; }
    }

    private sealed class Lifetime(Func<CancellationToken, IDisposable> activate, Action<IDisposable>? verify,
        ICoordinatorServiceDispatcherBackend backend) : IDisposable
    {
        private readonly AutoResetEvent changed = new(false);
        private readonly CancellationTokenSource cancellation = new();
        private IntPtr statusHandle;
        private int entered;
        private int stopRequested;
        private int interrogateRequested;
        private int terminal;
        private int exitCode;
        private CoordinatorServiceStatus current;

        internal bool Entered => Volatile.Read(ref entered) != 0;
        internal int ExitCode => Volatile.Read(ref exitCode);

        // This is the sole status publisher and sole owner of the runtime lease.
        // HandlerEx only records controls; native calls never occur under a lock.
        internal void ServiceMain()
        {
            if (Interlocked.Exchange(ref entered, 1) != 0) return;
            Task<IDisposable?>? activation = null;
            Task? cancellationCallbacks = null;
            IDisposable? owned = null;
            var stopPending = false;
            try
            {
                if (backend.Register(CoordinatorServiceInspection.ServiceName, Control, out statusHandle) != 0 || statusHandle == IntPtr.Zero)
                {
                    Fail(RegistrationFailure);
                    return;
                }
                if (!Publish(Status(2)) || StopRequested) return;
                // SCM RUNNING is needed to obtain OS process proof. It grants no
                // authority-ready or execution-ready assertion to any client.
                if (!Publish(Status(4)) || StopRequested) return;
                activation = Task.Run<IDisposable?>(() => cancellation.IsCancellationRequested || StopRequested ? null :
                    activate(cancellation.Token) ?? throw new InvalidOperationException("Service activation returned no lifetime lease."));
                var lastVerification = Stopwatch.GetTimestamp();
                while (!StopRequested)
                {
                    if (activation.IsCompleted && owned is null)
                    {
                        try { owned = activation.GetAwaiter().GetResult(); }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                        catch (Exception) { Fail(ActivationFailure); break; }
                    }
                    if (Interlocked.Exchange(ref interrogateRequested, 0) != 0 && !Publish(current)) break;
                    if (owned is not null && verify is not null && !StopRequested &&
                        Stopwatch.GetElapsedTime(lastVerification) >= TimeSpan.FromSeconds(1))
                    {
                        try { verify(owned); }
                        catch (Exception) { Fail(VerificationFailure); break; }
                        lastVerification = Stopwatch.GetTimestamp();
                    }
                    changed.WaitOne(100);
                }
            }
            catch (Exception) { Fail(CallbackFailure); }
            finally
            {
                // Cancellation is marked before STOP_PENDING so an in-flight
                // identity observation can distinguish an ordinary service stop.
                try { cancellationCallbacks = cancellation.CancelAsync(); }
                catch (Exception) { Fail(CallbackFailure); }
                if (statusHandle != IntPtr.Zero)
                {
                    stopPending = true;
                    _ = Publish(Status(3));
                }
                if (activation is not null)
                {
                    while (!activation.IsCompleted || cancellationCallbacks is { IsCompleted: false })
                    {
                        // An activation that is still using authority cannot be
                        // abandoned or disposed by a concurrent STOP callback.
                        if (Interlocked.Exchange(ref interrogateRequested, 0) != 0 && stopPending) _ = Publish(current);
                        changed.WaitOne(100);
                    }
                    try { owned ??= activation.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    catch (Exception) { Fail(ActivationFailure); }
                }
                try { cancellationCallbacks?.GetAwaiter().GetResult(); }
                catch (Exception) { Fail(CallbackFailure); }
                try { owned?.Dispose(); }
                catch (Exception) { Fail(TeardownFailure); }
                // SetServiceStatus(STOPPED) closes SCM's RPC context. Never retry
                // it, including when the one attempted publication fails.
                Interlocked.Exchange(ref terminal, 1);
                if (statusHandle != IntPtr.Zero) _ = Publish(Status(1));
            }
        }

        private bool StopRequested => Volatile.Read(ref stopRequested) != 0;

        private uint Control(uint control)
        {
            try
            {
                if (control is not (1 or 4 or 5)) return 120; // ERROR_CALL_NOT_IMPLEMENTED
                if (Volatile.Read(ref terminal) != 0) return 0;
                if (control == 4) Interlocked.Exchange(ref interrogateRequested, 1);
                else Interlocked.Exchange(ref stopRequested, 1);
                changed.Set();
                return 0;
            }
            catch (Exception) { return 1061; } // ERROR_SERVICE_CANNOT_ACCEPT_CTRL
        }

        private CoordinatorServiceStatus Status(uint state) => new(0x10, state, state == 4 ? 5u : 0,
            state == 1 && ExitCode != 0 ? 1066u : 0, state == 1 ? unchecked((uint)ExitCode) : 0,
            state is 2 or 3 ? 1u : 0, state is 2 or 3 ? 30000u : 0);

        private bool Publish(CoordinatorServiceStatus status)
        {
            current = status;
            try
            {
                if (backend.Publish(statusHandle, status) == 0) return true;
            }
            catch (Exception) { }
            Fail(StatusFailure);
            return false;
        }

        private void Fail(int failure) => Interlocked.CompareExchange(ref exitCode, failure, 0);

        public void Dispose()
        {
            cancellation.Dispose();
            changed.Dispose();
        }
    }

    private sealed class NativeBackend : ICoordinatorServiceDispatcherBackend
    {
        // Retain both reverse-P/Invoke delegates until StartServiceCtrlDispatcher
        // returns after ServiceMain has finished, including its final STOPPED.
        private ServiceMainCallback? serviceMainCallback;
        private ControlCallback? controlCallback;

        public uint Dispatch(string serviceName, Action serviceMain)
        {
            RequireFixedName(serviceName);
            serviceMainCallback = (_, _) =>
            {
                try { serviceMain(); }
                catch (Exception) { /* No managed exception may cross ServiceMain. */ }
            };
            var name = Marshal.StringToHGlobalUni(CoordinatorServiceInspection.ServiceName);
            try
            {
                var table = new ServiceTableEntry[]
                {
                    new() { ServiceName = name, ServiceMain = Marshal.GetFunctionPointerForDelegate(serviceMainCallback) },
                    new(),
                };
                return StartServiceCtrlDispatcherW(table) ? 0 : LastError();
            }
            finally
            {
                GC.KeepAlive(serviceMainCallback);
                GC.KeepAlive(controlCallback);
                Marshal.FreeHGlobal(name);
            }
        }

        public uint Register(string serviceName, Func<uint, uint> handler, out IntPtr statusHandle)
        {
            RequireFixedName(serviceName);
            controlCallback = (control, _, _, _) =>
            {
                try { return handler(control); }
                catch (Exception) { return 1061; }
            };
            statusHandle = RegisterServiceCtrlHandlerExW(CoordinatorServiceInspection.ServiceName, controlCallback, IntPtr.Zero);
            return statusHandle != IntPtr.Zero ? 0 : LastError();
        }

        public uint Publish(IntPtr statusHandle, CoordinatorServiceStatus status)
        {
            var native = new ServiceStatus
            {
                ServiceType = status.ServiceType,
                CurrentState = status.CurrentState,
                ControlsAccepted = status.ControlsAccepted,
                Win32ExitCode = status.Win32ExitCode,
                ServiceSpecificExitCode = status.ServiceSpecificExitCode,
                CheckPoint = status.CheckPoint,
                WaitHint = status.WaitHint,
            };
            return SetServiceStatus(statusHandle, ref native) ? 0 : LastError();
        }

        private static void RequireFixedName(string serviceName)
        {
            if (serviceName != CoordinatorServiceInspection.ServiceName) throw new ArgumentException("Only the fixed coordinator service is supported.");
        }
        private static uint LastError() => unchecked((uint)Marshal.GetLastWin32Error());

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ServiceMainCallback(uint argumentCount, IntPtr arguments);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint ControlCallback(uint control, uint eventType, IntPtr eventData, IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceTableEntry
        {
            internal IntPtr ServiceName;
            internal IntPtr ServiceMain;
        }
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
        }

        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] table);
        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, ControlCallback handler, IntPtr context);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
    }
}
