using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using System.Collections.Immutable;
using System.Diagnostics;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Processes;

internal sealed record RootProcessClaim(string ClaimId, RootOwnerBinding Owner, string OperationId,
    ProcessEvidence Process, string State, ImmutableArray<string> ExecutionResourceClaimIds, bool WorkspaceWriter, TerminalTarget? Terminal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProcessEvidence? RootOwnerProcess = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalStage = null);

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
    private bool externalResumeRequired;

    private RootProcess(HostedProcess process, Job leaf, RootProcessClaim claim)
    {
        this.process = process;
        this.leaf = leaf;
        Claim = claim;
    }

    internal RootProcessClaim Claim { get; private set; }

    internal bool ResumeAttempted { get { lock (sync) return resumeAttempted; } }

    internal bool HasResumed { get { lock (sync) return process.HasResumed; } }

    internal long LeafHandleValue => leaf.Handle.DangerousGetHandle().ToInt64();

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

    internal static RootProcess PrepareExternal(RootOwnerBinding owner, ProcessEvidence rootOwnerProcess,
        ProcessEvidence authority, string operationId, CommandSpec command, string cwd, IReadOnlyList<Job> ancestors,
        string executableDigest, ChildStdio? stdio, ImmutableArray<string> executionResourceClaimIds, bool workspaceWriter)
    {
        if (NativeIdentity.Current() != rootOwnerProcess)
            throw new ContractError("OwnerIdentityMismatch");
        NativeIdentity.Verify(rootOwnerProcess);
        var process = Prepare(owner, authority, operationId, command, cwd, ancestors, executableDigest, stdio,
            executionResourceClaimIds, workspaceWriter);
        process.Claim = process.Claim with { RootOwnerProcess = rootOwnerProcess, ExternalStage = "not-started" };
        process.externalResumeRequired = true;
        return process;
    }

    internal static RootProcessClaim Identify(HostedProcess process, RootOwnerBinding owner, ProcessEvidence authority,
        string operationId, ImmutableArray<string> resourceIds, bool workspaceWriter, TerminalTarget? terminal = null)
    {
        var evidence = NativeIdentity.Inspect(process.ProcessId);
        ValidateOwnerProcess(evidence, owner, authority);
        if (!evidence.Identity.ExecutableDigest.Equals(process.ExecutableDigest, StringComparison.OrdinalIgnoreCase) ||
            evidence.CreationFileTime != process.CreationTime.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new ContractError("OwnerIdentityMismatch");
        return new(process.ClaimId, owner, operationId, evidence, "registered", resourceIds, workspaceWriter, terminal);
    }

    internal static void ValidateOwnerProcess(ProcessEvidence evidence, RootOwnerBinding owner, ProcessEvidence authority)
    {
        var expectedLogonSessionId = owner.OwnerLogonSessionId ?? authority.LogonSessionId;
        if (evidence.UserSid != owner.UserSid || evidence.LogonSessionId != expectedLogonSessionId ||
            evidence.BootIdentity != authority.BootIdentity)
            throw new ContractError("OwnerIdentityMismatch");
    }

    internal void Resume()
    {
        if (externalResumeRequired) throw new ContractError("OperationConflict");
        ResumeCore();
    }

    internal void ResumeExternalAfterIntent(RootProcessClaim authorizedIntent)
    {
        lock (sync)
        {
            if (!externalResumeRequired || authorizedIntent.Owner != Claim.Owner ||
                authorizedIntent.ClaimId != Claim.ClaimId || authorizedIntent.OperationId != Claim.OperationId ||
                authorizedIntent.Process != Claim.Process || authorizedIntent.RootOwnerProcess != Claim.RootOwnerProcess ||
                authorizedIntent.ExternalStage != "resume-intent")
                throw new ContractError("OperationConflict");
            ResumeCore();
        }
    }

    private void ResumeCore()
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

    internal void FenceExternalStop()
    {
        lock (sync)
        {
            if (!externalResumeRequired || disposed) throw new ContractError("OperationConflict");
            stopping = true;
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

// Coordinator custody is limited to the exact child query/synchronization handle and the source
// Host's leaf Job duplicated with query/terminate rights. The primary thread remains in the Host.
internal sealed class ExternalRootProcessCustody : IDisposable
{
    private const uint JobQuery = 0x0004;
    private const uint JobTerminate = 0x0008;
    private const uint KillOnJobClose = 0x2000;
    private const uint BreakawayAllowed = 0x0800;
    private const uint SilentBreakawayAllowed = 0x1000;
    private readonly SafeProcessHandle process;
    private readonly Job leaf;
    private bool disposed;
    private readonly object stopSync = new();
    private bool stopCompleted;

    private ExternalRootProcessCustody(RootProcessClaim claim, SafeProcessHandle process, Job leaf) =>
        (Claim, this.process, this.leaf) = (claim, process, leaf);

    internal RootProcessClaim Claim { get; }

    internal static ExternalRootProcessCustody Capture(ProcessEvidence authenticatedHost, ProcessEvidence authority,
        RootProcessClaim claim, long sourceJobHandle)
    {
        ArgumentNullException.ThrowIfNull(authenticatedHost);
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.RootOwnerProcess != authenticatedHost || claim.State != "registered" || claim.Terminal is not null)
            throw new ContractError("OwnerIdentityMismatch");
        RootProcess.ValidateOwnerProcess(claim.Process, claim.Owner, authority);
        var child = NativeIdentity.OpenVerifiedProcess(claim.Process);
        Job? leaf = null;
        try
        {
            using var witness = NativeIdentity.LegacyProcessWitness.Capture(authenticatedHost);
            leaf = witness.DuplicateJob(sourceJobHandle, JobQuery | JobTerminate);
            ValidateLeaf(child, leaf, claim.Process.Identity.Pid);
            var custody = new ExternalRootProcessCustody(claim, child, leaf);
            child = null!;
            leaf = null;
            return custody;
        }
        finally
        {
            child?.Dispose();
            leaf?.Dispose();
        }
    }

    internal void Stop(long start, TimeSpan timeout)
    {
        lock (stopSync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stopCompleted) return;
            var processState = Native.WaitForSingleObject(process.DangerousGetHandle(), 0);
            if (processState is not (0 or 0x00000102) ||
                processState == 0x00000102 && (!Native.IsProcessInJob(process.DangerousGetHandle(), leaf.Handle, out var member) || !member))
                throw HostAuthority.Recovery();
            if (leaf.Members().Length != 0) Native.Check(Native.TerminateJobObject(leaf.Handle, 1));
            while (leaf.Members().Length != 0)
            {
                if (Stopwatch.GetElapsedTime(start) >= timeout) throw HostAuthority.Recovery();
                Thread.Sleep(10);
            }
            stopCompleted = true;
        }
    }

    private static void ValidateLeaf(SafeProcessHandle process, Job leaf, int pid)
    {
        if (leaf.Handle.IsClosed || leaf.Handle.IsInvalid) throw new ContractError("OwnerIdentityMismatch");
        var members = leaf.Members();
        if (members.Length != 1 || members[0] != pid ||
            !Native.IsProcessInJob(process.DangerousGetHandle(), leaf.Handle, out var member) || !member)
            throw new ContractError("OwnerIdentityMismatch");
        var size = Marshal.SizeOf<Native.ExtendedLimits>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Native.QueryInformationJobObject(leaf.Handle, 9, buffer, (uint)size, IntPtr.Zero))
                throw new ContractError("OwnerIdentityMismatch");
            var flags = Marshal.PtrToStructure<Native.ExtendedLimits>(buffer).Basic.Flags;
            if ((flags & KillOnJobClose) == 0 || (flags & (BreakawayAllowed | SilentBreakawayAllowed)) != 0)
                throw new ContractError("OwnerIdentityMismatch");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        lock (stopSync)
        {
            if (disposed) return;
            disposed = true;
            process.Dispose();
            leaf.Dispose();
        }
    }
}
