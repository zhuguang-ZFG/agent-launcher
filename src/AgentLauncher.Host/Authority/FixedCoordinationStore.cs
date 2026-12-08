using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal static class FixedCoordinationStore
{
    private const string DirectoryName = "ChipDeck.Coordinator.v1";
    private static readonly Guid ProgramData = new("62ab5d82-fdc1-4dc3-a9dd-070d1d495d97");

    internal sealed record Diagnostic(string? Error, string? Path, string? Detail);

    internal sealed record PlanAnchor(string Path, string IdentityKey, string SecurityDescriptorDigest);
    internal sealed record PlanObservation(string State, string? Path, ImmutableArray<PlanAnchor> Anchors,
        string? ParentIdentity, string? TargetIdentity, string? ErrorCode, string? Detail, string? SecurityDescriptorDigest);

    internal static PlanObservation ObserveForPlan()
    {
        try { return ObserveForPlanCore(ResolvePath(), true); }
        catch (Exception error) when (ObservationFailure(error))
        { return new("unavailable", null, [], null, null, "HostAuthorityUnavailable", "path-unavailable", null); }
    }

    // Isolated native-test seam only. Production callers cannot supply the path
    // or substitute environment-derived locations for the Known Folder anchor.
    internal static PlanObservation ObserveForPlanAt(string absoluteIsolatedPath) => ObserveForPlanCore(absoluteIsolatedPath, false);

    private static PlanObservation ObserveForPlanCore(string storePath, bool verifyMachineAnchors)
    {
        var retained = new List<DirectoryLease>();
        var observed = ImmutableArray.CreateBuilder<PlanAnchor>();
        string? parentIdentity = null;
        try
        {
            if (!Path.IsPathFullyQualified(storePath) || storePath.Length < 4 || storePath[1] != ':' || storePath[2] != '\\' ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(storePath), storePath) || storePath.EndsWith('\\'))
                throw Unavailable();
            var parentPath = Path.GetDirectoryName(storePath) ?? throw Unavailable();
            var path = parentPath[..3];
            retained.Add(DirectoryLease.OpenForPlan(path, verifyMachineAnchors));
            foreach (var segment in parentPath[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                path = Path.Combine(path, segment);
                retained.Add(DirectoryLease.OpenForPlan(path, verifyMachineAnchors));
            }
            foreach (var anchor in retained)
                observed.Add(new(anchor.Path, anchor.IdentityKey, anchor.ObserveSecurityDescriptorDigest()));
            var parent = retained[^1];
            parentIdentity = parent.IdentityKey;
            foreach (var anchor in retained) anchor.Verify();
            using var target = parent.ObserveChildForPlan(Path.GetFileName(storePath));
            var digest = target?.ObserveSecurityDescriptorDigest();
            foreach (var anchor in retained) anchor.Verify();
            target?.Verify();
            // Re-read all descriptors as well as file IDs before releasing handles;
            // an ACL change during observation cannot become a frozen plan.
            for (var index = 0; index < retained.Count; index++)
                if (retained[index].ObserveSecurityDescriptorDigest() != observed[index].SecurityDescriptorDigest)
                    throw Unavailable();
            if (target is not null && target.ObserveSecurityDescriptorDigest() != digest) throw Unavailable();
            foreach (var anchor in retained) anchor.Verify();
            return new(target is null ? "absent" : "present", storePath, observed.ToImmutable(), parentIdentity,
                target?.IdentityKey, null, null, digest);
        }
        catch (Exception error) when (ObservationFailure(error))
        {
            var detail = error is Win32Exception native && native.NativeErrorCode == 5 ? "access-denied" : "identity-or-access-unverified";
            return new("unavailable", storePath, observed.ToImmutable(), parentIdentity, null,
                "HostAuthorityUnavailable", detail, null);
        }
        finally
        {
            for (var index = retained.Count - 1; index >= 0; index--) retained[index].Dispose();
        }
    }

    private static bool ObservationFailure(Exception error) => error is ContractError or Win32Exception or UnauthorizedAccessException or
        IOException or System.Security.SecurityException or ArgumentException or NotSupportedException;

    internal static Diagnostic Diagnose()
    {
        string? storePath = null;
        try
        {
            storePath = ResolvePath();
            using var store = OpenVerified(storePath);
            return new(null, storePath, null);
        }
        catch (Exception error) when (error is ContractError or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Classification is informational only. A path probe cannot substitute for handle and ACL checks.
            return new("HostAuthorityUnavailable", storePath, storePath is null ? "path-unavailable" : ClassifyFailure(storePath));
        }
    }

    internal static string ResolvePath() => Path.Combine(ProgramDataPath(), DirectoryName);

    internal static DirectoryLease OpenVerified() => OpenVerified(ResolvePath());

    // The fixed service's restricted token cannot open the stock ProgramData
    // ancestors. Verify the same protected store descriptor as that service SID
    // without retaining parent handles; only the SCM service uses this path.
    internal static DirectoryLease OpenVerifiedForService() =>
        DirectoryLease.OpenFixed(ResolvePath(),
            new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)));

    // Only the fixed expected-absent plan may create the machine trust anchor.
    // All original parent handles transfer to the child on successful creation.
    internal static DirectoryLease CreateExpectedAbsent(AuthorityPlan plan, Action verifyWriter)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(verifyWriter);
        var storePath = ResolvePath();
        if (plan.CoordinationStore is not { State: "absent", ErrorCode: null, TargetIdentity: null } frozen ||
            !plan.Precondition.ExpectedAbsent || !StringComparer.OrdinalIgnoreCase.Equals(frozen.Path, storePath) ||
            frozen.Anchors.IsDefaultOrEmpty || frozen.ParentIdentity != frozen.Anchors[^1].IdentityKey)
            throw HostAuthority.Recovery();
        var parentPath = Path.GetDirectoryName(storePath) ?? throw Unavailable();
        var expectedPaths = new List<string> { parentPath[..3] };
        var path = parentPath[..3];
        foreach (var segment in parentPath[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, segment);
            expectedPaths.Add(path);
        }
        if (expectedPaths.Count != frozen.Anchors.Length) throw HostAuthority.Recovery();

        var anchors = new List<DirectoryLease>();
        DirectoryLease? parent = null;
        DirectoryLease? created = null;
        try
        {
            verifyWriter();
            for (var index = 0; index < expectedPaths.Count; index++)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(expectedPaths[index], frozen.Anchors[index].Path))
                    throw HostAuthority.Recovery();
                var last = index == expectedPaths.Count - 1;
                var retained = DirectoryLease.OpenFixed(expectedPaths[index], anchors: last ? anchors.ToArray() : null);
                if (last) parent = retained;
                else anchors.Add(retained);
                retained.BindProvisioningPlanAnchor(frozen.Anchors[index]);
            }
            if (parent is null || parent.IdentityKey != frozen.ParentIdentity) throw HostAuthority.Recovery();
            parent.Verify();
            // The writer-lease parent cannot observe a child; re-observe read-only
            // before mutation. The actual creation below uses FILE_CREATE, so a
            // child appearing after this observation still cannot be adopted.
            var observed = ObserveForPlan();
            if (observed.State != "absent" || observed.ErrorCode is not null || observed.TargetIdentity is not null ||
                !StringComparer.OrdinalIgnoreCase.Equals(observed.Path, frozen.Path) ||
                observed.ParentIdentity != frozen.ParentIdentity || observed.Anchors.Length != frozen.Anchors.Length ||
                !observed.Anchors.SequenceEqual(frozen.Anchors))
                throw HostAuthority.Recovery();
            verifyWriter();
            parent.Verify();
            created = ProvisioningStoreCreator.CreateExpectedAbsent(parent, AuthorityPlanning.ServiceName,
                new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)));
            created.TransferProvisioningParentOwnership();
            parent = null; // The new child owns the final parent and all physical ancestors.
            anchors.Clear();
            created.Verify();
            var result = created;
            created = null;
            return result;
        }
        finally
        {
            try { created?.Dispose(); }
            finally
            {
                if (parent is not null) parent.Dispose();
                else for (var index = anchors.Count - 1; index >= 0; index--) anchors[index].Dispose();
            }
        }
    }

    private static DirectoryLease OpenVerified(string storePath)
    {
        var programData = Path.GetDirectoryName(storePath) ?? throw Unavailable();
        if (!Path.IsPathFullyQualified(programData) || programData.Length < 3 || programData[1] != ':' || programData[2] != '\\')
            throw Unavailable();
        var anchors = new List<DirectoryLease>();
        try
        {
            var parent = programData[..3];
            anchors.Add(DirectoryLease.OpenFixed(parent));
            foreach (var segment in programData[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                parent = Path.Combine(parent, segment);
                anchors.Add(DirectoryLease.OpenFixed(parent));
            }
            // The protected store DACL grants record/file write only to the fixed
            // virtual service SID. Verify the store as that coordinator, never as
            // the current administrator token's user.
            return DirectoryLease.OpenFixed(storePath,
                new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)), anchors.ToArray());
        }
        catch
        {
            for (var index = anchors.Count - 1; index >= 0; index--) anchors[index].Dispose();
            throw;
        }
    }

    internal static string ClassifyFailure(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory
                ? "identity-or-acl-unverified" : "unsupported-path";
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return "missing"; }
        catch (UnauthorizedAccessException) { return "access-denied"; }
        catch (IOException) { return "path-unavailable"; }
    }

    private static string ProgramDataPath()
    {
        // Ask Windows for the machine's default path, never the process environment or current directory.
        var result = SHGetKnownFolderPath(ProgramData, 0x00000400, IntPtr.Zero, out var value); // KF_FLAG_DEFAULT_PATH
        try
        {
            if (result != 0 || Marshal.PtrToStringUni(value) is not { Length: >= 3 } path)
                throw Unavailable();
            return path;
        }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    private static ContractError Unavailable() => new("HostAuthorityUnavailable", "The fixed machine coordination store cannot be verified.");

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
