using System.Collections.Concurrent;
using AgentLauncher.Host.Authority;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceDispatcherChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(6);

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 service dispatcher refuses SCM connection failure without console activation", evidence =>
        {
            foreach (var error in new[] { 1063u, 5u })
            {
                var backend = new FakeBackend { DispatchError = error };
                var activations = 0;
                var exit = CoordinatorServiceDispatcher.Run(_ => { activations++; return new Lease(); }, backend);
                Require(exit == 20 && activations == 0 && backend.RegisterCalls == 0 && backend.Statuses.IsEmpty,
                    "A failed SCM connection activated a console authority or lost its stable failure exit.");
                Require(backend.DispatchName == "ChipDeck.Coordinator.v1", "The dispatcher used a nonfixed service name.");
            }
            evidence["connectionFailureActivationCount"] = 0;
        });
        Check("F06 service dispatcher refuses handler registration failure before activation", evidence =>
        {
            var backend = new FakeBackend { RegisterError = 5 };
            var activations = 0;
            var exit = CoordinatorServiceDispatcher.Run(_ => { activations++; return new Lease(); }, backend);
            Require(exit == 21 && activations == 0 && backend.Statuses.IsEmpty && backend.RegisterCalls == 1,
                "Handler registration failure published status or activated the authority.");
            Require(backend.RegisterName == "ChipDeck.Coordinator.v1", "A different service handler was registered.");
            evidence["exitCode"] = exit;
        });
        Check("F06 service dispatcher retains activation until stop and disposes before stopped", evidence =>
        {
            var backend = new FakeBackend();
            using var activated = new ManualResetEventSlim();
            var lease = new Lease();
            CancellationToken token = default;
            backend.OnPublish = status =>
            {
                if (status.CurrentState == 1) Require(lease.DisposeCalls == 1, "STOPPED preceded owned authority teardown.");
            };
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(cancellation =>
            {
                token = cancellation;
                activated.Set();
                return lease;
            }, backend));
            try
            {
                Await(activated, "The service did not activate.");
                Require(!run.IsCompleted && lease.DisposeCalls == 0, "RUNNING did not retain its authority lease.");
                var running = backend.Statuses.Last();
                Require(running.ServiceType == 0x10 && running.CurrentState == 4 && running.ControlsAccepted == 5 &&
                    running.CheckPoint == 0 && running.WaitHint == 0 && running.Win32ExitCode == 0,
                    "RUNNING was not a stable own-process STOP/SHUTDOWN status suitable for identity proof.");
                Require(backend.Send(128) == 120 && backend.Send(2) == 120,
                    "The service accepted custom or pause controls.");
                Require(backend.Send(1) == 0 && Complete(run) == 0 && token.IsCancellationRequested && lease.DisposeCalls == 1,
                    "STOP did not cancel and release exactly the original lease.");
                Require(States(backend).SequenceEqual(new uint[] { 2, 4, 3, 1 }), "The normal SCM lifecycle order differs.");
                var pending = backend.Statuses.Where(status => status.CurrentState is 2 or 3).ToArray();
                Require(pending.All(status => status.ControlsAccepted == 0 && status.CheckPoint > 0 && status.WaitHint > 0),
                    "A pending status accepted controls or omitted checkpoint/wait hint.");
                var count = backend.Statuses.Count;
                Require(backend.Send(1) == 0 && backend.Send(5) == 0 && backend.Send(4) == 0 && backend.Statuses.Count == count,
                    "A late control published native status after final STOPPED.");
                evidence["states"] = States(backend);
                evidence["disposeCalls"] = lease.DisposeCalls;
            }
            finally { backend.Send(1); }
        });
        Check("F06 service dispatcher initialization failure stops with service specific error", evidence =>
        {
            var backend = new FakeBackend();
            var exit = CoordinatorServiceDispatcher.Run(_ => throw new InvalidOperationException("fixture initialization failure"), backend);
            Require(exit == 23 && States(backend).SequenceEqual(new uint[] { 2, 4, 3, 1 }),
                "Initialization failure escaped the service callback or skipped orderly stop.");
            RequireFailureStatus(backend, 23);
            evidence["exitCode"] = exit;
        });
        Check("F06 service dispatcher status publication failure cannot activate authority", evidence =>
        {
            foreach (var failedState in new[] { 2u, 4u })
            {
                var backend = new FakeBackend { FailStatus = failedState };
                var activations = 0;
                var exit = CoordinatorServiceDispatcher.Run(_ => { activations++; return new Lease(); }, backend);
                Require(exit == 22 && activations == 0 && backend.Statuses.Count(status => status.CurrentState == 1) == 1,
                    "A failed startup status activated the authority or retried final STOPPED.");
                RequireFailureStatus(backend, 22);
            }
            evidence["rejectedStartupStates"] = new uint[] { 2, 4 };
        });
        Check("F06 service dispatcher concurrent stop waits for in flight activation before disposal", evidence =>
        {
            var backend = new FakeBackend();
            using var activated = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var cancelled = new ManualResetEventSlim();
            var lease = new Lease();
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(token =>
            {
                using var registration = token.Register(() => cancelled.Set());
                activated.Set();
                Await(release, "The blocked fixture activation was not released.");
                Require(lease.DisposeCalls == 0, "The authority was disposed while activation still owned it.");
                return lease;
            }, backend));
            try
            {
                Await(activated, "The blocked activation did not begin.");
                Parallel.For(0, 12, index => Require(backend.Send(index % 2 == 0 ? 1u : 5u) == 0,
                    "A duplicate stop was rejected or threw through the native handler."));
                Await(cancelled, "STOP did not cancel in-flight activation.");
                Await(backend.StopPending, "STOP_PENDING was not published while activation drained.");
                Require(!run.IsCompleted && lease.DisposeCalls == 0 && !States(backend).Contains(1u),
                    "An in-flight activation was abandoned as stopped.");
                release.Set();
                Require(Complete(run) == 0 && lease.DisposeCalls == 1 && backend.Statuses.Count(status => status.CurrentState == 1) == 1,
                    "Concurrent STOP/SHUTDOWN disposed twice or published STOPPED more than once.");
                evidence["disposeCalls"] = lease.DisposeCalls;
            }
            finally { release.Set(); backend.Send(1); }
        });
        Check("F06 service dispatcher cancelled initializer stops without initialization failure", evidence =>
        {
            var backend = new FakeBackend();
            using var activated = new ManualResetEventSlim();
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(token =>
            {
                activated.Set();
                Require(token.WaitHandle.WaitOne(Deadline), "The initializer did not receive service cancellation.");
                // The runtime translates a proof refusal caused by STOP_PENDING
                // into this cancellation after cleaning its partial ownership.
                throw new OperationCanceledException(token);
            }, backend));
            try
            {
                Await(activated, "Cancellation fixture did not activate.");
                backend.Send(1);
                Require(Complete(run) == 0 && backend.Statuses.Last().Win32ExitCode == 0 &&
                    States(backend).SequenceEqual(new uint[] { 2, 4, 3, 1 }),
                    "A cooperatively cancelled initializer was classified as service initialization failure.");
                evidence["exitCode"] = 0;
            }
            finally { backend.Send(1); }
        });
        Check("F06 service dispatcher stop during running publication prevents activation", evidence =>
        {
            var backend = new FakeBackend();
            var activations = 0;
            backend.OnPublish = status => { if (status.CurrentState == 4) Require(backend.Send(1) == 0, "Reentrant STOP failed."); };
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(_ => { activations++; return new Lease(); }, backend));
            Require(Complete(run) == 0 && activations == 0 && States(backend).SequenceEqual(new uint[] { 2, 4, 3, 1 }),
                "A reentrant RUNNING publication stop deadlocked or started a new authority.");
            evidence["activations"] = activations;
        });
        Check("F06 service dispatcher interrogate reports current status without lifecycle regression", evidence =>
        {
            var backend = new FakeBackend();
            using var activated = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var lease = new Lease();
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(token =>
            {
                activated.Set();
                Await(release, "Interrogate fixture was not released.");
                return lease;
            }, backend));
            try
            {
                Await(activated, "Interrogate fixture did not activate.");
                var before = backend.Statuses.Count;
                Require(backend.Send(4) == 0, "RUNNING interrogate failed.");
                WaitUntil(() => backend.Statuses.Count > before, "Interrogate did not report current RUNNING status.");
                Require(backend.Statuses.Last().CurrentState == 4, "RUNNING interrogate changed lifecycle state.");
                backend.Send(1);
                Await(backend.StopPending, "Interrogate fixture did not enter STOP_PENDING.");
                before = backend.Statuses.Count;
                Require(backend.Send(4) == 0, "STOP_PENDING interrogate failed.");
                WaitUntil(() => backend.Statuses.Count > before, "Interrogate did not report current STOP_PENDING status.");
                Require(backend.Statuses.Last().CurrentState == 3, "STOP_PENDING interrogate regressed lifecycle state.");
                release.Set();
                Require(Complete(run) == 0 && lease.DisposeCalls == 1, "Interrogate changed stop completion.");
                evidence["states"] = States(backend);
            }
            finally { release.Set(); backend.Send(1); }
        });
        Check("F06 service dispatcher idle identity failure tears down before stopped", evidence =>
        {
            var backend = new FakeBackend();
            var lease = new Lease();
            var verifications = 0;
            backend.OnPublish = status =>
            {
                if (status.CurrentState == 1) Require(lease.DisposeCalls == 1, "Identity failure published STOPPED before teardown.");
            };
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(_ => lease, backend, owned =>
            {
                Require(ReferenceEquals(owned, lease) && lease.DisposeCalls == 0, "Identity verification used a different or disposed authority.");
                Interlocked.Increment(ref verifications);
                throw new InvalidOperationException("fixture identity changed");
            }));
            try
            {
                Require(Complete(run) == 25 && verifications == 1 && lease.DisposeCalls == 1,
                    "Idle service identity failure did not close exactly its original authority.");
                RequireFailureStatus(backend, 25);
                evidence["verifications"] = verifications;
            }
            finally { backend.Send(1); }
        });
        Check("F06 service dispatcher teardown failure remains nonzero and stopped is not retried", evidence =>
        {
            var backend = new FakeBackend();
            using var activated = new ManualResetEventSlim();
            var lease = new Lease { ThrowOnDispose = true };
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(_ => { activated.Set(); return lease; }, backend));
            try
            {
                Await(activated, "Teardown fixture did not activate.");
                backend.Send(5);
                Require(Complete(run) == 24 && lease.DisposeCalls == 1 && backend.Statuses.Count(status => status.CurrentState == 1) == 1,
                    "Teardown failure escaped the service callback or retried disposal/STOPPED.");
                RequireFailureStatus(backend, 24);
                evidence["disposeCalls"] = lease.DisposeCalls;
            }
            finally { backend.Send(1); }
        });
        Check("F06 service dispatcher native boundary failures never escape callbacks", evidence =>
        {
            var backend = new FakeBackend { ThrowStatus = 4 };
            var activations = 0;
            var exit = CoordinatorServiceDispatcher.Run(_ => { activations++; return new Lease(); }, backend);
            Require(exit == 22 && activations == 0 && backend.Statuses.Count(status => status.CurrentState == 1) == 1,
                "A status adapter exception crossed ServiceMain or activated the authority.");
            evidence["exitCode"] = exit;
        });
        Check("F06 service dispatcher failed final status is attempted once after owned teardown", evidence =>
        {
            var backend = new FakeBackend { FailStatus = 1 };
            using var activated = new ManualResetEventSlim();
            var lease = new Lease();
            var run = Task.Run(() => CoordinatorServiceDispatcher.Run(_ => { activated.Set(); return lease; }, backend));
            try
            {
                Await(activated, "Final-status fixture did not activate.");
                backend.Send(1);
                Require(Complete(run) == 22 && lease.DisposeCalls == 1 && backend.Statuses.Count(status => status.CurrentState == 1) == 1,
                    "A failed final SetServiceStatus was retried or lost teardown/failure evidence.");
                var count = backend.Statuses.Count;
                backend.Send(4);
                Require(backend.Statuses.Count == count, "A late interrogate retried a failed STOPPED publication.");
                evidence["finalStatusAttempts"] = 1;
            }
            finally { backend.Send(1); }
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?> { ["syntheticSoftwareEvidence"] = true, ["nativeServiceStarted"] = false };
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static uint[] States(FakeBackend backend) => backend.Statuses.Select(status => status.CurrentState).ToArray();
    private static void RequireFailureStatus(FakeBackend backend, uint expected)
    {
        var stopped = backend.Statuses.Last();
        Require(stopped.CurrentState == 1 && stopped.Win32ExitCode == 1066 && stopped.ServiceSpecificExitCode == expected &&
            stopped.ControlsAccepted == 0 && stopped.CheckPoint == 0 && stopped.WaitHint == 0,
            "Final stopped status omitted the stable service-specific failure identity.");
    }
    private static int Complete(Task<int> task)
    {
        Require(task.Wait(Deadline), "The isolated dispatcher did not finish within its deadline.");
        return task.GetAwaiter().GetResult();
    }
    private static void Await(ManualResetEventSlim signal, string message) => Require(signal.Wait(Deadline), message);
    private static void WaitUntil(Func<bool> completed, string message)
    {
        Require(SpinWait.SpinUntil(completed, Deadline), message);
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Lease : IDisposable
    {
        private int disposeCalls;
        internal int DisposeCalls => Volatile.Read(ref disposeCalls);
        internal bool ThrowOnDispose { get; init; }
        public void Dispose()
        {
            Interlocked.Increment(ref disposeCalls);
            if (ThrowOnDispose) throw new InvalidOperationException("fixture teardown failure");
        }
    }

    private sealed class FakeBackend : ICoordinatorServiceDispatcherBackend
    {
        private Func<uint, uint>? handler;
        internal uint DispatchError { get; init; }
        internal uint RegisterError { get; init; }
        internal uint FailStatus { get; init; }
        internal uint ThrowStatus { get; init; }
        internal string? DispatchName { get; private set; }
        internal string? RegisterName { get; private set; }
        internal int RegisterCalls { get; private set; }
        internal ConcurrentQueue<CoordinatorServiceStatus> Statuses { get; } = new();
        internal ManualResetEventSlim StopPending { get; } = new();
        internal Action<CoordinatorServiceStatus>? OnPublish { get; set; }

        public uint Dispatch(string serviceName, Action serviceMain)
        {
            DispatchName = serviceName;
            if (DispatchError != 0) return DispatchError;
            serviceMain();
            return 0;
        }
        public uint Register(string serviceName, Func<uint, uint> controlHandler, out IntPtr statusHandle)
        {
            RegisterName = serviceName;
            RegisterCalls++;
            handler = controlHandler;
            statusHandle = RegisterError == 0 ? new IntPtr(17) : IntPtr.Zero;
            return RegisterError;
        }
        public uint Publish(IntPtr statusHandle, CoordinatorServiceStatus status)
        {
            Require(statusHandle == new IntPtr(17), "Status publication lost its original SCM status handle.");
            Statuses.Enqueue(status);
            if (status.CurrentState == 3) StopPending.Set();
            OnPublish?.Invoke(status);
            if (ThrowStatus == status.CurrentState) throw new InvalidOperationException("fixture status failure");
            return FailStatus == status.CurrentState ? 6u : 0;
        }
        internal uint Send(uint control) => Volatile.Read(ref handler)?.Invoke(control) ?? 1061u;
    }
}
