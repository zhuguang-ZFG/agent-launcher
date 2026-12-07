using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AgentLauncher.Core;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Windows;

public static class LegacyAdmissionWire
{
    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken ct, int maximum = LegacyAdmissionJson.MaxBytes)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 1 || size > maximum) throw new InvalidDataException("InvalidContract");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    public static async Task WriteAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length is < 1 or > LegacyAdmissionJson.MaxBytes) throw new InvalidDataException("InvalidContract");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

// The selected root can only come from the private inherited bootstrap, before Store initializes.
public static class LegacyAdmissionBootstrap
{
    public const string MarkerFile = ".chipdeck-legacy-bridge.json";
    public static string? SelectedRoot { get; private set; }

    public static void SelectRoot(string root)
    {
        if (SelectedRoot is not null || !Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root || root.StartsWith("\\\\", StringComparison.Ordinal))
            throw new IOException("OwnerIdentityMismatch");
        SelectedRoot = root;
    }

    // Every Host ownership intent denies ordinary fallback, including the interval before marker publication.
    // File.Exists swallows access failures and therefore cannot establish absence here.
    public static bool IsEnrolled(string root)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(root).Any(path => Path.GetFileName(path) is { } name &&
                (name.Equals(MarkerFile, StringComparison.OrdinalIgnoreCase) || name.Equals(".chipdeck-root.lock", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(".chipdeck-root.json", StringComparison.OrdinalIgnoreCase) || name.Equals(".chipdeck-owner.json", StringComparison.OrdinalIgnoreCase)));
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return true; }
    }

    public static void RefuseOrdinary(string root)
    {
        if (IsEnrolled(root)) throw new IOException("Host-owned legacy root requires its original private admission bootstrap; occupancy remains unresolved.");
    }
}

public sealed class LegacyAdmissionClient
{
    private readonly LegacyBridgeBootstrap bootstrap;
    private readonly Dictionary<LegacyAttemptKey, LegacyBatchMember>? batchMembers;
    private readonly string epoch;
    private readonly Dictionary<Guid, LegacyAttemptSnapshot> originals = [];

    public LegacyAdmissionClient(LegacyBridgeBootstrap bootstrap, string monitorEpoch)
    {
        if (bootstrap is null || !LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap) || bootstrap.Role != "monitor" || bootstrap.BridgeId == Guid.Empty ||
            !LegacyAdmissionJson.ValidOwner(bootstrap.Owner) || !LegacyAdmissionJson.ValidAttempt(bootstrap.Attempt) ||
            !LegacyAdmissionJson.ValidNonce(bootstrap.LaunchKey) || !LegacyAdmissionJson.ValidEpoch(monitorEpoch) ||
            bootstrap.Endpoint is not { Length: > 0 and <= 200 } || bootstrap.Endpoint.Contains('\\') ||
            bootstrap.TrustedPeer is null || bootstrap.TrustedPeer.UserSid != bootstrap.Owner.UserSid)
            throw new IOException("InvalidContract");
        this.bootstrap = bootstrap with { Batch = bootstrap.Batch?.ToArray(), SharedBatches = LegacyAdmissionJson.FreezeSharedBatches(bootstrap.SharedBatches) };
        if (this.bootstrap.Batch is { } batch)
            batchMembers = batch.Concat(this.bootstrap.SharedBatches?.SelectMany(shared => shared.Members) ?? [])
                .ToDictionary(member => member.Attempt);
        epoch = monitorEpoch;
    }

    public Task<LegacyAttemptSnapshot> HoldAsync(LaunchItem plan, CancellationToken ct = default)
    {
        LegacyAdmissionJson.RequirePlan(plan);
        if (bootstrap.Batch is not null || plan.Shared || plan.Id != bootstrap.Attempt.AttemptId || LaunchPlanDigest.Compute(plan) != bootstrap.Attempt.PlanDigest)
            throw new IOException("OperationConflict");
        return ExchangeSingleAsync("legacy.hold", bootstrap.Attempt, LaunchPlanDigest.Freeze(plan), ct);
    }

    public async Task<LegacyAttemptSnapshot[]> HoldBatchAsync(LaunchItem[] plans, CancellationToken ct = default)
    {
        if (bootstrap.Batch is not { } members) throw new IOException("OperationConflict");
        return await ExchangeBatchAsync("legacy.holdBatch", bootstrap.Attempt, plans, members, bootstrap.SharedBatches?[0].HolderBatchId, null, ct).ConfigureAwait(false);
    }

    public async Task<LegacyAttemptSnapshot[]> JoinSharedBatchAsync(LaunchItem[] plans, LegacySharedProjectJoin join, CancellationToken ct = default)
    {
        if (!LegacyAdmissionJson.ValidSharedProjectJoin(join) || plans is not { Length: >= 2 } || plans[0] is null ||
            bootstrap.SharedBatches?.SingleOrDefault(candidate => candidate.BatchId == plans[0].BatchId) is not { } batch ||
            batch.HolderBatchId != join.HolderBatchId)
            throw new IOException("OperationConflict");

        return await ExchangeBatchAsync("legacy.joinSharedBatch", batch.Members[0].Attempt, plans, batch.Members, batch.BatchId, join, ct).ConfigureAwait(false);
    }

    private async Task<LegacyAttemptSnapshot[]> ExchangeBatchAsync(string name, LegacyAttemptKey attempt, LaunchItem[] plans,
        LegacyBatchMember[] members, Guid? batchId, LegacySharedProjectJoin? join, CancellationToken ct)
    {
        if (plans is null || plans.Length != members.Length || plans.Any(plan => plan is null))
            throw new IOException("OperationConflict");
        var frozen = plans.Select(LaunchPlanDigest.Freeze).ToArray();
        var expectedAttempts = members.Select(member => member.Attempt).ToHashSet();
        var expectedBatchId = batchId ?? frozen[0].BatchId;
        if (frozen.Select(plan => plan.Id).Distinct().Count() != frozen.Length || frozen.Any(plan => plan.BatchId != expectedBatchId ||
            plan.Id == expectedBatchId || join is not null && !plan.Shared ||
            !expectedAttempts.Contains(new LegacyAttemptKey(plan.Id, LaunchPlanDigest.Compute(plan)))))
            throw new IOException("OperationConflict");
        foreach (var plan in frozen) LegacyAdmissionJson.RequirePlan(plan);
        var reply = await ExchangeAsync(name, attempt, null, frozen, join, ct).ConfigureAwait(false);
        if (reply.Snapshot is not null || reply.Snapshots is not { } snapshots || snapshots.Length != frozen.Length ||
            snapshots.Any(snapshot => snapshot?.Attempt is null) || snapshots.Select(snapshot => snapshot.Attempt.AttemptId).Distinct().Count() != snapshots.Length)
            throw new IOException("InvalidContract");
        var slotClaims = new HashSet<string>(StringComparer.Ordinal);
        var processClaims = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            if (!expectedAttempts.Contains(snapshot.Attempt)) throw new IOException("InvalidContract");
            ValidateSnapshot(snapshot, snapshot.Attempt);
            if (!slotClaims.Add(snapshot.Resources.Single(resource => resource.ResourceKind == "agent-slot").ClaimId) ||
                snapshot.ProcessClaimId is { } processClaimId && !processClaims.Add(processClaimId))
                throw new IOException("InvalidContract");
            if (join is not null && snapshot.Resources.Single(resource => resource.ResourceKind == "project") != join.Project)
                throw new IOException("OwnerIdentityMismatch");
        }
        foreach (var snapshot in snapshots) Remember(snapshot);
        return snapshots;
    }

    public Task<LegacyAttemptSnapshot> QueryAsync(LegacyAttemptKey attempt, CancellationToken ct = default) =>
        ExchangeSingleAsync("legacy.query", attempt, null, ct);
    public Task<LegacyAttemptSnapshot> CreateAsync(LegacyAttemptKey attempt, CancellationToken ct = default) =>
        ExchangeSingleAsync("legacy.create", attempt, null, ct);
    public Task<LegacyAttemptSnapshot> ResumeAsync(LegacyAttemptKey attempt, CancellationToken ct = default) =>
        ExchangeSingleAsync("legacy.resume", attempt, null, ct);
    public Task<LegacyAttemptSnapshot> StopAsync(LegacyAttemptKey attempt, CancellationToken ct = default) =>
        ExchangeSingleAsync("legacy.stop", attempt, null, ct);

    private async Task<LegacyAttemptSnapshot> ExchangeSingleAsync(string name, LegacyAttemptKey attempt, LaunchItem? plan, CancellationToken ct)
    {
        var reply = await ExchangeAsync(name, attempt, plan, null, null, ct).ConfigureAwait(false);
        if (reply.Snapshots is not null || reply.Snapshot is not { } snapshot) throw new IOException("InvalidContract");
        ValidateSnapshot(snapshot, attempt); Remember(snapshot);
        return snapshot;
    }

    private async Task<LegacyAdmissionResponse> ExchangeAsync(string name, LegacyAttemptKey attempt, LaunchItem? plan, LaunchItem[]? plans,
        LegacySharedProjectJoin? join, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (attempt is null || (batchMembers is null ? attempt != bootstrap.Attempt : !batchMembers.ContainsKey(attempt)))
            throw new IOException("OperationConflict");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var pipe = new NamedPipeClientStream(".", bootstrap.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var key = Convert.FromHexString(bootstrap.LaunchKey);
        try
        {
            LegacyAdmissionIdentity.Verify(bootstrap.TrustedPeer); VerifyRoot();
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            VerifyPeer();
            var challenge = RandomNumberGenerator.GetBytes(32);
            await LegacyAdmissionWire.WriteAsync(pipe, challenge, deadline.Token).ConfigureAwait(false);
            var proof = await LegacyAdmissionWire.ReadAsync(pipe, deadline.Token, 32).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(proof, HMACSHA256.HashData(key, challenge))) throw new IOException("OwnerIdentityMismatch");
            VerifyPeer(); VerifyRoot();
            await LegacyAdmissionWire.WriteAsync(pipe, LegacyAdmissionJson.Bytes(new LegacyAdmissionRequest(1, name, nonce,
                bootstrap.BridgeId, bootstrap.Owner, epoch, attempt, plan) { Plans = plans, SharedProjectJoin = join }), deadline.Token).ConfigureAwait(false);
            var bytes = await LegacyAdmissionWire.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            VerifyPeer(); VerifyRoot();
            var reply = LegacyAdmissionJson.Read<LegacyAdmissionResponse>(bytes);
            var payloads = (reply.Snapshot is not null ? 1 : 0) + (reply.Snapshots is not null ? 1 : 0);
            if (reply.ProtocolVersion != 1 || reply.Nonce != nonce || (reply.Error is null ? payloads != 1 : payloads != 0))
                throw new IOException("InvalidContract");
            if (reply.Error is not null) throw new IOException(reply.Error);
            return reply;
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        void VerifyPeer()
        {
            if (LegacyAdmissionIdentity.PipePeer(pipe, false) != bootstrap.TrustedPeer) throw new IOException("OwnerIdentityMismatch");
        }
        void VerifyRoot()
        {
            if (LegacyAdmissionIdentity.RootIdentity(bootstrap.ScopeRoot) != bootstrap.RootIdentity) throw new IOException("OwnerIdentityMismatch");
        }
    }

    private void ValidateSnapshot(LegacyAttemptSnapshot snapshot, LegacyAttemptKey attempt)
    {
        if (snapshot.Attempt != attempt || snapshot.Owner != bootstrap.Owner || snapshot.OperationId != attempt.AttemptId.ToString("D") ||
            snapshot.Process is not null && batchMembers is not null && snapshot.Process.ExecutableDigest != batchMembers[attempt].ExecutableDigest ||
            snapshot.Resources is not { Length: 2 } ||
            snapshot.Resources.Any(resource => resource is null || !LegacyAdmissionJson.Uuid(resource.ClaimId) || resource.FencingToken <= 0) ||
            snapshot.Resources.Select(resource => resource.ClaimId).Distinct().Count() != 2 ||
            snapshot.Resources.Count(resource => resource.ResourceKind == "agent-slot" && resource.ResourceIdentity == "machine") != 1 ||
            snapshot.Resources.Count(resource => resource.ResourceKind == "project" && !string.IsNullOrWhiteSpace(resource.ResourceIdentity)) != 1)
            throw new IOException("InvalidContract");
        var validPhase = snapshot.DurablePhase switch
        {
            "held" => snapshot.ResumeState == "not-submitted" && snapshot.Process is null && snapshot.ProcessClaimId is null &&
                snapshot.ParentExited is null && snapshot.ExitCode is null && snapshot.JobEmpty is null,
            "registered" => snapshot.ResumeState == "not-submitted" && HasProcess(snapshot),
            "resume-requested" => snapshot.ResumeState is "submitted" or "unknown" && HasProcess(snapshot),
            "running" => snapshot.ResumeState == "resumed" && HasProcess(snapshot),
            "stopped" => snapshot.ResumeState == "stopped" && HasProcess(snapshot) && snapshot.ParentExited == true && snapshot.JobEmpty == true && snapshot.ExitCode is not null,
            _ => false
        };
        if (!validPhase || snapshot.ExitCode is not null && snapshot.ParentExited != true) throw new IOException("InvalidContract");
        if (originals.TryGetValue(attempt.AttemptId, out var original) &&
            (!original.Resources.OrderBy(resource => resource.ClaimId, StringComparer.Ordinal).SequenceEqual(snapshot.Resources.OrderBy(resource => resource.ClaimId, StringComparer.Ordinal)) ||
             original.Process is not null && (snapshot.Process != original.Process || snapshot.ProcessClaimId != original.ProcessClaimId)))
            throw new IOException("OwnerIdentityMismatch");
    }

    private void Remember(LegacyAttemptSnapshot snapshot)
    {
        if (!originals.TryGetValue(snapshot.Attempt.AttemptId, out var original) || original.Process is null)
            originals[snapshot.Attempt.AttemptId] = snapshot with { Resources = snapshot.Resources.ToArray() };
    }

    private bool HasProcess(LegacyAttemptSnapshot snapshot) => LegacyAdmissionJson.Uuid(snapshot.ProcessClaimId) &&
        snapshot.Process is { Pid: > 0 } process && process.UserSid == bootstrap.Owner.UserSid &&
        LegacyAdmissionJson.Digest(process.ExecutableDigest) && LegacyAdmissionJson.Uuid(process.BootIdentity) &&
        long.TryParse(process.CreationFileTime, NumberStyles.None, CultureInfo.InvariantCulture, out var created) && created > 0 &&
        ulong.TryParse(process.LogonSessionId, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
        DateTimeOffset.TryParse(process.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
        snapshot.ParentExited is not null && snapshot.JobEmpty is not null;
}

// .NET 8 counterpart to Host NativeIdentity: token SID, authentication LUID, boot GUID,
// exact creation FILETIME and image hash are all observed from the original OS object.
public static class LegacyAdmissionIdentity
{
    public static LegacyBridgeProcess Inspect(int pid)
    {
        using var process = OpenProcess(0x00101000, false, pid);
        if (process.IsInvalid || WaitForSingleObject(process, 0) != 258) throw new IOException("HostAuthorityUnavailable");
        Check(GetProcessTimes(process, out var created, out _, out _, out _));
        var fileTime = ((long)created.High << 32) | created.Low;
        var image = new StringBuilder(32768); var size = image.Capacity;
        Check(QueryFullProcessImageName(process, 0, image, ref size));
        using var executable = new FileStream(image.ToString(), FileMode.Open, FileAccess.Read, FileShare.Read);
        var digest = Convert.ToHexString(SHA256.HashData(executable)).ToLowerInvariant();
        Check(OpenProcessToken(process, 8, out var token));
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            _ = GetTokenInformation(token, 10, IntPtr.Zero, 0, out var length);
            if (Marshal.GetLastWin32Error() != 122 || length is < 56 or > 65536) throw new IOException("HostAuthorityUnavailable");
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Check(GetTokenInformation(token, 10, buffer, length, out var returned));
                if (returned < 56 || returned > length) throw new IOException("HostAuthorityUnavailable");
                var logon = ((ulong)unchecked((uint)Marshal.ReadInt32(buffer, 12)) << 32 | unchecked((uint)Marshal.ReadInt32(buffer, 8))).ToString(CultureInfo.InvariantCulture);
                var bootBuffer = Marshal.AllocHGlobal(32);
                try
                {
                    if (NtQuerySystemInformation(90, bootBuffer, 32, out var bootLength) != 0 || bootLength is < 16 or > 32)
                        throw new IOException("HostAuthorityUnavailable");
                    var boot = Marshal.PtrToStructure<Guid>(bootBuffer);
                    if (boot == Guid.Empty || fileTime <= 0 || identity.User is null) throw new IOException("HostAuthorityUnavailable");
                    var verifiedImage = new StringBuilder(32768); var verifiedSize = verifiedImage.Capacity;
                    Check(QueryFullProcessImageName(process, 0, verifiedImage, ref verifiedSize));
                    Check(GetProcessTimes(process, out var verified, out _, out _, out _));
                    if (created.Low != verified.Low || created.High != verified.High || WaitForSingleObject(process, 0) != 258 ||
                        !image.ToString().Equals(verifiedImage.ToString(), StringComparison.OrdinalIgnoreCase)) throw new IOException("OwnerIdentityMismatch");
                    return new(pid, DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), digest,
                        fileTime.ToString(CultureInfo.InvariantCulture), identity.User.Value, logon, boot.ToString("D"));
                }
                finally { Marshal.FreeHGlobal(bootBuffer); }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    public static void Verify(LegacyBridgeProcess expected)
    {
        if (expected is null || Inspect(expected.Pid) != expected) throw new IOException("OwnerIdentityMismatch");
    }

    public static LegacyBridgeProcess PipePeer(PipeStream pipe, bool serverSide)
    {
        if (!pipe.IsConnected) throw new IOException("HostAuthorityUnavailable");
        var pid = PeerPid(pipe.SafePipeHandle, serverSide);
        var evidence = Inspect(checked((int)pid));
        if (!pipe.IsConnected || PeerPid(pipe.SafePipeHandle, serverSide) != pid) throw new IOException("OwnerIdentityMismatch");
        return evidence;
    }

    // Establish trust from the private inherited OS pipe and the original OS parent before reading bootstrap bytes.
    public static LegacyBridgeProcess InheritedParent()
    {
        using var input = new SafePipeHandle(GetStdHandle(-10), false);
        var pipeParent = PeerPid(input, false);
        using var current = OpenProcess(0x1000, false, Environment.ProcessId);
        var information = new ProcessBasicInformation();
        if (NtQueryInformationProcess(current, 0, ref information, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0 ||
            information.ParentProcessId.ToInt64() != pipeParent) throw new IOException("OwnerIdentityMismatch");
        return Inspect(checked((int)pipeParent));
    }

    public static string RootIdentity(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith("\\\\", StringComparison.Ordinal)) throw new IOException("OwnerIdentityMismatch");
        using var directory = Native.CreateFile(root, 0, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (directory.IsInvalid) throw new IOException("OwnerIdentityMismatch");
        Check(Native.GetFileInformationByHandle(directory, out var attributes));
        if ((attributes.Attributes & 0x10) == 0 || (attributes.Attributes & 0x400) != 0) throw new IOException("OwnerIdentityMismatch");
        Check(GetFileInformationByHandleEx(directory, 18, out var identity, (uint)Marshal.SizeOf<FileIdInformation>()));
        var path = new StringBuilder(32768);
        var size = Native.GetFinalPathNameByHandle(directory, path, (uint)path.Capacity, 1);
        if (size == 0 || size >= path.Capacity || !path.ToString().StartsWith("\\\\?\\Volume{", StringComparison.OrdinalIgnoreCase)) throw new IOException("OwnerIdentityMismatch");
        var text = path.ToString(); var end = text.IndexOf('}');
        if (end <= 11 || !Guid.TryParse(text.AsSpan(11, end - 11), out var volume) || volume == Guid.Empty || identity.Low == 0 && identity.High == 0)
            throw new IOException("OwnerIdentityMismatch");
        return (text[..(end + 1)] + "\\").ToLowerInvariant() + "|fileid128:" + identity.Low.ToString("x16", CultureInfo.InvariantCulture) + identity.High.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static uint PeerPid(SafePipeHandle pipe, bool serverSide)
    {
        Check(serverSide ? GetNamedPipeClientProcessId(pipe, out var pid) : GetNamedPipeServerProcessId(pipe, out pid));
        if (pid == 0) throw new IOException("HostAuthorityUnavailable");
        return pid;
    }
    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileIdInformation { public ulong Volume; public ulong Low; public ulong High; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessBasicInformation
    { public IntPtr Reserved; public IntPtr Peb; public IntPtr Reserved2; public IntPtr Reserved3; public IntPtr ProcessId; public IntPtr ParentProcessId; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime created, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdInformation information, uint size);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int size, out int returned);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int size, out int returned);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind, ref ProcessBasicInformation information, int size, out int returned);
}
