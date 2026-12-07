using System.Security.Cryptography;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Processes;

internal sealed record LegacyAttemptLaunch(LaunchItem Attempt, string AgentExecutableSha256);
internal sealed record LegacySharedBatchLaunch(Guid HolderBatchId, IReadOnlyList<LegacyAttemptLaunch> Members);

internal sealed record LegacyBridgeLaunch(string WorkerPath, string WorkerSha256, LaunchItem Attempt,
    string AgentExecutableSha256, IReadOnlyDictionary<string, string> MonitorEnvironment)
{
    internal IReadOnlyList<LegacyAttemptLaunch>? Batch { get; init; }
    internal IReadOnlyList<LegacySharedBatchLaunch>? SharedBatches { get; init; }
    // Internal fixture injection after the real Host transaction; never supplied by a wire request or environment.
    internal Func<LegacyAdmissionRequest, CancellationToken, Task<bool>>? DropHostReply { get; init; }
    internal Func<string, RootOwnerBinding, CancellationToken, Task>? EnrollmentCheckpoint { get; init; }
}

internal sealed class LegacyMonitorSession : IDisposable
{
    private readonly HostAuthority authority;
    private readonly WorkspaceBootstrapChannel channel;
    private readonly LegacyLaunchFiles files;
    private readonly DirectoryLease root;
    private readonly Job rootJob;
    private readonly Job[] itemJobs;
    private readonly Task stdoutDrain;
    private readonly Task stderrDrain;
    private readonly LegacyRollbackSeal seal;
    private bool disposed;
    internal RootOwnerBinding Binding { get; }
    internal ProcessEvidence Monitor { get; }
    internal LegacyAttemptKey Attempt { get; }
    internal LegacyAttemptKey[] Attempts { get; }
    internal Guid BridgeId { get; }
    internal string ScopeRoot { get; }
    internal string RootIdentity => root.IdentityKey;
    internal string MonitorEpoch { get; }
    internal LegacyAdmissionPipe Admission { get; }

    private LegacyMonitorSession(HostAuthority authority, WorkspaceBootstrapChannel channel, LegacyLaunchFiles files, DirectoryLease root,
        Job rootJob, Job[] itemJobs, RootOwnerBinding binding, ProcessEvidence monitor, LegacyBridgeBootstrap bootstrap,
        string monitorEpoch, LegacyAdmissionPipe admission, Task stdoutDrain, Task stderrDrain)
    {
        this.authority = authority;
        this.channel = channel;
        this.files = files;
        this.root = root;
        this.rootJob = rootJob;
        this.itemJobs = itemJobs;
        this.stdoutDrain = stdoutDrain;
        this.stderrDrain = stderrDrain;
        Binding = binding;
        Monitor = monitor;
        Attempt = bootstrap.Attempt;
        BridgeId = bootstrap.BridgeId;
        ScopeRoot = bootstrap.ScopeRoot;
        MonitorEpoch = monitorEpoch;
        Admission = admission;
        Attempts = bootstrap.Batch is null ? [Attempt] : bootstrap.Batch
            .Concat(bootstrap.SharedBatches?.SelectMany(batch => batch.Members) ?? [])
            .Select(member => member.Attempt).ToArray();
        seal = new LegacyRollbackSeal(monitor, bootstrap.ScopeRoot);
    }

    internal void WaitForRollbackSeal(TimeSpan timeout) => seal.Wait(timeout);

    internal static async Task<LegacyMonitorSession> StartFreshAsync(HostAuthority authority, string freshRoot, LegacyBridgeLaunch launch,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        launch = FreezeLaunch(launch);
        var scopeRoot = Path.GetFullPath(freshRoot);
        var root = DirectoryLease.Open(freshRoot);
        LegacyLaunchFiles? files = null;
        try
        {
            files = LegacyLaunchFiles.Open(launch);
            var bootstrap = PrepareBootstrap(authority, launch, scopeRoot, root.IdentityKey, Guid.NewGuid());
            var owner = authority.ClaimRoot(scopeRoot);
            HostAuthority.RequirePristine(root, ".chipdeck-root.lock", ".chipdeck-root.json", ".chipdeck-owner.json");
            return await StartCoreAsync(authority, launch, bootstrap with { Owner = HostAuthority.LegacyOwner(owner.Binding) },
                owner.Binding, files, root, null, ct).ConfigureAwait(false);
        }
        catch
        {
            files?.Dispose();
            root.Dispose();
            throw;
        }
    }

    internal static async Task<LegacyMonitorSession> StartDrainedAsync(HostAuthority authority, LegacyDrainTarget target,
        LegacyBridgeLaunch launch, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        launch = FreezeLaunch(launch);
        var root = DirectoryLease.Open(target.ScopeRoot);
        LegacyLaunchFiles? files = null;
        try
        {
            if (root.IdentityKey != target.RootIdentity) throw new ContractError("OwnerIdentityMismatch");
            files = LegacyLaunchFiles.Open(launch);
            using var permit = await LegacyEnrollmentPermit.PrepareAsync(authority, target, ct).ConfigureAwait(false);
            permit.RequireNewAttempts(AllAttempts(launch).Select(member => member.Attempt.Id).ToArray());
            var enrollment = new LegacyRootEnrollment(1, Guid.NewGuid(), target.FenceId, target.ScopeRoot, target.RootIdentity,
                HostAuthority.LegacyProcess(target.Monitor), target.MonitorEpoch, permit.Offer.LedgerSha256, Guid.NewGuid(),
                BootstrapOwner(authority), new(launch.Attempt.Id, LaunchPlanDigest.Compute(launch.Attempt)));
            var bootstrap = PrepareBootstrap(authority, launch, target.ScopeRoot, target.RootIdentity, enrollment.BridgeId, enrollment);
            var owner = authority.ClaimLegacyRoot(permit);
            if (launch.EnrollmentCheckpoint is { } checkpoint) await checkpoint("claimed", owner.Binding, ct).ConfigureAwait(false);
            enrollment = bootstrap.Enrollment! with { Owner = HostAuthority.LegacyOwner(owner.Binding) };
            bootstrap = bootstrap with { Owner = enrollment.Owner, Enrollment = enrollment };
            root.Publish(LegacyAdmissionBootstrap.MarkerFile, LegacyAdmissionJson.Bytes(Marker(bootstrap)));
            await permit.RetireAsync(enrollment, ct).ConfigureAwait(false);
            if (launch.EnrollmentCheckpoint is { } retired) await retired("retired", owner.Binding, ct).ConfigureAwait(false);
            authority.CompleteLegacyEnrollment(owner.Binding, permit);
            return await StartCoreAsync(authority, launch, bootstrap, owner.Binding, files, root, permit.TakeOriginalJob(), ct).ConfigureAwait(false);
        }
        catch
        {
            files?.Dispose();
            root.Dispose();
            throw;
        }
    }

    private static async Task<LegacyMonitorSession> StartCoreAsync(HostAuthority authority, LegacyBridgeLaunch launch,
        LegacyBridgeBootstrap bootstrap, RootOwnerBinding binding, LegacyLaunchFiles files, DirectoryLease root, Job? rootJob, CancellationToken ct)
    {
        WorkspaceBootstrapChannel? channel = null;
        LegacyAdmissionPipe? admission = null;
        RootProcessClaim? monitorClaim = null;
        var jobs = new Dictionary<Guid, Job>();
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            ct.ThrowIfCancellationRequested();
            var scopeRoot = bootstrap.ScopeRoot;
            var bridgeId = bootstrap.BridgeId;
            var attempt = bootstrap.Attempt;
            if (root.IdentityKey != bootstrap.RootIdentity || HostAuthority.LegacyOwner(binding) != bootstrap.Owner)
                throw new ContractError("OwnerIdentityMismatch");
            bootstrap = bootstrap with { LaunchKey = Convert.ToHexStringLower(key) };
            var bootstrapBytes = LegacyAdmissionJson.Bytes(bootstrap);
            var markerBytes = LegacyAdmissionJson.Bytes(Marker(bootstrap));
            if (bootstrap.Enrollment is null) root.Publish(LegacyAdmissionBootstrap.MarkerFile, markerBytes);
            else if (root.Read(LegacyAdmissionBootstrap.MarkerFile) is not { } originalMarker ||
                !originalMarker.AsSpan().SequenceEqual(markerBytes)) throw new ContractError("OwnerIdentityMismatch");

            var scope = ApplicationDataDirectory.IpcScope(binding.UserSid, scopeRoot);
            // Keep the original Jobs from before Monitor startup.
            if (rootJob is null)
            {
                rootJob = new Job(@"Local\AgentLauncher-" + scope + "-cpu", root: true);
                if (!rootJob.CreatedNew) throw new ContractError("ResourceBusy");
            }
            else if (bootstrap.Enrollment is null || rootJob.Members().Length != 0) throw new ContractError("OwnerRecoveryRequired");
            foreach (var member in AllAttempts(launch))
            {
                var id = member.Attempt.Id;
                var job = new Job(@"Local\AgentLauncher-" + scope + "-" + id.ToString("N"));
                jobs.Add(id, job);
                if (!job.CreatedNew) throw new ContractError("ResourceBusy");
            }
            if (launch.SharedBatches is not null)
                authority.RegisterLegacyBatchCatalog(binding, bridgeId, launch.Batch!, launch.SharedBatches);
            channel = new WorkspaceBootstrapChannel();
            var environment = new Dictionary<string, string>(channel.ChildHandles.Environment, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in launch.MonitorEnvironment) environment[pair.Key] = pair.Value;
            var stdio = channel.ChildHandles with { Environment = environment };
            monitorClaim = authority.PrepareRootProcess(binding, bridgeId.ToString("D"),
                new(launch.WorkerPath, ["monitor-bridged"], "exe"), scopeRoot, [rootJob], launch.WorkerSha256, stdio);
            channel.ReleaseChildHandles();
            var monitor = monitorClaim.Process;
            var stderrDrain = DrainAsync(channel.StandardError);
            admission = new(authority, binding, bridgeId, attempt, launch.AgentExecutableSha256, monitor, key,
                rootJob, jobs[attempt.AttemptId], launch.DropHostReply, launch.Batch, jobs, launch.SharedBatches, bootstrap.Endpoint);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            authority.ResumeRootProcess(binding, monitorClaim.ClaimId);
            NativeIdentity.Verify(monitor);
            root.Verify();
            files.Verify();
            await LegacyAdmissionWire.WriteAsync(channel.ToChild, bootstrapBytes, deadline.Token).ConfigureAwait(false);
            var ack = LegacyAdmissionJson.Read<LegacyBridgeAcknowledgement>(await LegacyAdmissionWire.ReadAsync(channel.FromChild, deadline.Token).ConfigureAwait(false));
            NativeIdentity.Verify(monitor);
            root.Verify();
            files.Verify();
            admission.VerifyMonitorCustody();
            if (ack.ProtocolVersion != bootstrap.ProtocolVersion || ack.BridgeId != bridgeId || ack.ScopeRoot != scopeRoot ||
                ack.RootIdentity != root.IdentityKey || !LegacyAdmissionJson.ValidEpoch(ack.MonitorEpoch))
                throw new ContractError("OwnerIdentityMismatch");
            admission.BindMonitorEpoch(ack.MonitorEpoch);
            return new(authority, channel, files, root, rootJob, jobs.Values.ToArray(), binding, monitor, bootstrap,
                ack.MonitorEpoch, admission, DrainAsync(channel.FromChild), stderrDrain);
        }
        catch
        {
            admission?.Dispose();
            try
            {
                if (monitorClaim is not null) authority.StopRootProcess(monitorClaim.Owner, monitorClaim.ClaimId);
            }
            finally
            {
                channel?.Dispose();
                foreach (var job in jobs.Values) job.Dispose();
                rootJob?.Dispose();
            }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static LegacyBridgeLaunch FreezeLaunch(LegacyBridgeLaunch launch)
    {
        var plan = LaunchPlanDigest.Freeze(launch.Attempt);
        var digest = LaunchPlanDigest.Compute(plan);
        HostAuthority.RequireLegacyPlan(plan, digest, launch.AgentExecutableSha256);
        var batch = launch.Batch is null ? null : HostAuthority.FreezeLegacyBatch(launch.Batch);
        if (batch is null && plan.Shared) throw new ContractError("InvalidInput");
        if (batch is not null && !batch.Any(member => member.Attempt.Id == plan.Id && member.AgentExecutableSha256 == launch.AgentExecutableSha256 &&
            LaunchPlanDigest.Compute(member.Attempt) == digest)) throw new ContractError("OperationConflict");
        if (!Path.IsPathFullyQualified(launch.WorkerPath) || !launch.WorkerPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !LegacyAdmissionJson.Digest(launch.WorkerSha256)) throw new ContractError("InvalidInput");
        return launch with
        {
            Attempt = plan,
            Batch = batch,
            SharedBatches = HostAuthority.FreezeLegacySharedBatches(batch, launch.SharedBatches),
            MonitorEnvironment = new Dictionary<string, string>(launch.MonitorEnvironment, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static LegacyBridgeBootstrap PrepareBootstrap(HostAuthority authority, LegacyBridgeLaunch launch, string scopeRoot, string rootIdentity,
        Guid bridgeId, LegacyRootEnrollment? enrollment = null)
    {
        var primary = launch.Batch?.Select(HostAuthority.DescribeLegacyMember).ToArray();
        var shared = HostAuthority.DescribeLegacySharedBatches(launch.SharedBatches);
        var baseVersion = shared is not null ? 5 : primary is not null ? 3 : 1;
        if (enrollment is not null) enrollment = enrollment with { Batch = primary, SharedBatches = shared };
        var bootstrap = new LegacyBridgeBootstrap(baseVersion + (enrollment is null ? 0 : 1), "monitor", bridgeId, scopeRoot, rootIdentity,
            enrollment?.Owner ?? BootstrapOwner(authority), LegacyAdmissionPipe.CreateEndpoint(), HostAuthority.LegacyProcess(authority.Process),
            new(launch.Attempt.Id, LaunchPlanDigest.Compute(launch.Attempt)), new string('0', 64), enrollment)
        {
            Batch = primary,
            SharedBatches = shared
        };
        // Actual owner IDs and the launch key have the same encoded lengths.
        _ = LegacyAdmissionJson.Bytes(bootstrap);
        _ = LegacyAdmissionJson.Bytes(Marker(bootstrap));
        return bootstrap;
    }

    private static LegacyBridgeOwner BootstrapOwner(HostAuthority authority)
    {
        var uuid = Guid.Empty.ToString("D");
        return new(uuid, uuid, uuid, uuid, authority.Process.UserSid, authority.Descriptor.AuthorityId, authority.Descriptor.AuthorityEpoch, uuid);
    }

    private static LegacyBridgeMarker Marker(LegacyBridgeBootstrap bootstrap) =>
        new(bootstrap.ProtocolVersion, bootstrap.BridgeId, bootstrap.ScopeRoot, bootstrap.RootIdentity,
            bootstrap.Owner, bootstrap.Attempt, bootstrap.Enrollment) { Batch = bootstrap.Batch, SharedBatches = bootstrap.SharedBatches };

    private static IEnumerable<LegacyAttemptLaunch> AllAttempts(LegacyBridgeLaunch launch) =>
        (launch.Batch ?? [new LegacyAttemptLaunch(launch.Attempt, launch.AgentExecutableSha256)])
            .Concat(launch.SharedBatches?.SelectMany(batch => batch.Members) ?? []);

    private sealed class LegacyLaunchFiles : IDisposable
    {
        private readonly Dictionary<string, (FileStream Image, string Digest)> images = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, (DirectoryLease Cwd, DirectoryLease Project)> directories = [];

        internal static LegacyLaunchFiles Open(LegacyBridgeLaunch launch)
        {
            var files = new LegacyLaunchFiles();
            try
            {
                files.PinImage(launch.WorkerPath, launch.WorkerSha256);
                foreach (var member in AllAttempts(launch))
                {
                    var plan = member.Attempt;
                    files.PinImage(plan.Command.Executable, member.AgentExecutableSha256);
                    var cwd = DirectoryLease.Open(plan.Cwd);
                    DirectoryLease? project = null;
                    try
                    {
                        project = HostAuthority.OpenLegacyProject(plan);
                        files.directories.Add(plan.Id, (cwd, project));
                    }
                    catch
                    {
                        project?.Dispose();
                        cwd.Dispose();
                        throw;
                    }
                }
                if (launch.Batch is { } primary)
                {
                    foreach (var group in primary.GroupBy(files.ProjectIdentity, StringComparer.Ordinal))
                        if (group.Count() > 1 && group.Any(member => !member.Attempt.Shared)) throw new ContractError("ResourceBusy");

                    var shared = primary.Where(member => member.Attempt.Shared).Select(files.ProjectIdentity).ToHashSet(StringComparer.Ordinal);
                    foreach (var batch in launch.SharedBatches ?? [])
                    {
                        var project = files.ProjectIdentity(batch.Members[0]);
                        if (!shared.Contains(project) || batch.Members.Any(member => files.ProjectIdentity(member) != project))
                            throw new ContractError("OperationConflict");
                    }
                }
                files.Verify();
                return files;
            }
            catch { files.Dispose(); throw; }
        }

        private string ProjectIdentity(LegacyAttemptLaunch member) => directories[member.Attempt.Id].Project.IdentityKey;

        private void PinImage(string path, string digest)
        {
            if (images.TryGetValue(path, out var retained))
            {
                if (digest != retained.Digest) throw new ContractError("OperationConflict");
                return;
            }
            var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (Convert.ToHexStringLower(SHA256.HashData(image)) != digest) throw new ContractError("OperationConflict");
                images.Add(path, (image, digest));
            }
            catch { image.Dispose(); throw; }
        }

        internal void Verify()
        {
            foreach (var directory in directories.Values)
            {
                directory.Cwd.Verify();
                directory.Project.Verify();
            }
        }

        public void Dispose()
        {
            foreach (var directory in directories.Values)
            {
                directory.Project.Dispose();
                directory.Cwd.Dispose();
            }
            foreach (var image in images.Values) image.Image.Dispose();
        }
    }

    private static async Task DrainAsync(Stream stream)
    {
        try { var buffer = new byte[4096]; while (await stream.ReadAsync(buffer).ConfigureAwait(false) != 0) { } }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        seal.Dispose();
        Admission.Dispose();
        try
        {
            var drained = authority.DrainRoot(Binding);
            if (drained.UnresolvedProcesses.Length != 0 || drained.Unresolved.Length != 0)
                throw new IOException("The original bridge process tree could not be drained.");
        }
        finally
        {
            channel.Dispose();
            Task.WhenAll(stdoutDrain, stderrDrain).GetAwaiter().GetResult();
            foreach (var job in itemJobs) job.Dispose();
            rootJob.Dispose();
            root.Dispose();
            files.Dispose();
        }
    }
}
