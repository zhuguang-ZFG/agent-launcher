using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Authority;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceInspectionChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 SCM absence access denial deletion and unavailable remain distinct", evidence =>
        {
            var expected = new Dictionary<int, string> { [1060] = "absent", [5] = "access-denied", [1072] = "marked-for-delete", [1722] = "unavailable" };
            foreach (var pair in expected)
            {
                var observed = CoordinatorServiceInspection.Failure(new("unavailable"), pair.Key, "fixture");
                Require(observed.State == pair.Value && observed.Error == "Win32:" + pair.Key && observed.Detail is not null,
                    "An SCM failure lost its distinct state or native error.");
                Require(observed.AccountName is null && observed.CurrentState is null, "Failure invented configuration or status.");
                evidence[pair.Key.ToString()] = observed;
            }
        });
        Check("F06 SCM configuration freezes exact account image arguments and dependencies", evidence =>
        {
            using var fixture = new ConfigurationFixture();
            var observed = CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length);
            Require(observed.ImagePath == "\"C:\\ProgramData\\ChipDeck.Coordinator.v1\\bin\\digest\\AgentLauncher.Host.exe\" authority serve",
                "SCM image path or arguments were normalized or lost.");
            Require(observed.AccountName == "NT SERVICE\\ChipDeck.Coordinator.v1" && observed.StartType == 2 && observed.ServiceType == 0x10,
                "SCM account, startup mode, or service type was not frozen.");
            Require(observed.ErrorControl == 1 && observed.TagId == 7 && observed.LoadOrderGroup == "group" && observed.DisplayName == "芯舟 Coordinator",
                "SCM configuration fields were omitted.");
            Require(observed.Dependencies is not null && observed.Dependencies.SequenceEqual(new[] { "RpcSs", "+group" }), "SCM dependencies changed.");
            Require(observed.Dependencies is not string[], "Dependency collection exposes a mutable array.");
            evidence["fixtureObservation"] = observed;
        });
        Check("F06 SCM configuration rejects external pointers and truncated native buffers", evidence =>
        {
            using var fixture = new ConfigurationFixture();
            ExpectInvalid(() => CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, 20));
            Marshal.WriteIntPtr(fixture.Buffer, 16, IntPtr.Add(fixture.Buffer, checked((int)fixture.Length + 16)));
            ExpectInvalid(() => CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length));
            Marshal.WriteIntPtr(fixture.Buffer, 16, IntPtr.Add(fixture.Buffer, 17));
            ExpectInvalid(() => CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length));
            evidence["rejected"] = new[] { "truncated-header", "outside-buffer-pointer", "unaligned-header-pointer" };
        });
        Check("F06 SCM configuration rejects unterminated strings and dependencies", evidence =>
        {
            using var fixture = new ConfigurationFixture();
            var last = checked((int)fixture.Length - 2);
            Marshal.WriteInt16(fixture.Buffer, last, 65);
            Marshal.WriteIntPtr(fixture.Buffer, 16, IntPtr.Add(fixture.Buffer, last));
            ExpectInvalid(() => CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length));
            Marshal.WriteIntPtr(fixture.Buffer, 16, IntPtr.Zero);
            Marshal.WriteInt16(fixture.Buffer, last - 2, 66);
            Marshal.WriteInt16(fixture.Buffer, last, 0);
            Marshal.WriteIntPtr(fixture.Buffer, 40, IntPtr.Add(fixture.Buffer, last - 2));
            ExpectInvalid(() => CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length));
            evidence["rejected"] = new[] { "unterminated-image-path", "missing-dependencies-final-terminator" };
        });
        Check("F06 SCM process status preserves stopped running and transient native evidence", evidence =>
        {
            foreach (var (native, state) in new[] { (1u, "stopped"), (4u, "running"), (2u, "unavailable"), (7u, "unavailable"), (99u, "unavailable") })
            {
                var status = Status(native, native == 4 ? 1234u : 0);
                var observed = CoordinatorServiceInspection.ParseStatus(new("unavailable") { ServiceType = 0x10 }, status);
                Require(observed.State == state && observed.CurrentState == native && observed.ProcessId == (native == 4 ? 1234u : 0),
                    "SCM status or native PID was not preserved.");
                Require(observed.ControlsAccepted == 1 && observed.CheckPoint == 3 && observed.WaitHint == 500 && observed.ServiceFlags == 0,
                    "SCM process status fields were omitted.");
                Require((observed.Error is null) == (native is 1 or 4), "Unstable service was treated as complete.");
                evidence[native.ToString()] = observed;
            }
            ExpectInvalid(() => CoordinatorServiceInspection.ParseStatus(new("unavailable"), new byte[35]));
            ExpectInvalid(() => CoordinatorServiceInspection.ParseStatus(new("unavailable") { ServiceType = 0x20 }, Status(4, 1234)));
        });
        Check("F06 SCM descriptor binds owner group and exact DACL bytes", evidence =>
        {
            var first = Descriptor("O:SYG:BAD:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCSWRPWPDTLOCRRC;;;BA)");
            var second = Descriptor("O:SYG:BAD:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCSWLOCRRC;;;BA)");
            var observed = CoordinatorServiceInspection.ParseSecurity(new("unavailable"), first);
            var changed = CoordinatorServiceInspection.ParseSecurity(new("unavailable"), second);
            Require(observed.OwnerSid == "S-1-5-18" && observed.GroupSid == "S-1-5-32-544" && observed.SecurityDescriptorSddl is not null,
                "SCM descriptor ownership or DACL was omitted.");
            Require(observed.SecurityDescriptorDigest == Convert.ToHexStringLower(SHA256.HashData(first)) &&
                observed.SecurityDescriptorDigest != changed.SecurityDescriptorDigest, "SCM descriptor digest does not bind the exact DACL.");
            ExpectInvalid(() => CoordinatorServiceInspection.ParseSecurity(new("unavailable"), Descriptor("O:SYG:BA")));
            evidence["fixtureObservation"] = observed;
        });
        Check("F06 SCM partial query failure retains observed configuration without readiness", evidence =>
        {
            using var fixture = new ConfigurationFixture();
            var config = CoordinatorServiceInspection.ParseConfiguration(new("unavailable"), fixture.Buffer, fixture.Length);
            var denied = CoordinatorServiceInspection.Failure(config, 5, "QueryServiceObjectSecurity");
            Require(denied.State == "access-denied" && denied.ImagePath == config.ImagePath && denied.AccountName == config.AccountName &&
                denied.SecurityDescriptorDigest is null && denied.CurrentState is null, "Partial failure lost evidence or invented completeness.");
            evidence["fixtureObservation"] = denied;
        });
        Check("F06 SCM real fixed service probe reads only and ignores alternate roots", evidence =>
        {
            var before = Directory.Exists(scratch) ? Directory.GetFileSystemEntries(scratch).Order(StringComparer.Ordinal).ToArray() : [];
            var observed = CoordinatorServiceInspection.Observe();
            Require(observed.ServiceName == "ChipDeck.Coordinator.v1" &&
                new[] { "absent", "access-denied", "marked-for-delete", "stopped", "running", "unavailable" }.Contains(observed.State),
                "Real SCM probe returned an unknown state or selected another service.");
            if (observed.State is "running" or "stopped")
                Require(observed.ImagePath is not null && observed.ServiceSidType is not null && observed.SecurityDescriptorDigest?.Length == 64 &&
                    observed.OwnerSid is not null && observed.GroupSid is not null && observed.CurrentState is not null && observed.ProcessId is not null,
                    "A successful real probe did not freeze complete SCM evidence.");
            if (observed.State == "absent") Require(observed.Error == "Win32:1060", "Absence was inferred without SCM's service-not-found result.");
            var after = Directory.Exists(scratch) ? Directory.GetFileSystemEntries(scratch).Order(StringComparer.Ordinal).ToArray() : [];
            Require(before.SequenceEqual(after), "SCM probe created a scratch authority or files.");
            evidence["realFixedServiceReadOnlyProbe"] = observed;
            evidence["serviceMutationAttempted"] = false;
            evidence["installedServiceRequired"] = false;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static byte[] Status(uint state, uint pid)
    {
        var bytes = new byte[36];
        uint[] values = [0x10, state, 1, 0, 0, 3, 500, pid, 0];
        for (var index = 0; index < values.Length; index++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4), values[index]);
        return bytes;
    }

    private static byte[] Descriptor(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { return; }
        throw new InvalidOperationException("An incomplete or unsafe native fixture was accepted.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class ConfigurationFixture : IDisposable
    {
        internal IntPtr Buffer { get; } = Marshal.AllocHGlobal(1024);
        internal uint Length => 1024;

        internal ConfigurationFixture()
        {
            // The Host is pinned to Windows x64; this fixture has the native QUERY_SERVICE_CONFIGW layout.
            Marshal.Copy(new byte[1024], 0, Buffer, 1024);
            Marshal.WriteInt32(Buffer, 0, 0x10);
            Marshal.WriteInt32(Buffer, 4, 2);
            Marshal.WriteInt32(Buffer, 8, 1);
            Marshal.WriteInt32(Buffer, 32, 7);
            var offset = 64;
            Put(16, "\"C:\\ProgramData\\ChipDeck.Coordinator.v1\\bin\\digest\\AgentLauncher.Host.exe\" authority serve\0");
            Put(24, "group\0");
            Put(40, "RpcSs\0+group\0\0");
            Put(48, "NT SERVICE\\ChipDeck.Coordinator.v1\0");
            Put(56, "芯舟 Coordinator\0");

            void Put(int field, string value)
            {
                var bytes = Encoding.Unicode.GetBytes(value);
                Marshal.WriteIntPtr(Buffer, field, IntPtr.Add(Buffer, offset));
                Marshal.Copy(bytes, 0, IntPtr.Add(Buffer, offset), bytes.Length);
                offset += bytes.Length;
            }
        }

        public void Dispose() => Marshal.FreeHGlobal(Buffer);
    }
}
