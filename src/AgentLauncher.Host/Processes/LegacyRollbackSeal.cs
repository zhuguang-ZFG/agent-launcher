using AgentLauncher.Host.Authority;

namespace AgentLauncher.Host.Processes;

// After the bridge monitor exits, hold the enrolled ledger and monitor identity so a package that
// ignores ownership file names cannot install a pre-enrollment book or publish a new pid.
// The original pipe name is not occupied here. A server that never accepts connections makes
// ConnectAsync ignore its cancellation token and stalls the caller indefinitely.
internal sealed class LegacyRollbackSeal : IDisposable
{
    private readonly object gate = new();
    private readonly ManualResetEventSlim ready = new(false);
    private readonly ManualResetEventSlim release = new(false);
    private readonly CancellationTokenSource cancel = new();
    private readonly Thread worker;
    private FileStream? ledger;
    private FileStream? pid;
    private Exception? fault;
    private bool disposed;

    internal LegacyRollbackSeal(ProcessEvidence monitor, string scopeRoot)
    {
        var witness = NativeIdentity.ExitWitness.Capture(monitor);
        worker = new Thread(() => Hold(witness, scopeRoot)) { IsBackground = true, Name = "legacy-rollback-seal" };
        worker.Start();
    }

    internal void Wait(TimeSpan timeout)
    {
        if (!ready.Wait(timeout)) throw new IOException("The exited bridge did not seal the enrolled ledger before the deadline.");
        if (fault is not null) throw new IOException("The exited bridge could not seal the enrolled ledger.", fault);
    }

    private void Hold(NativeIdentity.ExitWitness witness, string scopeRoot)
    {
        FileStream? ledgerStream = null;
        FileStream? pidStream = null;
        try
        {
            using (witness)
                if (!witness.WaitUntilExited(cancel.Token) || cancel.IsCancellationRequested) return;
            if (cancel.IsCancellationRequested) return;
            ledgerStream = OpenSharedRead(Path.Combine(scopeRoot, "control.json"));
            pidStream = OpenSharedRead(Path.Combine(scopeRoot, "monitor-pid.json"));
            lock (gate)
            {
                if (disposed || cancel.IsCancellationRequested) return;
                ledger = ledgerStream;
                pid = pidStream;
                ledgerStream = null;
                pidStream = null;
            }
            ready.Set();
            release.Wait();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is OperationCanceledException || cancel.IsCancellationRequested) return;
            fault = error;
            ready.Set();
        }
        finally
        {
            ledgerStream?.Dispose();
            pidStream?.Dispose();
            lock (gate) ReleaseHandles();
        }
    }

    private FileStream OpenSharedRead(string path)
    {
        var started = Environment.TickCount64;
        while (true)
        {
            if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel.Token);
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (IOException) when (Environment.TickCount64 - started < 2000) { Thread.Sleep(20); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cancel.Cancel();
            release.Set();
        }
        var finished = worker.Join(TimeSpan.FromSeconds(5));
        lock (gate) ReleaseHandles();
        if (!finished) throw new IOException("The rollback seal did not release.");
        ready.Dispose();
        release.Dispose();
        cancel.Dispose();
    }

    private void ReleaseHandles()
    {
        ledger?.Dispose();
        ledger = null;
        pid?.Dispose();
        pid = null;
    }
}
