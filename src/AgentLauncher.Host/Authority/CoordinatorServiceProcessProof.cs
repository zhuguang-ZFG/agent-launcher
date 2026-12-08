using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

/// <summary>OS-derived evidence for the one fixed machine coordinator service process.</summary>
internal sealed class CoordinatorServiceProcessProof : IDisposable
{
    private const uint ProcessAccess = 0x00101000; // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    private const uint TokenQuery = 0x0008;
    private const uint SeGroupEnabled = 0x00000004;
    private const int TokenUser = 1;
    private const int TokenGroups = 2;
    private const int TokenStatistics = 10;
    private const int TokenRestrictedSids = 11;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly SafeProcessHandle process;
    private readonly PayloadTrustLease payloadTrust;
    private bool disposed;

    private CoordinatorServiceProcessProof(SafeProcessHandle process, ServiceObservation? service,
        ProcessEvidence evidence, string imagePath, string serviceSid, PayloadTrustLease payloadTrust)
    {
        this.process = process;
        this.payloadTrust = payloadTrust;
        ServiceObservation = service;
        ProcessEvidence = evidence;
        ImagePath = imagePath;
        ServiceSid = serviceSid;
    }

    internal ServiceObservation? ServiceObservation { get; }
    internal ProcessEvidence ProcessEvidence { get; }
    internal string ImagePath { get; }
    internal string ServiceSid { get; }

    // Standard rights DELETE/WRITE_DAC/WRITE_OWNER plus file data, append, EA,
    // delete-child and attribute writes. READ_CONTROL and FILE_READ_EA are reads.
    internal static bool HasPayloadMutationRights(uint accessMask) => (accessMask & 0x500D0156) != 0;

    internal static void VerifyEntrypointManifestDigest(System.Text.Json.JsonElement manifest, string executableDigest)
    {
        if (!IsDigest(executableDigest) || !manifest.TryGetProperty("files", out var files) ||
            files.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw Recovery("The fixed payload manifest has no valid file inventory.");
        var executables = files.EnumerateArray().Where(entry => entry.ValueKind == System.Text.Json.JsonValueKind.Object &&
            entry.TryGetProperty("path", out var path) && path.ValueKind == System.Text.Json.JsonValueKind.String &&
            path.GetString() == "AgentLauncher.Host.exe").ToArray();
        if (executables.Length != 1 || !executables[0].TryGetProperty("sha256", out var digest) ||
            digest.ValueKind != System.Text.Json.JsonValueKind.String || digest.GetString() != executableDigest)
            throw Recovery("The running executable digest does not match its unique fixed manifest entry.");
    }

    /// <summary>Observe only the fixed SCM service; this API accepts no service, path, or argv.</summary>
    internal static CoordinatorServiceProcessProof Observe()
    {
        if (!OperatingSystem.IsWindows()) throw Unavailable("Windows service process evidence is required.");
        try
        {
            var service = CoordinatorServiceInspection.Observe();
            VerifyService(service);
            var pid = checked((int)(service.ProcessId ?? 0));
            if (pid <= 0) throw Recovery("SCM did not report a running service process.");
            return ObserveCore(service, ExpectedImagePath(service.ImagePath), pid, retainProgramDataAnchors: true);
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (ObservedFailure(error))
        {
            throw Unavailable("The operating system could not prove the fixed coordinator process identity.");
        }
    }

    // An SCM-issued service token with SERVICE_SID_TYPE_RESTRICTED carries only
    // the service SID, Everyone, its logon SID and WRITE_RESTRICTED in the
    // restricting list, so it cannot open the SCM object or the stock ProgramData
    // ancestors. The service proves its own process, token and fixed payload
    // instead; the elevated host still observes SCM with Observe().
    internal static CoordinatorServiceProcessProof ObserveServiceSelf()
    {
        if (!OperatingSystem.IsWindows()) throw Unavailable("Windows service process evidence is required.");
        try
        {
            var pid = Environment.ProcessId;
            using var current = OpenProcess(ProcessAccess, false, pid);
            if (current.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var imagePath = ExpectedImagePath("\"" + ProcessImage(current) + "\" authority serve");
            return ObserveCore(null, imagePath, pid, retainProgramDataAnchors: false);
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (ObservedFailure(error))
        {
            throw Unavailable("The operating system could not prove the fixed coordinator process identity.");
        }
    }

    private static CoordinatorServiceProcessProof ObserveCore(ServiceObservation? service, string imagePath,
        int pid, bool retainProgramDataAnchors)
    {
        SafeProcessHandle? retained = null;
        PayloadTrustLease? payload = null;
        try
        {
            var expectedSid = AuthorityPlanning.ServiceSid(CoordinatorServiceInspection.ServiceName);
            payload = PayloadTrustLease.Open(imagePath, expectedSid, retainProgramDataAnchors);
            payload.Verify();
            retained = OpenProcess(ProcessAccess, false, pid);
            if (retained.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

            var evidence = Inspect(retained, pid, expectedSid, imagePath);
            payload.VerifyExecutableDigest(evidence.Identity.ExecutableDigest);
            if (service is not null)
            {
                var reopened = CoordinatorServiceInspection.Observe();
                VerifyService(reopened);
                if (!SameServiceObservation(reopened, service))
                    throw Recovery("The fixed SCM service changed while its process was inspected.");
                service = reopened;
            }
            VerifyProcess(retained, evidence, imagePath, expectedSid);

            var result = new CoordinatorServiceProcessProof(retained, service, evidence, imagePath, expectedSid, payload);
            retained = null;
            payload = null;
            return result;
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (ObservedFailure(error))
        {
            throw Unavailable("The operating system could not prove the fixed coordinator process identity.");
        }
        finally { retained?.Dispose(); payload?.Dispose(); }
    }

    private static bool ObservedFailure(Exception error) => error is Win32Exception or IOException or
        UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException or
        CryptographicException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException;

    internal void VerifyStillValid()
    {
        if (disposed || process.IsClosed) throw Recovery("The retained coordinator process proof is no longer available.");
        try
        {
            if (ServiceObservation is { } original)
            {
                var current = CoordinatorServiceInspection.Observe();
                VerifyService(current);
                if (!SameServiceObservation(current, original)) throw Recovery("The fixed SCM service observation changed.");
            }
            payloadTrust.Verify();
            payloadTrust.VerifyExecutableDigest(ProcessEvidence.Identity.ExecutableDigest);
            VerifyProcess(process, ProcessEvidence, ImagePath, ServiceSid);
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or CryptographicException or System.Security.SecurityException)
        {
            throw Unavailable("The retained coordinator process identity could not be revalidated.");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        process.Dispose();
        payloadTrust.Dispose();
    }

    private static void VerifyService(ServiceObservation service)
    {
        if (service.ServiceName != CoordinatorServiceInspection.ServiceName || service.State != "running" ||
            service.CurrentState != 4 || service.ProcessId is null or 0)
            throw Recovery("The fixed coordinator service is absent, stopped, or not stable.");
        var image = ExpectedImagePath(service.ImagePath);
        var payloadDigest = Path.GetFileName(Path.GetDirectoryName(image));
        if (payloadDigest is null || !CoordinatorServiceScmWriter.MatchesFixedServiceConfiguration(service,
            CoordinatorServiceInstallation.BuildSpec(payloadDigest)))
            throw Recovery("The fixed coordinator service account or SCM configuration differs from policy.");
    }

    private static bool SameServiceObservation(ServiceObservation left, ServiceObservation right) =>
        left.ServiceName == right.ServiceName && left.State == right.State && left.Error == right.Error &&
        left.Detail == right.Detail && left.AccountName == right.AccountName && left.ServiceSidType == right.ServiceSidType &&
        left.ImagePath == right.ImagePath && left.StartType == right.StartType && left.ServiceType == right.ServiceType &&
        left.ErrorControl == right.ErrorControl && left.TagId == right.TagId && left.DisplayName == right.DisplayName &&
        left.LoadOrderGroup == right.LoadOrderGroup && left.Dependencies is not null && right.Dependencies is not null &&
        left.Dependencies.SequenceEqual(right.Dependencies, StringComparer.OrdinalIgnoreCase) &&
        left.CurrentState == right.CurrentState && left.ControlsAccepted == right.ControlsAccepted &&
        left.Win32ExitCode == right.Win32ExitCode && left.ServiceSpecificExitCode == right.ServiceSpecificExitCode &&
        left.CheckPoint == right.CheckPoint && left.WaitHint == right.WaitHint && left.ProcessId == right.ProcessId &&
        left.ServiceFlags == right.ServiceFlags && left.OwnerSid == right.OwnerSid && left.GroupSid == right.GroupSid &&
        left.SecurityDescriptorSddl == right.SecurityDescriptorSddl && left.SecurityDescriptorDigest == right.SecurityDescriptorDigest;

    private static string ExpectedImagePath(string? configured)
    {
        var storePath = FixedCoordinationStore.ResolvePath();
        var programData = Path.GetDirectoryName(storePath);
        if (string.IsNullOrWhiteSpace(programData) || !Path.IsPathFullyQualified(programData))
            throw Unavailable("The ProgramData trust anchor could not be resolved.");
        var prefix = Path.Combine(programData, CoordinatorServiceInspection.ServiceName, "bin") + Path.DirectorySeparatorChar;
        if (configured is null || !configured.StartsWith('"')) throw Recovery("SCM ImagePath is not the required quoted command.");
        var closeQuote = configured.IndexOf('"', 1);
        if (closeQuote < 0 || configured[(closeQuote + 1)..] != " authority serve")
            throw Recovery("SCM ImagePath has unexpected arguments.");
        var image = configured[1..closeQuote];
        if (!Path.IsPathFullyQualified(image)) throw Recovery("SCM ImagePath must name an absolute executable path.");
        var fullPrefix = Path.GetFullPath(prefix);
        var fullImage = Path.GetFullPath(image);
        if (!fullImage.StartsWith(fullPrefix, StringComparison.OrdinalIgnoreCase) ||
            !fullImage.EndsWith(Path.DirectorySeparatorChar + "AgentLauncher.Host.exe", StringComparison.OrdinalIgnoreCase))
            throw Recovery("SCM ImagePath is outside the fixed coordinator payload location.");
        var directory = Path.GetDirectoryName(fullImage)!;
        var digest = Path.GetFileName(directory);
        if (!IsDigest(digest) || !string.Equals(Path.GetDirectoryName(directory),
                Path.GetFullPath(Path.Combine(programData, CoordinatorServiceInspection.ServiceName, "bin")),
                StringComparison.OrdinalIgnoreCase))
            throw Recovery("SCM ImagePath does not name one digest-pinned payload directory.");
        return fullImage;
    }

    private static ProcessEvidence Inspect(SafeProcessHandle handle, int pid, string serviceSid, string expectedImage)
    {
        RequireRunning(handle);
        Check(GetProcessTimes(handle, out var created, out _, out _, out _));
        var creation = ((long)created.High << 32) | created.Low;
        if (creation <= 0) throw Unavailable("The service process creation time is unavailable.");
        var image = ProcessImage(handle);
        if (!image.Equals(expectedImage, StringComparison.OrdinalIgnoreCase)) throw Recovery("The running service image differs from SCM ImagePath.");
        var digest = HashFile(image);

        Check(OpenProcessToken(handle, TokenQuery, out var token));
        using (token)
        {
            var userSid = TokenUserSid(token);
            var enabled = TokenHasSid(token, TokenGroups, serviceSid, requireEnabled: true);
            // Restricting SID attributes may be zero; membership is effective
            // for restricted-token access checks. TokenGroups still requires ENABLED.
            var restricted = TokenHasSid(token, TokenRestrictedSids, serviceSid, requireEnabled: false);
            if (userSid != serviceSid || !enabled || !restricted)
                throw Recovery("The process token does not contain the fixed enabled and restricted service SID.");
            var logon = AuthenticationId(token);
            Check(GetProcessTimes(handle, out var verified, out _, out _, out _));
            if (created.Low != verified.Low || created.High != verified.High ||
                !image.Equals(ProcessImage(handle), StringComparison.OrdinalIgnoreCase))
                throw Recovery("The service process identity changed during inspection.");
            RequireRunning(handle);
            return new(new(pid, DateTime.FromFileTimeUtc(creation).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), digest),
                creation.ToString(CultureInfo.InvariantCulture), userSid, logon, BootIdentity());
        }
    }

    private static void VerifyProcess(SafeProcessHandle handle, ProcessEvidence expected, string image, string serviceSid)
    {
        var actual = Inspect(handle, expected.Identity.Pid, serviceSid, image);
        if (actual != expected) throw Recovery("The retained coordinator process evidence changed.");
    }

    private static string ProcessImage(SafeProcessHandle process)
    {
        var buffer = new StringBuilder(32768);
        var length = buffer.Capacity;
        Check(QueryFullProcessImageName(process, 0, buffer, ref length));
        if (length <= 0 || length >= buffer.Capacity) throw Unavailable("The service process image path is invalid.");
        return Path.GetFullPath(buffer.ToString(0, length));
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string TokenUserSid(SafeAccessTokenHandle token)
    {
        var (buffer, size) = TokenInformation(token, TokenUser);
        try
        {
            if (size < IntPtr.Size + sizeof(uint)) throw Unavailable("The process token user SID is truncated.");
            var sid = Marshal.ReadIntPtr(buffer);
            if (!IsValidSid(sid)) throw Unavailable("The process token user SID is invalid.");
            return new SecurityIdentifier(sid).Value;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool TokenHasSid(SafeAccessTokenHandle token, int informationClass, string expectedSid, bool requireEnabled)
    {
        var (buffer, size) = TokenInformation(token, informationClass);
        try
        {
            if (size < IntPtr.Size) throw Unavailable("A process token SID list is truncated.");
            var count = unchecked((uint)Marshal.ReadInt32(buffer));
            var offset = IntPtr.Size == 8 ? 8 : 4;
            var itemSize = Marshal.SizeOf<SidAndAttributes>();
            if (count > 4096 || offset + (long)count * itemSize > size) throw Unavailable("A process token SID list is malformed.");
            for (var index = 0; index < count; index++)
            {
                var item = IntPtr.Add(buffer, checked(offset + (int)index * itemSize));
                var sid = Marshal.ReadIntPtr(item);
                var attributes = unchecked((uint)Marshal.ReadInt32(item, IntPtr.Size));
                if (sid == IntPtr.Zero || !IsValidSid(sid)) throw Unavailable("A process token contains an invalid SID.");
                if (new SecurityIdentifier(sid).Value == expectedSid && (!requireEnabled || (attributes & SeGroupEnabled) != 0)) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string AuthenticationId(SafeAccessTokenHandle token)
    {
        var (buffer, size) = TokenInformation(token, TokenStatistics);
        try
        {
            if (size < 16) throw Unavailable("The process token authentication identity is truncated.");
            var low = unchecked((uint)Marshal.ReadInt32(buffer, 8));
            var high = unchecked((uint)Marshal.ReadInt32(buffer, 12));
            return (((ulong)high << 32) | low).ToString(CultureInfo.InvariantCulture);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static (IntPtr Buffer, int Size) TokenInformation(SafeAccessTokenHandle token, int kind)
    {
        _ = GetTokenInformation(token, kind, IntPtr.Zero, 0, out var size);
        if (Marshal.GetLastWin32Error() != 122 || size is <= 0 or > 65536) throw Unavailable("The process token could not be inspected.");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Check(GetTokenInformation(token, kind, buffer, size, out var returned));
            if (returned <= 0 || returned > size) throw Unavailable("The process token result size is invalid.");
            return (buffer, returned);
        }
        catch { Marshal.FreeHGlobal(buffer); throw; }
    }

    private static string BootIdentity()
    {
        var buffer = Marshal.AllocHGlobal(32);
        try
        {
            var status = NtQuerySystemInformation(90, buffer, 32, out var returned);
            if (status != 0 || returned < 16 || returned > 32) throw Unavailable("The Windows boot identity is unavailable.");
            var boot = Marshal.PtrToStructure<Guid>(buffer);
            if (boot == Guid.Empty) throw Unavailable("The Windows boot identity is empty.");
            return boot.ToString("D");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void RequireRunning(SafeProcessHandle process)
    {
        var result = WaitForSingleObject(process, 0);
        if (result == WaitObject0) throw Recovery("The coordinator process has exited.");
        if (result != WaitTimeout) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool IsDigest(string value) => value.Length == 64 && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    private static ContractError Unavailable(string message) => new("HostAuthorityUnavailable", message);
    private static ContractError Recovery(string message) => new("OwnerRecoveryRequired", message);

    // Pins the fixed store/bin/digest directory chain plus every payload
    // directory and file. The same read-only handles remain live through
    // process-proof use. The restricted service token cannot open the stock
    // ProgramData ancestors, so service-self mode retains the protected store
    // itself and the payload chain only.
    private sealed class PayloadTrustLease : IDisposable
    {
        private const uint ReadControl = 0x00020000;
        private const uint ReadAttributes = 0x00000080;
        private const uint GenericRead = 0x80000000;
        private const uint FileShareRead = 1;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;
        private readonly string directory;
        private readonly string digest;
        private readonly string serviceSid;
        private readonly List<DirectoryLease> directories;
        private readonly List<SafeFileHandle> files;
        private bool disposed;

        private PayloadTrustLease(string directory, string digest, string serviceSid,
            List<DirectoryLease> directories, List<SafeFileHandle> files) =>
            (this.directory, this.digest, this.serviceSid, this.directories, this.files) =
            (directory, digest, serviceSid, directories, files);

        internal static PayloadTrustLease Open(string imagePath, string serviceSid, bool retainProgramDataAnchors)
        {
            var payload = Path.GetDirectoryName(imagePath) ?? throw Recovery("The payload directory is unavailable.");
            var digest = Path.GetFileName(payload);
            if (!IsDigest(digest)) throw Recovery("The payload directory is not digest-pinned.");
            var store = FixedCoordinationStore.ResolvePath();
            var bin = Path.Combine(store, "bin");
            if (!string.Equals(Path.GetDirectoryName(bin), store, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(payload), bin, StringComparison.OrdinalIgnoreCase))
                throw Recovery("The payload is outside the fixed machine trust anchor.");

            var directories = new List<DirectoryLease>();
            var files = new List<SafeFileHandle>();
            try
            {
                if (retainProgramDataAnchors)
                {
                    var programData = Path.GetDirectoryName(store) ?? throw Unavailable("The ProgramData trust anchor is unavailable.");
                    var current = programData[..3];
                    directories.Add(DirectoryLease.OpenForPlan(current, true));
                    foreach (var segment in programData[3..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                    {
                        current = Path.Combine(current, segment);
                        directories.Add(DirectoryLease.OpenForPlan(current, true));
                    }
                }
                directories.Add(DirectoryLease.OpenFixed(store, new SecurityIdentifier(serviceSid), directories.ToArray()));
                directories.Add(DirectoryLease.OpenForPlan(bin, true));
                directories.Add(DirectoryLease.OpenForPlan(payload, true));
                VerifyProtectedDirectory(bin, serviceSid);
                VerifyProtectedDirectory(payload, serviceSid);
                var retainedFileCount = 0;
                RetainPayloadTree(payload, serviceSid, directories, files, ref retainedFileCount, root: true);
                var lease = new PayloadTrustLease(payload, digest, serviceSid, directories, files);
                lease.Verify();
                return lease;
            }
            catch
            {
                for (var index = files.Count - 1; index >= 0; index--) files[index].Dispose();
                for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
                throw;
            }
        }

        internal void Verify()
        {
            if (disposed) throw Recovery("The retained payload trust evidence is closed.");
            try
            {
                foreach (var directoryLease in directories) directoryLease.Verify();
                foreach (var file in files) VerifyFileDescriptor(file, serviceSid, requireProtected: false);
                VerifyRetainedPayloadFiles();
                var observation = CoordinatorPayloadInspection.InspectAt(directory);
                if (observation.State != "Observed" || observation.PayloadDigest != digest ||
                    observation.ManifestDigest is not { Length: 64 } manifestDigest || !IsDigest(manifestDigest) ||
                    !string.Equals(observation.ManifestPath, Path.Combine(directory, "payload-manifest.json"), StringComparison.OrdinalIgnoreCase))
                    throw Recovery("The complete static payload inventory or its trust digest did not validate.");
            }
            catch (ContractError) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            { throw Unavailable("The fixed payload ACL or physical identity could not be revalidated."); }
        }

        internal void VerifyExecutableDigest(string executableDigest)
        {
            if (!IsDigest(executableDigest)) throw Recovery("The running executable digest is invalid.");
            var manifest = WireJson.Parse(File.ReadAllBytes(Path.Combine(directory, "payload-manifest.json")));
            VerifyEntrypointManifestDigest(manifest, executableDigest);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            for (var index = files.Count - 1; index >= 0; index--) files[index].Dispose();
            for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
        }

        private void VerifyRetainedPayloadFiles()
        {
            if (files.Count is < 1 or > 5000) throw Recovery("The retained payload closure is outside its bound.");
            foreach (var file in files)
            {
                if (!GetFileInformationByHandle(file, out var info) || info.Links != 1 ||
                    (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
                    throw Recovery("A retained payload file identity changed.");
            }
        }

        private static void RetainPayloadTree(string path, string serviceSid, List<DirectoryLease> directories,
            List<SafeFileHandle> files, ref int fileCount, bool root = false)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw Recovery("Payload trees cannot contain reparse points.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (directories.Count >= 5000) throw Recovery("The payload directory count exceeds its bound.");
                    var child = DirectoryLease.OpenForPlan(entry, true);
                    VerifyProtectedDirectory(entry, serviceSid, requireProtected: false);
                    directories.Add(child);
                    RetainPayloadTree(entry, serviceSid, directories, files, ref fileCount);
                    continue;
                }

                if (++fileCount > 5000) throw Recovery("The payload file count exceeds its bound.");
                var handle = OpenPayloadFile(entry);
                try { VerifyFileDescriptor(handle, serviceSid, requireProtected: false); files.Add(handle); }
                catch { handle.Dispose(); throw; }
            }
        }

        private static SafeFileHandle OpenPayloadFile(string path)
        {
            var handle = CreateFile(path, GenericRead | ReadControl | ReadAttributes, FileShareRead,
                IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
            if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
                (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
            { handle.Dispose(); throw Recovery("Payload files must be regular, single-link non-reparse files."); }
            return handle;
        }

        private static void VerifyProtectedDirectory(string path, string sid, bool requireProtected = true)
        {
            using var handle = CreateFile(path, ReadControl | ReadAttributes, FileShareRead, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            VerifyFileDescriptor(handle, sid, requireProtected);
            if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != FileAttributeDirectory)
                throw Recovery("Payload directories must be physical directories.");
        }

        private static void VerifyFileDescriptor(SafeFileHandle handle, string serviceSid, bool requireProtected)
        {
            var result = GetSecurityInfo(handle, 1, 0x5, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
            try
            {
                if (result != 0 || descriptor == IntPtr.Zero) throw new Win32Exception(checked((int)result));
                var length = GetSecurityDescriptorLength(descriptor);
                if (length is < 20 or > 131072) throw Recovery("A payload security descriptor is invalid.");
                var bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, (int)length);
                var security = new RawSecurityDescriptor(bytes, 0);
                var admin = AdministratorsSid;
                if (security.Owner != SystemSid && security.Owner != admin || security.DiscretionaryAcl is not { } acl ||
                    (requireProtected && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0))
                    throw Recovery("Payload objects must be SYSTEM/Administrators-owned with protected directory DACLs.");
                foreach (GenericAce genericAce in acl)
                {
                    if (genericAce is not CommonAce { IsCallback: false } ace)
                        throw Recovery("Payload ACL contains an unsupported access rule.");
                    if (ace.AceQualifier == AceQualifier.AccessDenied) continue;
                    if (ace.AceQualifier != AceQualifier.AccessAllowed)
                        throw Recovery("Payload ACL contains an unsupported access rule.");
                    var principal = ace.SecurityIdentifier;
                    if (principal == SystemSid || principal == admin) continue;
                    if (principal.Value == serviceSid && HasPayloadMutationRights(unchecked((uint)ace.AccessMask)))
                        throw Recovery("The service SID has payload mutation rights.");
                    if (HasPayloadMutationRights(unchecked((uint)ace.AccessMask)))
                        throw Recovery("A non-administrator principal can modify the payload.");
                }
            }
            finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
        }

    }

    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)] private struct PayloadFileInfo { public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime created, out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr information, int size, out int returned);
    [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsValidSid(IntPtr sid);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int kind, IntPtr information, int size, out int returned);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out PayloadFileInfo info);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr LocalFree(IntPtr memory);
}
