using System.Collections.Immutable;
using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Processes;

internal sealed record RootProcessClaim(string ClaimId, RootOwnerBinding Owner, string OperationId,
    ProcessEvidence Process, string State, ImmutableArray<string> ExecutionResourceClaimIds, bool WorkspaceWriter, TerminalTarget? Terminal = null);

// The authority keeps both handles until the exact leaf is verified empty. The durable PID is evidence, never a stop target.
internal sealed class RootProcess : IDisposable
{
    private readonly object sync = new();
    private readonly HostedProcess process;
    private readonly Job leaf;
    private bool resumeAttempted;
    private bool stopping;
    private bool stopped;
    private bool disposed;

    private RootProcess(HostedProcess process, Job leaf, RootProcessClaim claim)
    {
        this.process = process;
        this.leaf = leaf;
        Claim = claim;
    }

    internal RootProcessClaim Claim { get; }

    internal (bool ParentExited, int? ExitCode, bool JobEmpty) Observe()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var exit = process.ObserveExit();
            return (exit.ParentExited, exit.ExitCode, leaf.Members().Length == 0);
        }
    }

    internal static RootProcess Prepare(RootOwnerBinding owner, ProcessEvidence authority, string operationId,
        CommandSpec command, string cwd, IReadOnlyList<Job> ancestors, string executableDigest, ChildStdio? stdio,
        ImmutableArray<string> executionResourceClaimIds, bool workspaceWriter)
    {
        var leaf = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-RootProcess-" + Guid.NewGuid().ToString("N"));
        HostedProcess? process = null;
        try
        {
            process = HostedProcess.Prepare(command, cwd, [.. ancestors, leaf], executableDigest, stdio: stdio);
            return new(process, leaf, Identify(process, owner, authority, operationId, executionResourceClaimIds, workspaceWriter));
        }
        catch
        {
            try { process?.Dispose(); }
            finally { leaf.Dispose(); }
            throw;
        }
    }

    internal static RootProcessClaim Identify(HostedProcess process, RootOwnerBinding owner, ProcessEvidence authority,
        string operationId, ImmutableArray<string> resourceIds, bool workspaceWriter, TerminalTarget? terminal = null)
    {
        var evidence = NativeIdentity.Inspect(process.ProcessId);
        if (evidence.UserSid != owner.UserSid || evidence.LogonSessionId != authority.LogonSessionId ||
            evidence.BootIdentity != authority.BootIdentity ||
            !evidence.Identity.ExecutableDigest.Equals(process.ExecutableDigest, StringComparison.OrdinalIgnoreCase) ||
            evidence.CreationFileTime != process.CreationTime.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new ContractError("OwnerIdentityMismatch");
        return new(process.ClaimId, owner, operationId, evidence, "registered", resourceIds, workspaceWriter, terminal);
    }

    internal void Resume()
    {
        lock (sync)
        {
            if (stopping || disposed) throw new ContractError("OwnerRecoveryRequired");
            if (resumeAttempted) throw new ContractError("OperationConflict");
            resumeAttempted = true;
            try { process.Resume(); }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
            { throw HostAuthority.Recovery(); }
        }
    }

    internal void Stop(long start, TimeSpan timeout)
    {
        lock (sync)
        {
            if (stopped) return;
            ObjectDisposedException.ThrowIf(disposed, this);
            stopping = true;
            if (leaf.Members().Length != 0) Native.Check(Native.TerminateJobObject(leaf.Handle, 1));
            while (leaf.Members().Length != 0)
            {
                if (Stopwatch.GetElapsedTime(start) >= timeout) throw HostAuthority.Recovery();
                Thread.Sleep(10);
            }
            stopped = true;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (stopped) process.DisposeAfterJobDrain();
                else process.Dispose();
            }
            finally { leaf.Dispose(); }
        }
    }
}
