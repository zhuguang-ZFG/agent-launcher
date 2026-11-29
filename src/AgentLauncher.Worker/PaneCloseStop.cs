using System.Runtime.InteropServices;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

// Register only after the caller owns the durable claim. A duplicate pane must never stop its original.
internal sealed class PaneCloseStop : IDisposable
{
    private delegate bool Handler(uint signal);
    private readonly Handler handler;
    public PaneCloseStop(Guid attempt)
    {
        handler=signal=>
        {
            if(signal is not (2 or 5 or 6))return false; // Ctrl+C / Ctrl+Break remain ordinary interrupts.
            try
            {
                // Save an identity-bound inbox first: the console's OS shutdown deadline can expire while
                // the independent monitor is restarting. Only the monitor will change ledger authority.
                var book=Store.Read<Ledger>(Store.FilePath("control.json"));
                var entry=book?.Entries.SingleOrDefault(e=>e.Plan.Id==attempt);
                if(entry is null||entry.Plan.Kind!="agent"||entry.Digest!=Store.Digest(entry.Plan))return false;
                ExecutionSupport.RequireLocal(entry.Plan);
                Store.Save(Store.FilePath(Path.Combine("attempts",attempt.ToString("N"),"stop-request.json")),new AttemptStopIntent(attempt,entry.Digest,DateTimeOffset.UtcNow));
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                Ipc.EnsureAsync(new("stop",Guid.NewGuid(),Attempt:attempt,Digest:entry.Digest),timeout.Token).GetAwaiter().GetResult();
            }
            catch(Exception error)when(error is not OutOfMemoryException){/* Durable inbox remains for monitor restart. */}
            return false;
        };
        Native.Check(SetConsoleCtrlHandler(handler,true));
    }
    public void Dispose(){SetConsoleCtrlHandler(handler,false);GC.KeepAlive(handler);}
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(Handler handler,[MarshalAs(UnmanagedType.Bool)] bool add);
}
