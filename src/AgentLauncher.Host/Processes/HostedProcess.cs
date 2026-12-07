using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Processes;

/// <summary>A suspended process primitive. Its caller must already own the Jobs and execution authority.</summary>
internal sealed class HostedProcess : IDisposable
{
    private readonly object gate = new();
    private readonly ProtectedProcess child;
    private readonly Job[] jobs;
    private readonly FileStream executable;
    private readonly string executablePath;
    private readonly string executableDigest;
    private readonly FileIdentity executableIdentity;
    private readonly string requestedDirectory;
    private readonly WorkspaceIdentity directory;
    private readonly ConPtyHost? terminal;
    private readonly Job? terminalJob;
    private bool resumeAttempted;
    private bool resumed;
    private bool aborted;
    private bool disposed;
    private bool terminalBound;
    private bool terminalClosing;
    private bool terminalStopped;

    private readonly record struct FileIdentity(uint Volume, uint IndexHigh, uint IndexLow);

    private HostedProcess(ProtectedProcess child, Job[] jobs, FileStream executable, string executablePath,
        string executableDigest, FileIdentity executableIdentity, string requestedDirectory, WorkspaceIdentity directory,
        ConPtyHost? terminal, Job? terminalJob, string? claimId)
    {
        this.child = child;
        this.jobs = jobs;
        this.executable = executable;
        this.executablePath = executablePath;
        this.executableDigest = executableDigest;
        this.executableIdentity = executableIdentity;
        this.requestedDirectory = requestedDirectory;
        this.directory = directory;
        this.terminal = terminal;
        this.terminalJob = terminalJob;
        ProcessId = child.Process.Id;
        CreationTime = child.CreationTime;
        ClaimId = claimId ?? Guid.NewGuid().ToString("D");
    }

    public int ProcessId { get; }
    public long CreationTime { get; }
    internal string ClaimId { get; }
    internal string ExecutableDigest => executableDigest;
    public bool HasResumed { get { lock (gate) return resumed; } }

    internal (bool ParentExited, int? ExitCode) ObserveExit()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var exited = child.Process.HasExited;
            return (exited, exited ? child.Process.ExitCode : null);
        }
    }

    internal static Job CreateCustodyJob(string name)
    {
        const uint KillOnJobClose = 0x2000;
        var job = new Job(name);
        try
        {
            if (!job.CreatedNew) throw new ContractError("ResourceBusy");
            var limits = new Native.ExtendedLimits { Basic = new Native.BasicLimits { Flags = KillOnJobClose } };
            var size = Marshal.SizeOf<Native.ExtendedLimits>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, buffer, false);
                Native.Check(Native.SetInformationJobObject(job.Handle, 9, buffer, (uint)size));
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public static HostedProcess Prepare(CommandSpec command, string cwd, IReadOnlyList<Job> jobs, string executableSha256,
        ConPtyHost? terminal = null, ChildStdio? stdio = null, string? claimId = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(jobs);
        if (terminal is not null && stdio is not null) throw new ArgumentException("A process cannot have both ConPTY and inherited stdio.");
        RequireAbsolute(command.Executable, nameof(command));
        RequireAbsolute(cwd, nameof(cwd));
        if (command.Adapter != "exe" || command.EncryptedEnvironment is not null || command.CodexBinding is not null)
            throw new ArgumentException("Only direct executable commands without legacy configuration bindings are supported.", nameof(command));
        if (command.Arguments is null || command.Arguments.Any(argument => argument is null || argument.Contains('\0')))
            throw new ArgumentException("Arguments must be an array of strings without NUL.", nameof(command));
        if (executableSha256 is null || executableSha256.Length != 64 || !executableSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("An exact SHA256 executable digest is required.", nameof(executableSha256));
        var chain = jobs.ToArray();
        if (chain.Length == 0 || chain.Any(job => job is null || job.Handle.IsClosed || job.Handle.IsInvalid) ||
            chain.Select(job => job.Handle.DangerousGetHandle()).Distinct().Count() != chain.Length)
            throw new ArgumentException("A nonempty chain of distinct live caller-owned Jobs is required.", nameof(jobs));

        FileStream? image = null;
        ProtectedProcess? process = null;
        Job? terminalJob = null;
        var retained = 0;
        try
        {
            foreach (var job in chain)
            {
                var acquired = false;
                job.Handle.DangerousAddRef(ref acquired);
                if (acquired) retained++;
            }
            // Keep the exact image open without write/delete sharing until after the launch boundary.
            image = new FileStream(command.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            var imageIdentity = Identity(image.SafeFileHandle);
            RequireDigest(image, executableSha256);
            var imagePath = FinalPath(image.SafeFileHandle);
            var physicalDirectory = PhysicalDirectory.Resolve(cwd);
            var frozenCommand = new CommandSpec(imagePath, command.Arguments.ToArray(), "exe");
            if (terminal is null)
                process = stdio is null
                    ? new ProtectedProcess(frozenCommand, physicalDirectory.Path, chain, createNoWindow: true)
                    : new ProtectedProcess(frozenCommand, physicalDirectory.Path, chain, stdio.Input, stdio.Output, stdio.Error, stdio.Environment);
            else
            {
                terminalJob = CreateCustodyJob(@"Local\ChipDeck-Terminal-" + Guid.NewGuid().ToString("N"));
                process = terminal.Start(frozenCommand, physicalDirectory.Path, [.. chain, terminalJob]);
            }
            var result = new HostedProcess(process, chain, image, Path.GetFullPath(command.Executable),
                executableSha256, imageIdentity, Path.GetFullPath(cwd), physicalDirectory, terminal, terminalJob, claimId);
            result.VerifyBeforeResume();
            return result;
        }
        catch (Exception error)
        {
            Exception? cleanupError = null;
            if (process is not null)
            {
                try { AbortAndConfirm(process); }
                catch (Exception failure) { cleanupError = failure; }
                finally { process.Dispose(); }
            }
            terminalJob?.Dispose();
            image?.Dispose();
            if (cleanupError is not null) throw new AggregateException("Suspended process cleanup could not be confirmed.", error, cleanupError);
            throw;
        }
        finally
        {
            // Do not retain the caller's SafeHandles across calls: a long-lived
            // reference defers IsClosed after Job.Dispose and hides lost custody.
            for (var index = retained - 1; index >= 0; index--) chain[index].Handle.DangerousRelease();
        }
    }

    public void Resume() => ResumeCore(false);

    internal void ResumeTerminal() => ResumeCore(true);

    private void ResumeCore(bool fromTerminalSession)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if ((terminal is not null) != fromTerminalSession || (fromTerminalSession && !terminalBound))
                throw new InvalidOperationException("Terminal resume requires its registered session.");
            if (resumeAttempted || aborted) throw new InvalidOperationException("This process cannot be resumed again.");
            resumeAttempted = true;
            var retained = 0;
            try
            {
                // Keep handles stable only for this admission boundary. A Job
                // released before Resume must be observable as closed here.
                foreach (var job in jobs)
                {
                    if (job.Handle.IsClosed || job.Handle.IsInvalid)
                        throw new IOException("A caller-owned Job is no longer available.");
                    var acquired = false;
                    job.Handle.DangerousAddRef(ref acquired);
                    if (acquired) retained++;
                }
                VerifyBeforeResume();
                child.Resume();
                resumed = true;
            }
            catch (Exception error)
            {
                try { AbortOwned(); }
                catch (Exception cleanupError) { throw new AggregateException("Resume failed and suspended process cleanup could not be confirmed.", error, cleanupError); }
                throw;
            }
            finally
            {
                for (var index = retained - 1; index >= 0; index--) jobs[index].Handle.DangerousRelease();
            }
        }
    }

    internal void BindTerminal(string processClaimId)
    {
        lock (gate)
        {
            if (disposed || terminalBound || terminal is null || ClaimId != processClaimId) throw new ContractError("TerminalTargetStale");
            terminalBound = true;
        }
    }

    internal void RequireAttachableTerminal()
    {
        lock (gate)
        {
            if (disposed || !terminalBound || terminalClosing || child.Process.HasExited)
                throw new ContractError("TerminalTargetStale");
            if (!OwnsTerminalJobChain()) throw new ContractError("OwnerRecoveryRequired");
        }
    }

    internal int? WriteTerminalInput(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (!CanControlTerminal()) return 0;
            if (!OwnsTerminalJobChain()) return null;
            return terminal!.WriteInputOnce(bytes);
        }
    }

    internal void ResizeTerminal(short columns, short rows)
    {
        lock (gate)
        {
            if (!CanControlTerminal()) throw new ContractError("TerminalTargetStale");
            if (!OwnsTerminalJobChain()) throw new ContractError("OwnerRecoveryRequired");
            terminal!.Resize(columns, rows);
        }
    }

    internal void StopTerminal(TimeSpan timeout)
    {
        lock (gate)
        {
            if (terminalStopped) return;
            if (disposed || !terminalBound || terminalJob is null) throw new ContractError("TerminalTargetStale");
            terminalClosing = true;
            if (!resumed) resumeAttempted = true;
            terminal!.CloseInput();
            var started = Stopwatch.GetTimestamp();
            if (terminalJob.Members().Length != 0) Native.Check(Native.TerminateJobObject(terminalJob.Handle, 1));
            while (terminalJob.Members().Length != 0)
            {
                if (Stopwatch.GetElapsedTime(started) >= timeout) throw new ContractError("OwnerRecoveryRequired");
                Thread.Sleep(10);
            }
            terminalStopped = true;
        }
    }

    private bool CanControlTerminal() => !disposed && resumed && terminalBound && !terminalClosing && !child.Process.HasExited;

    private bool OwnsTerminalJobChain()
    {
        foreach (var job in jobs)
        {
            if (job.Handle.IsClosed || job.Handle.IsInvalid ||
                !Native.IsProcessInJob(child.Process.Handle, job.Handle, out var member) || !member)
                return false;
        }
        return terminalJob is not null && Native.IsProcessInJob(child.Process.Handle, terminalJob.Handle, out var inTerminal) && inTerminal;
    }

    public void AbortBeforeResume()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (resumed) throw new InvalidOperationException("A resumed process requires its authority's stop operation.");
            AbortOwned();
        }
    }

    private void AbortOwned()
    {
        if (aborted) return;
        AbortAndConfirm(child);
        aborted = true;
    }

    private static void AbortAndConfirm(ProtectedProcess process)
    {
        if (!process.Process.HasExited) process.AbortBeforeResume();
        if (!process.Process.WaitForExit(2000) || !process.Process.HasExited)
            throw new IOException("The suspended child has not been confirmed exited.");
    }

    private void VerifyBeforeResume()
    {
        if (child.Process.HasExited || child.Process.Id != ProcessId ||
            child.Process.StartTime.ToUniversalTime().ToFileTimeUtc() != CreationTime)
            throw new IOException("The suspended process identity is no longer valid.");
        foreach (var job in jobs)
        {
            if (job.Handle.IsClosed || job.Handle.IsInvalid) throw new IOException("A caller-owned Job is no longer available.");
            Native.Check(Native.IsProcessInJob(child.Process.Handle, job.Handle, out var member));
            if (!member) throw new IOException("The suspended process is outside a required Job.");
        }
        if (terminalJob is not null)
        {
            Native.Check(Native.IsProcessInJob(child.Process.Handle, terminalJob.Handle, out var terminalMember));
            if (!terminalMember) throw new IOException("The suspended process is outside its terminal Job.");
        }
        if (PhysicalDirectory.Resolve(requestedDirectory).Key != directory.Key ||
            PhysicalDirectory.Resolve(directory.Path).Key != directory.Key)
            throw new IOException("The working directory identity has changed.");
        using var current = new FileStream(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Identity(current.SafeFileHandle) != executableIdentity || Identity(executable.SafeFileHandle) != executableIdentity)
            throw new IOException("The executable identity has changed.");
        RequireDigest(executable, executableDigest);
        var imagePath = new StringBuilder(32768);
        var length = imagePath.Capacity;
        if (!QueryFullProcessImageName(child.Process.Handle, 0, imagePath, ref length))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var actual = new FileStream(imagePath.ToString(), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Identity(actual.SafeFileHandle) != executableIdentity)
            throw new IOException("The created process image does not match the approved executable.");
    }

    private static void RequireAbsolute(string path, string parameter)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal))
            throw new ArgumentException("A local absolute path is required.", parameter);
    }

    private static FileIdentity Identity(SafeFileHandle handle)
    {
        Native.Check(Native.GetFileInformationByHandle(handle, out var info));
        if ((info.Attributes & 0x10) != 0 || (info.IndexHigh == 0 && info.IndexLow == 0))
            throw new IOException("The executable file identity is unavailable.");
        return new(info.Volume, info.IndexHigh, info.IndexLow);
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var path = new StringBuilder(32768);
        var length = Native.GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) throw new IOException("Cannot resolve the executable's physical path.");
        var result = path.ToString();
        return result.StartsWith("\\\\?\\", StringComparison.Ordinal) ? result[4..] : result;
    }

    private static void RequireDigest(FileStream file, string expected)
    {
        file.Position = 0;
        var actual = Convert.ToHexString(SHA256.HashData(file));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new IOException("The executable digest does not match.");
    }

    public void Dispose() => DisposeCore(jobDrained: false);

    // Only the leaf Job owner may call this after confirming the whole tree is empty.
    internal void DisposeAfterJobDrain() => DisposeCore(jobDrained: true);

    private void DisposeCore(bool jobDrained)
    {
        lock (gate)
        {
            if (disposed) return;
            if (!resumed && !jobDrained) AbortOwned();
            child.Dispose();
            executable.Dispose();
            terminalJob?.Dispose();
            disposed = true;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder executableName, ref int size);
}
