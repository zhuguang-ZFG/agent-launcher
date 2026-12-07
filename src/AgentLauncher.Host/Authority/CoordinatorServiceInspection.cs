using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed record ServiceObservation(string State, string? Error = null, string? Detail = null)
{
    public string ServiceName { get; init; } = CoordinatorServiceInspection.ServiceName;
    public string? AccountName { get; init; }
    public uint? ServiceSidType { get; init; }
    public string? ImagePath { get; init; }
    public uint? StartType { get; init; }
    public uint? ServiceType { get; init; }
    public uint? ErrorControl { get; init; }
    public uint? TagId { get; init; }
    public string? DisplayName { get; init; }
    public string? LoadOrderGroup { get; init; }
    public IReadOnlyList<string>? Dependencies { get; init; }
    public uint? CurrentState { get; init; }
    public uint? ControlsAccepted { get; init; }
    public uint? Win32ExitCode { get; init; }
    public uint? ServiceSpecificExitCode { get; init; }
    public uint? CheckPoint { get; init; }
    public uint? WaitHint { get; init; }
    public uint? ProcessId { get; init; }
    public uint? ServiceFlags { get; init; }
    public string? OwnerSid { get; init; }
    public string? GroupSid { get; init; }
    public string? SecurityDescriptorSddl { get; init; }
    public string? SecurityDescriptorDigest { get; init; }
}

// Inspection deliberately has no service mutation imports or configurable service name.
internal static class CoordinatorServiceInspection
{
    internal const string ServiceName = "ChipDeck.Coordinator.v1";
    private const uint ScManagerConnect = 0x0001;
    private const uint QueryConfig = 0x0001;
    private const uint QueryStatus = 0x0004;
    private const uint ReadControl = 0x00020000;
    private const uint OwnerGroupDacl = 0x00000007;
    private const int InsufficientBuffer = 122;

    internal static ServiceObservation Observe()
    {
        var observed = new ServiceObservation("unavailable");
        if (!OperatingSystem.IsWindows()) return observed with { Error = "PlatformNotSupported", Detail = "SCM inspection requires Windows." };
        try
        {
            using var manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager.IsInvalid) return Failure(observed, Marshal.GetLastWin32Error(), "OpenSCManager");
            using var service = OpenServiceW(manager, ServiceName, QueryConfig | QueryStatus | ReadControl);
            if (service.IsInvalid) return Failure(observed, Marshal.GetLastWin32Error(), "OpenService");

            var config = QueryBuffer((IntPtr buffer, uint size, out uint needed) => QueryServiceConfigW(service, buffer, size, out needed), 8192);
            try { observed = ParseConfiguration(observed, config.Pointer, config.Length); }
            finally { Marshal.FreeHGlobal(config.Pointer); }

            var sid = QueryBuffer((IntPtr buffer, uint size, out uint needed) => QueryServiceConfig2W(service, 5, buffer, size, out needed), 8192);
            try
            {
                if (sid.Length < sizeof(uint)) throw new InvalidDataException("SCM returned an incomplete service SID type.");
                observed = observed with { ServiceSidType = unchecked((uint)Marshal.ReadInt32(sid.Pointer)) };
            }
            finally { Marshal.FreeHGlobal(sid.Pointer); }

            var security = QueryBuffer((IntPtr buffer, uint size, out uint needed) => QueryServiceObjectSecurity(service, OwnerGroupDacl, buffer, size, out needed), 131_072);
            try
            {
                var bytes = new byte[checked((int)security.Length)];
                Marshal.Copy(security.Pointer, bytes, 0, bytes.Length);
                observed = ParseSecurity(observed, bytes);
            }
            finally { Marshal.FreeHGlobal(security.Pointer); }

            var status = QueryBuffer((IntPtr buffer, uint size, out uint needed) => QueryServiceStatusEx(service, 0, buffer, size, out needed), 8192);
            try
            {
                var bytes = new byte[checked((int)status.Length)];
                Marshal.Copy(status.Pointer, bytes, 0, bytes.Length);
                observed = ParseStatus(observed, bytes);
            }
            finally { Marshal.FreeHGlobal(status.Pointer); }
            return observed;
        }
        catch (Win32Exception error) { return Failure(observed, error.NativeErrorCode, "SCM query"); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or OverflowException or DllNotFoundException or EntryPointNotFoundException)
        {
            return observed with { State = "unavailable", Error = "InvalidServiceObservation", Detail = error.Message };
        }
    }

    internal static ServiceObservation Failure(ServiceObservation observed, int error, string operation) => observed with
    {
        State = error switch { 1060 => "absent", 5 => "access-denied", 1072 => "marked-for-delete", _ => "unavailable" },
        Error = "Win32:" + error.ToString(CultureInfo.InvariantCulture),
        Detail = operation + " failed (" + error.ToString(CultureInfo.InvariantCulture) + ").",
    };

    internal static ServiceObservation ParseConfiguration(ServiceObservation observed, IntPtr buffer, uint length)
    {
        if (buffer == IntPtr.Zero || length < Marshal.SizeOf<ServiceConfig>()) throw new InvalidDataException("SCM configuration is truncated.");
        var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
        return observed with
        {
            ServiceType = config.ServiceType, StartType = config.StartType, ErrorControl = config.ErrorControl,
            ImagePath = ReadString(buffer, length, config.BinaryPath), LoadOrderGroup = ReadString(buffer, length, config.LoadOrderGroup),
            TagId = config.TagId, Dependencies = ReadDependencies(buffer, length, config.Dependencies),
            AccountName = ReadString(buffer, length, config.AccountName), DisplayName = ReadString(buffer, length, config.DisplayName),
        };
    }

    internal static ServiceObservation ParseStatus(ServiceObservation observed, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 9 * sizeof(uint)) throw new InvalidDataException("SCM process status is not the expected size.");
        var type = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var state = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        if (observed.ServiceType is { } configured && configured != type) throw new InvalidDataException("SCM configuration and status service types changed during inspection.");
        return observed with
        {
            State = state switch { 1 => "stopped", 4 => "running", _ => "unavailable" },
            Error = state is 1 or 4 ? null : "ServiceNotStable",
            Detail = state is 1 or 4 ? null : "SCM reported a pending, paused, or unknown service state.",
            ServiceType = type, CurrentState = state,
            ControlsAccepted = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]),
            Win32ExitCode = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]),
            ServiceSpecificExitCode = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]),
            CheckPoint = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]),
            WaitHint = BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]),
            ProcessId = BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]),
            ServiceFlags = BinaryPrimitives.ReadUInt32LittleEndian(bytes[32..]),
        };
    }

    internal static ServiceObservation ParseSecurity(ServiceObservation observed, byte[] bytes)
    {
        var descriptor = new RawSecurityDescriptor(bytes, 0);
        if (descriptor.Owner is null || descriptor.Group is null || descriptor.DiscretionaryAcl is null ||
            (descriptor.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative)) !=
            (ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative) || descriptor.BinaryLength != bytes.Length)
            throw new InvalidDataException("SCM did not return a complete owner/group/DACL descriptor.");
        return observed with
        {
            OwnerSid = descriptor.Owner.Value, GroupSid = descriptor.Group.Value,
            SecurityDescriptorSddl = descriptor.GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access),
            SecurityDescriptorDigest = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        };
    }

    private static string? ReadString(IntPtr buffer, uint length, IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return null;
        var offset = Offset(buffer, length, pointer);
        for (var end = offset; end <= (long)length - 2; end += 2)
            if (Marshal.ReadInt16(buffer, checked((int)end)) == 0)
                return Marshal.PtrToStringUni(pointer, checked((int)((end - offset) / 2)));
        throw new InvalidDataException("SCM configuration string has no in-buffer terminator.");
    }

    private static IReadOnlyList<string> ReadDependencies(IntPtr buffer, uint length, IntPtr pointer)
    {
        var values = new List<string>();
        if (pointer == IntPtr.Zero) return values.AsReadOnly();
        var offset = Offset(buffer, length, pointer);
        while (offset <= (long)length - 2)
        {
            if (Marshal.ReadInt16(buffer, checked((int)offset)) == 0) return values.AsReadOnly();
            var value = ReadString(buffer, length, IntPtr.Add(buffer, checked((int)offset)))!;
            values.Add(value);
            offset += (value.Length + 1L) * 2;
        }
        throw new InvalidDataException("SCM dependencies have no in-buffer final terminator.");
    }

    private static long Offset(IntPtr buffer, uint length, IntPtr pointer)
    {
        var offset = checked(pointer.ToInt64() - buffer.ToInt64());
        if (offset < Marshal.SizeOf<ServiceConfig>() || offset > (long)length - 2 || offset % 2 != 0)
            throw new InvalidDataException("SCM configuration string pointer is outside its buffer.");
        return offset;
    }

    private delegate bool Query(IntPtr buffer, uint size, out uint needed);

    private static (IntPtr Pointer, uint Length) QueryBuffer(Query query, uint maximum)
    {
        if (query(IntPtr.Zero, 0, out var needed)) throw new InvalidDataException("SCM query unexpectedly accepted an empty buffer.");
        var error = Marshal.GetLastWin32Error();
        if (error != InsufficientBuffer) throw new Win32Exception(error);
        // A small bounded retry handles configuration growth without trusting unbounded native sizes.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (needed == 0 || needed > maximum) throw new InvalidDataException("SCM query buffer size is outside its limit.");
            var size = needed;
            var buffer = Marshal.AllocHGlobal(checked((int)size));
            var retained = false;
            try
            {
                if (query(buffer, size, out needed))
                {
                    if (needed == 0 || needed > size) throw new InvalidDataException("SCM query returned an invalid result size.");
                    retained = true;
                    return (buffer, needed);
                }
                error = Marshal.GetLastWin32Error();
                if (error != InsufficientBuffer) throw new Win32Exception(error);
            }
            finally { if (!retained) Marshal.FreeHGlobal(buffer); }
        }
        throw new InvalidDataException("SCM configuration kept changing during inspection.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        public uint ServiceType, StartType, ErrorControl;
        public IntPtr BinaryPath, LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies, AccountName, DisplayName;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint access);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string serviceName, uint access);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(ServiceHandle service, IntPtr buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig2W(ServiceHandle service, uint level, IntPtr buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, uint level, IntPtr buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceObjectSecurity(ServiceHandle service, uint information, IntPtr buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
